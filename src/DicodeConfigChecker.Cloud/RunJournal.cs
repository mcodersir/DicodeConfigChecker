using System.Text.Json;

internal enum RunPhase
{
    Preparing, Collecting, ReusingCollection, Resolving, Testing, Retesting, Saving,
    Finished, Empty, Deferred, TimedOut, Failed, Cancelled
}

internal sealed record RunEvent(RunPhase Phase, DateTimeOffset At, int? Done, int? Total, int? Healthy,
    int? Failed, int? Skipped);

internal sealed record RunJournalState(DateTimeOffset StartedAt, DateTimeOffset HeartbeatAt, bool Manual,
    bool Ended, RunEvent Current, RunEvent[] Events);

// Store only fixed phase identifiers, timestamps and aggregate counters. No exception text or endpoints.
internal sealed class RunJournal : IDisposable
{
    internal const string FileName = "run-status-v1.json";
    internal const int MaximumEvents = 30;
    private readonly object gate = new();
    private readonly string path;
    private readonly Timer timer;
    private RunJournalState state;
    private bool disposed;
    private DateTimeOffset lastWrite;

    internal RunJournal(string data, bool manual)
    {
        path = Path.Combine(data, FileName);
        var now = DateTimeOffset.UtcNow;
        var first = new RunEvent(RunPhase.Preparing, now, null, null, null, null, null);
        state = new(now, now, manual, false, first, [first]);
        Persist();
        timer = new Timer(_ => Heartbeat(), null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
    }

    internal void Update(RunPhase phase, int? done = null, int? total = null, int? healthy = null,
        int? failed = null, int? skipped = null)
    {
        lock (gate)
        {
            if (disposed || state.Ended) return;
            if (state.Current.Phase == phase && done < state.Current.Done) return;
            var now = DateTimeOffset.UtcNow;
            var current = new RunEvent(phase, now, done, total, healthy, failed, skipped);
            var events = state.Events;
            var last = events[^1];
            var milestone = last.Phase != phase || now - last.At >= TimeSpan.FromSeconds(15) ||
                total is not null && done == total && last.Done != done;
            if (milestone) events = events.Append(current).TakeLast(MaximumEvents).ToArray();
            state = state with { Current = current, HeartbeatAt = now, Events = events, Ended = IsTerminal(phase) };
            if (milestone || now - lastWrite >= TimeSpan.FromSeconds(2)) Persist();
        }
    }

    private void Heartbeat()
    {
        lock (gate)
        {
            if (disposed || state.Ended) return;
            state = state with { HeartbeatAt = DateTimeOffset.UtcNow };
            Persist();
        }
    }

    private void Persist()
    {
        var temp = path + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(state, CloudRun.Json));
            File.Move(temp, path, overwrite: true);
            lastWrite = DateTimeOffset.UtcNow;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Diagnostics must not interrupt an actual scan or publication.
        }
    }

    internal static bool IsTerminal(RunPhase phase) => phase is RunPhase.Finished or RunPhase.Empty
        or RunPhase.Deferred or RunPhase.TimedOut or RunPhase.Failed or RunPhase.Cancelled;

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            timer.Dispose();
        }
    }
}
