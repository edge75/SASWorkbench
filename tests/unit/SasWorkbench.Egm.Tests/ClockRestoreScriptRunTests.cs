using SasWorkbench.Core.Scripting;

namespace SasWorkbench.Egm.Tests;

/// <summary>
/// D65 end to end against the software machine: a case sends today plus n days at noon, reads that
/// date back, and the host puts the real time back on the machine when the case ends — on a pass, on
/// a failure and on a cancelled run alike.
/// </summary>
public class ClockRestoreScriptRunTests
{
    private static (TestOutcome Result, ScriptRunner Runner) Run(string script)
    {
        var runner = new ScriptRunner(new ScriptRunnerOptions
        {
            Stimulus = StimulusBackend.Software,
            Environment = SoftwareMachineEnvironment.For(),
            PollInterval = TimeSpan.FromMilliseconds(20),
            ResponseTimeout = TimeSpan.FromMilliseconds(300),
            QuietGap = TimeSpan.FromMilliseconds(15),
        });

        IReadOnlyList<ScriptDocument> documents = [ScriptParser.Parse(script, "clock.sas")];
        RunReport report = runner.RunAll(documents, TestContext.Current.CancellationToken);
        return (report.Tests[0], runner);
    }

    private static string Explain(TestOutcome result) =>
        string.Join('\n', result.Steps.Select(s => s.ToString()));

    private static StepResult Restore(TestOutcome result) =>
        Assert.Single(result.Steps, s => s.Description == ScriptRunner.ClockRestoreDescription);

    [Fact]
    public void A_relative_date_is_read_back_and_the_real_time_is_put_back_afterwards()
    {
        (TestOutcome result, ScriptRunner runner) = Run("""
            host connect loopback address 01
            host poll every 20ms
            host expect link up within 2s
            host send lp 7F data clock+2d
            host send lp 7E
            host expect field year of lp 7E == clock+2d.year
            host expect field month of lp 7E == clock+2d.month
            host expect field day of lp 7E == clock+2d.day
            host expect field hour of lp 7E == 12
            host expect field minute of lp 7E <= clock+2d.minute + 1
            """);

        Assert.True(result.Verdict == Verdict.Pass, Explain(result));
        StepResult restore = Restore(result);
        Assert.Equal(Verdict.Pass, restore.Verdict);
        Assert.StartsWith("clock restored to", restore.Actual, StringComparison.Ordinal);
        Assert.Null(runner.ClockWarning());
    }

    [Fact]
    public void A_case_that_fails_after_moving_the_clock_still_puts_it_back()
    {
        (TestOutcome result, ScriptRunner runner) = Run("""
            host connect loopback address 01
            host poll every 20ms
            host expect link up within 2s
            host send lp 7F data clock+2d to 00
            host send lp 7E
            host expect field year of lp 7E == 1999
            """);

        Assert.Equal(Verdict.Fail, result.Verdict);
        Assert.Equal(Verdict.Pass, Restore(result).Verdict);
        Assert.Null(runner.ClockWarning());
    }

    [Fact]
    public void A_case_that_never_sets_the_clock_has_nothing_put_back()
    {
        (TestOutcome result, _) = Run("""
            host connect loopback address 01
            host poll every 20ms
            host expect link up within 2s
            host send lp 7E
            """);

        Assert.DoesNotContain(result.Steps, s => s.Description == ScriptRunner.ClockRestoreDescription);
    }

    [Fact]
    public async Task A_cancelled_run_stops_between_steps_and_still_puts_the_clock_back()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var finished = new List<TestOutcome>();
        var runner = new ScriptRunner(new ScriptRunnerOptions
        {
            Stimulus = StimulusBackend.Software,
            Environment = SoftwareMachineEnvironment.For(),
            PollInterval = TimeSpan.FromMilliseconds(20),
            ResponseTimeout = TimeSpan.FromMilliseconds(300),
            QuietGap = TimeSpan.FromMilliseconds(15),
            OnTestFinished = finished.Add,
        });

        // The cancel lands as the clock is set, so the case ends before its wait and the second never starts.
        ScriptDocument document = ScriptParser.Parse("""
            test "moves the clock" {
              host connect loopback address 01
              host poll every 20ms
              host expect link up within 2s
              host send lp 7F data clock+2d
              host wait 1500ms
              host send lp 7E
            }

            test "never runs" {
              host connect loopback address 01
            }
            """, "clock.sas");

        Task cancelling = Task.Run(async () =>
        {
            while (!runner.ClockAtRisk)
                await Task.Delay(5, TestContext.Current.CancellationToken);
            cancel.Cancel();
        }, TestContext.Current.CancellationToken);
        Assert.Throws<OperationCanceledException>(() => runner.RunAll([document], cancel.Token));

        await cancelling;
        TestOutcome moved = Assert.Single(finished);
        Assert.Contains(moved.Steps, s => s.Reason == "the run was cancelled");
        Assert.Equal(Verdict.Pass, Restore(moved).Verdict);
        Assert.Null(runner.ClockWarning());
    }
}