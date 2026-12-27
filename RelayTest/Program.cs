using System.Device.Gpio;
using System.Device.Gpio.Drivers;
using System.Runtime.InteropServices;

// BCM numbers in zone order from SprinklerValveController.InitPins().
int[] zonePins = [6, 5, 25, 24, 23, 22, 18, 17, 12, 13, 19, 26, 16, 20, 21];
Console.WriteLine($"{RuntimeInformation.FrameworkDescription} {RuntimeInformation.ProcessArchitecture}");

if (args is ["map"])
{
    for (int i = 0; i < zonePins.Length; i++)
    {
        Console.WriteLine($"Zone {i + 1} -> BCM {zonePins[i]}");
    }
    return 0;
}

int zone = 0;
if (args is not ([] or ["probe"]) &&
    !(args is ["pulse", var number, "--valve-power-disconnected"] &&
      int.TryParse(number, out zone) && zone >= 1 && zone <= zonePins.Length))
{
    Console.Error.WriteLine("Usage: RelayTest [probe | map | pulse <1-15> --valve-power-disconnected]");
    return 2;
}

if (!OperatingSystem.IsLinux())
{
    Console.Error.WriteLine("Run this test on the Pi. Use 'map' to inspect assignments on a PC.");
    return 1;
}

try
{
    string model = File.ReadAllText("/proc/device-tree/model").TrimEnd('\0', '\n');
    Console.WriteLine(model);
    Console.WriteLine($"libgpiod {LibGpiodV2Driver.GetApiVersion()}");
    // Trixie may expose gpiochip4 as an alias for gpiochip0. Both report
    // the same kernel name. Prefer the original, lower-numbered device.
    var chips = LibGpiodV2Driver.GetAvailableChips()
        .OrderBy(c => c.Id)
        .DistinctBy(c => c.Name)
        .ToArray();
    foreach (var chip in chips)
    {
        Console.WriteLine($"{chip.Name} [{chip.Label}] ({chip.NumLines} lines)");
    }

    var headers = chips.Where(c => c.Label == "pinctrl-bcm2835" && c.NumLines == 54).ToArray();
    if (!model.StartsWith("Raspberry Pi 2 Model B", StringComparison.Ordinal) || headers.Length != 1)
    {
        Console.Error.WriteLine($"Expected a Pi 2B with one matching GPIO chip. Found {headers.Length}. No pins requested.");
        return 1;
    }

    using var gpio = new GpioController(new LibGpiodV2Driver(headers[0]));
    if (zone == 0)
    {
        Console.WriteLine("Pi 2B GPIO controller detected. No pins requested.");
        return 0;
    }

    int pin = zonePins[zone - 1];
    Console.WriteLine($"Testing zone {zone}, BCM {pin}. Active-low relay, 500 ms.");
    using var stop = new ManualResetEventSlim();
    void Cancel(PosixSignalContext context)
    {
        context.Cancel = true;
        stop.Set();
    }

    using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Cancel);
    using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Cancel);
    using var hangup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, Cancel);
    gpio.OpenPin(pin, PinMode.Output, PinValue.High);
    try
    {
        if (!stop.Wait(500))
        {
            gpio.Write(pin, PinValue.Low);
            stop.Wait(500);
        }
    }
    finally
    {
        gpio.Write(pin, PinValue.High);
    }

    Console.WriteLine(stop.IsSet ? "Interrupted. HIGH requested." : "Pulse finished. HIGH requested.");
    return stop.IsSet ? 1 : 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.GetBaseException().Message);
    Console.Error.WriteLine("Keep valve power disconnected. Check gpiodetect, permissions and line ownership.");
    return 1;
}
