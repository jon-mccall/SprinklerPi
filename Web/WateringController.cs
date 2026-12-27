using System.Text.Json;

namespace SprinklerWeb;

internal sealed class WateringController(IValveOutputs outputs, TimeProvider clock, ScheduleStore store,
    ILogger<WateringController> log) : BackgroundService
{
    private const int SwitchDelay = 5;
    private readonly object gate = new();
    private int activeZone;
    private int duration;
    private long started;
    private bool stopping;
    private bool fault;
    private bool retryOff;
    private bool scheduleFault;
    private DateTime checkedMinute = Minute(clock);
    private WateringProgram? program;
    private int stepZone;
    private int remaining;
    private int pauseSeconds;
    private long pauseStarted;

    private static DateTime Minute(TimeProvider clock)
    {
        var now = clock.GetLocalNow();
        return new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0);
    }

    public static bool ValidZone(int zone) => zone >= 1 && zone <= IValveOutputs.Pins.Length;
    public SprinklerSetup Setup { get { lock (gate) return store.Setup; } }

    private int Left(long start, int seconds) =>
        Math.Max(0, seconds - (int)clock.GetElapsedTime(start).TotalSeconds);

    public record Snapshot(int Zone, int SecondsLeft, int Duration, bool Fault, string? ProgramName,
        int? ProgramId, int Step, int PauseLeft, int SwitchLeft, bool ScheduleFault,
        DateTimeOffset? AutomaticPausedUntil);

    public Snapshot Status()
    {
        lock (gate)
        {
            return new(activeZone, activeZone == 0 ? remaining : Left(started, duration), duration, fault,
                program?.Name, program?.Id, stepZone, pauseSeconds == 0 ? 0 : Left(pauseStarted, pauseSeconds),
                program != null && activeZone == 0 && pauseSeconds == 0 ? Left(started, SwitchDelay) : 0,
                scheduleFault, store.Setup.AutomaticPaused(clock.GetUtcNow()) ? store.Setup.AutomaticPausedUntil : null);
        }
    }

    public IResult Update(JsonElement body, string? expected, string action)
    {
        lock (gate)
        {
            // A schedule hold changes future starts only, even during a run.
            if (action != "schedulePause" && (activeZone != 0 || program != null))
            {
                return Results.Conflict("Stop watering before editing settings.");
            }
            var setup = store.Setup;
            if (expected != null && expected != setup.Revision)
            {
                return Results.Conflict("Settings changed on another device. Reload before editing.");
            }
            try
            {
                var next = action switch
                {
                    "zones" => setup with { ZoneList = body.Deserialize<Zone[]>() ?? [] },
                    "programs" => setup with { Programs = ScheduleStore.Parse(body.GetRawText()).Programs },
                    "automatic" => setup with { AutomaticEnabled = body.GetBoolean() },
                    "schedulePause" => SetSchedulePause(setup, body),
                    _ => ScheduleStore.Import(body.GetRawText())
                };
                next = next.Validate();
                if (!next.AutomaticEnabled || !next.Programs.Any(p => p.IsEnabled))
                {
                    next = next with { AutomaticEnabled = false, AutomaticPausedUntil = null };
                }
                store.Save(next);
                checkedMinute = Minute(clock);
                return Results.Json(store.Setup);
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException or InvalidOperationException)
            {
                return Results.BadRequest(ex is InvalidDataException ? ex.Message : "Invalid sprinkler configuration.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.LogError(ex, "Saving settings failed");
                return Results.Text("Could not save settings. Previous settings remain in effect.", statusCode: 503);
            }
        }
    }

    private SprinklerSetup SetSchedulePause(SprinklerSetup setup, JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Number || !body.TryGetInt32(out int days) || days is < 0 or > 365)
        {
            throw new InvalidDataException("Choose 1–365 whole days, or 0 to resume.");
        }
        if (!setup.AutomaticEnabled)
        {
            throw new InvalidDataException("Automatic watering is off.");
        }
        if (days > 0 && !store.ClockReady)
        {
            throw new InvalidDataException("Wait for the controller clock to synchronize.");
        }
        if (days == 0) return setup with { AutomaticPausedUntil = null };

        // Count local calendar dates. The UTC offset can change before the target midnight.
        var zone = clock.LocalTimeZone;
        var midnight = clock.GetLocalNow().Date.AddDays(days);
        // Some time zones skip or repeat midnight. Use the first valid local minute.
        while (zone.IsInvalidTime(midnight)) midnight = midnight.AddMinutes(1);
        var offset = zone.IsAmbiguousTime(midnight)
            ? zone.GetAmbiguousTimeOffsets(midnight).Max()
            : zone.GetUtcOffset(midnight);
        return setup with { AutomaticPausedUntil = new DateTimeOffset(midnight, offset).ToUniversalTime() };
    }

    public IResult Start(int zone, int seconds)
    {
        if (!ValidZone(zone) || seconds is < 1 or > 3600)
        {
            return Results.BadRequest("Choose a zone from 1 to 15 and a duration from 1 to 3600 seconds.");
        }
        lock (gate)
        {
            if (fault || stopping) return Unavailable();
            if (program != null || !store.Setup.ZoneList[zone - 1].IsEnabled)
            {
                return Results.Conflict("Program running or zone disabled.");
            }
            if (activeZone != 0)
            {
                return activeZone == zone ? Results.Text("ON") : Results.Conflict("Stop the active zone first.");
            }
            return TurnOn(zone, seconds) ? Results.Text("ON") : Unavailable();
        }
    }

    private bool TurnOn(int zone, int seconds)
    {
        started = clock.GetTimestamp();
        try
        {
            outputs.Set(zone, true);
        }
        catch (Exception ex)
        {
            fault = true;
            CancelRun();
            log.LogError(ex, "Failed to start zone {Zone}", zone);
            return false;
        }
        activeZone = zone;
        duration = seconds;
        log.LogInformation("Started zone {Zone} for {Seconds} seconds", zone, seconds);
        return true;
    }

    public IResult StartProgram(int id)
    {
        lock (gate)
        {
            if (fault || stopping) return Unavailable();
            if (activeZone != 0 || program != null) return Results.Conflict("Already watering.");
            var selected = store.Setup.Programs.FirstOrDefault(p => p.Id == id);
            if (selected == null) return Results.NotFound();
            program = selected;
            if (!SelectNext()) return Results.Conflict("Set minutes for at least one enabled zone.");
            return TurnOn(stepZone, remaining) ? Results.Ok() : Unavailable();
        }
    }

    private bool SelectNext()
    {
        while (program != null && stepZone < program.ZoneTimes.Length)
        {
            stepZone++;
            remaining = program.ZoneTimes[stepZone - 1] * 60;
            if (remaining > 0 && store.Setup.ZoneList[stepZone - 1].IsEnabled) return true;
        }
        ClearProgram();
        return false;
    }

    private void ClearProgram()
    {
        program = null;
        stepZone = remaining = pauseSeconds = 0;
    }

    public IResult Next()
    {
        lock (gate)
        {
            if (program == null || activeZone == 0) return Results.Conflict("No running program zone.");
            Advance();
            return fault ? Unavailable() : Results.Ok();
        }
    }

    private void Advance()
    {
        AllOff();
        if (!fault && SelectNext())
        {
            started = clock.GetTimestamp();
        }
    }

    public IResult Pause(int minutes)
    {
        if (minutes is < 1 or > 1440) return Results.BadRequest("Pause for 1–1440 minutes.");
        lock (gate)
        {
            if (program == null || activeZone == 0) return Results.Conflict("No running program zone.");
            remaining = Left(started, duration);
            if (remaining == 0) return Results.Conflict("Zone just finished.");
            AllOff();
            if (fault) return Unavailable();
            pauseSeconds = minutes * 60;
            pauseStarted = clock.GetTimestamp();
            return Results.Ok();
        }
    }

    public IResult Resume()
    {
        lock (gate)
        {
            if (pauseSeconds == 0) return Results.Conflict("No paused program.");
            pauseSeconds = 0;
            return TurnOn(stepZone, remaining) ? Results.Ok() : Unavailable();
        }
    }

    public IResult Stop(int? zone = null, bool manualOnly = false)
    {
        lock (gate)
        {
            if (zone.HasValue && !ValidZone(zone.Value)) return Results.BadRequest("Invalid zone.");
            if (manualOnly && program != null)
            {
                return Results.Conflict("A program is running. Use the program controls to stop it.");
            }
            if (zone == null || zone == activeZone || zone == stepZone || fault)
            {
                checkedMinute = Minute(clock);
                CancelRun();
            }
            return retryOff ? Unavailable() : Results.Text("OFF");
        }
    }

    private void CancelRun()
    {
        ClearProgram();
        AllOff();
    }

    private static IResult Unavailable() => Results.Text(
        "Controller unavailable. Check the outputs and service log.", statusCode: 503);

    private void AllOff()
    {
        bool failed = false;
        for (int zone = 1; zone <= IValveOutputs.Pins.Length; zone++)
        {
            try
            {
                outputs.Set(zone, false);
            }
            catch (Exception ex)
            {
                failed = true;
                if (!retryOff) log.LogError(ex, "Could not turn off zone {Zone}", zone);
            }
        }
        fault |= failed;
        retryOff = failed;
        if (fault) ClearProgram();
        if (!failed)
        {
            if (activeZone != 0) log.LogInformation("Stopped zone {Zone}", activeZone);
            activeZone = duration = 0;
        }
    }

    private void CheckSchedule()
    {
        var minute = Minute(clock);
        if (minute == checkedMinute) return;
        checkedMinute = minute;
        if (scheduleFault || !store.Setup.AutomaticEnabled || minute <= store.LastSlot ||
            !store.ClockReady || store.Setup.AutomaticPaused(clock.GetUtcNow())) return;
        var due = store.Setup.Programs.FirstOrDefault(p => p.Due(minute) &&
            store.Setup.ZoneList.Any(z => z.IsEnabled && p.ZoneTimes[z.Id - 1] > 0));
        if (due == null) return;
        try
        {
            store.MarkSlot(minute);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            scheduleFault = true;
            log.LogError(ex, "Could not record scheduled start. Scheduling suspended.");
            return;
        }
        if (activeZone == 0 && program == null) StartProgram(due.Id);
        else log.LogInformation("Skipped program {Id} while busy", due.Id);
    }

    internal void Tick()
    {
        lock (gate)
        {
            if (retryOff) AllOff();
            if (stopping || fault) return;
            if (activeZone != 0 && Left(started, duration) == 0)
            {
                if (program == null) AllOff();
                else Advance();
            }
            else if (pauseSeconds > 0)
            {
                if (Left(pauseStarted, pauseSeconds) == 0) Resume();
            }
            else if (program != null && activeZone == 0 && Left(started, SwitchDelay) == 0)
            {
                TurnOn(stepZone, remaining);
            }
            if (!fault) CheckSchedule();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(200), clock);
        while (await timer.WaitForNextTickAsync(token)) Tick();
    }

    public override Task StopAsync(CancellationToken token)
    {
        lock (gate)
        {
            stopping = true;
            CancelRun();
        }
        return base.StopAsync(token);
    }
}
