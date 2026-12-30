using CommunityToolkit.Mvvm.Input;
using NINA.Core.Utility;
using NINA.Core.Utility.Notification;
using NINA.Equipment.Interfaces;
using NINA.PINS.SDK;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;

namespace NINA.PINS.Drivers {

    public class MeteoStationDriver : BaseINPC, IWeatherData, IDisposable {

        public MeteoStationDriver(int uniqueId, string serial) {
            Id = serial;
            deviceId = uniqueId;
            Name = $"PINS.MeteoStation.{deviceId} ({serial})";
            DriverInfo = $"Serial {serial}";

            RebootCommand = new AsyncRelayCommand(Reboot, () => IsEnabledUI);
            ResetCommand = new AsyncRelayCommand(Reset, () => IsEnabledUI);
        }

        // Changes if a device scan dropped the device while it was unplugged
        private volatile int deviceId;
        // USB socket the device is plugged into
        private string port;
        private readonly object _sdkLock = new object();
        private CancellationTokenSource pollingCts;
        private Task pollingTask;
        private int _consecutiveStatusFailures = 0;
        private const int MaxConsecutiveStatusFailures = 5;
        // The user was told that the device is gone, and not yet that it is back
        private bool _lossReported;
        private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan MaxReconnectDelay = TimeSpan.FromSeconds(60);
        // A factory reset takes older firmware about 5 s, plus the boot. If the stream does not
        // come back by itself, the SDK restarts it after 15 s.
        private static readonly TimeSpan RestartTimeout = TimeSpan.FromSeconds(30);
        private const int MinUpTime = 4;
        private static readonly TimeSpan UpTimeTimeout = TimeSpan.FromSeconds(6);

        public string Name { get; }

        public string DisplayName => Name;

        public string Category => "PI'N'Stars device";

        public string Description => "PI'N'Stars MeteoStation";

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

        private string _upTimeFormatted = string.Empty;
        public string UpTimeFormatted => _upTimeFormatted;

        private int _updateRate = -1;

        public int UpdateRate {
            get => _updateRate;
            set {
                if (_updateRate != value) {
                    MeteoStationSDK.MS_DEVICE_CONFIG config = new MeteoStationSDK.MS_DEVICE_CONFIG();
                    config.mask = MeteoStationSDK.MS_CONFIG_MASK.MASK_MS_UPDATE_RATE;
                    config.updateRate = value;
                    if (SetConfig(config, value, () => _updateRate = value)) {
                        RaisePropertyChanged();
                    }
                }
            }
        }

        private double _temperatureOffset = double.NaN;

        public double TemperatureOffset {
            get => _temperatureOffset;
            set {
                if (_temperatureOffset != value) {
                    MeteoStationSDK.MS_DEVICE_CONFIG config = new MeteoStationSDK.MS_DEVICE_CONFIG();
                    config.mask = MeteoStationSDK.MS_CONFIG_MASK.MASK_MS_TEMPERATURE_OFFSET;
                    config.temperatureOffset = Convert.ToSingle(value);
                    if (SetConfig(config, value, () => _temperatureOffset = value)) {
                        RaisePropertyChanged();
                    }
                }
            }
        }

        private double _humidityOffset = double.NaN;

        public double HumidityOffset {
            get => _humidityOffset;
            set {
                if (_humidityOffset != value) {
                    MeteoStationSDK.MS_DEVICE_CONFIG config = new MeteoStationSDK.MS_DEVICE_CONFIG();
                    config.mask = MeteoStationSDK.MS_CONFIG_MASK.MASK_MS_HUMIDITY_OFFSET;
                    config.humidityOffset = Convert.ToSingle(value);
                    if (SetConfig(config, value, () => _humidityOffset = value)) {
                        RaisePropertyChanged();
                    }
                }
            }
        }

        private double _dewPoint = double.NaN;
        public double DewPoint => _dewPoint;

        private double _humidity = double.NaN;
        public double Humidity => _humidity;

        private double _temperature = double.NaN;
        public double Temperature => _temperature;

        private double _skyBrightness = double.NaN;
        public double SkyBrightness => _skyBrightness;

