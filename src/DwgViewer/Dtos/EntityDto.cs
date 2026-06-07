using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace DwgViewer.Dtos;

[ExcludeFromCodeCoverage(Justification = "單純的資料結構，沒有邏輯需要測試")]
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(LineDto), "line")]
[JsonDerivedType(typeof(PolylineDto), "polyline")]
[JsonDerivedType(typeof(ArcDto), "arc")]
[JsonDerivedType(typeof(CircleDto), "circle")]
[JsonDerivedType(typeof(EllipseDto), "ellipse")]
[JsonDerivedType(typeof(TextDto), "text")]
[JsonDerivedType(typeof(MTextDto), "mtext")]
[JsonDerivedType(typeof(PointDto), "point")]
[JsonDerivedType(typeof(InsertDto), "insert")]
[JsonDerivedType(typeof(SplineDto), "spline")]
[JsonDerivedType(typeof(Solid2DDto), "solid2d")]
[JsonDerivedType(typeof(HatchDto), "hatch")]
[JsonDerivedType(typeof(LeaderDto), "leader")]
public abstract record EntityDto
{
    public required string Layer { get; init; }
    public string? Color { get; init; }
}

[ExcludeFromCodeCoverage(Justification = "單純的資料結構，沒有邏輯需要測試")]
public sealed record LineDto : EntityDto
{
    public required double[] Start { get; init; }
    public required double[] End { get; init; }
}

// StartWidth / EndWidth are *segment* widths attached to the vertex that begins
// the segment. null means "inherit from ConstantWidth"; emitted only when the
// vertex genuinely overrides the polyline-level default, to keep the JSON small.
[ExcludeFromCodeCoverage(Justification = "單純的資料結構，沒有邏輯需要測試")]
public sealed record PolylineVertexDto(
    double[] Point,
    double? Bulge = null,
    double? StartWidth = null,
    double? EndWidth = null);

[ExcludeFromCodeCoverage(Justification = "單純的資料結構，沒有邏輯需要測試")]
public sealed record PolylineDto : EntityDto
{
    public bool Closed { get; init; }
    // Polyline-level default width applied to every segment unless overridden
    // by per-vertex StartWidth / EndWidth. DONUT entities arrive as a closed
    // 2-vertex LWPOLYLINE with bulge=1 and ConstantWidth = ring thickness.
    public double? ConstantWidth { get; init; }
    public required IReadOnlyList<PolylineVertexDto> Vertices { get; init; }
}

[ExcludeFromCodeCoverage(Justification = "單純的資料結構，沒有邏輯需要測試")]
public sealed record ArcDto : EntityDto
{
    public required double[] Center { get; init; }
    public required double Radius { get; init; }
    public required double StartAngle { get; init; }
    public required double EndAngle { get; init; }
}

[ExcludeFromCodeCoverage(Justification = "單純的資料結構，沒有邏輯需要測試")]
public sealed record CircleDto : EntityDto
{
    public required double[] Center { get; init; }
    public required double Radius { get; init; }
}

[ExcludeFromCodeCoverage(Justification = "單純的資料結構，沒有邏輯需要測試")]
public sealed record EllipseDto : EntityDto
{
    public required double[] Center { get; init; }
    public required double[] MajorAxis { get; init; }
    public required double Ratio { get; init; }
    public required double StartAngle { get; init; }
    public required double EndAngle { get; init; }
}

[ExcludeFromCodeCoverage(Justification = "單純的資料結構，沒有邏輯需要測試")]
public sealed record TextDto : EntityDto
{
    public required double[] Position { get; init; }
    public required string Value { get; init; }
    public required double Height { get; init; }
    public double Rotation { get; init; }
    // Horizontal stretch (1.0 = no stretch). DWG TEXT stores it on the entity;
    // tablet-style menu labels use 0.75 to fit compact cells.
    public double WidthFactor { get; init; } = 1.0;
    // Slant in degrees (positive = chars lean right). 0 = upright.
    public double ObliqueAngle { get; init; }
    // Font filename from the entity's TextStyle (e.g. "txt", "romans.shx",
    // "arial.ttf"). Carried through so the renderer can pick a visually close
    // substitute; null when the style is missing or unnamed.
    public string? FontName { get; init; }
    // Horizontal alignment: "left" | "center" | "right" | "aligned" | "middle" | "fit".
    // For anything other than "left", the visual reference point is AlignmentPoint
    // (frontend honours this). Optional — null/omitted means "left".
    public string? HorizontalAlignment { get; init; }
    // Vertical alignment: "baseline" | "bottom" | "middle" | "top".
    // Maps directly to Canvas textBaseline (with "baseline" → "alphabetic").
    public string? VerticalAlignment { get; init; }
    // Secondary reference point used when alignment is non-left. ACadSharp keeps
    // both InsertPoint and AlignmentPoint on the entity; we pass both through
    // because some files leave AlignmentPoint at (0,0) even with H=Left.
    public double[]? AlignmentPoint { get; init; }
}

