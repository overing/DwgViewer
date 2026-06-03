using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using DwgViewer.Dtos;
using DwgViewer.Errors;

namespace DwgViewer.Jobs;

[JsonConverter(typeof(JsonStringEnumConverter<JobStatus>))]
public enum JobStatus
{
    Queued,
    Running,
    Succeeded,
    Failed,
}

[ExcludeFromCodeCoverage(Justification = "單純的資料結構，沒有邏輯需要測試")]
public sealed class JobState
{
    public required Guid JobId { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public JobStatus Status { get; set; } = JobStatus.Queued;
    public double Progress { get; set; }
    public string? Phase { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DwgDocumentDto? Result { get; set; }
    public ErrorBody? Error { get; set; }

    public string StatusString => Status switch
    {
        JobStatus.Queued => "queued",
        JobStatus.Running => "running",
        JobStatus.Succeeded => "succeeded",
        JobStatus.Failed => "failed",
        _ => throw new InvalidOperationException($"未知的 JobStatus 值: {Status}"),
    };
}
