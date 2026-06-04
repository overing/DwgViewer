using System.Diagnostics.CodeAnalysis;

namespace DwgViewer.Dtos;

[ExcludeFromCodeCoverage(Justification = "單純的資料結構，沒有邏輯需要測試")]
public sealed record DwgDocumentDto(
    HeaderDto Header,
    IReadOnlyList<LayerDto> Layers,
    IReadOnlyDictionary<string, BlockDto> Blocks,
    IReadOnlyList<EntityDto> Entities,
    IReadOnlyDictionary<string, int> Skipped);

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
    bool Visible,
    // DWG lineweight in 1/100 mm (e.g. 25 = 0.25mm). null = ByLayer/Default,
    // frontend should fall back to a viewer default (typically 0.25mm).
    int? LineWeight = null);

[ExcludeFromCodeCoverage(Justification = "單純的資料結構，沒有邏輯需要測試")]
public sealed record BlockDto(
    double[] BasePoint,
    IReadOnlyList<EntityDto> Entities,
    bool? Anonymous = null);
