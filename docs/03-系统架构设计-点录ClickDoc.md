# 系统架构设计与任务拆解：点录 / ClickDoc v0.1

| 项目 | 内容 |
|------|------|
| 文档版本 | v1.0 |
| 撰写日期 | 2026-08-08 |
| 架构师 | 高见远 |
| 上游输入 | `docs/02-PRD-点录ClickDoc.md`、PM v0.1 构建简报、`clickdoc-editor.html` 高保真原型 |
| 目标交付 | 可编译源代码 + xUnit 测试（当前沙箱无 .NET SDK，不执行构建） |
| 适用范围 | v0.1 完整闭环：录制 → 步骤生成 → 编辑器 → 标注 → 导出 PDF/MD/HTML/GIF/MP4 |

---

## 0. 三条不可协商的架构红线

在读任何细节之前，工程师必须先记住这三条。违反任意一条，产品直接不成立：

| # | 红线 | 具体约束 |
|---|------|---------|
| **R-1** | **钩子回调 < 1ms** | `WH_MOUSE_LL`/`WH_KEYBOARD_LL` 回调内**只允许** `Channel.Writer.TryWrite()` + `CallNextHookEx()`。禁止 IO、日志、锁、LINQ、装箱、`async`。超过注册表 `LowLevelHooksTimeout`（默认 300ms）系统静默摘钩。 |
| **R-2** | **打码不可逆** | 导出路径上，**所有** `Redaction` 一律对像素做销毁式覆盖（先销毁再绘制标注），不论 `permanent` 标志。`permanent=true` 的额外在编辑器预览中也销毁。密码框（`IsPassword=true`）自动生成 `permanent=true` 的 Redaction。**未打码的密码框漏网数 = 0 是安全红线。** |
| **R-3** | **原图永不修改** | `assets/raw/{n}-full.png` 写入后只读。`cropRect` / `annotations` / `redactions` 全部是**相对原始图像素坐标系的可逆图层**，成品图 `assets/rendered/` 是可随时删除重建的缓存。 |

---

## Part A · 系统设计

## 1. 实现方案与框架选型论证

### 1.1 核心技术难点与应对

| 难点 | 风险等级 | 方案 |
|------|---------|------|
| 低级钩子被系统摘除 | 🔴 致命 | 钩子跑**独立后台线程 + 自建 `GetMessage` 消息循环**；回调只入队；`HookWatchdog` 每 60s 无条件 `Unhook + SetWindowsHookEx` 幂等重注册（成本 <1ms，规避静默失效），并记录 `LastCallbackUtc` 供诊断页展示 |
| UIA 在自绘 UI 上失效 | 🔴 致命 | 四级降级 `Uia → Ocr → Fallback → Manual`，`resolvedBy` **每步必填**且进诊断指标；UIA 调用在**专用 MTA 线程**上跑，800ms 硬超时，超时即放弃并降级（不阻塞流水线） |
| 多显示器不同 DPI 坐标错位 | 🟠 严重 | `app.manifest` 声明 `PerMonitorV2`；坐标**统一存物理像素**；`ScreenshotRef.MonitorOrigin` + `DpiScale` **逐步骤**记录（不是全局一份），所有矩形一律转换到**当前 raw 图的图像坐标系** |
| WGC 需要 DispatcherQueue | 🟡 中等 | 使用 `Direct3D11CaptureFramePool.CreateFreeThreaded(...)`，彻底摆脱 DispatcherQueue 依赖，可在任意后台线程捕获 |
| Windows OCR 语言包缺失 | 🟡 中等 | `OcrEngine.AvailableRecognizerLanguages` 为空时**显式降级到 Fallback**，并在诊断页明示"OCR 不可用"，不静默吞掉 |
| 提权程序 UIA 不可读 | 🟠 严重 | `ElevationService` 检测目标窗口是否提权；提权时 `resolvedBy=Fallback` + 打 `RiskHint`；主窗提供"以管理员身份重启"入口 |
| ffmpeg 不入库 | 🟡 中等 | 二进制**不含在源码内**；`FFmpegLocator` 依次探测 `settings.FFMpegPath` → `PATH` → 常见安装路径；首次用 GIF/MP4 时弹引导对话框让用户指定 |
| 标注编辑器富交互 | 🟡 中等 | `AnnotationCanvas : SKElement`，矢量图层 + 命中测试 + 拖拽手柄；数据全在 `Step.Annotations`，绘制是纯函数 |

### 1.2 工程分层（6 工程）

```
┌───────────────────────────────────────────────────────────────┐
│  ClickDoc.App          net8.0-windows10.0.19041.0  WinExe     │
│  WPF + MVVM(CommunityToolkit) + H.NotifyIcon + SKElement      │
│  托盘 / 浮标 / 库列表 / 编辑器 / 导出面板 / 设置 / 诊断        │
└──────────────┬────────────────────────────────────────────────┘
               │ 全部通过 Core/Abstractions 接口依赖（依赖倒置）
   ┌───────────┼───────────────┬──────────────────┐
   ▼           ▼               ▼                  ▼
┌────────┐ ┌──────────┐ ┌─────────────┐ ┌─────────────────┐
│Capture │ │Rendering │ │   Export    │ │   (Tests)       │
│win19041│ │  net8.0  │ │   net8.0    │ │    net8.0       │
│钩子/UIA│ │  Skia    │ │QuestPDF/MD  │ │     xUnit       │
│WGC/OCR │ │标注/打码 │ │HTML/GIF/MP4 │ │                 │
└───┬────┘ └────┬─────┘ └──────┬──────┘ └────────┬────────┘
    └───────────┴──────────────┴─────────────────┘
                       ▼
        ┌──────────────────────────────────┐
        │  ClickDoc.Core        net8.0     │
        │  领域模型 / guide.json 序列化     │
        │  降噪规则 / 描述模板 / 裁剪算法   │
        │  敏感扫描 / 仓储 / 抽象接口       │
        │  ★ 零 Windows API，100% 可单测   │
        └──────────────────────────────────┘
```

### 1.3 TFM 决策（⚠️ 对 PM 简报的一处修正）

| 工程 | TFM | 说明 |
|------|-----|------|
| `ClickDoc.Core` | `net8.0` | 纯逻辑 |
| `ClickDoc.Capture` | `net8.0-windows10.0.19041.0` | 需要 WinRT 投影（`Windows.Graphics.Capture`、`Windows.Media.Ocr`） |
| `ClickDoc.Rendering` | **`net8.0`** | SkiaSharp 是纯托管跨平台库，**不需要** Windows TFM |
| `ClickDoc.Export` | **`net8.0`** | QuestPDF / Markdig / FFMpegCore 均跨平台 |
| `ClickDoc.App` | `net8.0-windows10.0.19041.0` + `WinExe` + `UseWPF` | |
| `ClickDoc.Tests` | `net8.0` | |

> **修正理由（必须遵守）**：PM 简报把 Rendering / Export 定为 `net8.0-windows10.0.19041.0`，同时把 Tests 定为 `net8.0`。这在 MSBuild 上是**硬冲突**——`net8.0` 项目**无法引用** `net8.0-windows10.0.19041.0` 项目，`ClickDoc.Tests` 将无法引用 `ClickDoc.Export`，"xUnit 覆盖 Core/Export 纯逻辑"这条要求直接落空。
> 由于 Rendering/Export 实际上没有任何 Windows-only API 调用，把它们降到 `net8.0` 既解决冲突，又扩大了可单测面（渲染像素断言、导出产物断言都能测）。
> 副作用处理：Rendering 需显式引用 `SkiaSharp.NativeAssets.Win32` 以在 Windows 上加载原生库；`SkiaSharp.Views.WPF` 只在 `ClickDoc.App` 引用。

### 1.4 依赖注入与宿主

- 使用 `Microsoft.Extensions.Hosting` 的 **`HostApplicationBuilder`**（非 `Host.CreateDefaultBuilder`，更轻、启动更快，契合"冷启动 < 2s"预算）。
- 在 `App.xaml.cs.OnStartup` 中构建 Host，注册顺序：`Core` → `Capture` → `Rendering` → `Export` → `App`。每个能力层工程提供一个 `Add{Layer}()` 扩展方法，`ServiceRegistration.cs` 汇总。
- 生命周期约定：
  - **Singleton**：`ISettingsStore`、`IGuideRepository`、`ICaptureService`、`LowLevelInputHook`、`HotkeyManager`、`ISessionMetrics`、`IScreenCapture`、`IRecognitionService`、`IAnnotationRenderer`、`IExportService`、`TrayIconService`、`RecordingOrchestrator`
  - **Transient**：所有 ViewModel、所有 Window/Dialog、`ExportContext`
  - View 通过构造函数注入 ViewModel（`services.AddTransient<EditorWindow>()`），不用 `DataContext = new ...`
- 日志：`Serilog` → `Microsoft.Extensions.Logging` 桥接，滚动文件 `%LOCALAPPDATA%\ClickDoc\logs\clickdoc-.log`（按天，保留 7 天）。**零网络 Sink**。

### 1.5 MVVM 绑定方式

- `CommunityToolkit.Mvvm` 源生成器：`[ObservableProperty]` / `[RelayCommand]` / `ObservableObject` / `ObservableRecipient`。
- **禁止**在 ViewModel 中引用任何 `System.Windows.Controls` 类型。需要弹窗/选文件走 `IDialogService`。
- 集合用 `ObservableCollection<T>`；跨线程更新一律 `Dispatcher.InvokeAsync` 或在 `IProgress<T>` 回调中处理（`IProgress` 捕获创建时的同步上下文，天然回 UI 线程）。
- 步骤列表拖拽排序用 `Behaviors/DragReorderBehavior.cs`（附加属性），排序后调 `Guide.Reindex()`。
- 主题令牌全部落在 `Themes/Tokens.xaml`，取值直接对齐 `clickdoc-editor.html`：`--primary #E8590C`、`--bg #F1F3F6`、`--surface #FFFFFF`、`--border #ECEFF3`、`--text #1F2430`、`--rec #E5484D`、圆角 8/12/16。

