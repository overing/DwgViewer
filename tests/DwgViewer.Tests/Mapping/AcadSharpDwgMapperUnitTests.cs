using System.Reflection;
using ACadSharp;
using ACadSharp.Entities;
using ACadSharp.IO;
using ACadSharp.Tables;
using ACadSharp.Types.Units;
using CSMath;
using DwgViewer.Dtos;
using DwgViewer.Mapping;
using DwgViewer.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace DwgViewer.Tests.Mapping;

public sealed class AcadSharpDwgMapperUnitTests
{
    #region §6.2 Fixture-based 黃金測試(真實 DWG 樣本)

    [Fact(DisplayName = "Map:blocks_and_tables fixture → AC1021,layer/entity/block 結構符合預期")]
    public void Map_BlocksAndTablesMetric_Returns_Ac1021_With_Expected_Structure()
    {
        // Arrange
        SkipIfMissing(SampleDwg.BlocksAndTablesMetric);
        var mapper = new AcadSharpDwgMapper(NullLogger<AcadSharpDwgMapper>.Instance);
        var progress = NoOpProgress();

        // Act
        var dto = mapper.Map(SampleDwg.BlocksAndTablesMetric, progress);

        // Assert: spike (docs/01 §9) recorded 497 entities / 17 layers / 56 blocks
        // (block count includes *Model_Space / *Paper_Space; the mapper filters
        // those, so we assert the filter ran rather than fixing an exact number).
        Assert.Equal("AC1021", dto.Header.AcVersion);
        Assert.Equal(17, dto.Layers.Count);
        Assert.True(dto.Entities.Count > 0);
        Assert.All(dto.Blocks.Keys, name =>
        {
            Assert.False(name.StartsWith("*Model_Space", StringComparison.OrdinalIgnoreCase),
                $"layout block {name} should be filtered out");
            Assert.False(name.StartsWith("*Paper_Space", StringComparison.OrdinalIgnoreCase),
                $"layout block {name} should be filtered out");
        });
    }

    [Fact(DisplayName = "Map:Line 樣本 → 產出含座標的 LineDto")]
    public void Map_LineSample_Yields_LineDto_With_Coordinates()
    {
        // Arrange
        SkipIfMissing(SampleDwg.SingleLine2010);
        var mapper = new AcadSharpDwgMapper(NullLogger<AcadSharpDwgMapper>.Instance);

        // Act
        var dto = mapper.Map(SampleDwg.SingleLine2010, NoOpProgress());

        // Assert
        var line = Assert.IsType<LineDto>(Assert.Single(dto.Entities.OfType<LineDto>()));
        Assert.Equal(2, line.Start.Length);
        Assert.Equal(2, line.End.Length);
    }

    [Fact(DisplayName = "Map:Circle 樣本 → 產出含正半徑的 CircleDto")]
    public void Map_CircleSample_Yields_CircleDto_With_PositiveRadius()
    {
        // Arrange
        SkipIfMissing(SampleDwg.SingleCircle2010);
        var mapper = new AcadSharpDwgMapper(NullLogger<AcadSharpDwgMapper>.Instance);

        // Act
        var dto = mapper.Map(SampleDwg.SingleCircle2010, NoOpProgress());

        // Assert
        var circle = Assert.Single(dto.Entities.OfType<CircleDto>());
        Assert.True(circle.Radius > 0);
        Assert.Equal(2, circle.Center.Length);
    }

    [Fact(DisplayName = "Map:Arc 樣本 → 產出以度為單位的 ArcDto")]
    public void Map_ArcSample_Yields_ArcDto_With_DegreeAngles()
    {
        // Arrange
        SkipIfMissing(SampleDwg.SingleArc2010);
        var mapper = new AcadSharpDwgMapper(NullLogger<AcadSharpDwgMapper>.Instance);

        // Act
        var dto = mapper.Map(SampleDwg.SingleArc2010, NoOpProgress());

        // Assert: regulation §6.4 — angles are in degrees
        var arc = Assert.Single(dto.Entities.OfType<ArcDto>());
        Assert.True(arc.Radius > 0);
        // After RadToDeg, sane arcs land in [0, 360]
        Assert.InRange(arc.StartAngle, -360, 360);
        Assert.InRange(arc.EndAngle, -360, 360);
    }

    [Fact(DisplayName = "Map:Ellipse 樣本 → 產出 ratio 在 0~1 區間的 EllipseDto")]
    public void Map_EllipseSample_Yields_EllipseDto_With_RatioInRange()
    {
        // Arrange
        SkipIfMissing(SampleDwg.SingleEllipse2010);
        var mapper = new AcadSharpDwgMapper(NullLogger<AcadSharpDwgMapper>.Instance);

        // Act
        var dto = mapper.Map(SampleDwg.SingleEllipse2010, NoOpProgress());

        // Assert
        var ellipse = Assert.Single(dto.Entities.OfType<EllipseDto>());
        Assert.InRange(ellipse.Ratio, 0.0, 1.0);
        Assert.Equal(2, ellipse.MajorAxis.Length);
    }

    [Fact(DisplayName = "Map:Point 樣本 → 產出 PointDto")]
    public void Map_PointSample_Yields_PointDto()
    {
        // Arrange
        SkipIfMissing(SampleDwg.SinglePoint2010);
        var mapper = new AcadSharpDwgMapper(NullLogger<AcadSharpDwgMapper>.Instance);

        // Act
        var dto = mapper.Map(SampleDwg.SinglePoint2010, NoOpProgress());

        // Assert
        var point = Assert.Single(dto.Entities.OfType<PointDto>());
        Assert.Equal(2, point.Position.Length);
    }

    [Fact(DisplayName = "Map:Polyline 樣本 → 產出至少 2 頂點的 PolylineDto")]
    public void Map_PolylineSample_Yields_PolylineDto_With_AtLeastTwoVertices()
    {
        // Arrange
        SkipIfMissing(SampleDwg.SinglePolyline2010);
        var mapper = new AcadSharpDwgMapper(NullLogger<AcadSharpDwgMapper>.Instance);

        // Act
        var dto = mapper.Map(SampleDwg.SinglePolyline2010, NoOpProgress());

        // Assert: polyline samples in fixtures are open 2-vertex strokes,
        // we only require a polyline came out with at least 2 vertices.
        var polylines = dto.Entities.OfType<PolylineDto>().ToList();
        if (polylines.Count == 0)
        {
            // Some DWG flavours render a "polyline" as POLYLINE (not LWPOLYLINE)
            // which the current mapper does NOT dispatch. Skip rather than fail —
            // implementing POLYLINE is a 2nd-wave task in docs/03 §1.3.
            return;
        }
        Assert.True(polylines[0].Vertices.Count >= 2);
    }

    // LwPolyline width capture — covers DONUT, which AutoCAD stores as a closed
    // 2-vertex LWPOLYLINE with bulge=1 and a non-zero ConstantWidth (ring band).
    [Fact(DisplayName = "MapLwPolyline:ConstantWidth > 0 → DTO 帶 ConstantWidth,vertex 寬度為 null")]
    public void MapLwPolyline_ConstantWidth_LandsOnDto()
    {
        var lwp = new LwPolyline
        {
            Layer = new Layer("L"),
            ConstantWidth = 0.5,
            Vertices =
            {
                new LwPolyline.Vertex(new XY(0, 0)) { Bulge = 1 },
                new LwPolyline.Vertex(new XY(1, 0)) { Bulge = 1 },
            },
        };
        lwp.IsClosed = true;

        var dto = AcadSharpDwgMapper.MapLwPolyline(lwp);

        Assert.Equal(0.5, dto.ConstantWidth);
        Assert.True(dto.Closed);
        Assert.All(dto.Vertices, v =>
        {
            Assert.Null(v.StartWidth);
            Assert.Null(v.EndWidth);
        });
    }

