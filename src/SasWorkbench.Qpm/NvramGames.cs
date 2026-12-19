using SasWorkbench.Core.Protocol;

namespace SasWorkbench.Qpm;

/// <summary>One denomination slot of one game, as the machine's memory holds it.</summary>
/// <param name="Game">The game, from 1.</param>
/// <param name="Slot">The slot the denomination was given, from 0.</param>
/// <param name="DenominationCents">The denomination the slot holds.</param>
/// <param name="MasterEnabled">Switched on from the audit menu.</param>
/// <param name="NetworkEnabled">Switched on by the host link.</param>
public sealed record NvramGameSlot(
    int Game, int Slot, uint DenominationCents, bool MasterEnabled, bool NetworkEnabled);

/// <summary>
/// Reads and switches on the games' enable records in a memory QSP 2.3.6.32 (layout 19) or v2.3.8.19 (revision 21) wrote.
/// </summary>
/// <remarks>
/// That build keeps one enable record per denomination a game has had, and a denomination chosen in
/// the audit menu after the memory was cleared starts switched off, so a machine configured by hand
/// can come up with no game enabled at all. This does what the Games Enable page does, from outside.
/// </remarks>
public static class NvramGames
{
    /// <summary>Where game 1's slots start and how far apart games are, per revision, read from memories each wrote.</summary>
    private static readonly Dictionary<uint, (int FirstGameSlots, int GameStride)> Maps = new()
    {
        [19] = (0x01034E, 0x954),
        [21] = (0x010476, 0xABC),
    };

    private const int SlotCount = 8;
    private const int MasksOffset = SlotCount * 4;
    private const int MaxGames = 64;
    private const ushort MasterBit = 0x1;
    private const ushort NetworkBit = 0x2;
    private const ushort KnownBits = 0x7;

    /// <summary>Where game 1's slots start and the distance between games, in one revision.</summary>
    /// <exception cref="KeyNotFoundException">That revision's games are not mapped.</exception>
    public static (int FirstGameSlots, int GameStride) MapFor(uint layout) => Maps[layout];

    /// <summary>Every assigned slot of every game, in game and slot order.</summary>
    /// <exception cref="QpmUnavailableException">
    /// It is not a memory in a revision whose games are mapped, or game 1's records do not hold a game's denominations.
    /// </exception>
    public static IReadOnlyList<NvramGameSlot> Read(byte[] memory)
    {
        (int bank, uint layout, int first, int stride) = CheckedBank(memory);
        var slots = new List<NvramGameSlot>();
        for (int game = 1; game <= MaxGames; game++)
        {
            int records = bank + first + ((game - 1) * stride);
            if (records + MasksOffset + (SlotCount * 2) > bank + NvramConfiguration.BankBytes)
                break;

            string? fault = Fault(memory, records);
            if (fault is not null)
            {
                if (game == 1)
                {
                    throw new QpmUnavailableException(
                        $"game 1's records {fault}, so the games are not where revision {layout} "
                        + "puts them. Refusing to write them at a guess");
                }

                break;
            }

            int before = slots.Count;
            for (int slot = 0; slot < SlotCount; slot++)
            {
                uint cents = DoubleWord(memory, records + (slot * 4));
                if (cents == 0)
                    break;

                ushort mask = Word(memory, records + MasksOffset + (slot * 2));
                slots.Add(new NvramGameSlot(game, slot, cents,
                    (mask & MasterBit) != 0, (mask & NetworkBit) != 0));
            }

            if (slots.Count == before)
                break;
        }

        return slots;
    }

    /// <summary>
    /// Switches on, from the menu and the host link, every slot whose denomination the accounting
    /// unit divides; a slot already on stays on.
    /// </summary>
    /// <returns>The memory with the change applied, resealed. The original is untouched.</returns>
    /// <exception cref="QpmUnavailableException">As for <see cref="Read"/>.</exception>
    public static byte[] WithGamesEnabled(byte[] memory)
    {
        IReadOnlyList<NvramGameSlot> slots = Read(memory);
        (int bank, _, int first, int stride) = CheckedBank(memory);
        uint unit = NvramConfiguration.Read(memory).AccountingDenominationCents;

        var written = new byte[NvramConfiguration.MemoryBytes];
        memory.AsSpan(bank, NvramConfiguration.BankBytes).CopyTo(written);
        foreach (NvramGameSlot slot in slots)
        {
            if (slot.DenominationCents % unit != 0)
                continue;

            int at = first + ((slot.Game - 1) * stride) + MasksOffset + (slot.Slot * 2);
            ushort mask = (ushort)(Word(written, at) | MasterBit | NetworkBit);
            written[at] = (byte)mask;
            written[at + 1] = (byte)(mask >> 8);
        }

        NvramConfiguration.Reseal(written);
        return written;
    }

    private static (int Bank, uint Layout, int FirstGameSlots, int GameStride) CheckedBank(byte[] memory)
    {
        ArgumentNullException.ThrowIfNull(memory);
        int bank = NvramConfiguration.SoundBank(memory);
        uint version = DoubleWord(memory, bank + 4);
        if (!Maps.TryGetValue(version, out (int FirstGameSlots, int GameStride) map))
        {
            throw new QpmUnavailableException(
                $"this memory is arranged in revision {version}, and where the games' enable "
                + $"records sit has only been established for revision {string.Join(", ", Maps.Keys)}");
        }

        return (bank, version, map.FirstGameSlots, map.GameStride);
    }

    /// <summary>Why a game's records cannot be a game's, or null when they can.</summary>
    private static string? Fault(byte[] memory, int records)
    {
        var seen = new HashSet<uint>();
        bool ended = false;
        for (int slot = 0; slot < SlotCount; slot++)
        {
            uint cents = DoubleWord(memory, records + (slot * 4));
            ushort mask = Word(memory, records + MasksOffset + (slot * 2));
            if ((mask & ~KnownBits) != 0)
                return $"carry enable bits no machine sets (slot {slot} reads ${mask:X4})";

            if (cents == 0)
            {
                ended = true;
                if (mask != 0)
                    return $"switch on slot {slot}, which holds no denomination";
                continue;
            }

            if (ended)
                return $"hold a denomination in slot {slot} after an empty one";
            if (cents > int.MaxValue || SasDenomination.CodeFor((int)cents) is null)
                return $"hold {cents} cents in slot {slot}, which is not a denomination";
            if (!seen.Add(cents))
                return $"hold {cents} cents in two slots";
        }

        return null;
    }

    private static ushort Word(byte[] memory, int offset) =>
        (ushort)(memory[offset] | (memory[offset + 1] << 8));

    private static uint DoubleWord(byte[] memory, int offset) =>
        (uint)(memory[offset] | (memory[offset + 1] << 8)
               | (memory[offset + 2] << 16) | (memory[offset + 3] << 24));
}
