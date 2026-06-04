using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;
using DwgViewer.Errors;
using DwgViewer.Mapping;

namespace DwgViewer.Jobs;

public sealed class DwgParseWorker(
    ChannelReader<DwgJob> queue,
    IServiceScopeFactory scopes,
    IJobStore store,
    IJobEventBus events,
    IJobCache cache,
    ILogger<DwgParseWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var job in queue.ReadAllAsync(stoppingToken))
        {
            try
            {
                await ProcessAsync(job, stoppingToken);
            }
            catch (Exception ex)
            {
                logger.LogProcessUnhandledError(LogLevel.Error, job.JobId, ex);
            }
            finally
            {
                TryDeleteTempFile(job.TempFilePath);
            }
        }
    }

    private Task ProcessAsync(DwgJob job, CancellationToken ct)
    {
        store.TryUpdate(job.JobId, s =>
        {
            s.Status = JobStatus.Running;
            s.Phase = "reading-header";
            s.Progress = 0.05;
        });
        events.Publish(job.JobId, JobEvents.Progress(0.05, "reading-header"));

        using var scope = scopes.CreateScope();
        var mapper = scope.ServiceProvider.GetRequiredService<IDwgMapper>();

        var progress = new Progress<MapperProgress>(p =>
        {
            store.TryUpdate(job.JobId, s =>
            {
                s.Progress = p.Fraction;
                s.Phase = p.Phase;
            });
            events.Publish(job.JobId, JobEvents.Progress(p.Fraction, p.Phase));
        });

        try
        {
            var dto = mapper.Map(job.TempFilePath, progress);

            store.TryUpdate(job.JobId, s =>
            {
                s.Status = JobStatus.Succeeded;
                s.Progress = 1.0;
                s.Phase = "done";
                s.Result = dto;
            });
            if (!string.IsNullOrEmpty(job.ContentHash))
            {
                cache.Set(job.ContentHash, job.JobId);
            }
            events.Publish(job.JobId, JobEvents.Done($"/api/jobs/{job.JobId}/result"));
        }
        catch (Exception ex)
        {
            logger.LogDtoParseFailed(LogLevel.Error, job.JobId, ex);
            var error = new ErrorBody(
                ErrorCode.PARSE_FAILED,
                "DWG 解析失敗。",
                new { exception = ex.GetType().Name, message = ex.Message });
            store.TryUpdate(job.JobId, s =>
            {
                s.Status = JobStatus.Failed;
                s.Error = error;
            });
            events.Publish(job.JobId, JobEvents.Failed(error));
        }
        finally
        {
            events.Complete(job.JobId);
        }

        return Task.CompletedTask;
    }

    [ExcludeFromCodeCoverage(Justification = "防禦性 IO wrapper,catch 唯一未覆蓋路徑刻意不測")]
    private void TryDeleteTempFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            logger.LogDeleteTempFileFailed(LogLevel.Warning, path, ex);
        }
    }
}

[ExcludeFromCodeCoverage(Justification = "Logging 擴充不計入測試覆蓋率")]
internal static partial class DwgParseWorkerLoggerExtensions
{
    [LoggerMessage("Unhandled error processing job {JobId}")]
    public static partial void LogProcessUnhandledError(this ILogger logger, LogLevel level, Guid jobId, Exception ex);

    [LoggerMessage("Parse failed for job {JobId}")]
    public static partial void LogDtoParseFailed(this ILogger logger, LogLevel level, Guid jobId, Exception ex);

    [LoggerMessage("Failed to delete temp file {Path}")]
    public static partial void LogDeleteTempFileFailed(this ILogger logger, LogLevel level, string path, Exception ex);
}