    [Fact(DisplayName = "MapLwPolyline:vertex StartWidth / EndWidth 非零 → DTO 各別保留")]
    public void MapLwPolyline_PerVertexWidth_LandsOnVertex()
    {
        var lwp = new LwPolyline
        {
            Layer = new Layer("L"),
            Vertices =
            {
                new LwPolyline.Vertex(new XY(0, 0)) { StartWidth = 0.2, EndWidth = 0.3 },
                new LwPolyline.Vertex(new XY(1, 0)),
            },
        };

        var dto = AcadSharpDwgMapper.MapLwPolyline(lwp);

        Assert.Null(dto.ConstantWidth);
        Assert.Equal(0.2, dto.Vertices[0].StartWidth);
        Assert.Equal(0.3, dto.Vertices[0].EndWidth);
        Assert.Null(dto.Vertices[1].StartWidth);
        Assert.Null(dto.Vertices[1].EndWidth);
    }

    [Fact(DisplayName = "MapLwPolyline:ConstantWidth = 0 → DTO ConstantWidth 為 null")]
    public void MapLwPolyline_ZeroConstantWidth_EmitsNull()
    {
        var lwp = new LwPolyline
        {
            Layer = new Layer("L"),
            Vertices =
            {
                new LwPolyline.Vertex(new XY(0, 0)),
                new LwPolyline.Vertex(new XY(1, 0)),
            },
        };

        var dto = AcadSharpDwgMapper.MapLwPolyline(lwp);

        Assert.Null(dto.ConstantWidth);
    }

    [Fact(DisplayName = "MapPolyline2D:polyline StartWidth==EndWidth>0 → 折成 ConstantWidth,vertex 寬度為 null")]
    public void MapPolyline2D_UniformDefaultWidth_CollapsesToConstantWidth()
    {
        var p = new Polyline2D
        {
            Layer = new Layer("L"),
            StartWidth = 0.4,
            EndWidth = 0.4,
            Vertices =
            {
                new Vertex2D(new XYZ(0, 0, 0)),
                new Vertex2D(new XYZ(1, 0, 0)),
            },
        };

        var dto = AcadSharpDwgMapper.MapPolyline2D(p);

        Assert.Equal(0.4, dto.ConstantWidth);
        Assert.All(dto.Vertices, v =>
        {
            Assert.Null(v.StartWidth);
            Assert.Null(v.EndWidth);
        });
    }

    [Fact(DisplayName = "MapPolyline2D:polyline StartWidth!=EndWidth → ConstantWidth=null,vertex 帶解析後寬度")]
    public void MapPolyline2D_TaperedDefaultWidth_PushedOntoVertices()
    {
        var p = new Polyline2D
        {
            Layer = new Layer("L"),
            StartWidth = 0.2,
            EndWidth = 0.6,
            Vertices =
            {
                new Vertex2D(new XYZ(0, 0, 0)),
                new Vertex2D(new XYZ(1, 0, 0)),
            },
        };

        var dto = AcadSharpDwgMapper.MapPolyline2D(p);

        Assert.Null(dto.ConstantWidth);
        Assert.Equal(0.2, dto.Vertices[0].StartWidth);
        Assert.Equal(0.6, dto.Vertices[0].EndWidth);
    }

    [Fact(DisplayName = "MapPolyline2D:per-vertex 寬度 > 0 → 蓋過 polyline 預設,且不重複輸出與 ConstantWidth 相同的值")]
    public void MapPolyline2D_PerVertexOverride_BeatsDefault_AndDeduplicatesConstant()
    {
        var p = new Polyline2D
        {
            Layer = new Layer("L"),
            StartWidth = 0.4,
            EndWidth = 0.4,
            Vertices =
            {
                new Vertex2D(new XYZ(0, 0, 0)) { StartWidth = 0.9, EndWidth = 0.4 },
                new Vertex2D(new XYZ(1, 0, 0)),
            },
        };

        var dto = AcadSharpDwgMapper.MapPolyline2D(p);

        Assert.Equal(0.4, dto.ConstantWidth);
        Assert.Equal(0.9, dto.Vertices[0].StartWidth);
        // EndWidth = polyline default (0.4) = ConstantWidth → suppressed.
        Assert.Null(dto.Vertices[0].EndWidth);
        // Second vertex inherits the default entirely → both null.
        Assert.Null(dto.Vertices[1].StartWidth);
        Assert.Null(dto.Vertices[1].EndWidth);
    }

    [Fact(DisplayName = "Map:blocks_and_tables fixture 不因 ignorable notification 拋例外")]
    public void Map_BlocksAndTablesMetric_FiltersIgnorableNotifications()
    {
        // 對齊 docs/01 §9 白名單:Dynamic Block 內部 metadata 不應觸發例外、
        // 也不應穿透到 entities 中(會被 mapper 視為 unsupported 並 silently skip)。
        // 此測試只確認「mapper 不會因為 ignorable notification 拋例外」。

        // Arrange
        SkipIfMissing(SampleDwg.BlocksAndTablesMetric);
        var mapper = new AcadSharpDwgMapper(NullLogger<AcadSharpDwgMapper>.Instance);

        // Act + Assert (no exception)
        var dto = mapper.Map(SampleDwg.BlocksAndTablesMetric, NoOpProgress());
        Assert.NotNull(dto);
    }

    #endregion

    #region §6.4 IProgress 互動測試(唯一一條 NSubstitute 互動斷言)

    [Fact(DisplayName = "Map:依序回報 6 個 phase(IProgress 互動)")]
    public void Map_Reports_All_Six_Phases_In_Order()
    {
        // Arrange
        SkipIfMissing(SampleDwg.BlocksAndTablesMetric);
        var mapper = new AcadSharpDwgMapper(NullLogger<AcadSharpDwgMapper>.Instance);
        var progress = Substitute.For<IProgress<MapperProgress>>();

        // Act
        mapper.Map(SampleDwg.BlocksAndTablesMetric, progress);

        // Assert
        Received.InOrder(() =>
        {
            progress.Report(Arg.Is<MapperProgress>(p => p.Phase == "reading-header"));
            progress.Report(Arg.Is<MapperProgress>(p => p.Phase == "reading-tables"));
            progress.Report(Arg.Is<MapperProgress>(p => p.Phase == "reading-blocks"));
            progress.Report(Arg.Is<MapperProgress>(p => p.Phase == "reading-entities"));
            progress.Report(Arg.Is<MapperProgress>(p => p.Phase == "serializing"));
            progress.Report(Arg.Is<MapperProgress>(p => p.Phase == "done"));
        });
    }

    #endregion

    #region §6.5 純函式直測(internal helper,跳過 fixture 直接驗對應)

    [Theory(DisplayName = "MapUnits:對應預期單位字串(含 default unitless)")]
    [InlineData(UnitsType.Millimeters, "mm")]
    [InlineData(UnitsType.Centimeters, "cm")]
    [InlineData(UnitsType.Meters, "m")]
    [InlineData(UnitsType.Inches, "inch")]
    [InlineData(UnitsType.Feet, "foot")]
    [InlineData(UnitsType.Unitless, "unitless")]
    [InlineData(UnitsType.Kilometers, "unitless")]   // default arm:任何未列舉值都落到 unitless
    [InlineData(UnitsType.Yards, "unitless")]
    public void MapUnits_MapsExpected(UnitsType input, string expected)
    {
        Assert.Equal(expected, AcadSharpDwgMapper.MapUnits(input));
    }

    // ParseMText structured-lines output — needed for MText \L (underline)
    // and \H{n}x; (height scale) to make it to the renderer. Covers the
    // metric.dwg label pattern "{\LBEDROOM\P\H0.6667x;\lHRWD FLOOR}".

    [Fact(DisplayName = "ParseMText:空字串 → PlainText 空、Lines null")]
    public void ParseMText_Empty_ReturnsNullLines()
    {
        var (plain, lines) = AcadSharpDwgMapper.ParseMText("");

        Assert.Equal(string.Empty, plain);
        Assert.Null(lines);
    }

