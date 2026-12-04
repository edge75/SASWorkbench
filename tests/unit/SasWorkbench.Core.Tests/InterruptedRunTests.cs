using SasWorkbench.Core.Diagnostics;
using SasWorkbench.Core.Polling;
using SasWorkbench.Core.Reporting;
using SasWorkbench.Core.Scripting;
using SasWorkbench.Core.Session;
using SasWorkbench.Core.Transport;
using SasWorkbench.Core.Wire;

namespace SasWorkbench.Core.Tests;

/// <summary>
/// A run that is stopped before it ends: what its report says, and what is left of it on disk when
/// the process dies without writing one.
/// </summary>
public class InterruptedRunTests
{
    private static readonly SourceLocation Here = new("door.sas", 2);
    private static readonly DateTimeOffset Start = new(2026, 12, 4, 16, 14, 32, TimeSpan.Zero);

    private static TestOutcome Passed(string name) => new()
    {
        Name = name,
        Location = Here,
        Verdict = Verdict.Pass,
        StartedAt = Start,
        Steps = [new StepResult(Here, "send lp 1C to 01", Verdict.Pass, "a reply", "Answered") { IsAssertion = true }],
    };

    private static TestOutcome NotReached(string name) => new()
    {
        Name = name,
        Location = Here,
        Verdict = Verdict.Skip,
        SkipReason = "the run was stopped before this test",
        StartedAt = Start,
    };

    /// <summary>
    /// The tests a stopped run never reached made no claim, so the run cannot be green even when
    /// everything it did reach passed.
    /// </summary>
    [Fact]
    public void A_stopped_run_whose_tests_passed_is_not_a_pass()
    {
        var report = new RunReport
        {
            Tests = [Passed("door"), NotReached("logic door")],
            StartedAt = Start,
            InterruptedAt = Start.AddMinutes(4),
        };

        Assert.Equal(Verdict.Skip, report.Verdict);
        Assert.Equal(RunReport.InterruptedExitCode, report.ExitCode);
        Assert.StartsWith("interrupted at 16:18:32Z: 1 passed, 1 skipped", report.Summary());
    }

    [Fact]
    public void A_failure_found_before_the_stop_is_still_a_failure()
    {
        TestOutcome failed = Passed("door") with { Verdict = Verdict.Fail };
        var report = new RunReport
        {
            Tests = [failed, NotReached("logic door")],
            InterruptedAt = Start.AddMinutes(4),
        };

        Assert.Equal(Verdict.Fail, report.Verdict);
        Assert.Equal(1, report.ExitCode);
    }

    [Fact]
    public void A_run_that_ended_on_its_own_is_unchanged()
    {
        var report = new RunReport { Tests = [Passed("door")], StartedAt = Start };

        Assert.Equal(Verdict.Pass, report.Verdict);
        Assert.Equal(0, report.ExitCode);
        Assert.DoesNotContain("interrupted", report.Summary());
    }

    [Fact]
    public void The_stop_survives_a_trip_through_the_json_lines()
    {
        var report = new RunReport
        {
            Tests = [Passed("door"), NotReached("logic door")],
            StartedAt = Start,
            InterruptedAt = Start.AddMinutes(4),
        };

        string lines = new JsonLinesReportWriter().Render(report);
        JsonLinesReader.Result read = JsonLinesReader.Read(lines.Split('\n'));

        Assert.Empty(read.Problems);
        Assert.Equal(Start.AddMinutes(4), read.Report.InterruptedAt);
        Assert.Equal(Verdict.Skip, read.Report.Verdict);
        Assert.Equal("the run was stopped before this test", read.Report.Tests[1].SkipReason);
    }

    [Fact]
    public void Every_readable_report_says_the_run_was_stopped_before_its_results()
    {
        var report = new RunReport
        {
            Tests = [Passed("door")],
            StartedAt = Start,
            InterruptedAt = Start.AddMinutes(4),
        };

        string markdown = new MarkdownReportWriter().Render(report);
        string html = new HtmlReportWriter().Render(report);
        string junit = new JUnitReportWriter().Render(report);

        Assert.Contains("Stopped at 2026-12-04 16:18:32Z, before the run finished.", markdown);
        Assert.True(markdown.IndexOf("Stopped at", StringComparison.Ordinal)
                    < markdown.IndexOf("door", StringComparison.Ordinal));
        Assert.Contains("Stopped at 2026-12-04 16:18:32Z", html);
        Assert.Contains("interrupted=\"2026-12-04T16:18:32.0000000+00:00\"", junit);
    }

