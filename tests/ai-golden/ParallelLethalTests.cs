using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using SabberStoneCore.Enums;
using static ReplyTests;

public static class ParallelLethalTests
{
    private static ParallelLethalSearch Run(FairBotState state, int cap, Action<int> before = null)
    {
        int charged = 0;
        var job = new ParallelLethalSearch(state, cap, () => charged++, before);
        var watch = Stopwatch.StartNew();
        while (!job.IsDone)
        {
            job.Poll(); Thread.Yield();
            if (watch.ElapsedMilliseconds > 30000) { job.Stop(); throw new Exception("parallel test exceeded deadline"); }
        }
        Check(job.Nodes == charged && job.Nodes == job.Result.Nodes && job.Nodes <= cap, "aggregate node cap/charge");
        return job;
    }
    private static string Signature(LethalResult result) => result.Outcome + "/" + string.Join(";", result.Line);

    public static void TestPartitionsAndSampledReplay()
    {
        foreach (string kind in new[] { "fissure", "torch", "warptooth", "volcano", "near", "random" })
        {
            var game = LethalTests.Fixture(kind); var before = game.SaveSnapshot();
            var state = LethalTests.View(game); var job = Run(state, 4000);
            if (kind == "near") Check(job.Result.Outcome == LethalOutcome.None, "complete no-lethal partitions must return None");
            else if (kind == "random") Check(job.Result.Outcome != LethalOutcome.Found, "random candidate bypassed four-seed replay");
            else
            {
                Check(job.Result.Outcome == LethalOutcome.Found, "partition missed " + kind);
                for (int sample = 0; sample <= 4; sample++)
                {
                    var replay = sample == 0 ? state.ForkForSearch(null) : state.WithArtificialSeed(sample);
                    foreach (var action in job.Result.Line)
                    { Check(replay.Actions.Contains(action), "sampled replay illegal action"); replay = replay.Apply(action); }
                    Check(replay.Facts.Own.PlayState == PlayState.WON, "sampled replay did not win");
                }
            }
            Check(before.SequenceEqual(game.SaveSnapshot()), "parallel search mutated authority");
        }
        foreach (int cap in new[] { 0, 1, 2 })
            Check(Run(LethalTests.View(LethalTests.Fixture("torch")), cap).Result.Outcome == LethalOutcome.Incomplete,
                "allocated cap exhaustion reported None/partial lethal");
    }

