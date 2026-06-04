using System.Collections.Concurrent;

namespace DwgViewer.Jobs;

// Maps a content hash (SHA256 hex) to the jobId that previously parsed the
// same bytes. Lets the upload endpoint skip the queue when the user re-submits
// the same file (e.g. tab close / refresh / accidental double-click).
public interface IJobCache
{
    Guid? TryGet(string contentHash);
    void Set(string contentHash, Guid jobId);
    void Invalidate(string contentHash);
}

public sealed class InMemoryJobCache : IJobCache
{
    private readonly ConcurrentDictionary<string, Guid> _hashToJob = new(StringComparer.Ordinal);

    public Guid? TryGet(string contentHash)
        => _hashToJob.TryGetValue(contentHash, out var id) ? id : null;

    public void Set(string contentHash, Guid jobId)
        => _hashToJob[contentHash] = jobId;

    public void Invalidate(string contentHash)
        => _hashToJob.TryRemove(contentHash, out _);
}
