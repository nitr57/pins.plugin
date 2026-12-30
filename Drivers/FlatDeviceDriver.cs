using Accord;
using NINA.Core.Utility;
using NINA.Core.Utility.Notification;
using NINA.Equipment.Interfaces;
using NINA.PINS.Equipment;
using NINA.PINS.SDK;
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace NINA.PINS.Drivers
{
    public class FlatDeviceDriver : BaseINPC, IFlatDevice, IDisposable
    {
        public FlatDeviceDriver(int uniqueId, string serial)
        {
            Id = serial;
            deviceId = uniqueId;
            Name = $"PINS.FlatDevice.{deviceId} ({serial})";
            DriverInfo = $"Serial {serial}";
        }

        private readonly int deviceId;

        public string Name { get; }

        public string DisplayName => Name;

        public string Category => "PI'N'Stars device";

        public string Description => "PI'N'Stars FlatDevice";

        public string DriverInfo { get; }

        public string DriverVersion { get; private set; }

        private bool _connected;

        // Stays true without the PowerBox: N.I.N.A.'s flat instructions skip the light of a panel
        // that is not connected and expose anyway. This way they try to switch it on, and that fails visibly.
        public bool Connected { get => _connected; private set => SetProperty(ref _connected, value); }

        public IList<string> SupportedActions => new List<string>();

        public bool HasSetupDialog => false;

        public string Id { get; }

        private string _uniqueId = string.Empty;
        public string UniqueId => _uniqueId;

        public CoverState CoverState => CoverState.NotPresent;

        // The flat device piggybacks on the PowerBox's PWM port. That PowerBox can disconnect
        // (or be replaced by a different instance) at any time, also between two reads. So every
        // access must read this once and check it for null.
        private PowerBoxDriver PowerBox
        {
            get
            {
                var powerBox = PINS.ConnectedPowerBox;
                return powerBox?.Connected == true && powerBox.Id == Id && powerBox.ActualPWMPortCount > 0 ? powerBox : null;
            }
        }

        private PowerBoxDriver RequirePowerBox(string action)
        {
            var powerBox = PowerBox;
            if (powerBox == null)
            {
                string message = $"Cannot set {action}: PINS PowerBox is not connected.";
                Logger.Error(message);
                // Also shown: callers that do not await the write (e.g. the
                // Advanced API) never observe the exception
                Notification.ShowError(message);
                throw new InvalidOperationException(message);
            }
            return powerBox;
        }

        private int _maxBrightness;

        // Keeps the last value without the PowerBox: N.I.N.A. limits a brightness to it, and with
        // 0 it would take the unchanged brightness for a success
        public int MaxBrightness
        {
            get
            {
                var powerBox = PowerBox;
                if (powerBox != null)
                {
                    _maxBrightness = powerBox.PWMPorts[0].Resolution;
                }
                return _maxBrightness;
            }
        }

        public int MinBrightness => 0;

        private bool _lightOn;

        // Keeps the last state without the PowerBox: the light may still be on. N.I.N.A. does not call
        // the setter for a state that is reported already, so with "off" it would take dark flats
        // with the light on.
        public bool LightOn
        {
            get
            {
                var powerBox = PowerBox;
                if (powerBox != null)
                {
                    _lightOn = powerBox.PWMPorts[0].Enabled;
                }
                return _lightOn;
            }
            set
            {
                var port = RequirePowerBox("LightOn").PWMPorts[0];
                port.Enabled = value;
                // As the port reports it: a change that failed was taken back
                _lightOn = port.Enabled;
            }
        }

        private const int UnknownBrightness = -1;

        public int Brightness
        {
            // Not the last or any other valid one without the PowerBox: N.I.N.A. does not call the setter
            // for a brightness that is reported already, and the light may have lost its power
            get => PowerBox?.PWMPorts[0].Power ?? UnknownBrightness;
            set
            {
                var port = RequirePowerBox("Brightness").PWMPorts[0];

                // Outside 0 to MaxBrightness the box would get a wrong value (it is cast
                // to the PWM width there, e.g. -5 -> 251 = almost full brightness)
                int max = port.Resolution;
                if (value < 0 || value > max)
                {
                    string message = $"Cannot set Brightness to {value}: valid range is 0 - {max}.";
                    Logger.Error(message);
                    // Also shown: see RequirePowerBox
                    Notification.ShowError(message);
                    throw new System.ArgumentOutOfRangeException(nameof(value), message);
                }

                port.SetPower = value;
            }
        }

        public bool SupportsOpenClose => false;

        public bool SupportsOnOff => true;

        public async Task<bool> Connect(CancellationToken token)
        {
            var powerBox = PowerBox;
            if (powerBox != null)
            {
                // Known before the first command, even if the PowerBox disappears right now
                _maxBrightness = powerBox.PWMPorts[0].Resolution;
                _lightOn = powerBox.PWMPorts[0].Enabled;
                Connected = true;
                return true;
            }

            Logger.Error($"Cannot connect PINS flat device, connect PINS switch first");
            Notification.ShowError($"Cannot connect PINS flat device, connect PINS switch first");
            Connected = false;
            return false;
        }

        public void Disconnect()
        {
            Connected = false;
        }

        public void Dispose()
        {
            Disconnect();
        }

        #region Unsupported

        public Task<bool> Open(CancellationToken ct, int delay = 300)
        {
            throw new NotImplementedException();
        }

        public Task<bool> Close(CancellationToken ct, int delay = 300)
        {
            throw new NotImplementedException();
        }

        public void SendCommandBlind(string command, bool raw = true)
        {
            throw new NotImplementedException();
        }

        public bool SendCommandBool(string command, bool raw = true)
        {
            throw new NotImplementedException();
        }

        public string SendCommandString(string command, bool raw = true)
        {
            throw new NotImplementedException();
        }

        public void SetupDialog()
        {
            throw new NotImplementedException();
        }

        public string Action(string actionName, string actionParameters)
        {
            throw new NotImplementedException();
        }

        public string PortName { get => throw new NotImplementedException(); set => throw new NotImplementedException(); }

        #endregion Unsupported
    }
}