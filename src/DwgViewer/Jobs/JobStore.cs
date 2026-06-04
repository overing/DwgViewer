using System.Collections.Concurrent;

namespace DwgViewer.Jobs;

public interface IJobStore
{
    void Create(JobState state);
    JobState? Get(Guid id);
    bool TryUpdate(Guid id, Action<JobState> updater);
    int PurgeOlderThan(DateTimeOffset cutoff);
}

public sealed class InMemoryJobStore : IJobStore
{
    private readonly ConcurrentDictionary<Guid, JobState> _jobs = new();

    public void Create(JobState state)
    {
        state.UpdatedAt = state.CreatedAt;
        _jobs[state.JobId] = state;
    }

    public JobState? Get(Guid id) => _jobs.TryGetValue(id, out var s) ? s : null;

    public bool TryUpdate(Guid id, Action<JobState> updater)
    {
        if (!_jobs.TryGetValue(id, out var state)) return false;
        lock (state)
        {
            updater(state);
            state.UpdatedAt = DateTimeOffset.UtcNow;
        }
        return true;
    }

    public int PurgeOlderThan(DateTimeOffset cutoff)
    {
        var removed = 0;
        foreach (var kv in _jobs)
        {
            if (kv.Value.UpdatedAt < cutoff && _jobs.TryRemove(kv.Key, out _))
                removed++;
        }
        return removed;
    }
}
