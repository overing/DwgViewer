using DwgViewer.Jobs;

namespace DwgViewer.Tests.Jobs;

public sealed class InMemoryJobStoreUnitTests
{
    [Fact(DisplayName = "Get:未知 id → 回 null")]
    public void Get_WithUnknownId_ReturnsNull()
    {
        // Arrange
        var store = new InMemoryJobStore();

        // Act
        var result = store.Get(Guid.NewGuid());

        // Assert
        Assert.Null(result);
    }

    [Fact(DisplayName = "Create 後 Get:回同一 instance,UpdatedAt 等於 CreatedAt")]
    public void Create_ThenGet_ReturnsSameInstanceWithUpdatedAtEqualToCreatedAt()
    {
        // Arrange
        var store = new InMemoryJobStore();
        var id = Guid.NewGuid();
        var createdAt = new DateTimeOffset(2026, 6, 3, 10, 0, 0, TimeSpan.FromHours(8));
        var state = new JobState { JobId = id, CreatedAt = createdAt };

        // Act
        store.Create(state);
        var fetched = store.Get(id);

        // Assert
        Assert.Same(state, fetched);
        Assert.Equal(createdAt, fetched!.UpdatedAt);
    }

    [Fact(DisplayName = "TryUpdate:未知 id → 回 false 且 updater 不呼叫")]
    public void TryUpdate_WithUnknownId_ReturnsFalseAndDoesNotInvokeUpdater()
    {
        // Arrange
        var store = new InMemoryJobStore();
        var invoked = false;

        // Act
        var result = store.TryUpdate(Guid.NewGuid(), _ => invoked = true);

        // Assert
        Assert.False(result);
        Assert.False(invoked);
    }

    [Fact(DisplayName = "TryUpdate:存在 id → 套用 updater 並更新 UpdatedAt")]
    public void TryUpdate_WithExistingId_AppliesUpdaterAndBumpsUpdatedAt()
    {
        // Arrange
        var store = new InMemoryJobStore();
        var id = Guid.NewGuid();
        var createdAt = new DateTimeOffset(2026, 6, 3, 10, 0, 0, TimeSpan.FromHours(8));
        store.Create(new JobState { JobId = id, CreatedAt = createdAt });
        var before = DateTimeOffset.UtcNow;

        // Act
        var result = store.TryUpdate(id, s =>
        {
            s.Status = JobStatus.Running;
            s.Phase = "reading-tables";
            s.Progress = 0.4;
        });

        // Assert
        Assert.True(result);
        var fetched = store.Get(id);
        Assert.NotNull(fetched);
        Assert.Equal(JobStatus.Running, fetched!.Status);
        Assert.Equal("reading-tables", fetched.Phase);
        Assert.Equal(0.4, fetched.Progress);
        Assert.True(fetched.UpdatedAt >= before,
            $"UpdatedAt {fetched.UpdatedAt:o} should be >= {before:o}");
    }

    [Fact(DisplayName = "並行 TryUpdate:同 job 在鎖下產生一致的最終 Progress")]
    public async Task ConcurrentTryUpdate_OnSameJob_LeavesConsistentFinalProgress()
    {
        // Arrange
        var store = new InMemoryJobStore();
        var id = Guid.NewGuid();
        store.Create(new JobState { JobId = id, CreatedAt = DateTimeOffset.UnixEpoch });
        const int taskCount = 50;
        const double increment = 0.01;

        // Act: 50 concurrent tasks each add 0.01 to Progress
        var tasks = Enumerable.Range(0, taskCount).Select(_ => Task.Run(() =>
            store.TryUpdate(id, s => s.Progress += increment))).ToArray();
        await Task.WhenAll(tasks);

        // Assert: under the store's lock, every increment must land
        var final = store.Get(id);
        Assert.NotNull(final);
        Assert.Equal(taskCount * increment, final!.Progress, precision: 6);
    }

    [Fact(DisplayName = "Create:相同 id → 覆寫先前狀態(upsert)")]
    public void Create_OnExistingId_OverwritesPriorState()
    {
        // Arrange
        var store = new InMemoryJobStore();
        var id = Guid.NewGuid();
        store.Create(new JobState
        {
            JobId = id,
            CreatedAt = DateTimeOffset.UnixEpoch,
            Status = JobStatus.Succeeded,
        });
        var replacement = new JobState
        {
            JobId = id,
            CreatedAt = new DateTimeOffset(2026, 6, 3, 0, 0, 0, TimeSpan.Zero),
            Status = JobStatus.Queued,
        };

        // Act
        store.Create(replacement);

        // Assert: documents current behaviour — Create acts as upsert (last writer wins).
        // Tests should not depend on this behaviour; lock it down so a future
        // hardening (e.g. throwing on duplicate id) is visible as a contract change.
        Assert.Same(replacement, store.Get(id));
    }

    [Fact(DisplayName = "PurgeOlderThan:移除 UpdatedAt < cutoff 的 job,保留較新")]
    public void PurgeOlderThan_RemovesStaleAndKeepsFresh()
    {
        // Arrange
        var store = new InMemoryJobStore();
        var oldId = Guid.NewGuid();
        var freshId = Guid.NewGuid();
        var baseTime = new DateTimeOffset(2026, 6, 3, 12, 0, 0, TimeSpan.Zero);
        store.Create(new JobState { JobId = oldId, CreatedAt = baseTime, Status = JobStatus.Succeeded });
        store.Create(new JobState { JobId = freshId, CreatedAt = baseTime.AddMinutes(45), Status = JobStatus.Queued });

        // Act: cutoff at +30min — old job is older, fresh job is newer.
        var cutoff = baseTime.AddMinutes(30);
        var purged = store.PurgeOlderThan(cutoff);

        // Assert
        Assert.Equal(1, purged);
        Assert.Null(store.Get(oldId));
        Assert.NotNull(store.Get(freshId));
    }

    [Fact(DisplayName = "PurgeOlderThan:cutoff 在所有 job 之前 → 不移除任何")]
    public void PurgeOlderThan_FutureCutoff_RemovesNothing()
    {
        var store = new InMemoryJobStore();
        var id = Guid.NewGuid();
        store.Create(new JobState { JobId = id, CreatedAt = DateTimeOffset.UtcNow, Status = JobStatus.Queued });

        var purged = store.PurgeOlderThan(DateTimeOffset.UnixEpoch);

        Assert.Equal(0, purged);
        Assert.NotNull(store.Get(id));
    }
}
