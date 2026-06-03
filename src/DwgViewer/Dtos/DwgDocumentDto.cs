using System.Diagnostics.CodeAnalysis;

namespace DwgViewer.Dtos;

[ExcludeFromCodeCoverage(Justification = "單純的資料結構，沒有邏輯需要測試")]
public sealed record DwgDocumentDto(
    HeaderDto Header,
    IReadOnlyList<LayerDto> Layers,
    IReadOnlyDictionary<string, BlockDto> Blocks,
    IReadOnlyList<EntityDto> Entities);

[ExcludeFromCodeCoverage(Justification = "單純的資料結構，沒有邏輯需要測試")]
public sealed record HeaderDto(
    string AcVersion,
    string Units,
    BoundingBoxDto BoundingBox);

[ExcludeFromCodeCoverage(Justification = "單純的資料結構，沒有邏輯需要測試")]
public sealed record BoundingBoxDto(double[] Min, double[] Max);

[ExcludeFromCodeCoverage(Justification = "單純的資料結構，沒有邏輯需要測試")]
public sealed record LayerDto(
    string Name,
    string Color,
    string LineType,
    bool Visible);

[ExcludeFromCodeCoverage(Justification = "單純的資料結構，沒有邏輯需要測試")]
public sealed record BlockDto(
    double[] BasePoint,
    IReadOnlyList<EntityDto> Entities,
    bool? Anonymous = null);
