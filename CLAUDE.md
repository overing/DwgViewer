# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Interaction Language

與使用者互動一律使用**繁體中文**,僅在以下情況保留英文:
- 技術名詞(例如 `Minimal API`、`DI container`、`endpoint`)
- 程式碼符號、檔名、命令列輸出
- 引用設定檔或第三方 API 名稱

程式碼註解、commit message、變數命名仍使用英文。

## Project Goal

製作一個簡易的 Web 應用程式:

1. 前端網頁讓使用者上傳 AutoCAD **DWG** 檔案
2. 後端接收 DWG → 解析其結構(layers、entities、blocks、座標等)→ 回傳結構化 **JSON**
3. 前端依據回傳的 JSON,嘗試在 canvas/SVG 上**重新繪製**該 DWG 的內容

後端為 ASP.NET Core 10 Web API(`net10.0`);前端最小骨架(上傳 → SSE 進度遮罩 → Canvas 渲染)以靜態檔案落在 `src/DwgViewer/wwwroot/`,由同一個 ASP.NET Core 應用 `app.UseStaticFiles()` 提供。功能視覺正確性尚未實機瀏覽器驗證。

## Current State

**MVP 階段**:正規 4 端點 + Channel 工作佇列 + BackgroundService worker + 靜態前端 + 整合測試已就位。`docs/03 §3` MVP Definition of Done 的 UI 視覺項仍待瀏覽器實機驗證。

### Solution 結構

```
DwgViewer.slnx                     ← XML solution(.NET 9+ 格式)
├── Directory.Build.props          ← UseArtifactsOutput + RunSettingsFilePath
├── coverage.runsettings           ← VSTest coverage 規則(由 Directory.Build.props 自動套用)
├── global.json                    ← 釘選 SDK 10.0.300(rollForward=latestFeature)
├── artifacts/                     ← UseArtifactsOutput 統一輸出(bin/、obj/),取代各專案 bin/obj
├── dwg_samples/                   ← 真實 DWG 樣本(驗證結論與 mapper fixture 測試引用)
├── docs/                          ← 設計文件(技術選型、端點規格、實作待辦、測試計畫)
├── src/DwgViewer/                 ← 主專案(Web API)
│   ├── Dtos/                      ← DwgDocumentDto + EntityDto 多型樹
│   ├── Endpoints/                 ← Minimal API 4 endpoint
│   ├── Errors/                    ← ErrorEnvelope + ErrorCode
│   ├── Jobs/                      ← Channel + Worker + Store + EventBus
│   ├── Mapping/                   ← ACadSharp → DTO 映射
│   ├── wwwroot/                   ← 前端靜態檔(index.html / js/ / css/)
│   ├── Program.cs
│   ├── Properties/launchSettings.json
│   └── appsettings*.json
└── tests/DwgViewer.Tests/         ← 測試專案(xUnit + NSubstitute + Mvc.Testing + coverlet)
    ├── Endpoints/                 ← ApiEndpointsIntegrationTests
    ├── Jobs/                      ← DwgParseWorker / InMemoryJobStore / InMemoryJobEventBus UnitTests
    ├── Mapping/                   ← AcadSharpDwgMapperUnitTests(fixture 黃金 + IProgress 互動)
    ├── TestSupport/               ← ApiTestFactory / SampleDwg / JobStateProbes(不鏡像 src)
    └── DwgViewer.Tests.csproj
```

### 重要狀態

