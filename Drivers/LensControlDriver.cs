using CommunityToolkit.Mvvm.Input;
using NINA.Core.Utility;
using NINA.Core.Utility.Notification;
using NINA.Equipment.Interfaces;
using NINA.PINS.SDK;
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;

namespace NINA.PINS.Drivers {

    public class LensControlDriver : BaseINPC, IFocuser, IDisposable {

        public LensControlDriver(int uniqueId, string serial) {
            Id = serial;
            deviceId = uniqueId;
            Name = $"PINS.LensControl.{deviceId} ({serial})";
            DriverInfo = $"Serial {serial}";

            RebootCommand = new AsyncRelayCommand(Reboot, () => IsEnabledUI);
        }

        private readonly int deviceId;
        private readonly object _sdkLock = new object();
        private CancellationTokenSource pollingCts;
        private Task pollingTask;
        private int _consecutiveStatusFailures = 0;
        private const int MaxConsecutiveStatusFailures = 5;

        private const int MovePollIntervalMs = 100;

        // Includes calibrating the lens, which moves through its whole range twice
        private const int FirstStatusTimeoutMs = 35000;

        // What the device reports for a position or range it does not know
        private const int UnknownPosition = 0xFFFF;

        // The first firmware that reports the lens the way the SDK expects it
        private const uint MinFirmware = (1 << 10) | (3 << 5) | 1;

        // One connect at a time: a cancelled one closes the device before the next opens it
        private readonly SemaphoreSlim _connectGate = new SemaphoreSlim(1, 1);

        // One move or calibration at a time: the device keeps only the result of the last one
        private readonly SemaphoreSlim _moveGate = new SemaphoreSlim(1, 1);

        // Cancels moves and calibrations that wait for the one before and are not sent yet
        private CancellationTokenSource _pendingCts = new CancellationTokenSource();

        // Set while the device reboots and is connected again. Cancelled by Disconnect.
        private CancellationTokenSource _rebootCts;
        private readonly object _connectedLock = new object();
        // Disconnects under way, guarded by _connectedLock. No connect or reboot starts meanwhile.
        private int _disconnecting;
        // Counts the disconnects, so that a connect notices one that came and went meanwhile
        private int _disconnects;

        public string Name { get; }

        public string DisplayName => Name;

        public string Category => "PI'N'Stars device";

        public string Description => "PI'N'Stars LensControl";

        public string DriverInfo { get; }

        public string DriverVersion { get; private set; }

        private bool _connected;
        public bool Connected { get => _connected; private set => SetProperty(ref _connected, value); }

        public IList<string> SupportedActions => new List<string>();

        public bool HasSetupDialog => false;

        public string Id { get; }

        private string _uniqueId = string.Empty;
        public string UniqueId => _uniqueId;

        private string _firmware = string.Empty;
        public string Firmware => _firmware;

        public static IList<int> ScanDeviceIds() {
            var list = new List<int>();
            int number = 0;
            int[] ids = new int[LensControlSDK.LC_MAX_NUM];
            try {
                if (LensControlSDK.LCDeviceScan(out number, ids) == LensControlSDK.LC_ERROR_TYPE.LC_SUCCESS) {
                    for (int i = 0; i < number; ++i) {
                        list.Add(ids[i]);
                    }
                }
            } catch (Exception ex) {
                Notification.ShowError($"{ex.Message}");
            }
            return list;
        }

        public async Task<bool> Connect(CancellationToken token) {
            await _connectGate.WaitAsync(token).ConfigureAwait(false);
            try {
                return await ConnectInternal(token).ConfigureAwait(false);
            } finally {
                _connectGate.Release();
            }
        }

        private static string FirmwareText(uint firmware) => $"{(firmware >> 10) & 0x3F}.{(firmware >> 5) & 0x1F}.{firmware & 0x1F}";

