using System.Globalization;
using SasWorkbench.Core.Polling;
using SasWorkbench.Core.Protocol;
using SasWorkbench.Core.Wire;

namespace SasWorkbench.Core.Scripting;

/// <summary>Putting back the machine's clock a case moved with $7F (D65).</summary>
public sealed partial class ScriptRunner
{
    /// <summary>What the step that puts the clock back is called in a report.</summary>
    public const string ClockRestoreDescription = "host puts the machine's clock back to the real time";

    /// <summary>How far the clock read back may be from the real time and still count as put back.</summary>
    private static readonly TimeSpan ClockTolerance = TimeSpan.FromSeconds(10);

    // Whole seconds only go on the wire, so the time is rounded rather than cut, or each restore leaves the clock up to a second behind.
    private static readonly TimeSpan HalfSecond = TimeSpan.FromMilliseconds(500);

    // The clock of the case running now, and the clock of an earlier case left unrestored.
    private MachineClock _clock = new();
    private MachineClock? _unrestored;
    private bool _clockSettled = true;

    /// <summary>Why the machine's clock was left wrong by this run, or null when nothing was left wrong.</summary>
    public string? ClockNotRestored { get; private set; }

    /// <summary>Whether a case has moved the machine's clock and it has not been put back yet.</summary>
    public bool ClockAtRisk => !_clockSettled || _unrestored is not null;

    /// <summary>The real local time as this run knows it, whatever the computer's clock reads.</summary>
    public DateTime RealTime => (_unrestored ?? _clock).Real;

    /// <summary>Starts a case's clock, keeping the real time of one an earlier case left unrestored.</summary>
    private void StartCaseClock()
    {
        _clock = new MachineClock(carried: _unrestored);
        _clockSettled = true;
    }

    /// <summary>Fills in a relative date and notes a clock-setting poll before it goes out.</summary>
    private byte[] ClockData(byte command, byte[] data, int? days)
    {
        byte[] sent = days is { } n ? MachineClock.Bcd(_clock.Date(n)) : data;
        if (command == 0x7F && sent.Length > 0)
        {
            _clock.Moving();
            _clockSettled = false;
        }

        return sent;
    }

    /// <summary>Puts the clock back when the case moved it, or null when it did not.</summary>
    /// <remarks>Ends any sequence, sets the real time addressed and then as a broadcast if unanswered, and reads it back with $7E.</remarks>
    private StepResult? RestoreClock(ChannelHosts hosts, SourceLocation location, TimeSpan at)
    {
        if (!_clock.Moved)
            return null;

        PollEngine engine = hosts.Engine;
        engine.EndSequence();

        string how = "addressed to the machine";
        LongPollResult set = engine.Execute(0x7F, MachineClock.Bcd(_clock.Real + HalfSecond), purpose: "clock restore", to: hosts.Machine);
        if (!set.Succeeded)
        {
            how = "as a broadcast, the addressed one unanswered";
            engine.Execute(0x7F, MachineClock.Bcd(_clock.Real + HalfSecond), purpose: "clock restore", to: SasAddress.Sync);
        }

        (DateTime? reads, string? unread) = ReadMachineClock(engine, hosts.Machine);
        DateTime real = _clock.Real;
        string? why = reads is null
            ? $"it was set {how}, and $7E could not read it back: {unread}"
            : (reads.Value - real).Duration() > ClockTolerance
                ? $"it was set {how}, and the machine reads {reads.Value:yyyy-MM-dd HH:mm:ss}"
                : null;

        if (why is null && (_clock.Computer - real).Duration() > ClockTolerance)
            why = $"the machine reads the real time, but this computer's clock reads {_clock.Computer:yyyy-MM-dd HH:mm:ss}";

        if (why is null)
        {
            _unrestored = null;
            _clockSettled = true;
            ClockNotRestored = null;
            return new StepResult(location, ClockRestoreDescription, Verdict.Pass,
                Actual: $"clock restored to {real:yyyy-MM-dd HH:mm:ss}, {how}; the machine reads {reads:yyyy-MM-dd HH:mm:ss}",
                At: at);
        }

        _unrestored = _clock;
        _clockSettled = true;
        ClockNotRestored = $"clock NOT restored: {why}";
        return new StepResult(location, ClockRestoreDescription, Verdict.Error,
            Expected: $"the machine's clock back at {real:yyyy-MM-dd HH:mm:ss}",
            Actual: $"{ClockNotRestored}. The real time is {real:yyyy-MM-dd HH:mm:ss}",
            Reason: "set the machine's clock by hand; if it runs on this computer, run 'w32tm /resync' as administrator",
            At: at);
    }

    /// <summary>Reads the machine's date and time with $7E.</summary>
    private static (DateTime? Reads, string? Why) ReadMachineClock(PollEngine engine, SasAddress? machine)
    {
        LongPollResult reply = engine.Execute(0x7E, purpose: "clock restore", to: machine);
        if (!reply.Succeeded)
            return (null, reply.Detail ?? reply.ToString());

        if (SasLayouts.For(0x7E) is not { } layout)
            return (null, "this build cannot decode $7E");

        SasDecoded decoded = SasMessageDecoder.DecodeResponse(layout, reply.Frame);
        if (!decoded.Succeeded)
            return (null, decoded.Failure);

        long? Part(string name) => decoded[name]?.Number;
        if (Part("year") is not { } year || Part("month") is not { } month || Part("day") is not { } day
            || Part("hour") is not { } hour || Part("minute") is not { } minute || Part("second") is not { } second)
        {
            return (null, $"the reply held {string.Join(", ", decoded.Paths)}");
        }

        try
        {
            return (new DateTime((int)year, (int)month, (int)day, (int)hour, (int)minute, (int)second,
                DateTimeKind.Local), null);
        }
        catch (ArgumentOutOfRangeException)
        {
            return (null, $"the reply {reply.ToHex()} is not a date");
        }
    }

    /// <summary>The warning a run prints when it leaves the machine's clock wrong, or null.</summary>
    public string? ClockWarning() =>
        ClockAtRisk
            ? $"{ClockNotRestored ?? "clock NOT restored: a case set the machine's clock and was stopped before putting it back"}. "
              + $"Real time is {RealTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}. "
              + "If the machine runs on this computer, run 'w32tm /resync' as administrator."
            : null;
}