### 1.6 线程模型（关键）

| 线程 | 数量 | 职责 | 硬约束 |
|------|------|------|--------|
| **UI 线程**（STA） | 1 | 所有 View / ViewModel / `SKElement` 绘制 | 禁止同步 IO、禁止 UIA 调用、禁止大图 Skia 合成 |
| **钩子线程** | 1 | `SetWindowsHookEx` + 自建 `GetMessage` 消息循环；同一线程的隐藏消息窗口接收 `WM_HOTKEY` | 回调 <1ms；`IsBackground=true`；进程退出前 `UnhookWindowsHookEx` |
| **捕获流水线线程** | 1 | `await foreach (channel.Reader.ReadAllAsync())`：降噪 → 延时 → 截图 → 识别 → 组装 Step → 落盘 | **串行**，保证步骤顺序；MTA（`Task.Factory.StartNew(..., LongRunning)`） |
| **UIA 专用线程** | 1 | FlaUI UIA3 COM 调用（`ElementFromPoint`） | 必须 MTA；`BlockingCollection` 任务队列；单次 800ms 超时，超时后标记 busy，下一步直接跳 OCR |
| **渲染/导出线程** | N（线程池） | Skia 合成、QuestPDF、ffmpeg 子进程 | `SKBitmap` 非线程安全，每任务独占实例；进度回 `IProgress<T>` |

> **反面案例提醒**：不要把 UIA 查询放在捕获流水线线程上直接 `await`——FlaUI 的 COM 调用是同步阻塞的，超时后线程会真的卡住 800ms 甚至更久。必须隔离到专用线程 + `Task.WhenAny(task, Task.Delay(800))` 的"放弃结果"式超时。

---

## 2. 文件列表

> 约定：`X.xaml` 与 `X.xaml.cs` 计为一条。总计 **100 条目 / 约 109 个物理文件**（其中解决方案级 8 条、`src/` 源码 82 条、`tests/` 10 条）。
> 这已是"6 工程 + 完整录制/编辑/标注/五格式导出闭环"的下限规模；进一步合并会出现单文件 800+ 行，不利于分批实现与代码审查。PRD 建议的 35–55 文件针对纯 MVP，本表已按 v0.1 完整闭环（含 GIF/MP4 视频导出与诊断页）实需罗列。

### 2.0 解决方案级（8）

```
ClickDoc.sln
Directory.Build.props                      # LangVersion=latest, Nullable=enable, TreatWarningsAsErrors=false, 统一版本号
.gitignore
src/ClickDoc.Core/ClickDoc.Core.csproj
src/ClickDoc.Capture/ClickDoc.Capture.csproj
src/ClickDoc.Rendering/ClickDoc.Rendering.csproj
src/ClickDoc.Export/ClickDoc.Export.csproj
src/ClickDoc.App/ClickDoc.App.csproj
tests/ClickDoc.Tests/ClickDoc.Tests.csproj
```

### 2.1 `src/ClickDoc.Core/`（net8.0 · 19）

| # | 路径 | 内容 |
|---|------|------|
| 1 | `Models/Guide.cs` | `Guide`、`GuideContext`、`GuideTheme`、`GuideSummary`、`RecordingMode`、`BadgeStyle`；`Reindex()`、`FindById()` |
| 2 | `Models/Step.cs` | `Step`（含 `EffectiveText()`、`IsPlaceholder()`）、`StepType`、`StepTarget`、`ScreenshotRef`、`ResolvedBy`、`FrameChoice`、`CalloutKind` |
| 3 | `Models/Annotation.cs` | `Annotation`、`AnnotationKind`、`Redaction`、`RedactionKind`、`RiskHint`、`RiskKind` |
| 4 | `Models/Geometry.cs` | `RectI`、`PointI`（readonly struct）+ `Inflate/ClampTo/Contains/Intersect/Scale` |
| 5 | `Models/InputEvent.cs` | `RawInputEvent`(struct)、`InputEventKind`、`CapturedAction`、`RecordingState`、`RecordingStartOptions` |
| 6 | `Models/ExportOptions.cs` | `ExportFormat`、`ExportOptions`、`MarkdownOptions`、`HtmlOptions`、`PdfOptions`、`GifOptions`、`Mp4Options`、`ExportResult`、`ExportProgress` |
| 7 | `Models/AppSettings.cs` | `AppSettings` + 7 个分组子类 + `HotkeyBinding`、`HotkeyId`、`DescriptionTemplate` |
| 8 | `Abstractions/ICaptureService.cs` | `ICaptureService`、`IScreenCapture`、`CapturedFrame`、事件参数类型 |
| 9 | `Abstractions/IRecognitionService.cs` | `IRecognitionService`、`RecognitionRequest`、`RecognitionResult`、`IDescriptionGenerator`、`IEventNoiseFilter` |
| 10 | `Abstractions/IRenderingAndExport.cs` | `IAnnotationRenderer`、`StepRenderOptions`、`RenderedStep`、`IExportService`、`IExporter`、`ExportContext`、`ISessionMetrics`、`DiagnosticsSnapshot` |
| 11 | `Serialization/GuideJson.cs` | 全局 `JsonSerializerOptions`、`RectIJsonConverter`（`[x,y,w,h]`）、`PointIJsonConverter`、`Load/Save`、原子写 |
| 12 | `Storage/GuidePaths.cs` | 目录/文件名约定、`{yyyyMMdd}-{安全标题}` 唯一化、相对↔绝对转换、非法字符清洗、长路径处理 |
| 13 | `Storage/FileSystemGuideRepository.cs` | `IGuideRepository` 实现：创建/加载/原子保存/列表/搜索/删除到回收站/未完成会话扫描 |
| 14 | `Pipeline/EventNoiseFilter.cs` | 六条降噪规则（双击合并/输入合并/滚动合并/无效点击过滤/拖拽识别/重复去重）—— **纯状态机，单测重点** |
| 15 | `Text/DescriptionGenerator.cs` | 模板引擎 `{动词}「{元素名}」{控件类型}` + 四级降级选词 + 方位词（左上/顶部/右侧…）计算 |
| 16 | `Text/SensitivePatternScanner.cs` | 手机号/身份证/银行卡/邮箱正则扫描，产出 `RiskHint` |
| 17 | `Geometry/CropCalculator.cs` | 裁剪框算法：`padding = max(元素宽高×0.6, 120)`、最小 640×360、最大屏幕 70%、宽高比约束、限窗口内、退化规则 |
| 18 | `Diagnostics/SessionMetrics.cs` | UIA 命中率 / OCR 补救率 / Fallback 率 / 钩子心跳 / 导出成功率，写本地日志，**不上报** |
| 19 | `CoreServiceCollectionExtensions.cs` | `AddClickDocCore()` |

### 2.2 `src/ClickDoc.Capture/`（net8.0-windows10.0.19041.0 · 17）

| # | 路径 | 内容 |
|---|------|------|
| 1 | `Interop/NativeMethods.cs` | 全部 P/Invoke：`SetWindowsHookEx`/`UnhookWindowsHookEx`/`CallNextHookEx`/`GetMessage`/`PostThreadMessage`/`RegisterHotKey`/`UnregisterHotKey`/`SetWindowDisplayAffinity`/`GetDpiForWindow`/`MonitorFromPoint`/`GetMonitorInfo`/`WindowFromPoint`/`GetWindowThreadProcessId`/`GetWindowTextW`/`OpenProcess`/`GetTokenInformation` |
| 2 | `Interop/NativeStructs.cs` | `MSLLHOOKSTRUCT`、`KBDLLHOOKSTRUCT`、`POINT`、`RECT`、`MONITORINFO`、`WDA_*`、`WH_*`、`WM_*`、`MOD_*` 常量 |
| 3 | `Hooks/LowLevelInputHook.cs` | 专用线程 + 消息循环 + 双钩子注册 + `Channel<RawInputEvent>`（`BoundedChannelOptions{Capacity=1024, DropOldest}`）+ `LastCallbackUtc` |
| 4 | `Hooks/HookWatchdog.cs` | 60s 周期幂等重注册；异常计数写 `ISessionMetrics` |
| 5 | `Hooks/HotkeyManager.cs` | 复用钩子线程消息窗口接收 `WM_HOTKEY`；注册失败/冲突检测并抛出可展示的 `HotkeyConflict` 列表（**不静默失败**） |
| 6 | `Screen/DpiHelper.cs` | Per-Monitor V2 换算；`GetScaleForPoint`；屏幕坐标 → raw 图图像坐标 |
| 7 | `Screen/WgcScreenCapture.cs` | `GraphicsCaptureItem`（显示器级）+ `Direct3D11CaptureFramePool.CreateFreeThreaded` + `IsCursorCaptureEnabled=false`；不可用时自动切 GDI |
| 8 | `Screen/GdiScreenCapture.cs` | `BitBlt` 降级实现（诊断页标注"已降级"） |
| 9 | `Screen/FrameRingBuffer.cs` | 300ms 滚动帧缓存（默认 5 帧），`Nearest(timestampMs)` 取点击前帧 |
| 10 | `Screen/WindowGuard.cs` | `WDA_EXCLUDEFROMCAPTURE` 注册所有自身窗口；`IsSelfWindow(hwnd)` 用于过滤点击自身 |
| 11 | `Recognition/UiaElementResolver.cs` | 专用 MTA 线程 + FlaUI UIA3 `ElementFromPoint`；800ms 放弃式超时；提取 Name/ControlType/AutomationId/BoundingRectangle/IsPassword/父级链 |
| 12 | `Recognition/OcrTextResolver.cs` | `Windows.Media.Ocr`；`AvailableRecognizerLanguages` 检测与显式降级；点击点周围 200×80 区域裁切识别 |
| 13 | `Recognition/RecognitionService.cs` | 四级降级编排 + `resolvedBy` 落定 + 提权检测 + 风险扫描汇总 |
| 14 | `Session/CaptureService.cs` | `ICaptureService` 实现：会话生命周期、流水线循环、Undo、手动补拍、备注、分段、紧急丢弃、逐步落盘、崩溃恢复锁文件 |
| 15 | `Session/ElevationService.cs` | 当前进程/目标窗口提权检测、`RestartAsAdmin()` |
| 16 | `Diagnostics/EnvironmentProbe.cs` | OS 版本 / WGC 可用性 / OCR 语言 / 显示器与 DPI 矩阵 / 磁盘剩余 / 钩子状态 / ffmpeg 状态 → 诊断页 |
| 17 | `CaptureServiceCollectionExtensions.cs` | `AddClickDocCapture()` |

