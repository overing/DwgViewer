using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DwgViewer.Dtos;
using DwgViewer.Errors;
using DwgViewer.Jobs;
using DwgViewer.Mapping;
using DwgViewer.Tests.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace DwgViewer.Tests.Endpoints;

public sealed class ApiEndpointsIntegrationTests
{
    #region §2.2 POST /api/uploads

    [Fact(DisplayName = "POST /uploads:合法 AC1032 表頭 → 202 並帶 links")]
    public async Task Upload_WithValidAc1032Header_Returns202WithLinks()
    {
        // Arrange
        await using var factory = new ApiTestFactory();
        using var client = factory.CreateClient();
        using var form = BuildMultipart("sample.dwg", SampleDwg.FakeHeader("AC1032"));

        // Act
        using var response = await client.PostAsync("/api/uploads", form);

        // Assert
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        using var json = await ReadJsonAsync(response);
        var root = json.RootElement;
        Assert.Equal("queued", root.GetProperty("status").GetString());
        Assert.True(Guid.TryParse(root.GetProperty("jobId").GetString(), out var jobId));
        var links = root.GetProperty("links");
        Assert.Equal($"/api/jobs/{jobId}", links.GetProperty("status").GetString());
        Assert.Equal($"/api/jobs/{jobId}/events", links.GetProperty("events").GetString());
        Assert.Equal($"/api/jobs/{jobId}/result", links.GetProperty("result").GetString());

        var store = factory.Services.GetRequiredService<IJobStore>();
        Assert.NotNull(store.Get(jobId));
    }

    [Fact(DisplayName = "POST /uploads:非 multipart → 400 INVALID_FILE")]
    public async Task Upload_WithNonMultipartContentType_Returns400Invalid()
    {
        // Arrange
        await using var factory = new ApiTestFactory();
        using var client = factory.CreateClient();
        using var body = new StringContent("not multipart", Encoding.UTF8, "application/json");

        // Act
        using var response = await client.PostAsync("/api/uploads", body);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertErrorCodeAsync(response, "INVALID_FILE");
    }

    [Fact(DisplayName = "POST /uploads:缺 file 欄位 → 400 INVALID_FILE")]
    public async Task Upload_WithoutFileField_Returns400Invalid()
    {
        // Arrange
        await using var factory = new ApiTestFactory();
        using var client = factory.CreateClient();
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("hello"), "comment");

