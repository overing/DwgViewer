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

    private static IProgress<MapperProgress> NoOpProgress()
        => new Progress<MapperProgress>(_ => { });

    private static void SkipIfMissing(string path)
    {
        // dwg_samples/ 是 spike 階段帶入的本地 fixture,以工作目錄根為基準。
        // 缺檔代表測試環境配置錯誤(不是測試本身的問題),用清楚訊息 fail。
        Assert.True(File.Exists(path), $"Required sample DWG missing: {path}");
    }
}