### 2.3 `src/ClickDoc.Rendering/`（net8.0 · 6）

| # | 路径 | 内容 |
|---|------|------|
| 1 | `RenderTheme.cs` | 品牌色 `#E8590C`、徽章尺寸、描边宽度、字体族、发光参数（可被 `GuideTheme` 覆盖） |
| 2 | `SkiaImageIo.cs` | PNG 编解码、等比缩放、letterbox、缩略图 |
| 3 | `AnnotationRenderer.cs` | `IAnnotationRenderer` 实现，管线：**载入 raw → 裁剪 cropRect → 销毁式打码 → 绘制标注 → 缩放输出** |
| 4 | `AnnotationPainters.cs` | badge / highlight / arrow / rect / ellipse / line / text / marker 八种绘制 |
| 5 | `RedactionPainter.cs` | `BurnIn(SKBitmap, Redaction)`：高斯模糊 / 像素化 / 纯色，**直接改写像素缓冲，不可逆** |
| 6 | `RenderingServiceCollectionExtensions.cs` | `AddClickDocRendering()` |

### 2.4 `src/ClickDoc.Export/`（net8.0 · 12）

| # | 路径 | 内容 |
|---|------|------|
| 1 | `ExportService.cs` | `IExportService` 实现：按 `ExportFormat` 派发到 `IExporter`，管理 `ExportContext` 与临时目录清理 |
| 2 | `ExportContextImpl.cs` | 预渲染全部步骤（`BurnAllRedactions = true`）、解析 `EffectiveText`、占位符检查、产出 `RenderedStep[]` |
| 3 | `Exporters/MarkdownExporter.cs` | 相对路径图片（`./assets/`）、可选 base64 内嵌、YAML front-matter |
| 4 | `Exporters/HtmlExporter.cs` | Markdig 渲染正文 + 内置模板；单文件（base64）/ 分离资源两种模式 |
| 5 | `Templates/HtmlTemplate.cs` | HTML 骨架 + 内联 CSS（品牌色注入，视觉对齐原型） |
| 6 | `Exporters/PdfExporter.cs` | QuestPDF：封面 + 目录 + 分步图文 + 页眉页脚 |
| 7 | `Templates/PdfDocumentTemplate.cs` | `IDocument` 实现与排版组件（单页步骤数、A4/Letter、Logo） |
| 8 | `Video/FrameSequenceBuilder.cs` | GIF/MP4 共用：统一宽度、letterbox、底部文字条、（MP4）Ken Burns 与交叉淡入帧序列 |
| 9 | `Video/FFmpegLocator.cs` | `settings.FFMpegPath` → `PATH` → 常见路径探测；`Validate()`；缺失时抛 `FFmpegNotFoundException` 供 UI 引导 |
| 10 | `Exporters/GifExporter.cs` | 两遍法 `palettegen`/`paletteuse`；体积预估与 >10MB 预警 |
| 11 | `Exporters/Mp4Exporter.cs` | libx264 / yuv420p / 偶数尺寸对齐；帧率与总时长控制 |
| 12 | `ExportServiceCollectionExtensions.cs` | `AddClickDocExport()` |

### 2.5 `src/ClickDoc.App/`（net8.0-windows10.0.19041.0 · WinExe · 28）

| # | 路径 | 内容 |
|---|------|------|
| 1 | `app.manifest` | `PerMonitorV2` DPI 感知、`longPathAware`、`supportedOS` Win10/11、`requestedExecutionLevel=asInvoker` |
| 2 | `App.xaml` / `App.xaml.cs` | `HostApplicationBuilder`、Serilog、单实例互斥、全局异常捕获、启动即最小化到托盘、崩溃恢复检查 |
| 3 | `ServiceRegistration.cs` | 汇总各层 `Add*()` + App 层服务与 ViewModel/Window 注册 |
| 4 | `Themes/Tokens.xaml` | 颜色/圆角/阴影/字体令牌（对齐 `clickdoc-editor.html`） |
| 5 | `Themes/Controls.xaml` | Button/TextBox/ListBox/ScrollBar/ToolBar 样式 + `Icons` Geometry 资源 |
| 6 | `Views/MainWindow.xaml`(.cs) | 自定义标题栏 + 库列表宿主 + "以管理员身份重启"入口 |
| 7 | `ViewModels/MainViewModel.cs` | 窗口级状态、导航、录制状态徽标 |
| 8 | `Views/LibraryView.xaml`(.cs) | 卡片/列表双视图、搜索框、右键菜单（重命名/复制/删除/在资源管理器打开/导出） |
| 9 | `ViewModels/LibraryViewModel.cs` | 列表加载、全文搜索（标题 + 步骤文本）、标签/置顶 |
| 10 | `Views/EditorWindow.xaml`(.cs) | **对齐高保真原型**：标题栏 / header / 左步骤列表 / 右预览 + 标注工具栏 / 描述编辑卡 / 状态栏 |
| 11 | `ViewModels/EditorViewModel.cs` | 步骤 CRUD、拖拽排序、插入文字步骤与提示块、前后帧切换、重拍、防抖保存 |
| 12 | `ViewModels/StepViewModel.cs` | 单步包装：`DisplayText`（写入 `UserText`）、缩略图、风险标记、占位红标 |
| 13 | `Controls/AnnotationCanvas.cs` | `SKElement` 派生：图层绘制、命中测试、拖拽/缩放手柄、坐标换算（预览 ↔ 图像像素）、裁剪框调整 |
| 14 | `Behaviors/DragReorderBehavior.cs` | 步骤列表拖拽排序附加行为 |
| 15 | `Views/ExportDialog.xaml`(.cs) | 左格式 / 中参数 / 右实时预览；完成条（打开文件 / 打开文件夹 / 复制路径） |
| 16 | `ViewModels/ExportViewModel.cs` | 参数绑定、体积预估、进度、ffmpeg 缺失引导 |
| 17 | `Views/SettingsWindow.xaml`(.cs) | 8 个分类页 + 诊断 Tab |
| 18 | `ViewModels/SettingsViewModel.cs` | 设置读写、快捷键录制与冲突检测、数据目录迁移 |
| 19 | `Views/DiagnosticsView.xaml`(.cs) | **M0 四项实测的替代物**：环境探测结果 + 指标面板 + 本机自测清单（勾选式） |
| 20 | `ViewModels/DiagnosticsViewModel.cs` | `EnvironmentProbe` + `ISessionMetrics` 数据聚合、导出诊断报告 |
| 21 | `Views/RecorderOverlayWindow.xaml`(.cs) | 120×32 半透明浮标，`WS_EX_TOOLWINDOW` + `Topmost` + `WDA_EXCLUDEFROMCAPTURE`，可拖动记忆位置 |
| 22 | `ViewModels/RecorderViewModel.cs` | 步数、计时、状态色（灰/红呼吸/黄） |
| 23 | `Views/QuickNoteWindow.xaml`(.cs) | `Ctrl+Alt+N` 微型输入框，回车写入最近一步 `Note` |
| 24 | `Services/TrayIconService.cs` | H.NotifyIcon：三态图标、右键菜单、气泡提示 |
| 25 | `Services/RecordingOrchestrator.cs` | 快捷键 ↔ `ICaptureService` ↔ 浮标 ↔ 托盘 的胶水；停止后打开编辑器；崩溃恢复流程 |
| 26 | `Services/DialogService.cs` | `IDialogService`：消息框、文件/目录选择、Explorer 定位、剪贴板 |
| 27 | `Services/SettingsStore.cs` | `settings.json` 读写（`%APPDATA%\ClickDoc\settings.json`）、变更通知、默认值 |
| 28 | `Converters/AppConverters.cs` | Bool↔Visibility、枚举↔文本、字节数↔可读、RiskKind↔颜色等 |

### 2.6 `tests/ClickDoc.Tests/`（net8.0 · 10）

