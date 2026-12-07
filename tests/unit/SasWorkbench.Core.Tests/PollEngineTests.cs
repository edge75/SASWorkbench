using System.Diagnostics;
using SasWorkbench.Core.Diagnostics;
using SasWorkbench.Core.Polling;
using SasWorkbench.Core.Protocol;
using SasWorkbench.Core.Transport;
using SasWorkbench.Core.Wire;

namespace SasWorkbench.Core.Tests;

public class PollEngineTests
{
    private static readonly SasAddress Address = SasAddress.Of(1);

    /// <summary>
    /// A quick poll loop with a patient host. The patience is deliberately far longer than any
    /// machine here takes to answer: these tests are about what the engine does with a reply, and
    /// a machine whose thread is not scheduled for a while is the one thing four test assemblies
    /// running at once reliably produce. The two tests that are about a clock set their own.
    /// </summary>
    private static PollEngineOptions FastOptions() => new()
    {
        Address = Address,
        PollInterval = TimeSpan.FromMilliseconds(20),
        ResponseTimeout = TimeSpan.FromSeconds(2),
        QuietGap = TimeSpan.FromMilliseconds(15),
        LinkDownAfter = TimeSpan.FromSeconds(5),
    };

    private static bool WaitUntil(Func<bool> condition, int milliseconds = 3000)
    {
        long deadline = Environment.TickCount64 + milliseconds;
        while (Environment.TickCount64 < deadline)
        {
            if (condition())
                return true;
            Thread.Sleep(5);
        }

        return condition();
    }

    /// <summary>
    /// The synchronisation poll is not optional. A machine that has just powered up, or that has
    /// seen a loop break, ignores every poll addressed to itself until it has seen a general poll
    /// of address zero — so an engine that skipped it would be answered by silence and would be
    /// right to be.
    /// </summary>
    [Fact]
    public void Sends_a_synchronisation_poll_before_polling_the_machine()
    {
        using var bus = new LoopbackBus();
        using var machine = new ScriptedMachine(bus.Egm, Address);
        machine.Start();

        using var engine = new PollEngine(bus.Host, FastOptions());
        engine.Start();

        Assert.True(WaitUntil(() => machine.Snapshot().Sync >= 2 && machine.Snapshot().General >= 2));
        Assert.Equal(0, machine.Snapshot().Misplaced);
    }

    [Fact]
    public void Reports_each_exception_a_general_poll_returns()
    {
        using var bus = new LoopbackBus();
        using var machine = new ScriptedMachine(bus.Egm, Address);
        machine.Exceptions.Enqueue(0x15);
        machine.Exceptions.Enqueue(0x11);
        machine.Exceptions.Enqueue(0x17);
        machine.Start();

        var reported = new List<byte>();
        using var engine = new PollEngine(bus.Host, FastOptions());
        engine.ExceptionReported += report =>
        {
            lock (reported)
                reported.Add(report.Code);
        };
        engine.Start();

        Assert.True(WaitUntil(() =>
        {
            lock (reported)
                return reported.Count >= 3;
        }));

        lock (reported)
            Assert.Equal<byte[]>([0x15, 0x11, 0x17], reported.Take(3).ToArray());
    }

    [Fact]
    public void An_empty_exception_queue_is_not_reported_as_an_exception()
    {
        using var bus = new LoopbackBus();
        using var machine = new ScriptedMachine(bus.Egm, Address);
        machine.Start();

        int reports = 0;
        using var engine = new PollEngine(bus.Host, FastOptions());
        engine.ExceptionReported += _ => Interlocked.Increment(ref reports);
        engine.Start();

        Assert.True(WaitUntil(() => machine.Snapshot().General >= 4));
        Assert.Equal(0, Volatile.Read(ref reports));
        Assert.Equal(LinkState.Up, engine.State);
    }

    [Fact]
    public void A_long_poll_answered_in_full_carries_its_payload_back()
    {
        using var bus = new LoopbackBus();
        using var machine = new ScriptedMachine(bus.Egm, Address);
        // The payload of the captured reply to long poll $1F, minus address, command and check.
        byte[] payload = Convert.FromHexString("5158303031" + "02" + "FF" + "00" + "0000"
                                               + "303031000000" + "39323130");
        machine.Replies[0x1F] = payload;
        machine.Start();

        using var engine = new PollEngine(bus.Host, FastOptions());
        engine.Start();

        LongPollResult result = engine.Execute(0x1F);

        Assert.Equal(LongPollOutcome.Answered, result.Outcome);
        Assert.True(result.Succeeded);
        Assert.Equal<byte[]>(payload, result.Payload.ToArray());

        // The whole frame, exactly as it was captured off the wire, check sequence included.
        Assert.Equal("011F5158303031" + "02" + "FF" + "00" + "0000" + "303031000000"
                     + "39323130" + "863F", result.ToHex());
    }

    /// <summary>
    /// The reply time a poll reports is a duration, and it can be no longer than the call that
    /// waited for it. It was once computed from raw stopwatch ticks read as 100 ns units: right on
    /// Windows, whose stopwatch ticks at 10 MHz, and a hundred times too long on Linux, which ticks
    /// at 1 GHz — a board answering in 44 ms was reported at 4.6 s. The upper bound is the wall
    /// time around the call, so the check holds on any clock and needs no tolerance.
    /// </summary>
    [Fact]
    public void A_reply_time_is_no_longer_than_the_wait_for_it()
    {
        using var bus = new LoopbackBus();
        using var machine = new ScriptedMachine(bus.Egm, Address);
        machine.Replies[0x1F] = [0x11, 0x22];
        machine.SlowToAnswer[0x1F] = TimeSpan.FromMilliseconds(200);
        machine.Start();

        using var engine = new PollEngine(bus.Host, FastOptions());
        engine.Start();

        var wall = Stopwatch.StartNew();
        LongPollResult result = engine.Execute(0x1F);
        wall.Stop();

        Assert.Equal(LongPollOutcome.Answered, result.Outcome);
        Assert.True(result.Latency >= TimeSpan.FromMilliseconds(150),
            $"reply time {result.Latency.TotalMilliseconds:F1} ms for a machine that waits 200 ms");
        Assert.True(result.Latency <= wall.Elapsed,
            $"reply time {result.Latency.TotalMilliseconds:F1} ms is longer than the "
            + $"{wall.Elapsed.TotalMilliseconds:F1} ms the call took");
    }

    [Fact]
    public void An_acknowledgement_is_not_mistaken_for_a_payload()
    {
        using var bus = new LoopbackBus();
        using var machine = new ScriptedMachine(bus.Egm, Address);
        machine.Acknowledge.Add(0x0E);
        machine.Start();

        using var engine = new PollEngine(bus.Host, FastOptions());
        engine.Start();

        LongPollResult result = engine.Execute(0x0E, [0x00]);

        Assert.Equal(LongPollOutcome.Acknowledged, result.Outcome);
        Assert.True(result.Succeeded);
        Assert.True(result.Payload.IsEmpty);
    }

