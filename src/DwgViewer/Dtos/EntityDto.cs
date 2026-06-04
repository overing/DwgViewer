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

[ExcludeFromCodeCoverage(Justification = "單純的資料結構，沒有邏輯需要測試")]
public sealed record PolylineVertexDto(double[] Point, double? Bulge = null);

[ExcludeFromCodeCoverage(Justification = "單純的資料結構，沒有邏輯需要測試")]
public sealed record PolylineDto : EntityDto
{
    public bool Closed { get; init; }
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
    public string AttachmentPoint { get; init; } = "topLeft";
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
