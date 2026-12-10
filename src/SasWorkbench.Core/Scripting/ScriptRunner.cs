using System.Diagnostics;
using SasWorkbench.Core.Tickets;
using System.Globalization;
using SasWorkbench.Core.Diagnostics;
using SasWorkbench.Core.Polling;
using SasWorkbench.Core.Protocol;
using SasWorkbench.Core.Session;
using SasWorkbench.Core.Transport;
using SasWorkbench.Core.Wire;

namespace SasWorkbench.Core.Scripting;

/// <summary>How a run should behave.</summary>
public sealed record ScriptRunnerOptions
{
    /// <summary>What should drive the gaming machine.</summary>
    public StimulusBackend Stimulus { get; init; } = StimulusBackend.None;

    /// <summary>Asks a person to do something, for the manual backend.</summary>
    public StimulusPrompt? AskPerson { get; init; }

    /// <summary>How long a person is given to answer a manual prompt before the step is skipped.</summary>
    public TimeSpan PromptDeadline { get; init; } = ManualStimulusBackend.DefaultDeadline;

    /// <summary>Whether the host waits for the machine to connect or dials it.</summary>
    public TcpRole TcpRole { get; init; } = TcpRole.Listen;

    /// <summary>How long to wait for a peer to appear before skipping the test.</summary>
    public TimeSpan PeerTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>The poll interval a script has not overridden.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(200);

    /// <summary>How long to wait for the machine to answer one poll.</summary>
    public TimeSpan ResponseTimeout { get; init; } = TimeSpan.FromMilliseconds(200);

    /// <summary>How long a quiet line means a reply has ended.</summary>
    public TimeSpan QuietGap { get; init; } = TimeSpan.FromMilliseconds(20);

    /// <summary>
    /// What the stimulus backend would offer, for a case judged without a link; null for the
    /// backend's fixed table.
    /// </summary>
    /// <remarks>
    /// A backend whose offer depends on the machine, such as the peripheral driver, can still say
    /// from the machine's configuration what it would offer. Without that, a case that opens no
    /// link names a button the machine has as the reason it was skipped.
    /// </remarks>
    public IReadOnlyDictionary<string, string?>? StimulusOffer { get; init; }

    /// <summary>Builds the link and the stimulus. Defaults to a real link with no stimulus.</summary>
    public EnvironmentFactory Environment { get; init; } = DefaultEnvironment.Create;

    /// <summary>Called as each test finishes, so a caller can print progress.</summary>
    public Action<TestOutcome>? OnTestFinished { get; init; }

    /// <summary>
    /// Where to record the run as one ordered stream. Supplying one lets a caller watch a run
    /// live, and puts the run's steps on the same clock as the wire it produced.
    /// </summary>
    public SessionLog? Log { get; init; }

    /// <summary>Receives every test start, step and message as it happens; null to keep the run in memory only.</summary>
    public IRunRecorder? Recorder { get; init; }

    /// <summary>
    /// The directory the machine's printer files its tickets in, and the one this host reads.
    /// </summary>
    /// <remarks>
    /// The default is the wallet the peripheral simulator uses, because the two have to agree:
    /// a host reading one directory while the machine writes another finds nothing and reports it
    /// as a machine that did not print.
    /// </remarks>
    public string WalletDirectory { get; init; } = TicketWallet.DefaultDirectory;

    /// <summary>
    /// Whether this run may ask the machine to report exceptions in the real-time event format.
    /// </summary>
    /// <remarks>
    /// Off unless somebody asks for it. Long poll <c>$0E</c> changes how a machine answers every
    /// general poll after it, so a run that turned it on to find out whether it could would have
    /// changed what every case after that measured. The software machine offers the capability of
    /// its own accord, because that machine is one this build made and knows.
    /// </remarks>
    public bool RealTimeEventsAllowed { get; init; }

    /// <summary>
    /// The directory a ticket is dropped into to feed it to the machine's acceptor.
    /// </summary>
    /// <remarks>
    /// The other half of the wallet, and the same agreement applies: the machine's peripheral
    /// manager watches exactly this path, so a run writing somewhere else offers a ticket nobody
    /// is looking for and reports a machine that ignored it.
    /// </remarks>
    public string AcceptorDirectory { get; init; } = TicketAcceptor.DefaultDirectory;
}

/// <summary>
/// Runs tests: opens the link, drives the machine, and turns each claim into a verdict.
/// </summary>
/// <remarks>
/// <para>
/// A relative meter assertion is measured against a baseline, and the baseline is refreshed
/// immediately before every stimulus step. That is what makes <c>expect meter total_bill_in
/// += 2000</c> mean "two thousand more than before the note went in" without the script having
/// to say so.
/// </para>
/// <para>
/// Exceptions are consumed as they are matched, so two assertions for the same exception need two
/// occurrences of it. Without that, one door opening would satisfy every assertion in the file
/// that mentioned a door.
/// </para>
/// </remarks>
public sealed partial class ScriptRunner
{
    private readonly ScriptRunnerOptions _options;

    // When each machine was first warmed up in this run, so only the first case pays for it.
    private readonly Dictionary<string, long> _warmedSince = new(StringComparer.Ordinal);

    /// <summary>Steps a person did from one grouped prompt, with the skip reason when they did not.</summary>
    private readonly Dictionary<StimulusStep, string?> _doneInGroup = new(ReferenceEqualityComparer.Instance);

    // Kept for the whole run, because a hand pay one case read and never reset is the next case's settle to clear.
    private readonly OpenHandpays _openHandpays = new();

    // A refusal that ends the case, handed from the step to the loop that blocks what follows.
    private string? _endedByRefusal;

    // Stops a case between steps, so a cancelled run still puts the machine's clock back.
    private CancellationToken _cancel;

    public ScriptRunner(ScriptRunnerOptions? options = null)
    {
        _options = options ?? new ScriptRunnerOptions();
        Log = _options.Log ?? new SessionLog();
    }

    /// <summary>Everything this runner did, in order, on one clock.</summary>
    public SessionLog Log { get; }

    /// <summary>Runs every test in every document.</summary>
    public RunReport RunAll(IEnumerable<ScriptDocument> documents, CancellationToken cancel = default)
    {
        var stopwatch = Stopwatch.StartNew();
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        var results = new List<TestOutcome>();
        var provenance = new List<RunProvenance>();
        CapabilitySet capabilities = CapabilityProbe.Baseline();
        _cancel = cancel;

        DateTimeOffset? interruptedAt = null;
        foreach (ScriptDocument document in documents)
        {
            foreach (ScriptTest test in document.Tests)
            {
                if (cancel.IsCancellationRequested)
                {
                    interruptedAt ??= DateTimeOffset.UtcNow;
                    results.Add(NotReached(test));
                    continue;
                }

                _options.Recorder?.TestStarted(test, DateTimeOffset.UtcNow);
                TestOutcome result = Run(test, capabilities, out RunProvenance? how);
                results.Add(result);
                _options.Recorder?.TestFinished(result);
                _options.OnTestFinished?.Invoke(result);

                if (CutShort(result))
                    interruptedAt ??= DateTimeOffset.UtcNow;

                if (how is not null && !provenance.Contains(how))
                    provenance.Add(how);
            }
        }

        return new RunReport
        {
            Tests = results,
            StartedAt = startedAt,
            Duration = stopwatch.Elapsed,
            Provenance = provenance,
            Capabilities = capabilities.Names,
            InterruptedAt = interruptedAt,
        };
    }

    private const string CancelledReason = "the run was cancelled";

    private const string StoppedInWaitReason = "the run was stopped during this wait";

    /// <summary>Whether a stop cut this test short, as opposed to arriving after it had finished.</summary>
    private static bool CutShort(TestOutcome test) =>
        test.Steps.Any(s => s.Reason is CancelledReason or StoppedInWaitReason);

    /// <summary>A test the run was stopped before, listed so the report says what was not tested.</summary>
    private static TestOutcome NotReached(ScriptTest test) => new()
    {
        Name = test.Name,
        Location = test.Location,
        Verdict = Verdict.Skip,
        SkipReason = "the run was stopped before this test",
        Tags = test.Tags,
        Requirements = test.Requirements,
        Machine = test.Machine,
        StartedAt = DateTimeOffset.UtcNow,
    };

    /// <summary>Runs one test.</summary>
    public TestOutcome Run(ScriptTest test) => Run(test, CapabilityProbe.Baseline(), out _);

