using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using DwgViewer.Errors;

namespace DwgViewer.Jobs;

[ExcludeFromCodeCoverage(Justification = "單純的資料結構，沒有邏輯需要測試")]
public sealed record JobEvent(string Name, object Data);

public static class JobEvents
{
    public static JobEvent Progress(double progress, string? phase)
        => new("progress", new { progress, phase });

    public static JobEvent Done(string resultUrl)
        => new("done", new { resultUrl });

    public static JobEvent Failed(ErrorBody error)
        => new("failed", new { error });

    // Heartbeat factory removed; will be re-introduced when docs/03 §1.2 ✨
    // heartbeat 15s SSE event is actually wired into the SSE endpoint.
}

public interface IJobEventBus
{
    void Publish(Guid jobId, JobEvent evt);
    void Complete(Guid jobId);
    IAsyncEnumerable<JobEvent> Subscribe(Guid jobId, CancellationToken ct);
}

public sealed class InMemoryJobEventBus : IJobEventBus
{
    private readonly ConcurrentDictionary<Guid, ConcurrentBag<Channel<JobEvent>>> _subscribers = new();

    public void Publish(Guid jobId, JobEvent evt)
    {
        if (!_subscribers.TryGetValue(jobId, out var bag)) return;
        foreach (var ch in bag)
        {
            ch.Writer.TryWrite(evt);
        }
    }

    public void Complete(Guid jobId)
    {
        if (!_subscribers.TryRemove(jobId, out var bag)) return;
        foreach (var ch in bag)
        {
            ch.Writer.TryComplete();
        }
    }

    public async IAsyncEnumerable<JobEvent> Subscribe(
        Guid jobId,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var channel = Channel.CreateBounded<JobEvent>(new BoundedChannelOptions(64)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });

        var bag = _subscribers.GetOrAdd(jobId, _ => []);
        bag.Add(channel);

        try
        {
            await foreach (var evt in channel.Reader.ReadAllAsync(ct))
            {
                yield return evt;
            }
        }
        finally
        {
            channel.Writer.TryComplete();
        }
    }
}
