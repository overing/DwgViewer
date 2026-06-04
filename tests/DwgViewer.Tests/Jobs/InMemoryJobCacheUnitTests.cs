using DwgViewer.Jobs;

namespace DwgViewer.Tests.Jobs;

public sealed class InMemoryJobCacheUnitTests
{
    [Fact(DisplayName = "TryGet:未知 hash → 回 null")]
    public void TryGet_UnknownHash_ReturnsNull()
    {
        var cache = new InMemoryJobCache();
        Assert.Null(cache.TryGet("deadbeef"));
    }

    [Fact(DisplayName = "Set 後 TryGet:回相同 jobId")]
    public void Set_ThenTryGet_ReturnsSameJobId()
    {
        var cache = new InMemoryJobCache();
        var id = Guid.NewGuid();

        cache.Set("hash1", id);

        Assert.Equal(id, cache.TryGet("hash1"));
    }

    [Fact(DisplayName = "Set:同 hash 第二次 → 覆寫前一個 jobId")]
    public void Set_DuplicateHash_Overwrites()
    {
        var cache = new InMemoryJobCache();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        cache.Set("hash1", first);
        cache.Set("hash1", second);

        Assert.Equal(second, cache.TryGet("hash1"));
    }

    [Fact(DisplayName = "Invalidate:移除 hash 映射,TryGet 回 null")]
    public void Invalidate_RemovesMapping()
    {
        var cache = new InMemoryJobCache();
        cache.Set("hash1", Guid.NewGuid());

        cache.Invalidate("hash1");

        Assert.Null(cache.TryGet("hash1"));
    }

    [Fact(DisplayName = "Invalidate:不存在的 hash → 不丟例外")]
    public void Invalidate_UnknownHash_DoesNotThrow()
    {
        var cache = new InMemoryJobCache();
        // No assertion needed; absence of exception is the contract.
        cache.Invalidate("never-set");
    }
}