| # | 路径 | 覆盖 |
|---|------|------|
| 1 | `Core/EventNoiseFilterTests.cs` | 双击合并 / 输入合并 / 滚动合并 / 拖拽阈值 / 重复去重 / 自身窗口过滤 |
| 2 | `Core/DescriptionGeneratorTests.cs` | PRD §F3.1 七个模板场景逐条断言 + 方位词 + 自定义模板 |
| 3 | `Core/CropCalculatorTests.cs` | padding 公式、最小/最大边界、宽高比、超大元素退化、无矩形回退 800×450、限窗口内 |
| 4 | `Core/GuideSerializationTests.cs` | 往返一致性、`RectI` 数组形式、枚举 camelCase、`schemaVersion=1`、未知字段容忍、`EffectiveText` 优先级、原子写 |
| 5 | `Core/SensitivePatternScannerTests.cs` | 手机号/身份证/银行卡/邮箱正负样本 |
| 6 | `Core/GuidePathsAndRepositoryTests.cs` | 目录命名唯一化、非法字符、相对路径解析、整目录可拷贝性、未完成会话扫描 |
| 7 | `Export/MarkdownHtmlExportTests.cs` | MD 相对路径引用、base64 模式、HTML 单文件自包含、`EffectiveText` 采用、占位符阻断 |
| 8 | `TestSupport/GuideFixtures.cs` | 构造测试用 `Guide`/`Step`/临时目录夹具 |
| 9 | `Export/QuestPdfExportTests.cs` | PDF 封面/目录/分步图文/页眉页脚/分页断言；`EffectiveText` 采用；占位符阻断；中文字体回退 |
| 10 | `Export/RenderingAndRedactionTests.cs` | Skia 裁剪输出尺寸、标注图层命中、打码像素销毁（高斯/像素化/纯色后原像素不可还原）、`permanent` 与密码框 `IsPassword` 强制打码 |

---

## 3. 数据结构与接口（类图）

> 完整源码见 `docs/class-diagram.mermaid`。以下为同一份内容。

```mermaid
classDiagram
    direction LR

    class Guide {
        +int SchemaVersion
        +Guid Id
        +string Title
        +string Description
        +DateTimeOffset CreatedAt
        +DateTimeOffset UpdatedAt
        +RecordingMode RecordingMode
        +GuideContext Context
        +GuideTheme Theme
        +List~Step~ Steps
        +List~string~ Tags
        +Guid CoverStepId
        +void Reindex()
        +Step FindById(Guid id)
    }
    class GuideContext {
        +string Os
        +string PrimaryApp
        +string ScreenResolution
        +double DpiScale
        +string AppVersion
    }
    class GuideTheme {
        +string AccentColor
        +string LogoPath
        +BadgeStyle BadgeStyle
        +string Language
    }
    class Step {
        +Guid Id
        +int Index
        +StepType Type
        +long TimestampMs
        +string GeneratedText
        +string UserText
        +string Note
        +StepTarget Target
        +ScreenshotRef Screenshot
        +List~Annotation~ Annotations
        +List~Redaction~ Redactions
        +List~RiskHint~ Risks
        +string EffectiveText()
        +bool IsPlaceholder()
    }
    class StepTarget {
        +string Name
        +string ControlType
        +string LocalizedControlType
        +string AutomationId
        +string ClassName
        +string ProcessName
        +string WindowTitle
        +RectI BoundingRect
        +RectI WindowRect
        +bool IsPassword
        +bool IsElevated
        +ResolvedBy ResolvedBy
    }
    class ScreenshotRef {
        +string Raw
        +string Pre
        +FrameChoice UseFrame
        +RectI CropRect
        +string Rendered
        +int FullWidth
        +int FullHeight
        +PointI MonitorOrigin
        +double DpiScale
    }
    class Annotation {
        +Guid Id
        +AnnotationKind Kind
        +RectI Rect
        +PointI From
        +PointI To
        +string Text
        +string Color
        +double StrokeWidth
        +int ZIndex
    }
    class Redaction {
        +Guid Id
        +RedactionKind Kind
        +RectI Rect
        +bool Permanent
        +int Intensity
    }
    class RiskHint {
        +RiskKind Kind
        +string Sample
        +RectI Rect
        +bool Acknowledged
    }
    class RectI {
        <<struct>>
        +int X
        +int Y
        +int Width
        +int Height
        +RectI Inflate(int dx, int dy)
        +RectI ClampTo(RectI bounds)
    }
    class ExportOptions {
        +ExportFormat Format
        +string OutputPath
        +bool IncludeCover
        +bool IncludeToc
        +int ImageMaxWidth
        +GifOptions Gif
        +Mp4Options Mp4
        +PdfOptions Pdf
    }
    class CapturedFrame {
        +Bytes Png
        +int Width
        +int Height
        +PointI MonitorOrigin
        +double DpiScale
        +long TimestampMs
    }
    class RecognitionResult {
        +StepTarget Target
        +ResolvedBy ResolvedBy
        +string OcrText
        +List~RiskHint~ Risks
        +long ElapsedMs
    }
    class StepRenderOptions {
        +int TargetWidth
        +bool IncludeAnnotations
        +bool BurnAllRedactions
        +string AccentColor
    }

    class StepType {
        <<enumeration>>
        Click
        RightClick
        DoubleClick
        Type
        Scroll
        Hotkey
        Drag
        Text
        Callout
        WindowSwitch
    }
    class ResolvedBy {
        <<enumeration>>
        Uia
        Ocr
        Fallback
        Manual
    }
    class RecordingMode {
        <<enumeration>>
        Snapshot
        FullVideo
    }
    class AnnotationKind {
        <<enumeration>>
        Badge
        Highlight
        Arrow
        Rect
        Ellipse
        Line
        Text
        Marker
    }
    class RedactionKind {
        <<enumeration>>
        Blur
        Pixelate
        Solid
    }
    class ExportFormat {
        <<enumeration>>
        Markdown
        Html
        Pdf
        Gif
        Mp4
    }

    class ICaptureService {
        <<interface>>
        +RecordingState State
        +event StateChanged
        +event StepCaptured
        +Task StartAsync(RecordingStartOptions o, CancellationToken ct)
        +Task~Guide~ StopAsync(CancellationToken ct)
        +void Pause()
        +void Resume()
        +bool UndoLastStep()
        +Task CaptureManualStepAsync()
        +void AnnotateLastStep(string note)
        +void InsertSegmentBreak()
        +Task DiscardAsync()
    }
    class IScreenCapture {
        <<interface>>
        +Task~CapturedFrame~ CaptureAtAsync(PointI p, CancellationToken ct)
        +CapturedFrame TryGetPreFrame(long ts)
        +void ExcludeWindow(IntPtr hwnd)
    }
    class IRecognitionService {
        <<interface>>
        +Task~RecognitionResult~ ResolveAsync(RecognitionRequest r, CancellationToken ct)
    }
    class IEventNoiseFilter {
        <<interface>>
        +bool TryAccept(RawInputEvent e, out CapturedAction a)
        +CapturedAction FlushPending()
        +void Reset()
    }
    class IDescriptionGenerator {
        <<interface>>
        +string Generate(CapturedAction a, StepTarget t, DescriptionTemplate tpl)
    }
    class IGuideRepository {
        <<interface>>
        +Task~Guide~ CreateAsync(string title, GuideContext ctx)
        +Task~Guide~ LoadAsync(string dir)
        +Task SaveAsync(Guide g)
        +Task~GuideSummaryList~ ListAsync(string keyword)
        +Task DeleteAsync(string dir)
        +string ResolveAsset(Guide g, string relative)
        +Task~string~ SaveRawFrameAsync(Guide g, int i, string suffix, byte[] png)
        +Task~StringList~ FindUnfinishedAsync()
    }
    class IAnnotationRenderer {
        <<interface>>
        +Task~Bytes~ RenderStepAsync(Guide g, Step s, StepRenderOptions o, CancellationToken ct)
        +Task~Bytes~ RenderThumbnailAsync(Guide g, Step s, int w, CancellationToken ct)
    }
    class IExportService {
        <<interface>>
        +Task~ExportResult~ ExportAsync(Guide g, ExportOptions o, IProgress~ExportProgress~ p, CancellationToken ct)
        +Task~long~ EstimateSizeAsync(Guide g, ExportOptions o)
    }
    class IExporter {
        <<interface>>
        +ExportFormat Format
        +Task~ExportResult~ ExportAsync(ExportContext c, ExportOptions o, IProgress~ExportProgress~ p, CancellationToken ct)
    }
    class ISessionMetrics {
        <<interface>>
        +void RecordResolution(ResolvedBy by, long ms)
        +void RecordHookHeartbeat(bool alive)
        +DiagnosticsSnapshot Snapshot()
    }

    class LowLevelInputHook {
        -Thread _hookThread
        -EventChannel _channel
        -long _lastCallbackTicks
        +ChannelReader~RawInputEvent~ Reader
        +void Start()
        +void Stop()
        +bool IsAlive()
    }
    class HotkeyManager
    class WgcScreenCapture
    class GdiScreenCapture
    class FrameRingBuffer
    class DpiHelper
    class UiaElementResolver
    class OcrTextResolver
    class RecognitionService
    class CaptureService
    class ElevationService
    class EventNoiseFilter
    class DescriptionGenerator
    class CropCalculator
    class SensitivePatternScanner
    class FileSystemGuideRepository
    class AnnotationRenderer
    class RedactionPainter
    class AnnotationPainters
    class ExportService
    class MarkdownExporter
    class HtmlExporter
    class PdfExporter
    class GifExporter
    class Mp4Exporter
    class FrameSequenceBuilder
    class FFmpegLocator
    class RecordingOrchestrator
    class EditorViewModel
    class StepViewModel
    class AnnotationCanvas
    class ExportViewModel
    class LibraryViewModel
    class RecorderViewModel
    class DiagnosticsViewModel

    Guide "1" *-- "1" GuideContext
    Guide "1" *-- "1" GuideTheme
    Guide "1" *-- "0..n" Step
    Step "1" *-- "0..1" StepTarget
    Step "1" *-- "0..1" ScreenshotRef
    Step "1" *-- "0..n" Annotation
    Step "1" *-- "0..n" Redaction
    Step "1" *-- "0..n" RiskHint
    Step ..> StepType
    StepTarget ..> ResolvedBy
    StepTarget *-- RectI
    ScreenshotRef *-- RectI
    Annotation *-- RectI
    Annotation ..> AnnotationKind
    Redaction ..> RedactionKind
    Guide ..> RecordingMode
    ExportOptions ..> ExportFormat

    ICaptureService <|.. CaptureService
    IScreenCapture <|.. WgcScreenCapture
    IScreenCapture <|.. GdiScreenCapture
    IRecognitionService <|.. RecognitionService
    IEventNoiseFilter <|.. EventNoiseFilter
    IDescriptionGenerator <|.. DescriptionGenerator
    IGuideRepository <|.. FileSystemGuideRepository
    IAnnotationRenderer <|.. AnnotationRenderer
    IExportService <|.. ExportService
    IExporter <|.. MarkdownExporter
    IExporter <|.. HtmlExporter
    IExporter <|.. PdfExporter
    IExporter <|.. GifExporter
    IExporter <|.. Mp4Exporter

    CaptureService --> LowLevelInputHook
    CaptureService --> IEventNoiseFilter
    CaptureService --> IScreenCapture
    CaptureService --> IRecognitionService
    CaptureService --> IDescriptionGenerator
    CaptureService --> CropCalculator
    CaptureService --> IGuideRepository
    CaptureService --> ISessionMetrics
    CaptureService ..> Guide

    RecognitionService --> UiaElementResolver
    RecognitionService --> OcrTextResolver
    RecognitionService --> ElevationService
    RecognitionService --> SensitivePatternScanner
    RecognitionService ..> RecognitionResult

    WgcScreenCapture *-- FrameRingBuffer
    WgcScreenCapture --> DpiHelper
    WgcScreenCapture ..> CapturedFrame

    AnnotationRenderer --> AnnotationPainters
    AnnotationRenderer --> RedactionPainter
    AnnotationRenderer ..> StepRenderOptions

    ExportService --> IExporter
    ExportService --> IAnnotationRenderer
    GifExporter --> FrameSequenceBuilder
    Mp4Exporter --> FrameSequenceBuilder
    GifExporter --> FFmpegLocator
    Mp4Exporter --> FFmpegLocator

    RecordingOrchestrator --> ICaptureService
    RecordingOrchestrator --> HotkeyManager
    RecordingOrchestrator --> RecorderViewModel
    EditorViewModel "1" *-- "0..n" StepViewModel
    EditorViewModel --> IGuideRepository
    EditorViewModel --> IAnnotationRenderer
    EditorViewModel --> AnnotationCanvas
    ExportViewModel --> IExportService
    LibraryViewModel --> IGuideRepository
    DiagnosticsViewModel --> ISessionMetrics
```