        private double _skyQuality = double.NaN;
        public double SkyQuality => _skyQuality;

        private double _skyTemperature = double.NaN;
        public double SkyTemperature => _skyTemperature;

        private double _cloudCover = double.NaN;
        public double CloudCover => _cloudCover;

        private double _luxScalingFactor = double.NaN;

        public double LuxScalingFactor {
            get => _luxScalingFactor;
            set {
                if (_luxScalingFactor != value) {
                    MeteoStationSDK.MS_DEVICE_CONFIG config = new MeteoStationSDK.MS_DEVICE_CONFIG();
                    config.mask = MeteoStationSDK.MS_CONFIG_MASK.MASK_MS_LUX_SCALING;
                    config.luxScaling = Convert.ToSingle(value);
                    if (SetConfig(config, value, () => _luxScalingFactor = value)) {
                        RaisePropertyChanged();
                    }
                }
            }
        }

        private int _cloudK1 = -1;

        public int CloudK1 {
            get => _cloudK1;
            set {
                if (_cloudK1 != value) {
                    MeteoStationSDK.MS_DEVICE_CONFIG config = new MeteoStationSDK.MS_DEVICE_CONFIG();
                    config.mask = MeteoStationSDK.MS_CONFIG_MASK.MASK_MS_CLOUD_K1;
                    config.cloudK1 = value;
                    if (SetConfig(config, value, () => _cloudK1 = value)) {
                        RaisePropertyChanged();
                    }
                }
            }
        }

        private int _cloudK2 = -1;

        public int CloudK2 {
            get => _cloudK2;
            set {
                if (_cloudK2 != value) {
                    MeteoStationSDK.MS_DEVICE_CONFIG config = new MeteoStationSDK.MS_DEVICE_CONFIG();
                    config.mask = MeteoStationSDK.MS_CONFIG_MASK.MASK_MS_CLOUD_K2;
                    config.cloudK2 = value;
                    if (SetConfig(config, value, () => _cloudK2 = value)) {
                        RaisePropertyChanged();
                    }
                }
            }
        }

        private int _cloudK3 = -1;

        public int CloudK3 {
            get => _cloudK3;
            set {
                if (_cloudK3 != value) {
                    MeteoStationSDK.MS_DEVICE_CONFIG config = new MeteoStationSDK.MS_DEVICE_CONFIG();
                    config.mask = MeteoStationSDK.MS_CONFIG_MASK.MASK_MS_CLOUD_K3;
                    config.cloudK3 = value;
                    if (SetConfig(config, value, () => _cloudK3 = value)) {
                        RaisePropertyChanged();
                    }
                }
            }
        }

        private int _cloudK4 = -1;

        public int CloudK4 {
            get => _cloudK4;
            set {
                if (_cloudK4 != value) {
                    MeteoStationSDK.MS_DEVICE_CONFIG config = new MeteoStationSDK.MS_DEVICE_CONFIG();
                    config.mask = MeteoStationSDK.MS_CONFIG_MASK.MASK_MS_CLOUD_K4;
                    config.cloudK4 = value;
                    if (SetConfig(config, value, () => _cloudK4 = value)) {
                        RaisePropertyChanged();
                    }
                }
            }
        }

        private int _cloudK5 = -1;

        public int CloudK5 {
            get => _cloudK5;
            set {
                if (_cloudK5 != value) {
                    MeteoStationSDK.MS_DEVICE_CONFIG config = new MeteoStationSDK.MS_DEVICE_CONFIG();
                    config.mask = MeteoStationSDK.MS_CONFIG_MASK.MASK_MS_CLOUD_K5;
                    config.cloudK5 = value;
                    if (SetConfig(config, value, () => _cloudK5 = value)) {
                        RaisePropertyChanged();
                    }
                }
            }
        }

        private int _cloudK6 = -1;