- DWG 函式庫:**ACadSharp 3.6.12**(MIT),純 .NET,跨平台
- 主專案其他 NuGet:`Microsoft.AspNetCore.OpenApi`、`Swashbuckle.AspNetCore.SwaggerUI`(僅 UI,不引入 SwaggerGen,UI 指向內建 OpenAPI 文件)
- 測試專案工具鏈:`xunit` + `Microsoft.NET.Test.Sdk` + `xunit.runner.visualstudio` + `coverlet.collector` + **`NSubstitute`** + **`Microsoft.AspNetCore.Mvc.Testing`**
- `DwgViewer.csproj` 含 `<InternalsVisibleTo Include="$(MSBuildProjectName).Tests" />`,測試專案可直接觸及主專案 `internal` 型別
- `Program.cs` 末尾 `public partial class Program;`,讓 `WebApplicationFactory<Program>` 找得到 entry 型別
- `Directory.Build.props` 開啟 `UseArtifactsOutput` 並設 `RunSettingsFilePath` 指向 `coverage.runsettings`,build 產物統一到 `artifacts/`、VSTest 自動套用 coverage 規則(VS / Rider / VSCode C# Dev Kit / `dotnet test` 同一份,不需 `.vscode/settings.json`)
- `global.json` 釘選 SDK `10.0.300`、`rollForward=latestFeature`、不允許 prerelease
- **Logger 統一走 `LoggerMessage` source-generator pattern**:每個有 logger 的 source file 底部放 `internal static partial class {TypeName}LoggerExtensions`,簽名 `(this ILogger logger, LogLevel level, ...args)`,屬性僅 `[LoggerMessage("...")]`;partial class 掛 `[ExcludeFromCodeCoverage(Justification = "Logging 擴充不計入測試覆蓋率")]` 排除覆蓋率
- 詳細設計見 `docs/01. 技術選型.md`、`docs/02. 後端端點規格.md`、`docs/03. 實作待辦.md`、`docs/04. 測試計畫.md`

### Spike 驗證結論(2026-06)

針對 `dwg_samples/autodesk-support-technical-article/blocks_and_tables_-_metric.dwg`(AC1021):
- ✅ ACadSharp 可讀 AC1021、轉版寫出 AC1032,round-trip 後 entity / layer / block 數量完全一致(497 / 17 / 56)
- ✅ 寫出後的 AC1032 檔可被 ACadSharp 自身讀回(`Verify` 階段僅 2 個 warning)
- 🟢 117 個 `Write/NotImplemented` 全部落在 spec 已排除範圍(`EvaluationGraph` / `Material` / `VisualStyle`)
- 🟢 619 個 `Read/Warning` 多為 Dynamic Block 內部 metadata(`ACDB_DYNAMICBLOCKPURGEPREVENTER_VERSION` / `BLOCKALIGNMENTPARAMETER` / `BLOCKALIGNMENTGRIP`),被讀為 `UnknownNonGraphicalObject`;**Dynamic Block 的視覺結果 entity 仍正常讀出**

### 已知可忽略訊息(實作 mapper 時應過濾以降噪)

- `Read/Warning` 含 `ACDB_DYNAMICBLOCKPURGEPREVENTER_VERSION` / `BLOCKALIGNMENTPARAMETER` / `BLOCKALIGNMENTGRIP` 等 Dynamic Block 元件名稱 → 噪音,可忽略
- `Write/NotImplemented` 含 `EvaluationGraph` / `Material` / `VisualStyle` → 屬 spec 排除型別,可忽略

## Common Commands

從 workspace 根目錄執行(會走 `DwgViewer.slnx`,自動含主專案與測試專案):

```bash
# 還原套件(整個 solution)
dotnet restore

# 編譯(整個 solution)
dotnet build

# 跑全部測試(coverage.runsettings 透過 Directory.Build.props 的
# RunSettingsFilePath 自動套用,不需 --settings 旗標)
dotnet test
```

執行 Web API 需指定主專案(solution 內有多個專案):

```bash
# 開發執行(預設 profile=http,監聽 http://localhost:5200)
dotnet run --project src/DwgViewer

# 使用 https profile(https://localhost:7037 + http://localhost:5200)
dotnet run --project src/DwgViewer --launch-profile https

# 熱重載開發
dotnet watch --project src/DwgViewer run
```

開發環境(`Development`)專屬:
- OpenAPI 文件:`http://localhost:5200/openapi/v1.json`
- Swagger UI:`http://localhost:5200/swagger`(走內建 OpenAPI 文件,**未引入 SwaggerGen**)

新增更多測試專案時,放在 `tests/<專案名>/` 並用 `dotnet new xunit` 建立,接著在 `DwgViewer.slnx` 的 `<Folder Name="/tests/">` 區塊加入。記得在 csproj 加 `<ProjectReference Include="..\..\src\DwgViewer\DwgViewer.csproj" />` 才能 reference 主專案的型別。

## Deployment Context

開發環境為 **Windows 11**;部署目標為 **Mac mini (Intel)**,以 **Podman** 執行容器,對外網域 `vi.cyc9629.org` 透過 Cloudflare Tunnel 對應到主機 port `5225`。設計 Dockerfile/部署設定時需考量:
- 容器內監聽的 port 需對齊 host `5225`(透過 `ASPNETCORE_URLS` 或 `-p` 設定)
- 部分 DWG 解析函式庫為 Windows-only 或需要原生相依(例如 ODA Teigha),選用前需驗證 Linux/容器可用性

## Architecture Notes

設計細節已落在 `docs/` 下,動工時請優先參考:

- **`docs/01. 技術選型.md`** — 後端 ACadSharp、前端 Vanilla JS + Canvas 2D、非同步處理(`Channel<T>` + `BackgroundService` + `ConcurrentDictionary` + SSE)的選型理由
- **`docs/02. 後端端點規格.md`** — 端點輸入輸出、SSE 事件型別、DWG JSON 契約(`header` / `layers` / `blocks` / `entities`)
- **`docs/03. 實作待辦.md`** — MVP 必做(🎯)與第二、三波(✨)拆分,以及預備清理項
- **`docs/04. 測試計畫.md`** — folder 鏡像 src + file 1:1 + 風格後綴的測試結構;ApiEndpoints 整合測試、Worker 互動測試、Store/EventBus 狀態 / 行為測試、Mapper fixture 黃金測試的範圍與適切性評估
- **設計原則**:後端不做幾何展平,前端依需求分波渲染;座標採 DWG 原生 Y-up,前端負責 Y 翻轉

已實作端點:

```
POST /api/uploads          → 202 + jobId,進 Channel<DwgJob>
GET  /api/jobs/{id}        → 輪詢狀態(SSE fallback)
GET  /api/jobs/{id}/events → SSE 推播 progress/done/failed
GET  /api/jobs/{id}/result → 完成後回 JSON DTO
```
