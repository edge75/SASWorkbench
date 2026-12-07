using SasWorkbench.Core.Scripting;
using SasWorkbench.Core.Wire;
using static SasWorkbench.Qpm.Tests.QpmDemoStimulusTests;

namespace SasWorkbench.Qpm.Tests;

/// <summary>
/// <c>egm settle</c> on the demo clears what a failed case left behind before it cycles the doors: an unread ticket
/// record, which would make the next cash-out a hand pay, an open hand pay, which locks the machine, and a printer
/// still withdrawn as the cash-out device. Without it one failing case fails every money case after it in a chapter.
/// </summary>
public class QpmSettleTests
{
    private const uint ResetLine = 1u << 9;

    [Fact]
    public void AMachineWithNothingLeftOpenIsOnlyAskedAndItsDoorsCycled()
    {
        using var rig = Rig.Start();
        var log = new StringWriter();
        rig.Backend.SettleLog = log;
        var host = Host(handpayCents: 0, validationNumber: 0, printerBit: true);
        int before = rig.Egm.InputsSeen.Count;

        rig.Backend.Apply(new SettleStep(SourceLocation.None), null, host);

        Assert.Equal([0x4D, 0x1B, 0x7B], host.Asked.Select(a => a.Command));
        Assert.Equal([0x00], host.Asked[0].Data);
        Assert.DoesNotContain(rig.Egm.InputsSeen.Skip(before), inputs => (inputs & ResetLine) != 0);
        Assert.Contains("no validation record waiting", rig.Backend.LastSettle[0], StringComparison.Ordinal);
        Assert.Contains("no hand pay waiting", rig.Backend.LastSettle[1], StringComparison.Ordinal);
        Assert.Contains(rig.Backend.LastSettle, line => line.StartsWith("door ", StringComparison.Ordinal));
        Assert.StartsWith("egm settle: ", log.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnreadTicketRecordIsReadAndSaidSo()
    {
        using var rig = Rig.Start();
        rig.Backend.SettleLog = null;
        var host = Host(handpayCents: 0, validationNumber: 1234, printerBit: true);

        rig.Backend.Apply(new SettleStep(SourceLocation.None), null, host);

        Assert.Contains("validation record read with $4D 00", rig.Backend.LastSettle[0], StringComparison.Ordinal);
        Assert.Contains("number 1234", rig.Backend.LastSettle[0], StringComparison.Ordinal);
    }

    [Fact]
    public void AMachineWithoutEnhancedValidationHasItsTicketReadWithThe3DPollInstead()
    {
        using var rig = Rig.Start();
        rig.Backend.SettleLog = null;
        var host = Host(handpayCents: 0, validationNumber: null, printerBit: true);
        host.Replies[0x3D] = [0x00, 0x00, 0x00, 0x07, 0x00, 0x00, 0x00, 0x20, 0x00];

        rig.Backend.Apply(new SettleStep(SourceLocation.None), null, host);

        Assert.Equal([0x4D, 0x3D, 0x1B, 0x7B], host.Asked.Select(a => a.Command));
        Assert.Contains("last ticket read with $3D", rig.Backend.LastSettle[0], StringComparison.Ordinal);
    }

    [Fact]
    public void AnOpenHandpayIsReadThenResetWithTheKeyswitchUntilItsResetIsHeard()
    {
        using var rig = Rig.Start();
        rig.Backend.SettleLog = null;
        var host = Host(handpayCents: 2000, validationNumber: 0, printerBit: true);
        host.Heard.Add(0x52);
        int before = rig.Egm.InputsSeen.Count;

        rig.Backend.Apply(new SettleStep(SourceLocation.None), null, host);

        // Read first: a machine keeping the hand pay queue sends no $52 for a hand pay nobody read.
        Assert.True(host.Asked.FindIndex(a => a.Command == 0x1B) >= 0);
        Assert.Contains(rig.Egm.InputsSeen.Skip(before), inputs => (inputs & ResetLine) != 0);
        Assert.Contains("hand pay of 2000 left open", rig.Backend.LastSettle[1], StringComparison.Ordinal);
    }

    [Fact]
    public void AHandpayTheKeyswitchDoesNotClearEndsTheCaseRatherThanFailingEveryCashOutInIt()
    {
        using var rig = Rig.Start();
        rig.Backend.SettleLog = null;
        var host = Host(handpayCents: 2000, validationNumber: 0, printerBit: true);

        StimulusUnavailableException refused = Assert.Throws<StimulusUnavailableException>(
            () => rig.Backend.Apply(new SettleStep(SourceLocation.None), null, host));

        Assert.True(refused.EndsTheCase);
        Assert.Contains("no $52", refused.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void AHandpayOnAMachineWithNoResetKeyswitchEndsTheCaseNamingWhatItHas()
    {
        using var rig = Rig.Start(resetKey: false);
        rig.Backend.SettleLog = null;
        var host = Host(handpayCents: 2000, validationNumber: 0, printerBit: true);

        StimulusUnavailableException refused = Assert.Throws<StimulusUnavailableException>(
            () => rig.Backend.Apply(new SettleStep(SourceLocation.None), null, host));

        Assert.Contains("no reset keyswitch", refused.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void AWithdrawnPrinterIsGivenBackAsTheCashOutDevice()
    {
        using var rig = Rig.Start();
        rig.Backend.SettleLog = null;
        var host = Host(handpayCents: 0, validationNumber: 0, printerBit: false);

        rig.Backend.Apply(new SettleStep(SourceLocation.None), null, host);

        // Read with an empty mask, then only bit 0 set, least significant byte first.
        var printer = host.Asked.Where(a => a.Command == 0x7B).Select(a => a.Data).ToList();
        Assert.Equal(2, printer.Count);
        Assert.Equal([0x08, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00], printer[0]);
        Assert.Equal([0x08, 0x01, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00], printer[1]);
        Assert.Contains(rig.Backend.LastSettle, line => line.Contains("given back", StringComparison.Ordinal));
    }

    [Fact]
    public void ASequencedCaseIsNotPolledAndSaysWhyButItsDoorsAreStillCycled()
    {
        using var rig = Rig.Start();
        rig.Backend.SettleLog = null;
        var host = new FakeHost { Unavailable = "the case polls the machine in its own sequence" };

        rig.Backend.Apply(new SettleStep(SourceLocation.None), null, host);

        Assert.Empty(host.Asked);
        Assert.Contains("own sequence", rig.Backend.LastSettle[0], StringComparison.Ordinal);
        Assert.Contains(rig.Backend.LastSettle, line => line.StartsWith("door ", StringComparison.Ordinal));
    }

    [Fact]
    public void WithNoHostOnlyTheDoorsAreCycledAndNothingIsWritten()
    {
        using var rig = Rig.Start();
        var log = new StringWriter();
        rig.Backend.SettleLog = log;

        rig.Backend.Apply(new SettleStep(SourceLocation.None));

        Assert.Contains("no host attached", rig.Backend.LastSettle[0], StringComparison.Ordinal);
        Assert.Equal(string.Empty, log.ToString());
    }

    [Fact]
    public void AHandpayAnEarlierCaseReadIsResetEvenThoughItsSecondReadIsZero()
    {
        // The hand pay queue answers a $1B already read with zeros. Before the run remembered the first read, settle
        // took the zero at its word, left the machine locked, and every money case after it failed.
        using var rig = Rig.Start();
        rig.Backend.SettleLog = null;
        var host = Host(handpayCents: 0, validationNumber: 0, printerBit: true);
        host.Remembered = 2500;
        host.Heard.Add(0x52);
        int before = rig.Egm.InputsSeen.Count;

        rig.Backend.Apply(new SettleStep(SourceLocation.None), null, host);

        Assert.Contains(rig.Egm.InputsSeen.Skip(before), inputs => (inputs & ResetLine) != 0);
        Assert.Contains("hand pay of 2500 left open", rig.Backend.LastSettle[1], StringComparison.Ordinal);
        Assert.Contains("by an earlier case", rig.Backend.LastSettle[1], StringComparison.Ordinal);
        Assert.Equal(1, host.Forgotten);
    }

    [Fact]
    public void ARememberedHandpayWhoseResetIsNotHeardEndsTheCaseOnceAndIsThenForgotten()
    {
        // A hand pay cleared while nobody was listening would otherwise end every later case in the run.
        using var rig = Rig.Start();
        rig.Backend.SettleLog = null;
        var host = Host(handpayCents: 0, validationNumber: 0, printerBit: true);
        host.Remembered = 2500;

        StimulusUnavailableException refused = Assert.Throws<StimulusUnavailableException>(
            () => rig.Backend.Apply(new SettleStep(SourceLocation.None), null, host));

        Assert.Contains("no $52", refused.Reason, StringComparison.Ordinal);
        Assert.Equal(1, host.Forgotten);
        Assert.Null(host.OpenHandpay);
    }

    [Fact]
    public void WithNoResetKeyswitchTheHandpayIsResetFromTheHostWithLp94()
    {
        using var rig = Rig.Start(resetKey: false);
        rig.Backend.SettleLog = null;
        var host = Host(handpayCents: 0, validationNumber: 0, printerBit: true);
        host.Remembered = 2500;
        host.Replies[0x94] = [0x00];
        host.Heard.Add(0x52);

        rig.Backend.Apply(new SettleStep(SourceLocation.None), null, host);

        Assert.Contains(host.Asked, asked => asked.Command == 0x94);
        Assert.Contains("reset with LP 94, $52 heard", rig.Backend.LastSettle[1], StringComparison.Ordinal);
    }

    [Fact]
    public void WhenLp94SaysThereIsNoHandpayTheMemoryIsDroppedAndTheCaseGoesOn()
    {
        using var rig = Rig.Start(resetKey: false);
        rig.Backend.SettleLog = null;
        var host = Host(handpayCents: 0, validationNumber: 0, printerBit: true);
        host.Remembered = 2500;
        host.Replies[0x94] = [0x02];

        rig.Backend.Apply(new SettleStep(SourceLocation.None), null, host);

        Assert.Contains("none to reset", rig.Backend.LastSettle[1], StringComparison.Ordinal);
        Assert.Equal(1, host.Forgotten);
    }

    /// <summary>A host whose machine answers $1B, $4D and $7B as told; a null number leaves $4D unanswered.</summary>
    private static FakeHost Host(long handpayCents, long? validationNumber, bool printerBit)
    {
        var host = new FakeHost();
        host.Replies[0x1B] = [0x00, 0x00, .. Bcd(handpayCents, 5), 0x00, 0x00, 0x00, .. new byte[10]];
        if (validationNumber is { } number)
            host.Replies[0x4D] = [0x00, 0x00, .. new byte[7], .. Bcd(number, 8), .. Bcd(2000, 5), .. new byte[9]];
        host.Replies[0x7B] = [0x0A, 0x00, 0x00, 0x00, 0x00, printerBit ? (byte)0x21 : (byte)0x20, 0x80, 0x00, 0x00, 0x00, 0x00];
        return host;
    }

    private static byte[] Bcd(long value, int bytes)
    {
        var digits = new byte[bytes];
        for (int i = bytes - 1; i >= 0; i--)
        {
            digits[i] = (byte)((value % 10) | ((value / 10 % 10) << 4));
            value /= 100;
        }

        return digits;
    }
}