    public static void TestHiddenStateIndependentRootsAndCompletionOrder()
    {
        foreach (int seat in new[] { 1, 2 })
        {
            var game = LethalTests.Fixture("volcano", seat);
            var view = LethalTests.View(game); var hidden = LethalTests.View(LethalTests.HiddenVariant(game));
            string expected = Signature(Run(view, 4000).Result);
            foreach (int slow in new[] { 0, 1 })
            {
                Check(Signature(Run(view, 4000, i => { if (i == slow) Thread.Sleep(20); }).Result) == expected,
                    "worker completion order changed accepted line");
                Check(Signature(Run(hidden, 4000, i => { if (i == slow) Thread.Sleep(20); }).Result) == expected,
                    "private identity/order/RNG changed lethal");
            }
            var twin = view.ForkForSearch(null); var snapshot = GoldenPublicKey.For(twin);
            var changed = view.ForkForSearch(null); changed.Apply(changed.Actions.First()); changed.WithArtificialSeed(3);
            Check(snapshot == GoldenPublicKey.For(twin), "workers shared game/options");
            var random = typeof(SabberStoneCore.Model.Game).GetProperty("Random", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Check(!ReferenceEquals(random.GetValue(twin.FingerprintGame), random.GetValue(changed.FingerprintGame)), "workers shared RNG");
        }
    }

    public static void TestStopRetainsVerifiedLethalWithoutOwnerPoll()
    {
        var state = LethalTests.View(LethalTests.Fixture("fissure"));
        var job = new ParallelLethalSearch(state, 4000);
        job.Poll();
        // Deliberately skip the owner's next Poll, as when the runner cuts its clock first.
        var tasks = (System.Threading.Tasks.Task[])typeof(ParallelLethalSearch)
            .GetField("running", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue(job);
        Check(System.Threading.Tasks.Task.WaitAll(tasks, 5000), "controlled workers did not complete");
        Check(job.Result.Outcome == LethalOutcome.Incomplete, "fixture accidentally polled worker results");
        job.Stop();
        Check(job.Result.Outcome == LethalOutcome.Found, "cutoff discarded completed four-seed lethal");
        for (int sample = 1; sample <= 4; sample++)
        {
            var replay = state.WithArtificialSeed(sample);
            foreach (var action in job.Result.Line) replay = replay.Apply(action);
            Check(replay.Facts.Own.PlayState == PlayState.WON, "cutoff promoted an unverified candidate");
        }
    }

    public static void TestSharedDeadlineIsIncompleteWithoutFurtherPump()
    {
        var job = new ParallelLethalSearch(LethalTests.View(LethalTests.Fixture("near")), 4000);
        job.LimitMilliseconds(0); job.Poll(); Thread.Sleep(20);
        while (!job.IsDone) { job.Poll(); Thread.Yield(); }
        Check(job.Nodes == 0 && job.Result.Outcome == LethalOutcome.Incomplete,
            "expired shared deadline did work or reported None");
    }

    public static void TestDeadlineCannotBeExtended()
    {
        var job = new ParallelLethalSearch(LethalTests.View(LethalTests.Fixture("near")), 4000);
        job.LimitMilliseconds(0);
        job.LimitMilliseconds(100000);
        while (!job.IsDone) { job.Poll(); Thread.Yield(); }
        Check(job.Nodes == 0 && job.Result.Outcome == LethalOutcome.Incomplete,
            "later deadline update revived expired search");
    }

    public static void TestDeadlineJoinsAndChargesAtomicExpansionWithoutVerifyingPartialWin()
    {
        var game = Fixture(); game.Player1.Hero.HeroPower.IsExhausted = true;
        using (var entered = new CountdownEvent(2))
        using (var release = new ManualResetEventSlim())
        {
            int calls = 0, charged = 0;
            var definition = SabberStoneCore.Model.Cards.FromId("CS2_029").Clone();
            definition.Power = new SabberStoneCore.Enchants.Power {
                PowerTask = new SabberStoneCore.Tasks.SimpleTasks.CustomTask((g, controller, source, target, stack) => {
                    Interlocked.Increment(ref calls); entered.Signal();
                    if (!release.Wait(5000)) throw new Exception("controlled atomic expansion not released");
                    controller.Opponent.Hero.Damage = 30;
                }) };
            var card = SabberStoneCore.Model.Entities.Entity.FromCard(game.Player1, definition, zone: game.Player1.HandZone); card.Cost = 0;
            var authority = GoldenPublicKey.For(View(game));
            var job = new ParallelLethalSearch(View(game), 4000, () => charged++);
            job.Poll();
            Check(entered.Wait(5000), "both isolated workers did not enter controlled engine action");
            job.LimitMilliseconds(0);
            var unblock = System.Threading.Tasks.Task.Run(() => { Thread.Sleep(40); release.Set(); });
            var watch = Stopwatch.StartNew(); job.Stop(); watch.Stop(); unblock.Wait();
            Check(watch.ElapsedMilliseconds >= 20 && calls == 2, "stop did not join exactly the two in-flight actions");
            Check(job.Nodes == charged && charged == 4, "atomic nodes were omitted or extra verification started: " + charged);
            Check(job.IsDone && job.Result.Outcome == LethalOutcome.Incomplete,
                "deadline promoted a win without all four sampled replays");
            Check(authority == GoldenPublicKey.For(View(game)), "deadline join mutated authoritative game");
            int stopped = job.Nodes; Thread.Sleep(20); job.Poll();
            Check(job.Nodes == stopped && calls == 2, "deadline left an orphan worker");
        }
    }

    public static void TestCancellationAndIsolatedFailure()
    {
        var state = LethalTests.View(LethalTests.Fixture("near"));
        var entered = new ManualResetEventSlim(); var release = new ManualResetEventSlim();
        var job = new ParallelLethalSearch(state, 4000, beforeWorker: i => { entered.Set(); release.Wait(); });
        job.Poll(); Check(entered.Wait(5000), "workers not started"); release.Set(); job.Stop();
        int stopped = job.Nodes; Thread.Sleep(20); job.Poll();
        Check(job.IsDone && job.Result.Outcome == LethalOutcome.Incomplete && job.Nodes == stopped,
            "cancelled workers retained work or claimed None");
        int owner = Thread.CurrentThread.ManagedThreadId, reports = 0;
        state.FaultReporter = line => { Check(Thread.CurrentThread.ManagedThreadId == owner, "off-thread host logger"); reports++; };
        var failed = Run(state, 4000, i => { if (i == 0) throw new InvalidOperationException("isolated-worker"); });
        Check(failed.Result.Outcome == LethalOutcome.Incomplete && reports == 1, "isolated failure escaped or claimed complete no-lethal");
    }

    public static void TestDecisionCanStopWithMinimumAnswerWhileParallelRuns()
    {
        Check(!GoldenPilot.ParallelLethalEnabled, "parallel candidate enabled without native acceptance");
        try
        {
            GoldenPilot.ParallelLethalEnabled = true;
            var game = Fixture(); SabberStoneCore.Model.Entities.Entity.FromCard(game.Player1,
                SabberStoneCore.Model.Cards.FromId("CS2_182"), zone: game.Player1.HandZone).Cost = 0;
            var view = View(game); var profile = NpcCatalog.All[0]; var pilot = new GoldenPilot(profile);
            var job = pilot.Job(view, new GoldenContext(game.Turn, 1, 71, profile));
            while (job.Preparing) job.StepNode();
            var decision = job.StopSearch(SearchStop.Clock);
            Check(decision.Action.Type == SabberStoneCore.Tasks.PlayerTasks.PlayerTaskType.PLAY_CARD
                && decision.FallbackReason == null && job.LethalResult == "incomplete", "parallel clock cut discarded usable answer");
            Check(pilot.RemainingNodes < profile.Budget.TurnNodes && pilot.RemainingLethalNodes == profile.Budget.TurnLethalNodes,
                "minimum answer not charged, or idle workers charged fictitious nodes");
        }
        finally { GoldenPilot.ParallelLethalEnabled = false; }
    }

    public static void TestPollIsNonBlockingOnPartition0EarlyWin()
    {
        var game = LethalTests.Fixture("fissure");
        var state = LethalTests.View(game);
        using (var p1Entered = new ManualResetEventSlim())
        using (var p1Release = new ManualResetEventSlim())
        {
            var job = new ParallelLethalSearch(state, 4000, beforeWorker: i => {
                if (i == 1) { p1Entered.Set(); p1Release.Wait(5000); }
            });
            job.Poll();
            Check(p1Entered.Wait(5000), "partition 1 did not enter gate");
            var tasks = (System.Threading.Tasks.Task[])typeof(ParallelLethalSearch)
                .GetField("running", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue(job);
            var workers = (LethalJob[])typeof(ParallelLethalSearch)
                .GetField("workers", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue(job);
            var wait = Stopwatch.StartNew();
            while ((!tasks[0].IsCompleted || workers[0].Result.Outcome != LethalOutcome.Found) && wait.ElapsedMilliseconds < 5000)
                Thread.Sleep(5);
            Check(tasks[0].IsCompleted && workers[0].Result.Outcome == LethalOutcome.Found && !tasks[1].IsCompleted,
                "expected partition 0 lethal while partition 1 is still gated");
            var pollTimer = Stopwatch.StartNew();
            job.Poll();
            pollTimer.Stop();
            Check(!job.IsDone && pollTimer.ElapsedMilliseconds < 500,
                "Poll blocked on partition 1 after partition 0 early win (" + pollTimer.ElapsedMilliseconds + " ms)");
            p1Release.Set();
            wait.Restart();
            while (!job.IsDone && wait.ElapsedMilliseconds < 5000) { job.Poll(); Thread.Yield(); }
            Check(job.IsDone && job.Result.Outcome == LethalOutcome.Found && job.Nodes == job.Result.Nodes,
                "non-blocking Poll did not complete with Found after partition 1 exited");
        }
    }

    public static void TestExtendMillisecondsResumesExitedPartitions()
    {
        var game = LethalTests.Fixture("volcano");
        var state = LethalTests.View(game);
        string expected = Signature(Run(state, 4000).Result);
        int initCalls = 0;
        var job = new ParallelLethalSearch(state, 4000, beforeWorker: i => Interlocked.Increment(ref initCalls));
        // Deadline already expired: both partitions exit immediately, leaving !PartitionsActive && !IsDone.
        job.LimitMilliseconds(0);
        job.Poll();
        var wait = Stopwatch.StartNew();
        while (job.PartitionsActive && wait.ElapsedMilliseconds < 5000) Thread.Sleep(1);
        Check(!job.PartitionsActive && job.LastPartitionFinishedTimestamp >= 0,
            "exited partitions did not clear PartitionsActive or record LastPartitionFinishedTimestamp");
        int nodesBeforeExtend = job.Nodes;
        // Poll until completed incomplete (activePartitions decrements inside finally before Task.IsCompleted flips).
        wait.Restart();
        while (!job.IsDone && wait.ElapsedMilliseconds < 5000) { job.Poll(); Thread.Yield(); }
        Check(job.IsDone && job.Result.Outcome == LethalOutcome.Incomplete,
            "expected incomplete finish when Poll runs after expired deadline without extension");

        // Now test extension BEFORE Poll finalizes: restart unfinished partitions preserving state, node count, and initial-only callback.
        initCalls = 0;
        var extendable = new ParallelLethalSearch(state, 4000, beforeWorker: i => Interlocked.Increment(ref initCalls));
        extendable.LimitMilliseconds(0);
        extendable.Poll();
        wait.Restart();
        while (extendable.PartitionsActive && wait.ElapsedMilliseconds < 5000) Thread.Sleep(1);
        Check(!extendable.PartitionsActive && !extendable.IsDone && initCalls == 2,
            "expected both partitions exited incomplete after initial wave");
        int nodesAtPause = extendable.Nodes;
        extendable.ExtendMilliseconds(5000);
        wait.Restart();
        while (!extendable.IsDone && wait.ElapsedMilliseconds < 10000) { extendable.Poll(); Thread.Yield(); }
        Check(extendable.IsDone && Signature(extendable.Result) == expected,
            "ExtendMilliseconds did not resume exited partitions to exact unsplit outcome: " + Signature(extendable.Result) + " vs " + expected);
        Check(extendable.Nodes >= nodesAtPause && extendable.Nodes > 0 && initCalls == 2,
            "ExtendMilliseconds lost node accounting or re-ran beforeWorker: nodes=" + extendable.Nodes + " initCalls=" + initCalls);
        Check(!extendable.PartitionsActive, "PartitionsActive remained true after completion");

        // HoldExpiredForExtension = true: Poll() after expired deadline preserves unfinished partitions until ExtendMilliseconds or Stop.
        var held = new ParallelLethalSearch(state, 4000) { HoldExpiredForExtension = true };
        held.LimitMilliseconds(0);
        held.Poll();
        wait.Restart();
        while (held.PartitionsActive && wait.ElapsedMilliseconds < 5000) Thread.Sleep(1);
        for (int i = 0; i < 5; i++) { held.Poll(); Thread.Yield(); }
        Check(!held.IsDone && held.Result.Outcome == LethalOutcome.Incomplete,
            "HoldExpiredForExtension finalized unfinished partitions before runner granted/rejected extension");
        held.ExtendMilliseconds(5000);
        wait.Restart();
        while (!held.IsDone && wait.ElapsedMilliseconds < 10000) { held.Poll(); Thread.Yield(); }
        Check(held.IsDone && Signature(held.Result) == expected,
            "held expired search did not resume to exact unsplit outcome: " + Signature(held.Result) + " vs " + expected);

        var heldStopped = new ParallelLethalSearch(state, 4000) { HoldExpiredForExtension = true };
        heldStopped.LimitMilliseconds(0);
        heldStopped.Poll();
        wait.Restart();
        while (heldStopped.PartitionsActive && wait.ElapsedMilliseconds < 5000) Thread.Sleep(1);
        heldStopped.Stop();
        Check(heldStopped.IsDone && heldStopped.Result.Outcome == LethalOutcome.Incomplete,
            "Stop() did not finalize held expired search as Incomplete");

        // Completed node-exhausted partitions (all worker.IsDone == true) must NOT be held even with HoldExpiredForExtension = true.
        var exhausted = new ParallelLethalSearch(state, 1) { HoldExpiredForExtension = true };
        exhausted.Poll();
        wait.Restart();
        while (!exhausted.IsDone && wait.ElapsedMilliseconds < 5000) { exhausted.Poll(); Thread.Yield(); }
        Check(exhausted.IsDone && exhausted.Result.Outcome == LethalOutcome.Incomplete,
            "HoldExpiredForExtension erroneously held completed node-exhausted partitions");
    }
}