    private TestOutcome Run(ScriptTest test, CapabilitySet baseline, out RunProvenance? provenance)
    {
        provenance = null;

        // A test measures from its own start; the session outlives every test in the run. The base
        // is taken with the stopwatch so the two zeroes are the same instant.
        ConnectStep? connect = test.Steps.OfType<ConnectStep>().FirstOrDefault();
        ClockBase testBase = Log.Clock.Mark();
        var stopwatch = Stopwatch.StartNew();
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        Log.TestStarted(test.Name, test.Location, connect?.Channel ?? SasChannel.One);

        if (connect is null)
        {
            // A case written from a specification, long before the machine can be driven far
            // enough to run it, has neither a link nor the capability it needs. What it needs is
            // the more useful of the two answers, and it is a skip rather than a broken test.
            // Nothing was built, so nothing was measured - but what the run's stimulus backend
            // would have offered is knowable without a link, and naming a capability it does
            // provide would send the reader after the wrong thing.
            if (WithoutLink(baseline).FirstUnmet(Local(Declared(test))) is { } missing)
                return Skipped(test, stopwatch, startedAt, $"{missing.Requirement.Key}: {missing.Reason}",
                    SasChannel.One, testBase);

            // Written as notes only: a case still to be written, not a broken one.
            if (test.Steps.Count > 0 && test.Steps.All(step => step is NoteStep))
                return Skipped(test, stopwatch, startedAt,
                    "no steps are written yet; the case holds only its notes",
                    SasChannel.One, testBase);

            var broken = new TestOutcome
            {
                Name = test.Name,
                Location = test.Location,
                Verdict = Verdict.Error,
                Tags = test.Tags,
                Requirements = test.Requirements,
                Machine = test.Machine,
                StartedAt = startedAt,
                Duration = stopwatch.Elapsed,
                SkipReason = "the test never opens a link; add 'host connect ...'",
                Steps =
                [
                    new StepResult(test.Location, test.Name, Verdict.Error,
                        Reason: "no 'host connect' step"),
                ],
            };

            Log.TestFinished(broken, SasChannel.One);
            return broken;
        }

        // Refused before any port opens, because the second open would only fail with access denied.
        if (SharedLink(test) is { } shared)
            return Skipped(test, stopwatch, startedAt, shared, connect.Channel, testBase);

        ScriptEnvironment environment;
        try
        {
            environment = _options.Environment(
                connect, _options, test.Machine, test.Channels, test.Validation, test.Progressive, test.Authentication,
                test.MultipliedJackpot, test.Handpay, test.Games, test.Devices);
        }
        catch (TransportRefusedException refused)
        {
            // No environment came up, so only what is knowable without one can be offered. If the
            // test was going to be skipped for a missing capability anyway, that is the reason
            // worth reporting - "no peer on the link" would send somebody looking for the wrong
            // thing.
            if (WithoutLink(baseline).FirstUnmet(Local(Declared(test))) is { } missing)
                return Skipped(test, stopwatch, startedAt, $"{missing.Requirement.Key}: {missing.Reason}",
                    connect.Channel, testBase);

            return Skipped(test, stopwatch, startedAt, refused.Message, connect.Channel, testBase);
        }

        using (environment)

        {
            CapabilitySet capabilities = baseline
                .With(environment.ExtraCapabilities)
                .With(CapabilityProbe.ForWallet(_options.WalletDirectory))
                .With($"transport.{environment.HostTransport.Capabilities.Kind}"
                    .ToLowerInvariant(), "yes");

            if (!environment.HostTransport.Capabilities.HearsWakeupBit)
                capabilities = capabilities.Without(CapabilityProbe.Chirp, CapabilityProbe.ChirpUnheard);

            // Opted into by name rather than probed. Finding out whether a machine honours
            // real-time event reporting means turning it on, and turning it on changes how that
            // machine answers every general poll afterwards — so a run says so on the command
            // line, and a run that does not leaves every case needing it skipping.
            if (_options.RealTimeEventsAllowed)
                capabilities = capabilities.With("stimulus.real_time_events", "yes");

            provenance = new RunProvenance(
                environment.HostTransport.Description,
                environment.HostTransport.Capabilities.Fidelity,
                environment.Stimulus.Kind,
                environment.HostTransport.Capabilities.Caveat)
            {
                //  Which host should have sent a poll, and which host owns an exception, are only
                //  answerable if the arrangement is known — and it lives in the machine. Where
                //  this environment built the machine it is a reading; where the machine is
                //  somebody else's it is what the case declared, and the report says which.
                Channels = environment.Channels?.Describe() ?? test.Channels?.ToString(),
                ChannelsRead = environment.Channels is not null,
                ChannelRefusal = environment.ChannelRefusal,
                WakeupBitHeard = environment.HostTransport.Capabilities.HearsWakeupBit,

                //  And on a floor, how many machines each host had. The arrangement above is one
                //  machine's, so without this a run of a hundred reads back as a run of that one.
                //  Taken from every connect the case holds rather than from the first, because the
                //  second host's round is its own and is not opened until its step runs.
                Round = Polling(test),

                //  A machine that is not the measured build says so on every result it produced (D64).
                MachineBuild = environment.ExtraCapabilities.TryGetValue(RunProvenance.MachineBuildCapability, out string? build)
                    ? build
                    : null,
            };

            (Requirement Requirement, string Reason)? unmet =
                capabilities.FirstUnmet(Local(Declared(test)));
            if (unmet is { } gap)
            {
                return Skipped(test, stopwatch, startedAt, $"{gap.Requirement.Key}: {gap.Reason}",
                    connect.Channel, testBase, provenance);
            }

            if (environment.Stimulus is IStimulusPreflight preflight
                && test.Steps.OfType<StimulusStep>()
                    .Select(step => (Step: step, Refusal: preflight.Refusal(step)))
                    .FirstOrDefault(found => found.Refusal is not null) is { Refusal: { } refusal } refused)
            {
                return Skipped(test, stopwatch, startedAt, $"'{refused.Step.Describe()}': {refusal}",
                    connect.Channel, testBase, provenance);
            }

            return Execute(
                test, connect, environment, capabilities, stopwatch, startedAt, testBase, provenance);
        }
    }

    /// <summary>
    /// Why two channels of the case would share one serial port or one TCP endpoint, or null when
    /// each has a link of its own.
    /// </summary>
    private static string? SharedLink(ScriptTest test)
    {
        var first = new Dictionary<(ScriptTransport, string), SasChannel>();
        foreach (ConnectStep step in test.Steps.OfType<ConnectStep>())
        {
            if (step.Transport is not (ScriptTransport.Serial or ScriptTransport.Tcp))
                continue;

            (ScriptTransport, string) link = (step.Transport, step.Target.Trim().ToUpperInvariant());
            if (!first.TryAdd(link, step.Channel) && first[link] != step.Channel)
            {
                string kind = step.Transport == ScriptTransport.Serial ? "serial port" : "TCP endpoint";
                return $"channels {(int)first[link]} and {(int)step.Channel} would both open {kind} "
                       + $"{step.Target}, and one link carries one channel; give each channel a link "
                       + "of its own";
            }
        }

        return null;
    }

    /// <summary>What can be offered before any link is up: the baseline and the stimulus.</summary>
    private CapabilitySet WithoutLink(CapabilitySet baseline) =>
        baseline.With(_options.StimulusOffer ?? CapabilityProbe.ForStimulus(_options.Stimulus));

    /// <summary>
    /// The requirements that can be settled without asking the machine anything.
    /// </summary>
    /// <remarks>
    /// The rest are checked once the link is up, because the machine is the only thing that can
    /// answer them. Checking them beforehand would skip every such case with "this environment
    /// provides no ..." — true of the environment, and not the question the case is asking.
    /// </remarks>
    private static IEnumerable<Requirement> Local(IEnumerable<Requirement> requirements) =>
        requirements.Where(r => !CapabilityProbe.IsAskedOfTheMachine(r.Key));

    /// <summary>
    /// Everything the case needs, including what it declared rather than required.
    /// </summary>
    /// <remarks>
    /// A declaration is checked by the same path as a requirement so that an unmet one is a skip
    /// with a reason and never a failure, which is what makes it D19 applied to a unit. It is kept
    /// out of the case's own requirement list so a report says what the script said, rather than
    /// showing a line nobody wrote.
    /// </remarks>
    private static IEnumerable<Requirement> Declared(ScriptTest test)
    {
        IEnumerable<Requirement> all = test.Requirements;
        if (test.Machine is { } machine)
            all = all.Append(machine.AsRequirement());
        if (test.Validation is { } validation)
            all = all.Append(validation.AsRequirement());
        if (test.Progressive?.AsRequirement() is { } progressive)
            all = all.Append(progressive);
        if (test.Authentication is { } authentication)
            all = all.Append(authentication.AsRequirement());
        if (test.MultipliedJackpot is { } multipliedJackpot)
            all = all.Append(multipliedJackpot.AsRequirement());
        if (test.Handpay is { } handpay)
            all = all.Concat(handpay.AsRequirements());
        if (test.Games is { } games)
            all = all.Concat(games.AsRequirements());
        if (test.Devices is { } devices)
            all = all.Concat(devices.AsRequirements());

        //  The channel arrangement is deliberately not a requirement. No long poll reports how a
        //  machine divides itself, so nothing can answer it before the link opens; opening the
        //  second channel is the measurement, and a machine that has only one makes that step a
        //  skip naming the channel. That is what GSA 10.1.4 asks for in words - if the machine is
        //  single-channel only, skip this test - reached by measuring rather than by claiming.
        return all;
    }

    /// <summary>
    /// Why a requirement the machine was asked about is unmet, said as a fact about the machine.
    /// </summary>
    /// <remarks>
    /// "This environment provides no egm.validation" is the wrong sentence once the question has
    /// actually been put to a machine: the environment was able to ask, and what happened is on
    /// the link or in the machine's answer.
    /// </remarks>
    private static string AskedReason(Requirement requirement, string reason, MachineAnswers answers) =>
        CapabilityProbe.IsAskedOfTheMachine(requirement.Key)
        && answers.ReasonFor(requirement.Key) is { } why
        && reason.StartsWith("this environment provides no", StringComparison.Ordinal)
            ? why
            : reason;

    /// <summary>
    /// The machines each host of a case polls, written <c>1=01-64 2=01-64</c>, or null where every
    /// host polls one machine.
    /// </summary>
    /// <remarks>
    /// Null on an ordinary case rather than <c>1=01</c>: a reader tells a floor from a machine by
    /// whether this is there at all, and every run written before floors existed has no round.
    /// </remarks>
    private static string? Polling(ScriptTest test)
    {
        var rounds = test.Steps
            .OfType<ConnectStep>()
            .Where(step => step.Round.Count > 1)
            .GroupBy(step => step.Channel)
            .OrderBy(group => group.Key)
            .Select(group => $"{(int)group.Key}={SasAddressRound.Describe(group.First().Round)}")
            .ToList();

        return rounds.Count == 0 ? null : string.Join(' ', rounds);
    }