> **图中类型别名**（为规避 Mermaid 嵌套泛型渲染限制，实际代码使用真实类型）：
> `Bytes` = `byte[]`　·　`GuideSummaryList` = `IReadOnlyList<GuideSummary>`　·　`StringList` = `IReadOnlyList<string>`

### 3.1 数据模型硬规则（PRD §7.2 对齐，逐条不可违反）

| # | 规则 | 实现要点 |
|---|------|---------|
| 1 | `schemaVersion: 1` | 常量，序列化时永远写出；反序列化时 `!= 1` 抛可读异常 |
| 2 | `generatedText` / `userText` 分离 | `EffectiveText() => string.IsNullOrWhiteSpace(UserText) ? GeneratedText : UserText`；"重新生成描述"**只覆盖 `GeneratedText`**；UI 编辑框双向绑定到 `UserText` |
| 3 | 原始全屏图永留 | `assets/raw/{index:D3}-full.png`、`{index:D3}-pre.png`；写入后只读；删除步骤时才删图 |
| 4 | 三类图层全可逆 | `cropRect` / `annotations` / `redactions` 全部相对 **raw 图像素坐标系**（原点 = raw 图左上角） |
| 5 | `redaction.permanent` 双轨 | 编辑器预览：只销毁 `permanent=true`；**导出：无条件销毁全部**。`IsPassword=true` 自动生成 `permanent=true` 的 Blur |
| 6 | `recordingMode` | 本期写入恒为 `"snapshot"`；字段保留供二期真实录屏 |
| 7 | 资产路径一律相对 | `guide.json` 内不出现绝对路径，保证整目录可拷贝/Git/网盘同步 |
| 8 | `target.resolvedBy` 每步必填 | `uia` / `ocr` / `fallback` / `manual`，纯文字步骤填 `manual` |
| 9 | 坐标单位 | **物理像素**；`ScreenshotRef.DpiScale` + `MonitorOrigin` 逐步骤记录（多屏不同缩放的关键） |
| 10 | `Step.Id` 稳定 GUID | 标注、封面引用、撤销都用 Id；`Index` 只是展示序号，排序后 `Reindex()` 重排 |

> **对 PM 简报的一处补强**：PRD 只在 `guide.context` 记了一个全局 `dpiScale`，但多显示器不同缩放场景下每一步的 DPI 可能不同。因此在 `ScreenshotRef` 上**增加** `MonitorOrigin` 与 `DpiScale` 两个字段；`guide.context.dpiScale` 保留为主屏值仅作参考，**不参与任何坐标换算**。

---

## 4. 程序调用流程（时序图）

> 完整源码（含更细的分支与注解）见：
> 链路 (a) → `docs/sequence-diagram.mermaid`　·　链路 (b) → `docs/sequence-diagram-export.mermaid`

### 4.1 链路 (a)：一次「点击 → 截图 → 识别 → 写入 Step」

```mermaid
sequenceDiagram
    autonumber
    actor U as 用户
    participant HK as LowLevelInputHook<br/>[钩子线程]
    participant CH as EventChannel
    participant CS as CaptureService<br/>[流水线线程 MTA]
    participant NF as EventNoiseFilter
    participant SC as WgcScreenCapture
    participant RS as RecognitionService
    participant UIA as UiaElementResolver<br/>[MTA 专线]
    participant OCR as OcrTextResolver
    participant DG as DescriptionGenerator<br/>+CropCalculator
    participant RP as GuideRepository
    participant OV as RecorderViewModel<br/>[UI 线程]

    U->>HK: 鼠标左键按下
    activate HK
    Note right of HK: 硬约束 ＜1ms<br/>禁止 IO/日志/锁
    HK->>CH: Writer.TryWrite(RawInputEvent)
    HK-->>U: CallNextHookEx 立即返回
    deactivate HK

    CS->>CH: await ReadAllAsync()
    activate CS
    CS->>NF: TryAccept(down)
    NF-->>CS: false（等待 400ms 双击窗口）
    U->>HK: 抬起，且无二次点击
    HK->>CH: TryWrite(up)
    CS->>NF: TryAccept(up)
    Note right of NF: 位移≤10px -> Click<br/>400ms 无二击 -> 非双击<br/>3s 同元素 -> MergedCount++
    NF-->>CS: CapturedAction{Click,(x,y),ts}

    CS->>CS: Task.Delay(CaptureDelayMs=120)
    CS->>SC: CaptureAtAsync(point)
    Note right of SC: CreateFreeThreaded 帧池<br/>自身窗口已 WDA_EXCLUDEFROMCAPTURE
    SC-->>CS: CapturedFrame{png,monitorOrigin,dpiScale}
    CS->>SC: TryGetPreFrame(ts-120)
    SC-->>CS: preFrame

    CS->>RS: ResolveAsync(point, frame, Click)
    activate RS
    RS->>UIA: FromPointAsync(point, 800ms)
    alt UIA 命中且 Name 非空
        UIA-->>RS: StepTarget{...} resolvedBy=Uia
    else Name 空 / 超时 / 提权
        UIA-->>RS: 部分信息或 null
        RS->>OCR: RecognizeAsync(png, 点击点周围 200x80)
        alt OCR 可用且有文本
            OCR-->>RS: "导出报表" resolvedBy=Ocr
        else 语言包缺失或无文本
            OCR-->>RS: null
            Note right of OCR: 显式降级并写诊断页
            RS->>RS: 窗口标题+控件类型+方位词<br/>resolvedBy=Fallback
        end
    end
    RS-->>CS: RecognitionResult{target,resolvedBy,ocrText,risks}
    deactivate RS

    CS->>DG: Generate(action, target, template)
    DG-->>CS: "点击「订单管理」菜单项"
    CS->>DG: CropCalculator.Compute(rect, frameSize, settings)
    DG-->>CS: cropRect
    CS->>CS: IsPassword -> 追加 Redaction{Blur,permanent=true}<br/>生成稳定 Guid Id
    CS->>RP: SaveRawFrameAsync(full/pre)
    RP-->>CS: 相对路径
    CS->>RP: SaveAsync(guide)  原子写 tmp -> File.Replace
    CS->>OV: StepCaptured -> Dispatcher.InvokeAsync
    deactivate CS
    OV-->>U: 浮标「● 07 步 · 01:23」
```

### 4.2 链路 (b)：编辑器改描述 / 加标注 → 导出 PDF

