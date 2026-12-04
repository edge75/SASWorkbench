using SasWorkbench.Core.Diagnostics;

namespace SasWorkbench.Cli;

/// <summary>Says on the console when a command's wire record no longer starts at its first message.</summary>
internal static class WireGapWarning
{
    /// <summary>Prints the log's gap, if it has one, with what the record belongs to.</summary>
    public static void Print(WireLog log, string? whose = null)
    {
        if (log.Gap() is { } gap)
            Console.WriteLine($"  warning: {(whose is null ? string.Empty : whose + ": ")}{gap}");
    }
}
