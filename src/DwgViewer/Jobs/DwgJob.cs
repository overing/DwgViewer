using System.Diagnostics.CodeAnalysis;

namespace DwgViewer.Jobs;

[ExcludeFromCodeCoverage(Justification = "單純的資料結構，沒有邏輯需要測試")]
public sealed record DwgJob(
    Guid JobId,
    string TempFilePath,
    string OriginalFileName,
    // SHA256 hex of the uploaded bytes. Used by the worker to populate the
    // result cache once parsing succeeds, so subsequent uploads of the same
    // file can be short-circuited.
    string? ContentHash = null);
