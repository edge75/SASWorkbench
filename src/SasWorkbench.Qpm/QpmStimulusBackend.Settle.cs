using SasWorkbench.Core.Polling;
using SasWorkbench.Core.Protocol;
using SasWorkbench.Core.Scripting;

namespace SasWorkbench.Qpm;

/// <summary>What <c>egm settle</c> does on the demo: the money a failed case left behind, then the doors.</summary>
public sealed partial class QpmStimulusBackend
{
    private const byte EnhancedValidationInformation = 0x4D;
    private const byte CashoutTicketInformation = 0x3D;
    private const byte HandpayInformation = 0x1B;
    private const byte ExtendedValidationStatus = 0x7B;
    private const byte HandpayWasReset = 0x52;
    private const byte RemoteHandpayReset = 0x94;
    private const long NoHandpayToReset = 0x02;
    private const int PrinterIsCashoutDevice = 0x0001;

    /// <summary>How long the reset keyswitch may take to clear a hand pay, as the hand pay cases allow.</summary>
    private static readonly TimeSpan HandpayResetWithin = TimeSpan.FromSeconds(15);

    /// <summary>What the last settle did, in order.</summary>
    public IReadOnlyList<string> LastSettle { get; private set; } = [];

    /// <summary>Where a settle in a run writes what it did; null writes nowhere.</summary>
    public TextWriter? SettleLog { get; set; } = Console.Error;

    // A ticket record left unread turns the next cash-out into a hand pay, and an open hand pay locks the machine,
    // so one failed case would fail every money case after it; both are cleared before the doors are cycled.
    private void Settle(IHostView? host)
    {
        var done = new List<string>();
        try
        {
            if (host is null)
                done.Add("no host attached, so a ticket record or hand pay left open was not checked");
            else if (host.Unavailable is { } why)
                done.Add($"a ticket record or hand pay left open was not checked: {why}");
            else
            {
                ReadUnreadTicket(host, done);
                ResetOpenHandpay(host, done);
                GivePrinterBack(host, done);
            }

            done.AddRange(Machine.Settle());
        }
        finally
        {
            LastSettle = done;
            if (host is not null)
                SettleLog?.WriteLine("egm settle: " + string.Join("; ", done));
        }
    }

    /// <summary>The money half of a settle, which the run does before a case's first stimulus; the doors are left alone.</summary>
    public IReadOnlyList<string> ClearLeftovers(IHostView host)
    {
        ArgumentNullException.ThrowIfNull(host);
        var done = new List<string>();
        try
        {
            if (host.Unavailable is { } why)
                done.Add($"a ticket record or hand pay left open was not checked: {why}");
            else
            {
                ReadUnreadTicket(host, done);
                ResetOpenHandpay(host, done);
                GivePrinterBack(host, done);
            }

            return done;
        }
        catch (StimulusUnavailableException refused)
        {
            throw new StimulusUnavailableException(refused.Reason) { EndsTheCase = true };
        }
        finally
        {
            SettleLog?.WriteLine("before the case: " + string.Join("; ", done));
        }
    }

    // $4D 00 reads and acknowledges the current record; a machine without enhanced validation leaves it unanswered
    // (10.2.6), and its ticket is read with $3D instead.
    private static void ReadUnreadTicket(IHostView host, List<string> done)
    {
        LongPollResult record = host.Ask(EnhancedValidationInformation, [0x00]);
        if (record.Succeeded)
        {
            SasDecoded read = Decode(EnhancedValidationInformation, record);
            long number = read.Number("validation_number") ?? 0;
            done.Add(number == 0
                ? "no validation record waiting ($4D 00 read zeros)"
                : $"validation record read with $4D 00: type {read.Number("validation_type")}, number {number}, "
                  + $"amount {read.Number("amount")}");
            return;
        }

        LongPollResult ticket = host.Ask(CashoutTicketInformation, []);
        if (!ticket.Succeeded)
        {
            done.Add($"no ticket read: $4D 00 and $3D were not answered ({record.Outcome}, {ticket.Outcome})");
            return;
        }

        SasDecoded last = Decode(CashoutTicketInformation, ticket);
        done.Add($"$4D not answered; last ticket read with $3D: number {last.Number("validation_number")}, "
                 + $"amount {last.Number("ticket_amount")}");
    }

