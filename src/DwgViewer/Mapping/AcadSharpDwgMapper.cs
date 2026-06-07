using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using ACadSharp;
using ACadSharp.Entities;
using ACadSharp.IO;
using ACadSharp.Tables;
using ACadSharp.Types.Units;
using CSMath;
using DwgViewer.Dtos;

namespace DwgViewer.Mapping;

public sealed class AcadSharpDwgMapper(ILogger<AcadSharpDwgMapper> log) : IDwgMapper
{
    private static readonly string[] _ignorableMessageKeywords =
    {
        "ACDB_DYNAMICBLOCKPURGEPREVENTER_VERSION",
        "BLOCKALIGNMENTPARAMETER",
        "BLOCKALIGNMENTGRIP",
    };

    public DwgDocumentDto Map(string dwgFilePath, IProgress<MapperProgress> progress)
    {
        progress.Report(new(0.10, "reading-header"));

        var doc = DwgReader.Read(dwgFilePath, notification: (_, e) => HandleNotification(e));

        progress.Report(new(0.40, "reading-tables"));
        var acVersion = doc.Header.Version.ToString();
        var units = MapUnits(doc.Header.InsUnits);
        var layers = doc.Layers.Select(MapLayer).ToList();

        var skipped = new Dictionary<string, int>(StringComparer.Ordinal);

        progress.Report(new(0.55, "reading-blocks"));
        var blocks = doc.BlockRecords
            .Where(b => !IsLayoutBlock(b.Name))
            .ToDictionary(b => b.Name, b => MapBlock(b, skipped));

        progress.Report(new(0.75, "reading-entities"));
        var entities = doc.Entities
            .SelectMany(e => EmitEntityWithAttachments(e, skipped))
            .ToList();

        progress.Report(new(0.92, "serializing"));
        var bbox = ComputeBoundingBox(doc.Entities);

        progress.Report(new(1.0, "done"));

        return new DwgDocumentDto(
            new HeaderDto(acVersion, units, bbox),
            layers,
            blocks,
            entities,
            skipped);
    }

    internal void HandleNotification(NotificationEventArgs e)
    {
        if (e.NotificationType == NotificationType.None) return;
        if (_ignorableMessageKeywords.Any(k => e.Message?.Contains(k, StringComparison.Ordinal) == true)) return;

        var logLevel = e.NotificationType switch
        {
            NotificationType.Error => LogLevel.Warning,
            NotificationType.NotSupported => LogLevel.Information,
            NotificationType.NotImplemented => LogLevel.Debug,
            _ => LogLevel.Debug,
        };
        log.LogAcadNotification(logLevel, e.NotificationType, e.Message);
    }