    private TestOutcome Execute(
        ScriptTest test,
        ConnectStep connect,
        ScriptEnvironment environment,
        CapabilitySet capabilities,
        Stopwatch stopwatch,
        DateTimeOffset startedAt,
        ClockBase testBase,
        RunProvenance provenance)
    {
        TimeSpan interval = test.Steps.OfType<PollEveryStep>().FirstOrDefault()?.Interval
                            ?? _options.PollInterval;

        var engineOptions = new PollEngineOptions
        {
            Address = connect.Address,
            Addresses = connect.Round,
            Channel = connect.Channel,
            PollInterval = interval,
            ResponseTimeout = _options.ResponseTimeout,
            QuietGap = _options.QuietGap,
        };

        var exceptions = new ReportedExceptions();
        var hosts = new ChannelHosts(
            _options.Recorder is { } recorder ? record => recorder.Wire(test.Name, record) : null);

        //  Every host on this machine reports into the same list of exceptions and the same log.
        //  Each report carries its channel, so an assertion can ask which host heard something;
        //  two lists would make "the other host heard it too" unaskable.
        (PollEngine? Engine, string? Refusal) Wire(ConnectStep step, ISasTransport transport)
        {
            PollEngine opened;
            try
            {
                opened = new PollEngine(
                    transport,
                    engineOptions with
                    {
                        Address = step.Address,
                        Addresses = step.Round,
                        Channel = step.Channel,
                    });
            }
            catch (TransportRefusedException refusal)
            {
                return (null, refusal.Message);
            }

            //  The engine keeps its own clock, so its zero is marked on the session clock before
            //  it starts and every record it produces is converted before joining the stream.
            ClockBase clock = Log.Clock.Mark();
            opened.Wire += (direction, channel, address, symbols, elapsed, note) =>
                Log.Wire(direction, channel, address, symbols, elapsed, clock, note);
            opened.LinkStateChanged += state =>
                Log.Link(state, step.Channel, clock, opened.Elapsed);
            opened.ExceptionReported += report =>
            {
                Log.Exception(report, clock, SasNames.ExceptionName(report.Code));
                exceptions.Add(report);
                _openHandpays.Heard(report);
            };
            opened.LongPollAnswered += (machine, result) => _openHandpays.Answered(step.Channel, machine, result);
            opened.RomSignatureReported += report => exceptions.Signatures.Add(report);

            hosts.Add(step.Channel, opened, clock);
            return (opened, null);
        }

        (PollEngine? First, string? WhyNot) primary = Wire(connect, environment.HostTransport);
        if (primary.First is not { } engine)
        {
            hosts.Dispose();
            return Skipped(test, stopwatch, startedAt, primary.WhyNot!, connect.Channel, testBase,
                provenance);
        }

        //  Opens a second host on another channel of the same machine. Skipped rather than failed
        //  where the environment opens only one link, or where the machine gives that channel no
        //  poll address: both are facts about the machine in front of the case.
        StepResult OpenAnother(ConnectStep step, TimeSpan at)
        {
            if (environment.OpenChannel is not { } opener)
            {
                return Unavailable(step, at,
                    $"this environment opens one link, so channel {(int)step.Channel} of the same "
                    + "machine cannot be reached");
            }

            ISasTransport transport;
            try
            {
                transport = opener(step);
            }
            catch (TransportRefusedException refused)
            {
                return Unavailable(step, at, refused.Message);
            }

            (PollEngine? second, string? refusal) = Wire(step, transport);
            if (second is null)
                return Unavailable(step, at, refusal!);

            try
            {
                second.Start();
            }
            catch (TransportRefusedException refused)
            {
                return Unavailable(step, at, refused.Message);
            }

            //  Waited for after starting, not before: starting is what opens the socket, and
            //  waiting first waits on a link nothing could possibly have dialled. That cost a run
            //  against a real machine, which reported a second channel it does have as absent.
            if (transport is TcpTransport waiting && !waiting.WaitForPeer(_options.PeerTimeout))
            {
                return Unavailable(step, at,
                    $"no gaming machine connected to {waiting.Description} within "
                    + $"{_options.PeerTimeout.TotalSeconds:F0}s");
            }

            return new StepResult(step.Location, step.Describe(), Verdict.Pass, At: at);
        }

        //  A channel that could not be opened, or moved to, blocks every step that follows rather
        //  than leaving them on the channel they were already on. Running the second half of a
        //  two-channel case against the first channel would pass, and would mean nothing.
        StepResult Unavailable(ScriptStep step, TimeSpan at, string reason)
        {
            hosts.Block(reason);
            return new StepResult(step.Location, step.Describe(), Verdict.Skip, At: at,
                Reason: reason);
        }

        var steps = new List<StepResult>();
        //  Keyed by the machine as well as the meter. A floor's machines each have their own
        //  count of everything, so one key per meter would answer an assertion about machine $04
        //  with the baseline taken from machine $02 — and a relative assertion reads as absolute
        //  when the baseline it finds is not its machine's.
        var baselines = new Baselines();
        var window = new LastStimulus();
        var answered = new AnsweredPolls();
        var printed = new PrintedTickets(_options.WalletDirectory);
        StartCaseClock();
        var saved = new SavedValues(_clock);

        //  Everything already in the wallet belongs to whatever ran before this test.
        printed.Baseline();

        using var broadcasts = new HostBroadcasts();
        using (hosts)
        {
            try
            {
                engine.Start();
            }
            catch (TransportRefusedException refused)
            {
                return Skipped(test, stopwatch, startedAt, refused.Message, connect.Channel, testBase, provenance);
            }

            if (environment.HostTransport is TcpTransport tcp && !tcp.WaitForPeer(_options.PeerTimeout))
            {
                return Skipped(test, stopwatch, startedAt,
                    $"no gaming machine connected to {tcp.Description} within "
                    + $"{_options.PeerTimeout.TotalSeconds:F0}s",
                    connect.Channel, testBase, provenance);
            }

            // What only the machine can answer is asked here, now that there is a machine to ask
            // and before a single step has run. A case that needed one and did not get it is a
            // skip, exactly as it would have been had the answer come from this side of the link.
            List<Requirement> declared = Declared(test).ToList();
            List<Requirement> conditions = test.Steps
                .OfType<SendLongPollStep>()
                .Select(s => s.When)
                .OfType<Requirement>()
                .ToList();
            string[] wanted = declared
                .Concat(conditions)
                .Select(r => r.Key)
                .Where(CapabilityProbe.IsAskedOfTheMachine)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            CapabilitySet asked = capabilities;
            MachineAnswers answers = new(new Dictionary<string, string?>(), WhyNot: null);
            if (wanted.Length > 0)
            {
                answers = CapabilityProbe.FromMachine(engine, wanted);
                asked = capabilities.With(answers.Values);
                if (asked.FirstUnmet(declared) is { } gap)
                {
                    return Skipped(test, stopwatch, startedAt,
                        $"{gap.Requirement.Key}: {AskedReason(gap.Requirement, gap.Reason, answers)}",
                        connect.Channel, testBase, provenance);
                }
            }

            RefreshBaselines(engine, hosts.Machine, test.WatchedMeters, baselines);

            try
            {
                foreach (ScriptStep step in test.Steps)
                {
                    if (_cancel.IsCancellationRequested)
                    {
                        var cancelled = new StepResult(step.Location, step.Describe(), Verdict.Skip,
                            At: stopwatch.Elapsed, Reason: CancelledReason);
                        steps.Add(cancelled);
                        _options.Recorder?.Step(test.Name, cancelled);
                        break;
                    }

                    StepResult result = hosts.Blocked switch
                    {
                        { } blocked => new StepResult(step.Location, step.Describe(), Verdict.Skip,
                            At: stopwatch.Elapsed, Reason: blocked),

                        //  A connect naming a channel this case has no host on yet opens a second host
                        //  on the same machine. Any other connect is the one already open.
                        _ => step switch
                        {
                            ConnectStep another when !hosts.Has(another.Channel) =>
                                OpenAnother(another, stopwatch.Elapsed),

                            //  Moving takes the new machine's own baselines, because the move is the
                            //  first step on it. Without that, a relative assertion after a move would
                            //  measure against the machine the case had just left.
                            UseChannelStep use => hosts.TryUse(use.Channel, out string? refusal)
                                ? Moved(use, hosts, test, baselines, stopwatch.Elapsed)
                                : Unavailable(use, stopwatch.Elapsed, refusal!),

                            WarmUpStep warm => WarmUp(warm, connect, hosts, stopwatch.Elapsed),

                            FollowAddressStep follow => Follow(follow, hosts, stopwatch.Elapsed),

                            BroadcastStep broadcast => StartBroadcast(broadcast, hosts.Engine, broadcasts, stopwatch.Elapsed),

                            StopBroadcastsStep stop => StopBroadcasts(stop, broadcasts, stopwatch.Elapsed),

                            ExpectAnswerStep answer => ExpectAnswer(answer, hosts.Engine, hosts.Machine, stopwatch.Elapsed),

                            UseMachineStep onto =>
                                hosts.TryUseMachine(onto.Address, out string? notPolled)
                                    ? Moved(onto, hosts, test, baselines, stopwatch.Elapsed)
                                    : Unavailable(onto, stopwatch.Elapsed, notPolled!),

                            SendLongPollStep { When: { } condition } held
                                when !asked.Satisfies(condition, out string unmet) =>
                                NotSent(held, condition, asked.Value(condition.Key),
                                    AskedReason(condition, unmet, answers), stopwatch.Elapsed),

                            //  A send names its machine, or takes the one the case moved to. On a round
                            //  of more than one with neither, it is refused rather than sent to
                            //  whichever machine the cycle had reached.
                            SendLongPollStep send when send.To is null && hosts.Machine is null =>
                                Unavailable(send, stopwatch.Elapsed,
                                    $"this host polls {hosts.Engine.Round.Count} machines and this "
                                    + "case has not said which one to send to. Add 'host machine "
                                    + $"<address>' before it, or 'to <address>' after it. It polls "
                                    + string.Join(", ", hosts.Engine.Round.Select(a => $"${a}")) + "."),

                            SendGeneralPollStep poll when poll.To is null && hosts.Machine is null =>
                                Unavailable(poll, stopwatch.Elapsed,
                                    $"this host polls {hosts.Engine.Round.Count} machines and this "
                                    + "case has not said which one to poll. Add 'host machine "
                                    + "<address>' before it, or 'to <address>' after it. It polls "
                                    + string.Join(", ", hosts.Engine.Round.Select(a => $"${a}")) + "."),

                            SendGeneralPollStep poll =>
                                RunStep(poll with { To = poll.To ?? hosts.Machine }, hosts.Engine,
                                    hosts.Machine, environment, exceptions, test, baselines, window,
                                    answered, printed, saved, stopwatch.Elapsed),

                            SendLongPollStep send =>
                                RunStep(send with { To = send.To ?? hosts.Machine }, hosts.Engine,
                                    hosts.Machine, environment, exceptions, test, baselines, window,
                                    answered, printed, saved, stopwatch.Elapsed),

                            //  An exception on a round belongs to one machine, and a general poll is
                            //  answered with a bare code that does not say which. A case that has not
                            //  named one is refused rather than answered by any machine on the line —
                            //  the same rule a send follows, for the same reason.
                            ExpectExceptionStep or ExpectEventFieldStep or ForgetExceptionsStep
                                when hosts.Machine is null && hosts.Engine.Round.Count > 1 =>
                                Unavailable(step, stopwatch.Elapsed,
                                    $"this host polls {hosts.Engine.Round.Count} machines and this "
                                    + "case has not said which one's exceptions this is about. Add "
                                    + "'host machine <address>' before it. It polls "
                                    + string.Join(", ", hosts.Engine.Round.Select(a => $"${a}")) + "."),

                            _ => RunStep(step, hosts.Engine, hosts.Machine, environment, exceptions,
                                test, baselines, window, answered, printed, saved, stopwatch.Elapsed),
                        },
                    };

                    steps.Add(result);
                    _options.Recorder?.Step(test.Name, result);
                    Log.Step(result, hosts.Current, testBase, machine: hosts.Machine);

                    if (_endedByRefusal is { } refused)
                    {
                        hosts.Block(refused);
                        _endedByRefusal = null;
                    }

                    if (result.Verdict == Verdict.Error)
                        break;
                }
            }
            finally
            {
                // Put back on failure and cancellation too, while the link is still open (D65).
                if (RestoreClock(hosts, test.Location, stopwatch.Elapsed) is { } restored)
                {
                    steps.Add(restored);
                    _options.Recorder?.Step(test.Name, restored);
                    Log.Step(restored, hosts.Current, testBase, machine: hosts.Machine);
                }
            }

            broadcasts.Dispose();
            // Stopped first, so the report holds every message a recorder was handed.
            hosts.StopAll();
            IReadOnlyList<WireRecord> wire = hosts.Wire();

            var outcome = new TestOutcome
            {
                Name = test.Name,
                Location = test.Location,
                Verdict = Aggregate(steps),
                Steps = steps,
                Duration = stopwatch.Elapsed,
                Tags = test.Tags,
                Requirements = test.Requirements,
                Machine = test.Machine,
                StartedAt = startedAt,
                Wire = wire,
                Provenance = provenance,
                SkipReason = Aggregate(steps) == Verdict.Skip
                    ? steps.FirstOrDefault(s => s.Verdict == Verdict.Skip)?.Reason
                    : null,
            };

            Log.TestFinished(outcome, connect.Channel);
            return outcome;
        }
    }

    /// <summary>
    /// Records a send the machine's own answer ruled out, which is no claim, or fails it when the
    /// machine gave no answer.
    /// </summary>
    private static StepResult NotSent(
        SendLongPollStep step, Requirement condition, string? answer, string reason, TimeSpan at)
    {
        return answer is not null
            ? new StepResult(step.Location, step.Describe(), Verdict.Pass,
                Actual: $"not sent: {reason}", At: at)
            : new StepResult(step.Location, step.Describe(), Verdict.Fail,
                Expected: $"to know whether {condition}",
                Actual: "it could not be told",
                Reason: reason,
                At: at) { IsAssertion = true };
    }

