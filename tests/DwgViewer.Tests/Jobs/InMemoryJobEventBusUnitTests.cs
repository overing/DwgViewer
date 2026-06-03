using DwgViewer.Errors;
using DwgViewer.Jobs;

namespace DwgViewer.Tests.Jobs;

public sealed class InMemoryJobEventBusUnitTests
{
    [Fact(DisplayName = "訂閱後 Publish:訂閱者收到所有事件")]
    public async Task Subscriber_ReceivesEvents_PublishedAfterSubscribe()
    {
        // Arrange
        var bus = new InMemoryJobEventBus();
        var id = Guid.NewGuid();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var subscribeStarted = new TaskCompletionSource();

        var collectTask = Task.Run(async () =>
        {
            var events = new List<JobEvent>();
            await foreach (var evt in bus.Subscribe(id, cts.Token))
            {
                events.Add(evt);
                if (events.Count == 1) subscribeStarted.TrySetResult();
                if (evt.Name == "done") break;
            }
            return events;
        });

        // Wait until the subscriber has registered its channel.
        // bus.Subscribe yields once it has added the channel to the bag.
        // Without a robust signal, we publish + briefly retry to defeat the
        // race window; the first publish doubles as the "first event received" probe.
        await WaitUntilAsync(() => HasSubscribers(bus, id),
            TimeSpan.FromMilliseconds(500));

        // Act
        bus.Publish(id, JobEvents.Progress(0.30, "reading-blocks"));
        bus.Publish(id, JobEvents.Progress(0.75, "reading-entities"));
        bus.Publish(id, JobEvents.Done($"/api/jobs/{id}/result"));

        // Assert
        var events = await collectTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(3, events.Count);
        Assert.Equal("progress", events[0].Name);
        Assert.Equal("progress", events[1].Name);
        Assert.Equal("done", events[2].Name);
    }

    [Fact(DisplayName = "多訂閱者:每個都收到完整事件序列")]
    public async Task MultipleSubscribers_EachReceiveFullSequence()
    {
        // Arrange
        var bus = new InMemoryJobEventBus();
        var id = Guid.NewGuid();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        async Task<List<JobEvent>> Subscribe()
        {
            var events = new List<JobEvent>();
            await foreach (var evt in bus.Subscribe(id, cts.Token))
            {
                events.Add(evt);
                if (evt.Name == "done") break;
            }
            return events;
        }

        var t1 = Task.Run(Subscribe);
        var t2 = Task.Run(Subscribe);

        await WaitUntilAsync(() => SubscriberCount(bus, id) == 2,
            TimeSpan.FromMilliseconds(500));

        // Act
        bus.Publish(id, JobEvents.Progress(0.5, "running"));
        bus.Publish(id, JobEvents.Done($"/api/jobs/{id}/result"));

        // Assert
        var r1 = await t1.WaitAsync(TimeSpan.FromSeconds(2));
        var r2 = await t2.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(new[] { "progress", "done" }, r1.Select(e => e.Name).ToArray());
        Assert.Equal(new[] { "progress", "done" }, r2.Select(e => e.Name).ToArray());
    }

    [Fact(DisplayName = "Publish:無訂閱者 → noop 不丟例外")]
    public void Publish_WithNoSubscribers_IsNoOpAndDoesNotThrow()
    {
        // Arrange
        var bus = new InMemoryJobEventBus();
        var id = Guid.NewGuid();

        // Act + Assert (no exception)
        bus.Publish(id, JobEvents.Progress(0.1, "queued"));
    }

    [Fact(DisplayName = "Complete:結束所有訂閱者的 enumerator")]
    public async Task Complete_TerminatesAllSubscribers()
    {
        // Arrange
        var bus = new InMemoryJobEventBus();
        var id = Guid.NewGuid();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        async Task<int> Subscribe()
        {
            int count = 0;
            await foreach (var _ in bus.Subscribe(id, cts.Token)) count++;
            return count;
        }

        var t1 = Task.Run(Subscribe);
        var t2 = Task.Run(Subscribe);

        await WaitUntilAsync(() => SubscriberCount(bus, id) == 2,
            TimeSpan.FromMilliseconds(500));

        // Act
        bus.Complete(id);

        // Assert: both subscribers' enumerators finish naturally
        Assert.Equal(0, await t1.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(0, await t2.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact(DisplayName = "訂閱者 cancel:丟 OperationCanceled,其他訂閱者不受影響")]
    public async Task SubscriberCancellation_ThrowsOperationCanceled_WithoutAffectingOthers()
    {
        // Arrange
        var bus = new InMemoryJobEventBus();
        var id = Guid.NewGuid();
        using var doomed = new CancellationTokenSource();
        using var survivorCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var survivorEvents = new List<JobEvent>();

        var doomedTask = Task.Run(async () =>
        {
            await foreach (var _ in bus.Subscribe(id, doomed.Token)) { }
        });

        var survivorTask = Task.Run(async () =>
        {
            await foreach (var evt in bus.Subscribe(id, survivorCts.Token))
            {
                survivorEvents.Add(evt);
                if (evt.Name == "done") break;
            }
        });

        await WaitUntilAsync(() => SubscriberCount(bus, id) == 2,
            TimeSpan.FromMilliseconds(500));

        // Act
        doomed.Cancel();
        bus.Publish(id, JobEvents.Done($"/api/jobs/{id}/result"));

        // Assert
        await Assert.ThrowsAsync<OperationCanceledException>(
            () => doomedTask.WaitAsync(TimeSpan.FromSeconds(2)));
        await survivorTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Single(survivorEvents);
        Assert.Equal("done", survivorEvents[0].Name);
    }

    [Fact(DisplayName = "Publish 早於 Subscribe:事件被丟棄(現行 race 行為)")]
    public async Task Publish_BeforeSubscribe_IsDropped()
    {
        // 文件化現行 race window 行為(docs/04 §5 案例最後一條):
        // SSE endpoint 在 status 檢查 → bus.Subscribe 之間若 worker 已 Publish,
        // 訂閱者收不到該事件。此測試鎖定現況,日後修 race 時同步調整。

        // Arrange
        var bus = new InMemoryJobEventBus();
        var id = Guid.NewGuid();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        // Act: publish first, then subscribe
        bus.Publish(id, JobEvents.Progress(0.5, "missed"));

        var collectTask = Task.Run(async () =>
        {
            var events = new List<JobEvent>();
            try
            {
                await foreach (var evt in bus.Subscribe(id, cts.Token))
                    events.Add(evt);
            }
            catch (OperationCanceledException) { /* expected when timeout fires */ }
            return events;
        });

        var events = await collectTask;

        // Assert
        Assert.Empty(events);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (predicate()) return;
            await Task.Delay(10);
        }
    }

    /// <summary>Reflects into the bus to count registered subscribers for a job.</summary>
    private static int SubscriberCount(InMemoryJobEventBus bus, Guid jobId)
    {
        var field = typeof(InMemoryJobEventBus).GetField("_subscribers",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var dict = (System.Collections.IDictionary)field.GetValue(bus)!;
        return dict.Contains(jobId)
            ? ((System.Collections.ICollection)dict[jobId]!).Count
            : 0;
    }

    private static bool HasSubscribers(InMemoryJobEventBus bus, Guid jobId)
        => SubscriberCount(bus, jobId) > 0;
}
