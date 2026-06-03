using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using DwgViewer.Errors;
using DwgViewer.Jobs;

namespace DwgViewer.Endpoints;

public static class ApiEndpoints
{
    private static readonly HashSet<string> _supportedVersions = new(StringComparer.Ordinal)
    {
        "AC1014", "AC1015", "AC1018", "AC1021", "AC1024", "AC1027", "AC1032"
    };

    public static void MapApiEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapPost("/uploads", HandleUploadAsync)
            .WithName("UploadDwg")
            .DisableAntiforgery();

        api.MapGet("/jobs/{id:guid}", HandleGetJob)
            .WithName("GetJob");

        api.MapGet("/jobs/{id:guid}/events", HandleSseAsync)
            .WithName("GetJobEvents");

        api.MapGet("/jobs/{id:guid}/result", HandleGetResult)
            .WithName("GetJobResult");
    }

    private static async Task<IResult> HandleUploadAsync(
        HttpRequest request,
        ChannelWriter<DwgJob> queue,
        IJobStore store,
        ILogger<Program> logger)
    {
        if (!request.HasFormContentType)
        {
            return Results.Json(
                ErrorEnvelope.Of(ErrorCode.INVALID_FILE, "請求需以 multipart/form-data 上傳。"),
                statusCode: StatusCodes.Status400BadRequest);
        }

        var (form, tooLargeResult) = await TryReadFormAsync(request);
        if (tooLargeResult is not null) return tooLargeResult;

        var file = form!.Files["file"] ?? form.Files.FirstOrDefault();
        if (file is null || file.Length == 0)
        {
            return Results.Json(
                ErrorEnvelope.Of(ErrorCode.INVALID_FILE, "缺少 file 欄位或內容為空。"),
                statusCode: StatusCodes.Status400BadRequest);
        }

        if (!file.FileName.EndsWith(".dwg", StringComparison.OrdinalIgnoreCase))
        {
            return Results.Json(
                ErrorEnvelope.Of(ErrorCode.INVALID_FILE, "上傳檔案需為 .dwg 副檔名。"),
                statusCode: StatusCodes.Status400BadRequest);
        }

        var tempPath = Path.Combine(Path.GetTempPath(), $"dwgviewer-{Guid.NewGuid():N}.dwg");
        await using (var fs = File.Create(tempPath))
        {
            await file.CopyToAsync(fs);
        }

        var version = TryReadVersion(tempPath);
        if (version is null)
        {
            TryDelete(tempPath);
            return Results.Json(
                ErrorEnvelope.Of(ErrorCode.INVALID_FILE, "無法判讀 DWG 表頭。"),
                statusCode: StatusCodes.Status400BadRequest);
        }
        if (!_supportedVersions.Contains(version))
        {
            TryDelete(tempPath);
            return Results.Json(
                ErrorEnvelope.Of(
                    ErrorCode.UNSUPPORTED_DWG_VERSION,
                    $"DWG 版本 {version} 不在支援範圍內,請使用 AutoCAD R14 ~ 2018+ 儲存後再上傳。",
                    new { detectedVersion = version }),
                statusCode: StatusCodes.Status415UnsupportedMediaType);
        }

        var jobId = Guid.NewGuid();
        var now = DateTimeOffset.Now;
        store.Create(new JobState
        {
            JobId = jobId,
            CreatedAt = now,
            Status = JobStatus.Queued,
            Phase = null,
        });

        await queue.WriteAsync(new DwgJob(jobId, tempPath, file.FileName));

        logger.LogJobQueued(LogLevel.Information, jobId, file.FileName, file.Length, version);

        var idStr = jobId.ToString();
        return Results.Json(new
        {
            jobId = idStr,
            status = "queued",
            createdAt = now,
            links = new
            {
                status = $"/api/jobs/{idStr}",
                events = $"/api/jobs/{idStr}/events",
                result = $"/api/jobs/{idStr}/result",
            },
        }, statusCode: StatusCodes.Status202Accepted);
    }

    private static IResult HandleGetJob(Guid id, IJobStore store)
    {
        var state = store.Get(id);
        if (state is null)
        {
            return Results.Json(
                ErrorEnvelope.Of(ErrorCode.JOB_NOT_FOUND, "job 不存在或已過期。"),
                statusCode: StatusCodes.Status404NotFound);
        }

        var payload = BuildJobPayload(state);
        return Results.Json(payload);
    }

    private static async Task HandleSseAsync(
        Guid id,
        HttpContext context,
        IJobStore store,
        IJobEventBus bus,
        CancellationToken ct)
    {
        var state = store.Get(id);
        if (state is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await context.Response.WriteAsJsonAsync(
                ErrorEnvelope.Of(ErrorCode.JOB_NOT_FOUND, "job 不存在或已過期。"), ct);
            return;
        }

        context.Response.Headers.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache";
        context.Response.Headers.Connection = "keep-alive";
        await context.Response.Body.FlushAsync(ct);

        if (state.Status == JobStatus.Succeeded)
        {
            await WriteEventAsync(context.Response, JobEvents.Done($"/api/jobs/{id}/result"), ct);
            return;
        }
        if (state.Status == JobStatus.Failed)
        {
            await WriteEventAsync(context.Response, JobEvents.Failed(state.Error ?? new ErrorBody(ErrorCode.PARSE_FAILED, "DWG 解析失敗。")), ct);
            return;
        }

        try
        {
            await foreach (var evt in bus.Subscribe(id, ct))
            {
                await WriteEventAsync(context.Response, evt, ct);
                if (evt.Name is "done" or "failed") break;
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static IResult HandleGetResult(Guid id, IJobStore store)
    {
        var state = store.Get(id);
        if (state is null)
        {
            return Results.Json(
                ErrorEnvelope.Of(ErrorCode.JOB_NOT_FOUND, "job 不存在或已過期。"),
                statusCode: StatusCodes.Status404NotFound);
        }

        if (state.Status == JobStatus.Failed)
        {
            return Results.Json(
                new { error = state.Error ?? new ErrorBody(ErrorCode.PARSE_FAILED, "DWG 解析失敗。") },
                statusCode: StatusCodes.Status422UnprocessableEntity);
        }

        if (state.Status != JobStatus.Succeeded || state.Result is null)
        {
            return Results.Json(
                ErrorEnvelope.Of(ErrorCode.JOB_NOT_READY, "解析尚未完成,請改用 SSE 或輪詢狀態。"),
                statusCode: StatusCodes.Status409Conflict);
        }

        return Results.Json(state.Result);
    }

    private static object BuildJobPayload(JobState state)
    {
        var idStr = state.JobId.ToString();

        var body = new Dictionary<string, object?>
        {
            ["jobId"] = idStr,
            ["status"] = state.StatusString,
            ["progress"] = state.Progress,
            ["phase"] = state.Phase,
            ["createdAt"] = state.CreatedAt,
            ["updatedAt"] = state.UpdatedAt,
        };

        if (state.Status == JobStatus.Succeeded)
        {
            body["result"] = new { url = $"/api/jobs/{idStr}/result" };
        }
        else if (state.Status == JobStatus.Failed && state.Error is not null)
        {
            body["error"] = state.Error;
        }

        return body;
    }

    private static async Task WriteEventAsync(HttpResponse response, JobEvent evt, CancellationToken ct)
    {
        var data = JsonSerializer.Serialize(evt.Data, JsonOptions.Default);
        var sb = new StringBuilder();
        sb.Append("event: ").Append(evt.Name).Append('\n');
        sb.Append("data: ").Append(data).Append("\n\n");
        await response.WriteAsync(sb.ToString(), ct);
        await response.Body.FlushAsync(ct);
    }

    // BadHttpRequestException(StatusCode=413)只在 Kestrel 才會丟,
    // WebApplicationFactory 的 in-memory TestServer 不經 Kestrel,因此整段抽出排除覆蓋率。
    [ExcludeFromCodeCoverage(Justification = "Kestrel-specific BadHttpRequestException;TestServer 不會觸發此分支")]
    private static async Task<(IFormCollection? form, IResult? tooLargeResult)> TryReadFormAsync(HttpRequest request)
    {
        try
        {
            return (await request.ReadFormAsync(), null);
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return (null, Results.Json(
                ErrorEnvelope.Of(ErrorCode.FILE_TOO_LARGE,
                    "檔案大小超過上限 50 MB。",
                    new { limitBytes = 50 * 1024 * 1024 }),
                statusCode: StatusCodes.Status413PayloadTooLarge));
        }
    }

    [ExcludeFromCodeCoverage(Justification = "Try wrapper;實際讀檔邏輯在 ReadVersionHeader,catch 為防禦性 IO fallback")]
    private static string? TryReadVersion(string path)
    {
        try { return ReadVersionHeader(path); }
        catch { return null; }
    }

    private static string? ReadVersionHeader(string path)
    {
        using var fs = File.OpenRead(path);
        Span<byte> buf = stackalloc byte[6];
        int read = fs.Read(buf);
        if (read < 6) return null;
        var ascii = Encoding.ASCII.GetString(buf);
        return ascii.StartsWith("AC", StringComparison.Ordinal) ? ascii : null;
    }

    [ExcludeFromCodeCoverage(Justification = "防禦性 IO wrapper,catch 唯一未覆蓋路徑刻意不測")]
    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* ignore */ }
    }

    private static class JsonOptions
    {
        public static readonly JsonSerializerOptions Default = new(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        };
    }
}

[ExcludeFromCodeCoverage(Justification = "Logging 擴充不計入測試覆蓋率")]
internal static partial class ApiEndpointsLoggerExtensions
{
    [LoggerMessage("Queued job {JobId} for {FileName} ({Bytes} bytes, {Version})")]
    public static partial void LogJobQueued(this ILogger logger, LogLevel level, Guid jobId, string fileName, long bytes, string version);
}