```mermaid
sequenceDiagram
    autonumber
    actor U as 用户
    participant EVM as EditorViewModel
    participant AC as AnnotationCanvas
    participant SVM as StepViewModel
    participant AR as AnnotationRenderer<br/>[线程池]
    participant RP as GuideRepository
    participant EXV as ExportViewModel
    participant EXS as ExportService
    participant CTX as ExportContext
    participant RD as RedactionPainter
    participant PDF as PdfExporter(QuestPDF)
    participant DS as DialogService

    U->>EVM: 打开指南
    EVM->>RP: LoadAsync(guideDir)
    RP-->>EVM: Guide
    loop 每个步骤
        EVM->>AR: RenderThumbnailAsync(160px)
        AR-->>EVM: 缩略图
    end

    U->>SVM: 编辑描述文本
    SVM->>SVM: Model.UserText = 新值<br/>GeneratedText 不变

    U->>AC: 选「箭头」工具拖拽
    AC->>AC: 预览坐标 -> 图像像素坐标
    AC->>EVM: AnnotationChanged(Annotation{Arrow,...})
    EVM->>SVM: Annotations.Add(a)
    EVM->>AR: RenderStepAsync(BurnAllRedactions=false)
    activate AR
    AR->>AR: 载入 raw -> 裁剪 cropRect
    AR->>RD: BurnIn 仅 permanent=true
    AR->>AR: 绘制 highlight/badge/arrow
    AR-->>EVM: 预览 PNG
    deactivate AR
    EVM->>RP: SaveAsync（500ms 防抖）

    U->>EXV: 点击「导出」
    EXV->>EXS: EstimateSizeAsync
    EXS-->>EXV: 预估体积（GIF>10MB 预警）
    U->>EXV: 选 PDF + 封面 + 目录，确定
    EXV->>EXS: ExportAsync(guide, options, progress, ct)
    activate EXS
    EXS->>CTX: PrepareAsync()
    activate CTX
    loop 每个步骤
        CTX->>AR: RenderStepAsync(BurnAllRedactions=TRUE)
        Note right of AR: 导出路径所有 redaction<br/>一律像素级销毁
        AR->>RD: BurnIn 全部
        AR-->>CTX: 成品 PNG -> WorkDir
        CTX-->>EXS: progress.Report(i/total)
    end
    CTX-->>EXS: RenderedStep[]
    deactivate CTX
    EXS->>PDF: ExportAsync(ctx, options, progress, ct)
    PDF->>PDF: 封面 -> 目录 -> 分步图文
    PDF-->>EXS: {guideDir}/exports/xxx.pdf
    EXS->>EXS: 清理 WorkDir
    EXS-->>EXV: ExportResult{Success,FilePath,Bytes,ElapsedMs}
    deactivate EXS
    EXV->>DS: 打开文件 / 打开文件夹 / 复制路径
    DS-->>U: Explorer 定位产物
```

### 4.3 辅助流程（简述，不单独画图）

| 流程 | 关键路径 |
|------|---------|
| **应用启动** | `App.OnStartup` → 单实例互斥 → `HostApplicationBuilder` → Serilog → `SettingsStore.Load` → `WindowGuard.ExcludeFromCapture(所有窗口)` → `HotkeyManager.TryRegister × 7`（失败弹改键） → `TrayIconService.Show` → `RecordingOrchestrator.RecoverUnfinishedAsync()` |
| **崩溃恢复** | 录制开始写 `.clickdoc-lock`（含 PID + 起始时间），每步落盘；正常停止删锁。启动时 `FindUnfinishedAsync()` 扫描存在锁文件的目录 → 提示"检测到未完成录制，是否恢复" |
| **紧急销毁** | `Ctrl+Alt+Esc` → `CaptureService.DiscardAsync()` → 停钩子 → 递归删除会话目录（含 raw 图） → 托盘气泡确认 |
| **重拍单步** | 编辑器 → 隐藏主窗 → 全屏框选覆盖层 → 新 raw 图写入 `{index:D3}-full.png`（覆盖）→ `cropRect` 重算 → 标注保留但越界的裁掉 |
| **导出前占位符检查** | `ExportContext.PrepareAsync` 发现 `IsPlaceholder()` 的步骤 → 抛 `PlaceholderStepException` → UI 定位到第一个未填步骤 |

---

## 5. 待明确事项

| # | 事项 | 我的假设（工程师按此实现，除非主理人推翻） |
|---|------|------|
| 1 | **TFM 修正需确认** | Rendering/Export 从 `net8.0-windows10.0.19041.0` 降为 `net8.0`（见 §1.3）。若坚持 PM 原方案，`ClickDoc.Tests` 必须同步改为 `net8.0-windows10.0.19041.0`，二选一，不能都不改。**我按修正方案实现。** |
| 2 | **QuestPDF 许可** | 2024.x 起为 QuestPDF Community License（年营收 < $1M USD 免费，自用/小团队适用）。若未来商业化需评估。若需绝对宽松，可回退到 `2022.12.1`（MIT），但会失去部分排版 API。**我按 `2024.7.3` 实现。** |
| 3 | **键盘输入是否记录明文**（PRD Q4） | 默认**不记录明文**，只生成"在「X」中输入内容"；`RecognitionSettings.RecordTypedText` 开关默认 `false`。产品内明示"本软件不记录键盘明文"（对应风险 R5 杀软误报）。 |
| 4 | **Word (.docx) 导出** | PRD 列为 P1，PM v0.1 范围未包含。**v0.1 不做**，但 `ExportFormat` 枚举预留 `Docx`，`IExportService` 遇到未注册格式抛 `NotSupportedException`。 |
| 5 | **无 .NET SDK 的验证边界** | 交付物为源码 + 测试代码，**无法执行 `dotnet build` / `dotnet test`**。所有 NuGet 版本号为人工锁定，首次有 SDK 的机器上需先跑一次 `dotnet restore` 校正；`M0 四项实测` 转化为「诊断页 + 本机自测清单」，需真机勾选验证。 |

---

## Part B · 任务拆解

## 6. 依赖包清单（版本锁定，不使用浮动版本）

> 统一在 `Directory.Build.props` 中集中管理 `<Nullable>enable</Nullable>`、`<LangVersion>latest</LangVersion>`、`<ImplicitUsings>enable</ImplicitUsings>`、`<Version>0.1.0</Version>`。

### ClickDoc.Core（net8.0）
```xml
<!-- 无第三方依赖：仅 BCL（System.Text.Json / System.Threading.Channels 内置） -->
```
> **刻意保持零依赖**——这是 Core 能 100% 单测、能被任何层引用的前提。

### ClickDoc.Capture（net8.0-windows10.0.19041.0）
```xml
<PackageReference Include="FlaUI.Core"                              Version="4.0.0" />
<PackageReference Include="FlaUI.UIA3"                              Version="4.0.0" />
<PackageReference Include="Microsoft.Extensions.DependencyInjection.Abstractions" Version="8.0.2" />
<PackageReference Include="Microsoft.Extensions.Logging.Abstractions"            Version="8.0.2" />
```
> WinRT（`Windows.Graphics.Capture`、`Windows.Media.Ocr`、`Windows.Graphics.DirectX.Direct3D11`）由 TFM `net8.0-windows10.0.19041.0` 自动投影，**不需要** `Microsoft.Windows.CsWinRT` 包。
> 低级钩子、`SetWindowDisplayAffinity`、DPI、Token 提权检测**全部手写 P/Invoke**，不引第三方。

### ClickDoc.Rendering（net8.0）
```xml
<PackageReference Include="SkiaSharp"                               Version="2.88.8" />
<PackageReference Include="SkiaSharp.NativeAssets.Win32"            Version="2.88.8" />
<PackageReference Include="Microsoft.Extensions.DependencyInjection.Abstractions" Version="8.0.2" />
```

### ClickDoc.Export（net8.0）
```xml
<PackageReference Include="QuestPDF"                                Version="2024.7.3" />
<PackageReference Include="Markdig"                                 Version="0.37.0" />
<PackageReference Include="FFMpegCore"                              Version="5.1.0" />
<PackageReference Include="SkiaSharp"                               Version="2.88.8" />
<PackageReference Include="Microsoft.Extensions.DependencyInjection.Abstractions" Version="8.0.2" />
<PackageReference Include="Microsoft.Extensions.Logging.Abstractions"            Version="8.0.2" />
```
> **不打包 ffmpeg 二进制**，运行期由 `FFmpegLocator` 定位。

### ClickDoc.App（net8.0-windows10.0.19041.0 · WinExe · UseWPF）
```xml
<PackageReference Include="CommunityToolkit.Mvvm"                   Version="8.3.2" />
<PackageReference Include="Microsoft.Extensions.DependencyInjection" Version="8.0.1" />
<PackageReference Include="Microsoft.Extensions.Hosting"            Version="8.0.1" />
<PackageReference Include="Microsoft.Extensions.Configuration.Json" Version="8.0.1" />
<PackageReference Include="Serilog"                                 Version="4.0.1" />
<PackageReference Include="Serilog.Extensions.Hosting"              Version="8.0.0" />
<PackageReference Include="Serilog.Sinks.File"                      Version="6.0.0" />
<PackageReference Include="SkiaSharp.Views.WPF"                     Version="2.88.8" />
<PackageReference Include="H.NotifyIcon.Wpf"                        Version="2.1.3" />
<PackageReference Include="Microsoft.Xaml.Behaviors.Wpf"            Version="1.1.135" />
```

### ClickDoc.Tests（net8.0）
```xml
<PackageReference Include="Microsoft.NET.Test.Sdk"                  Version="17.10.0" />
<PackageReference Include="xunit"                                   Version="2.9.0" />
<PackageReference Include="xunit.runner.visualstudio"               Version="2.8.2" />
<PackageReference Include="FluentAssertions"                        Version="6.12.0" />
<PackageReference Include="coverlet.collector"                      Version="6.0.2" />
```
> `FluentAssertions` **必须锁 6.12.0**——7.x/8.x 起改为商业许可。

### 工程引用图
```
Core     ← Capture, Rendering, Export, App, Tests
Rendering ← Export, App, Tests
Export   ← App, Tests
Capture  ← App
```

---

## 7. 任务列表（5 批次 / 18 任务，按实现顺序）

> **执行原则**：同一批次内的任务彼此无依赖，工程师可"批量写完一批再下一批"。跨批次严格串行。
> 每个任务均 ≥3 个源文件，无单文件任务。

