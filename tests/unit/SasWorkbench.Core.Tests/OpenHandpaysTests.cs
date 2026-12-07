using SasWorkbench.Core.Polling;
using SasWorkbench.Core.Scripting;
using SasWorkbench.Core.Wire;

namespace SasWorkbench.Core.Tests;

/// <summary>
/// What a run remembers of a hand pay it read with $1B. A machine keeping the hand pay queue answers a second $1B with
/// zeros, so a case that ends between the read and the reset leaves a hand pay that only this memory still sees, and
/// <c>egm settle</c> in the next case acts on it. Only the $52 that says the hand pay was reset clears it.
/// </summary>
public class OpenHandpaysTests
{
    private static readonly SasAddress One = SasAddress.Of(1);
    private static readonly SasAddress Two = SasAddress.Of(2);

    [Fact]
    public void AHandpayReadWithAnAmountIsRememberedUntilItsResetIsHeard()
    {
        var open = new OpenHandpays();

        open.Answered(SasChannel.One, One, HandpayReply(2500));
        Assert.Equal(2500, open.Of(SasChannel.One, One));

        open.Heard(new ExceptionReport(0x52, SasChannel.One, TimeSpan.Zero, 1) { Address = One });
        Assert.Null(open.Of(SasChannel.One, One));
    }

    [Fact]
    public void ASecondReadOfZerosDoesNotClearIt()
    {
        // The queue's second answer is exactly the zero settle used to believe.
        var open = new OpenHandpays();

        open.Answered(SasChannel.One, One, HandpayReply(2500));
        open.Answered(SasChannel.One, One, HandpayReply(0));

        Assert.Equal(2500, open.Of(SasChannel.One, One));
    }

    [Fact]
    public void OtherRepliesAndOtherExceptionsChangeNothing()
    {
        var open = new OpenHandpays();
        open.Answered(SasChannel.One, One, HandpayReply(2500));

        open.Answered(SasChannel.One, One, new LongPollResult(0x1F, SasChannel.One, LongPollOutcome.Answered,
            [0x01, 0x1F, 0x00, 0x00, 0x00], TimeSpan.Zero));
        open.Answered(SasChannel.One, One, new LongPollResult(0x1B, SasChannel.One, LongPollOutcome.Silent,
            [], TimeSpan.Zero));
        open.Heard(new ExceptionReport(0x51, SasChannel.One, TimeSpan.Zero, 1) { Address = One });

        Assert.Equal(2500, open.Of(SasChannel.One, One));
    }

    [Fact]
    public void EachMachineAndChannelIsKeptApart()
    {
        // A hundred machines on one line raise the same codes; one machine's reset says nothing of another's hand pay.
        var open = new OpenHandpays();
        open.Answered(SasChannel.One, One, HandpayReply(100));
        open.Answered(SasChannel.One, Two, HandpayReply(200));
        open.Answered(SasChannel.Two, One, HandpayReply(300));

        open.Heard(new ExceptionReport(0x52, SasChannel.One, TimeSpan.Zero, 1) { Address = Two });

        Assert.Equal(100, open.Of(SasChannel.One, One));
        Assert.Null(open.Of(SasChannel.One, Two));
        Assert.Equal(300, open.Of(SasChannel.Two, One));
    }

    [Fact]
    public void AResetWithNoMachineRecordedClearsItsWholeChannel()
    {
        var open = new OpenHandpays();
        open.Answered(SasChannel.One, One, HandpayReply(100));
        open.Answered(SasChannel.Two, One, HandpayReply(300));

        open.Heard(new ExceptionReport(0x52, SasChannel.One, TimeSpan.Zero, 1));

        Assert.Null(open.Of(SasChannel.One, One));
        Assert.Equal(300, open.Of(SasChannel.Two, One));
    }

    [Fact]
    public void ForgettingDropsIt()
    {
        var open = new OpenHandpays();
        open.Answered(SasChannel.One, One, HandpayReply(100));

        open.Forget(SasChannel.One, One);

        Assert.Null(open.Of(SasChannel.One, One));
    }

    /// <summary>A $1B reply: progressive group, level, a five-byte BCD amount, then the rest left zero.</summary>
    private static LongPollResult HandpayReply(long cents)
    {
        byte[] amount = new byte[5];
        for (int i = 4; i >= 0; i--)
        {
            amount[i] = (byte)((cents % 10) | ((cents / 10 % 10) << 4));
            cents /= 100;
        }

        byte[] frame = [0x01, 0x1B, 0x00, 0x00, .. amount, 0x00, 0x00, 0x00, .. new byte[10], 0x00, 0x00];
        return new LongPollResult(0x1B, SasChannel.One, LongPollOutcome.Answered, frame, TimeSpan.Zero);
    }
}