        private async Task<bool> ConnectInternal(CancellationToken token) {
            int disconnects;
            lock (_connectedLock) {
                disconnects = _disconnects;
                if (_disconnecting > 0) {
                    return ConnectFailed("it is being disconnected, please try again");
                }
            }

            // Otherwise its polling would go on next to the new one
            if (Connected) {
                CloseDevice();
            }

            try {
                lock (_sdkLock) {
                    // Missing in SDK versions before 1.1.0. Without it, no move would work.
                    LensControlSDK.LCDeviceGetMoveStatus(deviceId, out _, out _);
                }
            } catch (EntryPointNotFoundException) {
                return ConnectFailed("the installed LensControl SDK is too old, 1.1.0 or newer is required");
            }

            LensControlSDK.LC_ERROR_TYPE err;
            lock (_sdkLock) {
                err = LensControlSDK.LCDeviceOpen(deviceId);
            }
            // Disconnected in the meantime, which is not an error
            if (token.IsCancellationRequested) {
                CloseDevice();
                token.ThrowIfCancellationRequested();
            }
            if (err != LensControlSDK.LC_ERROR_TYPE.LC_SUCCESS) {
                return ConnectFailed($"the device does not answer ({err})");
            }

            LensControlSDK.LC_VERSION installed;
            lock (_sdkLock) {
                err = LensControlSDK.LCDeviceGetVersion(deviceId, out installed);
            }
            if (err == LensControlSDK.LC_ERROR_TYPE.LC_SUCCESS && installed.firmware < MinFirmware) {
                CloseDevice();
                return ConnectFailed($"firmware {FirmwareText(installed.firmware)} is too old, please update it to 1.4.1 or newer");
            }

            // The SDK gives the id to another adapter, if a scan does not find this one
            if (err == LensControlSDK.LC_ERROR_TYPE.LC_SUCCESS && installed.serial != Id) {
                CloseDevice();
                return ConnectFailed($"found the device {installed.serial} instead, please scan again");
            }

            // Position and range are 0 until then, which nobody must take for real
            _settledPosition = -1;
            _settledAperture = -1;
            _requestedAperture = -1;
            _commandRunning = _calibrating = false;
            _lensWarning = null;
            _lensLostTime = NoLens;
            try {
                if (!await WaitForLensStatus(token).ConfigureAwait(false)) {
                    CloseDevice();
                    return ConnectFailed("the device did not report its status");
                }
            } catch (OperationCanceledException) {
                CloseDevice();
                throw;
            }

            // Try get SDK version
            try {
                var ver = new StringBuilder(LensControlSDK.LC_VERSION_LEN);
                lock (_sdkLock) {
                    if (LensControlSDK.LCGetSDKVersion(ver) == LensControlSDK.LC_ERROR_TYPE.LC_SUCCESS) {
                        DriverVersion = ver.ToString();
                    } else {
                        DriverVersion = "unknown";
                    }
                }
            } catch (Exception ex) {
                Notification.ShowError($"{ex.Message}");
                DriverVersion = "error";
            }

            // Try get Device version
            try {
                LensControlSDK.LC_VERSION version = new LensControlSDK.LC_VERSION();
                lock (_sdkLock) {
                    if (LensControlSDK.LCDeviceGetVersion(deviceId, out version) == LensControlSDK.LC_ERROR_TYPE.LC_SUCCESS) {
                        _uniqueId = version.uuid;
                        _firmware = FirmwareText(version.firmware);

                        OnPropertyChanged(nameof(UniqueId));
                    }
                }
            } catch (Exception ex) {
                Notification.ShowError($"{ex.Message}");
                DriverVersion = "error";
            }

            bool disconnected;
            lock (_connectedLock) {
                // Disconnected in the meantime
                if (token.IsCancellationRequested) {
                    CloseDevice();
                    token.ThrowIfCancellationRequested();
                }
                disconnected = _disconnects != disconnects;
                if (!disconnected) {
                    StartPolling();
                }
            }
            if (disconnected) {
                CloseDevice();
                return ConnectFailed("it was disconnected meanwhile");
            }

            return Connected;
        }

        // Call under _connectedLock
        private void StartPolling() {
            _consecutiveStatusFailures = 0;
            Connected = true;
            // Not linked to the token of the connect: the host keeps it, and a late cancel would
            // end the polling while the device stays connected with frozen values
            pollingCts = new CancellationTokenSource();
            pollingTask = Poll(pollingCts.Token);
            PINS.ConnectedLensControl = this;
        }