    /// <summary>
    /// Records a move to another machine or host, having taken that machine's meter baselines.
    /// </summary>
    private static StepResult Moved(
        ScriptStep step, ChannelHosts hosts, ScriptTest test, Baselines baselines, TimeSpan at)
    {
        RefreshBaselines(hosts.Engine, hosts.Machine, test.WatchedMeters, baselines);
        return new StepResult(step.Location, step.Describe(), Verdict.Pass, At: at);
    }

    private StepResult RunStep(
        ScriptStep step,
        PollEngine engine,
        SasAddress? machine,
        ScriptEnvironment environment,
        ReportedExceptions exceptions,
        ScriptTest test,
        Baselines baselines,
        LastStimulus window,
        AnsweredPolls answered,
        PrintedTickets printed,
        SavedValues saved,
        TimeSpan at)
    {
        try
        {
            return step switch
            {
                ConnectStep => new StepResult(
                    step.Location, step.Describe(), Verdict.Pass, At: at),

                // The interval itself is read once when the host is built. What this does mid-case
                // is give the line back to the timer after a sequence.
                PollEveryStep every => Resume(every, engine, at),

                NoteStep note => new StepResult(
                    note.Location, note.Describe(), Verdict.Pass, At: at),

                WaitStep wait => Wait(wait, at),

                SendLongPollStep { SavedFields: not null } send => SendSaved(send, saved, engine, answered, at),

                SendLongPollStep send => Send(send with { Data = ClockData(send.Command, send.Data, send.ClockDays) }, engine, answered, at),

                SendLongPollDrawsEventStep draws => SendForEvent(draws, engine, at),

                PollInSequenceStep sequence => Sequence(sequence, engine, at),

                SendGeneralPollStep poll => SendGeneralPoll(poll, engine, at),

                SendSyncPollStep sync => SendSyncPoll(sync, engine, at),

                ExpectNoReplyStep silence => ExpectSilence(silence with { Data = ClockData(silence.Command, silence.Data, silence.ClockDays) }, engine, machine, at),

                ExpectBusyReplyStep busy => ExpectBusy(busy, engine, machine, at),

                ForgetExceptionsStep forget => Forget(forget, engine, machine, exceptions, at),

                StimulusStep stimulus => ApplyStimulus(
                    stimulus, engine, machine, environment, exceptions, test, baselines, window, answered, at),

                ExpectExceptionStep expect => CheckException(
                    expect, engine, machine, exceptions, window, at),

                ExpectMeterStep expect => CheckMeter(expect, engine, machine, baselines, at),

                ExpectFieldStep expect => CheckField(
                    expect, engine, machine, answered, printed, saved, at),

                RememberFieldStep remember => Remember(remember, engine, machine, answered, saved, at),

                ExpectEventFieldStep expect => CheckEventField(expect, engine, machine, exceptions, at),

                ExpectLinkStep expect => CheckLink(expect, engine, at),

                ExpectChirpStep chirp => ExpectChirp(chirp, engine, machine, at),

                ExpectRomSignatureStep signature => ExpectRomSignature(signature, engine, machine, exceptions.Signatures, at),

                SendWithoutWakeupStep bare => SendWithoutWakeup(bare, engine, at),
                SendBadCrcStep broken => SendBadCrc(broken, engine, at),

                ExpectExceptionRepeatStep repeat => CheckRepeat(repeat, engine, machine, exceptions, at),

                ExpectTicketStep expect => CheckTicketPrinted(expect, printed, at),

                ExpectTicketFieldStep expect => CheckTicketField(expect, printed, at),

                _ => new StepResult(step.Location, step.Describe(), Verdict.Error,
                    Reason: $"the runner does not implement '{step.GetType().Name}'", At: at),
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new StepResult(step.Location, step.Describe(), Verdict.Error,
                Reason: $"{ex.GetType().Name}: {ex.Message}", At: at);
        }
    }

    /// <summary>
    /// The replies this test has already been given, one per long poll.
    /// </summary>
    /// <remarks>
    /// A long poll carrying data is a question with an argument, and the answer belongs to that
    /// argument. Re-sending the command without it asks something else - a machine rejects a
    /// selected-meter poll with no meters in it - so an assertion made after a send reads what
    /// that send was told. Acting on the machine clears the lot, because a reply describes the
    /// machine at the moment it was given.
    /// </remarks>
    /// <summary>
    /// The values a case remembered by name. Unlike a reply, acting on the machine keeps them:
    /// comparing before with after is what they are for.
    /// </summary>
    private sealed class SavedValues(MachineClock clock)
    {
        /// <summary>The case's clock, whose relative dates a sum may name.</summary>
        public MachineClock Clock { get; } = clock;

        private readonly Dictionary<string, SasValue> _values = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _missing = new(StringComparer.Ordinal);

        public void Keep(string name, SasValue value)
        {
            _values[name] = value;
            _missing.Remove(name);
        }

        public void Lose(string name, string why)
        {
            _values.Remove(name);
            _missing[name] = why;
        }

        public SasValue? Recall(string name) => _values.GetValueOrDefault(name);

        public string WhyMissing(string name) =>
            _missing.GetValueOrDefault(name) ?? $"saved.{name} was never taken: its step did not run";
    }

    private sealed class AnsweredPolls
    {
        private readonly Dictionary<byte, LongPollResult> _replies = [];

        public void Remember(LongPollResult reply) => _replies[reply.Command] = reply;

        public LongPollResult? Recall(byte command) =>
            _replies.GetValueOrDefault(command);

        public void Forget() => _replies.Clear();
    }

    /// <summary>
    /// Every exception every host on this machine reported, and which of them an assertion may
    /// still match.
    /// </summary>
    /// <remarks>
    /// <para>
    /// One list, because the ordering between what one host sent and what another heard is the
    /// thing a two-channel case asserts, and two lists could not be interleaved afterwards. What
    /// keeps it honest is that <b>an assertion matches only its own channel's exceptions</b>: the
    /// non-validating host in GSA 10.1.4 has to be shown to have been told about the ticket
    /// itself, and an assertion that matched the other host's copy would pass without the machine
    /// having told it anything.
    /// </para>
    /// <para>
    /// Consumption is keyed on the channel as well as the sequence number, because a sequence
    /// number is each engine's own and two engines number from zero. Keyed on the number alone,
    /// reading an exception on one channel marked another channel's unrelated exception as already
    /// read — and the assertion for it then failed with nothing wrong.
    /// </para>
    /// </remarks>
    /// <summary>
    /// What each meter read on each machine before the step that is being measured.
    /// </summary>
    /// <remarks>
    /// The machine is half the key, not decoration. Every machine on a floor keeps its own count of
    /// everything, so a single key per meter would hand an assertion about one machine the baseline
    /// taken from another — and a relative assertion whose baseline is not its own machine's reads
    /// as an absolute one without saying so.
    /// </remarks>
    private sealed class Baselines
    {
        private readonly Dictionary<(SasAddress? Machine, string Meter), long> _values = new();

        /// <summary>What that meter read on that machine, or zero where none was taken.</summary>
        public long Of(SasAddress? machine, string meter) =>
            _values.GetValueOrDefault((machine, Key(meter)));

        public void Set(SasAddress? machine, string meter, long value) =>
            _values[(machine, Key(meter))] = value;

        private static string Key(string meter) => meter.ToLowerInvariant();
    }

    private sealed class ReportedExceptions
    {
        private readonly Lock _gate = new();
        private readonly List<ExceptionReport> _all = [];
        private readonly HashSet<(SasChannel Channel, long Sequence)> _consumed = [];

        /// <summary>The ROM signatures heard, kept beside the exceptions they share the general poll with.</summary>
        public RomSignatures Signatures { get; } = new();

        public void Add(ExceptionReport report)
        {
            lock (_gate)
                _all.Add(report);
        }

        /// <summary>How many this channel has reported from that machine, read or not.</summary>
        public int CountOn(SasChannel channel, SasAddress? machine)
        {
            lock (_gate)
                return _all.Count(report => Belongs(report, channel, machine));
        }

        /// <summary>
        /// The first unread exception of that code, on that channel and from that machine.
        /// </summary>
        /// <remarks>
        /// Both halves are needed and neither is enough on its own: a hundred machines on one line
        /// raise the same codes, and one machine raises them on two channels. A general poll is
        /// answered with a bare code and no address, so without the machine the engine recorded, an
        /// assertion about machine $25 would be satisfied by machine $26.
        /// </remarks>
        public ExceptionReport? Match(SasChannel channel, SasAddress? machine, byte code)
        {
            lock (_gate)
            {
                return _all.FirstOrDefault(report =>
                    Belongs(report, channel, machine)
                    && report.Code == code
                    && !_consumed.Contains((channel, report.Sequence)));
            }
        }

        /// <summary>
        /// Whether a report is one this host, on this machine, should be answered by.
        /// </summary>
        /// <remarks>
        /// A caller that names no machine takes the channel's whole line, which is what every case
        /// on a host bound to one machine means. A caller that names one takes only that machine's,
        /// and a report with no address recorded is <em>not</em> read as that machine's: unknown is
        /// unknown, and attributing it would be the guess this build refuses everywhere else.
        /// </remarks>
        private static bool Belongs(ExceptionReport report, SasChannel channel, SasAddress? machine) =>
            report.Channel == channel && (machine is null || report.Address == machine);

        /// <summary>The last of that code this channel reported from that machine, read or not.</summary>
        public ExceptionReport? Latest(SasChannel channel, SasAddress? machine, byte code)
        {
            lock (_gate)
                return _all.LastOrDefault(report => Belongs(report, channel, machine) && report.Code == code);
        }

        /// <summary>The sequence of the last exception this channel reported from that machine, or -1.</summary>
        public long LastSequence(SasChannel channel, SasAddress? machine)
        {
            lock (_gate)
                return _all.Where(report => Belongs(report, channel, machine)).Select(r => r.Sequence).DefaultIfEmpty(-1).Max();
        }

        /// <summary>The first of that code reported after the one given, read or not.</summary>
        public ExceptionReport? After(SasChannel channel, SasAddress? machine, byte code, long sequence)
        {
            lock (_gate)
            {
                return _all.FirstOrDefault(report =>
                    Belongs(report, channel, machine) && report.Code == code && report.Sequence > sequence);
            }
        }

        /// <summary>Marks one as read, so a second assertion for it needs a second exception.</summary>
        public void Consume(ExceptionReport report)
        {
            lock (_gate)
                _consumed.Add((report.Channel, report.Sequence));
        }

        /// <summary>
        /// Leaves everything this channel has reported from that machine out of what follows.
        /// </summary>
        public int ForgetOn(SasChannel channel, SasAddress? machine)
        {
            lock (_gate)
            {
                return _all
                    .Where(report => Belongs(report, channel, machine))
                    .Count(report => _consumed.Add((channel, report.Sequence)));
            }
        }
    }

    /// <summary>
    /// When the machine was last acted on, and what was done to it.
    /// </summary>
    /// <remarks>
    /// Used only to explain a failure, never to decide one. An exception's timestamp is when the
    /// host read it off the wire, not when the machine raised it, and the two can be a whole poll
    /// cycle apart — so filtering assertions by that time would quietly change what a test means
    /// depending on how fast the link is. It is still the most useful thing to say to somebody
    /// looking at a negated expectation that failed on an exception an earlier step caused.
    /// </remarks>
    private sealed class LastStimulus
    {
        public TimeSpan At { get; set; } = TimeSpan.Zero;

        public string? Description { get; set; }
    }

    /// <summary>
    /// Says when a negated expectation has probably caught an earlier step's exception.
    /// </summary>
    /// <remarks>
    /// A machine reports exceptions one per poll, so a step that raises ten leaves nine of them
    /// arriving over the next two seconds — long after the step that caused them has finished.
    /// Somebody reading the failure needs to be told that, and told what to write instead.
    /// </remarks>
    private static string? Blame(ExceptionReport match, LastStimulus window)
    {
        if (window.Description is null || match.Elapsed >= window.At)
            return null;

        return $"it arrived before '{window.Description}' began, so an earlier step raised it. "
            + "Put 'host forget exceptions' after that step to leave its exceptions out of what "
            + "follows.";
    }

    /// <summary>
    /// Waits for the machine to run out of things to say, then leaves all of it out.
    /// </summary>
    /// <remarks>
    /// The waiting is the point. A machine reports one exception per poll, so at the moment this
    /// step runs, most of what the setting-up caused is still queued inside the machine and has
    /// not been read yet — forgetting only what has arrived would leave the rest to fail an
    /// assertion a second later. Quiet for three poll cycles is taken as the queue being empty,
    /// which is what the machine reporting nothing on three consecutive polls means.
    /// </remarks>
    private static StepResult Forget(
        ForgetExceptionsStep step,
        PollEngine engine,
        SasAddress? machine,
        ReportedExceptions exceptions,
        TimeSpan at)
    {
        TimeSpan quiet = engine.PollInterval * 3;
        long deadline = Environment.TickCount64 + (long)step.Within.TotalMilliseconds;
        int seen = exceptions.CountOn(engine.Channel, machine);
        long lastChange = Environment.TickCount64;

        while (Environment.TickCount64 < deadline)
        {
            Thread.Sleep(5);
            int now = exceptions.CountOn(engine.Channel, machine);
            if (now != seen)
            {
                seen = now;
                lastChange = Environment.TickCount64;
                continue;
            }

            if (Environment.TickCount64 - lastChange >= (long)quiet.TotalMilliseconds)
                break;
        }

        int forgotten = exceptions.ForgetOn(engine.Channel, machine);
        return new StepResult(step.Location, step.Describe(), Verdict.Pass,
            Actual: $"{forgotten} exception(s) left out of what follows", At: at);
    }

    /// <summary>
    /// Lets the general polls run for the step's time, counted from the first warm-up of this machine
    /// in the run, so the cases after it do not wait again.
    /// </summary>
    private StepResult WarmUp(WarmUpStep step, ConnectStep connect, ChannelHosts hosts, TimeSpan at)
    {
        if (hosts.Engine.State != LinkState.Up)
        {
            return new StepResult(step.Location, step.Describe(), Verdict.Fail,
                Expected: LinkState.Up.ToString(), Actual: hosts.Engine.State.ToString(),
                Reason: "the machine is not answering, so it cannot warm up; put "
                        + "'host expect link up' before this step",
                At: at) { IsAssertion = true };
        }

        string key = $"{connect.Transport}|{connect.Target}|{hosts.Current}|{hosts.Machine ?? connect.Address}";
        long now = Environment.TickCount64;
        long since;
        lock (_warmedSince)
        {
            if (!_warmedSince.TryGetValue(key, out since))
                _warmedSince[key] = since = now;
        }

        TimeSpan answering = TimeSpan.FromMilliseconds(now - since);
        TimeSpan left = step.Duration - answering;
        if (left > TimeSpan.Zero && !Pause(left))
            return Stopped(step.Location, step.Describe(), at);

        string actual = left > TimeSpan.Zero
            ? $"waited {left.TotalSeconds:F1}s"
            : $"no wait; warmed up {answering.TotalSeconds:F1}s ago in this run";
        return new StepResult(step.Location, step.Describe(), Verdict.Pass, Actual: actual, At: at);
    }

    private StepResult Wait(WaitStep step, TimeSpan at) =>
        Pause(step.Duration)
            ? new StepResult(step.Location, step.Describe(), Verdict.Pass, At: at)
            : Stopped(step.Location, step.Describe(), at);

    /// <summary>Sleeps for the duration unless the run is stopped first; false when it was.</summary>
    private bool Pause(TimeSpan duration) => !_cancel.WaitHandle.WaitOne(duration);

    /// <summary>A wait the run was stopped in the middle of, which proves nothing either way.</summary>
    private static StepResult Stopped(SourceLocation location, string description, TimeSpan at) =>
        new(location, description, Verdict.Skip, At: at, Reason: StoppedInWaitReason);

    /// <summary>Fills a send's remembered fields and sends it, or fails it unsent when a value is missing or does not fit.</summary>
    private StepResult SendSaved(
        SendLongPollStep step, SavedValues saved, PollEngine engine, AnsweredPolls answered, TimeSpan at)
    {
        if (FillSaved(step, saved, out string? why, out bool missing) is { } data)
            return Send(step with { Data = ClockData(step.Command, data, null) }, engine, answered, at);

        // A value never taken was already failed where it was not taken, as a comparison with it is skipped.
        return new StepResult(step.Location, step.Describe(), missing ? Verdict.Skip : Verdict.Fail,
            Expected: "a reply", Actual: "not sent", Reason: why, At: at) { IsAssertion = !missing };
    }

    /// <summary>The send's data with each remembered field filled in, or null and why not.</summary>
    private static byte[]? FillSaved(SendLongPollStep step, SavedValues saved, out string? why, out bool missing)
    {
        why = null;
        missing = false;
        var values = new Dictionary<string, object>(step.Fields!, StringComparer.OrdinalIgnoreCase);
        foreach ((string field, string name) in step.SavedFields!)
        {
            if (saved.Recall(name) is not { } value)
            {
                why = saved.WhyMissing(name);
                missing = true;
                return null;
            }

            if (value.Number is not { } number)
            {
                why = $"saved.{name} is {value.ToHex()}, which is not a number for '{field}'";
                return null;
            }

            values[field] = number;
        }

        var buffer = new byte[HostMessage.MaxSymbols];
        try
        {
            int length = SasMessageEncoder.WriteRequestData(SasLayouts.For(step.Command)!, values, buffer);
            return buffer[..length];
        }
        catch (Exception problem) when (problem is InvalidOperationException or ArgumentOutOfRangeException)
        {
            why = $"long poll ${step.Command:X2} cannot carry the remembered value: {problem.Message}";
            return null;
        }
    }

    private static StepResult Send(
        SendLongPollStep step, PollEngine engine, AnsweredPolls answered, TimeSpan at)
    {
        LongPollResult result = engine.Execute(step.Command, step.Data, to: step.To);

        // A broadcast to 00, or a poll a sequence sends to an address this host does not poll, is one
        // no machine here may answer; an answer is the failure.
        if (step.To is { } to && (to.IsSync || (engine.IsSequenced && !engine.Round.Contains(to))))
        {
            bool unanswered = result.Outcome == LongPollOutcome.Silent;
            return new StepResult(step.Location, step.Describe(),
                unanswered ? Verdict.Pass : Verdict.Fail,
                Expected: to.IsSync ? "no machine to answer a broadcast" : $"no answer from ${to}, which is not this machine",
                Actual: result.ToString(),
                Reason: unanswered ? null : result.Detail,
                At: at) { IsAssertion = true };
        }

        Verdict verdict = result.Succeeded ? Verdict.Pass : Verdict.Fail;

        if (result.Succeeded)
            answered.Remember(result);

        return new StepResult(
            step.Location,
            step.Describe(),
            verdict,
            Expected: "a reply",
            Actual: result.ToString(),
            Reason: result.Detail,
            At: at)
        {
            IsAssertion = true,
        };
    }

    /// <summary>Gives the line back to the timer, ending a sequence if one was running.</summary>
    private static StepResult Resume(PollEveryStep step, PollEngine engine, TimeSpan at)
    {
        bool was = engine.IsSequenced;
        engine.EndSequence();
        return new StepResult(step.Location, step.Describe(), Verdict.Pass,
            Actual: was ? "the round resumes" : null, At: at);
    }

    /// <summary>Puts the host into the mode where the line carries only what the case names.</summary>
    private static StepResult Sequence(PollInSequenceStep step, PollEngine engine, TimeSpan at)
    {
        if (!engine.BeginSequence())
        {
            return new StepResult(step.Location, step.Describe(), Verdict.Fail,
                Expected: "the round's cycle on the line to finish before the sequence begins",
                Actual: "a cycle was still on the line when the wait for it ran out",
                Reason: "that cycle's general poll can still draw what this case sends for, so what "
                        + "follows is not the sequence the case describes. A cycle normally ends "
                        + "within one response timeout; a link slow to take bytes holds it longer.",
                At: at) { IsAssertion = true };
        }

        return new StepResult(step.Location, step.Describe(), Verdict.Pass,
            Actual: "the round and the synchronisation poll are stopped; the line now carries "
                    + "only what this case sends",
            At: at);
    }

    /// <summary>Sends one general poll the case named, and checks what it drew.</summary>
    /// <remarks>
    /// Outside a sequence this is refused rather than sent. The round is already sending general
    /// polls on its own, so one more placed by hand would be a message the case did not account
    /// for — and the exception it drew would have been drawn by the round just as easily, which
    /// makes the assertion say nothing.
    /// </remarks>
    private static StepResult SendGeneralPoll(
        SendGeneralPollStep step, PollEngine engine, TimeSpan at)
    {
        if (!engine.IsSequenced)
        {
            return new StepResult(step.Location, step.Describe(), Verdict.Fail,
                Expected: "a general poll this case owns",
                Actual: "the host is polling a round on a timer",
                Reason: "a general poll placed by hand while the round is running is one more "
                        + "message among many, and what it drew the round would have drawn anyway. "
                        + "Put 'host poll sequence' before it.",
                At: at) { IsAssertion = true };
        }

        GeneralPollResult result = engine.PollGenerally(
            step.To, purpose: WirePurpose.Label("general poll", step.Describe()));

        (bool held, string expected) = step.Draws switch
        {
            DrawExpectation.Exception =>
                (result.Outcome == GeneralPollOutcome.Exception && result.Code == step.Code && InFormat(step.Format, result),
                    $"exception {step.CodeName}{FormatWords(step.Format)}"),
            DrawExpectation.NoActivity =>
                (result.Outcome == GeneralPollOutcome.NoActivity && InFormat(step.Format, result),
                    $"no activity{FormatWords(step.Format)}"),
            DrawExpectation.Silence =>
                (result.Outcome == GeneralPollOutcome.Silent, "silence"),
            DrawExpectation.AnyException =>
                (result.Outcome == GeneralPollOutcome.Exception && InFormat(step.Format, result),
                    $"an exception{FormatWords(step.Format)}"),
            _ => (result.Outcome != GeneralPollOutcome.NotSent, "the poll to reach the line"),
        };

        if (step.OrSilence)
            (held, expected) = (held || result.Outcome == GeneralPollOutcome.Silent, $"{expected}, or silence");

        return new StepResult(
            step.Location,
            step.Describe(),
            held ? Verdict.Pass : Verdict.Fail,
            Expected: expected,
            Actual: result.ToString(),
            Reason: held ? null : result.Detail,
            At: at)
        {
            IsAssertion = step.Draws != DrawExpectation.Unasserted,
        };
    }

    /// <summary>Sends the broadcast to address 00, and checks no machine answered it.</summary>
    private static StepResult SendSyncPoll(SendSyncPollStep step, PollEngine engine, TimeSpan at)
    {
        GeneralPollResult result = engine.Synchronise(purpose: step.Describe());
        bool held = result.Outcome == GeneralPollOutcome.Broadcast;

        return new StepResult(
            step.Location,
            step.Describe(),
            held ? Verdict.Pass : Verdict.Fail,
            Expected: "a broadcast no machine answers",
            Actual: result.ToString(),
            Reason: held && !result.IsLoopBreakChirp ? null : result.Detail,
            At: at)
        {
            IsAssertion = true,
        };
    }

    /// <summary>
    /// Checks that a long poll was met with silence, and tells silence from a refusal.
    /// </summary>
    /// <remarks>
    /// The two are the machine saying different things and a case that treated them alike would
    /// pass on the wrong one: a refusal is the command understood and declined, silence is the
    /// command never acted on. The category gate that makes two hosts on one machine safe produces
    /// silence, so this is the step that can assert it.
    /// </remarks>
    private static StepResult ExpectSilence(
        ExpectNoReplyStep step, PollEngine engine, SasAddress? machine, TimeSpan at)
    {
        //  A poll shorter than the machine's receiver frames it is dropped as incomplete before
        //  any handler sees it, so its silence is the framing and says nothing about anything
        //  else. Refused rather than allowed to pass: a case asserting the silence of $4D with no
        //  data would read as a channel gate working when the message never arrived at all, and
        //  this build had two such cases before the guard was written.
        if (SasCatalogue.LongPolls.TryGetValue(step.Command, out SasLongPollInfo? info)
            && info.HostMessageLength is { } framed
            && (framed < 0 ? !CarriesItsLength(step.Data) : framed > 2 + step.Data.Length + (info.RequiresCheckSequence == true ? 2 : 0)))
        {
            return new StepResult(step.Location, step.Describe(), Verdict.Fail,
                Expected: "silence that means something",
                Actual: $"a {2 + step.Data.Length}-byte poll of a command the machine frames at "
                        + (framed < 0 ? "the length its first data byte gives, which this poll does not match" : $"{framed} bytes"),
                Reason: $"the machine's receiver drops a short ${step.Command:X2} as incomplete "
                        + "before any handler sees it, so this silence would be the framing and "
                        + "not what the case is about. Give the command its data.",
                At: at) { IsAssertion = true };
        }

        LongPollResult result = engine.Execute(step.Command, step.Data, to: machine);
        bool silent = result.Outcome == LongPollOutcome.Silent;

        return new StepResult(
            step.Location,
            step.Describe(),
            silent ? Verdict.Pass : Verdict.Fail,
            Expected: "silence",
            Actual: result.ToString(),
            Reason: silent ? null : result.Detail,
            At: at)
        {
            IsAssertion = true,
        };
    }

    private StepResult ApplyStimulus(
        StimulusStep step,
        PollEngine engine,
        SasAddress? machine,
        ScriptEnvironment environment,
        ReportedExceptions exceptions,
        ScriptTest test,
        Baselines baselines,
        LastStimulus window,
        AnsweredPolls answered,
        TimeSpan at)
    {
        // Take the baseline before acting, so a relative assertion afterwards measures the effect
        // of this step and not of everything since the test began.
        RefreshBaselines(engine, machine, test.WatchedMeters, baselines);

        // Every reply captured so far describes the machine as it was before this step, so none of
        // them may answer an assertion made after it.
        answered.Forget();
        window.At = at;
        window.Description = step.Describe();

        IReadOnlyList<string>? cleared = null;
        try
        {
            // Before the printer is withdrawn below, or giving it back would undo that.
            if (environment.Stimulus is IClearsLeftovers clears && OpensTheCase(test, step))
                cleared = clears.ClearLeftovers(new RunnerHostView(engine, machine, exceptions, _openHandpays));

            bool printerWithdrawn = WithdrawsPrinter(environment.Stimulus, step);
            if (printerWithdrawn && step is HandpayStep
                && SetPrinterAsCashoutDevice(engine, machine, allowed: false) is { } refused)
            {
                return new StepResult(step.Location, step.Describe(), Verdict.Fail,
                    Expected: "the machine to accept long poll 7B withdrawing the printer",
                    Actual: refused,
                    Reason: "without it the cash-out prints a ticket instead of owing a hand pay",
                    At: at) { IsAssertion = true };
            }

            // A step a person already did as part of a group is not asked for again.
            if (_doneInGroup.Remove(step, out string? groupedSkip))
            {
                return groupedSkip is null
                    ? new StepResult(step.Location, step.Describe(), Verdict.Pass,
                        Actual: "done with the actions before it, from one prompt", At: at)
                    : new StepResult(step.Location, step.Describe(), Verdict.Skip,
                        Reason: groupedSkip, At: at);
            }

            // A person can take minutes; a sequenced host sends nothing meanwhile, and five silent
            // seconds put the machine into a loop break.
            using (environment.Stimulus is ManualStimulusBackend && LinkKeepAlive.Suits(step)
                       ? LinkKeepAlive.Start(engine)
                       : null)
            {
                if (environment.Stimulus is ManualStimulusBackend manual
                    && GroupStartingAt(test, step) is { Count: > 1 } group)
                    ApplyGroup(manual, group, machine);
                else if (environment.Stimulus is IHostAwareStimulusBackend aware)
                    aware.Apply(step, machine, new RunnerHostView(engine, machine, exceptions, _openHandpays));
                else
                    environment.Stimulus.Apply(step, machine);
            }

            MachineResynchronisation? resync = step is PowerCycleStep { Resynchronise: true } or MemoryFaultStep or NvramClearStep
                ? MachineResynchronisation.Run(engine)
                : null;
            if (resync is { Failed: true } stillChirping)
            {
                return new StepResult(step.Location, step.Describe(), Verdict.Fail,
                    Expected: "the machine to stop chirping once the host synchronises it",
                    Actual: stillChirping.Summary,
                    Reason: "a machine still in a loop break ignores polls for itself, so every "
                            + "assertion after this step would read the wrong thing",
                    At: at) { IsAssertion = true };
            }

            if (printerWithdrawn && step is HandpayResetStep
                && SetPrinterAsCashoutDevice(engine, machine, allowed: true) is { } notRestored)
            {
                return new StepResult(step.Location, step.Describe(), Verdict.Fail,
                    Expected: "the machine to accept long poll 7B giving the printer back",
                    Actual: notRestored,
                    Reason: "every later cash-out in this run would owe a hand pay instead of printing",
                    At: at) { IsAssertion = true };
            }

            string? actual = printerWithdrawn
                ? step is HandpayStep
                    ? "the host withdrew the printer as cash-out device (7B bit 0) first"
                    : "the host gave the printer back as cash-out device (7B bit 0) after"
                : resync?.Summary;
            if (cleared is not null)
                actual = "before the case: " + string.Join("; ", cleared) + (actual is null ? "" : "; " + actual);

            return new StepResult(step.Location, step.Describe(), Verdict.Pass, Actual: actual, At: at);
        }
        catch (StimulusUnavailableException unavailable)
        {
            if (unavailable.EndsTheCase)
                _endedByRefusal = unavailable.Reason;

            return new StepResult(step.Location, step.Describe(), Verdict.Skip,
                Reason: unavailable.Reason, At: at);
        }
    }

    /// <summary>True for a case's first stimulus, unless it is a settle, which clears the same leftovers itself.</summary>
    private static bool OpensTheCase(ScriptTest test, StimulusStep step) =>
        step is not SettleStep && ReferenceEquals(test.Steps.OfType<StimulusStep>().FirstOrDefault(), step);

    /// <summary>The run of door and button steps that starts at this one, with nothing else between them.</summary>
    private static List<StimulusStep> GroupStartingAt(ScriptTest test, StimulusStep first)
    {
        var group = new List<StimulusStep>();
        int start = -1;
        for (int i = 0; i < test.Steps.Count; i++)
        {
            if (ReferenceEquals(test.Steps[i], first))
            {
                start = i;
                break;
            }
        }

        if (start < 0 || !ManualStimulusBackend.CanGroup(first))
            return group;

        for (int i = start; i < test.Steps.Count && test.Steps[i] is StimulusStep next
             && ManualStimulusBackend.CanGroup(next); i++)
            group.Add(next);
        return group;
    }

    /// <summary>Asks once for the whole group, and settles the steps after the first from that one answer.</summary>
    private void ApplyGroup(ManualStimulusBackend manual, List<StimulusStep> group, SasAddress? machine)
    {
        try
        {
            manual.ApplyGroup(group, machine);
            foreach (StimulusStep rest in group.Skip(1))
                _doneInGroup[rest] = null;
        }
        catch (StimulusUnavailableException unavailable)
        {
            foreach (StimulusStep rest in group.Skip(1))
                _doneInGroup[rest] = unavailable.Reason;
            throw;
        }
    }

    /// <summary>True when this backend's hand pay needs the host to withdraw the printer, or give it back.</summary>
    private static bool WithdrawsPrinter(IStimulusBackend backend, StimulusStep step)
    {
        string key = step switch
        {
            HandpayStep => "stimulus.handpay",
            HandpayResetStep => "stimulus.handpay.reset",
            _ => string.Empty,
        };

        return key.Length > 0
               && backend.Capabilities.TryGetValue(key, out string? how)
               && how == CapabilityProbe.HandpayByWithdrawnPrinter;
    }

    /// <summary>
    /// Sends long poll 7B selecting only control bit 0, "use printer as cash-out device".
    /// </summary>
    /// <returns>Null when the machine answered, or what it did instead.</returns>
    private static string? SetPrinterAsCashoutDevice(PollEngine engine, SasAddress? machine, bool allowed)
    {
        // Length 8, control mask 0001, status 0001 or 0000 (both little-endian), and zero expirations,
        // which leave the machine's own.
        byte[] data = [0x08, 0x01, 0x00, allowed ? (byte)0x01 : (byte)0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
        LongPollResult result = engine.Execute(0x7B, data, to: machine);
        return result.Succeeded ? null : result.ToString();
    }

    private static StepResult CheckException(
        ExpectExceptionStep step,
        PollEngine engine,
        SasAddress? machine,
        ReportedExceptions exceptions,
        LastStimulus window,
        TimeSpan at)
    {
        long deadline = Environment.TickCount64 + (long)step.Within.TotalMilliseconds;
        ExceptionReport? match;

        while (true)
        {
            match = exceptions.Match(engine.Channel, machine, step.Code);
            if (match is not null || Environment.TickCount64 >= deadline)
                break;

            Thread.Sleep(5);
        }

        if (step.Negated)
        {
            return match is null
                ? new StepResult(step.Location, step.Describe(), Verdict.Pass,
                    Expected: $"no {step.Name}", Actual: "none arrived", At: at) { IsAssertion = true }
                : new StepResult(step.Location, step.Describe(), Verdict.Fail,
                    Expected: $"no {step.Name}",
                    Actual: $"{step.Name} arrived at {match.Elapsed.TotalMilliseconds:F0}ms",
                    Reason: Blame(match, window),
                    At: at) { IsAssertion = true };
        }

        if (match is null)
        {
            return new StepResult(step.Location, step.Describe(), Verdict.Fail,
                Expected: SasNames.DescribeException(step.Code),
                Actual: $"nothing in {step.Within.TotalMilliseconds:F0}ms",
                At: at) { IsAssertion = true };
        }

        exceptions.Consume(match);
        return new StepResult(step.Location, step.Describe(), Verdict.Pass,
            Expected: SasNames.DescribeException(step.Code),
            Actual: $"arrived at {match.Elapsed.TotalMilliseconds:F0}ms",
            At: at) { IsAssertion = true };
    }

    /// <summary>
    /// Waits for a real-time event and checks one field of what it carried.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Three failures that look alike are kept apart, because they need different fixes. The event
    /// never arrived. It arrived as a bare exception code, which means the host never turned
    /// reporting on — a machine reporting the old way carries no payload at all, and saying "the
    /// field was missing" would send somebody looking at the layout. Or it arrived with bytes that
    /// do not fit the established payload, which is a finding about the machine.
    /// </para>
    /// <para>
    /// Unlike an exception expectation, a matched event is <em>not</em> consumed. The two steps ask
    /// different questions: one asks whether the event happened, so reading it twice would be
    /// reading two events, and this one asks what a payload held, so three assertions about three
    /// fields of one event have to see the same event. A script that means the next event says so
    /// with 'host forget exceptions' between the two, which is how it would separate two
    /// exceptions as well.
    /// </para>
    /// </remarks>
    private static StepResult CheckEventField(
        ExpectEventFieldStep step,
        PollEngine engine,
        SasAddress? machine,
        ReportedExceptions exceptions,
        TimeSpan at)
    {
        SasEventLayout? layout = SasEventLayouts.For(step.Code);
        if (layout is null)
        {
            return new StepResult(step.Location, step.Describe(), Verdict.Skip,
                Reason: $"this build has established no payload for exception ${step.Code:X2}",
                At: at);
        }

        long deadline = Environment.TickCount64 + (long)step.Within.TotalMilliseconds;
        ExceptionReport? match;

        while (true)
        {
            match = exceptions.Match(engine.Channel, machine, step.Code);
            if (match is not null || Environment.TickCount64 >= deadline)
                break;

            Thread.Sleep(5);
        }

        if (match is null)
        {
            return new StepResult(step.Location, step.Describe(), Verdict.Fail,
                Expected: step.Describe(),
                Actual: $"no {step.EventName} in {step.Within.TotalMilliseconds:F0}ms",
                At: at) { IsAssertion = true };
        }

        if (match.Data is not { } payload)
        {
            return new StepResult(step.Location, step.Describe(), Verdict.Skip,
                Reason: $"{step.EventName} arrived as a bare exception code, so it carried no "
                    + "payload: real-time event reporting is not on, and long poll $0E turns it on",
                At: at);
        }

        // Rebuilt into the message the decoder reads, so one reader covers a recorded event and a
        // live one and the two cannot drift.
        byte[] frame = new byte[SasEventLayouts.HeaderLength + payload.Length + 2];
        frame[1] = SasEventLayouts.Marker;
        frame[2] = step.Code;
        payload.CopyTo(frame, SasEventLayouts.HeaderLength);

        SasDecoded decoded = SasMessageDecoder.DecodeEvent(layout, frame);
        if (!decoded.Succeeded)
        {
            return new StepResult(step.Location, step.Describe(), Verdict.Fail,
                Expected: step.Describe(), Actual: Convert.ToHexString(payload),
                Reason: decoded.Failure, At: at) { IsAssertion = true };
        }

        SasValue? value = decoded[step.Field];
        if (value is null)
        {
            return new StepResult(step.Location, step.Describe(), Verdict.Fail,
                Expected: step.Describe(),
                Actual: $"the event held no '{step.Field}'; it held "
                        + string.Join(", ", decoded.Paths),
                At: at) { IsAssertion = true };
        }

        bool held;
        string actualText;
        if (step.ExpectedText is not null)
        {
            actualText = value.Text ?? value.ToHex();
            bool same = string.Equals(actualText, step.ExpectedText, StringComparison.Ordinal);
            held = step.Comparison == SasComparison.Equal ? same : !same;
        }
        else if (value.Number is { } number)
        {
            actualText = number.ToString(CultureInfo.InvariantCulture);
            held = Compare(number, step.Comparison, step.ExpectedNumber!.Value);
        }
        else
        {
            return new StepResult(step.Location, step.Describe(), Verdict.Fail,
                Expected: step.Describe(),
                Actual: $"'{step.Field}' is {value.ToHex()}, which is not a number",
                At: at) { IsAssertion = true };
        }

        return new StepResult(step.Location, step.Describe(), held ? Verdict.Pass : Verdict.Fail,
            Expected: step.Describe(), Actual: actualText, At: at) { IsAssertion = true };
    }

    private static StepResult CheckMeter(
        ExpectMeterStep step,
        PollEngine engine,
        SasAddress? machine,
        Baselines baselines,
        TimeSpan at)
    {
        if (!MeterIndex.TryResolve(step.Meter, out MeterSource source))
        {
            return new StepResult(step.Location, step.Describe(), Verdict.Skip,
                Reason: $"this build cannot read the meter '{step.Meter}'", At: at);
        }

        long deadline = Environment.TickCount64 + (long)step.Within.TotalMilliseconds;
        long? actual = null;
        string? failure = null;

        while (true)
        {
            (actual, failure) = ReadMeter(engine, source, machine);
            if (actual is not null && Holds(step, machine, baselines, actual.Value))
                break;
            if (Environment.TickCount64 >= deadline)
                break;
            Thread.Sleep(10);
        }

        if (actual is null)
        {
            return new StepResult(step.Location, step.Describe(), Verdict.Fail,
                Expected: step.Describe(), Actual: failure ?? "the meter could not be read",
                Reason: failure, At: at) { IsAssertion = true };
        }

        long baseline = baselines.Of(machine, step.Meter);
        bool held = Holds(step, machine, baselines, actual.Value);

        string expected = step.Comparison switch
        {
            MeterComparison.IncreasedBy => $"{baseline} + {step.Value} = {baseline + step.Value}",
            MeterComparison.IncreasedByAtLeast => $"at least {baseline + step.Value}",
            MeterComparison.Unchanged => $"{baseline}, unchanged",
            MeterComparison.Equals => step.Value.ToString(),
            MeterComparison.AtLeast => $"at least {step.Value}",
            MeterComparison.AtMost => $"at most {step.Value}",
            _ => step.Value.ToString(),
        };

        return new StepResult(
            step.Location,
            step.Describe(),
            held ? Verdict.Pass : Verdict.Fail,
            Expected: expected,
            Actual: $"{actual.Value} (read from lp ${source.Command:X2})",
            At: at) { IsAssertion = true };
    }

    private static bool Holds(
        ExpectMeterStep step,
        SasAddress? machine,
        Baselines baselines,
        long actual)
    {
        long baseline = baselines.Of(machine, step.Meter);
        return step.Comparison switch
        {
            MeterComparison.IncreasedBy => actual - baseline == step.Value,
            MeterComparison.IncreasedByAtLeast => actual - baseline >= step.Value,
            MeterComparison.Unchanged => actual == baseline,
            MeterComparison.Equals => actual == step.Value,
            MeterComparison.AtLeast => actual >= step.Value,
            MeterComparison.AtMost => actual <= step.Value,
            _ => false,
        };
    }

    private static StepResult CheckTicketPrinted(
        ExpectTicketStep step, PrintedTickets printed, TimeSpan at)
    {
        PrintedTicket? ticket = printed.Take(step.Within, CancellationToken.None);
        if (ticket is not null)
        {
            return new StepResult(step.Location, step.Describe(), Verdict.Pass,
                Reason: $"{ticket.FileName}: {ticket.Ticket.AmountCents} cents, "
                    + $"validation {ticket.Ticket.ValidationNumber}",
                At: at);
        }

        // A file that would not read is the more useful answer when there is one: it says the
        // machine did print and something about the ticket is wrong, which is a different problem
        // from a machine that printed nothing.
        string reason = printed.Problems.Count > 0
            ? $"no ticket was printed within {step.Within.TotalSeconds:0.##}s. The wallet holds "
                + $"{printed.Problems.Count} file(s) that would not read: "
                + string.Join("; ", printed.Problems)
            : $"no ticket was printed within {step.Within.TotalSeconds:0.##}s. Nothing new "
                + $"appeared in {printed.Directory}";

        return new StepResult(step.Location, step.Describe(), Verdict.Fail, Reason: reason, At: at);
    }

    private static StepResult CheckTicketField(
        ExpectTicketFieldStep step, PrintedTickets printed, TimeSpan at)
    {
        if (printed.Current is not { } ticket)
        {
            return new StepResult(step.Location, step.Describe(), Verdict.Error,
                Reason: "there is no printed ticket to assert on; expect one printed first",
                At: at);
        }

        TicketField field = TicketFields.Find(step.Field)!;
        string actual = field.Format(ticket.Ticket);

        bool held;
        if (step.ExpectedNumber is { } expected
            && long.TryParse(actual, NumberStyles.Integer, CultureInfo.InvariantCulture, out long value))
        {
            held = step.Comparison switch
            {
                SasComparison.Equal => value == expected,
                SasComparison.NotEqual => value != expected,
                SasComparison.AtLeast => value >= expected,
                SasComparison.AtMost => value <= expected,
                SasComparison.GreaterThan => value > expected,
                SasComparison.LessThan => value < expected,
                _ => false,
            };
        }
        else
        {
            string wanted = step.ExpectedText ?? step.ExpectedNumber?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
            bool same = string.Equals(actual, wanted, StringComparison.OrdinalIgnoreCase);
            held = step.Comparison == SasComparison.NotEqual ? !same : same;
        }

        string wantedText = step.ExpectedText
            ?? step.ExpectedNumber?.ToString(CultureInfo.InvariantCulture)
            ?? "?";

        return held
            ? new StepResult(step.Location, step.Describe(), Verdict.Pass,
                Reason: $"{ticket.FileName}: {step.Field} is {Shown(actual)}", At: at)
            : new StepResult(step.Location, step.Describe(), Verdict.Fail,
                Reason: $"{ticket.FileName}: {step.Field} is {Shown(actual)}, not {wantedText}",
                At: at);
    }

    /// <summary>An empty field said as a word, so a message does not trail off into nothing.</summary>
    private static string Shown(string value) => value.Length == 0 ? "unset" : value;

    private static StepResult CheckField(
        ExpectFieldStep step,
        PollEngine engine,
        SasAddress? machine,
        AnsweredPolls answered,
        PrintedTickets printed,
        SavedValues saved,
        TimeSpan at)
    {
        //  Resolved before the poll is read, so a comparison against a ticket that was never
        //  printed says that rather than blaming the reply.
        long? fromTicket = null;
        if (step.ExpectedTicketField is not null)
        {
            if (printed.Current is not { } paper)
            {
                return new StepResult(step.Location, step.Describe(), Verdict.Error,
                    Reason: "there is no printed ticket to compare against; "
                        + "expect one printed first",
                    At: at);
            }

            string written = TicketFields.Find(step.ExpectedTicketField)!.Format(paper.Ticket);
            if (!long.TryParse(written, NumberStyles.Integer, CultureInfo.InvariantCulture,
                    out long parsed))
            {
                return new StepResult(step.Location, step.Describe(), Verdict.Error,
                    Reason: $"{paper.FileName}: {step.ExpectedTicketField} is "
                        + $"{Shown(written)}, which is not a number",
                    At: at);
            }

            fromTicket = parsed;
        }

        //  Remembered values are resolved before the poll too, so a comparison with one that was
        //  never taken says which and why rather than blaming the reply.
        long? fromSaved = null;
        string? savedText = null;
        if (step.ExpectedSum is { } sum)
        {
            if (!ResolveSum(sum, saved, out long total, out string? text, out string? missing))
            {
                return new StepResult(step.Location, step.Describe(), Verdict.Skip,
                    Reason: missing, At: at);
            }

            fromSaved = text is null ? total : null;
            savedText = text;
        }

        if (ReadField(step, step.Command, step.Field, engine, machine, answered, at,
                out SasValue? read) is { } unread)
        {
            return unread;
        }

        SasValue value = read!;
        bool held;
        string actualText;

        if (savedText is not null)
        {
            actualText = value.Text ?? value.ToHex();
            bool same = string.Equals(actualText, savedText, StringComparison.Ordinal);
            held = step.Comparison == SasComparison.Equal ? same : !same;
        }
        else if ((fromTicket ?? fromSaved) is { } wanted)
        {
            if (value.Number is not { } reported)
            {
                return new StepResult(step.Location, step.Describe(), Verdict.Fail,
                    Expected: step.Describe(),
                    Actual: $"'{step.Field}' is {value.ToHex()}, which is not a number",
                    At: at) { IsAssertion = true };
            }

            actualText = reported.ToString(CultureInfo.InvariantCulture);
            held = Compare(reported, step.Comparison, wanted);
        }
        else if (step.ExpectedText is not null)
        {
            actualText = value.Text ?? value.ToHex();
            bool same = string.Equals(actualText, step.ExpectedText, StringComparison.Ordinal);
            held = step.Comparison == SasComparison.Equal ? same : !same;
        }
        else if (value.Number is { } number)
        {
            actualText = number.ToString();
            held = Compare(number, step.Comparison, step.ExpectedNumber!.Value);
        }
        else
        {
            return new StepResult(step.Location, step.Describe(), Verdict.Fail,
                Expected: step.Describe(),
                Actual: $"'{step.Field}' is {value.ToHex()}, which is not a number",
                At: at) { IsAssertion = true };
        }

        return new StepResult(
            step.Location,
            step.Describe(),
            held ? Verdict.Pass : Verdict.Fail,
            Expected: (fromTicket ?? fromSaved)?.ToString(CultureInfo.InvariantCulture)
                ?? savedText ?? step.ExpectedText ?? step.ExpectedNumber?.ToString(),
            Actual: actualText,
            At: at) { IsAssertion = true };
    }

    /// <summary>
    /// Reads one field of a long poll's reply: the reply this test already has, or a fresh ask.
    /// </summary>
    /// <returns>Null with the value, or the verdict that stops the step.</returns>
    private static StepResult? ReadField(
        ScriptStep step,
        byte command,
        string field,
        PollEngine engine,
        SasAddress? machine,
        AnsweredPolls answered,
        TimeSpan at,
        out SasValue? value)
    {
        value = null;
        SasMessageLayout? layout = SasLayouts.For(command);
        if (layout is null)
        {
            return new StepResult(step.Location, step.Describe(), Verdict.Skip,
                Reason: $"this build cannot decode the reply to long poll ${command:X2}", At: at);
        }

        // The reply this test already has, when it has one. Asking again would ask a different
        // question for any long poll that carries data, because the second ask carries none.
        LongPollResult reply = answered.Recall(command) ?? engine.Execute(command, to: machine);
        if (!reply.Succeeded)
        {
            return new StepResult(step.Location, step.Describe(), Verdict.Fail,
                Expected: step.Describe(), Actual: reply.ToString(), Reason: reply.Detail, At: at)
            { IsAssertion = true };
        }

        SasDecoded decoded = SasMessageDecoder.DecodeResponse(layout, reply.Frame);
        if (!decoded.Succeeded)
        {
            return new StepResult(step.Location, step.Describe(), Verdict.Fail,
                Expected: step.Describe(), Actual: reply.ToHex(), Reason: decoded.Failure, At: at)
            { IsAssertion = true };
        }

        value = decoded[field];
        if (value is null)
        {
            return new StepResult(step.Location, step.Describe(), Verdict.Fail,
                Expected: step.Describe(),
                Actual: $"the reply held no '{field}'; it held " + string.Join(", ", decoded.Paths),
                At: at) { IsAssertion = true };
        }

        return null;
    }

    /// <summary>Keeps a field of a reply under its name, or records why it could not.</summary>
    private static StepResult Remember(
        RememberFieldStep step,
        PollEngine engine,
        SasAddress? machine,
        AnsweredPolls answered,
        SavedValues saved,
        TimeSpan at)
    {
        StepResult? unread = ReadField(
            step, step.Command, step.Field, engine, machine, answered, at, out SasValue? value);
        if (unread is not null)
        {
            saved.Lose(step.Name,
                $"saved.{step.Name} was not taken: {unread.Reason ?? unread.Actual}");
            return unread;
        }

        saved.Keep(step.Name, value!);
        string shown = value!.Number?.ToString(CultureInfo.InvariantCulture)
            ?? value.Text ?? value.ToHex();
        return new StepResult(step.Location, step.Describe(), Verdict.Pass,
            Actual: $"saved.{step.Name} = {shown}", At: at);
    }

    /// <summary>
    /// Adds up remembered values and numbers. A lone remembered text value comes back as text, for
    /// == and !=; anything else must be a number.
    /// </summary>
    private static bool ResolveSum(
        SavedSum sum, SavedValues saved, out long total, out string? text, out string? missing)
    {
        total = 0;
        text = null;
        missing = null;
        foreach (SavedTerm term in sum.Terms)
        {
            long number;
            if (term.Name is { } name)
            {
                if (saved.Recall(name) is not { } value)
                {
                    missing = saved.WhyMissing(name);
                    return false;
                }

                if (value.Number is not { } held)
                {
                    if (sum.OnlyName is not null)
                    {
                        text = value.Text ?? value.ToHex();
                        return true;
                    }

                    missing = $"saved.{name} is {value.ToHex()}, which is not a number to add";
                    return false;
                }

                number = held;
            }
            else if (term.ClockDays is { } days)
            {
                number = saved.Clock.Field(days, term.ClockField!);
            }
            else
            {
                number = term.Number!.Value;
            }

            total += term.Sign * number;
        }

        return true;
    }

    private static StepResult CheckLink(ExpectLinkStep step, PollEngine engine, TimeSpan at)
    {
        long deadline = Environment.TickCount64 + (long)step.Within.TotalMilliseconds;
        while (engine.State != step.Expected && engine.LinkFault is null
               && Environment.TickCount64 < deadline)
        {
            Thread.Sleep(5);
        }

        bool held = engine.State == step.Expected;
        return new StepResult(
            step.Location,
            step.Describe(),
            held ? Verdict.Pass : Verdict.Fail,
            Expected: step.Expected.ToString(),
            Actual: engine.State.ToString(),
            Reason: held ? null : engine.LinkFault,
            At: at) { IsAssertion = true };
    }

    private static bool Compare(long actual, SasComparison comparison, long expected) => comparison switch
    {
        SasComparison.Equal => actual == expected,
        SasComparison.NotEqual => actual != expected,
        SasComparison.LessThan => actual < expected,
        SasComparison.AtMost => actual <= expected,
        SasComparison.GreaterThan => actual > expected,
        SasComparison.AtLeast => actual >= expected,
        SasComparison.BitsSet => (actual & expected) == expected,
        SasComparison.BitsClear => (actual & expected) == 0,
        _ => false,
    };

    private static void RefreshBaselines(
        PollEngine engine,
        SasAddress? machine,
        IReadOnlyList<string> meters,
        Baselines baselines)
    {
        foreach (string meter in meters)
        {
            if (!MeterIndex.TryResolve(meter, out MeterSource source))
                continue;

            (long? value, _) = ReadMeter(engine, source, machine, WirePurpose.MeterBaseline);
            if (value is not null)
                baselines.Set(machine, meter, value.Value);
        }
    }

    /// <param name="purpose">
    /// Why the meter is being read, for the reads no step asked for. A baseline is taken before
    /// the first step and again before every stimulus, so a log that did not mark them would show
    /// polls a reader could not account for.
    /// </param>
    private static (long? Value, string? Failure) ReadMeter(
        PollEngine engine, MeterSource source, SasAddress? machine, string? purpose = null)
    {
        SasMessageLayout? layout = SasLayouts.For(source.Command);
        if (layout is null)
            return (null, $"long poll ${source.Command:X2} has no layout");

        LongPollResult reply = engine.Execute(source.Command, purpose: purpose, to: machine);
        if (!reply.Succeeded)
            return (null, reply.Detail ?? reply.Outcome.ToString());

        SasDecoded decoded = SasMessageDecoder.DecodeResponse(layout, reply.Frame);
        if (!decoded.Succeeded)
            return (null, decoded.Failure);

        long? value = decoded.Number(source.Field);
        return value is null
            ? (null, $"the reply held no '{source.Field}'")
            : (value, null);
    }

    private static Verdict Aggregate(IReadOnlyList<StepResult> steps)
    {
        if (steps.Any(s => s.Verdict == Verdict.Error))
            return Verdict.Error;
        if (steps.Any(s => s.Verdict == Verdict.Fail))
            return Verdict.Fail;

        // A test that made no claim at all has not passed. Reporting it green would be exactly
        // the silent pass this project refuses.
        if (!steps.Any(s => s.IsAssertion && s.Verdict == Verdict.Pass))
            return Verdict.Skip;

        return steps.Any(s => s.Verdict == Verdict.Skip) ? Verdict.Skip : Verdict.Pass;
    }

    /// <summary>
    /// A test that could not run. The verdict still joins the stream, because a test that started
    /// and never finished would leave the log looking as though it were still going.
    /// </summary>
    private TestOutcome Skipped(
        ScriptTest test,
        Stopwatch stopwatch,
        DateTimeOffset startedAt,
        string reason,
        SasChannel channel,
        ClockBase testBase,
        RunProvenance? provenance = null)
    {
        var outcome = new TestOutcome
        {
            Name = test.Name,
            Location = test.Location,
            Verdict = Verdict.Skip,
            Tags = test.Tags,
            Requirements = test.Requirements,
            Machine = test.Machine,
            StartedAt = startedAt,
            Duration = stopwatch.Elapsed,
            SkipReason = reason,
            Provenance = provenance,
            Steps = [new StepResult(test.Location, test.Name, Verdict.Skip, Reason: reason)],
        };

        Log.TestFinished(outcome, channel);
        return outcome;
    }
}
