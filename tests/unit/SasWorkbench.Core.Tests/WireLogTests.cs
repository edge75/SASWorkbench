using SasWorkbench.Core.Diagnostics;
using SasWorkbench.Core.Wire;

namespace SasWorkbench.Core.Tests;

/// <summary>
/// The ring a command reads its wire record from, and how a record that lost its start says so.
/// </summary>
public class WireLogTests
{
    private static void Record(WireLog log, int count)
    {
        SasSymbol[] poll = [SasSymbol.Address(0x81)];
        for (int i = 0; i < count; i++)
            log.Record(WireDirection.Transmit, SasChannel.One, null, poll, TimeSpan.FromMilliseconds(i), null);
    }

    [Fact]
    public void A_log_that_never_wrapped_has_no_gap_to_report()
    {
        var log = new WireLog(capacity: 4);
        Record(log, 4);

        Assert.Equal(0, log.Dropped);
        Assert.Null(log.Gap());
        Assert.Equal("the caveat", WireLog.Caveat("the caveat", log));
    }

    /// <summary>
    /// A report that presents the last few thousand messages as the whole run misleads anyone
    /// looking for an early event, so the record says where it starts.
    /// </summary>
    [Fact]
    public void A_log_that_wrapped_says_how_many_of_the_first_messages_it_lost()
    {
        var log = new WireLog(capacity: 4);
        Record(log, 10);

        Assert.Equal(6, log.Dropped);
        Assert.Equal(4, log.Snapshot().Count);
        Assert.Equal(
            "The wire record keeps only the last 4 messages; the first 6 were not kept.",
            log.Gap());
    }

    [Fact]
    public void A_caveat_carries_the_gap_of_every_log_that_has_one()
    {
        var whole = new WireLog(capacity: 4);
        var wrapped = new WireLog(capacity: 2);
        Record(whole, 3);
        Record(wrapped, 5);

        Assert.Equal(
            "One host per line. The wire record keeps only the last 2 messages; the first 3 were not kept.",
            WireLog.Caveat("One host per line.", whole, wrapped));
    }
}