### 批次总览

| 批次 | 名称 | 任务 | 交付判据 |
|------|------|------|---------|
| **B1** | 地基 | T01 | 6 工程可 `dotnet restore`，引用关系正确 |
| **B2** | Core 纯逻辑 | T02 · T03 · T04 | Core 零 Windows 依赖，可被 Tests 完整引用 |
| **B3** | 能力层 | T05 · T06 · T07 · T08 · T09 | 钩子/截图/识别/渲染四条能力独立可用 |
| **B4** | 导出层 | T10 · T11 · T12 | 五种格式渲染器全部实现 |
| **B5** | 应用层 + 测试 | T13 · T14 · T15 · T16 · T17 · T18 | 完整闭环 + 单测覆盖 |

### 任务明细

| ID | 任务名 | 工程 | 源文件 | dependsOn | 优先级 |
|----|--------|------|--------|-----------|--------|
| **T01** | 解决方案与工程骨架 | 全部 | `ClickDoc.sln`、`Directory.Build.props`、`.gitignore`、6 个 `.csproj`、`src/ClickDoc.App/app.manifest`（PerMonitorV2 + longPathAware）、`App.xaml`(.cs) 空壳、`ServiceRegistration.cs` 骨架 | — | P0 |
| **T02** | Core 领域模型与抽象接口 | Core | `Models/Guide.cs`、`Models/Step.cs`、`Models/Annotation.cs`、`Models/Geometry.cs`、`Models/InputEvent.cs`、`Models/ExportOptions.cs`、`Models/AppSettings.cs`、`Abstractions/ICaptureService.cs`、`Abstractions/IRecognitionService.cs`、`Abstractions/IRenderingAndExport.cs` | T01 | P0 |
| **T03** | Core 序列化、路径与仓储 | Core | `Serialization/GuideJson.cs`、`Storage/GuidePaths.cs`、`Storage/FileSystemGuideRepository.cs`、`CoreServiceCollectionExtensions.cs` | T02 | P0 |
| **T04** | Core 录制纯逻辑 | Core | `Pipeline/EventNoiseFilter.cs`、`Text/DescriptionGenerator.cs`、`Text/SensitivePatternScanner.cs`、`Geometry/CropCalculator.cs`、`Diagnostics/SessionMetrics.cs` | T02 | P0 |
| **T05** | 底层互操作 + 钩子 + 快捷键 | Capture | `Interop/NativeMethods.cs`、`Interop/NativeStructs.cs`、`Hooks/LowLevelInputHook.cs`、`Hooks/HookWatchdog.cs`、`Hooks/HotkeyManager.cs` | T02 | P0 |
| **T06** | 屏幕捕获 + DPI + 自我排除 | Capture | `Screen/DpiHelper.cs`、`Screen/WgcScreenCapture.cs`、`Screen/GdiScreenCapture.cs`、`Screen/FrameRingBuffer.cs`、`Screen/WindowGuard.cs` | T02, T05 | P0 |
| **T07** | 四级识别管线 | Capture | `Recognition/UiaElementResolver.cs`、`Recognition/OcrTextResolver.cs`、`Recognition/RecognitionService.cs`、`Session/ElevationService.cs` | T02, T04 | P0 |
| **T08** | 录制会话编排 + 环境探测 | Capture | `Session/CaptureService.cs`、`Diagnostics/EnvironmentProbe.cs`、`CaptureServiceCollectionExtensions.cs` | T03, T04, T05, T06, T07 | P0 |
| **T09** | Skia 渲染：裁剪 / 标注 / 不可逆打码 | Rendering | `RenderTheme.cs`、`SkiaImageIo.cs`、`AnnotationRenderer.cs`、`AnnotationPainters.cs`、`RedactionPainter.cs`、`RenderingServiceCollectionExtensions.cs` | T02 | P0 |
| **T10** | 导出骨架 + Markdown + HTML | Export | `ExportService.cs`、`ExportContextImpl.cs`、`Exporters/MarkdownExporter.cs`、`Exporters/HtmlExporter.cs`、`Templates/HtmlTemplate.cs`、`ExportServiceCollectionExtensions.cs` | T03, T09 | P0 |
| **T11** | 导出 PDF | Export | `Exporters/PdfExporter.cs`、`Templates/PdfDocumentTemplate.cs`、`ExportService.cs`（注册 PDF 格式派发） | T10 | P0 |
| **T12** | 导出 GIF / MP4 | Export | `Video/FrameSequenceBuilder.cs`、`Video/FFmpegLocator.cs`、`Exporters/GifExporter.cs`、`Exporters/Mp4Exporter.cs` | T10 | P0 |
| **T13** | App 宿主：主题 / DI / 托盘 / 浮标 / 快捷键接线 | App | `Themes/Tokens.xaml`、`Themes/Controls.xaml`、`ServiceRegistration.cs`、`Services/SettingsStore.cs`、`Services/TrayIconService.cs`、`Services/DialogService.cs`、`Views/RecorderOverlayWindow.xaml`(.cs)、`ViewModels/RecorderViewModel.cs`、`Views/QuickNoteWindow.xaml`(.cs)、`Services/RecordingOrchestrator.cs`、`App.xaml.cs`（完整化） | T01, T03, T08 | P0 |
| **T14** | 主窗 + 库列表 | App | `Views/MainWindow.xaml`(.cs)、`ViewModels/MainViewModel.cs`、`Views/LibraryView.xaml`(.cs)、`ViewModels/LibraryViewModel.cs`、`Converters/AppConverters.cs` | T13 | P0 |
| **T15** | 编辑器 + 标注画布 | App | `Views/EditorWindow.xaml`(.cs)、`ViewModels/EditorViewModel.cs`、`ViewModels/StepViewModel.cs`、`Controls/AnnotationCanvas.cs`、`Behaviors/DragReorderBehavior.cs` | T09, T14 | P0 |
| **T16** | 导出面板 + 设置 + 诊断页 | App | `Views/ExportDialog.xaml`(.cs)、`ViewModels/ExportViewModel.cs`、`Views/SettingsWindow.xaml`(.cs)、`ViewModels/SettingsViewModel.cs`、`Views/DiagnosticsView.xaml`(.cs)、`ViewModels/DiagnosticsViewModel.cs` | T11, T12, T15 | P0 |
| **T17** | xUnit：Core | Tests | `TestSupport/GuideFixtures.cs`、`Core/EventNoiseFilterTests.cs`、`Core/DescriptionGeneratorTests.cs`、`Core/CropCalculatorTests.cs`、`Core/GuideSerializationTests.cs`、`Core/SensitivePatternScannerTests.cs`、`Core/GuidePathsAndRepositoryTests.cs` | T03, T04 | P0 |
| **T18** | xUnit：Export / Rendering | Tests | `Export/MarkdownHtmlExportTests.cs`、`Export/QuestPdfExportTests.cs`、`Export/RenderingAndRedactionTests.cs`（含 `EffectiveText` 采用、相对路径、base64 自包含、占位符阻断、Skia 裁剪尺寸、标注命中、打码像素销毁断言） | T10, T17 | P1 |

### 任务依赖图

```mermaid
graph TD
    T01["T01 工程骨架<br/>(全部)"]

    subgraph B2["B2 · Core 纯逻辑"]
        T02["T02 领域模型+抽象接口"]
        T03["T03 序列化+路径+仓储"]
        T04["T04 降噪+描述+裁剪+敏感扫描"]
    end

    subgraph B3["B3 · 能力层"]
        T05["T05 Interop+钩子+快捷键"]
        T06["T06 WGC截图+DPI+自我排除"]
        T07["T07 UIA+OCR+四级识别"]
        T08["T08 录制会话编排+环境探测"]
        T09["T09 Skia 标注/裁剪/打码"]
    end

    subgraph B4["B4 · 导出层"]
        T10["T10 导出骨架+MD+HTML"]
        T11["T11 PDF (QuestPDF)"]
        T12["T12 GIF/MP4 (FFMpegCore)"]
    end

    subgraph B5["B5 · 应用层 + 测试"]
        T13["T13 宿主+托盘+浮标+快捷键"]
        T14["T14 主窗+库列表"]
        T15["T15 编辑器+标注画布"]
        T16["T16 导出面板+设置+诊断"]
        T17["T17 xUnit Core"]
        T18["T18 xUnit Export"]
    end

    T01 --> T02
    T02 --> T03
    T02 --> T04
    T02 --> T05
    T02 --> T09
    T05 --> T06
    T02 --> T07
    T04 --> T07
    T03 --> T08
    T04 --> T08
    T05 --> T08
    T06 --> T08
    T07 --> T08
    T03 --> T10
    T09 --> T10
    T10 --> T11
    T10 --> T12
    T01 --> T13
    T03 --> T13
    T08 --> T13
    T13 --> T14
    T09 --> T15
    T14 --> T15
    T11 --> T16
    T12 --> T16
    T15 --> T16
    T03 --> T17
    T04 --> T17
    T10 --> T18
    T17 --> T18

    style T01 fill:#FFF3EC,stroke:#E8590C,stroke-width:2px
    style T08 fill:#FFF3EC,stroke:#E8590C,stroke-width:2px
    style T15 fill:#FFF3EC,stroke:#E8590C,stroke-width:2px
    style T16 fill:#FFF3EC,stroke:#E8590C,stroke-width:2px
```

---

## 8. 共享知识（跨文件约定，工程师必须逐条遵守）

### 8.1 命名与代码风格

