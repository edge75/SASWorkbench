using SasWorkbench.Core.Scripting;

namespace SasWorkbench.Core.Tests;

/// <summary>
/// D65's script half: $7F takes today plus n days at noon, written <c>data clock+&lt;n&gt;d</c>, and an
/// assertion names a field of that date as <c>clock+&lt;n&gt;d.&lt;field&gt;</c>.
/// </summary>
public sealed class RelativeDateScriptTests
{
    private static IReadOnlyList<ScriptStep> Steps(string script) => ScriptParser.Parse(script).Tests[0].Steps;

    [Fact]
    public void A_clock_send_carries_its_days_and_no_bytes_until_it_runs()
    {
        SendLongPollStep step = Assert.IsType<SendLongPollStep>(Steps("host send lp 7F data clock+2d to 00")[0]);

        Assert.Equal(2, step.ClockDays);
        Assert.Empty(step.Data);
        Assert.True(step.To!.Value.IsSync);
        Assert.Equal("send lp 7F data clock+2d to 00", step.Describe());
    }

    [Fact]
    public void Expecting_no_reply_takes_a_relative_date_too()
    {
        ExpectNoReplyStep step = Assert.IsType<ExpectNoReplyStep>(Steps("host expect no reply to lp 7F data clock+3d")[0]);

        Assert.Equal(3, step.ClockDays);
        Assert.Empty(step.Data);
    }

    [Theory]
    [InlineData("host send lp 1F data clock+2d")]
    [InlineData("host expect no reply to lp 70 data clock+2d")]
    [InlineData("host send lp 7F data clock+2d without wakeup")]
    [InlineData("host send lp 7F data clock+2d with bad crc")]
    public void A_relative_date_is_refused_where_it_cannot_be_filled_in(string line)
    {
        Assert.Throws<ScriptParseException>(() => Steps(line));
    }

    [Fact]
    public void An_assertion_names_a_field_of_the_date_and_adds_to_it()
    {
        ExpectFieldStep step = Assert.IsType<ExpectFieldStep>(Steps("""
            host send lp 7E
            host expect field minute of lp 7E <= clock+2d.minute + 1
            """)[1]);

        SavedSum sum = step.ExpectedSum!;
        Assert.Equal(2, sum.Terms.Count);
        Assert.Equal(2, sum.Terms[0].ClockDays);
        Assert.Equal("minute", sum.Terms[0].ClockField);
        Assert.Equal(1, sum.Terms[1].Number);
        Assert.Equal("clock+2d.minute + 1", sum.ToString());
    }

    [Fact]
    public void A_date_has_only_its_six_fields()
    {
        Assert.Throws<ScriptParseException>(() => Steps("""
            host send lp 7E
            host expect field month of lp 7E == clock+2d.week
            """));
    }

    [Fact]
    public void The_date_is_today_plus_the_days_at_noon_and_stays_put_for_the_case()
    {
        DateTime now = new(2026, 12, 30, 23, 59, 50, DateTimeKind.Local);
        var clock = new MachineClock(() => now);

        Assert.Equal(new DateTime(2027, 1, 1, 12, 0, 0), clock.Date(2));
        now = now.AddDays(5);
        Assert.Equal(new DateTime(2027, 1, 2, 12, 0, 0), clock.Date(3));
        Assert.Equal(2027, clock.Field(2, "year"));
        Assert.Equal(Convert.FromHexString("01012027120000"), MachineClock.Bcd(clock.Date(2)));
    }

    [Fact]
    public void After_the_clock_moves_the_real_time_comes_from_the_moment_before_not_the_computer()
    {
        DateTime now = new(2026, 11, 29, 10, 0, 0, DateTimeKind.Local);
        var clock = new MachineClock(() => now);
        clock.Moving();

        // The machine handed its new date to the computer; the real time does not follow it.
        now = now.AddDays(2);
        Assert.True(clock.Moved);
        Assert.InRange(clock.Real, new DateTime(2026, 11, 29, 10, 0, 0), new DateTime(2026, 11, 29, 10, 1, 0));

        // A clock an earlier case could not put back keeps that case's real time.
        var next = new MachineClock(() => now, carried: clock);
        Assert.False(next.Moved);
        Assert.InRange(next.Real, new DateTime(2026, 11, 29, 10, 0, 0), new DateTime(2026, 11, 29, 10, 1, 0));
    }
}
