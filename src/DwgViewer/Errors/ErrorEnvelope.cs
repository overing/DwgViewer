using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace DwgViewer.Errors;

[JsonConverter(typeof(JsonStringEnumConverter<ErrorCode>))]
public enum ErrorCode
{
    INVALID_FILE,
    UNSUPPORTED_DWG_VERSION,
    FILE_TOO_LARGE,
    JOB_NOT_FOUND,
    JOB_NOT_READY,
    PARSE_FAILED,
    INTERNAL_ERROR,
}

[ExcludeFromCodeCoverage(Justification = "單純的資料結構，沒有邏輯需要測試")]
public sealed record ErrorEnvelope(ErrorBody Error)
{
    public static ErrorEnvelope Of(ErrorCode code, string message, object? details = null)
        => new(new ErrorBody(code, message, details));
}

[ExcludeFromCodeCoverage(Justification = "單純的資料結構，沒有邏輯需要測試")]
public sealed record ErrorBody(
    ErrorCode Code,
    string Message,
    object? Details = null);
