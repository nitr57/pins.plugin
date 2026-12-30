using NINA.Equipment.Interfaces;
using NINA.Equipment.Interfaces.ViewModel;
using System.Collections.Generic;
using System.ComponentModel.Composition;

namespace NINA.PINS.Drivers
{
    [Export(typeof(IEquipmentProvider))]
    [method: ImportingConstructor]
    public class FlatDeviceProvider() : IEquipmentProvider<IFlatDevice>
    {
        public string Name => "PINS.FlatDevice";

        public IList<IFlatDevice> GetEquipment()
        {
            var devices = new List<IFlatDevice>();

            // The flat device piggybacks on the PWM port of an already-connected PowerBox,
            // so it can only ever connect successfully once that PowerBox is connected.
            // Scanning for un-connected PowerBox device ids here would just add dead-end
            // entries that always fail to connect. Some PowerBoxes have no PWM port.
            var powerBox = PINS.ConnectedPowerBox;
            if (powerBox?.Connected == true && powerBox.ActualPWMPortCount > 0)
            {
                devices.Add(new FlatDeviceDriver(powerBox.DeviceId, powerBox.Id));
            }

            return devices;
        }
    }
}