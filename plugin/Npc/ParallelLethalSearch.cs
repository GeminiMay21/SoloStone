using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

// Two isolated first-action partitions. Fixed caps and ordered reduction make scheduling order irrelevant.
// shortcut: caps are not donated between partitions; redistribute only with a deterministic shared scheduler.
internal sealed class ParallelLethalSearch
{
    private readonly object runLock = new object();
    private readonly LethalJob[] workers = new LethalJob[2];
    private readonly List<string>[] faults = { new List<string>(), new List<string>() };
    private readonly FairBotState state;
    private readonly Action charge;
    private readonly Action<int> beforeWorker;
    private Task[] running;
    private int cancelled, nodes, charged, activePartitions;
    private long deadline = long.MaxValue;
    private long lastPartitionFinishedTicks = -1;
    internal bool PartitionsActive => Volatile.Read(ref activePartitions) > 0;
    internal long LastPartitionFinishedTimestamp => Interlocked.Read(ref lastPartitionFinishedTicks);
    internal bool HoldExpiredForExtension { get; set; }
    internal void LimitMilliseconds(double milliseconds)
    {
        long limit = Stopwatch.GetTimestamp() + (long)(Math.Max(0, milliseconds) * Stopwatch.Frequency / 1000);
        long previous;
        do { previous = Interlocked.Read(ref deadline); if (limit >= previous) return; }
        while (Interlocked.CompareExchange(ref deadline, limit, previous) != previous);
    }
    // Pool-authorized continuation: extends an unfinished search's deadline and restarts exited unfinished partitions
    // without touching LimitMilliseconds' tighten-only rule.
    internal void ExtendMilliseconds(double milliseconds)
    {
        if (IsDone || Volatile.Read(ref cancelled) != 0) return;
        long limit = Stopwatch.GetTimestamp() + (long)(Math.Max(0, milliseconds) * Stopwatch.Frequency / 1000);
        long previous;
        do { previous = Interlocked.Read(ref deadline); if (limit <= previous) break; }
        while (Interlocked.CompareExchange(ref deadline, limit, previous) != previous);
        lock (runLock) ResumeUnfinishedLocked();
    }
    internal int Nodes => Volatile.Read(ref nodes);
    internal int Deepest => workers.Max(worker => worker.Deepest);
    internal bool IsDone { get; private set; }
    internal LethalResult Result { get; private set; }

    internal ParallelLethalSearch(FairBotState state, int cap, Action charge = null, Action<int> beforeWorker = null)
    {
        if (state == null) throw new ArgumentNullException(nameof(state));
        if (cap < 0) throw new ArgumentOutOfRangeException(nameof(cap));
        this.state = state;
        this.charge = charge; this.beforeWorker = beforeWorker;
        var actions = LethalJob.OrderedActions(state);
        for (int i = 0; i < workers.Length; i++)
        {
            int partition = i;
            var copy = state.ForkForSearch(line => faults[partition].Add(line));
            workers[i] = new LethalJob(copy, cap / 2 + (i < cap % 2 ? 1 : 0),
                () => Interlocked.Increment(ref nodes), actions.Where((a, index) => index % 2 == partition).ToArray());
        }
        Result = new LethalResult(LethalOutcome.Incomplete, null, 0);
        IsDone = cap == 0;
    }

    private Task StartPartition(int index, bool initial)
    {
        var worker = workers[index];
        Interlocked.Increment(ref activePartitions);
        return Task.Run(() => {
            try
            {
                if (initial) beforeWorker?.Invoke(index);
                while (!worker.IsDone && Volatile.Read(ref cancelled) == 0 && Stopwatch.GetTimestamp() < Interlocked.Read(ref deadline)) worker.StepNode();
            }
            catch (Exception error) when (!(error is OutOfMemoryException))
            {
                faults[index].Add("lethal-worker-fault=" + error.GetType().Name);
                Interlocked.Exchange(ref cancelled, 1);
            }
            finally
            {
                long finishedAt = Stopwatch.GetTimestamp();
                long prev;
                do { prev = Interlocked.Read(ref lastPartitionFinishedTicks); if (finishedAt <= prev) break; }
                while (Interlocked.CompareExchange(ref lastPartitionFinishedTicks, finishedAt, prev) != prev);
                Interlocked.Decrement(ref activePartitions);
            }
        });
    }

