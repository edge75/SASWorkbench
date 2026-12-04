using SasWorkbench.Core.Diagnostics;

namespace SasWorkbench.Core.Scripting;

/// <summary>
/// Receives a run as it happens, so a record of it survives a run that never reaches its end.
/// </summary>
/// <remarks>
/// Calls come from two threads: steps and test starts from the runner, wire records from each
/// host's poll thread, so an implementation serialises them itself. An implementation must not
/// throw: one that cannot record says so in what it hands back, rather than stopping the run.
/// </remarks>
public interface IRunRecorder
{
    /// <summary>A test is about to run.</summary>
    void TestStarted(ScriptTest test, DateTimeOffset startedAt);

    /// <summary>A test ended, however it ended.</summary>
    void TestFinished(TestOutcome outcome);

    /// <summary>A step of the named test reached its result.</summary>
    void Step(string test, StepResult step);

    /// <summary>A message crossed the wire during the named test, on the run's clock.</summary>
    void Wire(string test, WireRecord record);
}
