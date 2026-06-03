using DwgViewer.Jobs;
using NSubstitute;

namespace DwgViewer.Tests.TestSupport;

/// <summary>
/// NSubstitute helpers for asserting on the <c>Action&lt;JobState&gt;</c> argument
/// passed to <see cref="IJobStore.TryUpdate"/>. Avoids hand-rolling
/// <c>Arg.Do&lt;Action&lt;JobState&gt;&gt;</c> in every test.
/// </summary>
internal static class JobStateProbes
{
    /// <summary>
    /// Returns the resulting <see cref="JobState"/> after the most recent
    /// <c>TryUpdate(jobId, ...)</c> call has been applied to a fresh probe.
    /// Returns <c>null</c> if no call recorded for the given job id.
    /// </summary>
    public static JobState? LastUpdateApplied(IJobStore store, Guid jobId)
    {
        var calls = store.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IJobStore.TryUpdate))
            .Where(c => (Guid)c.GetArguments()[0]! == jobId)
            .ToList();
        if (calls.Count == 0) return null;

        var lastUpdater = (Action<JobState>)calls[^1].GetArguments()[1]!;
        var probe = MakeProbe(jobId);
        lastUpdater(probe);
        return probe;
    }

    /// <summary>
    /// Returns every applied <see cref="JobState"/> in call order.
    /// </summary>
    public static IReadOnlyList<JobState> AllUpdatesApplied(IJobStore store, Guid jobId)
    {
        var results = new List<JobState>();
        foreach (var call in store.ReceivedCalls())
        {
            if (call.GetMethodInfo().Name != nameof(IJobStore.TryUpdate)) continue;
            var args = call.GetArguments();
            if ((Guid)args[0]! != jobId) continue;
            var updater = (Action<JobState>)args[1]!;
            var probe = MakeProbe(jobId);
            updater(probe);
            results.Add(probe);
        }
        return results;
    }

    private static JobState MakeProbe(Guid jobId) => new()
    {
        JobId = jobId,
        CreatedAt = DateTimeOffset.UnixEpoch,
    };
}