    /// <summary>
    /// A process killed from outside writes nothing at the end, so what was streamed is all there
    /// is. A door test stopped after four minutes once left no record at all.
    /// </summary>
    [Fact]
    public void A_run_killed_mid_test_leaves_everything_it_did_until_then()
    {
        string path = Path.Combine(Path.GetTempPath(), $"saswb-stream-{Guid.NewGuid():N}", "run.jsonl");
        var test = new ScriptTest { Name = "door", Location = Here };

        // Disposed without Complete, as a process that dies is.
        using (var stream = new JsonLinesStream(path, Start))
        {
            stream.TestStarted(test, Start);
            var answered = new StepResult(Here, "send lp 1C to 01", Verdict.Pass, "a reply", "Answered", At: TimeSpan.FromSeconds(1));
            stream.Step("door", answered with { IsAssertion = true });
            stream.Wire("door", new WireRecord(0, WireDirection.Receive, SasChannel.One,
                TimeSpan.FromSeconds(3), [SasSymbol.Data8(0x12)], null));
        }

        try
        {
            JsonLinesReader.Result read = JsonLinesReader.ReadFile(path);

            Assert.Empty(read.Problems);
            TestOutcome door = Assert.Single(read.Report.Tests);
            Assert.Equal(Verdict.Skip, door.Verdict);
            Assert.Equal(JsonLinesStream.Unfinished, door.SkipReason);
            Assert.Single(door.Steps);
            Assert.Equal("0.12", Assert.Single(door.Wire).ToHex());

            // Stopped at the last thing the file describes, and never a pass.
            Assert.Equal(Start.AddSeconds(3), read.Report.InterruptedAt);
            Assert.Equal(RunReport.InterruptedExitCode, read.Report.ExitCode);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    /// <summary>
    /// A test that finished before the process died says how it finished, rather than reading as
    /// one the kill cut short.
    /// </summary>
    [Fact]
    public void A_test_that_finished_before_the_kill_keeps_its_verdict()
    {
        string path = Path.Combine(Path.GetTempPath(), $"saswb-stream-{Guid.NewGuid():N}", "run.jsonl");

        using (var stream = new JsonLinesStream(path, Start))
        {
            stream.TestStarted(new ScriptTest { Name = "door", Location = Here }, Start);
            stream.TestFinished(Passed("door") with { Duration = TimeSpan.FromSeconds(5) });
            stream.TestStarted(new ScriptTest { Name = "logic door", Location = Here }, Start.AddSeconds(5));
        }

        try
        {
            JsonLinesReader.Result read = JsonLinesReader.ReadFile(path);

            Assert.Empty(read.Problems);
            Assert.Equal([Verdict.Pass, Verdict.Skip], read.Report.Tests.Select(t => t.Verdict));
            Assert.Null(read.Report.Tests[0].SkipReason);
            Assert.Equal(JsonLinesStream.Unfinished, read.Report.Tests[1].SkipReason);
            Assert.NotNull(read.Report.InterruptedAt);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    /// <summary>
    /// A disk that fills mid-run must not take the run, or a poll thread, down with it: the
    /// stream stops and says why, and the run's own verdict is untouched.
    /// </summary>
    [Fact]
    public void A_stream_that_cannot_write_says_so_instead_of_throwing()
    {
        string path = Path.Combine(Path.GetTempPath(), $"saswb-stream-{Guid.NewGuid():N}", "run.jsonl");
        var stream = new JsonLinesStream(path, Start);
        try
        {
            stream.Dispose();
            stream.Step("door", new StepResult(Here, "send lp 1C to 01", Verdict.Pass));
            Assert.Null(stream.Fault);

            // Blocks the rename the way a viewer holding the file open does on Windows.
            Directory.CreateDirectory(path + ".partial");
            string? unwritten = stream.Complete(new RunReport { Tests = [Passed("door")], StartedAt = Start });

            Assert.NotNull(unwritten);
            Assert.Contains(path, unwritten);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Fact]
    public void A_run_that_ends_replaces_the_streamed_record_with_the_whole_report()
    {
        string path = Path.Combine(Path.GetTempPath(), $"saswb-stream-{Guid.NewGuid():N}", "run.jsonl");
        var report = new RunReport { Tests = [Passed("door")], StartedAt = Start };

        using (var stream = new JsonLinesStream(path, Start))
        {
            stream.TestStarted(new ScriptTest { Name = "door", Location = Here }, Start);
            stream.Complete(report);
        }

        try
        {
            Assert.Equal(new JsonLinesReportWriter().Render(report), File.ReadAllText(path));
            Assert.False(File.Exists(path + ".partial"));
            Assert.Null(JsonLinesReader.ReadFile(path).Report.InterruptedAt);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Fact]
    public void A_host_hands_on_each_message_as_it_happens()
    {
        var live = new List<WireRecord>();
        using var bus = new LoopbackBus();
        using var hosts = new ChannelHosts(record =>
        {
            lock (live)
                live.Add(record);
        });
        using var engine = new PollEngine(bus.Host, new PollEngineOptions
        {
            Address = SasAddress.Of(1),
            PollInterval = TimeSpan.FromMilliseconds(20),
            ResponseTimeout = TimeSpan.FromMilliseconds(20),
            LinkDownAfter = TimeSpan.FromSeconds(30),
        });
        hosts.Add(SasChannel.One, engine, new ClockBase(TimeSpan.FromSeconds(5)));

        engine.Start();
        Assert.True(SpinWait.SpinUntil(() => { lock (live) return live.Count >= 4; }, TimeSpan.FromSeconds(10)));
        hosts.StopAll();

        IReadOnlyList<WireRecord> kept = hosts.Wire();
        lock (live)
        {
            Assert.Equal(kept.Count, live.Count);
            Assert.Equal(kept.Select(r => r.ToHex()), live.Select(r => r.ToHex()));
            Assert.Equal(kept.Select(r => r.Elapsed), live.Select(r => r.Elapsed));
            Assert.Equal(Enumerable.Range(0, live.Count).Select(i => (long)i), live.Select(r => r.Sequence));
        }
    }
}