        private Task Poll(CancellationToken token) {
            return Task.Run(async () => {
                while (!token.IsCancellationRequested) {
                    try {
                        LensControlSDK.LC_DEVICE_STATUS status;
                        lock (_sdkLock) {
                            // First, as a move can end in between: the position is current then
                            var moveError = LensControlSDK.LCDeviceGetMoveStatus(deviceId, out var moving, out _);
                            if (LensControlSDK.LCDeviceGetStatus(deviceId, out status) == LensControlSDK.LC_ERROR_TYPE.LC_SUCCESS) {
                                _consecutiveStatusFailures = 0;
                                UpdateFromStatus(status);
                                if (moveError == LensControlSDK.LC_ERROR_TYPE.LC_SUCCESS) {
                                    SetIsMoving(moving != 0);
                                }
                            } else {
                                _consecutiveStatusFailures++;
                            }
                        }
                    } catch (Exception ex) {
                        _consecutiveStatusFailures++;
                        Logger.Error($"Error polling device status: {ex.Message}");
                    }

                    if (_consecutiveStatusFailures >= MaxConsecutiveStatusFailures) {
                        Logger.Error($"{Name}: no response for {_consecutiveStatusFailures} consecutive polls. Treating device as disconnected.");
                        Notification.ShowError($"{Name} stopped responding and was disconnected.");
                        HandleDeviceLost();
                        break;
                    }

                    try {
                        await Task.Delay(1000, token).ConfigureAwait(false);
                    } catch (TaskCanceledException) {
                        break;
                    }
                }
            }, token);
        }

        private bool ConnectFailed(string reason) {
            Logger.Error($"Failed to connect {Name}: {reason}");
            Notification.ShowError($"Failed to connect {Name}: {reason}.");
            return false;
        }

        // The device reports the lens once it has calibrated it, a few seconds after a restart or after
        // the lens was detached. Returns at once if the lens, or that there is none, is known.
        private async Task<bool> WaitForLensStatus(CancellationToken token) {
            var start = Environment.TickCount64;
            while (Environment.TickCount64 - start < FirstStatusTimeoutMs) {
                lock (_sdkLock) {
                    if (LensControlSDK.LCDeviceGetStatus(deviceId, out var status) != LensControlSDK.LC_ERROR_TYPE.LC_SUCCESS) {
                        token.ThrowIfCancellationRequested();
                        return false;
                    }
                    // Without a lens, the device reports "not connected" as its name
                    if (status.connected != 0 || !string.IsNullOrEmpty(status.name)) {
                        UpdateFromStatus(status);
                        return true;
                    }
                }
                await Task.Delay(MovePollIntervalMs, token).ConfigureAwait(false);
            }
            return false;
        }

        public void Disconnect() {
            lock (_connectedLock) {
                _rebootCts?.Cancel();
                _disconnecting++;
                _disconnects++;
                Connected = false;
            }
            try {
                CloseDevice();
            } finally {
                lock (_connectedLock) {
                    _disconnecting--;
                }
            }
        }

        private void CloseDevice() {
            CancelPending();
            try {
                Task polling;
                lock (_connectedLock) {
                    pollingCts?.Cancel();
                    polling = pollingTask;
                }
                try {
                    // Wait for the polling task to fully stop before closing the device,
                    // otherwise in-flight status calls race the close and operate on a
                    // closed (and possibly reused) device id.
                    polling?.Wait();
                } catch { }

                lock (_sdkLock) {
                    LensControlSDK.LCDeviceClose(deviceId);
                }
            } catch { } finally {
                if (PINS.ConnectedLensControl == this) {
                    PINS.ConnectedLensControl = null;
                }
                Connected = false;
            }
        }

        // Called from within the polling loop itself when the device stops responding.
        // Unlike Disconnect(), this must not cancel/wait on pollingTask - that would
        // deadlock since we are running on that very task.
        private void HandleDeviceLost() {
            CancelPending();
            try {
                lock (_sdkLock) {
                    LensControlSDK.LCDeviceClose(deviceId);
                }
            } catch { } finally {
                if (PINS.ConnectedLensControl == this) {
                    PINS.ConnectedLensControl = null;
                }
                Connected = false;
            }
        }

        public void Dispose() {
            // pollingCts needs no disposal, and a connect may just have replaced it
            Disconnect();
        }