    private static bool IsLayoutBlock(string name)
        => name.StartsWith("*Model_Space", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("*Paper_Space", StringComparison.OrdinalIgnoreCase);

    internal static string MapUnits(UnitsType u) => u switch
    {
        UnitsType.Millimeters => "mm",
        UnitsType.Centimeters => "cm",
        UnitsType.Meters => "m",
        UnitsType.Inches => "inch",
        UnitsType.Feet => "foot",
        _ => "unitless",
    };

    internal static LayerDto MapLayer(Layer layer)
    {
        var color = ToHexColor(layer.Color) ?? "#FFFFFF";
        var visible = layer.IsOn && !layer.Flags.HasFlag(LayerFlags.Frozen);
        return new LayerDto(
            layer.Name,
            color,
            layer.LineType?.Name ?? "Continuous",
            visible,
            ToLineWeightHundredthsMm(layer.LineWeight));
    }

    // ACadSharp's LineWeightType enum carries DWG raw values:
    // - ByLayer (-1), ByBlock (-2), Default (-3) → null (frontend uses default)
    // - 0 ~ 211 → that many 1/100 mm (e.g. 25 = 0.25mm)
    internal static int? ToLineWeightHundredthsMm(LineWeightType lw)
    {
        var raw = (int)lw;
        return raw < 0 ? null : raw;
    }

    private BlockDto MapBlock(BlockRecord b, Dictionary<string, int> skipped)
    {
        var basePoint = XyToArray(b.BlockEntity.BasePoint);
        var entities = b.Entities
            .SelectMany(e => EmitEntityWithAttachments(e, skipped))
            .ToList();
        return new BlockDto(basePoint, entities, b.IsAnonymous ? true : null);
    }

    // Walks one source Entity into 1..N output DTOs.
    // - INSERT.Attributes are WCS-positioned text that lives outside the
    //   BlockRecord and must be emitted alongside the INSERT itself.
    // - Mesh family (Mesh / PolyfaceMesh / PolygonMesh) decomposes into many
    //   projected polyline edges; emit them as separate PolylineDto entries.
    private IEnumerable<EntityDto> EmitEntityWithAttachments(Entity e, Dictionary<string, int> skipped)
    {
        switch (e)
        {
            case Mesh mesh:
                foreach (var dto in MapMeshAsPolylines(mesh)) yield return dto;
                yield break;
            case PolyfaceMesh pfm:
                foreach (var dto in MapPolyfaceMeshAsPolylines(pfm)) yield return dto;
                yield break;
            case PolygonMesh polym:
                foreach (var dto in MapPolygonMeshAsPolylines(polym)) yield return dto;
                yield break;
            case Dimension dim:
                var dimEmitted = false;
                foreach (var dto in EmitDimension(dim))
                {
                    dimEmitted = true;
                    yield return dto;
                }
                if (!dimEmitted) IncrementSkipped(skipped, dim.GetType().Name);
                yield break;
            case MultiLeader ml:
                var mlEmitted = false;
                foreach (var dto in EmitMultiLeader(ml))
                {
                    mlEmitted = true;
                    yield return dto;
                }
                if (!mlEmitted) IncrementSkipped(skipped, nameof(MultiLeader));
                yield break;
            case RasterImage ri:
                var riEmitted = false;
                foreach (var dto in EmitRasterImagePlaceholder(ri))
                {
                    riEmitted = true;
                    yield return dto;
                }
                if (!riEmitted) IncrementSkipped(skipped, nameof(RasterImage));
                yield break;
        }

        var primary = MapEntityOrNull(e, skipped);
        if (primary is not null) yield return primary;

        if (e is Insert ins && ins.HasAttributes)
        {
            foreach (var attr in ins.Attributes)
            {
                var mapped = MapEntityOrNull(attr, skipped);
                if (mapped is not null) yield return mapped;
            }
        }
    }

    private static IEnumerable<EntityDto> EmitDimension(Dimension d)
    {
        // Primary: Insert into the cached *D### block (full geometry).
        var primary = MapDimensionAsInsert(d);
        if (primary is not null)
        {
            yield return primary;
            yield break;
        }

        // Fallback: synthesise a measurement line + its label text.
        var line = TryBuildDimensionFallback(d);
        if (line is not null) yield return line;

        var label = TryBuildDimensionLabel(d);
        if (label is not null) yield return label;
    }

    // RasterImage references an external file (ImageDefinition.FileName) — the
    // bitmap bytes are NOT embedded in the DWG, so a web service can never
    // resolve the user's local path. Best we can do is render a placeholder
    // rectangle outlining where the image *would* go, with the filename as
    // a label so the user understands what's missing.
    private static IEnumerable<EntityDto> EmitRasterImagePlaceholder(RasterImage r)
    {
        var o = r.InsertPoint;
        var u = r.UVector;
        var v = r.VVector;
        var sx = r.Size.X;
        var sy = r.Size.Y;
        if (!double.IsFinite(sx) || !double.IsFinite(sy) || sx <= 0 || sy <= 0)
            yield break;

        var layer = r.Layer.Name;
        var color = ToHexColor(r.Color);
        yield return new PolylineDto
        {
            Layer = layer,
            Color = color,
            Closed = true,
            Vertices = new List<PolylineVertexDto>
            {
                new(new[] { o.X, o.Y }, null),
                new(new[] { o.X + u.X * sx, o.Y + u.Y * sx }, null),
                new(new[] { o.X + u.X * sx + v.X * sy, o.Y + u.Y * sx + v.Y * sy }, null),
                new(new[] { o.X + v.X * sy, o.Y + v.Y * sy }, null),
            },
        };

        var fileName = r.Definition?.FileName;
        if (!string.IsNullOrEmpty(fileName))
        {
            // Centered text using bounding-box midpoint of the four corners.
            var cx = o.X + (u.X * sx + v.X * sy) / 2.0;
            var cy = o.Y + (u.Y * sx + v.Y * sy) / 2.0;
            var label = $"[圖檔: {System.IO.Path.GetFileName(fileName)}]";
            // Sized at 5% of the smaller dim — keeps the label readable at fit-to-view.
            var height = Math.Min(sx, sy) * 0.05;
            yield return new TextDto
            {
                Layer = layer,
                Color = color,
                Position = new[] { cx, cy },
                Value = label,
                Height = height > 0 ? height : 2.5,
                Rotation = 0,
            };
        }
    }

    // MultiLeader carries its full geometry inside ContextData (leader lines +
    // text label + optional content block). Emit each available piece.
    private static IEnumerable<EntityDto> EmitMultiLeader(MultiLeader ml)
    {
        var ctx = ml.ContextData;
        if (ctx is null) yield break;

        var layer = ml.Layer.Name;
        var color = ToHexColor(ml.Color);

        // Leader lines: each LeaderRoot has Lines, each Line has Points.
        foreach (var root in ctx.LeaderRoots)
        {
            foreach (var line in root.Lines)
            {
                var pts = line.Points;
                if (pts is null || pts.Count < 2) continue;
                yield return new PolylineDto
                {
                    Layer = layer,
                    Color = color,
                    Closed = false,
                    Vertices = pts
                        .Where(IsFinitePoint)
                        .Select(p => new PolylineVertexDto(XyToArray(p), null))
                        .ToList(),
                };
            }
        }

        // Optional content block (e.g. callout symbol).
        if (ctx.BlockContent is not null && !string.IsNullOrEmpty(ctx.BlockContent.Name))
        {
            yield return new InsertDto
            {
                Layer = layer,
                Color = color,
                BlockName = ctx.BlockContent.Name,
                Position = XyToArray(ctx.BlockContentLocation),
                Scale = new[] { ctx.BlockContentScale.X, ctx.BlockContentScale.Y, ctx.BlockContentScale.Z },
                Rotation = RadToDeg(ctx.BlockContentRotation),
            };
        }

        // Text label.
        if (!string.IsNullOrEmpty(ctx.TextLabel) && IsFinitePoint(ctx.TextLocation))
        {
            yield return new TextDto
            {
                Layer = layer,
                Color = color,
                Position = XyToArray(ctx.TextLocation),
                Value = ctx.TextLabel,
                Height = ctx.TextHeight > 0 ? ctx.TextHeight : 2.5,
                Rotation = RadToDeg(ctx.TextRotation),
            };
        }
    }

    private static TextDto? TryBuildDimensionLabel(Dimension d)
    {
        var text = d.Text;
        if (string.IsNullOrEmpty(text)) return null;
        var pos = d.TextMiddlePoint;
        if (!IsFinitePoint(pos)) return null;
        return new TextDto
        {
            Layer = d.Layer.Name,
            Color = ToHexColor(d.Color),
            Position = XyToArray(pos),
            Value = text,
            Height = d.Style?.TextHeight is > 0 ? d.Style.TextHeight : 2.5,
            Rotation = RadToDeg(d.TextRotation),
        };
    }

    [ExcludeFromCodeCoverage(Justification = "Try 包裝;dispatch 邏輯在 MapEntityCore,catch 為防禦性無法重現")]
    private EntityDto? MapEntityOrNull(Entity entity, Dictionary<string, int> skipped)
    {
        try
        {
            var mapped = MapEntityCore(entity);
            if (mapped is null) IncrementSkipped(skipped, entity.GetType().Name);
            return mapped;
        }
        catch (Exception ex)
        {
            log.LogSkipUnmappableEntity(LogLevel.Debug, entity.GetType().Name, ex);
            IncrementSkipped(skipped, entity.GetType().Name);
            return null;
        }
    }

    private static void IncrementSkipped(Dictionary<string, int> skipped, string typeName)
    {
        skipped[typeName] = skipped.TryGetValue(typeName, out var n) ? n + 1 : 1;
    }

    private static EntityDto? MapEntityCore(Entity entity) => entity switch
    {
        Arc arc => MapArc(arc),
        Circle circle => MapCircle(circle),
        Ellipse ellipse => MapEllipse(ellipse),
        Line line => MapLine(line),
        LwPolyline lwp => MapLwPolyline(lwp),
        Polyline2D p2 => MapPolyline2D(p2),
        Polyline3D p3 => MapPolyline3D(p3),
        Spline spline => MapSpline(spline),
        Solid solid => MapSolid2D(solid),
        Face3D face => MapFace3D(face),
        Hatch hatch => MapHatch(hatch),
        Leader leader => MapLeader(leader),
        MLine mline => MapMLine(mline),
        XLine xline => MapXLine(xline),
        Ray ray => MapRay(ray),
        Wipeout wipe => MapWipeout(wipe),
        Viewport vp => MapViewport(vp),
        // AttributeBase (TextEntity subclass) renders identically to text;
        // Insert.Attributes are expanded separately in EmitAttachments.
        AttributeBase attr => MapAttribute(attr),
        // Tolerance lacks the `Block` cache that Dimensions have — render the
        // feature-control text at its insertion point as a minimal fallback.
        Tolerance tol => MapTolerance(tol),
        // AEC Wall — project the centerline + width offsets onto XY.
        ACadSharp.Entities.AecObjects.Wall wall => MapAecWall(wall),
        // Dimension is handled by EmitEntityWithAttachments so that a fallback
        // can yield both a measurement line AND its label text.
        MText mtext => MapMText(mtext),
        TextEntity text => MapText(text),
        Point pt => MapPoint(pt),
        Insert ins => MapInsert(ins),
        _ => null,
    };

    private static LineDto MapLine(Line l) => new()
    {
        Layer = l.Layer.Name,
        Color = ToHexColor(l.Color),
        Start = XyToArray(l.StartPoint),
        End = XyToArray(l.EndPoint),
    };

    internal static PolylineDto MapLwPolyline(LwPolyline lwp) => new()
    {
        Layer = lwp.Layer.Name,
        Color = ToHexColor(lwp.Color),
        Closed = lwp.IsClosed,
        ConstantWidth = NullIfZero(lwp.ConstantWidth),
        Vertices = lwp.Vertices
            .Select(v => new PolylineVertexDto(
                OcsXyToWcsXy(v.Location, lwp.Elevation, lwp.Normal),
                v.Bulge == 0 ? null : v.Bulge,
                NullIfZero(v.StartWidth),
                NullIfZero(v.EndWidth)))
            .ToList(),
    };

    internal static PolylineDto MapPolyline2D(Polyline2D p)
    {
        // Polyline2D has no ConstantWidth in the DXF model; instead it carries
        // polyline-level StartWidth / EndWidth defaults. The renderer expects a
        // single ConstantWidth fallback, so we only collapse them when they are
        // equal and non-zero (the only configuration that maps cleanly to a
        // constant-band stroke). Tapered defaults are pushed onto the vertices
        // below so segment widths stay correct.
        var defaultStart = p.StartWidth;
        var defaultEnd = p.EndWidth;
        var constant = defaultStart > 0 && defaultStart == defaultEnd
            ? defaultStart
            : (double?)null;

        return new PolylineDto
        {
            Layer = p.Layer.Name,
            Color = ToHexColor(p.Color),
            Closed = p.IsClosed,
            ConstantWidth = constant,
            Vertices = p.Vertices
                .Select(v => new PolylineVertexDto(
                    OcsXyToWcsXy(new XY(v.Location.X, v.Location.Y), p.Elevation, p.Normal),
                    v.Bulge == 0 ? null : v.Bulge,
                    ResolveVertexWidth(v.StartWidth, defaultStart, constant),
                    ResolveVertexWidth(v.EndWidth, defaultEnd, constant)))
                .ToList(),
        };
    }

    private static double? NullIfZero(double w) => w > 0 ? w : null;

    // For Polyline2D: prefer the per-vertex override; else fall back to the
    // polyline-level default. Suppress when the resolved width already matches
    // the emitted ConstantWidth — saves bytes and keeps the renderer simple.
    private static double? ResolveVertexWidth(double vertexWidth, double polylineDefault, double? constantWidth)
    {
        var w = vertexWidth > 0 ? vertexWidth : polylineDefault;
        if (w <= 0) return null;
        if (constantWidth.HasValue && w == constantWidth.Value) return null;
        return w;
    }

    // 3D Polyline projects Z away. Bulge is preserved in the schema for
    // consistency with the 2D polyline DTO but ACadSharp's Vertex3D bulge is
    // typically 0 for straight-segment 3D polylines.
    internal static PolylineDto MapPolyline3D(Polyline3D p) => new()
    {
        Layer = p.Layer.Name,
        Color = ToHexColor(p.Color),
        Closed = p.IsClosed,
        Vertices = p.Vertices
            .Select(v => new PolylineVertexDto(
                XyToArray(v.Location),
                v.Bulge == 0 ? null : v.Bulge))
            .ToList(),
    };

    // Wave 1: flatten via FitPoints (preferred) or ControlPoints fallback.
    // No NURBS evaluation — proper de Boor sampling is wave 3 territory.
    internal static SplineDto MapSpline(Spline s)
    {
        var raw = (s.FitPoints?.Count ?? 0) >= 2
            ? (IList<XYZ>)s.FitPoints!
            : (s.ControlPoints ?? new List<XYZ>());

        return new SplineDto
        {
            Layer = s.Layer.Name,
            Color = ToHexColor(s.Color),
            Closed = s.IsClosed,
            Points = raw.Select(XyToArray).ToList(),
        };
    }

    internal static Solid2DDto MapSolid2D(Solid s)
    {
        // Solid corners are stored in OCS — X/Y in entity's plane, Z is the
        // per-corner elevation along Normal. AAA flattens to WCS X/Y.
        double[] Corner(XYZ c)
        {
            var w = OcsToWcs(c, s.Normal);
            return new[] { w.X, w.Y };
        }
        return new Solid2DDto
        {
            Layer = s.Layer.Name,
            Color = ToHexColor(s.Color),
            Corners = new[]
            {
                Corner(s.FirstCorner),
                Corner(s.SecondCorner),
                Corner(s.ThirdCorner),
                Corner(s.FourthCorner),
            },
        };
    }

    // 3D FACE — Z dropped, emit as a closed outline polyline so the renderer
    // strokes (not fills). Corner order is 0-1-2-3 in DWG (not bowtie like SOLID).
    // If the 4th corner duplicates the 3rd, the result is a triangle.
    internal static PolylineDto MapFace3D(Face3D f)
    {
        var verts = new List<PolylineVertexDto>
        {
            new(XyToArray(f.FirstCorner), null),
            new(XyToArray(f.SecondCorner), null),
            new(XyToArray(f.ThirdCorner), null),
        };
        if (!f.FourthCorner.Equals(f.ThirdCorner))
            verts.Add(new(XyToArray(f.FourthCorner), null));
        return new PolylineDto
        {
            Layer = f.Layer.Name,
            Color = ToHexColor(f.Color),
            Closed = true,
            Vertices = verts,
        };
    }

    internal static HatchDto MapHatch(Hatch h) => new()
    {
        Layer = h.Layer.Name,
        Color = ToHexColor(h.Color),
        IsSolid = h.IsSolid,
        PatternName = h.Pattern?.Name,
        Loops = h.Paths.Select(p => MapHatchLoop(p, h.Normal, h.Elevation)).ToList(),
    };

    private const int HatchArcSamples = 24;

    internal static HatchLoopDto MapHatchLoop(Hatch.BoundaryPath path) =>
        MapHatchLoop(path, new XYZ(0, 0, 1), 0);

    internal static HatchLoopDto MapHatchLoop(Hatch.BoundaryPath path, XYZ normal, double elevation)
    {
        // Boundary edges are sampled in OCS X/Y; the parent Hatch carries the
        // shared Normal + Elevation that lifts these into 3D for the AAA flatten.
        var ocs = new List<double[]>();
        foreach (var edge in path.Edges)
        {
            switch (edge)
            {
                case Hatch.BoundaryPath.Line line:
                    AppendUnique(ocs, line.Start.X, line.Start.Y);
                    AppendUnique(ocs, line.End.X, line.End.Y);
                    break;
                case Hatch.BoundaryPath.Arc arc:
                    // ACadSharp's Hatch.BoundaryPath.Arc.StartAngle / EndAngle are
                    // already in RADIANS (unlike Entity.Arc which exposes degrees on
                    // the read path). SampleArc takes radians directly.
                    SampleArcRad(ocs, arc.Center.X, arc.Center.Y, arc.Radius,
                        arc.StartAngle, arc.EndAngle, arc.CounterClockWise);
                    break;
                case Hatch.BoundaryPath.Ellipse ell:
                    SampleEllipseRad(ocs, ell);
                    break;
                case Hatch.BoundaryPath.Polyline poly:
                    foreach (var v in poly.Vertices)
                        AppendUnique(ocs, v.X, v.Y);
                    break;
                case Hatch.BoundaryPath.Spline sp:
                    if (sp.FitPoints?.Count >= 2)
                        foreach (var p in sp.FitPoints) AppendUnique(ocs, p.X, p.Y);
                    else if (sp.ControlPoints is not null)
                        foreach (var p in sp.ControlPoints) AppendUnique(ocs, p.X, p.Y);
                    break;
            }
        }
        var pts = ocs.Select(xy =>
        {
            var w = OcsToWcs(new XYZ(xy[0], xy[1], elevation), normal);
            return new[] { w.X, w.Y };
        }).ToList();
        var closed = (path.Flags & BoundaryPathFlags.Polyline) != 0
                  || pts.Count >= 3;
        return new HatchLoopDto(closed, pts);
    }

    private static void AppendUnique(List<double[]> pts, double x, double y)
    {
        if (pts.Count > 0 && pts[^1][0] == x && pts[^1][1] == y) return;
        pts.Add(new[] { x, y });
    }

    // Hatch boundary Arc / Ellipse edges store angles in RADIANS (verified
    // against ACadSharp 3.6.12). Don't convert from degrees — a misread sampled
    // an off-screen point and painted a long diagonal across tablet.dwg's FOG cell.
    private static void SampleArcRad(List<double[]> pts, double cx, double cy,
        double r, double startRad, double endRad, bool ccw)
    {
        var delta = endRad - startRad;
        if (ccw && delta < 0) delta += 2 * Math.PI;
        if (!ccw && delta > 0) delta -= 2 * Math.PI;
        for (int i = 0; i <= HatchArcSamples; i++)
        {
            var t = startRad + delta * i / HatchArcSamples;
            AppendUnique(pts, cx + r * Math.Cos(t), cy + r * Math.Sin(t));
        }
    }

    private static void SampleEllipseRad(List<double[]> pts, Hatch.BoundaryPath.Ellipse e)
    {
        var rx = Math.Sqrt(e.MajorAxisEndPoint.X * e.MajorAxisEndPoint.X +
                           e.MajorAxisEndPoint.Y * e.MajorAxisEndPoint.Y);
        var ry = rx * e.RadiusRatio;
        var rotation = Math.Atan2(e.MajorAxisEndPoint.Y, e.MajorAxisEndPoint.X);
        var delta = e.EndAngle - e.StartAngle;
        if (e.CounterClockWise && delta < 0) delta += 2 * Math.PI;
        if (!e.CounterClockWise && delta > 0) delta -= 2 * Math.PI;
        for (int i = 0; i <= HatchArcSamples; i++)
        {
            var t = e.StartAngle + delta * i / HatchArcSamples;
            var localX = rx * Math.Cos(t);
            var localY = ry * Math.Sin(t);
            var x = e.Center.X + localX * Math.Cos(rotation) - localY * Math.Sin(rotation);
            var y = e.Center.Y + localX * Math.Sin(rotation) + localY * Math.Cos(rotation);
            AppendUnique(pts, x, y);
        }
    }

    internal static LeaderDto MapLeader(Leader l) => new()
    {
        Layer = l.Layer.Name,
        Color = ToHexColor(l.Color),
        Vertices = l.Vertices.Select(v => XyToArray(v)).ToList(),
        HasArrow = l.ArrowHeadEnabled,
    };

    // AttributeEntity / AttributeDefinition both inherit TextEntity; render as text.
    internal static TextDto MapAttribute(AttributeBase a) => new()
    {
        Layer = a.Layer.Name,
        Color = ToHexColor(a.Color),
        Position = XyToArray(a.InsertPoint),
        Value = a.Value ?? string.Empty,
        Height = a.Height,
        Rotation = RadToDeg(a.Rotation),
        WidthFactor = ResolveWidthFactor(a.WidthFactor),
        ObliqueAngle = RadToDeg(a.ObliqueAngle),
        FontName = ResolveFontName(a.Style),
        HorizontalAlignment = MapHorizontalTextAlign(a.HorizontalAlignment),
        VerticalAlignment = MapVerticalTextAlign(a.VerticalAlignment),
        AlignmentPoint = XyToArray(a.AlignmentPoint),
    };

    // DXF default WidthFactor is 1.0. Some malformed files leave it at 0 which
    // would collapse the text to a vertical line — coerce to 1.0 in that case.
    private static double ResolveWidthFactor(double widthFactor)
        => widthFactor > 0 ? widthFactor : 1.0;

    // Prefer the SHX/TTF filename so the renderer can map it to a substitute
    // (e.g. "txt" / "romans.shx" → CAD-like stack). Returns null when the
    // style is absent or unnamed so the JSON stays compact.
    private static string? ResolveFontName(TextStyle? style)
    {
        var name = style?.Filename;
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    // Dimension blocks are anonymous `*D###` block records that already contain
    // the resolved dimension lines / arrowheads / text. We forward them via an
    // Insert at the origin so the frontend's existing block-lookup renders them.
    internal static InsertDto? MapDimensionAsInsert(Dimension d)
    {
        var name = d.Block?.Name;
        if (string.IsNullOrEmpty(name)) return null;
        return new InsertDto
        {
            Layer = d.Layer.Name,
            Color = ToHexColor(d.Color),
            BlockName = name,
            Position = new[] { 0.0, 0.0 },
            Scale = new[] { 1.0, 1.0, 1.0 },
            Rotation = 0.0,
        };
    }

    // Coarse fallback for dims whose Block cache wasn't populated by ACadSharp.
    // Picks a sensible 2-point span per dim subtype; caller combines this with
    // TryBuildDimensionLabel to surface both line + text.
    internal static PolylineDto? TryBuildDimensionFallback(Dimension d) => d switch
    {
        DimensionLinear l => DimensionFallbackLine(l.Layer, l.Color, l.FirstPoint, l.SecondPoint, l.TextMiddlePoint, l.Text),
        DimensionAligned a => DimensionFallbackLine(a.Layer, a.Color, a.FirstPoint, a.SecondPoint, a.TextMiddlePoint, a.Text),
        DimensionAngular2Line a => DimensionFallbackLine(a.Layer, a.Color, a.FirstPoint, a.SecondPoint, a.TextMiddlePoint, a.Text),
        DimensionAngular3Pt a => DimensionFallbackLine(a.Layer, a.Color, a.FirstPoint, a.SecondPoint, a.TextMiddlePoint, a.Text),
        DimensionDiameter di => DimensionFallbackLine(di.Layer, di.Color, di.Center, di.DefinitionPoint, di.TextMiddlePoint, di.Text),
        DimensionRadius r => DimensionFallbackLine(r.Layer, r.Color, r.AngleVertex, r.DefinitionPoint, r.TextMiddlePoint, r.Text),
        DimensionOrdinate o => DimensionFallbackLine(o.Layer, o.Color, o.FeatureLocation, o.LeaderEndpoint, o.TextMiddlePoint, o.Text),
        _ => null,
    };

    // Wraps the dim fallback line + optional label text into a single PolylineDto-
    // style composite carrier. We re-use PolylineDto for the line, and rely on the
    // caller to also emit the text via EmitEntityWithAttachments.
    private static PolylineDto? DimensionFallbackLine(
        Layer layer, Color color, XYZ a, XYZ b, XYZ _textPos, string? _text)
    {
        if (!IsFinitePoint(a) || !IsFinitePoint(b)) return null;
        if (a.Equals(b)) return null;
        return new PolylineDto
        {
            Layer = layer.Name,
            Color = ToHexColor(color),
            Closed = false,
            Vertices = new List<PolylineVertexDto>
            {
                new(XyToArray(a), null),
                new(XyToArray(b), null),
            },
        };
    }

    private static bool IsFinitePoint(XYZ p) =>
        double.IsFinite(p.X) && double.IsFinite(p.Y);

    // AEC Wall — emit the centerline. Width-based offset rectangle is left for
    // a future pass; centerline gives the floor-plan-correct geometry already.
    internal static PolylineDto? MapAecWall(ACadSharp.Entities.AecObjects.Wall w)
    {
        if (!IsFinitePoint(w.StartPoint) || !IsFinitePoint(w.EndPoint)) return null;
        if (w.StartPoint.Equals(w.EndPoint)) return null;
        return new PolylineDto
        {
            Layer = w.Layer.Name,
            Color = ToHexColor(w.Color),
            Closed = false,
            Vertices = new List<PolylineVertexDto>
            {
                new(XyToArray(w.StartPoint), null),
                new(XyToArray(w.EndPoint), null),
            },
        };
    }

    // Tolerance is a feature control frame; without the dim block it would
    // normally carry, we surface its label text at the insertion point as the
    // minimum-visible fallback.
    internal static TextDto? MapTolerance(Tolerance t)
    {
        if (string.IsNullOrEmpty(t.Text)) return null;
        return new TextDto
        {
            Layer = t.Layer.Name,
            Color = ToHexColor(t.Color),
            Position = XyToArray(t.InsertionPoint),
            Value = t.Text,
            Height = t.Style?.TextHeight is > 0 ? t.Style.TextHeight : 2.5,
            Rotation = 0,
        };
    }

    // XLine / Ray are infinite — extend ±L along Direction so they show up at
    // typical view scales. This is intentionally approximate; the renderer
    // doesn't clip to viewport like a real CAD app would.
    private const double InfiniteLineExtent = 100_000.0;

    internal static LineDto MapXLine(XLine x) => new()
    {
        Layer = x.Layer.Name,
        Color = ToHexColor(x.Color),
        Start = new[] { x.FirstPoint.X - x.Direction.X * InfiniteLineExtent,
                        x.FirstPoint.Y - x.Direction.Y * InfiniteLineExtent },
        End   = new[] { x.FirstPoint.X + x.Direction.X * InfiniteLineExtent,
                        x.FirstPoint.Y + x.Direction.Y * InfiniteLineExtent },
    };

    internal static LineDto MapRay(Ray r) => new()
    {
        Layer = r.Layer.Name,
        Color = ToHexColor(r.Color),
        Start = XyToArray(r.StartPoint),
        End   = new[] { r.StartPoint.X + r.Direction.X * InfiniteLineExtent,
                        r.StartPoint.Y + r.Direction.Y * InfiniteLineExtent },
    };

    // MLine — collapse the multi-line offsets to the spine polyline. Honouring
    // each element offset is wave 4 territory.
    internal static PolylineDto MapMLine(MLine m) => new()
    {
        Layer = m.Layer.Name,
        Color = ToHexColor(m.Color),
        Closed = (m.Flags & MLineFlags.Closed) != 0,
        Vertices = m.Vertices
            .Select(v => new PolylineVertexDto(XyToArray(v.Position), null))
            .ToList(),
    };

    // Wipeout — outline the 4-corner image frame (we cannot honour the clip
    // boundary or actually mask underlying entities in a layered renderer).
    internal static PolylineDto MapWipeout(Wipeout w)
    {
        var o = w.InsertPoint;
        var u = w.UVector;
        var v = w.VVector;
        var sx = w.Size.X;
        var sy = w.Size.Y;
        var corners = new List<PolylineVertexDto>
        {
            new(new[] { o.X, o.Y }, null),
            new(new[] { o.X + u.X * sx, o.Y + u.Y * sx }, null),
            new(new[] { o.X + u.X * sx + v.X * sy, o.Y + u.Y * sx + v.Y * sy }, null),
            new(new[] { o.X + v.X * sy, o.Y + v.Y * sy }, null),
        };
        return new PolylineDto
        {
            Layer = w.Layer.Name,
            Color = ToHexColor(w.Color),
            Closed = true,
            Vertices = corners,
        };
    }

    // Viewport — outline only. The proper behaviour is to clip and re-render
    // Model Space into this rectangle; that's a separate frontend pass.
    internal static PolylineDto MapViewport(Viewport vp)
    {
        var cx = vp.Center.X;
        var cy = vp.Center.Y;
        var hw = vp.Width / 2.0;
        var hh = vp.Height / 2.0;
        return new PolylineDto
        {
            Layer = vp.Layer.Name,
            Color = ToHexColor(vp.Color),
            Closed = true,
            Vertices = new List<PolylineVertexDto>
            {
                new(new[] { cx - hw, cy - hh }, null),
                new(new[] { cx + hw, cy - hh }, null),
                new(new[] { cx + hw, cy + hh }, null),
                new(new[] { cx - hw, cy + hh }, null),
            },
        };
    }

    // 3D MESH — each face becomes one closed polyline projected to XY.
    // No edge dedup (acceptable for the small mesh counts we expect; a future
    // pass can hash edges if perf bites).
    private static IEnumerable<EntityDto> MapMeshAsPolylines(Mesh mesh)
    {
        var verts = mesh.Vertices;
        var layer = mesh.Layer.Name;
        var color = ToHexColor(mesh.Color);
        foreach (var face in mesh.Faces)
        {
            if (face is null || face.Length < 3) continue;
            var loop = new List<PolylineVertexDto>(face.Length);
            foreach (var idx in face)
            {
                if (idx < 0 || idx >= verts.Count) continue;
                loop.Add(new(XyToArray(verts[idx]), null));
            }
            if (loop.Count < 2) continue;
            yield return new PolylineDto
            {
                Layer = layer,
                Color = color,
                Closed = true,
                Vertices = loop,
            };
        }
    }

    // POLYFACE MESH — VertexFaceRecord.Index{1..4} are 1-based into Vertices;
    // a negative index marks an invisible edge (we still emit it for the
    // outline). A 0 fourth index marks a triangle.
    private static IEnumerable<EntityDto> MapPolyfaceMeshAsPolylines(PolyfaceMesh pfm)
    {
        var coords = pfm.Vertices.Select(v => XyToArray(v.Location)).ToList();
        var layer = pfm.Layer.Name;
        var color = ToHexColor(pfm.Color);
        foreach (var face in pfm.Faces)
        {
            var raw = new[] { face.Index1, face.Index2, face.Index3, face.Index4 };
            var loop = new List<PolylineVertexDto>(4);
            foreach (var i in raw)
            {
                var abs = Math.Abs(i);
                if (abs == 0 || abs > coords.Count) continue;
                loop.Add(new(coords[abs - 1], null));
            }
            if (loop.Count < 2) continue;
            yield return new PolylineDto
            {
                Layer = layer,
                Color = color,
                Closed = true,
                Vertices = loop,
            };
        }
    }

    // POLYGON MESH — flat M×N grid; emit row + column lines as separate
    // polylines. IsClosed in either dimension wraps the corresponding edge.
    private static IEnumerable<EntityDto> MapPolygonMeshAsPolylines(PolygonMesh mesh)
    {
        var m = mesh.MVertexCount;
        var n = mesh.NVertexCount;
        if (m < 2 || n < 2) yield break;
        var coords = mesh.Vertices.Select(v => XyToArray(v.Location)).ToList();
        if (coords.Count < m * n) yield break;

        var layer = mesh.Layer.Name;
        var color = ToHexColor(mesh.Color);
        var flags = mesh.Flags;
        var mClosed = (flags & PolylineFlags.ClosedPolylineOrClosedPolygonMeshInM) != 0;
        var nClosed = (flags & PolylineFlags.ClosedPolygonMeshInN) != 0;

        // Row lines: for each i in [0,m), vertices i*n .. i*n+n-1
        for (int i = 0; i < m; i++)
        {
            var row = new List<PolylineVertexDto>(n);
            for (int j = 0; j < n; j++) row.Add(new(coords[i * n + j], null));
            yield return new PolylineDto
            { Layer = layer, Color = color, Closed = nClosed, Vertices = row };
        }
        // Column lines: for each j in [0,n), vertices 0*n+j .. (m-1)*n+j
        for (int j = 0; j < n; j++)
        {
            var col = new List<PolylineVertexDto>(m);
            for (int i = 0; i < m; i++) col.Add(new(coords[i * n + j], null));
            yield return new PolylineDto
            { Layer = layer, Color = color, Closed = mClosed, Vertices = col };
        }
    }

    // Arc / Circle / Ellipse: Center is in OCS — transform to WCS so the curve
    // lands at the right place even when Normal != +Z. Note: the curve's PLANE
    // is still emitted axis-aligned (we don't re-project a tilted arc onto
    // WCS-XY); that's an acceptable approximation because current samples only
    // contain non-+Z normals on vertex-based entities. Tilted-plane curves
    // would need to be flattened to polyline samples (like Hatch).
    private static double[] CenterToWcsXy(XYZ ocsCenter, XYZ normal)
    {
        var w = OcsToWcs(ocsCenter, normal);
        return new[] { w.X, w.Y };
    }

    private static ArcDto MapArc(Arc a) => new()
    {
        Layer = a.Layer.Name,
        Color = ToHexColor(a.Color),
        Center = CenterToWcsXy(a.Center, a.Normal),
        Radius = a.Radius,
        StartAngle = RadToDeg(a.StartAngle),
        EndAngle = RadToDeg(a.EndAngle),
    };

    private static CircleDto MapCircle(Circle c) => new()
    {
        Layer = c.Layer.Name,
        Color = ToHexColor(c.Color),
        Center = CenterToWcsXy(c.Center, c.Normal),
        Radius = c.Radius,
    };

    private static EllipseDto MapEllipse(Ellipse e) => new()
    {
        Layer = e.Layer.Name,
        Color = ToHexColor(e.Color),
        Center = CenterToWcsXy(e.Center, e.Normal),
        MajorAxis = new[] { e.MajorAxisEndPoint.X, e.MajorAxisEndPoint.Y },
        Ratio = e.RadiusRatio,
        StartAngle = RadToDeg(e.StartParameter),
        EndAngle = RadToDeg(e.EndParameter),
    };

    internal static TextDto MapText(TextEntity t) => new()
    {
        Layer = t.Layer.Name,
        Color = ToHexColor(t.Color),
        Position = XyToArray(t.InsertPoint),
        Value = t.Value ?? string.Empty,
        Height = t.Height,
        Rotation = RadToDeg(t.Rotation),
        WidthFactor = ResolveWidthFactor(t.WidthFactor),
        ObliqueAngle = RadToDeg(t.ObliqueAngle),
        FontName = ResolveFontName(t.Style),
        HorizontalAlignment = MapHorizontalTextAlign(t.HorizontalAlignment),
        VerticalAlignment = MapVerticalTextAlign(t.VerticalAlignment),
        AlignmentPoint = XyToArray(t.AlignmentPoint),
    };

    internal static string? MapHorizontalTextAlign(ACadSharp.Entities.TextHorizontalAlignment h)
        => h switch
        {
            ACadSharp.Entities.TextHorizontalAlignment.Left => null,  // default, omit
            ACadSharp.Entities.TextHorizontalAlignment.Center => "center",
            ACadSharp.Entities.TextHorizontalAlignment.Right => "right",
            ACadSharp.Entities.TextHorizontalAlignment.Aligned => "aligned",
            ACadSharp.Entities.TextHorizontalAlignment.Middle => "middle",
            ACadSharp.Entities.TextHorizontalAlignment.Fit => "fit",
            _ => null,
        };

    internal static string? MapVerticalTextAlign(ACadSharp.Entities.TextVerticalAlignmentType v)
        => v switch
        {
            ACadSharp.Entities.TextVerticalAlignmentType.Baseline => null,  // default, omit
            ACadSharp.Entities.TextVerticalAlignmentType.Bottom => "bottom",
            ACadSharp.Entities.TextVerticalAlignmentType.Middle => "middle",
            ACadSharp.Entities.TextVerticalAlignmentType.Top => "top",
            _ => null,
        };

    internal static MTextDto MapMText(MText m)
    {
        var (plainText, lines) = ParseMText(m.Value ?? string.Empty);
        return new MTextDto
        {
            Layer = m.Layer.Name,
            Color = ToHexColor(m.Color),
            Position = XyToArray(m.InsertPoint),
            RawValue = m.Value ?? string.Empty,
            PlainText = plainText,
            Height = m.Height,
            Rotation = RadToDeg(m.Rotation),
            Width = m.RectangleWidth,
            // MText has no per-entity width / oblique; inherit from the resolved style.
            WidthFactor = ResolveWidthFactor(m.Style?.Width ?? 1.0),
            ObliqueAngle = RadToDeg(m.Style?.ObliqueAngle ?? 0.0),
            FontName = ResolveFontName(m.Style),
            AttachmentPoint = MapAttachmentPoint(m.AttachmentPoint),
            Lines = lines,
        };
    }

    private static PointDto MapPoint(Point p) => new()
    {
        Layer = p.Layer.Name,
        Color = ToHexColor(p.Color),
        Position = XyToArray(p.Location),
    };

    internal static InsertDto MapInsert(Insert i) => new()
    {
        Layer = i.Layer.Name,
        Color = ToHexColor(i.Color),
        BlockName = i.Block?.Name ?? string.Empty,
        Position = XyToArray(i.InsertPoint),
        Scale = new[] { i.XScale, i.YScale, i.ZScale },
        Rotation = RadToDeg(i.Rotation),
    };

    private static string MapAttachmentPoint(AttachmentPointType ap)
    {
        var name = ap.ToString();
        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    private static double[] XyToArray(XYZ p) => new[] { p.X, p.Y };
    private static double[] XyToArray(XY p) => new[] { p.X, p.Y };

    // DXF "Arbitrary Axis Algorithm" — converts an OCS point (X/Y in entity's
    // local plane, Z = elevation along Normal) to WCS. Used by entities whose
    // coordinates are stored in OCS rather than WCS: LwPolyline, Polyline2D,
    // Solid (2D), Hatch boundaries, Arc/Circle/Ellipse centers, etc.
    //
    // Fast path: Normal ≈ +Z (the 99% case) → OCS == WCS, return unchanged.
    // Spec: AutoCAD DXF Reference, "Arbitrary Axis Algorithm" section.
    internal static XYZ OcsToWcs(XYZ ocsPoint, XYZ normal)
    {
        if (Math.Abs(normal.X) < 1e-9 && Math.Abs(normal.Y) < 1e-9 && normal.Z > 0)
            return ocsPoint;

        const double aaaThreshold = 1.0 / 64.0;
        XYZ ax;
        if (Math.Abs(normal.X) < aaaThreshold && Math.Abs(normal.Y) < aaaThreshold)
            ax = Cross(new XYZ(0, 1, 0), normal);
        else
            ax = Cross(new XYZ(0, 0, 1), normal);
        ax = Normalize(ax);
        var ay = Normalize(Cross(normal, ax));

        return new XYZ(
            ocsPoint.X * ax.X + ocsPoint.Y * ay.X + ocsPoint.Z * normal.X,
            ocsPoint.X * ax.Y + ocsPoint.Y * ay.Y + ocsPoint.Z * normal.Y,
            ocsPoint.X * ax.Z + ocsPoint.Y * ay.Z + ocsPoint.Z * normal.Z);
    }

    // Convenience for 2D-OCS entities (LwPolyline / Polyline2D / Hatch) whose
    // vertices carry X/Y in OCS plane and share a single Elevation as OCS-Z.
    private static double[] OcsXyToWcsXy(XY ocsXy, double elevation, XYZ normal)
    {
        var w = OcsToWcs(new XYZ(ocsXy.X, ocsXy.Y, elevation), normal);
        return new[] { w.X, w.Y };
    }

    private static XYZ Cross(XYZ a, XYZ b) => new(
        a.Y * b.Z - a.Z * b.Y,
        a.Z * b.X - a.X * b.Z,
        a.X * b.Y - a.Y * b.X);

    private static XYZ Normalize(XYZ v)
    {
        var len = Math.Sqrt(v.X * v.X + v.Y * v.Y + v.Z * v.Z);
        return len > 0 ? new XYZ(v.X / len, v.Y / len, v.Z / len) : v;
    }

    private static double RadToDeg(double rad) => rad * 180.0 / Math.PI;

    private static string? ToHexColor(Color color)
    {
        if (color.IsByLayer) return null;
        if (color.IsByBlock) return "byBlock";
        return FormatRgbHex(color.GetRgb());
    }

    [ExcludeFromCodeCoverage(Justification = "ACadSharp 不會回 RGB < 3,短陣列 fallback 為保險;happy path 由 mapper fixture 涵蓋")]
    private static string? FormatRgbHex(ReadOnlySpan<byte> rgb)
    {
        if (rgb.Length < 3) return null;
        return $"#{rgb[0]:X2}{rgb[1]:X2}{rgb[2]:X2}";
    }

    internal static BoundingBoxDto ComputeBoundingBox(IEnumerable<Entity> entities)
    {
        BoundingBox? acc = null;
        foreach (var ent in entities)
        {
            if (!TryGetEntityBoundingBox(ent, out var bb)) continue;
            if (!IsFinite(bb)) continue;
            acc = acc is null ? bb : acc.Value.Merge(bb);
        }

        if (acc is null)
        {
            return new BoundingBoxDto(new[] { 0.0, 0.0 }, new[] { 0.0, 0.0 });
        }

        return new BoundingBoxDto(
            new[] { acc.Value.Min.X, acc.Value.Min.Y },
            new[] { acc.Value.Max.X, acc.Value.Max.Y });
    }

    [ExcludeFromCodeCoverage(Justification = "防禦性 wrapper:ACadSharp 進入 mapper 後不會在 GetBoundingBox 丟例外")]
    private static bool TryGetEntityBoundingBox(Entity ent, out BoundingBox bb)
    {
        try { bb = ent.GetBoundingBox(); return true; }
        catch { bb = default; return false; }
    }

    internal static bool IsFinite(BoundingBox bb) =>
        double.IsFinite(bb.Min.X) && double.IsFinite(bb.Min.Y) &&
        double.IsFinite(bb.Max.X) && double.IsFinite(bb.Max.Y);

    internal static string StripMTextFormatCodes(string raw) => ParseMText(raw).PlainText;

    // Walk the MText raw value once, collecting the plain text (for hover /
    // search / fallback rendering) AND a per-line style summary (Underline +
    // HeightScale). Returns null lines when every line is default-styled, so
    // the DTO stays compact and the renderer's fast path stays unchanged.
    //
    // Limitation: style is captured at the first text character on each line.
    // Mid-line \L / \H transitions are ignored — adequate for the common CAD
    // pattern where styled segments are separated by \P (see metric.dwg's
    // "{\LBEDROOM\P\H0.6667x;\lHRWD FLOOR}" layout). Full sub-line runs are
    // out of scope until a fixture demands them.
    internal static (string PlainText, IReadOnlyList<MTextLineDto>? Lines) ParseMText(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return (string.Empty, null);

        var stateStack = new Stack<(bool Underline, double HeightScale)>();
        stateStack.Push((false, 1.0));
        var plain = new System.Text.StringBuilder(raw.Length);
        var currentText = new System.Text.StringBuilder();
        (bool Underline, double HeightScale) currentStartState = (false, 1.0);
        bool currentHasText = false;
        var lines = new List<MTextLineDto>();
        bool anyNonDefault = false;

        void TouchText()
        {
            if (!currentHasText)
            {
                currentStartState = stateStack.Peek();
                currentHasText = true;
            }
        }

        void FlushLine()
        {
            var state = currentHasText ? currentStartState : stateStack.Peek();
            lines.Add(new MTextLineDto
            {
                Text = currentText.ToString(),
                Underline = state.Underline,
                HeightScale = state.HeightScale,
            });
            if (state.Underline || state.HeightScale != 1.0) anyNonDefault = true;
            currentText.Clear();
            currentHasText = false;
        }

        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (c == '\\' && i + 1 < raw.Length)
            {
                char next = raw[i + 1];
                if (next == 'P') { plain.Append('\n'); FlushLine(); i++; continue; }
                if (next == '\\') { plain.Append('\\'); currentText.Append('\\'); TouchText(); i++; continue; }
                if (next == '{' || next == '}') { plain.Append(next); currentText.Append(next); TouchText(); i++; continue; }
                if (next == 'L')
                {
                    var top = stateStack.Pop();
                    stateStack.Push((true, top.HeightScale));
                    i++;
                    continue;
                }
                if (next == 'l')
                {
                    var top = stateStack.Pop();
                    stateStack.Push((false, top.HeightScale));
                    i++;
                    continue;
                }
                if ("OoKkp~".IndexOf(next) >= 0) { i++; continue; }
                if (next == 'H')
                {
                    var semi = raw.IndexOf(';', i + 2);
                    if (semi > 0)
                    {
                        var arg = raw[(i + 2)..semi];
                        // "\H{value}x;" — relative scale; "\H{value};" — absolute height,
                        // unsupported (we have no base-height anchor in the per-line model).
                        if (arg.EndsWith('x') &&
                            double.TryParse(arg[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var factor) &&
                            factor > 0)
                        {
                            var top = stateStack.Pop();
                            stateStack.Push((top.Underline, top.HeightScale * factor));
                        }
                        i = semi;
                    }
                    else i = raw.Length;
                    continue;
                }
                if ("ACcFfQTW".IndexOf(next) >= 0)
                {
                    var semi = raw.IndexOf(';', i + 2);
                    i = semi >= 0 ? semi : raw.Length;
                    continue;
                }
                if (next == 'S')
                {
                    var semi = raw.IndexOf(';', i + 2);
                    if (semi > 0)
                    {
                        var stacked = raw.Substring(i + 2, semi - i - 2)
                            .Replace('^', '/').Replace('#', '/');
                        plain.Append(stacked);
                        currentText.Append(stacked);
                        TouchText();
                        i = semi;
                    }
                    else i++;
                    continue;
                }
            }
            if (c == '{')
            {
                stateStack.Push(stateStack.Peek());
                continue;
            }
            if (c == '}')
            {
                if (stateStack.Count > 1) stateStack.Pop();
                continue;
            }
            plain.Append(c);
            currentText.Append(c);
            TouchText();
        }
        FlushLine();

        return (plain.ToString(), anyNonDefault ? lines : null);
    }
}

[ExcludeFromCodeCoverage(Justification = "Logging 擴充不計入測試覆蓋率")]
internal static partial class AcadSharpDwgMapperLoggerExtensions
{
    [LoggerMessage("ACadSharp {Type}: {Message}")]
    public static partial void LogAcadNotification(this ILogger logger, LogLevel level, NotificationType type, string? message);

    [LoggerMessage("Skip unmappable entity {Type}")]
    public static partial void LogSkipUnmappableEntity(this ILogger logger, LogLevel level, string type, Exception ex);
}