    // $1B is read before the keyswitch, or a machine keeping the hand pay queue withholds $52 (SAS 7.8.1); that same
    // queue answers a second $1B with zeros, so a hand pay an earlier case read is taken from what the run remembers.
    private void ResetOpenHandpay(IHostView host, List<string> done)
    {
        LongPollResult read = host.Ask(HandpayInformation, []);
        if (!read.Succeeded)
        {
            done.Add($"hand pay not checked: $1B {read.Outcome}");
            return;
        }

        long amount = Decode(HandpayInformation, read).Number("amount") ?? 0;
        string seen = "read with $1B";
        if (amount == 0)
        {
            if (host.OpenHandpay is not { } remembered)
            {
                done.Add("no hand pay waiting ($1B read zero)");
                return;
            }

            amount = remembered;
            seen = "read with $1B by an earlier case and no $52 heard since, though $1B now reads zero";
        }

        // Acted on once whatever comes of it, so a hand pay that was cleared unheard does not end every later case.
        try
        {
            ResetHandpay(host, amount, seen, done);
        }
        finally
        {
            host.ForgetHandpay();
        }
    }

    // The keyswitch where the machine declares one, otherwise the host's remote reset.
    private void ResetHandpay(IHostView host, long amount, string seen, List<string> done)
    {
        // The general polls after the read acknowledge it, as the hand pay cases wait for.
        Thread.Sleep(TimeSpan.FromSeconds(1));
        long mark = host.Mark();
        string how;
        if (ResetKey(Machine.Profile) is { } key)
        {
            Machine.PressButton(key);
            how = "reset with the keyswitch";
        }
        else
        {
            LongPollResult remote = host.Ask(RemoteHandpayReset, []);
            long? code = remote.Succeeded ? Decode(RemoteHandpayReset, remote).Number("reset_code") : null;
            if (code == NoHandpayToReset)
            {
                done.Add($"hand pay of {amount} {seen}: LP 94 says there is none to reset");
                return;
            }

            if (code != 0)
            {
                throw new StimulusUnavailableException(
                    $"a hand pay of {amount} was left open by an earlier case ({seen}); the machine declares no reset "
                    + "keyswitch to clear it, and LP 94 did not clear it ("
                    + (code is { } refused ? $"reset code {refused:X2}" : remote.Outcome.ToString())
                    + "), so every cash-out in this case would be refused. It has: "
                    + string.Join(", ", Machine.Profile.ButtonNames));
            }

            how = "reset with LP 94";
        }

        if (host.ExceptionAfter(HandpayWasReset, mark, HandpayResetWithin) is null)
        {
            throw new StimulusUnavailableException(
                $"a hand pay of {amount} was left open by an earlier case ({seen}); it was {how}, "
                + $"but no $52 came within {HandpayResetWithin.TotalSeconds:F0}s, so the machine is still locked");
        }

        done.Add($"hand pay of {amount} left open: {seen}, {how}, $52 heard");
    }

    // A case that ended between its hand pay and the reset leaves the printer withdrawn, and every later cash-out a hand pay.
    private static void GivePrinterBack(IHostView host, List<string> done)
    {
        LongPollResult status = host.Ask(ExtendedValidationStatus, ValidationStatusChange(mask: 0, bits: 0));
        if (!status.Succeeded)
        {
            done.Add($"printer not checked: $7B {status.Outcome}");
            return;
        }

        long bits = Decode(ExtendedValidationStatus, status).Number("current_validation_status") ?? 0;
        if ((bits & PrinterIsCashoutDevice) != 0)
        {
            done.Add("printer is the cash-out device");
            return;
        }

        LongPollResult given = host.Ask(
            ExtendedValidationStatus, ValidationStatusChange(PrinterIsCashoutDevice, PrinterIsCashoutDevice));
        done.Add(given.Succeeded
            ? "printer had been withdrawn as the cash-out device: given back ($7B bit 0)"
            : $"printer had been withdrawn as the cash-out device and $7B could not give it back ({given.Outcome})");
    }

    /// <summary>Length 8, control mask and status least significant byte first, and zero expirations, which leave the machine's own.</summary>
    private static byte[] ValidationStatusChange(int mask, int bits) =>
        [0x08, (byte)mask, (byte)(mask >> 8), (byte)bits, (byte)(bits >> 8), 0x00, 0x00, 0x00, 0x00];

    private static SasDecoded Decode(byte command, LongPollResult result) =>
        SasMessageDecoder.DecodeResponse(SasLayouts.For(command)!, result.Frame);
}
