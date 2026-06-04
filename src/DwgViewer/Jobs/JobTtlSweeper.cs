using System.Diagnostics.CodeAnalysis;

namespace DwgViewer.Jobs;

// Background service that drops jobs not touched in JobLifetime, so the
// in-memory store does not grow without bound. Memory hygiene only — does
// not affect any active SSE / result fetch since the lifetime is well above
// realistic parse times.
public sealed class JobTtlSweeper(IJobStore store, ILogger<JobTtlSweeper> log) : BackgroundService
{
    internal static readonly TimeSpan JobLifetime = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);

    [ExcludeFromCodeCoverage(Justification = "PeriodicTimer 迴圈僅做 store.PurgeOlderThan 包裝;state-test 在 InMemoryJobStore 已涵蓋")]
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(SweepInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                var cutoff = DateTimeOffset.UtcNow - JobLifetime;
                var purged = store.PurgeOlderThan(cutoff);
                if (purged > 0) log.LogPurgedJobs(LogLevel.Information, purged);
            }
        }
        catch (OperationCanceledException) { /* shutdown */ }
    }
}

[ExcludeFromCodeCoverage(Justification = "Logging 擴充不計入測試覆蓋率")]
internal static partial class JobTtlSweeperLoggerExtensions
{
    [LoggerMessage("Purged {Count} expired jobs from store")]
    public static partial void LogPurgedJobs(this ILogger logger, LogLevel level, int count);
}
