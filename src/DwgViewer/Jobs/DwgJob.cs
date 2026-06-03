using System.Diagnostics.CodeAnalysis;

namespace DwgViewer.Jobs;

[ExcludeFromCodeCoverage(Justification = "單純的資料結構，沒有邏輯需要測試")]
public sealed record DwgJob(Guid JobId, string TempFilePath, string OriginalFileName);
