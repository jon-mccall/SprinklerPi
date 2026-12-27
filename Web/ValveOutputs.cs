using System.Device.Gpio;
using System.Device.Gpio.Drivers;

namespace SprinklerWeb;

internal interface IValveOutputs : IDisposable
{
    // BCM numbers in zone order, matching the UWP controller and RelayTest.
    static ReadOnlySpan<int> Pins => [6, 5, 25, 24, 23, 22, 18, 17, 12, 13, 19, 26, 16, 20, 21];
    void Set(int zone, bool on);
}

internal sealed class SimulatedOutputs : IValveOutputs
{
    private readonly bool[] outputs = new bool[IValveOutputs.Pins.Length];

    public void Set(int zone, bool on) => outputs[zone - 1] = on;
    public void Dispose() { }
}

internal sealed class PiOutputs : IValveOutputs
{
    private readonly GpioController gpio;

    public PiOutputs()
    {
        if (!OperatingSystem.IsLinux() ||
            !File.ReadAllText("/proc/device-tree/model").StartsWith("Raspberry Pi 2 Model B", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Live mode requires a Raspberry Pi 2B.");
        }

        // Trixie can return both gpiochip0 and its alias gpiochip4.
        var header = LibGpiodV2Driver.GetAvailableChips()
            .OrderBy(chip => chip.Id)
            .DistinctBy(chip => chip.Name)
            .Single(chip => chip.Label == "pinctrl-bcm2835" && chip.NumLines == 54);
        gpio = new GpioController(new LibGpiodV2Driver(header));
        try
        {
            foreach (int pin in IValveOutputs.Pins)
            {
                gpio.OpenPin(pin, PinMode.Output, PinValue.High);
            }
        }
        catch
        {
            gpio.Dispose();
            throw;
        }
    }

    public void Set(int zone, bool on)
    {
        gpio.Write(IValveOutputs.Pins[zone - 1], on ? PinValue.Low : PinValue.High);
    }

    public void Dispose() => gpio.Dispose();
}