| 项 | 约定 |
|----|------|
| 命名空间 | 与目录一一对应：`ClickDoc.Core.Models`、`ClickDoc.Capture.Hooks`、`ClickDoc.App.ViewModels` |
| 接口 | `I` 前缀；实现类去掉 `I`（`ICaptureService` → `CaptureService`）；多实现加限定前缀（`WgcScreenCapture` / `GdiScreenCapture`） |
| 异步方法 | 一律 `Async` 后缀；一律接受 `CancellationToken ct` 作为最后一个参数；库层一律 `ConfigureAwait(false)`（App 层 ViewModel 不加） |
| 可空性 | 全解决方案 `<Nullable>enable</Nullable>`；模型上的可选字段显式 `string?` |
| P/Invoke | 全部集中在 `Interop/NativeMethods.cs`，`internal static partial class`，用 `[LibraryImport]`（.NET 8 源生成）优先，无法用时才 `[DllImport]` |
| ViewModel | `partial class XxxViewModel : ObservableObject`，用 `[ObservableProperty]` / `[RelayCommand]` 源生成 |
| 文件头 | 不写版权头，不写作者注释；类级 XML 注释只写"为什么"，不写"是什么" |

### 8.2 目录与文件约定（**整目录可拷贝**是硬要求）

```
%USERPROFILE%\Documents\ClickDoc\
└── 20260808-用户退款操作流程\          ← {yyyyMMdd}-{清洗后标题}，重名追加 -2/-3
    ├── guide.json                      ← 唯一真相源
    ├── .clickdoc-lock                  ← 仅录制中存在；含 PID + 起始时间，用于崩溃恢复
    ├── assets\
    │   ├── raw\001-full.png            ← 原始全屏（永不修改）
    │   │   \001-pre.png                ← 点击前帧（可选）
    │   └── rendered\001.png            ← 成品缓存（可安全删除重建）
    └── exports\用户退款操作流程.pdf
```

- 索引编号 `{index:D3}`，**跟随 `Step.Index`**；删除步骤后 `Reindex()` 但**不重命名已有文件**（避免大量 IO），文件名仅在创建时确定，`ScreenshotRef.Raw` 记录真实路径。
- 全局配置：`%APPDATA%\ClickDoc\settings.json`；日志：`%LOCALAPPDATA%\ClickDoc\logs\`；导出临时帧：`%TEMP%\ClickDoc\{guideId}\`（导出结束必删）。
- 标题清洗：移除 `\/:*?"<>|` 与控制字符，截断到 60 字符，尾部空格/点号剔除。

### 8.3 坐标系与单位（**最容易写错的地方**）

| 概念 | 定义 |
|------|------|
| **单位** | 全部**物理像素**（device pixels），任何地方都不用 WPF 的 DIP |
| **屏幕坐标** | 虚拟桌面坐标系，原点为主屏左上角，**可为负**（副屏在左/上时） |
| **图像坐标** | raw 全屏 PNG 的像素坐标系，原点 (0,0) = 该图左上角 |
| **换算** | `图像坐标 = 屏幕坐标 - ScreenshotRef.MonitorOrigin`。`DpiHelper.ToImageSpace()` 是唯一入口，**禁止在别处手写减法** |
| **持久化** | `guide.json` 中的 `target.boundingRect`、`screenshot.cropRect`、`annotation.rect/from/to`、`redaction.rect` **一律图像坐标** |
| **DPI** | `ScreenshotRef.DpiScale` 逐步骤记录（多屏不同缩放）；`guide.context.dpiScale` 仅主屏参考值，**不参与换算** |
| **预览换算** | `AnnotationCanvas` 内：`图像坐标 = (控件坐标 - letterbox偏移) / 预览缩放比`，缩放比 = `预览控件宽 / cropRect.Width` |

### 8.4 JSON 序列化设置（单一来源：`GuideJson.Options`）

```
PropertyNamingPolicy      = JsonNamingPolicy.CamelCase
DefaultIgnoreCondition    = JsonIgnoreCondition.WhenWritingNull
WriteIndented             = true            // guide.json 需人类可读、可 Git diff
Converters                = JsonStringEnumConverter(camelCase),
                            RectIJsonConverter    -> [x, y, w, h]
                            PointIJsonConverter   -> [x, y]
Encoder                   = JavaScriptEncoder.UnsafeRelaxedJsonEscaping  // 中文不转义
ReadCommentHandling       = Skip
AllowTrailingCommas       = true
```

- `DateTimeOffset` 用默认 ISO 8601 带偏移（`2026-08-08T15:24:00+08:00`）。
- **向前兼容**：反序列化忽略未知字段（默认行为），不要设 `UnmappedMemberHandling.Disallow`。
- **原子写**：`guide.json.tmp` → `Flush` → `File.Replace(tmp, target, backup: null)`，防断电半文件。
- `EffectiveText` / `IsPlaceholder` 是方法或 `[JsonIgnore]` 属性，**绝不序列化**。

### 8.5 异常与日志约定

| 层 | 异常策略 |
|----|---------|
| **Core** | 只抛 `ArgumentException` / `InvalidOperationException` / 自定义 `GuideSchemaException`；不吞异常、不写日志（Core 无日志依赖） |
| **Capture** | 单步失败**不得中断会话**：捕获异常 → 记 `LogWarning` → 生成一个 `resolvedBy=fallback` 的占位步骤 → 继续。钩子注册失败必须向上抛，由 UI 显式提示 |
| **Export** | 自定义 `FFmpegNotFoundException` / `PlaceholderStepException` / `ExportFailedException`，UI 需按类型给不同引导 |
| **App** | `DispatcherUnhandledException` + `AppDomain.UnhandledException` + `TaskScheduler.UnobservedTaskException` 三处兜底，写日志 + 友好弹窗 + 不静默退出 |

日志级别：`Verbose` 单事件级（默认关）／`Debug` 每步耗时明细／`Information` 会话与导出生命周期／`Warning` 降级与重试／`Error` 用户可感知失败。
**日志中禁止出现**：键盘明文、OCR 识别到的完整敏感串（只记 `RiskKind` 与脱敏样本如 `138****1234`）、绝对用户路径以外的隐私信息。

### 8.6 打码不可逆原则（安全红线的落地细则）

1. `RedactionPainter.BurnIn` **直接改写 `SKBitmap` 像素缓冲**，不使用可移除图层、不使用带 alpha 的覆盖层。
2. 渲染管线顺序**固定**：`载入 raw → 裁剪 → 打码销毁 → 绘制标注 → 缩放输出`。**打码必须在标注之前、缩放之前**（缩放在后可防止马赛克块被插值还原）。
3. 模糊必须用足够大的 sigma（`Intensity` 默认 18，最小 10），并**先降采样再升采样**（`SKSamplingOptions.None`），确保信息真正丢失，而非可用锐化恢复。
4. 编辑器预览：只销毁 `Permanent == true`。**导出：`StepRenderOptions.BurnAllRedactions = true`，无条件销毁全部**。
5. `IsPassword == true` 的元素，`StepFactory` 自动追加 `Redaction { Kind = Blur, Rect = target.BoundingRect, Permanent = true }`，且**该 Redaction 在 UI 上不可删除**（只能调整范围）。
6. 「永久应用打码」操作会**改写 raw 原图并清空对应 Redaction**——这是唯一允许修改 raw 的路径，执行前必须二次确认，且明示不可撤销。

### 8.7 其它跨层约定

- **相对路径**：`guide.json` 中所有资产路径均为**正斜杠**相对路径（`assets/raw/001-full.png`），跨平台与 Markdown 友好；读写时经 `GuidePaths.ToAbsolute/ToRelative` 转换，禁止直接字符串拼接。
- **颜色**：一律 `#RRGGBB` 大写字符串；`GuideTheme.AccentColor` 默认 `#E8590C`（与原型一致）。
- **进度**：所有长任务通过 `IProgress<ExportProgress>` 上报，`ExportProgress { int Current, int Total, string Stage }`。
- **取消**：所有 `Async` 方法必须真实响应 `CancellationToken`；ffmpeg 子进程取消要 `Kill(entireProcessTree: true)`。
- **DI 注册**：每层只暴露一个 `Add{Layer}(this IServiceCollection)` 扩展方法，App 层不 `new` 任何服务。
- **UI 线程安全**：ViewModel 中任何来自后台线程的回调，必须 `await Dispatcher.InvokeAsync(...)` 或经由 `IProgress<T>`。
- **设置热生效**：`SettingsStore` 变更后广播；快捷键、截图延时、模板、主题色需即时生效，数据目录变更需重启提示。

---

## 附录：与 PM v0.1 构建简报的差异清单

| # | PM 简报 | 本设计 | 理由 |
|---|---------|--------|------|
| 1 | Rendering / Export = `net8.0-windows10.0.19041.0` | 改为 `net8.0` | 否则 `net8.0` 的 Tests 无法引用 Export，"xUnit 覆盖 Core/Export"落空；且两者无 Windows-only API |
| 2 | `guide.context.dpiScale` 单独记 | 保留，**另加** `ScreenshotRef.MonitorOrigin` + `ScreenshotRef.DpiScale` | 多显示器不同缩放时全局 DPI 不足以还原坐标 |
| 3 | 钩子"存活心跳防 300ms 摘钩" | 具体化为 `HookWatchdog` 60s 幂等重注册 + `LastCallbackUtc` 诊断展示 | Windows 没有查询"钩子是否仍在链上"的 API，周期性重注册是唯一可靠手段 |
| 4 | 未提 Word 导出 | 明确 v0.1 不做，枚举预留 `Docx` | 与 PRD P1 一致，避免范围蔓延 |
| 5 | 未提编辑器窗口形态 | 编辑器为**独立 `EditorWindow`**（非主窗内嵌页） | 对齐 `clickdoc-editor.html` 原型（自带标题栏 + 状态栏），且录制结束后可直接弹出 |