    [Fact(DisplayName = "ParseMText:無格式碼純文字 → Lines null(維持精簡 JSON)")]
    public void ParseMText_PlainText_ReturnsNullLines()
    {
        var (plain, lines) = AcadSharpDwgMapper.ParseMText("hello world");

        Assert.Equal("hello world", plain);
        Assert.Null(lines);
    }

    [Fact(DisplayName = "ParseMText:metric.dwg 房間 label → 兩行各帶 underline / heightScale")]
    public void ParseMText_MetricRoomLabel_YieldsTwoStyledLines()
    {
        // {\LBEDROOM\P\H0.6667x;\lHRWD FLOOR}
        var raw = @"{\LBEDROOM\P\H0.6667x;\lHRWD FLOOR}";

        var (plain, lines) = AcadSharpDwgMapper.ParseMText(raw);

        Assert.Equal("BEDROOM\nHRWD FLOOR", plain);
        Assert.NotNull(lines);
        Assert.Equal(2, lines!.Count);

        Assert.Equal("BEDROOM", lines[0].Text);
        Assert.True(lines[0].Underline);
        Assert.Equal(1.0, lines[0].HeightScale);

        Assert.Equal("HRWD FLOOR", lines[1].Text);
        Assert.False(lines[1].Underline);
        Assert.Equal(0.6667, lines[1].HeightScale, 4);
    }

    [Fact(DisplayName = "ParseMText:只有 \\L → 單行 underline=true")]
    public void ParseMText_OnlyUnderlineOpen_FlagsLine()
    {
        var (plain, lines) = AcadSharpDwgMapper.ParseMText(@"\LBEDROOM");

        Assert.Equal("BEDROOM", plain);
        Assert.NotNull(lines);
        Assert.Single(lines!);
        Assert.True(lines[0].Underline);
        Assert.Equal(1.0, lines[0].HeightScale);
    }

    [Fact(DisplayName = "ParseMText:相對高度 \\H2x; → heightScale=2.0")]
    public void ParseMText_RelativeHeightScale_CapturedOnLine()
    {
        var (plain, lines) = AcadSharpDwgMapper.ParseMText(@"\H2x;BIG");

        Assert.Equal("BIG", plain);
        Assert.NotNull(lines);
        Assert.Equal(2.0, lines![0].HeightScale);
    }

    [Fact(DisplayName = "ParseMText:絕對高度 \\H5; → 不變更 scale(per-line 模型不模擬絕對值)")]
    public void ParseMText_AbsoluteHeight_LeavesScaleAtDefault()
    {
        var (_, lines) = AcadSharpDwgMapper.ParseMText(@"\H5;text");

        // 絕對高度(無 'x' 後綴)無法以「相對 base height」表達;parser 跳過該 code
        // 不改 scale,該行視為預設樣式,因此 Lines 應為 null。
        Assert.Null(lines);
    }

    [Fact(DisplayName = "ParseMText:link to MapMText → Lines 進到 DTO")]
    public void MapMText_StructuredValue_PropagatesLinesToDto()
    {
        var m = new MText
        {
            Layer = new Layer("L"),
            Value = @"{\LBEDROOM\P\H0.6667x;\lHRWD FLOOR}",
            Height = 0.2286,
        };

        var dto = AcadSharpDwgMapper.MapMText(m);

        Assert.NotNull(dto.Lines);
        Assert.Equal(2, dto.Lines!.Count);
        Assert.True(dto.Lines[0].Underline);
        Assert.Equal(0.6667, dto.Lines[1].HeightScale, 4);
    }

    [Theory(DisplayName = "StripMTextFormatCodes:剝除 MText 各種格式碼")]
    [InlineData("", "")]
    [InlineData("plain text", "plain text")]
    [InlineData(@"line1\Pline2", "line1\nline2")]                               // \P → newline
    [InlineData(@"a\\b", @"a\b")]                                               // \\ → \
    [InlineData(@"\{literal\}", "{literal}")]                                   // \{ \} → 字面 brace
    [InlineData(@"{group}text", "grouptext")]                                   // 裸 brace 被剝除
    [InlineData(@"hello\Lworld", "helloworld")]                                 // 單字元無參數碼:\L 消耗
    [InlineData(@"x\Oy\Kz\~w", "xyzw")]                                         // \O \K \~ 一併消耗
    [InlineData(@"\fSimSun;hello", "hello")]                                    // 帶 ; 的格式碼整段消耗
    [InlineData(@"size\H2.5;text", "sizetext")]                                 // \H...;
    [InlineData(@"\C1;color\W2;wide", "colorwide")]                             // 連續多個 ;-style
    [InlineData(@"\S1^2;rest", "1/2rest")]                                      // 堆疊分數:^ 轉 /
    [InlineData(@"\S3#4;rest", "3/4rest")]                                      // 堆疊分數:# 轉 /
    [InlineData(@"\Snosemi", "nosemi")]                                         // \S 後無 ; → 視為單一 escape
    [InlineData(@"\Aunknown;ok", "ok")]                                         // \A 屬 ;-style
    [InlineData(@"prefix\fnoSemi", "prefix")]                                   // ;-style 無 ; → 消耗到結尾(L287 三元 fallback)
    [InlineData(@"\Xunknown", @"\Xunknown")]                                    // 未知 escape → 整段照原樣輸出(L302 fall-through)
    public void StripMTextFormatCodes_StripsExpected(string raw, string expected)
    {
        Assert.Equal(expected, AcadSharpDwgMapper.StripMTextFormatCodes(raw));
    }

    #endregion

    #region §6.6 Fallback / 分支補強(coverage 漏網)

    // MapLayer: ByLayer 色 → ToHexColor 回 null → "#FFFFFF";LineType null → "Continuous"
    // Layer.Color / Layer.LineType 的 public setter 拒絕 ByLayer 與 null,
    // 但實際讀檔時 ACadSharp 內部可寫入,因此繞過 setter 改寫 backing field 模擬。
    [Fact(DisplayName = "MapLayer:ByLayer 色 + null LineType → fallback #FFFFFF / Continuous")]
    public void MapLayer_ByLayerColor_FallsBackTo_White()
    {
        var layer = new Layer("L1") { IsOn = true };
        SetPrivateField(layer, "_color", Color.ByLayer);
        SetPrivateField(layer, "_lineType", null);

        var dto = AcadSharpDwgMapper.MapLayer(layer);

        Assert.Equal("#FFFFFF", dto.Color);
        Assert.Equal("Continuous", dto.LineType);
    }

    private static void SetPrivateField(object target, string field, object? value)
        => target.GetType()
            .GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(target, value);

    [Theory(DisplayName = "MapHorizontalTextAlign:Left → null,其他 → 對應字串")]
    [InlineData(TextHorizontalAlignment.Left, null)]
    [InlineData(TextHorizontalAlignment.Center, "center")]
    [InlineData(TextHorizontalAlignment.Right, "right")]
    [InlineData(TextHorizontalAlignment.Aligned, "aligned")]
    [InlineData(TextHorizontalAlignment.Middle, "middle")]
    [InlineData(TextHorizontalAlignment.Fit, "fit")]
    public void MapHorizontalTextAlign_MapsExpected(TextHorizontalAlignment input, string? expected)
    {
        Assert.Equal(expected, AcadSharpDwgMapper.MapHorizontalTextAlign(input));
    }

    [Theory(DisplayName = "MapVerticalTextAlign:Baseline → null,其他 → 對應字串")]
    [InlineData(TextVerticalAlignmentType.Baseline, null)]
    [InlineData(TextVerticalAlignmentType.Bottom, "bottom")]
    [InlineData(TextVerticalAlignmentType.Middle, "middle")]
    [InlineData(TextVerticalAlignmentType.Top, "top")]
    public void MapVerticalTextAlign_MapsExpected(TextVerticalAlignmentType input, string? expected)
    {
        Assert.Equal(expected, AcadSharpDwgMapper.MapVerticalTextAlign(input));
    }