// Per-line style derived from MText format codes (\L underline, \H{n}x; height
// scale). Only emitted when the MText contains at least one non-default run —
// the renderer falls back to plainText with default styling otherwise.
[ExcludeFromCodeCoverage(Justification = "單純的資料結構，沒有邏輯需要測試")]
public sealed record MTextLineDto
{
    public required string Text { get; init; }
    public bool Underline { get; init; }
    // Multiplier applied to MText.Height for this line (e.g. \H0.6667x; → 0.6667).
    public double HeightScale { get; init; } = 1.0;
}

[ExcludeFromCodeCoverage(Justification = "單純的資料結構，沒有邏輯需要測試")]
public sealed record MTextDto : EntityDto
{
    public required double[] Position { get; init; }
    public required string RawValue { get; init; }
    public required string PlainText { get; init; }
    public required double Height { get; init; }
    public double Rotation { get; init; }
    public double Width { get; init; }
    // MText has no per-entity WidthFactor / ObliqueAngle — both come from the
    // resolved TextStyle. Defaults match the DXF defaults (1.0 / 0.0).
    public double WidthFactor { get; init; } = 1.0;
    public double ObliqueAngle { get; init; }
    public string? FontName { get; init; }
    public string AttachmentPoint { get; init; } = "topLeft";
    // Null when raw value carries no \L / \H{n}x; runs; the renderer then
    // treats PlainText as a single default-styled string.
    public IReadOnlyList<MTextLineDto>? Lines { get; init; }
}

[ExcludeFromCodeCoverage(Justification = "單純的資料結構，沒有邏輯需要測試")]
public sealed record PointDto : EntityDto
{
    public required double[] Position { get; init; }
}

[ExcludeFromCodeCoverage(Justification = "單純的資料結構，沒有邏輯需要測試")]
public sealed record InsertDto : EntityDto
{
    public required string BlockName { get; init; }
    public required double[] Position { get; init; }
    public required double[] Scale { get; init; }
    public double Rotation { get; init; }
}

// Sampled polyline approximation of a SPLINE entity. Wave 1 flattens via FitPoints
// (preferred) or ControlPoints fallback — no NURBS evaluation.
[ExcludeFromCodeCoverage(Justification = "單純的資料結構，沒有邏輯需要測試")]
public sealed record SplineDto : EntityDto
{
    public bool Closed { get; init; }
    public required IReadOnlyList<double[]> Points { get; init; }
}

// 2D SOLID — 3 or 4 corner filled polygon. Note AutoCAD's vertex order is
// FirstCorner, SecondCorner, FourthCorner, ThirdCorner (bowtie quad to outline);
// renderer handles the reordering, mapper preserves DWG order.
[ExcludeFromCodeCoverage(Justification = "單純的資料結構，沒有邏輯需要測試")]
public sealed record Solid2DDto : EntityDto
{
    public required IReadOnlyList<double[]> Corners { get; init; }
}

[ExcludeFromCodeCoverage(Justification = "單純的資料結構，沒有邏輯需要測試")]
public sealed record HatchLoopDto(bool Closed, IReadOnlyList<double[]> Points);

// Hatch — boundary loops flattened to polylines. Wave 2 only outlines; solid
// fill is honoured via IsSolid but pattern hatching is out of scope.
[ExcludeFromCodeCoverage(Justification = "單純的資料結構，沒有邏輯需要測試")]
public sealed record HatchDto : EntityDto
{
    public bool IsSolid { get; init; }
    public string? PatternName { get; init; }
    public required IReadOnlyList<HatchLoopDto> Loops { get; init; }
}

// Leader — single polyline with optional terminating arrowhead at last vertex.
[ExcludeFromCodeCoverage(Justification = "單純的資料結構，沒有邏輯需要測試")]
public sealed record LeaderDto : EntityDto
{
    public required IReadOnlyList<double[]> Vertices { get; init; }
    public bool HasArrow { get; init; }
}