        private void UpdateFromStatus(LensControlSDK.LC_DEVICE_STATUS status) {
            _position = status.position;
            _maxStep = status.maxPosition;
            _aperture = status.aperture;
            _minAperture = status.minAperture;
            _maxAperture = status.maxAperture;
            _lensName = status.name ?? string.Empty;
            _focalLength = status.focalLength;
            _lensConnected = status.connected != 0;
            CheckLens();

            OnPropertyChanged(nameof(Position));
            OnPropertyChanged(nameof(MaxStep));
            OnPropertyChanged(nameof(MaxIncrement));
            OnPropertyChanged(nameof(Aperture));
            OnPropertyChanged(nameof(MinAperture));
            OnPropertyChanged(nameof(MaxAperture));
            OnPropertyChanged(nameof(LensName));
            OnPropertyChanged(nameof(FocalLength));
        }

        // The device calibrates the lens by itself once it has lost and found it again, e.g. after a
        // loose contact. That moves the focus and opens the aperture, and nobody would notice.
        private void CheckLens() {
            if (!_lensConnected) {
                CheckLensLost();
                return;
            }
            _lensLostTime = 0;

            var changes = new List<string>();
            string warning = null;
            if (_position == UnknownPosition || _maxStep == UnknownPosition) {
                warning = "The focus range of the lens could not be measured. Set the lens to AF and calibrate it";
            } else {
                if (_maxStep == 0) {
                    warning = LensInMF;
                } else if (!_commandRunning && _settledPosition >= 0 && _settledPosition != _position) {
                    changes.Add($"changed the focus position from {_settledPosition} to {_position}");
                }
                _settledPosition = _position;
            }

            if (_aperture != UnknownAperture) {
                if (_settledAperture >= 0 && _settledAperture != _aperture && !IsApertureChanging()) {
                    changes.Add(_aperture == _maxAperture ? "opened the aperture" : "changed the aperture");
                    _requestedAperture = -1;
                }
                _settledAperture = _aperture;
            }
            CheckRequestedAperture();

            if (changes.Count > 0) {
                ShowLensWarning($"The lens was reconnected and calibrated again, which {string.Join(" and ", changes)}");
            }

            // A command that fails for this reason shows its own error
            if (warning != null && warning != _lensWarning && !_commandRunning) {
                ShowLensWarning(warning);
            }
            _lensWarning = warning;
        }

        // Not at once: after a loose contact, the device calibrates the lens, and it is back a few seconds later
        private void CheckLensLost() {
            if (_lensLostTime == NoLens) {
                return;
            }
            var now = Environment.TickCount64;
            if (_commandRunning) {
                // The command fails, and shows its own error
                _lensLostTime = NoLens;
                _lensWarning = null;
            } else if (_lensLostTime == 0) {
                _lensLostTime = now;
            } else if (now - _lensLostTime > (string.IsNullOrEmpty(_lensName) ? FirstStatusTimeoutMs : 10000)) {
                // Without a name, the device has not reported yet whether there is a lens: it calibrates one
                _lensLostTime = NoLens;
                // The next lens may need the same one again
                _lensWarning = null;
                ShowLensWarning("The lens is no longer connected");
            }
        }

        // The SDK only confirms that the command was sent. If the lens refused it, the device opens the aperture.
        // If the answer got lost, the SDK asks again after 10 s.
        private void CheckRequestedAperture() {
            if (_requestedAperture < 0 || _commandRunning || Environment.TickCount64 - _apertureRequestTime < 12000) {
                return;
            }
            if (_aperture == UnknownAperture) {
                ShowLensWarning($"The aperture could not be set to {_requestedAperture / 10.0:0.0}, and it is not known now");
                // Whatever is reported later on, this command changed it
                _settledAperture = -1;
            } else if (_aperture != _requestedAperture) {
                ShowLensWarning($"The aperture could not be set to {_requestedAperture / 10.0:0.0}, it is {_aperture / 10.0:0.0} now");
            }
            _requestedAperture = -1;
        }

        // By this driver. Several changes in a row are reported one after the other, and only after a
        // move that is still running.
        private bool IsApertureChanging() {
            if (_calibrating) {
                return true;
            }
            if (_requestedAperture < 0) {
                return false;
            }
            var elapsed = Environment.TickCount64 - _apertureRequestTime;
            return elapsed < 3000 || (_settledAperture != _requestedAperture && elapsed < 30000);
        }

        private void ShowLensWarning(string warning) {
            Logger.Warning($"{Name}: {warning}");
            Notification.ShowWarning($"{Name}: {warning}.");
        }

        private const string LensInMF = "The lens did not move during its calibration. Set it to AF and calibrate it";

        private bool _lensConnected;