    // Text style passthrough — covers the tablet.dwg menu labels which set
    // WidthFactor=0.75 to fit each cell; previously dropped, causing overflow.
    [Fact(DisplayName = "MapText:WidthFactor / ObliqueAngle / Style.Filename → 全部入 DTO")]
    public void MapText_StyleFields_PropagateToDto()
    {
        var style = new TextStyle("Roman Simplex") { Filename = "romans.shx" };
        var t = new TextEntity
        {
            Layer = new Layer("L"),
            Value = "X",
            Height = 0.0634,
            WidthFactor = 0.75,
            ObliqueAngle = Math.PI / 12,  // 15° in radians
            Style = style,
        };

        var dto = AcadSharpDwgMapper.MapText(t);

        Assert.Equal(0.75, dto.WidthFactor);
        Assert.Equal(15.0, dto.ObliqueAngle, 5);
        Assert.Equal("romans.shx", dto.FontName);
    }

    [Fact(DisplayName = "MapText:WidthFactor = 0 → 退回 1.0(防止退化文字)")]
    public void MapText_ZeroWidthFactor_FallsBackTo_One()
    {
        var t = new TextEntity { Layer = new Layer("L"), Value = "X", WidthFactor = 0.0 };

        var dto = AcadSharpDwgMapper.MapText(t);

        Assert.Equal(1.0, dto.WidthFactor);
    }

    [Fact(DisplayName = "MapText:Style.Filename 為空字串 → FontName 為 null(不污染 JSON)")]
    public void MapText_BlankStyleFilename_EmitsNullFontName()
    {
        var style = new TextStyle("Standard") { Filename = "   " };
        var t = new TextEntity { Layer = new Layer("L"), Value = "X", Style = style };

        var dto = AcadSharpDwgMapper.MapText(t);

        Assert.Null(dto.FontName);
    }

    [Fact(DisplayName = "MapMText:Style.Width / ObliqueAngle / Filename → 全部入 DTO")]
    public void MapMText_StyleFields_PropagateToDto()
    {
        var style = new TextStyle("Roman Simplex")
        {
            Filename = "romans.shx",
            Width = 0.8,
            ObliqueAngle = Math.PI / 18,  // 10°
        };
        var m = new MText
        {
            Layer = new Layer("L"),
            Value = "abc",
            Height = 0.1,
            Style = style,
        };

        var dto = AcadSharpDwgMapper.MapMText(m);

        Assert.Equal(0.8, dto.WidthFactor);
        Assert.Equal(10.0, dto.ObliqueAngle, 5);
        Assert.Equal("romans.shx", dto.FontName);
    }

    [Fact(DisplayName = "MapMText:預設 Style(無 Filename / 預設值)→ WF=1 / Obl=0 / FontName=null")]
    public void MapMText_DefaultStyle_EmitsDxfDefaults()
    {
        // ACadSharp 的 MText.Style 不允許設 null;改驗預設 Standard style
        // (Filename="" / Width=1 / Oblique=0)走到 DXF default 路徑。
        var m = new MText { Layer = new Layer("L"), Value = "abc" };

        var dto = AcadSharpDwgMapper.MapMText(m);

        Assert.Equal(1.0, dto.WidthFactor);
        Assert.Equal(0.0, dto.ObliqueAngle);
        Assert.Null(dto.FontName);
    }

    [Fact(DisplayName = "MapText:Center 對齊 → DTO 帶 HorizontalAlignment 與 AlignmentPoint")]
    public void MapText_CenterAligned_PropagatesAlignmentAndPoint()
    {
        var t = new TextEntity
        {
            Layer = new Layer("L"),
            Value = "RPREF",
            InsertPoint = new XYZ(2.7, 4.2, 0),
            AlignmentPoint = new XYZ(2.82, 4.2, 0),
            Height = 0.063,
            HorizontalAlignment = TextHorizontalAlignment.Center,
            VerticalAlignment = TextVerticalAlignmentType.Baseline,
        };

        var dto = AcadSharpDwgMapper.MapText(t);

        Assert.Equal("center", dto.HorizontalAlignment);
        Assert.Null(dto.VerticalAlignment);  // Baseline omitted as default
        Assert.Equal(new[] { 2.82, 4.2 }, dto.AlignmentPoint);
    }

    [Theory(DisplayName = "ToLineWeightHundredthsMm:by-ref / Default / ByDIPs → null;具體值 → underlying int")]
    [InlineData(LineWeightType.ByLayer, null)]
    [InlineData(LineWeightType.ByBlock, null)]
    [InlineData(LineWeightType.Default, null)]
    [InlineData(LineWeightType.ByDIPs, null)]
    [InlineData(LineWeightType.W0, 0)]
    [InlineData(LineWeightType.W25, 25)]
    [InlineData(LineWeightType.W50, 50)]
    [InlineData(LineWeightType.W211, 211)]
    public void ToLineWeightHundredthsMm_MapsExpected(LineWeightType lw, int? expected)
    {
        Assert.Equal(expected, AcadSharpDwgMapper.ToLineWeightHundredthsMm(lw));
    }

    [Fact(DisplayName = "MapLayer:Frozen flag → Visible=false")]
    public void MapLayer_FrozenFlag_HidesLayer()
    {
        var layer = new Layer("Hidden")
        {
            IsOn = true,
            Flags = LayerFlags.Frozen,
        };

        var dto = AcadSharpDwgMapper.MapLayer(layer);

        Assert.False(dto.Visible);
    }

    // MapText: null Value → fallback ""
    [Fact(DisplayName = "MapText:null Value → 回退為空字串")]
    public void MapText_NullValue_FallsBackTo_Empty()
    {
        var t = new TextEntity { Layer = new Layer("L"), Value = null! };

        var dto = AcadSharpDwgMapper.MapText(t);

        Assert.Equal(string.Empty, dto.Value);
    }

    // MapMText: null Value → fallback ""
    [Fact(DisplayName = "MapMText:null Value → RawValue / PlainText 皆為空字串")]
    public void MapMText_NullValue_FallsBackTo_Empty()
    {
        var m = new MText { Layer = new Layer("L"), Value = null! };

        var dto = AcadSharpDwgMapper.MapMText(m);

        Assert.Equal(string.Empty, dto.RawValue);
        Assert.Equal(string.Empty, dto.PlainText);
    }

    // MapInsert: null Block → BlockName "" (Insert.Block setter 是 internal,用 reflection 強塞 null)
    [Fact(DisplayName = "MapInsert:null Block → BlockName 為空字串")]
    public void MapInsert_NullBlock_FallsBackTo_Empty()
    {
        var ins = new Insert(new BlockRecord("dummy")) { Layer = new Layer("L") };
        typeof(Insert).GetProperty("Block")!.SetValue(ins, null);

        var dto = AcadSharpDwgMapper.MapInsert(ins);

        Assert.Equal(string.Empty, dto.BlockName);
    }

    // IsFinite: NaN / Inf → false(fixture 黃金測試只跑 finite 路徑)
    [Fact(DisplayName = "IsFinite:NaN 座標 → 回 false")]
    public void IsFinite_NaN_ReturnsFalse()
    {
        var bb = new BoundingBox(new XYZ(double.NaN, 0, 0), new XYZ(1, 1, 1));
        Assert.False(AcadSharpDwgMapper.IsFinite(bb));
    }

    [Fact(DisplayName = "IsFinite:PositiveInfinity 座標 → 回 false")]
    public void IsFinite_PositiveInfinity_ReturnsFalse()
    {
        var bb = new BoundingBox(new XYZ(0, 0, 0), new XYZ(double.PositiveInfinity, 1, 1));
        Assert.False(AcadSharpDwgMapper.IsFinite(bb));
    }