    [Fact]
    public void A_rejection_is_reported_as_a_rejection_and_not_as_success()
    {
        using var bus = new LoopbackBus();
        using var machine = new ScriptedMachine(bus.Egm, Address);
        machine.Reject.Add(0x21);
        machine.Start();

        using var engine = new PollEngine(bus.Host, FastOptions());
        engine.Start();

        LongPollResult result = engine.Execute(0x21);

        Assert.Equal(LongPollOutcome.Rejected, result.Outcome);
        Assert.False(result.Succeeded);
        Assert.NotNull(result.Detail);
    }

    [Fact]
    public void Silence_is_reported_as_silence()
    {
        using var bus = new LoopbackBus();
        using var machine = new ScriptedMachine(bus.Egm, Address);
        machine.Silent.Add(0x2F);
        machine.Start();

        using var engine = new PollEngine(bus.Host, FastOptions());
        engine.Start();

        LongPollResult result = engine.Execute(0x2F);

        Assert.Equal(LongPollOutcome.Silent, result.Outcome);
        Assert.Empty(result.Frame);
    }

    [Fact]
    public void A_bad_check_sequence_is_never_treated_as_an_answer()
    {
        using var bus = new LoopbackBus();
        using var machine = new ScriptedMachine(bus.Egm, Address);
        machine.Replies[0x1F] = [0x51, 0x58, 0x30];
        machine.Corrupt.Add(0x1F);
        machine.Start();

        using var engine = new PollEngine(bus.Host, FastOptions());
        engine.Start();

        LongPollResult result = engine.Execute(0x1F);

        Assert.Equal(LongPollOutcome.BadCheckSequence, result.Outcome);
        Assert.False(result.Succeeded);
        Assert.Equal(1, engine.Statistics.BadCheckSequences);
    }

    /// <summary>
    /// Only a host may set the wakeup bit. A machine that sets one is either broken or the host is
    /// hearing its own transmission, and both are faults worth failing a test over rather than
    /// quietly decoding the frame anyway.
    /// </summary>
    [Fact]
    public void A_wakeup_bit_from_the_machine_fails_the_poll()
    {
        using var bus = new LoopbackBus();
        using var machine = new ScriptedMachine(bus.Egm, Address);
        machine.Replies[0x1F] = [0x51, 0x58];
        machine.WithWakeupBit.Add(0x1F);
        machine.Start();

        using var engine = new PollEngine(bus.Host, FastOptions());
        engine.Start();

        LongPollResult result = engine.Execute(0x1F);

        Assert.Equal(LongPollOutcome.BadCheckSequence, result.Outcome);
        Assert.Contains("wakeup", result.Detail!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, engine.Statistics.WakeupBitsFromMachine);
    }

    [Fact]
    public void A_long_poll_sent_before_the_engine_starts_is_not_silently_dropped()
    {
        using var bus = new LoopbackBus();
        using var engine = new PollEngine(bus.Host, FastOptions());

        LongPollResult result = engine.Execute(0x1F);

        Assert.Equal(LongPollOutcome.NotSent, result.Outcome);
        Assert.NotNull(result.Detail);
    }

    [Fact]
    public void Every_message_is_recorded_in_both_directions()
    {
        using var bus = new LoopbackBus();
        using var machine = new ScriptedMachine(bus.Egm, Address);
        machine.Replies[0x1F] = [0x51, 0x58];
        machine.Start();

        using var engine = new PollEngine(bus.Host, FastOptions());
        engine.Start();
        engine.Execute(0x1F);

        // Waiting on a count would be waiting on the wrong thing: a long poll submitted this early
        // can be served before the first general poll, so four records can arrive without one.
        static bool Sent(IReadOnlyList<WireRecord> log, string hex) => log.Any(
            r => r.Direction == WireDirection.Transmit && r.ToHex() == hex);

        Assert.True(WaitUntil(() =>
        {
            IReadOnlyList<WireRecord> so_far = engine.WireLog.Snapshot();
            return Sent(so_far, "1.80") && Sent(so_far, "1.81") && Sent(so_far, "1.01 0.1F")
                   && so_far.Any(r => r.Direction == WireDirection.Receive);
        }));
    }

    [Fact]
    public void The_link_is_reported_down_when_the_machine_stops_answering()
    {
        using var bus = new LoopbackBus();
        using var machine = new ScriptedMachine(bus.Egm, Address);
        machine.Start();

        // This one is about the clock, so it keeps a short one of its own.
        using var engine = new PollEngine(bus.Host, FastOptions() with
        {
            LinkDownAfter = TimeSpan.FromMilliseconds(500),
        });
        engine.Start();

        Assert.True(WaitUntil(() => engine.State == LinkState.Up));

        machine.Dispose();

        Assert.True(WaitUntil(() => engine.State == LinkState.Down, 4000));
    }

    [Fact]
    public void Channel_one_is_the_default_and_is_carried_on_every_record()
    {
        using var bus = new LoopbackBus();
        using var machine = new ScriptedMachine(bus.Egm, Address);
        machine.Start();

        var options = FastOptions() with { Channel = SasChannel.Two };
        using var engine = new PollEngine(bus.Host, options);
        engine.Start();

        Assert.True(WaitUntil(() => engine.WireLog.Snapshot().Count >= 2));
        Assert.All(engine.WireLog.Snapshot(), r => Assert.Equal(SasChannel.Two, r.Channel));
    }

    [Fact]
    public void Statistics_count_what_the_link_actually_did()
    {
        using var bus = new LoopbackBus();
        using var machine = new ScriptedMachine(bus.Egm, Address);
        machine.Exceptions.Enqueue(0x11);
        machine.Acknowledge.Add(0x0E);
        machine.Start();

        using var engine = new PollEngine(bus.Host, FastOptions());
        engine.Start();
        engine.Execute(0x0E, [0x00]);

        Assert.True(WaitUntil(() => engine.Statistics.GeneralPolls >= 2));
        PollStatistics stats = engine.Statistics;

        Assert.True(stats.SyncPolls >= 2);
        Assert.Equal(1, stats.LongPolls);
        Assert.Equal(1, stats.Exceptions);
    }

