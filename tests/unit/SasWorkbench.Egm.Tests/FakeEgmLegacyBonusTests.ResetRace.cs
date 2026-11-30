using SasWorkbench.Core.Polling;
using SasWorkbench.Core.Protocol;
using SasWorkbench.Core.Scripting;

namespace SasWorkbench.Egm.Tests;

/// <summary>
/// The attendant's reset racing a bonus the reset releases: GSA 15.12 failed once in a loaded tree run
/// with no $51 after the reset and $1B reading zero.
/// </summary>
public sealed partial class FakeEgmLegacyBonusTests
{
    /// <summary>
    /// A bonus above the jackpot limit, held by the game's hand pay, must become the next hand pay the
    /// library knows of: $51 is raised and $1B reads it. The reset once cleared the lockup and only later
    /// reset it with the library; a game ending in that gap paid the escrow into a hand pay the library
    /// never registered, because it still thought the old one was open. Across each reset a second
    /// thread plays games with no wager, so a game end lands inside any such gap.
    /// </summary>
    [Fact]
    public void A_bonus_released_during_the_attendant_reset_is_registered_as_the_next_hand_pay()
    {
        Start();
        Machine.SetJackpotLimit(400);
        Drain();

        for (int round = 0; round < 5; round++)
        {
            Machine.RaiseHandpay(HandpayKind.Jackpot, 100000);
            Award(600, 0x00);
            Assert.Equal(100000 / Machine.AccountingCents, ReadHandpayAmount());

            Assert.True(ResetWhilePlaying(), $"round {round}: there was no hand pay to reset");
            Assert.True(Wait(() => Machine.HandpayPending), $"round {round}: the bonus did not lock the machine up");

            // The host takes $52 and then the bonus's $51, as 15.12 expects them, before reading it.
            List<byte> reported = Drain();
            Assert.True(reported.Contains(0x52) && reported.Contains(0x51),
                $"round {round}: reported {Convert.ToHexString([.. reported])}");
            Assert.Equal(600, ReadHandpayAmount());

            Assert.True(Machine.ResetHandpay());
            Drain();
        }
    }

    /// <summary>
    /// Resets the hand pay while another thread presses play with no wager, released at the same moment;
    /// four games, so their start and end reports leave room in the exception buffer for the hand pays'.
    /// </summary>
    private bool ResetWhilePlaying()
    {
        bool go = false;
        var player = new Thread(() =>
        {
            while (!Volatile.Read(ref go))
                Thread.SpinWait(1);

            for (int game = 0; game < 4; game++)
            {
                try
                {
                    Machine.PlayGames(1, 0);
                }
                catch (InvalidOperationException)
                {
                    // Refused while the machine is locked up; the player keeps pressing.
                }
            }
        }) { IsBackground = true };

        player.Start();
        Volatile.Write(ref go, true);
        bool reset = Machine.ResetHandpay();
        player.Join();
        return reset;
    }

    /// <summary>Reads $1B's amount, acknowledging the reading so the queue moves on.</summary>
    private long ReadHandpayAmount()
    {
        LongPollResult result = Host.Execute(0x1B, []);
        Assert.Equal(LongPollOutcome.Answered, result.Outcome);
        long amount = SasMessageDecoder.DecodeResponse(SasLayouts.For(0x1B)!, result.Frame).Number("amount")!.Value;
        Host.Synchronise();
        return amount;
    }
}