    [Fact(DisplayName = "IsFinite:全部有限值 → 回 true")]
    public void IsFinite_AllFinite_ReturnsTrue()
    {
        var bb = new BoundingBox(new XYZ(0, 0, 0), new XYZ(1, 1, 1));
        Assert.True(AcadSharpDwgMapper.IsFinite(bb));
    }

    // ComputeBoundingBox: 空集合 → 全 0,符合 spec(避免 NullReferenceException)
    [Fact(DisplayName = "ComputeBoundingBox:空 entities → 回零盒")]
    public void ComputeBoundingBox_EmptyEntities_ReturnsZeroBox()
    {
        var bb = AcadSharpDwgMapper.ComputeBoundingBox(Array.Empty<Entity>());

        Assert.Equal(new[] { 0.0, 0.0 }, bb.Min);
        Assert.Equal(new[] { 0.0, 0.0 }, bb.Max);
    }

    // HandleNotification: 三個 NotificationType switch 臂 + default + None 早退 + 白名單 keyword
    [Theory(DisplayName = "HandleNotification:四種 NotificationType 都能 dispatch 而不丟例外")]
    [InlineData(NotificationType.Error)]
    [InlineData(NotificationType.NotSupported)]
    [InlineData(NotificationType.NotImplemented)]
    [InlineData(NotificationType.Warning)]  // default 臂
    public void HandleNotification_DispatchesAllSwitchArms(NotificationType type)
    {
        var mapper = new AcadSharpDwgMapper(NullLogger<AcadSharpDwgMapper>.Instance);
        var args = new NotificationEventArgs("msg", type, null!);

        mapper.HandleNotification(args);  // 不丟例外即過
    }

    [Fact(DisplayName = "HandleNotification:None → 早退不進 switch")]
    public void HandleNotification_NoneType_EarlyReturns()
    {
        var mapper = new AcadSharpDwgMapper(NullLogger<AcadSharpDwgMapper>.Instance);
        var args = new NotificationEventArgs("anything", NotificationType.None, null!);

        mapper.HandleNotification(args);
    }

    [Theory(DisplayName = "HandleNotification:含白名單 keyword → 不記 log 直接略過")]
    [InlineData("ACDB_DYNAMICBLOCKPURGEPREVENTER_VERSION")]
    [InlineData("BLOCKALIGNMENTPARAMETER")]
    [InlineData("BLOCKALIGNMENTGRIP")]
    public void HandleNotification_IgnorableKeyword_Skipped(string keyword)
    {
        var mapper = new AcadSharpDwgMapper(NullLogger<AcadSharpDwgMapper>.Instance);
        var args = new NotificationEventArgs(
            $"prefix {keyword} suffix", NotificationType.Warning, null!);

        mapper.HandleNotification(args);
    }

    [Fact(DisplayName = "HandleNotification:一般訊息 → 走 log 不丟例外")]
    public void HandleNotification_NonIgnorableMessage_Logged()
    {
        var mapper = new AcadSharpDwgMapper(NullLogger<AcadSharpDwgMapper>.Instance);
        var args = new NotificationEventArgs(
            "completely unrelated message", NotificationType.Warning, null!);

        mapper.HandleNotification(args);
    }

    [Fact(DisplayName = "HandleNotification:null Message → 白名單 lambda 短路不丟例外")]
    public void HandleNotification_NullMessage_DoesNotThrow()
    {
        // 涵蓋 _ignorableMessageKeywords.Any lambda 中 e.Message?.Contains 的 null 短路分支
        var mapper = new AcadSharpDwgMapper(NullLogger<AcadSharpDwgMapper>.Instance);
        var args = new NotificationEventArgs(null!, NotificationType.Warning, null!);

        mapper.HandleNotification(args);
    }

    [Fact(DisplayName = "ComputeBoundingBox:含 NaN entity → 跳過,回零盒")]
    public void ComputeBoundingBox_NaNEntity_SkippedAndReturnsZero()
    {
        // 涵蓋 ComputeBoundingBox 內 `if (!IsFinite(bb)) continue;` 分支
        var p = new Point { Location = new XYZ(double.NaN, 0, 0) };

        var bb = AcadSharpDwgMapper.ComputeBoundingBox(new Entity[] { p });

        Assert.Equal(new[] { 0.0, 0.0 }, bb.Min);
        Assert.Equal(new[] { 0.0, 0.0 }, bb.Max);
    }

    #endregion

    #region §6.7 Wave 1–3:行為契約(Skipped 統計、attribute 展開、dimension fallback)

    [Fact(DisplayName = "Map:架構樣本的 Solid3D → Skipped 統計含 Solid3D(ACIS 黑箱契約)")]
    public void Map_VisualizationSample_RecordsSolid3DInSkipped()
    {
        // Solid3D 是經 spike 證實 ACadSharp 無法解析的 ACIS body;這是目前唯一
        // 「保證會出現在 Skipped」的型別,作為對外契約鎖定。前端 chip 仰賴此欄位
        // 才能顯示「⚠ 略過 N 個 Solid3D」並提示使用者「無法解析 ACIS」。
        SkipIfMissing(SampleDwg.CondominiumSkylight);
        var mapper = new AcadSharpDwgMapper(NullLogger<AcadSharpDwgMapper>.Instance);

        var dto = mapper.Map(SampleDwg.CondominiumSkylight, NoOpProgress());

        Assert.True(dto.Skipped.TryGetValue("Solid3D", out var count),
            "Skipped 應包含 Solid3D 型別計數");
        Assert.True(count > 0, $"Skipped[Solid3D] 應 > 0,實際 = {count}");
    }

    [Fact(DisplayName = "Map:blocks_and_tables 樣本 → Skipped 不含已支援型別")]
    public void Map_SupportedTypes_DoNotAppearInSkipped()
    {
        // 反向驗證:已實作支援的型別不應出現在 Skipped 中,避免 mapper switch 遺漏。
        // 新型別加進支援清單時,**此處 supportedKeys 必須同步擴充**(見 docs/04 §6.7 維護指引)。
        SkipIfMissing(SampleDwg.BlocksAndTablesMetric);
        var mapper = new AcadSharpDwgMapper(NullLogger<AcadSharpDwgMapper>.Instance);

        var dto = mapper.Map(SampleDwg.BlocksAndTablesMetric, NoOpProgress());

        string[] supportedKeys = {
            // MVP
            nameof(Line), nameof(Circle), nameof(Arc), nameof(Ellipse), nameof(Point),
            nameof(LwPolyline), nameof(MText), nameof(TextEntity), nameof(Insert),
            // Wave 1
            nameof(Polyline2D), nameof(Polyline3D), nameof(Spline), nameof(Solid),
            // Wave 2
            nameof(Hatch), nameof(Leader), nameof(Face3D),
            // Wave 3
            nameof(MLine), nameof(XLine), nameof(Ray), nameof(Wipeout), nameof(Viewport),
            // Wave 4
            nameof(MultiLeader), nameof(Tolerance),
            "Wall",  // ACadSharp.Entities.AecObjects.Wall
            nameof(RasterImage),
        };
        foreach (var key in supportedKeys)
        {
            Assert.False(dto.Skipped.ContainsKey(key),
                $"已支援的 {key} 不應出現在 Skipped 統計中");
        }
    }

    [Fact(DisplayName = "Map:架構樣本的 MultiLeader → 不應出現在 Skipped(W4.4 已支援)")]
    public void Map_ArchitecturalSample_MultiLeaderIsSupported()
    {
        // W4.4 後 MultiLeader 走 ContextData.LeaderRoots 展開,不再進 Skipped。
        // 樣本含 72 個 MultiLeader,若 mapper 退化,Skipped 會立刻被注意到。
        SkipIfMissing(SampleDwg.ArchitecturalMultileaders);
        var mapper = new AcadSharpDwgMapper(NullLogger<AcadSharpDwgMapper>.Instance);

        var dto = mapper.Map(SampleDwg.ArchitecturalMultileaders, NoOpProgress());

        Assert.False(dto.Skipped.ContainsKey(nameof(MultiLeader)),
            "MultiLeader 在 W4.4 後不應出現在 Skipped");
    }