    /// <summary>
    /// A reply that arrives after the host gave up waiting must not be handed to the poll that
    /// follows it. SAS ends a message with silence and nothing else, so a late frame cannot be told
    /// apart from the next one by looking at it: unless the line is resynchronised, every later
    /// reply is read one transaction behind for the rest of the session, which is why a single slow
    /// answer used to turn into a whole meter sweep of unreadable meters.
    /// </summary>
    /// <remarks>
    /// The lateness is staged rather than timed. A machine told to stay silent times out on the
    /// clock the engine already owns, and the overdue answer is then put on the line by hand, so
    /// what this proves does not depend on any thread being scheduled promptly. An earlier version
    /// of this test slept its way to the same place and failed roughly one run in ten under load —
    /// a timing test for a timing bug is not evidence of anything.
    /// </remarks>
    [Fact]
    public void A_reply_that_arrives_after_the_host_gave_up_is_not_handed_to_the_next_poll()
    {
        using var bus = new LoopbackBus();
        using var machine = new ScriptedMachine(bus.Egm, Address);
        machine.Silent.Add(0x1F);
        machine.Replies[0x2F] = [0x11, 0x22];
        machine.Start();

        using var engine = new PollEngine(bus.Host, SpacedOutOptions());
        engine.Start();
        Assert.True(WaitUntil(() => engine.State == LinkState.Up, 10000));

        Assert.Equal(LongPollOutcome.Silent,
            engine.Execute(0x1F, [], LongEnoughToBeReached).Outcome);
        PutOnTheLine(bus, AnswerTo(0x1F));

        LongPollResult next = engine.Execute(0x2F, [], LongEnoughToBeReached);

        Assert.True(
            next.Outcome == LongPollOutcome.Answered && next.Frame.Length > 1 && next.Frame[1] == 0x2F,
            $"long poll $2F came back {next.Outcome} as {next.ToHex()} - "
            + "the late reply to $1F was handed to it instead"
            // The counters and the tail of the wire: what went wrong on a link is not something a
            // reader can reconstruct from the name of an outcome.
            + $"\n{engine.Statistics}\n"
            + string.Join('\n', engine.WireLog.Snapshot().TakeLast(20)));
    }

    /// <summary>
    /// A reply that came past the window is named in the log as the late answer to the poll it
    /// belongs to, with how late it was, and still counts as answered: the machine acted on the poll
    /// whether or not the host was still waiting. A software run that failed on a busy laptop used
    /// to show only a silence and a discard, which read like a protocol fault.
    /// </summary>
    /// <remarks>Staged the same way as the test above, so it does not depend on scheduling.</remarks>
    [Fact]
    public void A_late_reply_is_named_with_its_poll_and_still_reported_as_answered()
    {
        using var bus = new LoopbackBus();
        using var machine = new ScriptedMachine(bus.Egm, Address);
        machine.Silent.Add(0x1F);
        machine.Replies[0x2F] = [0x11, 0x22];
        machine.Start();

        using var engine = new PollEngine(bus.Host, SpacedOutOptions());
        var answered = new List<(SasAddress Machine, byte Command, string? Detail)>();
        engine.LongPollAnswered += (from, result) =>
        {
            lock (answered)
                answered.Add((from, result.Command, result.Detail));
        };
        engine.Start();
        Assert.True(WaitUntil(() => engine.State == LinkState.Up, 10000));

        Assert.Equal(LongPollOutcome.Silent, engine.Execute(0x1F, [], LongEnoughToBeReached).Outcome);
        PutOnTheLine(bus, AnswerTo(0x1F));
        Assert.Equal(LongPollOutcome.Answered, engine.Execute(0x2F, [], LongEnoughToBeReached).Outcome);

        string wire = string.Join('\n', engine.WireLog.Snapshot());
        Assert.Contains("reply to long poll $1F", wire, StringComparison.Ordinal);
        Assert.Contains("answered late", wire, StringComparison.Ordinal);
        lock (answered)
        {
            Assert.Contains(answered, heard => heard.Command == 0x1F && heard.Machine == Address
                                               && heard.Detail is not null);
            Assert.Contains(answered, heard => heard.Command == 0x2F && heard.Detail is null);
        }
    }

    /// <summary>
    /// A late reply with more bytes glued after it is still reported, cut where its check sequence
    /// holds; one whose check sequence never holds is only named in the log. A late hand pay read
    /// lost this way is exactly the one settle would then not see.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_late_reply_glued_to_more_bytes_is_reported_only_when_its_check_sequence_holds(bool intact)
    {
        using var bus = new LoopbackBus();
        using var machine = new ScriptedMachine(bus.Egm, Address);
        machine.Silent.Add(0x1F);
        machine.Replies[0x2F] = [0x11, 0x22];
        machine.Start();

        using var engine = new PollEngine(bus.Host, SpacedOutOptions());
        var answered = new List<byte[]>();
        engine.LongPollAnswered += (_, result) =>
        {
            lock (answered)
            {
                if (result.Command == 0x1F)
                    answered.Add(result.Frame);
            }
        };
        engine.Start();
        Assert.True(WaitUntil(() => engine.State == LinkState.Up, 10000));

        Assert.Equal(LongPollOutcome.Silent, engine.Execute(0x1F, [], LongEnoughToBeReached).Outcome);
        byte[] late = AnswerTo(0x1F);
        if (!intact)
            late[^1] ^= 0xFF;
        PutOnTheLine(bus, [.. late, 0x55]);
        Assert.Equal(LongPollOutcome.Answered, engine.Execute(0x2F, [], LongEnoughToBeReached).Outcome);

        Assert.Contains("answered late", string.Join('\n', engine.WireLog.Snapshot()), StringComparison.Ordinal);
        lock (answered)
        {
            if (intact)
                Assert.Equal<byte[]>([AnswerTo(0x1F)], answered);
            else
                Assert.Empty(answered);
        }
    }

