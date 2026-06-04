using System.Threading.Channels;
using DwgViewer.Dtos;
using DwgViewer.Errors;
using DwgViewer.Jobs;
using DwgViewer.Mapping;
using DwgViewer.Tests.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace DwgViewer.Tests.Jobs;

public sealed class DwgParseWorkerUnitTests
{
    [Fact(DisplayName = "成功路徑:job 狀態依序轉換並按順序 publish 事件")]
    public async Task SuccessPath_Transitions_Job_And_Publishes_In_Order()
    {
        // Arrange
        var jobId = Guid.NewGuid();
        var tempPath = CreateTempFile();
        try
        {
            var mapper = Substitute.For<IDwgMapper>();
            var dto = ApiTestFactory.TrivialDto();
            mapper.Map(tempPath, Arg.Any<IProgress<MapperProgress>>()).Returns(dto);

            var store = Substitute.For<IJobStore>();
            var bus = Substitute.For<IJobEventBus>();
            var completed = new TaskCompletionSource();
            bus.When(b => b.Complete(jobId)).Do(_ => completed.TrySetResult());

            using var sp = BuildScopeFactory(mapper);
            var channel = Channel.CreateUnbounded<DwgJob>();
            var worker = new DwgParseWorker(channel.Reader, sp.GetRequiredService<IServiceScopeFactory>(),
                store, bus, new InMemoryJobCache(), NullLogger<DwgParseWorker>.Instance);

            await channel.Writer.WriteAsync(new DwgJob(jobId, tempPath, "x.dwg"));

            // Act
            using var cts = new CancellationTokenSource();
            await worker.StartAsync(cts.Token);
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(2));
            cts.Cancel();
            await worker.StopAsync(CancellationToken.None);

            // Assert: order of interactions
            Received.InOrder(() =>
            {
                store.TryUpdate(jobId, Arg.Any<Action<JobState>>());                          // → Running
                bus.Publish(jobId, Arg.Is<JobEvent>(e => e.Name == "progress"));
                mapper.Map(tempPath, Arg.Any<IProgress<MapperProgress>>());
                store.TryUpdate(jobId, Arg.Any<Action<JobState>>());                          // → Succeeded
                bus.Publish(jobId, Arg.Is<JobEvent>(e => e.Name == "done"));
                bus.Complete(jobId);
            });

            // Assert: applied state mutations cumulatively produce Succeeded
            var states = JobStateProbes.AllUpdatesApplied(store, jobId);
            Assert.Contains(states, s => s.Status == JobStatus.Running && s.Phase == "reading-header");
            var final = JobStateProbes.LastUpdateApplied(store, jobId);
            Assert.NotNull(final);
            Assert.Equal(JobStatus.Succeeded, final!.Status);
            Assert.Equal(1.0, final.Progress);
            Assert.Equal("done", final.Phase);
            Assert.Same(dto, final.Result);
        }
        finally
        {
            File.Delete(tempPath);
        }
    }

    [Fact(DisplayName = "mapper 丟例外:job 轉 Failed 並 publish failed 事件")]
    public async Task MapperThrows_TransitionsToFailed_And_PublishesFailed()
    {
        // Arrange
        var jobId = Guid.NewGuid();
        var tempPath = CreateTempFile();
        try
        {
            var mapper = Substitute.For<IDwgMapper>();
            mapper.Map(Arg.Any<string>(), Arg.Any<IProgress<MapperProgress>>())
                .Throws(new InvalidOperationException("boom"));

            var store = Substitute.For<IJobStore>();
            var bus = Substitute.For<IJobEventBus>();
            var completed = new TaskCompletionSource();
            bus.When(b => b.Complete(jobId)).Do(_ => completed.TrySetResult());

            using var sp = BuildScopeFactory(mapper);
            var channel = Channel.CreateUnbounded<DwgJob>();
            var worker = new DwgParseWorker(channel.Reader, sp.GetRequiredService<IServiceScopeFactory>(),
                store, bus, new InMemoryJobCache(), NullLogger<DwgParseWorker>.Instance);

            await channel.Writer.WriteAsync(new DwgJob(jobId, tempPath, "x.dwg"));

            // Act
            using var cts = new CancellationTokenSource();
            await worker.StartAsync(cts.Token);
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(2));
            cts.Cancel();
            await worker.StopAsync(CancellationToken.None);

            // Assert: a "failed" event was published and complete still called
            bus.Received().Publish(jobId, Arg.Is<JobEvent>(e => e.Name == "failed"));
            bus.Received().Complete(jobId);

            var final = JobStateProbes.LastUpdateApplied(store, jobId);
            Assert.NotNull(final);
            Assert.Equal(JobStatus.Failed, final!.Status);
            Assert.NotNull(final.Error);
            Assert.Equal(ErrorCode.PARSE_FAILED, final.Error!.Code);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact(DisplayName = "成功完成後:暫存檔被刪除")]
    public async Task TempFile_IsDeleted_AfterSuccessfulRun()
    {
        // Arrange
        var jobId = Guid.NewGuid();
        var tempPath = CreateTempFile();

        var mapper = Substitute.For<IDwgMapper>();
        mapper.Map(Arg.Any<string>(), Arg.Any<IProgress<MapperProgress>>())
            .Returns(ApiTestFactory.TrivialDto());

        var store = Substitute.For<IJobStore>();
        var bus = Substitute.For<IJobEventBus>();
        var completed = new TaskCompletionSource();
        bus.When(b => b.Complete(jobId)).Do(_ => completed.TrySetResult());

        using var sp = BuildScopeFactory(mapper);
        var channel = Channel.CreateUnbounded<DwgJob>();
        var worker = new DwgParseWorker(channel.Reader, sp.GetRequiredService<IServiceScopeFactory>(),
            store, bus, new InMemoryJobCache(), NullLogger<DwgParseWorker>.Instance);

        await channel.Writer.WriteAsync(new DwgJob(jobId, tempPath, "x.dwg"));

        // Act
        using var cts = new CancellationTokenSource();
        await worker.StartAsync(cts.Token);
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        // Give the finally block a moment to run after Complete signals
        await WaitUntilAsync(() => !File.Exists(tempPath), TimeSpan.FromSeconds(2));
        cts.Cancel();
        await worker.StopAsync(CancellationToken.None);

        // Assert
        Assert.False(File.Exists(tempPath));
    }

    [Fact(DisplayName = "mapper 丟例外時:暫存檔仍被刪除")]
    public async Task TempFile_IsDeleted_EvenWhenMapperThrows()
    {
        // Arrange
        var jobId = Guid.NewGuid();
        var tempPath = CreateTempFile();

        var mapper = Substitute.For<IDwgMapper>();
        mapper.Map(Arg.Any<string>(), Arg.Any<IProgress<MapperProgress>>())
            .Throws(new InvalidOperationException("boom"));

        var store = Substitute.For<IJobStore>();
        var bus = Substitute.For<IJobEventBus>();
        var completed = new TaskCompletionSource();
        bus.When(b => b.Complete(jobId)).Do(_ => completed.TrySetResult());

        using var sp = BuildScopeFactory(mapper);
        var channel = Channel.CreateUnbounded<DwgJob>();
        var worker = new DwgParseWorker(channel.Reader, sp.GetRequiredService<IServiceScopeFactory>(),
            store, bus, new InMemoryJobCache(), NullLogger<DwgParseWorker>.Instance);

        await channel.Writer.WriteAsync(new DwgJob(jobId, tempPath, "x.dwg"));

        // Act
        using var cts = new CancellationTokenSource();
        await worker.StartAsync(cts.Token);
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() => !File.Exists(tempPath), TimeSpan.FromSeconds(2));
        cts.Cancel();
        await worker.StopAsync(CancellationToken.None);

        // Assert
        Assert.False(File.Exists(tempPath));
    }

    [Fact(DisplayName = "多個 job:依入佇列順序處理")]
    public async Task MultipleJobs_AreProcessed_InEnqueueOrder()
    {
        // Arrange
        var ids = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToList();
        var paths = ids.Select(_ => CreateTempFile()).ToList();
        try
        {
            var mapper = Substitute.For<IDwgMapper>();
            mapper.Map(Arg.Any<string>(), Arg.Any<IProgress<MapperProgress>>())
                .Returns(ApiTestFactory.TrivialDto());

            var store = Substitute.For<IJobStore>();
            var bus = Substitute.For<IJobEventBus>();
            int completes = 0;
            var allDone = new TaskCompletionSource();
            bus.When(b => b.Complete(Arg.Any<Guid>())).Do(_ =>
            {
                if (Interlocked.Increment(ref completes) == ids.Count)
                    allDone.TrySetResult();
            });

            using var sp = BuildScopeFactory(mapper);
            var channel = Channel.CreateUnbounded<DwgJob>();
            var worker = new DwgParseWorker(channel.Reader, sp.GetRequiredService<IServiceScopeFactory>(),
                store, bus, new InMemoryJobCache(), NullLogger<DwgParseWorker>.Instance);

            for (int i = 0; i < ids.Count; i++)
                await channel.Writer.WriteAsync(new DwgJob(ids[i], paths[i], $"x{i}.dwg"));

            // Act
            using var cts = new CancellationTokenSource();
            await worker.StartAsync(cts.Token);
            await allDone.Task.WaitAsync(TimeSpan.FromSeconds(3));
            cts.Cancel();
            await worker.StopAsync(CancellationToken.None);

            // Assert: mapper called once per job, in enqueue order
            Received.InOrder(() =>
            {
                mapper.Map(paths[0], Arg.Any<IProgress<MapperProgress>>());
                mapper.Map(paths[1], Arg.Any<IProgress<MapperProgress>>());
                mapper.Map(paths[2], Arg.Any<IProgress<MapperProgress>>());
            });
        }
        finally
        {
            foreach (var p in paths) if (File.Exists(p)) File.Delete(p);
        }
    }

    [Fact(DisplayName = "store 丟未處理例外:外層 catch 吞掉並繼續處理下一個 job")]
    public async Task WhenStoreThrowsUnhandled_OuterCatch_SwallowsAndContinuesNextJob()
    {
        // Arrange: store throws on the first TryUpdate for jobA (outside ProcessAsync's
        // inner try/catch), so the only thing that can swallow it is ExecuteAsync's
        // outer catch.  jobB then has to come out the other side intact.
        var jobA = Guid.NewGuid();
        var jobB = Guid.NewGuid();
        var pathA = CreateTempFile();
        var pathB = CreateTempFile();
        try
        {
            var mapper = Substitute.For<IDwgMapper>();
            mapper.Map(Arg.Any<string>(), Arg.Any<IProgress<MapperProgress>>())
                .Returns(ApiTestFactory.TrivialDto());

            var store = Substitute.For<IJobStore>();
            store.TryUpdate(jobA, Arg.Any<Action<JobState>>())
                .Throws(new InvalidOperationException("store explodes on jobA"));
            store.TryUpdate(jobB, Arg.Any<Action<JobState>>()).Returns(true);

            var bus = Substitute.For<IJobEventBus>();
            var jobBDone = new TaskCompletionSource();
            bus.When(b => b.Complete(jobB)).Do(_ => jobBDone.TrySetResult());

            using var sp = BuildScopeFactory(mapper);
            var channel = Channel.CreateUnbounded<DwgJob>();
            var worker = new DwgParseWorker(channel.Reader, sp.GetRequiredService<IServiceScopeFactory>(),
                store, bus, new InMemoryJobCache(), NullLogger<DwgParseWorker>.Instance);

            await channel.Writer.WriteAsync(new DwgJob(jobA, pathA, "a.dwg"));
            await channel.Writer.WriteAsync(new DwgJob(jobB, pathB, "b.dwg"));

            // Act
            using var cts = new CancellationTokenSource();
            await worker.StartAsync(cts.Token);
            await jobBDone.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await WaitUntilAsync(() => !File.Exists(pathA), TimeSpan.FromSeconds(2));
            cts.Cancel();
            await worker.StopAsync(CancellationToken.None);

            // Assert: jobB processed cleanly + jobA's finally still cleaned its temp file
            bus.Received().Complete(jobB);
            bus.Received().Publish(jobB, Arg.Is<JobEvent>(e => e.Name == "done"));
            Assert.False(File.Exists(pathA));
        }
        finally
        {
            if (File.Exists(pathA)) File.Delete(pathA);
            if (File.Exists(pathB)) File.Delete(pathB);
        }
    }

    [Fact(DisplayName = "mapper 回報中段 progress:store 與 bus 都收到對應更新")]
    public async Task WhenMapperReportsProgress_StoreAndBus_ReceiveMidProgress()
    {
        // Arrange
        var jobId = Guid.NewGuid();
        var tempPath = CreateTempFile();
        try
        {
            var dto = ApiTestFactory.TrivialDto();
            var mapper = Substitute.For<IDwgMapper>();
            mapper.Map(tempPath, Arg.Any<IProgress<MapperProgress>>())
                .Returns(callInfo =>
                {
                    var p = callInfo.Arg<IProgress<MapperProgress>>();
                    p.Report(new MapperProgress(0.5, "reading-entities"));
                    return dto;
                });

            var store = Substitute.For<IJobStore>();
            store.TryUpdate(jobId, Arg.Any<Action<JobState>>()).Returns(true);

            var bus = Substitute.For<IJobEventBus>();
            var completed = new TaskCompletionSource();
            bus.When(b => b.Complete(jobId)).Do(_ => completed.TrySetResult());

            using var sp = BuildScopeFactory(mapper);
            var channel = Channel.CreateUnbounded<DwgJob>();
            var worker = new DwgParseWorker(channel.Reader, sp.GetRequiredService<IServiceScopeFactory>(),
                store, bus, new InMemoryJobCache(), NullLogger<DwgParseWorker>.Instance);

            await channel.Writer.WriteAsync(new DwgJob(jobId, tempPath, "x.dwg"));

            // Act
            using var cts = new CancellationTokenSource();
            await worker.StartAsync(cts.Token);
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(2));
            // Progress<T> 把 callback 排到 ThreadPool;Complete 已發但 lambda 可能還沒跑完
            await WaitUntilAsync(
                () => JobStateProbes.AllUpdatesApplied(store, jobId)
                    .Any(s => s.Phase == "reading-entities" && Math.Abs(s.Progress - 0.5) < 1e-9),
                TimeSpan.FromSeconds(2));
            cts.Cancel();
            await worker.StopAsync(CancellationToken.None);

            // Assert: 中段 store 更新 + 中段 bus progress 事件都到位
            var states = JobStateProbes.AllUpdatesApplied(store, jobId);
            Assert.Contains(states, s => s.Phase == "reading-entities" && Math.Abs(s.Progress - 0.5) < 1e-9);

            var progressPublishCount = bus.ReceivedCalls()
                .Where(c => c.GetMethodInfo().Name == nameof(IJobEventBus.Publish))
                .Select(c => (JobEvent)c.GetArguments()[1]!)
                .Count(e => e.Name == "progress");
            // 起手 reading-header 一筆 + mapper 報的 reading-entities 一筆 = 2
            Assert.Equal(2, progressPublishCount);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    private static string CreateTempFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"dwgviewer-test-{Guid.NewGuid():N}.dwg");
        File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
        return path;
    }

    /// <summary>
    /// Builds a minimal DI ServiceProvider whose scope yields the supplied mapper.
    /// Worker calls scope.ServiceProvider.GetRequiredService&lt;IDwgMapper&gt;().
    /// </summary>
    private static ServiceProvider BuildScopeFactory(IDwgMapper mapper)
    {
        return new ServiceCollection()
            .AddScoped(_ => mapper)
            .BuildServiceProvider();
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (predicate()) return;
            await Task.Delay(20);
        }
    }
}
