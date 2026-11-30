using System.Diagnostics;

namespace SasWorkbench.Core.Scripting;

/// <summary>
/// The dates a case sends with $7F, and the real time the host puts back when the case ends (D65).
/// </summary>
/// <remarks>
/// A machine may pass the clock it is sent to its computer, so the real time is taken just before the first $7F and carried on a stopwatch.
/// </remarks>
public sealed class MachineClock
{
    /// <summary>The time of day every relative date is sent with.</summary>
    public static readonly TimeOnly SentTimeOfDay = new(12, 0, 0);

    private readonly Func<DateTime> _now;
    private DateTime? _anchor;
    private Stopwatch? _since;
    private DateOnly? _today;

    /// <param name="now">The computer's local clock; replaceable for tests.</param>
    /// <param name="carried">A clock an earlier case moved and could not put back, whose real time this one keeps.</param>
    public MachineClock(Func<DateTime>? now = null, MachineClock? carried = null)
    {
        _now = now ?? (() => DateTime.Now);
        if (carried is { _anchor: { } anchor, _since: { } since })
        {
            _anchor = anchor;
            _since = since;
        }
    }

    /// <summary>Whether a clock-setting poll has been sent since this clock was made.</summary>
    public bool Moved { get; private set; }

    /// <summary>The real local time, independent of whatever the computer's clock now reads.</summary>
    public DateTime Real => _anchor is { } anchor && _since is { } since ? anchor + since.Elapsed : _now();

    /// <summary>What the computer's own clock reads now.</summary>
    public DateTime Computer => _now();

    /// <summary>Records that a clock-setting poll is about to go out, taking the real time first.</summary>
    public void Moving()
    {
        if (_anchor is null)
        {
            _anchor = _now();
            _since = Stopwatch.StartNew();
        }

        Moved = true;
    }

    /// <summary>Today, read once per case from the real time, plus <paramref name="days"/>, at 12:00:00.</summary>
    public DateTime Date(int days)
    {
        _today ??= DateOnly.FromDateTime(Real);
        return _today.Value.AddDays(days).ToDateTime(SentTimeOfDay);
    }

    /// <summary>One field of <see cref="Date"/>, by the name $7E's reply gives it.</summary>
    public long Field(int days, string field)
    {
        DateTime date = Date(days);
        return field.ToLowerInvariant() switch
        {
            "month" => date.Month,
            "day" => date.Day,
            "year" => date.Year,
            "hour" => date.Hour,
            "minute" => date.Minute,
            "second" => date.Second,
            _ => throw new ArgumentOutOfRangeException(nameof(field), field, "not a field of the date"),
        };
    }

    /// <summary>The fields a relative date term may name.</summary>
    public static readonly IReadOnlyList<string> Fields = ["month", "day", "year", "hour", "minute", "second"];

    /// <summary>A time as $7F carries it: MMDDYYYYHHMMSS in binary-coded decimal, seven bytes.</summary>
    public static byte[] Bcd(DateTime time) =>
        Convert.FromHexString(time.ToString("MMddyyyyHHmmss", System.Globalization.CultureInfo.InvariantCulture));
}