    /// <summary>
    /// Draining the line before a poll goes out cannot catch an answer that arrives after the
    /// drain, and a reply echoes the command it answers - so a reply echoing a different one is
    /// not this poll's answer, whatever else is true of it. Without that rule the drain is the
    /// only defence and the drain has a window it cannot close, which is how one command's answer
    /// used to be reported under another command's name.
    /// </summary>
    /// <remarks>
    /// Staged rather than timed, at both ends: the line hands back prepared messages one per read
    /// with a silence after each, so what this proves depends on the order the bytes arrive in and
    /// not on any thread being scheduled promptly.
    /// </remarks>
    [Fact]
    public void A_reply_echoing_another_command_is_not_this_polls_answer()
    {
        using var bus = new LoopbackBus();
        var line = new ScriptedLine(bus.Host, 0x2F, AnswerTo(0x1F));

        using var engine = new PollEngine(line, SpacedOutOptions());
        engine.Start();

        LongPollResult next = engine.Execute(0x2F, [], LongEnoughToBeReached);

        Assert.Equal(LongPollOutcome.Silent, next.Outcome);
        Assert.Contains("discarded", next.Detail, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Discarding the message that cannot be this poll's answer is not the end of the transaction:
    /// the machine still has the rest of its time to answer, and the answer it then gives is the
    /// one the caller asked for. A host that gave up at the first foreign byte would turn one late
    /// reply into a silence for every poll behind it.
    /// </summary>
    [Fact]
    public void The_answer_that_follows_a_discarded_message_is_still_read()
    {
        using var bus = new LoopbackBus();
        var line = new ScriptedLine(bus.Host, 0x2F, AnswerTo(0x1F), AnswerTo(0x2F));

        using var engine = new PollEngine(line, SpacedOutOptions());
        engine.Start();

        LongPollResult next = engine.Execute(0x2F, [], LongEnoughToBeReached);

        Assert.Equal(LongPollOutcome.Answered, next.Outcome);
        Assert.Equal(0x2F, next.Frame[1]);
        Assert.True(engine.Statistics.SymbolsDiscarded >= AnswerTo(0x1F).Length,
            $"only {engine.Statistics.SymbolsDiscarded} discarded symbols were counted");
    }

    /// <summary>
    /// A machine reporting real-time events answers a long poll with a queued event rather than
    /// with the poll's own reply, and the event must survive that. A host reading the second byte
    /// as an echoed command cannot see one at all: the message is counted as an answer to some
    /// earlier poll, discarded, and the long poll reported silent — so the event is lost, not
    /// misreported, which is the one failure this project exists to refuse.
    /// </summary>
    /// <remarks>
    /// Staged the way the one-behind tests stage lateness: the line hands back one prepared
    /// message with a silence after it, so what this proves is the order the bytes arrive in and
    /// not any thread being scheduled promptly. The poll is deliberately not a success — the
    /// caller never got the reply it asked for — and deliberately not retried, because repeating
    /// the same poll is an implied NACK and would only fetch the same event again.
    /// </remarks>
    [Fact]
    public void An_event_answering_a_long_poll_is_kept_and_the_poll_is_not_a_success()
    {
        using var bus = new LoopbackBus();
        var line = new ScriptedLine(bus.Host, 0x1F, EventInsteadOfReply(0x7E, [0x01, 0x00]));

        var reported = new List<ExceptionReport>();
        using var engine = new PollEngine(line, SpacedOutOptions());
        engine.ExceptionReported += reported.Add;
        engine.Start();

        LongPollResult result = engine.Execute(0x1F, [], LongEnoughToBeReached);

        Assert.Equal(LongPollOutcome.AnsweredWithEvent, result.Outcome);
        Assert.False(result.Succeeded);
        Assert.Contains("drain", result.Detail, StringComparison.OrdinalIgnoreCase);

        ExceptionReport kept = Assert.Single(reported);
        Assert.Equal(0x7E, kept.Code);
        Assert.Equal<byte[]>([0x01, 0x00], kept.Data);
        Assert.True(kept.IsRealTimeEvent);
        Assert.Equal(Address, kept.Address);
    }

    /// <summary>
    /// The sequenced mode exists because what is on the line between two messages is not
    /// incidental - it is the protocol. A machine learns the host heard its last reply from the
    /// next poll it sees, so a host running a round on a timer and prefixing a broadcast to every
    /// message cannot present the sequence an implied-acknowledgement case describes: section 3.19
    /// makes that broadcast an acknowledgement in its own right.
    /// </summary>
    [Fact]
    public void In_a_sequence_the_line_carries_only_what_was_named()
    {
        using var bus = new LoopbackBus();
        using var machine = new ScriptedMachine(bus.Egm, Address);
        machine.Replies[0x1F] = [0x11, 0x22];
        machine.Start();

        using var engine = new PollEngine(bus.Host, FastOptions());
        engine.BeginSequence();
        engine.Start();

        // Long enough that a host polling on a timer would have sent a dozen of each.
        Thread.Sleep(300);
        Assert.Equal(0, engine.Statistics.GeneralPolls);
        Assert.Equal(0, engine.Statistics.SyncPolls);
        Assert.Equal(0, engine.Statistics.LongPolls);

        Assert.Equal(GeneralPollOutcome.NoActivity, engine.PollGenerally().Outcome);
        Assert.Equal(LongPollOutcome.Answered, engine.Execute(0x1F).Outcome);

        PollStatistics stats = engine.Statistics;
        Assert.Equal(1, stats.GeneralPolls);
        Assert.Equal(1, stats.LongPolls);

        // The one that matters: no synchronisation poll went out on its own, ahead of the long
        // poll or anywhere else.
        Assert.Equal(0, stats.SyncPolls);
        Assert.Equal([0x1F], machine.CommandsSeen);
    }

    /// <summary>
    /// A general poll a case names draws one exception and says which, in the order the machine
    /// queued them. Watching the exception stream instead would say the same codes arrived and not
    /// which poll drew each, which is exactly what these cases are about.
    /// </summary>
    [Fact]
    public void A_named_general_poll_says_what_that_one_poll_drew()
    {
        using var bus = new LoopbackBus();
        using var machine = new ScriptedMachine(bus.Egm, Address);
        machine.Exceptions.Enqueue(0x11);
        machine.Exceptions.Enqueue(0x12);
        machine.Start();

        using var engine = new PollEngine(bus.Host, FastOptions());
        engine.BeginSequence();
        engine.Start();

        GeneralPollResult first = engine.PollGenerally();
        GeneralPollResult second = engine.PollGenerally();
        GeneralPollResult third = engine.PollGenerally();

        Assert.Equal(GeneralPollOutcome.Exception, first.Outcome);
        Assert.Equal(0x11, first.Code);
        Assert.Equal(GeneralPollOutcome.Exception, second.Outcome);
        Assert.Equal(0x12, second.Code);

        // Not a silence: the machine answered and said it has nothing, which is a statement.
        Assert.Equal(GeneralPollOutcome.NoActivity, third.Outcome);
        Assert.Equal(Address, third.Address);
    }

    /// <summary>
    /// The broadcast to address 00 is the message section 3.19 turns on, so a case has to be able
    /// to place one itself. No machine answers it, and one that did would be a finding - so the
    /// line is listened to rather than assumed quiet. Outside a sequence the engine owns this
    /// message, and a second one placed by hand is refused rather than silently doubled.
    /// </summary>
    [Fact]
    public void A_broadcast_is_placed_by_hand_only_inside_a_sequence_and_no_machine_answers_it()
    {
        using var bus = new LoopbackBus();
        using var machine = new ScriptedMachine(bus.Egm, Address);
        machine.Start();

        using var engine = new PollEngine(bus.Host, FastOptions());
        engine.Start();

        GeneralPollResult refused = engine.Synchronise();
        Assert.Equal(GeneralPollOutcome.NotSent, refused.Outcome);
        Assert.Contains("sequence", refused.Detail, StringComparison.OrdinalIgnoreCase);

        engine.BeginSequence();
        GeneralPollResult broadcast = engine.Synchronise();

        Assert.Equal(GeneralPollOutcome.Broadcast, broadcast.Outcome);
        Assert.False(broadcast.Answered);
        Assert.True(engine.Statistics.SyncPolls >= 1);
    }

    /// <summary>
    /// Bytes a machine left on the line during a silence - a chirp, a late answer - are not an
    /// answer to the broadcast a case places next. Without draining first, the host read them as
    /// a machine answering address 00 and reported a finding the machine never made (3.23).
    /// </summary>
    [Fact]
    public void Bytes_left_on_the_line_before_a_broadcast_are_not_read_as_its_answer()
    {
        using var bus = new LoopbackBus();
        using var engine = new PollEngine(bus.Host, FastOptions());
        engine.Start();
        engine.BeginSequence();

        PutOnTheLine(bus, [0x01, 0x01, 0x01]);
        Thread.Sleep(50);

        GeneralPollResult broadcast = engine.Synchronise();

        Assert.Equal(GeneralPollOutcome.Broadcast, broadcast.Outcome);
        Assert.True(engine.Statistics.SymbolsDiscarded >= 3,
            $"only {engine.Statistics.SymbolsDiscarded} discarded symbols were counted");
    }

    /// <summary>
    /// Beginning a sequence while the round is mid-cycle has to wait for that cycle to finish.
    /// Raising a flag and returning left the cycle's general poll still to go out, and it drew
    /// whatever the case did next - the door a case opened right after asking for a sequence was
    /// answered to the round, and the case's own first poll then found the wrong exception. That
    /// was the red 4.6 on a 20 ms poll. Here the cycle is held on the line deliberately, so the
    /// race is not left to the scheduler.
    /// </summary>
    [Fact]
    public async Task Beginning_a_sequence_waits_for_the_cycle_already_on_the_line()
    {
        CancellationToken cancel = TestContext.Current.CancellationToken;
        using var bus = new LoopbackBus();
        using var machine = new ScriptedMachine(bus.Egm, Address);
        machine.Start();

        var line = new HeldSyncLine(bus.Host);
        using var engine = new PollEngine(line, FastOptions());
        engine.Start();

        Assert.True(line.Held.Wait(TimeSpan.FromSeconds(3), cancel), "no cycle reached the line");

        Task begin = Task.Run(engine.BeginSequence, cancel);
        Task first = await Task.WhenAny(begin, Task.Delay(150, cancel));
        Assert.True(first != begin, "the sequence began while a cycle was still on the line");

        line.Release();
        await begin.WaitAsync(TimeSpan.FromSeconds(3), cancel);

        // Queued only now, after the sequence began: the case's own poll draws it, not the round.
        int before = machine.Snapshot().General;
        machine.Exceptions.Enqueue(0x11);

        GeneralPollResult drawn = engine.PollGenerally();
        Assert.Equal(GeneralPollOutcome.Exception, drawn.Outcome);
        Assert.Equal(0x11, drawn.Code);
        Assert.Equal(before + 1, machine.Snapshot().General);
    }

    /// <summary>
    /// The wait for the cycle on the line has a ceiling, and running into it used to be ignored:
    /// the sequence began with the round's poll still on the line, and nothing said so. That poll
    /// can draw the exception the case is about to send for, so the engine has to report that it
    /// gave up waiting, and the case has to hear it. Here the cycle is held well past the ceiling.
    /// </summary>
    [Fact]
    public async Task A_sequence_that_outwaits_its_ceiling_says_the_cycle_is_still_on_the_line()
    {
        CancellationToken cancel = TestContext.Current.CancellationToken;
        using var bus = new LoopbackBus();
        using var machine = new ScriptedMachine(bus.Egm, Address);
        machine.Start();

        var line = new HeldSyncLine(bus.Host);
        using var engine = new PollEngine(line, FastOptions() with
        {
            ResponseTimeout = TimeSpan.FromMilliseconds(100),
        });
        engine.Start();

        Assert.True(line.Held.Wait(TimeSpan.FromSeconds(3), cancel), "no cycle reached the line");

        bool clear = await Task.Run(engine.BeginSequence, cancel);
        line.Release();

        Assert.False(clear);
        Assert.True(engine.IsSequenced);
    }

    /// <summary>
    /// A port that takes no data used to time out inside the poll thread, and the exception ended
    /// the whole process: a serial port with nothing behind it closed sasctl with a stack trace.
    /// The link is now marked down, polling stops, and the reason is kept for whoever asks next.
    /// A long poll asked for afterwards is refused at once with that reason, rather than after the
    /// engine's full wait with a reason that blames the engine.
    /// </summary>
    [Fact]
    public void A_link_that_stops_taking_messages_stops_polling_and_says_why()
    {
        using var bus = new LoopbackBus();
        using var machine = new ScriptedMachine(bus.Egm, Address);
        machine.Start();

        using var engine = new PollEngine(new RefusingLine(bus.Host), FastOptions());
        engine.Start();

        Assert.True(WaitUntil(() => engine.LinkFault is not null), "the failure was never recorded");
        Assert.Equal(LinkState.Down, engine.State);
        Assert.Contains(bus.Host.Description, engine.LinkFault);
        Assert.Contains("The write timed out.", engine.LinkFault);

        var watch = Stopwatch.StartNew();
        LongPollResult refused = engine.Execute(0x1F);
        watch.Stop();

        Assert.Equal(LongPollOutcome.NotSent, refused.Outcome);
        Assert.Equal(engine.LinkFault, refused.Detail);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"refused after {watch.Elapsed}");
        Assert.Equal(GeneralPollOutcome.NotSent, engine.PollGenerally().Outcome);
    }

    /// <summary>
    /// The caller already waiting when the link fails is the one who most needs the reason: its
    /// message is the one that did not go out. In a sequence nothing else is on the line, so the
    /// long poll itself is the write that fails.
    /// </summary>
    [Fact]
    public void A_long_poll_whose_write_fails_is_answered_with_the_reason()
    {
        using var bus = new LoopbackBus();
        using var machine = new ScriptedMachine(bus.Egm, Address);
        machine.Start();

        using var engine = new PollEngine(new RefusingLine(bus.Host), FastOptions());
        engine.BeginSequence();
        engine.Start();

        LongPollResult result = engine.Execute(0x1F);

        Assert.Equal(LongPollOutcome.NotSent, result.Outcome);
        Assert.Contains("stopped taking messages", result.Detail);
        Assert.Contains("The write timed out.", result.Detail);
        Assert.Equal(LinkState.Down, engine.State);
    }

    /// <summary>
    /// Handlers run on the poll thread, so one that throws - a log writer on a full disk, say -
    /// used to end the whole process from a thread nobody was watching. Polling now stops
    /// instead, and the reason says what was thrown and where, so a run reports it as a failure
    /// with a cause rather than vanishing.
    /// </summary>
    [Fact]
    public void A_handler_that_throws_on_the_poll_thread_stops_polling_with_the_reason()
    {
        using var bus = new LoopbackBus();
        using var machine = new ScriptedMachine(bus.Egm, Address);
        machine.Start();

        using var engine = new PollEngine(bus.Host, FastOptions());
        engine.Wire += (_, _, _, _, _, _) => throw new IOException("There is not enough space on the disk.");
        engine.Start();

        Assert.True(WaitUntil(() => engine.LinkFault is not null), "the failure was never recorded");
        Assert.Equal(LinkState.Down, engine.State);
        Assert.Contains("unexpected IOException", engine.LinkFault);
        Assert.Contains("There is not enough space on the disk.", engine.LinkFault);

        LongPollResult refused = engine.Execute(0x1F);
        Assert.Equal(LongPollOutcome.NotSent, refused.Outcome);
        Assert.Equal(engine.LinkFault, refused.Detail);
    }

    /// <summary>
    /// The failure is reported through the same handlers, so one of them can fail again on hearing
    /// it - a window that has already closed, for instance. That second failure is added to the
    /// reason rather than being the thing that finally ends the process, and it does not keep a
    /// handler subscribed after it from hearing that the link is down: one that never heard would
    /// go on showing a link that is up.
    /// </summary>
    [Fact]
    public void A_link_state_handler_that_throws_on_hearing_of_the_failure_adds_to_the_reason()
    {
        using var bus = new LoopbackBus();
        using var machine = new ScriptedMachine(bus.Egm, Address);
        machine.Start();

        using var heardDown = new ManualResetEventSlim(false);
        using var engine = new PollEngine(new RefusingLine(bus.Host), FastOptions());
        engine.LinkStateChanged += state =>
        {
            if (state == LinkState.Down)
                throw new InvalidOperationException("The window has already closed.");
        };
        engine.LinkStateChanged += state =>
        {
            if (state == LinkState.Down)
                heardDown.Set();
        };
        engine.Start();

        Assert.True(WaitUntil(() => engine.LinkFault?.Contains("Reporting it then failed") == true),
            $"the second failure was never added: {engine.LinkFault}");
        Assert.Contains("The write timed out.", engine.LinkFault);
        Assert.Contains("The window has already closed.", engine.LinkFault);
        Assert.True(heardDown.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken),
            "the handler after the one that failed never heard the link go down");
    }