        public int CloudK6 {
            get => _cloudK6;
            set {
                if (_cloudK6 != value) {
                    MeteoStationSDK.MS_DEVICE_CONFIG config = new MeteoStationSDK.MS_DEVICE_CONFIG();
                    config.mask = MeteoStationSDK.MS_CONFIG_MASK.MASK_MS_CLOUD_K6;
                    config.cloudK6 = value;
                    if (SetConfig(config, value, () => _cloudK6 = value)) {
                        RaisePropertyChanged();
                    }
                }
            }
        }

        private int _cloudK7 = -1;

        public int CloudK7 {
            get => _cloudK7;
            set {
                if (_cloudK7 != value) {
                    MeteoStationSDK.MS_DEVICE_CONFIG config = new MeteoStationSDK.MS_DEVICE_CONFIG();
                    config.mask = MeteoStationSDK.MS_CONFIG_MASK.MASK_MS_CLOUD_K7;
                    config.cloudK7 = value;
                    if (SetConfig(config, value, () => _cloudK7 = value)) {
                        RaisePropertyChanged();
                    }
                }
            }
        }

        private int _cloudCTO = -1;

        public int CloudTemperatureOvercast {
            get => _cloudCTO;
            set {
                if (_cloudCTO != value) {
                    MeteoStationSDK.MS_DEVICE_CONFIG config = new MeteoStationSDK.MS_DEVICE_CONFIG();
                    config.mask = MeteoStationSDK.MS_CONFIG_MASK.MASK_MS_CLOUD_TO;
                    config.cloudTemperatureOvercast = value;
                    if (SetConfig(config, value, () => _cloudCTO = value)) {
                        RaisePropertyChanged();
                    }
                }
            }
        }

        private int _cloudCTC = -1;

        public int CloudTemperatureClear {
            get => _cloudCTC;
            set {
                if (_cloudCTC != value) {
                    MeteoStationSDK.MS_DEVICE_CONFIG config = new MeteoStationSDK.MS_DEVICE_CONFIG();
                    config.mask = MeteoStationSDK.MS_CONFIG_MASK.MASK_MS_CLOUD_TC;
                    config.cloudTemperatureClear = value;
                    if (SetConfig(config, value, () => _cloudCTC = value)) {
                        RaisePropertyChanged();
                    }
                }
            }
        }

        private int _cloudCFP = -1;

        public int CloudFlagPercent {
            get => _cloudCFP;
            set {
                if (_cloudCFP != value) {
                    MeteoStationSDK.MS_DEVICE_CONFIG config = new MeteoStationSDK.MS_DEVICE_CONFIG();
                    config.mask = MeteoStationSDK.MS_CONFIG_MASK.MASK_MS_CLOUD_FP;
                    config.cloudFlagPercent = value;
                    if (SetConfig(config, value, () => _cloudCFP = value)) {
                        RaisePropertyChanged();
                    }
                }
            }
        }

        // Sends the settings selected by config.mask. If the device does not take them, the user is
        // told, the UI goes back to what the device has, and it throws: the caller, e.g. the
        // Advanced API, would take it for a success otherwise. store takes over the value under the same
        // lock: otherwise, of two concurrent changes, the device could keep one and the driver the other.
        private bool SetConfig(MeteoStationSDK.MS_DEVICE_CONFIG config, object value, Action store, [CallerMemberName] string setting = null) {
            MeteoStationSDK.MS_ERROR_TYPE result;
            lock (_sdkLock) {
                result = MeteoStationSDK.MSDeviceSetConfig(deviceId, ref config);
                if (result == MeteoStationSDK.MS_ERROR_TYPE.MS_SUCCESS) {
                    store();
                }
            }
            if (result == MeteoStationSDK.MS_ERROR_TYPE.MS_SUCCESS) {
                // The device rounds, e.g. the offsets to 0.1
                ReadConfig();
                return true;
            }

            Logger.Error($"{Name}: setting {setting} to {value} failed: {result} (firmware {Firmware})");
            bool threshold = setting == nameof(CloudTemperatureOvercast) || setting == nameof(CloudTemperatureClear);
            string message = result == MeteoStationSDK.MS_ERROR_TYPE.MS_ERROR_INVALID_PARAMETER
                ? threshold
                ? $"MeteoStation does not support {setting} = {value} (firmware {Firmware}). The overcast temperature has to be above the clear one."
                : $"MeteoStation does not support {setting} = {value} (firmware {Firmware})."
                : $"Failed to set {setting} of the MeteoStation to {value}.";
            if (Connected) {
                Notification.ShowError(message);
                ReadConfig();
            }
            // Again once the exception has left the binding, which ignores a change until then
            _ = Task.Run(() => RaisePropertyChanged(setting));
            throw new InvalidOperationException(message);
        }

