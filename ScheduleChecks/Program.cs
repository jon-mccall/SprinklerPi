using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;
using SprinklerWeb;

static void Check(bool success, string step)
{
    if (!success) throw new Exception($"Failed: {step}");
}

var directory = Directory.CreateTempSubdirectory("sprinkler-checks-");
try
{
    var now = new DateTimeOffset(2026, 12, 26, 6, 29, 58, TimeSpan.Zero);
    var clock = new TestClock(now);
    var store = new ScheduleStore(directory.FullName, false);
    var zones = SprinklerSetup.Empty().ZoneList;
    zones[1] = zones[1] with { IsEnabled = false };
    int[] minutes = new int[15];
    minutes[0] = minutes[1] = minutes[3] = 1;
    var daily = new WateringProgram(1, "Morning", true, RunInterval.EveryDay, [], 6, 30, minutes);
    var slot = now.AddSeconds(2).DateTime;
    Check(daily.Due(slot) && !(daily with { IsEnabled = false }).Due(slot), "enabled flag");
    Check((daily with { ProgramRunSpec = RunInterval.EvenDays }).Due(slot), "even");
    Check(!(daily with { ProgramRunSpec = RunInterval.OddDays }).Due(slot), "odd");
    var weekly = daily with { ProgramRunSpec = RunInterval.SpecificDaysOfWeek, ProgramRunDays = [DayOfWeek.Saturday] };
    Check(weekly.Due(slot) && !weekly.Due(slot.AddDays(1)), "weekday selection");
    store.Save(new(zones, [daily, daily with { Id = 2 }], true));
    using var outputs = new SimulatedOutputs();
    using var controller = new WateringController(outputs, clock, store, NullLogger<WateringController>.Instance);
    void Advance(int seconds)
    {
        clock.Advance(seconds);
        controller.Tick();
    }

    Advance(2);
    Check(controller.Status() is { Zone: 1, ProgramId: 1 }, "start once and in order");
    Advance(10);
    controller.Pause(1);
    Advance(59);
    Check(controller.Status() is { Zone: 0, SecondsLeft: 50, PauseLeft: 1 }, "pause");
    Advance(1);
    Check(controller.Status() is { Zone: 1, SecondsLeft: 50 }, "automatic resume");
    Advance(50);
    Check(controller.Status() is { Zone: 0, Step: 4, SwitchLeft: 5 }, "disabled and zero-minute zones skipped");
    Advance(4);
    Check(controller.Status().Zone == 0, "break before next zone");
    Advance(1);
    Check(controller.Status().Zone == 4, "second zone");
    Advance(60);
    Check(controller.Status() is { Zone: 0, ProgramId: null }, "completion");
    controller.Start(2, 10);
    Check(controller.Status().Zone == 0, "disabled manual zone");
    controller.StartProgram(2);
    controller.Next();
    controller.Stop();
    Advance(6);
    Check(controller.Status() is { Zone: 0, ProgramId: null }, "stop in gap");

    var restored = new ScheduleStore(directory.FullName, false);
    Check(restored.Setup.Programs.Length == 2 && restored.Setup.AutomaticEnabled, "saved settings");
    var replay = new TestClock(now);
    using var restarted = new WateringController(outputs, replay, restored, NullLogger<WateringController>.Instance);
    replay.Advance(2);
    restarted.Tick();
    Check(restarted.Status().Zone == 0, "same slot after restart");
    replay.Advance(86400);
    restarted.Tick();
    Check(restarted.Status().Zone == 1, "next day");
    restarted.Stop();
    restored.Save(restored.Setup with { AutomaticEnabled = false });
    replay.Advance(86400);
    restarted.Tick();
    Check(restarted.Status().Zone == 0, "global disable");

    void Hold(WateringController c, double days) =>
        c.Update(JsonSerializer.SerializeToElement(days), null, "schedulePause");
    Hold(restarted, 2);
    Check(restored.Setup.AutomaticPausedUntil == null, "hold cannot enable disabled schedule");
    restored.Save(restored.Setup with { AutomaticEnabled = true });
    foreach (double invalid in new[] { -1.0, 0.5, 366.0 })
    {
        Hold(restarted, invalid);
        Check(restored.Setup.AutomaticPausedUntil == null, "invalid hold rejected");
    }
    restarted.StartProgram(1);
    Hold(restarted, 2);
    var deadline = new DateTimeOffset(2026, 12, 30, 0, 0, 0, TimeSpan.Zero);
    Check(restarted.Status().AutomaticPausedUntil == deadline, "hold set during current run");
    restarted.Stop(1, manualOnly: true);
    Check(restarted.Status().Zone == 1, "one-tap stop cannot cancel a program");
    restarted.Stop();

    var afterBoot = new ScheduleStore(directory.FullName, false);
    using var held = new WateringController(outputs, replay, afterBoot, NullLogger<WateringController>.Instance);
    replay.Advance(86400);
    held.Tick();
    Check(held.Status().Zone == 0 && held.Status().AutomaticPausedUntil == deadline, "skip after reboot");
    held.Start(4, 10);
    Check(held.Status().Zone == 4, "manual start during hold");
    held.Stop(4, manualOnly: true);
    Check(held.Status().Zone == 0, "manual stop");
    held.StartProgram(1);
    Check(held.Status().ProgramId == 1, "run once during hold");
    held.Stop();
    replay.Advance((int)(deadline - replay.GetUtcNow()).TotalSeconds - 1);
    held.Tick();
    Check(held.Status().AutomaticPausedUntil == deadline, "held just before midnight");
    replay.Advance(1);
    held.Tick();
    Check(held.Status() is { Zone: 0, AutomaticPausedUntil: null }, "midnight restores eligibility without starting early");
    replay.Advance(6 * 3600 + 30 * 60);
    held.Tick();
    Check(held.Status() is { Zone: 1, AutomaticPausedUntil: null }, "next scheduled run after midnight");
    held.Stop();
    Hold(held, 365);
    Check(held.Status().AutomaticPausedUntil == deadline.AddDays(365), "maximum hold");
    Hold(held, 1);
    Check(held.Status().AutomaticPausedUntil == deadline.AddDays(1), "reset from today's local date");
    Hold(held, 0);
    held.Tick();
    Check(held.Status() is { Zone: 0, AutomaticPausedUntil: null }, "early resume without replay");
    replay.Advance(86400);
    held.Tick();
    Check(held.Status().Zone == 1, "next regular start");
    held.Stop();
    var pacific = TimeZoneInfo.FindSystemTimeZoneById("America/Tijuana");
    void CheckLocalMidnight(DateTimeOffset start, int days, DateTimeOffset expected)
    {
        var localClock = new TestClock(start, pacific);
        var localStore = new ScheduleStore(Path.Combine(directory.FullName, start.ToUnixTimeSeconds().ToString()), false);
        localStore.Save(new(zones, [daily with { StartHour = 0, StartMinute = 0 }], true));
        using var local = new WateringController(outputs, localClock, localStore, NullLogger<WateringController>.Instance);
        Hold(local, days);
        Check(local.Status().AutomaticPausedUntil == expected, $"local midnight after {days} days from {start}");
        localClock.Advance((int)(expected - start).TotalSeconds - 1);
        local.Tick();
        Check(local.Status().Zone == 0 && local.Status().AutomaticPausedUntil != null, "held before local midnight");
        localClock.Advance(1);
        local.Tick();
        Check(local.Status() is { Zone: 1, AutomaticPausedUntil: null }, "midnight program eligible immediately");
        local.Stop();
    }
    // At 07:59 UTC on Jan 1 it is still Dec 31 on the Pi.
    CheckLocalMidnight(new(2027, 1, 1, 7, 59, 0, TimeSpan.Zero), 1, new(2027, 1, 1, 8, 0, 0, TimeSpan.Zero));
    CheckLocalMidnight(new(2026, 3, 6, 20, 0, 0, TimeSpan.Zero), 3, new(2026, 3, 9, 7, 0, 0, TimeSpan.Zero));
    CheckLocalMidnight(new(2026, 10, 31, 19, 0, 0, TimeSpan.Zero), 2, new(2026, 11, 2, 8, 0, 0, TimeSpan.Zero));
    Console.WriteLine("PASS: recurrence, transitions, pauses, stop, persistence, restart, schedule holds and manual control");
}
finally
{
    directory.Delete(true);
}

internal sealed class TestClock(DateTimeOffset start, TimeZoneInfo? zone = null) : TimeProvider
{
    private long seconds;
    public override TimeZoneInfo LocalTimeZone => zone ?? TimeZoneInfo.Utc;
    public override long TimestampFrequency => 1;
    public override long GetTimestamp() => seconds;
    public override DateTimeOffset GetUtcNow() => start.AddSeconds(seconds);
    public void Advance(int amount) => seconds += amount;
}