    /// <summary>
    /// The mode is given back, so a case can establish communication the ordinary way, drive an
    /// exact sequence, and then let the round resume.
    /// </summary>
    [Fact]
    public void Ending_a_sequence_gives_the_line_back_to_the_timer()
    {
        using var bus = new LoopbackBus();
        using var machine = new ScriptedMachine(bus.Egm, Address);
        machine.Start();

        using var engine = new PollEngine(bus.Host, FastOptions());
        engine.BeginSequence();
        engine.Start();
        Thread.Sleep(200);
        Assert.Equal(0, engine.Statistics.GeneralPolls);

        engine.EndSequence();
        Assert.True(WaitUntil(() => engine.Statistics.GeneralPolls >= 3));
        Assert.True(engine.Statistics.SyncPolls >= 1);
    }

    /// <summary>
    /// A busy response is the one reply to a long poll that echoes no command: the machine's
    /// address and a zero, with no check sequence. Read off the gaming machine library's own
    /// sender rather than reasoned about. Treating it as a message about some other poll would
    /// throw the machine's answer away and report a silence instead.
    /// </summary>
    [Fact]
    public void A_busy_response_is_the_machines_answer_and_not_a_message_about_another_poll()
    {
        using var bus = new LoopbackBus();
        var line = new ScriptedLine(bus.Host, 0x2F, [Address.Value, 0x00]);

        using var engine = new PollEngine(line, SpacedOutOptions());
        engine.Start();

        LongPollResult next = engine.Execute(0x2F, [], LongEnoughToBeReached);

        Assert.Equal(LongPollOutcome.Answered, next.Outcome);
        Assert.Equal([Address.Value, 0x00], next.Frame);
    }

