using SasWorkbench.Core.Polling;
using SasWorkbench.Core.Protocol;
using SasWorkbench.Core.Wire;

namespace SasWorkbench.Core.Scripting;

/// <summary>The hand pays a run has read with $1B and heard no $52 for since, by channel and machine.</summary>
/// <remarks>
/// A machine keeping the hand pay queue answers a second $1B with zeros once the first was read, so a case that ends
/// between the read and the reset leaves a hand pay the next $1B cannot see. The run remembers it here instead, and
/// forgets it only on the $52 that says the hand pay was reset, or when a settle has acted on it.
/// </remarks>
public sealed class OpenHandpays
{
    private const byte HandpayInformation = 0x1B;
    private const byte HandpayWasReset = 0x52;

    private readonly Lock _gate = new();
    private readonly Dictionary<(SasChannel Channel, byte Machine), long> _open = [];

    /// <summary>Takes note of a $1B reply with a non-zero amount; every other reply is ignored.</summary>
    public void Answered(SasChannel channel, SasAddress machine, LongPollResult result)
    {
        if (result.Command != HandpayInformation || result.Outcome != LongPollOutcome.Answered)
            return;

        // The decoder reports a short or foreign frame as a decode with no fields rather than throwing, so it reads as zero.
        long amount = SasMessageDecoder.DecodeResponse(SasLayouts.For(HandpayInformation)!, result.Frame)
            .Number("amount") ?? 0;
        if (amount <= 0)
            return;

        lock (_gate)
            _open[(channel, machine.Value)] = amount;
    }

    /// <summary>Forgets the hand pay on that machine once its $52 is heard; one with no machine recorded clears the channel.</summary>
    public void Heard(ExceptionReport report)
    {
        if (report.Code != HandpayWasReset)
            return;

        lock (_gate)
        {
            if (report.Address is { } machine)
            {
                _open.Remove((report.Channel, machine.Value));
                return;
            }

            foreach (var key in _open.Keys.Where(key => key.Channel == report.Channel).ToList())
                _open.Remove(key);
        }
    }

    /// <summary>The amount of the hand pay read on that machine and not yet reset, or null.</summary>
    public long? Of(SasChannel channel, SasAddress machine)
    {
        lock (_gate)
            return _open.TryGetValue((channel, machine.Value), out long amount) ? amount : null;
    }

    /// <summary>Drops what is remembered for that machine.</summary>
    public void Forget(SasChannel channel, SasAddress machine)
    {
        lock (_gate)
            _open.Remove((channel, machine.Value));
    }
}