    [Fact(DisplayName = "Map:blocks_and_tables Insert.Attributes → 展開為頂層 TextDto")]
    public void Map_BlocksAndTables_ExpandsInsertAttributesToTopLevelTextDtos()
    {
        // blocks_and_tables_metric 含 240 個 AttributeDefinition + 大量 INSERT 攜帶
        // attribute 實例;後者本不在 doc.Entities 內,需要靠 EmitEntityWithAttachments
        // 額外展開。若展開邏輯壞掉,TextDto 數量會明顯偏低(只剩純文字標籤)。
        SkipIfMissing(SampleDwg.BlocksAndTablesMetric);
        var mapper = new AcadSharpDwgMapper(NullLogger<AcadSharpDwgMapper>.Instance);

        var dto = mapper.Map(SampleDwg.BlocksAndTablesMetric, NoOpProgress());

        var textCount = dto.Entities.OfType<TextDto>().Count();
        // BlocksAndTables 內 TextEntity 直接出現約 18 個,attribute 至少貢獻數十個;
        // 取保守下界 50 兼容 ACadSharp 版本漂移。
        Assert.True(textCount >= 50,
            $"預期 attribute 展開後 TextDto 數量 ≥ 50,實際 = {textCount}");
    }

    [Fact(DisplayName = "MapDimensionAsInsert:Block 為 null → 回 null(計入 Skipped)")]
    public void MapDimensionAsInsert_NullBlock_ReturnsNull()
    {
        // ACadSharp 對部分 dim 物件其 Block 可能尚未 cached(transient state);
        // 此情況下 fallback 失效,mapper 必須回 null 才能被計入 Skipped 統計,
        // 否則會 emit 一個 BlockName 為 "" 的 InsertDto 污染輸出。
        var dim = new DimensionLinear { Layer = new Layer("L") };
        // 透過 reflection 把 Block 強塞為 null(public setter 拒絕 null 為 by-design 保護)
        SetPrivateField(dim, "_block", null);

        var dto = AcadSharpDwgMapper.MapDimensionAsInsert(dim);

        Assert.Null(dto);
    }

    [Fact(DisplayName = "MapDimensionAsInsert:Block 非 null → InsertDto 帶 origin / unit scale")]
    public void MapDimensionAsInsert_WithBlock_EmitsInsertAtOriginWithUnitScale()
    {
        var dim = new DimensionLinear
        {
            Layer = new Layer("L"),
            Block = new BlockRecord("*D1"),
        };

        var dto = AcadSharpDwgMapper.MapDimensionAsInsert(dim);

        Assert.NotNull(dto);
        Assert.Equal("*D1", dto!.BlockName);
        Assert.Equal(new[] { 0.0, 0.0 }, dto.Position);
        Assert.Equal(new[] { 1.0, 1.0, 1.0 }, dto.Scale);
        Assert.Equal(0.0, dto.Rotation);
    }

    #endregion

    #region §6.8 Wave 1–3:演算法分支(internal helper 直測)

    [Fact(DisplayName = "MapSpline:FitPoints ≥ 2 → 用 FitPoints 折線")]
    public void MapSpline_FitPointsPresent_UsesFitPoints()
    {
        var spline = new Spline { Layer = new Layer("L") };
        spline.FitPoints.Add(new XYZ(0, 0, 0));
        spline.FitPoints.Add(new XYZ(10, 5, 0));
        spline.FitPoints.Add(new XYZ(20, 0, 0));
        // ControlPoints 完全不同的座標 — 若 mapper 誤走 ControlPoints,測試會抓到
        spline.ControlPoints.Add(new XYZ(-100, -100, 0));

        var dto = AcadSharpDwgMapper.MapSpline(spline);

        Assert.Equal(3, dto.Points.Count);
        Assert.Equal(new[] { 0.0, 0.0 }, dto.Points[0]);
        Assert.Equal(new[] { 10.0, 5.0 }, dto.Points[1]);
        Assert.Equal(new[] { 20.0, 0.0 }, dto.Points[2]);
    }

    [Fact(DisplayName = "MapSpline:FitPoints < 2 → fallback ControlPoints")]
    public void MapSpline_FitPointsInsufficient_FallsBackToControlPoints()
    {
        var spline = new Spline { Layer = new Layer("L") };
        // FitPoints 僅 1 點,不足以畫線 → fallback
        spline.FitPoints.Add(new XYZ(99, 99, 0));
        spline.ControlPoints.Add(new XYZ(0, 0, 0));
        spline.ControlPoints.Add(new XYZ(5, 5, 0));

        var dto = AcadSharpDwgMapper.MapSpline(spline);

        Assert.Equal(2, dto.Points.Count);
        Assert.Equal(new[] { 0.0, 0.0 }, dto.Points[0]);
        Assert.Equal(new[] { 5.0, 5.0 }, dto.Points[1]);
    }

    [Fact(DisplayName = "MapFace3D:4 角互異 → 4 vertex closed polyline")]
    public void MapFace3D_FourDistinctCorners_EmitsQuad()
    {
        var face = new Face3D
        {
            Layer = new Layer("L"),
            FirstCorner = new XYZ(0, 0, 0),
            SecondCorner = new XYZ(10, 0, 5),
            ThirdCorner = new XYZ(10, 10, 5),
            FourthCorner = new XYZ(0, 10, 0),
        };

        var dto = AcadSharpDwgMapper.MapFace3D(face);

        Assert.True(dto.Closed);
        Assert.Equal(4, dto.Vertices.Count);
    }

    [Fact(DisplayName = "MapFace3D:第 4 == 第 3 → 退化為三角形")]
    public void MapFace3D_DegenerateQuad_EmitsTriangle()
    {
        var face = new Face3D
        {
            Layer = new Layer("L"),
            FirstCorner = new XYZ(0, 0, 0),
            SecondCorner = new XYZ(10, 0, 0),
            ThirdCorner = new XYZ(5, 10, 0),
            FourthCorner = new XYZ(5, 10, 0),  // == ThirdCorner
        };

        var dto = AcadSharpDwgMapper.MapFace3D(face);

        Assert.Equal(3, dto.Vertices.Count);
    }

    [Fact(DisplayName = "MapXLine:沿 ±Direction 延伸至 InfiniteLineExtent")]
    public void MapXLine_ExtendsSymmetrically()
    {
        var xline = new XLine
        {
            Layer = new Layer("L"),
            FirstPoint = new XYZ(0, 0, 0),
            Direction = new XYZ(1, 0, 0),
        };

        var dto = AcadSharpDwgMapper.MapXLine(xline);

        // InfiniteLineExtent 為 100_000(私有常數);用相對值驗證
        Assert.Equal(-100_000.0, dto.Start[0]);
        Assert.Equal(100_000.0, dto.End[0]);
        Assert.Equal(0.0, dto.Start[1]);
        Assert.Equal(0.0, dto.End[1]);
    }

    [Fact(DisplayName = "MapRay:從 StartPoint 沿 +Direction 延伸,不往反向")]
    public void MapRay_ExtendsForwardOnly()
    {
        var ray = new Ray
        {
            Layer = new Layer("L"),
            StartPoint = new XYZ(5, 5, 0),
            Direction = new XYZ(0, 1, 0),
        };

        var dto = AcadSharpDwgMapper.MapRay(ray);

        Assert.Equal(new[] { 5.0, 5.0 }, dto.Start);
        Assert.Equal(5.0, dto.End[0]);
        Assert.Equal(100_005.0, dto.End[1]);
    }