    /// <summary>
    /// The same fault runs the other way. A general poll is answered by a single byte, so an
    /// earlier long poll's reply landing in a general poll's window is not an exception - and
    /// reading its first byte as one invents a machine event that never happened, which is worse
    /// than an unreadable meter because somebody would go looking for the door that opened.
    /// </summary>
    [Fact]
    public void A_late_long_poll_reply_does_not_become_an_exception()
    {
        using var bus = new LoopbackBus();
        var line = new ScriptedLine(
            bus.Host, (byte)(Address.Value | HostMessage.GeneralPollFlag), AnswerTo(0x1F));

        using var engine = new PollEngine(line, FastOptions());
        var reported = new List<byte>();
        engine.ExceptionReported += report =>
        {
            lock (reported)
                reported.Add(report.Code);
        };
        engine.Start();

        Assert.True(WaitUntil(() => engine.Statistics.SymbolsDiscarded >= AnswerTo(0x1F).Length));

        lock (reported)
            Assert.Empty(reported);
    }

    /// <summary>
    /// A machine that answers a long poll late can send that answer and then, with no silence
    /// between, its answer to the general poll that followed. Seen on an IQON-3 on 2026-12-03:
    /// every main-door close delayed a $1C past the host's window, and the door-closed exception
    /// came glued to it. The host discarded the whole read and the $12 with it, so a door that
    /// closed seven times was reported closed once.
    /// </summary>
    /// <remarks>
    /// Staged, not timed: the line hands the late answer and the exception back as one read, which
    /// is exactly what the serial driver delivered on the board.
    /// </remarks>
    [Fact]
    public void An_exception_glued_to_a_late_answer_is_still_reported()
    {
        using var bus = new LoopbackBus();
        byte[] glued = [.. AnswerTo(0x1F), 0x12];
        var line = new ScriptedLine(bus.Host, (byte)(Address.Value | HostMessage.GeneralPollFlag), glued);

        using var engine = new PollEngine(line, FastOptions());
        engine.BeginSequence();
        engine.Start();

        GeneralPollResult drawn = engine.PollGenerally();

        Assert.Equal(GeneralPollOutcome.Exception, drawn.Outcome);
        Assert.Equal(0x12, drawn.Code);
        Assert.True(engine.Statistics.SymbolsDiscarded >= AnswerTo(0x1F).Length,
            $"the late answer was not counted as discarded: {engine.Statistics.SymbolsDiscarded}");
    }

