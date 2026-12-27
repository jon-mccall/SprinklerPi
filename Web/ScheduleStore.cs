using System.Text.Json;
using System.Text.Json.Serialization;

namespace SprinklerWeb;

internal enum RunInterval { OddDays, EvenDays, EveryDay, SpecificDaysOfWeek }
internal record Zone(int Id, string Name, bool IsEnabled);

internal record WateringProgram(int Id, string Name, bool IsEnabled, RunInterval ProgramRunSpec,
    DayOfWeek[] ProgramRunDays, int StartHour, int StartMinute, int[] ZoneTimes)
{
    public bool Due(DateTime minute)
    {
        return IsEnabled && minute.Hour == StartHour && minute.Minute == StartMinute &&
            ProgramRunSpec switch
            {
                RunInterval.OddDays => minute.Day % 2 == 1,
                RunInterval.EvenDays => minute.Day % 2 == 0,
                RunInterval.EveryDay => true,
                RunInterval.SpecificDaysOfWeek => ProgramRunDays.Contains(minute.DayOfWeek),
                _ => false
            };
    }
}

internal record SprinklerSetup(Zone[] ZoneList, WateringProgram[] Programs,
    bool AutomaticEnabled = false, string Revision = "", DateTimeOffset? AutomaticPausedUntil = null)
{
    public bool AutomaticPaused(DateTimeOffset now) => AutomaticEnabled && AutomaticPausedUntil > now;

    public static SprinklerSetup Empty() => new(
        Enumerable.Range(1, IValveOutputs.Pins.Length).Select(i => new Zone(i, $"Zone {i}", true)).ToArray(), []);

    public SprinklerSetup Validate()
    {
        int count = IValveOutputs.Pins.Length;
        if (ZoneList == null || ZoneList.Length != count || ZoneList.Any(z => z == null ||
            z.Id < 1 || z.Id > count || !ValidName(z.Name)) || ZoneList.DistinctBy(z => z.Id).Count() != count)
        {
            throw new InvalidDataException("Provide zones 1–15 exactly once, with names of 1–60 characters.");
        }

        if (Programs == null || Programs.Length > 100 || Programs.Any(p => p == null || p.Id < 1 ||
            !ValidName(p.Name)) || Programs.DistinctBy(p => p.Id).Count() != Programs.Length)
        {
            throw new InvalidDataException("Use up to 100 programs with unique positive IDs and names of 1–60 characters.");
        }
        foreach (var p in Programs)
        {
            if (!Enum.IsDefined(p.ProgramRunSpec) || p.StartHour is < 0 or > 23 || p.StartMinute is < 0 or > 59 ||
                p.ProgramRunDays == null || p.ProgramRunDays.Any(day => !Enum.IsDefined(day)) ||
                (p.ProgramRunSpec == RunInterval.SpecificDaysOfWeek && p.ProgramRunDays.Length == 0))
            {
                throw new InvalidDataException($"Check the start time and days for {p.Name}.");
            }
            if (p.ZoneTimes == null || p.ZoneTimes.Length != count || p.ZoneTimes.Any(t => t is < 0 or > 60))
            {
                throw new InvalidDataException($"Enter 0–60 whole minutes for each of the 15 zones in {p.Name}.");
            }
        }
        return this with { ZoneList = ZoneList.OrderBy(z => z.Id).ToArray() };
    }

    private static bool ValidName(string name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 60;
}

internal sealed class ScheduleStore
{
    // Accept numeric UWP enums and text names. Export numbers for older clients.
    private static readonly JsonSerializerOptions reader = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string path;
    private readonly string checkpoint;
    public SprinklerSetup Setup { get; private set; }
    public DateTime LastSlot { get; private set; }
    public bool Live { get; }
    public bool ClockReady => !Live || File.Exists("/run/systemd/timesync/synchronized");

    public ScheduleStore(string directory, bool live)
    {
        Live = live;
        Directory.CreateDirectory(directory);
        path = Path.Combine(directory, "SprinklerSetup.json");
        checkpoint = Path.Combine(directory, "last-slot.json");
        Setup = File.Exists(path)
            ? Parse(File.ReadAllText(path)).Validate()
            : SprinklerSetup.Empty();
        if (File.Exists(checkpoint))
        {
            LastSlot = JsonSerializer.Deserialize<DateTime>(File.ReadAllText(checkpoint));
        }
    }

    public static SprinklerSetup Parse(string json) =>
        JsonSerializer.Deserialize<SprinklerSetup>(json, reader) ??
            throw new InvalidDataException("Expected a SprinklerSetup object.");

    public static SprinklerSetup Import(string json)
    {
        var setup = Parse(json);
        if (setup.Programs == null || setup.Programs.Any(p => p == null))
        {
            throw new InvalidDataException("Expected an array of programs.");
        }

        // Some UWP exports reused ID 1 and omitted the weekday array for daily runs.
        var reserved = setup.Programs.Select(p => p.Id).ToHashSet();
        HashSet<int> seen = [];
        int candidate = 1;
        foreach (var (index, p) in setup.Programs.Index())
        {
            int id = p.Id;
            if (!seen.Add(id))
            {
                while (reserved.Contains(candidate)) candidate++;
                id = candidate++;
            }
            setup.Programs[index] = p with { Id = id, ProgramRunDays = p.ProgramRunDays ?? [] };
        }
        return setup with { AutomaticEnabled = false, AutomaticPausedUntil = null };
    }

    public void Save(SprinklerSetup setup)
    {
        var next = setup.Validate() with { Revision = Guid.NewGuid().ToString("N") };
        if (File.Exists(path))
        {
            File.Copy(path, path + ".bak", true);
        }
        Write(path, next);
        Setup = next;
    }

    // Commit the slot before opening a valve, including skipped or conflicting starts.
    public void MarkSlot(DateTime slot)
    {
        Write(checkpoint, slot);
        LastSlot = slot;
    }

    private static void Write<T>(string destination, T value)
    {
        string temp = destination + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, value);
            stream.Flush(true);
        }
        File.Move(temp, destination, true);
    }
}