        public static IList<int> ScanDeviceIds() {
            var list = new List<int>();
            int number = 0;
            int[] ids = new int[MeteoStationSDK.MS_MAX_NUM];
            try {
                if (MeteoStationSDK.MSDeviceScan(out number, ids) == MeteoStationSDK.MS_ERROR_TYPE.MS_SUCCESS) {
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
            if (Connected) {
                // Another polling loop would never end
                return true;
            }
            if (pollingTask?.IsCompleted == false) {
                // Still trying to reconnect
                pollingCts.Cancel();
                try {
                    await pollingTask.ConfigureAwait(false);
                } catch (OperationCanceledException) {
                }
            }

            // Of the last session
            ClearReadings();

            lock (_sdkLock) {
                var result = MeteoStationSDK.MSDeviceOpen(deviceId);
                if (result != MeteoStationSDK.MS_ERROR_TYPE.MS_SUCCESS) {
                    Logger.Error($"{Name}: connecting failed: {result}");
                    Connected = false;
                    return Connected;
                }
            }

            // Try get SDK version
            try {
                var ver = new StringBuilder(MeteoStationSDK.MS_VERSION_LEN);
                lock (_sdkLock) {
                    if (MeteoStationSDK.MSGetSDKVersion(ver) == MeteoStationSDK.MS_ERROR_TYPE.MS_SUCCESS) {
                        DriverVersion = ver.ToString();
                    } else {
                        DriverVersion = "unknown";
                    }
                }
            } catch (Exception ex) {
                Notification.ShowError($"{ex.Message}");
                DriverVersion = "error";
            }

            ReadVersion();
            ReadConfig();
            ReadPort();

            _consecutiveStatusFailures = 0;
            _lossReported = false;
            Connected = true;

            // Not linked to token: the host keeps it, and a late cancel of the connect would
            // end the polling while the device stays connected with frozen values
            pollingCts = new CancellationTokenSource();
            var pollingToken = pollingCts.Token;
            pollingTask = Task.Run(() => Poll(pollingToken), pollingToken);

            if(Connected) {
                PINS.ConnectedMeteoStation = this;
            }

            return Connected;
        }

        private void ReadVersion() {
            try {
                MeteoStationSDK.MS_VERSION version = new MeteoStationSDK.MS_VERSION();
                lock (_sdkLock) {
                    if (MeteoStationSDK.MSDeviceGetVersion(deviceId, out version) == MeteoStationSDK.MS_ERROR_TYPE.MS_SUCCESS) {
                        // UUID
                        _uniqueId = version.uuid;

                        // Firmware
                        uint major = (version.firmware >> 10) & 0x3F;
                        uint minor = (version.firmware >> 5) & 0x1F;
                        uint patch = version.firmware & 0x1F;
                        _firmware = $"{major}.{minor}.{patch}";

                        OnPropertyChanged(nameof(UniqueId));
                        OnPropertyChanged(nameof(Firmware));
                    }
                }
            } catch (Exception ex) {
                Notification.ShowError($"{ex.Message}");
                DriverVersion = "error";
            }
        }

        private void ReadPort() {
            port = null;
            try {
                var name = new StringBuilder(MeteoStationSDK.MS_PORT_LEN);
                lock (_sdkLock) {
                    if (MeteoStationSDK.MSDeviceGetPort(deviceId, name) == MeteoStationSDK.MS_ERROR_TYPE.MS_SUCCESS) {
                        port = name.ToString();
                    }
                }
            } catch (EntryPointNotFoundException) {
                // Not on Windows
            }
        }

        private void ReadConfig() {
            try {
                MeteoStationSDK.MS_DEVICE_CONFIG config = new MeteoStationSDK.MS_DEVICE_CONFIG();
                lock (_sdkLock) {
                    if (MeteoStationSDK.MSDeviceGetConfig(deviceId, ref config) == MeteoStationSDK.MS_ERROR_TYPE.MS_SUCCESS) {
                        UpdateFromConfig(config);
                    }
                }
            } catch (Exception ex) {
                Notification.ShowError($"{ex.Message}");
            }
        }

        private async Task Poll(CancellationToken token) {
            while (!token.IsCancellationRequested) {
                try {
                    lock (_sdkLock) {
                        if (MeteoStationSDK.MSDeviceGetStatus(deviceId, out var status) == MeteoStationSDK.MS_ERROR_TYPE.MS_SUCCESS) {
                            _consecutiveStatusFailures = 0;
                            UpdateFromStatus(status);
                            ReportBack(status, token);

                            if (double.IsNaN(Temperature)) {
                                // Try to fetch from connected PowerBox if available
                                try {
                                    // From its own sensor only, so not from its driver: without a sensor
                                    // that shows the weather data of the application, which are ours
                                    var powerBox = PINS.ConnectedPowerBox;
                                    if (powerBox?.Connected == true &&
                                        PowerBoxSDK.PBGetStatus(powerBox.DeviceId, out var box) == PowerBoxSDK.PB_ERROR_TYPE.PB_SUCCESS &&
                                        box.extSensor == 0 && Reading(box.temperature) is var boxTemperature && !double.IsNaN(boxTemperature)) {
                                        _temperature = Math.Round(boxTemperature, 1);
                                        _humidity = Math.Round(Reading(box.humidity), 1);
                                        _dewPoint = Math.Round(Reading(box.dewPoint), 1);
                                        OnPropertyChanged(nameof(Temperature));
                                        OnPropertyChanged(nameof(Humidity));
                                        OnPropertyChanged(nameof(DewPoint));
                                        Logger.Trace("Fetched environment data from PowerBox.");
                                    }
                                } catch (Exception ex) {
                                    Logger.Trace($"Unable to fetch PowerBox data: {ex.Message}");
                                }
                            }
                        } else {
                            // The SDK has nothing current
                            _consecutiveStatusFailures++;
                            ClearReadings();
                        }
                    }
                } catch (Exception ex) {
                    _consecutiveStatusFailures++;
                    Logger.Error($"Error polling device status: {ex}");
                    try {
                        ClearReadings();
                    } catch (Exception inner) {
                        // The readings are gone, a listener to the change failed
                        Logger.Error($"Error clearing the readings: {inner.Message}");
                    }
                }

                try {
                    if (_consecutiveStatusFailures >= MaxConsecutiveStatusFailures && !await Reconnect(token).ConfigureAwait(false)) {
                        break;
                    }
                } catch (OperationCanceledException) {
                    break;
                } catch (Exception ex) {
                    // Whatever it is, the polling must go on: without it the device would not come back
                    Logger.Error($"{Name}: error reconnecting: {ex}");
                }

                try {
                    await Task.Delay(1000, token).ConfigureAwait(false);
                } catch (OperationCanceledException) {
                    break;
                }
            }
        }

        // After a loss, the device is connected again once it sends readings: opening it also works
        // if it only answers. The user is told only with a temperature. With a broken sensor for it,
        // the SDK reports a loss every 5 minutes, although the sky readings go on, and each would be
        // shown otherwise.
        private void ReportBack(MeteoStationSDK.MS_DEVICE_STATUS status, CancellationToken token) {
            if (token.IsCancellationRequested) {
                return;
            }
            bool environment = !double.IsNaN(Reading(status.temperature));
            if (!Connected && (environment || !double.IsNaN(Reading(status.skyTemperature)) || !double.IsNaN(Reading(status.skyBrightness)))) {
                Logger.Info($"{Name}: connected again.");
                Connected = true;
            }
            if (_lossReported && environment) {
                _lossReported = false;
                Notification.ShowInformation($"{Name} is connected again.");
            }
        }

        // Called from within the polling loop when the device stops responding, e.g. after a USB
        // dropout. Not connected for the application meanwhile, so that alarms and triggers notice
        // it, but tries until the device is back. The application goes on asking, and sees it then.
        // Returns false if it cannot come back.
        private async Task<bool> Reconnect(CancellationToken token) {
            Logger.Error($"{Name}: no response for {_consecutiveStatusFailures} consecutive polls, reconnecting.");
            Connected = false;
            if (!_lossReported) {
                _lossReported = true;
                Notification.ShowWarning($"{Name} stopped responding, reconnecting.");
            }
            ClearReadings();

            var delay = ReconnectDelay;
            while (true) {
                token.ThrowIfCancellationRequested();

                var result = MeteoStationSDK.MS_ERROR_TYPE.MS_ERROR_COMMUNICATION;
                try {
                    lock (_sdkLock) {
                        // The SDK checks that the device it opens is still the one the id stands for,
                        // this checks that the id still stands for ours
                        result = IsOurs(deviceId)
                            ? MeteoStationSDK.MSDeviceOpen(deviceId)
                            : MeteoStationSDK.MS_ERROR_TYPE.MS_ERROR_INVALID_ID;
                    }
                } catch (Exception ex) {
                    Logger.Error($"{Name}: error reconnecting: {ex.Message}");
                }

                if (result == MeteoStationSDK.MS_ERROR_TYPE.MS_SUCCESS) {
                    _consecutiveStatusFailures = 0;
                    ReadVersion();
                    ReadConfig();
                    Logger.Info($"{Name}: opened again, waiting for readings.");
                    return true;
                }
                if (result == MeteoStationSDK.MS_ERROR_TYPE.MS_ERROR_INVALID_ID) {
                    // A device scan dropped it while it was unplugged: it gets a new id once it is back
                    if (string.IsNullOrEmpty(port)) {
                        Logger.Error($"{Name}: removed by a device scan. Treating device as disconnected.");
                        Notification.ShowError($"{Name} was not found any more and was disconnected.");
                        HandleDeviceLost();
                        return false;
                    }
                    if (FindAgain()) {
                        continue;
                    }
                }

                Logger.Debug($"{Name}: reconnecting failed: {result}, next try in {delay.TotalSeconds} s");
                await Task.Delay(delay, token).ConfigureAwait(false);
                delay = delay * 2 < MaxReconnectDelay ? delay * 2 : MaxReconnectDelay;
            }
        }

        // False also if the id is not known any more
        private bool IsOurs(int id) =>
            MeteoStationSDK.MSDeviceGetVersion(id, out var version) == MeteoStationSDK.MS_ERROR_TYPE.MS_SUCCESS &&
            version.uuid == UniqueId;

        // Looks for the device in its USB socket and takes over its new id
        private bool FindAgain() {
            try {
                lock (_sdkLock) {
                    if (MeteoStationSDK.MSDeviceScanPort(port, out int id) != MeteoStationSDK.MS_ERROR_TYPE.MS_SUCCESS) {
                        return false;
                    }
                    if (!IsOurs(id)) {
                        Logger.Debug($"{Name}: another MeteoStation is plugged in at {port}");
                        return false;
                    }
                    deviceId = id;
                }
                Logger.Info($"{Name}: found again at {port}");
                return true;
            } catch (Exception ex) {
                Logger.Error($"{Name}: error looking for the device: {ex.Message}");
                return false;
            }
        }

        public void Disconnect() {
            try {
                pollingCts?.Cancel();
                try {
                    // Wait for the polling task to fully stop before closing the device,
                    // otherwise in-flight status calls race the close and operate on a
                    // closed (and possibly reused) device id.
                    pollingTask?.Wait();
                } catch { }

                lock (_sdkLock) {
                    MeteoStationSDK.MSDeviceClose(deviceId);
                }
            } catch { } finally {
                if (PINS.ConnectedMeteoStation == this) {
                    PINS.ConnectedMeteoStation = null;
                }
                Connected = false;
                ClearReadings();
            }
        }

        // Called from within the polling loop itself when the device is gone.
        // Unlike Disconnect(), this must not cancel/wait on pollingTask - that would
        // deadlock since we are running on that very task.
        private void HandleDeviceLost() {
            try {
                lock (_sdkLock) {
                    MeteoStationSDK.MSDeviceClose(deviceId);
                }
            } catch { } finally {
                if (PINS.ConnectedMeteoStation == this) {
                    PINS.ConnectedMeteoStation = null;
                }
                Connected = false;
                ClearReadings();
            }
        }

        public void Dispose() {
            Disconnect();
            pollingCts?.Dispose();
        }

        private void UpdateFromStatus(MeteoStationSDK.MS_DEVICE_STATUS status) {
            _temperature = Reading(status.temperature);
            _humidity = Reading(status.humidity);
            _dewPoint = Reading(status.dewPoint);
            _skyTemperature = Reading(status.skyTemperature);
            _cloudCover = Reading(status.cloudCover);
            _skyBrightness = Reading(status.skyBrightness);
            _skyQuality = Reading(status.skyQuality);

            // Uptime formatting
            int days = status.upTime / 86400;
            status.upTime %= 86400;

            int hours = status.upTime / 3600;
            status.upTime %= 3600;

            int minutes = status.upTime / 60;
            int seconds = status.upTime % 60;

            _upTimeFormatted = $"{days} days, {hours} hours, {minutes} min, {seconds} sec";

            OnPropertyChanged(nameof(UpTimeFormatted));
            RaiseReadingsChanged();
        }

        private static double Reading(float value) => value == MeteoStationSDK.MS_NO_DATA ? double.NaN : value;

        // NaN means "no value" to the application, an old reading would look current
        private void ClearReadings() {
            lock (_sdkLock) {
                _temperature = double.NaN;
                _humidity = double.NaN;
                _dewPoint = double.NaN;
                _skyTemperature = double.NaN;
                _cloudCover = double.NaN;
                _skyBrightness = double.NaN;
                _skyQuality = double.NaN;
                _upTimeFormatted = string.Empty;
            }
            OnPropertyChanged(nameof(UpTimeFormatted));
            RaiseReadingsChanged();
        }

        private void RaiseReadingsChanged() {
            OnPropertyChanged(nameof(Temperature));
            OnPropertyChanged(nameof(Humidity));
            OnPropertyChanged(nameof(DewPoint));
            OnPropertyChanged(nameof(SkyTemperature));
            OnPropertyChanged(nameof(CloudCover));
            OnPropertyChanged(nameof(SkyBrightness));
            OnPropertyChanged(nameof(SkyQuality));
        }

        private void UpdateFromConfig(MeteoStationSDK.MS_DEVICE_CONFIG config) {
            _updateRate = config.updateRate;
            _temperatureOffset = config.temperatureOffset;
            _humidityOffset = config.humidityOffset;
            _luxScalingFactor = config.luxScaling;
            _cloudK1 = config.cloudK1;
            _cloudK2 = config.cloudK2;
            _cloudK3 = config.cloudK3;
            _cloudK4 = config.cloudK4;
            _cloudK5 = config.cloudK5;
            _cloudK6 = config.cloudK6;
            _cloudK7 = config.cloudK7;
            _cloudCTO = config.cloudTemperatureOvercast;
            _cloudCTC = config.cloudTemperatureClear;
            _cloudCFP = config.cloudFlagPercent;

            OnPropertyChanged(nameof(UpdateRate));
            OnPropertyChanged(nameof(TemperatureOffset));
            OnPropertyChanged(nameof(HumidityOffset));
            OnPropertyChanged(nameof(LuxScalingFactor));
            OnPropertyChanged(nameof(CloudK1));
            OnPropertyChanged(nameof(CloudK2));
            OnPropertyChanged(nameof(CloudK3));
            OnPropertyChanged(nameof(CloudK4));
            OnPropertyChanged(nameof(CloudK5));
            OnPropertyChanged(nameof(CloudK6));
            OnPropertyChanged(nameof(CloudK7));
            OnPropertyChanged(nameof(CloudTemperatureOvercast));
            OnPropertyChanged(nameof(CloudTemperatureClear));
            OnPropertyChanged(nameof(CloudFlagPercent));
        }

        private bool _isEnabledUI = true;

        public bool IsEnabledUI {
            get => _isEnabledUI;
            set {
                if (_isEnabledUI != value) {
                    _isEnabledUI = value;
                    RaisePropertyChanged();
                    ((AsyncRelayCommand)RebootCommand).NotifyCanExecuteChanged();
                    ((AsyncRelayCommand)ResetCommand).NotifyCanExecuteChanged();
                }
            }
        }

        private Task Reboot() => RestartDevice(MeteoStationSDK.MSDeviceRestart, "reboot");

        private Task Reset() => RestartDevice(MeteoStationSDK.MSDeviceFactoryReset, "reset");

        // The device resumes its telemetry after a restart and the SDK then reads its config again,
        // so the connection stays open
        private async Task RestartDevice(Func<int, MeteoStationSDK.MS_ERROR_TYPE> command, string action) {
            // Disable UI
            IsEnabledUI = false;

            try {
                if (!Connected) {
                    Notification.ShowError($"Failed to {action} MeteoStation device: it is not connected.");
                    return;
                }
                var session = pollingCts;

                // Right after connecting there is no up time yet, or one too short to tell the
                // restart by
                var elapsed = Stopwatch.StartNew();
                while ((GetUpTime() ?? 0) < MinUpTime && elapsed.Elapsed < UpTimeTimeout) {
                    await Task.Delay(250);
                    if (!Connected || pollingCts != session) {
                        return;
                    }
                }
                int upTime = GetUpTime() ?? 0;
                elapsed.Restart();

                MeteoStationSDK.MS_ERROR_TYPE result;
                lock (_sdkLock) {
                    result = command(deviceId);
                }
                if (result != MeteoStationSDK.MS_ERROR_TYPE.MS_SUCCESS) {
                    Notification.ShowError($"Failed to {action} MeteoStation device.");
                    Logger.Error($"{Name}: failed to {action} device: {result}");
                    return;
                }

                ClearReadings();

                // Restarted once a new up time lags behind the time that passed. An old one that
                // just does not change any more does not count.
                bool restarted = false;
                int last = upTime;
                while (!restarted && elapsed.Elapsed < RestartTimeout) {
                    await Task.Delay(500);
                    if (!Connected || pollingCts != session) {
                        // Disconnected meanwhile
                        return;
                    }
                    int current = GetUpTime() ?? last;
                    restarted = current != last && current + 3 <= upTime + elapsed.Elapsed.TotalSeconds;
                    last = current;
                }
                if (!restarted) {
                    Notification.ShowError($"MeteoStation device did not come back after the {action}.");
                    Logger.Error($"{Name}: no restart seen within {RestartTimeout.TotalSeconds} s after the {action}");
                    return;
                }

                // Give the SDK time to read the config
                await Task.Delay(1000);
                ReadConfig();
                Logger.Info($"{Name}: {action} done after {elapsed.Elapsed.TotalSeconds:F0} s");
            } catch (Exception ex) {
                Notification.ShowError($"Error during {action}: {ex.Message}");
                Logger.Error($"Error during {action}: {ex}");
            } finally {
                // Enable UI
                IsEnabledUI = true;
                RaiseAllPropertiesChanged();
            }
        }

        private int? GetUpTime() {
            lock (_sdkLock) {
                return MeteoStationSDK.MSDeviceGetStatus(deviceId, out var status) == MeteoStationSDK.MS_ERROR_TYPE.MS_SUCCESS
                    ? status.upTime
                    : null;
            }
        }

        public ICommand RebootCommand { get; private set; }
        public ICommand ResetCommand { get; private set; }

        #region Unsupported

        public double Pressure => double.NaN;
        public double RainRate => double.NaN;
        public double StarFWHM => double.NaN;
        public double WindDirection => double.NaN;
        public double WindGust => double.NaN;
        public double WindSpeed => double.NaN;

        public double AveragePeriod {
            get => double.NaN;
            set { }
        }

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