    /// <summary>
    /// The same split in a long poll's window: a late answer to an earlier poll followed at once
    /// by this poll's own answer. The late one is discarded and this one is read.
    /// </summary>
    [Fact]
    public void A_long_poll_answer_glued_to_a_late_answer_is_still_read()
    {
        using var bus = new LoopbackBus();
        byte[] glued = [.. AnswerTo(0x1F), .. AnswerTo(0x2F)];
        var line = new ScriptedLine(bus.Host, 0x2F, glued);

        using var engine = new PollEngine(line, SpacedOutOptions());
        engine.Start();

        LongPollResult next = engine.Execute(0x2F, [], LongEnoughToBeReached);

        Assert.Equal(LongPollOutcome.Answered, next.Outcome);
        Assert.Equal<byte[]>(AnswerTo(0x2F), next.Frame.ToArray());
    }

    /// <summary>
    /// What cannot be split at a known boundary is still discarded whole. A read that starts with
    /// the tail of an answer has no check sequence to mark where it ends, and the byte after it
    /// could be a check byte as easily as an exception, so it is not guessed at.
    /// </summary>
    [Fact]
    public void A_late_tail_with_no_known_end_is_still_discarded()
    {
        using var bus = new LoopbackBus();
        byte[] tail = [.. AnswerTo(0x1F)[3..], 0x12];
        var line = new ScriptedLine(bus.Host, (byte)(Address.Value | HostMessage.GeneralPollFlag), tail);

        using var engine = new PollEngine(line, FastOptions());
        engine.BeginSequence();
        engine.Start();

        GeneralPollResult drawn = engine.PollGenerally();

        Assert.NotEqual(GeneralPollOutcome.Exception, drawn.Outcome);
    }

    /// <summary>
    /// A general poll answered in the real-time event format is longer than one byte and carries a
    /// fixed identifier where a long poll's reply carries its command. This build does not decode
    /// that format, so the honest answer is to name it: discarding it would drop a machine event,
    /// and reading its address byte as an exception code would invent one.
    /// </summary>
    [Fact]
    public void A_general_poll_answered_in_the_real_time_event_format_is_named_rather_than_guessed()
    {
        using var bus = new LoopbackBus();
        byte[] realTimeEvent = [Address.Value, HostMessage.RealTimeEventIdentifier, 0x11, 0x00, 0x00];
        var line = new ScriptedLine(
            bus.Host, (byte)(Address.Value | HostMessage.GeneralPollFlag), realTimeEvent);

        using var engine = new PollEngine(line, FastOptions());
        var reported = new List<byte>();
        engine.ExceptionReported += report =>
        {
            lock (reported)
                reported.Add(report.Code);
        };
        engine.Start();

        Assert.True(WaitUntil(() => engine.WireLog.Snapshot().Any(record =>
            record.Note?.Contains("real-time event", StringComparison.OrdinalIgnoreCase) == true)));

        lock (reported)
            Assert.Empty(reported);
        Assert.Equal(0, engine.Statistics.SymbolsDiscarded);
    }

    /// <summary>
    /// A line that hands back prepared messages, one per read, with a silence after each - which
    /// is how a machine's replies actually reach a host, and what makes an arrival order testable
    /// without staging it on a clock. The messages are queued when a chosen poll is transmitted,
    /// so they land after the line has been resynchronised: the one window draining cannot close.
    /// </summary>
    /// <summary>
    /// Holds the first synchronisation poll on the line until released, which puts a timed cycle
    /// in flight for exactly as long as a test needs one there.
    /// </summary>
    private sealed class HeldSyncLine(ISasTransport inner) : ISasTransport
    {
        private readonly ManualResetEventSlim _released = new(false);
        private int _holds = 1;

        public ManualResetEventSlim Held { get; } = new(false);

        public string Description => inner.Description;

        public TransportCapabilities Capabilities => inner.Capabilities;

        public bool IsConnected => inner.IsConnected;

        public void Release() => _released.Set();

        public void Open() => inner.Open();

        public void Close() => inner.Close();

        public void Write(ReadOnlySpan<SasSymbol> symbols)
        {
            bool sync = symbols.Length == 1 && symbols[0].Wakeup && symbols[0].Data == 0x80;
            if (sync && Interlocked.Exchange(ref _holds, 0) == 1)
            {
                Held.Set();
                _released.Wait(TimeSpan.FromSeconds(5));
            }

            inner.Write(symbols);
        }

        public int Read(Span<SasSymbol> destination, TimeSpan timeout) => inner.Read(destination, timeout);

        public void Dispose()
        {
            _released.Set();
            inner.Dispose();
        }
    }

    /// <summary>
    /// Refuses every write the way a serial port with no device behind it does: the driver takes
    /// nothing, and the write times out.
    /// </summary>
    private sealed class RefusingLine(ISasTransport inner) : ISasTransport
    {
        public string Description => inner.Description;

        public TransportCapabilities Capabilities => inner.Capabilities;

        public bool IsConnected => inner.IsConnected;

        public void Open() => inner.Open();

        public void Close() => inner.Close();

        public void Write(ReadOnlySpan<SasSymbol> symbols) =>
            throw new TimeoutException("The write timed out.");

        public int Read(Span<SasSymbol> destination, TimeSpan timeout) => inner.Read(destination, timeout);

        public void Dispose() => inner.Dispose();
    }

    private sealed class ScriptedLine(ISasTransport inner, byte trigger, params byte[][] messages)
        : ISasTransport
    {
        private readonly Queue<byte[]> _queued = new();
        private bool _silenceNext;

        public string Description => inner.Description;

        public TransportCapabilities Capabilities => inner.Capabilities;

        public bool IsConnected => inner.IsConnected;

        public void Open() => inner.Open();

        public void Close() => inner.Close();

        public void Write(ReadOnlySpan<SasSymbol> symbols)
        {
            bool matches = symbols.Length >= 2
                ? symbols[1].Data == trigger
                : symbols.Length == 1 && symbols[0].Data == trigger;

            inner.Write(symbols);
            if (!matches)
                return;

            lock (_queued)
            {
                foreach (byte[] message in messages)
                    _queued.Enqueue(message);
            }
        }

        public int Read(Span<SasSymbol> destination, TimeSpan timeout)
        {
            byte[] message;
            lock (_queued)
            {
                // Silence is SAS's only frame delimiter, so one has to follow each message or the
                // next one is read as its continuation.
                if (_silenceNext)
                {
                    _silenceNext = false;
                    return 0;
                }

                if (_queued.Count == 0)
                    return inner.Read(destination, timeout);

                message = _queued.Dequeue();
                _silenceNext = true;
            }

            for (int i = 0; i < message.Length; i++)
                destination[i] = SasSymbol.Data8(message[i]);
            return message.Length;
        }

        public void Dispose() => inner.Dispose();
    }