        // When the lens was found missing, 0 while there is one, NoLens if there was none or it was reported
        private const long NoLens = -1;
        private long _lensLostTime = NoLens;

        // Position of the lens after the last command, -1 if there is none yet
        private int _settledPosition = -1;

        // What the device reports for an aperture it does not know
        private const int UnknownAperture = 0xFF;

        // Aperture reported last, and requested last by this driver. -1 if there is none yet.
        private int _settledAperture = -1;
        private int _requestedAperture = -1;
        private long _apertureRequestTime;

        // Set during a move or calibration by this driver
        private bool _commandRunning;
        private bool _calibrating;
        private long _commandStartTime;

        // Shown last, so that not every poll shows it again
        private string _lensWarning;

        #region IFocuser

        private int _position;
        private int _maxStep;
        private bool _isMoving;
        private int _aperture;
        private int _minAperture;
        private int _maxAperture;
        private string _lensName = string.Empty;
        private int _focalLength;

        // A calibration ends at the end of the range. The caller skips a move to the current position, so
        // this is one step beyond the range meanwhile: any move has to wait until the calibration is done.
        public int Position => _calibrating && _maxStep > 0 && _maxStep != UnknownPosition ? _maxStep + 1 : _position;

        // Beyond any position while it is unknown. The caller limits moves to it, and would skip them without
        // a lens if it was the same as the position then. Not -1: with backlash compensation, it is a target.
        public int MaxStep {
            get => _maxStep == UnknownPosition ? UnknownPosition + 1 : _maxStep;
            set { }
        }

        public bool IsMoving => _isMoving;

        public bool CanReverse => false;

        public bool Reverse {
            get => false;
            set { }
        }

        public int MaxIncrement => MaxStep;

        public bool CanSetMaxStep => false;

        public double StepSize => 1.0;

        public bool TempCompAvailable => false;

        public bool TempComp {
            get => false;
            set { }
        }

        public double Temperature => double.NaN;

        public int Aperture => _aperture;
        public int MinAperture => _minAperture;
        public int MaxAperture => _maxAperture;
        public string LensName => _lensName;
        public int FocalLength => _focalLength;

        // Returns once the lens is calibrated, which takes a few seconds. Until then Position is
        // outdated, and a move back to it would be skipped by the caller.
        public bool Calibrate() {
            var pending = _pendingCts.Token;
            try {
                _moveGate.Wait(pending);
            } catch (OperationCanceledException) {
                Logger.Info($"{Name}: calibration was cancelled before it started");
                return false;
            }
            try {
                lock (_sdkLock) {
                    if (pending.IsCancellationRequested) {
                        Logger.Info($"{Name}: calibration was cancelled before it started");
                        return false;
                    }
                    var err = LensControlSDK.LCDeviceCalibrate(deviceId);
                    if (err != LensControlSDK.LC_ERROR_TYPE.LC_SUCCESS) {
                        throw new Exception(err.ToString());
                    }
                    _commandRunning = true;
                    _commandStartTime = Environment.TickCount64;
                    _calibrating = true;
                    // It opens the aperture
                    _requestedAperture = -1;
                    OnPropertyChanged(nameof(Position));
                    SetIsMoving(true);
                }

                var result = WaitForMoveEnd(CancellationToken.None).GetAwaiter().GetResult();
                if (result != LensControlSDK.LC_MOVE_RESULT.LC_MOVE_OK) {
                    throw new Exception(FailureReason(result));
                }
                return true;
            } catch (Exception ex) {
                Logger.Error($"{Name} failed to calibrate: {ex.Message}");
                Notification.ShowError($"Failed to calibrate LensControl: {ex.Message}");
                return false;
            } finally {
                _moveGate.Release();
            }
        }

        public bool SetAperture(int aperture) {
            var config = new LensControlSDK.LC_DEVICE_CONFIG {
                mask = LensControlSDK.LC_CONFIG_MASK.MASK_LC_APERTURE,
                aperture = aperture
            };
            lock (_sdkLock) {
                if (LensControlSDK.LCDeviceSetConfig(deviceId, ref config) != LensControlSDK.LC_ERROR_TYPE.LC_SUCCESS) {
                    Notification.ShowError(_lensConnected ? "Failed to set aperture." : "Failed to set aperture: no lens is connected.");
                    return false;
                }
                _requestedAperture = Math.Max(_maxAperture, aperture);
                _apertureRequestTime = Environment.TickCount64;
            }
            // Aperture follows with the next poll, once the device reported it
            return true;
        }