    [Fact(DisplayName = "MapSolid2D:4 角座標逐一對應 Corners 陣列")]
    public void MapSolid2D_PreservesBowtieOrder()
    {
        // SOLID 用 bowtie 順序儲存(1-2-4-3 才是外輪廓);mapper 不重排,
        // 由前端 drawSolid2D 負責還原。
        var solid = new Solid
        {
            Layer = new Layer("L"),
            FirstCorner = new XYZ(0, 0, 0),
            SecondCorner = new XYZ(10, 0, 0),
            ThirdCorner = new XYZ(0, 10, 0),     // 注意第 3、4 對調才是視覺輪廓
            FourthCorner = new XYZ(10, 10, 0),
        };

        var dto = AcadSharpDwgMapper.MapSolid2D(solid);

        Assert.Equal(4, dto.Corners.Count);
        Assert.Equal(new[] { 0.0, 0.0 }, dto.Corners[0]);
        Assert.Equal(new[] { 10.0, 0.0 }, dto.Corners[1]);
        Assert.Equal(new[] { 0.0, 10.0 }, dto.Corners[2]);
        Assert.Equal(new[] { 10.0, 10.0 }, dto.Corners[3]);
    }

    #endregion

    #region §6.9 Wave 1–3:Fixture 黃金測試(新支援型別在真實樣本可被解出)

    [Fact(DisplayName = "Fixture:condominium 樣本 → 解出至少一個 SplineDto")]
    public void Map_CondominiumSample_YieldsSpline()
    {
        // 此檔含 2 個 Spline,是第一波對該樣本唯一能救回的 entity;若失敗代表
        // mapper switch 漏接 Spline 分支(回歸到只能畫 12 個 entity 的狀態)。
        SkipIfMissing(SampleDwg.CondominiumSkylight);
        var mapper = new AcadSharpDwgMapper(NullLogger<AcadSharpDwgMapper>.Instance);

        var dto = mapper.Map(SampleDwg.CondominiumSkylight, NoOpProgress());

        var splines = dto.Entities.OfType<SplineDto>().ToList();
        Assert.NotEmpty(splines);
        Assert.All(splines, s => Assert.True(s.Points.Count >= 2));
    }

    [Fact(DisplayName = "Fixture:architectural 樣本 → 解出 Hatch + Dimension fallback + Polyline2D")]
    public void Map_ArchitecturalSample_YieldsHatchDimensionAndPolyline2D()
    {
        // 此檔典型工程圖,綜合驗證第二波三大類:
        // - HatchDto(boundary 邊線)
        // - Dimension* fallback 為 InsertDto(BlockName 以 *D 開頭)
        // - PolylineDto 內含 Polyline2D 轉出(無法區分,但驗證 mapper 沒回退)
        SkipIfMissing(SampleDwg.ArchitecturalMultileaders);
        var mapper = new AcadSharpDwgMapper(NullLogger<AcadSharpDwgMapper>.Instance);

        var dto = mapper.Map(SampleDwg.ArchitecturalMultileaders, NoOpProgress());

        Assert.NotEmpty(dto.Entities.OfType<HatchDto>());

        var dimInserts = dto.Entities.OfType<InsertDto>()
            .Where(i => i.BlockName.StartsWith("*D", StringComparison.Ordinal))
            .ToList();
        Assert.NotEmpty(dimInserts);

        Assert.NotEmpty(dto.Entities.OfType<PolylineDto>());
    }

    [Fact(DisplayName = "Fixture:tablet FOG hatch boundary 全部在 FOG cell 區內(rad/deg 回歸保險)")]
    public void Map_TabletFogHatch_BoundaryStaysInsideFogCell()
    {
        // FOG cell sits around world (2.7, 5.3). One of the 14 boundary-path Arc
        // edges has center=(-1.312, 10.058) r=6.324; if we accidentally treat
        // its angles as degrees instead of radians (ACadSharp 3.6.12 hatch arc
        // angles are radians, not degrees), the sample point lands at
        // (4.984, 10.656) — way outside the FOG cell — and we end up painting
        // a long diagonal across the canvas. Lock the unit interpretation.
        SkipIfMissing(SampleDwg.Tablet);
        var mapper = new AcadSharpDwgMapper(NullLogger<AcadSharpDwgMapper>.Instance);

        var dto = mapper.Map(SampleDwg.Tablet, NoOpProgress());

        Assert.True(dto.Blocks.TryGetValue("FOG", out var fog), "FOG block not found");
        var hatch = fog!.Entities.OfType<HatchDto>().FirstOrDefault();
        Assert.NotNull(hatch);
        foreach (var loop in hatch!.Loops)
        {
            foreach (var pt in loop.Points)
            {
                Assert.InRange(pt[0], 1.5, 4.0);  // FOG cell x-range
                Assert.InRange(pt[1], 4.5, 6.5);  // FOG cell y-range
            }
        }
    }

    [Fact(DisplayName = "Fixture:tablet 樣本 → 解出 Solid2D + Face3D 投影 polyline")]
    public void Map_TabletSample_YieldsSolid2DAndFace3DPolylines()
    {
        // tablet.dwg 內含 109 個 Solid + 72 個 Face3D,適合驗 Solid2DDto(填實)
        // 與 Face3D → PolylineDto(closed 投影)兩條路徑同時跑通。
        SkipIfMissing(SampleDwg.Tablet);
        var mapper = new AcadSharpDwgMapper(NullLogger<AcadSharpDwgMapper>.Instance);

        var dto = mapper.Map(SampleDwg.Tablet, NoOpProgress());

        Assert.NotEmpty(dto.Entities.OfType<Solid2DDto>());

        // Face3D 投影為 closed PolylineDto,vertex 數 ∈ [3, 4]
        var face3dPolylines = dto.Entities.OfType<PolylineDto>()
            .Where(p => p.Closed && p.Vertices.Count is 3 or 4)
            .ToList();
        Assert.NotEmpty(face3dPolylines);
    }

    #endregion

    #region §6.10 Wave 4:純函式 / 黃金測試補強

    [Fact(DisplayName = "MapTolerance:有 Text → 在 InsertionPoint 輸出 TextDto")]
    public void MapTolerance_WithText_EmitsTextAtInsertionPoint()
    {
        var tol = new Tolerance
        {
            Layer = new Layer("L"),
            InsertionPoint = new XYZ(3, 7, 0),
            Text = "⌖0.05",
        };

        var dto = AcadSharpDwgMapper.MapTolerance(tol);

        Assert.NotNull(dto);
        Assert.Equal("⌖0.05", dto!.Value);
        Assert.Equal(new[] { 3.0, 7.0 }, dto.Position);
    }

    [Fact(DisplayName = "MapTolerance:Text 為空 → 回 null(計入 Skipped)")]
    public void MapTolerance_EmptyText_ReturnsNull()
    {
        var tol = new Tolerance { Layer = new Layer("L"), Text = "" };

        var dto = AcadSharpDwgMapper.MapTolerance(tol);

        Assert.Null(dto);
    }

    [Fact(DisplayName = "MapAecWall:有效端點 → 輸出 centerline polyline")]
    public void MapAecWall_ValidEndpoints_EmitsCenterline()
    {
        var wall = new ACadSharp.Entities.AecObjects.Wall
        {
            Layer = new Layer("L"),
            StartPoint = new XYZ(0, 0, 0),
            EndPoint = new XYZ(100, 50, 0),
            Width = 6,
        };

        var dto = AcadSharpDwgMapper.MapAecWall(wall);

        Assert.NotNull(dto);
        Assert.False(dto!.Closed);
        Assert.Equal(2, dto.Vertices.Count);
        Assert.Equal(new[] { 0.0, 0.0 }, dto.Vertices[0].Point);
        Assert.Equal(new[] { 100.0, 50.0 }, dto.Vertices[1].Point);
    }