    /// <summary>
    /// What the line is resynchronised of is counted and recorded. A host that swallowed the bytes
    /// quietly would look perfectly healthy while dropping a machine's answers on the floor.
    /// </summary>
    [Fact]
    public void Discarding_a_late_reply_is_counted_and_recorded_rather_than_done_quietly()
    {
        using var bus = new LoopbackBus();
        using var machine = new ScriptedMachine(bus.Egm, Address);
        machine.Silent.Add(0x1F);
        machine.Replies[0x2F] = [0x11, 0x22];
        machine.Start();

        using var engine = new PollEngine(bus.Host, SpacedOutOptions());
        engine.Start();
        Assert.True(WaitUntil(() => engine.State == LinkState.Up, 10000));

        engine.Execute(0x1F, [], LongEnoughToBeReached);
        byte[] late = AnswerTo(0x1F);
        PutOnTheLine(bus, late);
        engine.Execute(0x2F, [], LongEnoughToBeReached);

        Assert.True(engine.Statistics.SymbolsDiscarded >= late.Length,
            $"only {engine.Statistics.SymbolsDiscarded} of {late.Length} late symbols were counted");
        Assert.Contains(engine.WireLog.Snapshot(),
            record => record.Note is not null
                && record.Note.Contains("discard", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// A command whose caller gave up waiting must not have its answer handed to the next caller.
    /// The poll thread can still be in the middle of a transaction when the wait expires, and
    /// without something to tell one transaction from another the reply that finally arrives is
    /// returned to whoever asks next — one command's answer reported under another's name, which
    /// is the same fault as the wire desync one layer up.
    /// </summary>
    [Fact]
    public void An_answer_to_an_abandoned_command_is_not_returned_to_the_next_caller()
    {
        using var bus = new LoopbackBus();
        using var machine = new ScriptedMachine(bus.Egm, Address);
        machine.Silent.Add(0x1F);
        machine.Replies[0x2F] = [0x11, 0x22];
        machine.Start();

        using var engine = new PollEngine(bus.Host, FastOptions() with
        {
            // Long enough that the poll thread is certainly still waiting on $1F when the caller
            // below stops waiting for it.
            ResponseTimeout = TimeSpan.FromSeconds(3),
            LinkDownAfter = TimeSpan.FromSeconds(30),
        });
        engine.Start();
        Assert.True(WaitUntil(() => engine.State == LinkState.Up, 10000));

        LongPollResult abandoned = engine.Execute(0x1F, [], TimeSpan.FromMilliseconds(200));
        Assert.Equal(LongPollOutcome.NotSent, abandoned.Outcome);

        LongPollResult next = engine.Execute(0x2F);

        Assert.Equal(0x2F, next.Command);
    }

    /// <summary>
    /// Polls far enough apart that no general poll falls between two consecutive long polls, so
    /// what the second one reads is decided by the engine rather than by a race with the clock.
    /// </summary>
    private static PollEngineOptions SpacedOutOptions() => FastOptions() with
    {
        PollInterval = TimeSpan.FromSeconds(1),
    };

    /// <summary>
    /// How long the tests below wait for the poll thread to reach their command. Spaced-out polling
    /// and a patient host together make the wait a caller gets by default too tight to rely on —
    /// and how long a caller waits is not what any of these tests is about, so they say.
    /// </summary>
    private static readonly TimeSpan LongEnoughToBeReached = TimeSpan.FromSeconds(10);

    /// <summary>A well-formed answer to <paramref name="command"/>, as a machine would have sent it.</summary>
    private static byte[] AnswerTo(byte command)
    {
        Span<byte> frame = stackalloc byte[HostMessage.MaxSymbols];
        frame[0] = Address.Value;
        frame[1] = command;
        frame[2] = 0x51;
        frame[3] = 0x58;
        return frame[..SasCrc.Append(frame, 4)].ToArray();
    }

    /// <summary>The real-time event format, as a machine sends it in a long poll's window.</summary>
    private static byte[] EventInsteadOfReply(byte code, byte[] carried)
    {
        Span<byte> frame = stackalloc byte[HostMessage.MaxSymbols];
        frame[0] = Address.Value;
        frame[1] = SasEventLayouts.Marker;
        frame[2] = code;
        carried.CopyTo(frame[SasEventLayouts.HeaderLength..]);
        return frame[..SasCrc.Append(frame, SasEventLayouts.HeaderLength + carried.Length)].ToArray();
    }

    /// <summary>Puts bytes on the line from the machine's end, with no poll having asked for them.</summary>
    /// <summary>
    /// Listening to a quiet line reads it on the caller's thread rather than the poll thread, so it
    /// is raised to the poll thread's priority while it listens and put back after. On a busy laptop
    /// a listener left lower than the software machine was starved for seconds, the machine's chirps
    /// piled up unread, and five of them were then read as one message.
    /// </summary>
    [Fact]
    public void Listening_runs_at_the_poll_priority_and_then_gives_the_callers_back()
    {
        using var bus = new LoopbackBus();
        using var engine = new PollEngine(bus.Host, FastOptions());
        engine.BeginSequence();
        engine.Start();

        ThreadPriority during = ThreadPriority.Lowest;
        ThreadPriority after = ThreadPriority.Lowest;
        var listener = new Thread(() =>
        {
            PutOnTheLine(bus, [0x01]);
            engine.Listen(TimeSpan.FromSeconds(5), heard =>
            {
                during = Thread.CurrentThread.Priority;
                return true;
            });
            after = Thread.CurrentThread.Priority;
        })
        { Priority = ThreadPriority.BelowNormal };

        listener.Start();
        Assert.True(listener.Join(TimeSpan.FromSeconds(10)));

        Assert.Equal(PollEngine.PollPriority, during);
        Assert.Equal(ThreadPriority.BelowNormal, after);
    }

    private static void PutOnTheLine(LoopbackBus bus, byte[] frame)
    {
        SasSymbol[] symbols = frame.Select(SasSymbol.Data8).ToArray();
        bus.Egm.Write(symbols);
    }

    [Fact]
    public void An_engine_refuses_a_link_that_cannot_carry_the_wakeup_bit()
    {
        using var transport = new EightBitTransport();

        TransportRefusedException refusal = Assert.Throws<TransportRefusedException>(
            () => new PollEngine(transport, FastOptions()));

        Assert.Contains("wakeup", refusal.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A link that has lost the ninth bit — the failure mode the design refuses.</summary>
    private sealed class EightBitTransport : ISasTransport
    {
        public string Description => "eight-bit stand-in";

        public TransportCapabilities Capabilities { get; } = new(
            TransportKind.Serial,
            CarriesWakeupBit: false,
            TransportFidelity.Unverified,
            "Eight data bits only.");

        public bool IsConnected => true;

        public void Open()
        {
        }

        public void Close()
        {
        }

        public void Write(ReadOnlySpan<SasSymbol> symbols)
        {
        }

        public int Read(Span<SasSymbol> destination, TimeSpan timeout) => 0;

        public void Dispose()
        {
        }
    }
}