        // Returns once the device reported that the lens reached the position, and throws if it did not
        public async Task Move(int position, CancellationToken ct, int waitInMs = 1000) {
            using var pending = CancellationTokenSource.CreateLinkedTokenSource(ct, _pendingCts.Token);
            try {
                await _moveGate.WaitAsync(pending.Token).ConfigureAwait(false);
                try {
                    await MoveInternal(position, pending.Token, ct).ConfigureAwait(false);
                } finally {
                    _moveGate.Release();
                }
            } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
                // The caller did not cancel it, and would take this for a timeout
                Logger.Info($"{Name}: move to {position} was cancelled before it started");
                throw new Exception($"Move to {position} was cancelled before it started");
            }
        }

        // pending counts until the command is sent
        private async Task MoveInternal(int position, CancellationToken pending, CancellationToken ct) {
            // A cancelled move or a calibration still runs: the device cannot interrupt it
            await WaitForMoveEnd(pending).ConfigureAwait(false);

            // After a loose contact, the lens is calibrated first
            await WaitForLensStatus(pending).ConfigureAwait(false);

            var config = new LensControlSDK.LC_DEVICE_CONFIG {
                mask = LensControlSDK.LC_CONFIG_MASK.MASK_LC_POSITION,
                position = position
            };
            int start;
            lock (_sdkLock) {
                pending.ThrowIfCancellationRequested();
                start = _position;
                var err = LensControlSDK.LCDeviceSetConfig(deviceId, ref config);
                if (err != LensControlSDK.LC_ERROR_TYPE.LC_SUCCESS) {
                    throw MoveFailed(position, !_lensConnected && err == LensControlSDK.LC_ERROR_TYPE.LC_ERROR_INVALID_PARAMETER
                        ? FailureReason(LensControlSDK.LC_MOVE_RESULT.LC_MOVE_NO_LENS)
                        : _lensConnected && _maxStep == 0 ? LensInMF : err.ToString());
                }
                _commandRunning = true;
                _commandStartTime = Environment.TickCount64;
                SetIsMoving(true);
            }

            // Not cancellable: the lens finishes the move anyway. Position is outdated until then, and
            // the caller would skip the move back to where a cancelled one started.
            var result = await WaitForMoveEnd(CancellationToken.None).ConfigureAwait(false);
            if (ct.IsCancellationRequested) {
                lock (_sdkLock) {
                    if (!_lensConnected) {
                        // The caller does not get to know it: leave it to the polling
                        _lensLostTime = 0;
                    }
                }
                ct.ThrowIfCancellationRequested();
            }
            if (result != LensControlSDK.LC_MOVE_RESULT.LC_MOVE_OK) {
                throw MoveFailed(position, result == LensControlSDK.LC_MOVE_RESULT.LC_MOVE_FAILED && _position != start && _position != UnknownPosition
                    ? $"The lens is at {_position} now. It was probably reconnected and calibrated again" : FailureReason(result));
            }
        }

        private static string FailureReason(LensControlSDK.LC_MOVE_RESULT result) {
            switch (result) {
                case LensControlSDK.LC_MOVE_RESULT.LC_MOVE_FAILED: return "The lens did not move as expected. Is it set to AF?";
                case LensControlSDK.LC_MOVE_RESULT.LC_MOVE_NO_LENS: return "No lens is connected";
                default: return result.ToString();
            }
        }

        // The caller only shows that a move failed, but not why
        private Exception MoveFailed(int position, string reason) {
            var message = $"LensControl did not reach position {position}: {reason}";
            Logger.Error($"{Name}: {message}");
            Notification.ShowError(message);
            return new Exception(message);
        }