        // Act
        using var response = await client.PostAsync("/api/uploads", form);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertErrorCodeAsync(response, "INVALID_FILE");
    }

    [Fact(DisplayName = "POST /uploads:副檔名 .dxf → 400 INVALID_FILE")]
    public async Task Upload_WithDxfExtension_Returns400Invalid()
    {
        // Arrange
        await using var factory = new ApiTestFactory();
        using var client = factory.CreateClient();
        using var form = BuildMultipart("drawing.dxf", SampleDwg.FakeHeader("AC1032"));

        // Act
        using var response = await client.PostAsync("/api/uploads", form);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertErrorCodeAsync(response, "INVALID_FILE");
    }

    [Fact(DisplayName = "POST /uploads:非 AC 開頭表頭 → 400 INVALID_FILE")]
    public async Task Upload_WithNonAcHeader_Returns400Invalid()
    {
        // Arrange
        await using var factory = new ApiTestFactory();
        using var client = factory.CreateClient();
        var bytes = new byte[64];
        Encoding.ASCII.GetBytes("ZZZZZZ").CopyTo(bytes, 0);
        using var form = BuildMultipart("rogue.dwg", bytes);

        // Act
        using var response = await client.PostAsync("/api/uploads", form);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertErrorCodeAsync(response, "INVALID_FILE");
    }

    [Fact(DisplayName = "POST /uploads:AC1009 → 415 UNSUPPORTED_DWG_VERSION")]
    public async Task Upload_WithAc1009Header_Returns415UnsupportedVersion()
    {
        // Arrange
        await using var factory = new ApiTestFactory();
        using var client = factory.CreateClient();
        using var form = BuildMultipart("r12.dwg", SampleDwg.FakeHeader("AC1009"));

        // Act
        using var response = await client.PostAsync("/api/uploads", form);

        // Assert
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        using var json = await ReadJsonAsync(response);
        var error = json.RootElement.GetProperty("error");
        Assert.Equal("UNSUPPORTED_DWG_VERSION", error.GetProperty("code").GetString());
        Assert.Equal("AC1009", error.GetProperty("details").GetProperty("detectedVersion").GetString());
    }

    [Theory(DisplayName = "POST /uploads:任一支援版本 → 202")]
    [InlineData("AC1014")]
    [InlineData("AC1015")]
    [InlineData("AC1018")]
    [InlineData("AC1021")]
    [InlineData("AC1024")]
    [InlineData("AC1027")]
    [InlineData("AC1032")]
    public async Task Upload_AnySupportedVersion_Returns202(string acVersion)
    {
        // Arrange
        await using var factory = new ApiTestFactory();
        using var client = factory.CreateClient();
        using var form = BuildMultipart($"{acVersion}.dwg", SampleDwg.FakeHeader(acVersion));

        // Act
        using var response = await client.PostAsync("/api/uploads", form);

        // Assert
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }

    [Fact(DisplayName = "POST /uploads:檔案 <6 bytes → 400 INVALID_FILE")]
    public async Task Upload_WithFileShorterThan6Bytes_Returns400Invalid()
    {
        // Arrange
        await using var factory = new ApiTestFactory();
        using var client = factory.CreateClient();
        // 短於 6 bytes → ReadVersionHeader 走 read < 6 fallback
        using var form = BuildMultipart("tiny.dwg", new byte[] { 0x41, 0x43 });

        // Act
        using var response = await client.PostAsync("/api/uploads", form);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertErrorCodeAsync(response, "INVALID_FILE");
    }

    // 413 FILE_TOO_LARGE 路徑(BadHttpRequestException StatusCode=413)只有 Kestrel 會丟,
    // TestServer 不經 Kestrel,該分支抽到 TryReadFormAsync 並掛 [ExcludeFromCodeCoverage]。

    #endregion

    #region §2.3 GET /api/jobs/{id}

    [Fact(DisplayName = "GET /jobs/{id}:未知 id → 404 JOB_NOT_FOUND")]
    public async Task GetJob_WithUnknownId_Returns404JobNotFound()
    {
        // Arrange
        await using var factory = new ApiTestFactory();
        using var client = factory.CreateClient();

        // Act
        using var response = await client.GetAsync($"/api/jobs/{Guid.NewGuid()}");

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        await AssertErrorCodeAsync(response, "JOB_NOT_FOUND");
    }

    [Fact(DisplayName = "GET /jobs/{id}:Queued → 200 queued,progress=0")]
    public async Task GetJob_WhenQueued_ReturnsStatusQueuedWithZeroProgress()
    {
        // Arrange
        await using var factory = new ApiTestFactory();
        using var client = factory.CreateClient();
        var jobId = SeedJob(factory, JobStatus.Queued, phase: null);

        // Act
        using var response = await client.GetAsync($"/api/jobs/{jobId}");

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = await ReadJsonAsync(response);
        var root = json.RootElement;
        Assert.Equal("queued", root.GetProperty("status").GetString());
        Assert.Equal(0.0, root.GetProperty("progress").GetDouble());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("phase").ValueKind);
        Assert.False(root.TryGetProperty("result", out _));
    }

    [Fact(DisplayName = "GET /jobs/{id}:Running → 回 phase 與 progress")]
    public async Task GetJob_WhenRunning_ReturnsPhaseAsReported()
    {
        // Arrange
        await using var factory = new ApiTestFactory();
        using var client = factory.CreateClient();
        var jobId = SeedJob(factory, JobStatus.Running, phase: "reading-entities", progress: 0.45);

        // Act
        using var response = await client.GetAsync($"/api/jobs/{jobId}");

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = await ReadJsonAsync(response);
        Assert.Equal("running", json.RootElement.GetProperty("status").GetString());
        Assert.Equal("reading-entities", json.RootElement.GetProperty("phase").GetString());
        Assert.Equal(0.45, json.RootElement.GetProperty("progress").GetDouble());
    }

    [Fact(DisplayName = "GET /jobs/{id}:Succeeded → 回 result.url")]
    public async Task GetJob_WhenSucceeded_ReturnsResultUrl()
    {
        // Arrange
        await using var factory = new ApiTestFactory();
        using var client = factory.CreateClient();
        var jobId = SeedJob(factory, JobStatus.Succeeded, phase: "done", progress: 1.0,
            result: ApiTestFactory.TrivialDto());

        // Act
        using var response = await client.GetAsync($"/api/jobs/{jobId}");

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = await ReadJsonAsync(response);
        Assert.Equal("succeeded", json.RootElement.GetProperty("status").GetString());
        Assert.Equal($"/api/jobs/{jobId}/result",
            json.RootElement.GetProperty("result").GetProperty("url").GetString());
    }

    [Fact(DisplayName = "GET /jobs/{id}:Failed → 200 帶 error body")]
    public async Task GetJob_WhenFailed_Returns200WithErrorBody()
    {
        // Arrange
        await using var factory = new ApiTestFactory();
        using var client = factory.CreateClient();
        var jobId = SeedJob(factory, JobStatus.Failed, phase: "reading-entities", progress: 0.5,
            error: new ErrorBody(ErrorCode.PARSE_FAILED, "boom"));

        // Act
        using var response = await client.GetAsync($"/api/jobs/{jobId}");

        // Assert: regulation §3 explicitly returns 200 for failed status payload
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = await ReadJsonAsync(response);
        Assert.Equal("failed", json.RootElement.GetProperty("status").GetString());
        Assert.Equal("PARSE_FAILED",
            json.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    #endregion

    #region §2.4 GET /api/jobs/{id}/events (SSE)

    [Fact(DisplayName = "SSE /jobs/{id}/events:未知 id → 404")]
    public async Task SseEvents_WithUnknownId_Returns404()
    {
        // Arrange
        await using var factory = new ApiTestFactory();
        using var client = factory.CreateClient();

        // Act
        using var response = await client.GetAsync($"/api/jobs/{Guid.NewGuid()}/events");

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        await AssertErrorCodeAsync(response, "JOB_NOT_FOUND");
    }

    [Fact(DisplayName = "SSE:已 Succeeded → 立即發 done 並關閉")]
    public async Task SseEvents_WhenAlreadySucceeded_ImmediatelyEmitsDoneAndCloses()
    {
        // Arrange
        await using var factory = new ApiTestFactory();
        using var client = factory.CreateClient();
        var jobId = SeedJob(factory, JobStatus.Succeeded, phase: "done", progress: 1.0,
            result: ApiTestFactory.TrivialDto());

        // Act
        var events = await CollectSseAsync(client, jobId, expectedCount: 1);

        // Assert
        Assert.Single(events);
        Assert.Equal("done", events[0].Name);
        using var data = JsonDocument.Parse(events[0].Data);
        Assert.Equal($"/api/jobs/{jobId}/result", data.RootElement.GetProperty("resultUrl").GetString());
    }

    [Fact(DisplayName = "SSE:已 Failed → 立即發 failed 並關閉")]
    public async Task SseEvents_WhenAlreadyFailed_ImmediatelyEmitsFailedAndCloses()
    {
        // Arrange
        await using var factory = new ApiTestFactory();
        using var client = factory.CreateClient();
        var jobId = SeedJob(factory, JobStatus.Failed, phase: "reading-entities", progress: 0.5,
            error: new ErrorBody(ErrorCode.PARSE_FAILED, "boom"));

        // Act
        var events = await CollectSseAsync(client, jobId, expectedCount: 1);

        // Assert
        Assert.Single(events);
        Assert.Equal("failed", events[0].Name);
        using var data = JsonDocument.Parse(events[0].Data);
        Assert.Equal("PARSE_FAILED",
            data.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact(DisplayName = "SSE:Failed 但 Error=null → 走 PARSE_FAILED fallback")]
    public async Task SseEvents_WhenFailedWithoutError_UsesParseFailedFallback()
    {
        // Arrange:Failed 但 state.Error 為 null → 走 ?? fallback
        await using var factory = new ApiTestFactory();
        using var client = factory.CreateClient();
        var jobId = SeedJob(factory, JobStatus.Failed, phase: "x", progress: 0.5, error: null);

        // Act
        var events = await CollectSseAsync(client, jobId, expectedCount: 1);

        // Assert
        Assert.Single(events);
        Assert.Equal("failed", events[0].Name);
        using var data = JsonDocument.Parse(events[0].Data);
        Assert.Equal("PARSE_FAILED",
            data.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact(DisplayName = "SSE:bus 拋 OperationCanceled → catch 吞掉並關閉")]
    public async Task SseEvents_WhenBusThrowsCancellation_SwallowsAndCloses()
    {
        // Arrange:bus.Subscribe 丟 OperationCanceledException → catch 吃掉、回應收尾
        var throwingBus = Substitute.For<IJobEventBus>();
        throwingBus.Subscribe(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(_ => ThrowingEventStream());

        await using var factory = new ApiTestFactory().WithServices(s =>
        {
            s.RemoveAll<IJobEventBus>();
            s.AddSingleton(throwingBus);
        });
        using var client = factory.CreateClient();
        var jobId = SeedJob(factory, JobStatus.Running, phase: "reading-header", progress: 0.1);

        // Act
        using var response = await client.GetAsync($"/api/jobs/{jobId}/events");

        // Assert:catch 吞掉例外、200 OK 帶空 SSE body
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static async IAsyncEnumerable<JobEvent> ThrowingEventStream()
    {
        await Task.Yield();
        throw new OperationCanceledException();
#pragma warning disable CS0162  // unreachable yield 讓編譯器知道這是 IAsyncEnumerable
        yield break;
#pragma warning restore CS0162
    }

    [Fact(DisplayName = "SSE:Running 中 publish → 依序收到 progress 與 done")]
    public async Task SseEvents_WhenLive_DeliversProgressThenDone()
    {
        // Arrange
        await using var factory = new ApiTestFactory();
        using var client = factory.CreateClient();
        var jobId = SeedJob(factory, JobStatus.Running, phase: "reading-header", progress: 0.05);
        var bus = factory.Services.GetRequiredService<IJobEventBus>();

        // Act: subscribe first (begin streaming), then publish events.
        // Small delay lets the endpoint call bus.Subscribe before we Publish,
        // otherwise the publish is dropped (regulation §02 known race window).
        var collectTask = CollectSseAsync(client, jobId, expectedCount: 3, allowEarlyClose: true);
        await Task.Delay(200);
        bus.Publish(jobId, JobEvents.Progress(0.30, "reading-blocks"));
        bus.Publish(jobId, JobEvents.Progress(0.75, "reading-entities"));
        bus.Publish(jobId, JobEvents.Done($"/api/jobs/{jobId}/result"));

        var events = await collectTask;

        // Assert
        Assert.Equal(3, events.Count);
        Assert.Equal("progress", events[0].Name);
        Assert.Equal("progress", events[1].Name);
        Assert.Equal("done", events[2].Name);
    }

    #endregion

    #region §2.5 GET /api/jobs/{id}/result

    [Fact(DisplayName = "GET /jobs/{id}/result:未知 id → 404")]
    public async Task GetResult_WithUnknownId_Returns404()
    {
        // Arrange
        await using var factory = new ApiTestFactory();
        using var client = factory.CreateClient();

        // Act
        using var response = await client.GetAsync($"/api/jobs/{Guid.NewGuid()}/result");

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        await AssertErrorCodeAsync(response, "JOB_NOT_FOUND");
    }

    [Theory(DisplayName = "GET /result:Queued / Running → 409 JOB_NOT_READY")]
    [InlineData(JobStatus.Queued)]
    [InlineData(JobStatus.Running)]
    public async Task GetResult_WhenNotReady_Returns409JobNotReady(JobStatus status)
    {
        // Arrange
        await using var factory = new ApiTestFactory();
        using var client = factory.CreateClient();
        var jobId = SeedJob(factory, status, phase: "reading-tables", progress: 0.2);

        // Act
        using var response = await client.GetAsync($"/api/jobs/{jobId}/result");

        // Assert
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        await AssertErrorCodeAsync(response, "JOB_NOT_READY");
    }

    [Fact(DisplayName = "GET /result:Failed → 422 PARSE_FAILED")]
    public async Task GetResult_WhenFailed_Returns422ParseFailed()
    {
        // Arrange
        await using var factory = new ApiTestFactory();
        using var client = factory.CreateClient();
        var jobId = SeedJob(factory, JobStatus.Failed, phase: "reading-entities", progress: 0.5,
            error: new ErrorBody(ErrorCode.PARSE_FAILED, "boom"));

        // Act
        using var response = await client.GetAsync($"/api/jobs/{jobId}/result");

        // Assert: docs/02 §5 範例缺此分支,實作依 §0 表行為 (422 PARSE_FAILED)
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        await AssertErrorCodeAsync(response, "PARSE_FAILED");
    }

    [Fact(DisplayName = "GET /result:Failed 但 Error=null → 走 PARSE_FAILED fallback")]
    public async Task GetResult_WhenFailedWithoutError_UsesParseFailedFallback()
    {
        // Arrange:Failed 但 state.Error 為 null → 走 ?? fallback,422 + PARSE_FAILED
        await using var factory = new ApiTestFactory();
        using var client = factory.CreateClient();
        var jobId = SeedJob(factory, JobStatus.Failed, phase: "x", progress: 0.5, error: null);

        // Act
        using var response = await client.GetAsync($"/api/jobs/{jobId}/result");

        // Assert
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        using var json = await ReadJsonAsync(response);
        Assert.Equal("PARSE_FAILED",
            json.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact(DisplayName = "GET /result:Succeeded → 200 帶 DTO 結構")]
    public async Task GetResult_WhenSucceeded_Returns200WithDtoShape()
    {
        // Arrange
        await using var factory = new ApiTestFactory();
        using var client = factory.CreateClient();
        var jobId = SeedJob(factory, JobStatus.Succeeded, phase: "done", progress: 1.0,
            result: ApiTestFactory.TrivialDto());

        // Act
        using var response = await client.GetAsync($"/api/jobs/{jobId}/result");

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = await ReadJsonAsync(response);
        var root = json.RootElement;
        Assert.True(root.TryGetProperty("header", out _));
        Assert.True(root.TryGetProperty("layers", out _));
        Assert.True(root.TryGetProperty("blocks", out _));
        Assert.True(root.TryGetProperty("entities", out _));
    }

    #endregion

    #region §2.6 端到端 smoke

    [Fact(DisplayName = "端到端:Upload → SSE → Result 整路串通 mapper DTO")]
    public async Task EndToEnd_UploadThenSseThenResult_DeliversMapperDto()
    {
        // Arrange
        var predefinedDto = new DwgDocumentDto(
            new HeaderDto("AC1032", "mm",
                new BoundingBoxDto(new[] { -1.0, -2.0 }, new[] { 3.0, 4.0 })),
            new List<LayerDto>
            {
                new("WALLS", "#FF0000", "Continuous", true),
            },
            new Dictionary<string, BlockDto>(),
            new List<EntityDto>
            {
                new LineDto
                {
                    Layer = "WALLS",
                    Start = new[] { 0.0, 0.0 },
                    End = new[] { 100.0, 50.0 },
                },
            },
            new Dictionary<string, int>());

        await using var factory = new ApiTestFactory();
        factory.DefaultMapper
            .Map(Arg.Any<string>(), Arg.Any<IProgress<MapperProgress>>())
            .Returns(_ => predefinedDto);
        using var client = factory.CreateClient();

        // Act 1: upload
        using var form = BuildMultipart("smoke.dwg", SampleDwg.FakeHeader("AC1032"));
        using var uploadResponse = await client.PostAsync("/api/uploads", form);
        Assert.Equal(HttpStatusCode.Accepted, uploadResponse.StatusCode);
        using var uploadJson = await ReadJsonAsync(uploadResponse);
        var jobId = Guid.Parse(uploadJson.RootElement.GetProperty("jobId").GetString()!);

        // Act 2: subscribe SSE — worker will run mapper substitute and emit done.
        // Worker may complete before SSE subscribes; endpoint then immediately
        // emits the done event from terminal state.
        var events = await CollectSseAsync(client, jobId, expectedCount: 1,
            allowEarlyClose: true, timeoutMs: 5000);
        Assert.Contains(events, e => e.Name == "done");

        // Act 3: GET result
        using var resultResponse = await client.GetAsync($"/api/jobs/{jobId}/result");

        // Assert
        Assert.Equal(HttpStatusCode.OK, resultResponse.StatusCode);
        var dto = await resultResponse.Content.ReadFromJsonAsync<DwgDocumentDto>(
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(dto);
        Assert.Equal("AC1032", dto!.Header.AcVersion);
        Assert.Single(dto.Layers);
        Assert.Equal("WALLS", dto.Layers[0].Name);
    }

    #endregion

    #region helpers

    private static Guid SeedJob(
        ApiTestFactory factory,
        JobStatus status,
        string? phase,
        double progress = 0.0,
        DwgDocumentDto? result = null,
        ErrorBody? error = null)
    {
        var store = factory.Services.GetRequiredService<IJobStore>();
        var jobId = Guid.NewGuid();
        store.Create(new JobState
        {
            JobId = jobId,
            CreatedAt = DateTimeOffset.UnixEpoch,
        });
        store.TryUpdate(jobId, s =>
        {
            s.Status = status;
            s.Phase = phase;
            s.Progress = progress;
            s.Result = result;
            s.Error = error;
        });
        return jobId;
    }

    private static MultipartFormDataContent BuildMultipart(string fileName, byte[] body)
    {
        var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(body);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(fileContent, "file", fileName);
        return form;
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response)
    {
        var stream = await response.Content.ReadAsStreamAsync();
        return await JsonDocument.ParseAsync(stream);
    }

    private static async Task AssertErrorCodeAsync(HttpResponseMessage response, string expectedCode)
    {
        using var json = await ReadJsonAsync(response);
        Assert.Equal(expectedCode,
            json.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    private sealed record SseEvent(string Name, string Data);

    /// <summary>
    /// Collects SSE events from /api/jobs/{id}/events.
    /// Returns once <paramref name="expectedCount"/> events have arrived, or when
    /// the connection closes (if <paramref name="allowEarlyClose"/> is true), or
    /// when the timeout expires.
    /// </summary>
    private static async Task<List<SseEvent>> CollectSseAsync(
        HttpClient client,
        Guid jobId,
        int expectedCount,
        bool allowEarlyClose = false,
        int timeoutMs = 3000)
    {
        var url = $"/api/jobs/{jobId}/events";
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(timeoutMs));
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using var response = await client.SendAsync(request,
            HttpCompletionOption.ResponseHeadersRead, cts.Token);
        await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var events = new List<SseEvent>();
        string? currentName = null;
        var dataBuffer = new StringBuilder();

        while (events.Count < expectedCount)
        {
            string? line;
            try
            {
                line = await reader.ReadLineAsync(cts.Token);
            }
            catch (OperationCanceledException) when (allowEarlyClose && events.Count > 0)
            {
                break;
            }

            if (line is null)
            {
                if (allowEarlyClose) break;
                throw new InvalidOperationException(
                    $"SSE stream closed after {events.Count} events; expected {expectedCount}.");
            }

            if (line.Length == 0)
            {
                if (currentName is not null)
                {
                    events.Add(new SseEvent(currentName, dataBuffer.ToString()));
                    currentName = null;
                    dataBuffer.Clear();
                }
                continue;
            }

            if (line.StartsWith("event:", StringComparison.Ordinal))
                currentName = line[6..].Trim();
            else if (line.StartsWith("data:", StringComparison.Ordinal))
                dataBuffer.Append(line[5..].Trim());
        }

        return events;
    }

    #endregion
}