    private bool ResumeUnfinishedLocked()
    {
        if (IsDone || running == null || Volatile.Read(ref cancelled) != 0) return false;
        if (running[0].IsCompleted && workers[0].Result.Outcome == LethalOutcome.Found) return false;
        if (Stopwatch.GetTimestamp() >= Interlocked.Read(ref deadline)) return false;
        bool restarted = false;
        for (int i = 0; i < workers.Length; i++)
        {
            if (running[i].IsCompleted && !workers[i].IsDone)
            {
                running[i] = StartPartition(i, initial: false);
                restarted = true;
            }
        }
        return restarted;
    }

    // Pump only on the owner thread. Worker callbacks never touch pilot budgets, logs, recorder or Unity.
    internal void Poll()
    {
        if (IsDone) return;
        Task[] tasks;
        lock (runLock)
        {
            if (running == null)
            {
                running = new Task[workers.Length];
                for (int i = 0; i < workers.Length; i++) running[i] = StartPartition(i, initial: true);
                return;
            }
            tasks = (Task[])running.Clone();
        }
        // Partition 1 may finish first, but cannot overtake an earlier first-action partition.
        // Once partition 0 finds an acceptable sampled line, remaining work is cancelled at its next node.
        if (tasks[0].IsCompleted && workers[0].Result.Outcome == LethalOutcome.Found)
        {
            Interlocked.Exchange(ref cancelled, 1);
            if (!tasks.All(task => task.IsCompleted)) return;
            lock (runLock)
            {
                if (IsDone) return;
                Task.WaitAll(tasks); Collect();
                Finish(LethalOutcome.Found, workers[0].Result.Line);
            }
            return;
        }
        lock (runLock)
        {
            if (IsDone) return;
            if (ResumeUnfinishedLocked()) return;
            if (!running.All(task => task.IsCompleted)) return;
            if (ResumeUnfinishedLocked()) return;
            var found = workers.FirstOrDefault(worker => worker.Result.Outcome == LethalOutcome.Found);
            bool allNone = found == null && workers.All(worker => worker.Result.Outcome == LethalOutcome.None);
            if (found == null && !allNone && HoldExpiredForExtension && Volatile.Read(ref cancelled) == 0
                && workers.Any(worker => !worker.IsDone))
                return;
            tasks = (Task[])running.Clone();
            Task.WaitAll(tasks); Collect();
            Finish(found != null ? LethalOutcome.Found : allNone ? LethalOutcome.None : LethalOutcome.Incomplete, found?.Result.Line);
        }
    }

    internal void Stop()
    {
        if (IsDone) return;
        Interlocked.Exchange(ref cancelled, 1);
        Task[] tasks;
        lock (runLock)
        {
            tasks = running != null ? (Task[])running.Clone() : null;
        }
        // An engine expansion is atomic, as on the serial path; join before reporting its actual cost.
        if (tasks != null) Task.WaitAll(tasks);
        Collect();
        var found = workers.FirstOrDefault(worker => worker.Result.Outcome == LethalOutcome.Found);
        Finish(found == null ? LethalOutcome.Incomplete : LethalOutcome.Found, found?.Result.Line);
    }

    private void Collect()
    {
        while (charged < Nodes) { charged++; charge?.Invoke(); }
        var report = state.FaultReporter;
        for (int i = 0; i < faults.Length; i++)
        {
            foreach (var line in faults[i]) report?.Invoke(line);
            faults[i].Clear();
        }
        Result = new LethalResult(LethalOutcome.Incomplete, null, Nodes);
    }
    private void Finish(LethalOutcome outcome, IReadOnlyList<BotAction> line)
    { Result = new LethalResult(outcome, line, Nodes); IsDone = true; }
}