        // Always ends: the SDK gives up on a move the device does not finish, and reports a lost connection
        private async Task<LensControlSDK.LC_MOVE_RESULT> WaitForMoveEnd(CancellationToken ct) {
            while (true) {
                lock (_sdkLock) {
                    var err = LensControlSDK.LCDeviceGetMoveStatus(deviceId, out var moving, out var result);
                    if (err != LensControlSDK.LC_ERROR_TYPE.LC_SUCCESS) {
                        _commandRunning = _calibrating = false;
                        SetIsMoving(false);
                        Logger.Error($"{Name} failed to get the move status: {err}");
                        throw new Exception($"Failed to get LensControl move status: {err}");
                    }

                    if (moving == 0) {
                        // Position first: it is current when IsMoving changes
                        if (LensControlSDK.LCDeviceGetStatus(deviceId, out var status) == LensControlSDK.LC_ERROR_TYPE.LC_SUCCESS) {
                            UpdateFromStatus(status);
                        }
                        if (_commandRunning && _apertureRequestTime >= _commandStartTime) {
                            // Requested meanwhile, so it is set only now
                            _apertureRequestTime = Environment.TickCount64;
                        }
                        _commandRunning = _calibrating = false;
                        if (result == LensControlSDK.LC_MOVE_RESULT.LC_MOVE_TIMEOUT) {
                            // Wherever the lens is found later on, this command moved it
                            _settledPosition = -1;
                        }
                        OnPropertyChanged(nameof(Position));
                        SetIsMoving(false);
                        return result;
                    }
                    SetIsMoving(true);
                }

                await Task.Delay(MovePollIntervalMs, ct).ConfigureAwait(false);
            }
        }

        private void SetIsMoving(bool isMoving) {
            if (_isMoving != isMoving) {
                _isMoving = isMoving;
                OnPropertyChanged(nameof(IsMoving));
            }
        }

        // The device handles one command at a time and cannot stop the lens. IsMoving stays
        // true until the lens has finished the move, which takes a few seconds at most.
        // Moves that still wait for it are not sent any more.
        public void Halt() {
            CancelPending();
            if (IsMoving) {
                Logger.Info($"{Name} cannot interrupt a move, the lens finishes it");
            }
        }

        private void CancelPending() {
            Interlocked.Exchange(ref _pendingCts, new CancellationTokenSource()).Cancel();
        }

        #endregion IFocuser

        private bool _isEnabledUI = true;

        public bool IsEnabledUI {
            get => _isEnabledUI;
            set {
                if (_isEnabledUI != value) {
                    _isEnabledUI = value;
                    RaisePropertyChanged();
                    ((AsyncRelayCommand)RebootCommand).NotifyCanExecuteChanged();
                }
            }
        }

        private async Task Reboot() {
            var cts = new CancellationTokenSource();

            // First of all, so that Disconnect ends the reboot from here on. Only one at a time (Touch-N-Stars
            // calls this directly): a second one would replace the token that Disconnect cancels.
            lock (_connectedLock) {
                if (_rebootCts != null || _disconnecting > 0 || !Connected) {
                    Logger.Info($"{Name}: reboot ignored, the device is rebooting already or not connected");
                    return;
                }
                _rebootCts = cts;
            }
            IsEnabledUI = false;

            try {
                // Until the device is closed, so that this does not close a newer connection
                await _connectGate.WaitAsync(cts.Token);
                try {
                    lock (_sdkLock) {
                        if (LensControlSDK.LCDeviceRestart(deviceId) != LensControlSDK.LC_ERROR_TYPE.LC_SUCCESS) {
                            Notification.ShowError("Failed to reboot LensControl device.");
                            Logger.Error("Failed to reboot device.");
                            return;
                        }
                    }
                    CloseDevice();
                } finally {
                    _connectGate.Release();
                }
                await Task.Delay(1000, cts.Token);

                await Task.Run(() => Connect(cts.Token));
            } catch (OperationCanceledException) {
                Logger.Info($"{Name} disconnected during the reboot");
            } catch (Exception ex) {
                Notification.ShowError($"Error during reboot: {ex.Message}");
                Logger.Error($"Error during reboot: {ex}");
            } finally {
                Interlocked.CompareExchange(ref _rebootCts, null, cts);
                IsEnabledUI = true;
                RaiseAllPropertiesChanged();
            }
        }

        public ICommand RebootCommand { get; private set; }

        #region Unsupported

        public void SendCommandBlind(string command, bool raw = true) {
            throw new NotImplementedException();
        }

        public bool SendCommandBool(string command, bool raw = true) {
            throw new NotImplementedException();
        }

        public string SendCommandString(string command, bool raw = true) {
            throw new NotImplementedException();
        }

        public void SetupDialog() {
            throw new NotImplementedException();
        }

        public string Action(string actionName, string actionParameters) {
            throw new NotImplementedException();
        }

        #endregion Unsupported
    }
}
