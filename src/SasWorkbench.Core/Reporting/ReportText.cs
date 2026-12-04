namespace SasWorkbench.Core.Reporting;

/// <summary>Sentences every human-readable report says the same way.</summary>
internal static class ReportText
{
    /// <summary>What a reader of a stopped run needs to know before reading its results.</summary>
    public const string Interrupted =
        "The test that was running is a skip, whatever its steps had shown so far, and the tests after it never started.";
}
