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

後端為 ASP.NET Core 10 Web API(`net10.0`),前端目前尚未建立 — 預期會以靜態檔案(`wwwroot/`)形式由同一個 ASP.NET Core 應用提供。

## Current State

**Spike 階段**:已驗證 DWG 函式庫可行性,尚未實作正規端點。

- DWG 函式庫:**ACadSharp 3.6.12**(MIT),純 .NET,跨平台
- 其他 NuGet:`Microsoft.AspNetCore.OpenApi`、`Swashbuckle.AspNetCore.SwaggerUI`(僅 UI,不引入 SwaggerGen,UI 指向內建 OpenAPI 文件)
- `Program.cs` 內目前只有一個 spike 端點 `GET /test-2018-format` 用於驗證 ACadSharp 對 AC1021 → AC1032 的讀寫 round-trip;**正規端點實作前應整段刪除**
- 沒有 `wwwroot/`、沒有靜態檔案中介軟體;加入前端時需 `app.UseStaticFiles()`
- 詳細設計見 `docs/01. 技術選型.md` 與 `docs/02. 後端端點規格.md`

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

```bash
# 還原套件
dotnet restore

# 編譯
dotnet build

# 開發執行(預設 profile=http,監聽 http://localhost:5200)
dotnet run

# 使用 https profile(https://localhost:7037 + http://localhost:5200)
dotnet run --launch-profile https

# 熱重載開發
dotnet watch run
```

OpenAPI 文件僅在 `Development` 環境下透過 `app.MapOpenApi()` 暴露於 `/openapi/v1.json`。

目前尚未建立測試專案;新增測試時請使用 `dotnet new xunit` 建立獨立的測試專案而非汙染主專案。

## Deployment Context

開發環境為 **Windows 11**;部署目標為 **Mac mini (Intel)**,以 **Podman** 執行容器,對外網域 `vi.cyc9629.org` 透過 Cloudflare Tunnel 對應到主機 port `5225`。設計 Dockerfile/部署設定時需考量:
- 容器內監聽的 port 需對齊 host `5225`(透過 `ASPNETCORE_URLS` 或 `-p` 設定)
- 部分 DWG 解析函式庫為 Windows-only 或需要原生相依(例如 ODA Teigha),選用前需驗證 Linux/容器可用性

## Architecture Notes

設計細節已落在 `docs/` 下,動工時請優先參考:

- **`docs/01. 技術選型.md`** — 後端 ACadSharp、前端 Vanilla JS + Canvas 2D、非同步處理(`Channel<T>` + `BackgroundService` + `ConcurrentDictionary` + SSE)的選型理由
- **`docs/02. 後端端點規格.md`** — 端點輸入輸出、SSE 事件型別、DWG JSON 契約(`header` / `layers` / `blocks` / `entities`)
- **設計原則**:後端不做幾何展平,前端依需求分波渲染;座標採 DWG 原生 Y-up,前端負責 Y 翻轉

正規端點實作骨架(取代 spike):

```
POST /api/uploads        → 202 + jobId,進 Channel<DwgJob>
GET  /api/jobs/{id}      → 輪詢狀態(SSE fallback)
GET  /api/jobs/{id}/events → SSE 推播 progress/done/failed
GET  /api/jobs/{id}/result → 完成後回 JSON DTO
```