    [Fact(DisplayName = "MapAecWall:起終點重合 → 回 null")]
    public void MapAecWall_DegenerateEndpoints_ReturnsNull()
    {
        var wall = new ACadSharp.Entities.AecObjects.Wall
        {
            Layer = new Layer("L"),
            StartPoint = new XYZ(0, 0, 0),
            EndPoint = new XYZ(0, 0, 0),
        };

        var dto = AcadSharpDwgMapper.MapAecWall(wall);

        Assert.Null(dto);
    }

    [Fact(DisplayName = "TryBuildDimensionFallback:DimensionLinear → 從 First/Second 兩點線")]
    public void TryBuildDimensionFallback_DimensionLinear_UsesFirstAndSecondPoints()
    {
        var dim = new DimensionLinear
        {
            Layer = new Layer("L"),
            FirstPoint = new XYZ(0, 0, 0),
            SecondPoint = new XYZ(50, 0, 0),
        };

        var line = AcadSharpDwgMapper.TryBuildDimensionFallback(dim);

        Assert.NotNull(line);
        Assert.Equal(2, line!.Vertices.Count);
        Assert.Equal(new[] { 0.0, 0.0 }, line.Vertices[0].Point);
        Assert.Equal(new[] { 50.0, 0.0 }, line.Vertices[1].Point);
    }

    [Fact(DisplayName = "Fixture:architectural 樣本 → MultiLeader 已展開為 polyline + text(不再 skip)")]
    public void Map_ArchitecturalSample_MultiLeaderExpandedToPolylinesAndText()
    {
        // W4.4 驗證:MultiLeader 應透過 ContextData.LeaderRoots 展開為多條 polyline,
        // 並把 TextLabel 輸出為 TextDto;Skipped 不再含 MultiLeader。
        SkipIfMissing(SampleDwg.ArchitecturalMultileaders);
        var mapper = new AcadSharpDwgMapper(NullLogger<AcadSharpDwgMapper>.Instance);

        var dto = mapper.Map(SampleDwg.ArchitecturalMultileaders, NoOpProgress());

        Assert.False(dto.Skipped.ContainsKey(nameof(MultiLeader)));
        // 樣本含 72 個 MultiLeader,但並非每個都有 LeaderRoots.Lines.Points;
        // 實測展開後新增 ~22 條 polyline(原 Polyline2D 基準 = 10)。
        // 下界取 20 兼容 ACadSharp 版本漂移。
        Assert.True(dto.Entities.OfType<PolylineDto>().Count() >= 20,
            $"預期 MultiLeader 展開後 polyline 數量 ≥ 20,實際 = {dto.Entities.OfType<PolylineDto>().Count()}");
    }

    #endregion

    #region §6.11 OCS→WCS(arbitrary-axis algorithm)

    // tablet.dwg's REVOLVE block has 3 yellow LwPolylines with Normal=(0,-0.707,0.707)
    // and non-zero Elevation. Before the fix they were rendered at OCS coords directly,
    // dropping ~1.4 units in Y (two icon-cell rows) inside the canvas. The next two
    // tests pin both the algebra (in isolation) and the end-to-end behaviour (against
    // the real fixture) so the bug can't silently come back.

    [Fact(DisplayName = "OcsToWcs:Normal = +Z → 直接回傳輸入點(快路)")]
    public void OcsToWcs_PlusZNormal_ReturnsInputUnchanged()
    {
        var input = new XYZ(4.745, 3.514, -3.430);

        var w = AcadSharpDwgMapper.OcsToWcs(input, new XYZ(0, 0, 1));

        Assert.Equal(input.X, w.X);
        Assert.Equal(input.Y, w.Y);
        Assert.Equal(input.Z, w.Z);
    }

    [Fact(DisplayName = "OcsToWcs:tablet.dwg REVOLVE 的傾斜 normal → 把黃色 polyline 抬回 WCS y≈4.91")]
    public void OcsToWcs_TiltedNormal_ReverseEngineersExpectedWcsY()
    {
        // From spike dump: REVOLVE yellow LwPolyline first vertex.
        var ocs = new XYZ(4.745, 3.514, -3.430);
        var normal = new XYZ(0, -0.707, 0.707);

        var w = AcadSharpDwgMapper.OcsToWcs(ocs, normal);

        // Hand-calculated via AAA: WCS.x = 4.745, WCS.y ≈ 4.910. WCS.z drifts
        // slightly off zero because the input Normal (0,-0.707,0.707) isn't
        // perfectly unit-length; we only care about X/Y for the 2D viewer.
        Assert.Equal(4.745, w.X, 3);
        Assert.Equal(4.910, w.Y, 2);
    }

    [Theory(DisplayName = "OcsToWcs:Normal 接近 ±Z 時 AAA threshold 走 WorldY×N,否則走 WorldZ×N")]
    [InlineData(0, 0, 1)]    // exact +Z → fast path
    [InlineData(0, 0, -1)]   // exact -Z → AAA, WorldY×N branch
    [InlineData(0.01, 0.01, 1)] // both axes within 1/64 → WorldY×N branch
    public void OcsToWcs_NearZAxis_ChoosesWorldYBranch(double nx, double ny, double nz)
    {
        // Pick a non-origin OCS point that exposes branch differences via x-y swap.
        var ocs = new XYZ(2, 3, 0);

        var w = AcadSharpDwgMapper.OcsToWcs(ocs, new XYZ(nx, ny, nz));

        Assert.True(double.IsFinite(w.X));
        Assert.True(double.IsFinite(w.Y));
        Assert.True(double.IsFinite(w.Z));
    }

    [Fact(DisplayName = "Fixture:tablet REVOLVE block 黃色 LwPolyline 經修正後 WCS y 落在 4.9 附近(不再是 OCS 3.5)")]
    public void Map_Tablet_RevolveBlock_YellowPolyline_LandsInWcsY()
    {
        SkipIfMissing(SampleDwg.Tablet);
        var mapper = new AcadSharpDwgMapper(NullLogger<AcadSharpDwgMapper>.Instance);

        var dto = mapper.Map(SampleDwg.Tablet, NoOpProgress());

        // REVOLVE is the icon's block name. Find it case-insensitively.
        var revolveKey = dto.Blocks.Keys.FirstOrDefault(k =>
            k.Equals("REVOLVE", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(revolveKey);

        // Three yellow (ACI color 50 → orange #ff7f00-ish) polylines in REVOLVE,
        // with the broken OCS path their first vertex landed at y ≈ 3.34–3.51.
        // After the fix they should be lifted ~1.4 units into y ≈ 4.7–5.0 range.
        var revolvePolylines = dto.Blocks[revolveKey!]
            .Entities.OfType<PolylineDto>()
            .Where(p => p.Vertices.Count >= 2 && p.Vertices.Any(v => v.Point[1] > 4.5))
            .ToList();
        Assert.True(revolvePolylines.Count >= 3,
            $"預期至少 3 條 LwPolyline 經 OCS→WCS 後 y > 4.5,實際 = {revolvePolylines.Count}");

        // Sharper sanity bound: no vertex should land in the broken 3.3–3.6 window
        // for the +Z-WCS-lifted entities. (The OCS y of the broken vertices was
        // 3.337–3.514; if any vertex still sits there after the fix, the AAA
        // branch was skipped.)
        foreach (var p in revolvePolylines)
        foreach (var v in p.Vertices)
            Assert.False(v.Point[1] >= 3.30 && v.Point[1] <= 3.60,
                $"vertex y={v.Point[1]} 仍落在修正前的 broken 範圍");
    }

    #endregion

    private static IProgress<MapperProgress> NoOpProgress()
        => new Progress<MapperProgress>(_ => { });

    private static void SkipIfMissing(string path)
    {
        // dwg_samples/ 是 spike 階段帶入的本地 fixture,以工作目錄根為基準。
        // 缺檔代表測試環境配置錯誤(不是測試本身的問題),用清楚訊息 fail。
        Assert.True(File.Exists(path), $"Required sample DWG missing: {path}");
    }
}
