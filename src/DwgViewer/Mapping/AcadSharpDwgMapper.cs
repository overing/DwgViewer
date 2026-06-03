using System.Diagnostics.CodeAnalysis;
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

        progress.Report(new(0.55, "reading-blocks"));
        var blocks = doc.BlockRecords
            .Where(b => !IsLayoutBlock(b.Name))
            .ToDictionary(b => b.Name, MapBlock);

        progress.Report(new(0.75, "reading-entities"));
        var entities = doc.Entities
            .Select(MapEntityOrNull)
            .Where(e => e is not null)
            .Select(e => e!)
            .ToList();

        progress.Report(new(0.92, "serializing"));
        var bbox = ComputeBoundingBox(doc.Entities);

        progress.Report(new(1.0, "done"));

        return new DwgDocumentDto(
            new HeaderDto(acVersion, units, bbox),
            layers,
            blocks,
            entities);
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
        return new LayerDto(layer.Name, color, layer.LineType?.Name ?? "Continuous", visible);
    }

    private BlockDto MapBlock(BlockRecord b)
    {
        var basePoint = XyToArray(b.BlockEntity.BasePoint);
        var entities = b.Entities
            .Select(MapEntityOrNull)
            .Where(e => e is not null)
            .Select(e => e!)
            .ToList();
        return new BlockDto(basePoint, entities, b.IsAnonymous ? true : null);
    }

    [ExcludeFromCodeCoverage(Justification = "Try 包裝;dispatch 邏輯在 MapEntityCore,catch 為防禦性無法重現")]
    private EntityDto? MapEntityOrNull(Entity entity)
    {
        try
        {
            return MapEntityCore(entity);
        }
        catch (Exception ex)
        {
            log.LogSkipUnmappableEntity(LogLevel.Debug, entity.GetType().Name, ex);
            return null;
        }
    }

    private static EntityDto? MapEntityCore(Entity entity) => entity switch
    {
        Arc arc => MapArc(arc),
        Circle circle => MapCircle(circle),
        Ellipse ellipse => MapEllipse(ellipse),
        Line line => MapLine(line),
        LwPolyline lwp => MapLwPolyline(lwp),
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

    private static PolylineDto MapLwPolyline(LwPolyline lwp) => new()
    {
        Layer = lwp.Layer.Name,
        Color = ToHexColor(lwp.Color),
        Closed = lwp.IsClosed,
        Vertices = lwp.Vertices
            .Select(v => new PolylineVertexDto(
                XyToArray(v.Location),
                v.Bulge == 0 ? null : v.Bulge))
            .ToList(),
    };

    private static ArcDto MapArc(Arc a) => new()
    {
        Layer = a.Layer.Name,
        Color = ToHexColor(a.Color),
        Center = XyToArray(a.Center),
        Radius = a.Radius,
        StartAngle = RadToDeg(a.StartAngle),
        EndAngle = RadToDeg(a.EndAngle),
    };

    private static CircleDto MapCircle(Circle c) => new()
    {
        Layer = c.Layer.Name,
        Color = ToHexColor(c.Color),
        Center = XyToArray(c.Center),
        Radius = c.Radius,
    };

    private static EllipseDto MapEllipse(Ellipse e) => new()
    {
        Layer = e.Layer.Name,
        Color = ToHexColor(e.Color),
        Center = XyToArray(e.Center),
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
    };

    internal static MTextDto MapMText(MText m) => new()
    {
        Layer = m.Layer.Name,
        Color = ToHexColor(m.Color),
        Position = XyToArray(m.InsertPoint),
        RawValue = m.Value ?? string.Empty,
        PlainText = StripMTextFormatCodes(m.Value ?? string.Empty),
        Height = m.Height,
        Rotation = RadToDeg(m.Rotation),
        Width = m.RectangleWidth,
        AttachmentPoint = MapAttachmentPoint(m.AttachmentPoint),
    };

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

    internal static string StripMTextFormatCodes(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;
        var sb = new System.Text.StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (c == '\\' && i + 1 < raw.Length)
            {
                char next = raw[i + 1];
                if (next == 'P') { sb.Append('\n'); i++; continue; }
                if (next == '\\') { sb.Append('\\'); i++; continue; }
                if (next == '{' || next == '}') { sb.Append(next); i++; continue; }
                if ("LlOoKkPp~".IndexOf(next) >= 0) { i++; continue; }
                if ("ACcFfHQTW".IndexOf(next) >= 0)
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
                        var stacked = raw.Substring(i + 2, semi - i - 2);
                        sb.Append(stacked.Replace('^', '/').Replace('#', '/'));
                        i = semi;
                    }
                    else i++;
                    continue;
                }
            }
            if (c == '{' || c == '}') continue;
            sb.Append(c);
        }
        return sb.ToString();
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
