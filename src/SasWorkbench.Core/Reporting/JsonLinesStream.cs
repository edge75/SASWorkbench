using System.Text;
using SasWorkbench.Core.Diagnostics;
using SasWorkbench.Core.Scripting;

namespace SasWorkbench.Core.Reporting;

/// <summary>
/// Writes a run's JSON lines while it runs, so a run that is killed still leaves a readable record
/// of everything up to the moment it died.
/// </summary>
/// <remarks>
/// <para>
/// Each test is written as unfinished when it starts, because a process that is killed never gets
/// to say otherwise. A run that ends, however it ends, replaces the file with the complete report
/// through <see cref="Complete"/>, so the streamed form only survives when nothing else could.
/// </para>
/// <para>
/// Every line is flushed as it is written. A record that ends mid-line is reported by the reader
/// as one line it could not read, and everything before it still reads.
/// </para>
/// </remarks>
public sealed class JsonLinesStream : IRunRecorder, IDisposable
{
    /// <summary>The skip reason a test carries until the run says how it ended.</summary>
    public const string Unfinished = "the run stopped before this test finished";

    private readonly Lock _gate = new();
    private StreamWriter? _writer;

    /// <summary>Starts the file with a header that says the run has not finished.</summary>
    public JsonLinesStream(string path, DateTimeOffset startedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Path = path;

        if (System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path)) is { } directory)
            Directory.CreateDirectory(directory);

        _writer = new StreamWriter(
            new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = true,
            NewLine = "\n",
        };

        Append(new
        {
            kind = "run",
            startedAt,
            verdict = Verdict.Skip.ToString(),
            unfinished = true,
            provenance = Array.Empty<object>(),
            capabilities = Array.Empty<string>(),
        });
    }

    /// <summary>Where the record is written.</summary>
    public string Path { get; }

    /// <summary>Why streaming stopped early, or null while every line has been written.</summary>
    public string? Fault { get; private set; }

    public void TestStarted(ScriptTest test, DateTimeOffset startedAt)
    {
        ArgumentNullException.ThrowIfNull(test);

        Append(JsonLinesReportWriter.TestRecord(new TestOutcome
        {
            Name = test.Name,
            Location = test.Location,
            Verdict = Verdict.Skip,
            SkipReason = Unfinished,
            Tags = test.Tags,
            Requirements = test.Requirements,
            Machine = test.Machine,
            StartedAt = startedAt,
        }));
    }

    public void TestFinished(TestOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        Append(JsonLinesReportWriter.OutcomeRecord(outcome));
    }

    public void Step(string test, StepResult step) => Append(JsonLinesReportWriter.StepRecord(test, step));

    public void Wire(string test, WireRecord record) => Append(JsonLinesReportWriter.WireLine(test, record));

    /// <summary>
    /// Replaces the streamed record with the complete report and stops streaming; null when done,
    /// otherwise why the streamed record was left as it was.
    /// </summary>
    public string? Complete(RunReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        Close();
        string staging = Path + ".partial";
        try
        {
            File.WriteAllText(staging, new JsonLinesReportWriter().Render(report));
            File.Move(staging, Path, overwrite: true);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(staging);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                // Left behind under its own name, so a reader still finds the streamed record first.
            }

            return $"the complete report could not replace {Path} ({ex.Message}); it holds what was streamed";
        }
    }

    public void Dispose() => Close();

    private void Append(object record)
    {
        string line = JsonLinesReportWriter.Line(record);
        lock (_gate)
        {
            if (_writer is null)
                return;

            try
            {
                _writer.WriteLine(line);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                // Never thrown into the runner or a poll thread: the run goes on and the record says where it stopped.
                Fault = $"streaming to {Path} stopped at {DateTimeOffset.UtcNow:u}: {ex.Message}";
                _writer = null;
            }
        }
    }

    private void Close()
    {
        lock (_gate)
        {
            try
            {
                _writer?.Dispose();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Fault ??= $"streaming to {Path} could not be flushed: {ex.Message}";
            }

            _writer = null;
        }
    }
}
