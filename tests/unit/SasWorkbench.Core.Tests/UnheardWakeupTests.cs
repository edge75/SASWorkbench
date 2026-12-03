using SasWorkbench.Core.Reporting;
using SasWorkbench.Core.Scripting;
using SasWorkbench.Core.Transport;

namespace SasWorkbench.Core.Tests;

/// <summary>
/// A serial port sends the wakeup bit but reads every received byte as data, so a machine's
/// loop-break chirp arrives as its bare address byte. These pin that the link says so, that a case
/// needing the chirp is withheld with that reason rather than failed, and that the run's record keeps it.
/// </summary>
public sealed class UnheardWakeupTests
{
    private static Requirement Need(string key) => new(new SourceLocation("t.sas", 1), key);

    [Fact]
    public void A_withheld_capability_is_unmet_with_the_reason_it_was_taken_away()
    {
        CapabilitySet set = CapabilityProbe.Baseline().Without(CapabilityProbe.Chirp, CapabilityProbe.ChirpUnheard);

        Assert.False(set.Has(CapabilityProbe.Chirp));
        Assert.False(set.Satisfies(Need(CapabilityProbe.Chirp), out string reason));
        Assert.Equal(CapabilityProbe.ChirpUnheard, reason);

        // Adding more capabilities afterwards keeps the reason for the one taken away.
        Assert.False(set.With("stimulus.door.main", "yes").Satisfies(Need(CapabilityProbe.Chirp), out string kept));
        Assert.Equal(CapabilityProbe.ChirpUnheard, kept);
    }

    [Fact]
    public void Offering_a_withheld_capability_again_makes_it_available()
    {
        CapabilitySet set = CapabilityProbe.Baseline()
            .Without(CapabilityProbe.Chirp, CapabilityProbe.ChirpUnheard)
            .With(CapabilityProbe.Chirp, "yes");

        Assert.True(set.Satisfies(Need(CapabilityProbe.Chirp), out _));
    }

    [Fact]
    public void An_unrelated_missing_capability_keeps_the_ordinary_reason()
    {
        CapabilitySet set = CapabilityProbe.Baseline().Without(CapabilityProbe.Chirp, CapabilityProbe.ChirpUnheard);

        Assert.False(set.Satisfies(Need("host.collision"), out string reason));
        Assert.Equal("this environment provides no 'host.collision'", reason);
    }

    [Fact]
    public void A_serial_port_sends_the_wakeup_bit_but_does_not_hear_it()
    {
        TransportCapabilities caps = new SerialTransport(new SerialTransportOptions("COM99")).Capabilities;
        if (!caps.CarriesWakeupBit)
            return; // A platform that refuses serial outright has nothing to hear.

        Assert.False(caps.HearsWakeupBit);
        Assert.Contains("not seen on received bytes", caps.Caveat);
    }

    [Fact]
    public void Tcp_and_loopback_hear_the_wakeup_bit()
    {
        Assert.True(new TransportCapabilities(TransportKind.Tcp, true, TransportFidelity.Proven).HearsWakeupBit);
    }

    [Fact]
    public void The_record_keeps_that_the_wakeup_bit_was_not_heard()
    {
        var report = new RunReport
        {
            Provenance =
            [
                new RunProvenance("serial COM6 @ 19200", TransportFidelity.Unverified, StimulusBackend.None, "caveat")
                {
                    WakeupBitHeard = false,
                },
            ],
        };

        JsonLinesReader.Result read = JsonLinesReader.Read(
            new JsonLinesReportWriter().Render(report).Split('\n', StringSplitOptions.RemoveEmptyEntries));

        Assert.Empty(read.Problems);
        Assert.False(Assert.Single(read.Report.Provenance).WakeupBitHeard);
    }

    [Fact]
    public void A_record_written_before_the_field_existed_reads_as_heard()
    {
        var report = new RunReport
        {
            Provenance = [new RunProvenance("tcp 127.0.0.1:9760", TransportFidelity.Proven, StimulusBackend.None, null)],
        };

        string[] lines = new JsonLinesReportWriter().Render(report)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Replace(",\"wakeupBitHeard\":true", string.Empty))
            .ToArray();
        Assert.DoesNotContain(lines, l => l.Contains("wakeupBitHeard"));

        Assert.True(Assert.Single(JsonLinesReader.Read(lines).Report.Provenance).WakeupBitHeard);
    }
}
