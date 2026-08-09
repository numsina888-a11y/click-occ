using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace ClickDoc.Core.Models;

public enum HotkeyId
{
    StartStop,
    PauseResume,
    UndoStep,
    ManualCapture,
    QuickNote,
    SegmentBreak,
    EmergencyDiscard,
}

[Flags]
public enum HotkeyModifiers
{
    None = 0,
    Alt = 1,
    Control = 2,
    Shift = 4,
    Win = 8,
}

/// <summary>一条快捷键绑定。VirtualKey 为 Win32 VK 码。实现 INPC 以便设置页实时刷新显示。</summary>
public sealed class HotkeyBinding : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public HotkeyId Id { get; set; }

    public HotkeyModifiers Modifiers
    {
        get => _modifiers;
        set
        {
            if (_modifiers == value)
            {
                return;
            }

            _modifiers = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ComboText));
        }
    }

    public int VirtualKey
    {
        get => _virtualKey;
        set
        {
            if (_virtualKey == value)
            {
                return;
            }

            _virtualKey = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ComboText));
        }
    }

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value)
            {
                return;
            }

            _enabled = value;
            OnPropertyChanged();
        }
    }

    private HotkeyModifiers _modifiers = HotkeyModifiers.Control | HotkeyModifiers.Alt;
    private int _virtualKey;
    private bool _enabled = true;

    public HotkeyBinding()
    {
    }

    public HotkeyBinding(HotkeyId id, HotkeyModifiers modifiers, int virtualKey)
    {
        Id = id;
        _modifiers = modifiers;
        _virtualKey = virtualKey;
    }

    [JsonIgnore]
    public string DisplayName => Id switch
    {
        HotkeyId.StartStop => "开始 / 停止录制",
        HotkeyId.PauseResume => "暂停 / 继续",
        HotkeyId.UndoStep => "撤销上一步",
        HotkeyId.ManualCapture => "手动补拍一步",
        HotkeyId.QuickNote => "给当前步骤加备注",
        HotkeyId.SegmentBreak => "插入分段点",
        HotkeyId.EmergencyDiscard => "紧急终止并丢弃",
        _ => Id.ToString(),
    };

    /// <summary>可读表达，如 Ctrl + Alt + S。供 UI 绑定（属性版 ToDisplayString）。</summary>
    [JsonIgnore]
    public string ComboText => ToDisplayString();

    /// <summary>可读表达，如 Ctrl + Alt + S。</summary>
    public string ToDisplayString()
    {
        var parts = new List<string>(4);
        if (_modifiers.HasFlag(HotkeyModifiers.Control))
        {
            parts.Add("Ctrl");
        }

        if (_modifiers.HasFlag(HotkeyModifiers.Alt))
        {
            parts.Add("Alt");
        }

        if (_modifiers.HasFlag(HotkeyModifiers.Shift))
        {
            parts.Add("Shift");
        }

        if (_modifiers.HasFlag(HotkeyModifiers.Win))
        {
            parts.Add("Win");
        }

        parts.Add(VirtualKeyName(_virtualKey));
        return string.Join(" + ", parts);
    }

    public static string VirtualKeyName(int vk) => vk switch
    {
        0x1B => "Esc",
        0x08 => "Backspace",
        0x09 => "Tab",
        0x0D => "Enter",
        0x20 => "Space",
        >= 0x70 and <= 0x7B => "F" + (vk - 0x6F),
        >= 0x30 and <= 0x39 => ((char)vk).ToString(),
        >= 0x41 and <= 0x5A => ((char)vk).ToString(),
        _ => "VK_" + vk.ToString("X2"),
    };

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>快捷键注册冲突（被其它软件占用），必须显式提示，禁止静默失败。</summary>
public sealed class HotkeyConflict
{
    public HotkeyId Id { get; set; }

    public string Combination { get; set; } = string.Empty;

    public string Reason { get; set; } = string.Empty;

    public HotkeyConflict()
    {
    }

    public HotkeyConflict(HotkeyId id, string combination, string reason)
    {
        Id = id;
        Combination = combination;
        Reason = reason;
    }
}

/// <summary>热键注册冲突汇总事件参数。</summary>
public sealed class HotkeyConflictsEventArgs : EventArgs
{
    public IReadOnlyList<HotkeyConflict> Conflicts { get; }

    public HotkeyConflictsEventArgs(IReadOnlyList<HotkeyConflict> conflicts)
    {
        Conflicts = conflicts ?? Array.Empty<HotkeyConflict>();
    }
}

public sealed class HotkeySettings
{
    public List<HotkeyBinding> Bindings { get; set; } = CreateDefaults();

    public static List<HotkeyBinding> CreateDefaults()
    {
        const HotkeyModifiers ca = HotkeyModifiers.Control | HotkeyModifiers.Alt;
        return new List<HotkeyBinding>
        {
            new(HotkeyId.StartStop, ca, 0x53),          // S
            new(HotkeyId.PauseResume, ca, 0x50),        // P
            new(HotkeyId.UndoStep, ca, 0x5A),           // Z
            new(HotkeyId.ManualCapture, ca, 0x58),      // X
            new(HotkeyId.QuickNote, ca, 0x4E),          // N
            new(HotkeyId.SegmentBreak, ca, 0x42),       // B
            new(HotkeyId.EmergencyDiscard, ca, 0x1B),   // Esc —— 隐私保险丝，必须存在
        };
    }

    public HotkeyBinding Get(HotkeyId id)
        => Bindings.Find(b => b.Id == id) ?? new HotkeyBinding(id, HotkeyModifiers.Control | HotkeyModifiers.Alt, 0);

    /// <summary>补齐缺失的默认项（老配置升级用）。</summary>
    public void EnsureComplete()
    {
        foreach (var def in CreateDefaults())
        {
            if (!Bindings.Exists(b => b.Id == def.Id))
            {
                Bindings.Add(def);
            }
        }
    }
}

public enum CropAspectRatio
{
    Free,
    Ratio16By9,
    Ratio4By3,
}

public sealed class CaptureSettings
{
    /// <summary>按下到截图的延时，0–500ms。</summary>
    public int ScreenshotDelayMs { get; set; } = 120;

    public bool CapturePreFrame { get; set; } = true;

    /// <summary>前帧滚动缓存帧数。</summary>
    public int PreFrameBufferSize { get; set; } = 5;

    /// <summary>裁剪 padding 系数：padding = max(元素宽高 × 系数, MinPaddingPx)。</summary>
    public double CropPaddingFactor { get; set; } = 0.6d;

    public int MinPaddingPx { get; set; } = 120;

    public CropAspectRatio AspectRatio { get; set; } = CropAspectRatio.Ratio16By9;

    public bool PlayShutterSound { get; set; }

    /// <summary>WGC 不可用时是否允许降级 GDI（会对硬件加速窗口截出黑屏）。</summary>
    public bool AllowGdiFallback { get; set; } = true;

    /// <summary>
    /// 同元素重复点击压制窗口（毫秒）。0 = 关闭压制，每次点击都独立成步（连续录制模式）。
    /// 默认 0，符合"每步都要截图、步骤连续"的预期。
    /// </summary>
    public int SuppressDuplicateClicksMs { get; set; } = 0;
}

public sealed class RecognitionSettings
{
    public bool EnableUia { get; set; } = true;

    public bool EnableOcr { get; set; } = true;

    /// <summary>UIA 放弃式超时，防止无响应目标拖死管线。</summary>
    public int UiaTimeoutMs { get; set; } = 800;

    /// <summary>OCR 取样区域（以点击点为中心）。</summary>
    public int OcrRegionWidth { get; set; } = 200;

    public int OcrRegionHeight { get; set; } = 80;

    public string OcrLanguage { get; set; } = "zh-Hans";

    public DescriptionTemplate Template { get; set; } = new();
}

/// <summary>描述模板。默认 {动词}「{元素名}」{控件类型}，用户可改成英文或更简洁形式。</summary>
public sealed class DescriptionTemplate
{
    public string Pattern { get; set; } = "{动词}「{元素名}」{控件类型}";

    /// <summary>UIA/OCR 均失败时的结构化兜底模板。</summary>
    public string FallbackPattern { get; set; } = "在「{窗口标题}」中{动词}{控件类型}（{方位}）";

    /// <summary>四级占位模板。</summary>
    public string PlaceholderPattern { get; set; } = "{动词} " + Step.PlaceholderToken;

    public string PasswordPattern { get; set; } = "在密码框中输入密码 🔒";

    public string TypePattern { get; set; } = "在「{元素名}」{控件类型}中输入内容";

    public string ScrollPattern { get; set; } = "滚动到页面{方向}";

    public string HotkeyPattern { get; set; } = "按下 {按键}";

    public string DragPattern { get; set; } = "将「{元素名}」拖动到目标位置";

    public string WindowSwitchPattern { get; set; } = "切换到『{窗口标题}』窗口";

    public DescriptionTemplate Clone() => new()
    {
        Pattern = Pattern,
        FallbackPattern = FallbackPattern,
        PlaceholderPattern = PlaceholderPattern,
        PasswordPattern = PasswordPattern,
        TypePattern = TypePattern,
        ScrollPattern = ScrollPattern,
        HotkeyPattern = HotkeyPattern,
        DragPattern = DragPattern,
        WindowSwitchPattern = WindowSwitchPattern,
    };
}

public sealed class PrivacySettings
{
    /// <summary>IsPassword=true 的元素自动打码，默认开启且不建议关闭。</summary>
    public bool AutoRedactPasswordFields { get; set; } = true;

    public bool EnableRegexRiskScan { get; set; } = true;

    public bool ScanPhone { get; set; } = true;

    public bool ScanIdCard { get; set; } = true;

    public bool ScanBankCard { get; set; } = true;

    public bool ScanEmail { get; set; } = true;

    /// <summary>永不截图的进程名（小写，含 .exe）。</summary>
    public List<string> BlacklistProcesses { get; set; } = new();

    /// <summary>录制期间不读取剪贴板。</summary>
    public bool DisableClipboardRead { get; set; } = true;
}

public enum AppThemeMode
{
    Light,
    Dark,
    System,
}

public enum OverlayCorner
{
    BottomRight,
    BottomLeft,
    TopRight,
    TopLeft,
    Custom,
}

public sealed class AppearanceSettings
{
    public string AccentColor { get; set; } = "#E8590C";

    public string? LogoPath { get; set; }

    public BadgeStyle BadgeStyle { get; set; } = BadgeStyle.Circle;

    public AppThemeMode Theme { get; set; } = AppThemeMode.System;

    public OverlayCorner OverlayCorner { get; set; } = OverlayCorner.BottomRight;

    public double OverlayLeft { get; set; } = -1d;

    public double OverlayTop { get; set; } = -1d;
}

public sealed class StorageSettings
{
    /// <summary>空串表示使用 %USERPROFILE%\Documents\ClickDoc。</summary>
    public string DataDirectory { get; set; } = string.Empty;

    /// <summary>自动清理 exports/ 中超过 N 天的产物，0 = 不清理。</summary>
    public int AutoCleanExportsDays { get; set; }

    /// <summary>删除指南时移入回收站而非直接删除。</summary>
    public bool DeleteToRecycleBin { get; set; } = true;
}

public sealed class ExportDefaults
{
    public ExportFormat DefaultFormat { get; set; } = ExportFormat.Markdown;

    /// <summary>空串 = 指南目录下的 exports/。</summary>
    public string DefaultOutputDirectory { get; set; } = string.Empty;

    public int ImageMaxWidth { get; set; } = 1280;

    public bool IncludeCover { get; set; } = true;

    public bool IncludeToc { get; set; } = true;

    public bool HtmlSingleFile { get; set; } = true;

    public bool MarkdownEmbedBase64 { get; set; }

    public int GifWidth { get; set; } = 800;

    public int GifFrameDurationMs { get; set; } = 1800;

    public int Mp4Fps { get; set; } = 30;
}

/// <summary>
/// 全局设置。持久化于 %APPDATA%\ClickDoc\settings.json。
/// 本软件无任何网络请求，因此没有任何"上报/同步/遥测"配置项。
/// </summary>
public sealed class AppSettings
{
    public int SchemaVersion { get; set; } = 1;

    public HotkeySettings Hotkeys { get; set; } = new();

    public CaptureSettings Capture { get; set; } = new();

    public RecognitionSettings Recognition { get; set; } = new();

    public PrivacySettings Privacy { get; set; } = new();

    public AppearanceSettings Appearance { get; set; } = new();

    public StorageSettings Storage { get; set; } = new();

    public ExportDefaults ExportDefaults { get; set; } = new();

    /// <summary>ffmpeg.exe 绝对路径。空串表示由 FFmpegLocator 自动探测。</summary>
    public string FFMpegPath { get; set; } = string.Empty;

    /// <summary>启动后最小化到托盘。</summary>
    public bool StartMinimized { get; set; } = true;

    /// <summary>录制停止后自动打开编辑器。</summary>
    public bool OpenEditorAfterRecording { get; set; } = true;

    public static AppSettings CreateDefault() => new();

    public AppSettings Clone()
    {
        var clone = new AppSettings
        {
            SchemaVersion = SchemaVersion,
            FFMpegPath = FFMpegPath,
            StartMinimized = StartMinimized,
            OpenEditorAfterRecording = OpenEditorAfterRecording,
            Capture = new CaptureSettings
            {
                ScreenshotDelayMs = Capture.ScreenshotDelayMs,
                CapturePreFrame = Capture.CapturePreFrame,
                PreFrameBufferSize = Capture.PreFrameBufferSize,
                CropPaddingFactor = Capture.CropPaddingFactor,
                MinPaddingPx = Capture.MinPaddingPx,
                AspectRatio = Capture.AspectRatio,
                PlayShutterSound = Capture.PlayShutterSound,
                AllowGdiFallback = Capture.AllowGdiFallback,
                SuppressDuplicateClicksMs = Capture.SuppressDuplicateClicksMs,
            },
            Recognition = new RecognitionSettings
            {
                EnableUia = Recognition.EnableUia,
                EnableOcr = Recognition.EnableOcr,
                UiaTimeoutMs = Recognition.UiaTimeoutMs,
                OcrRegionWidth = Recognition.OcrRegionWidth,
                OcrRegionHeight = Recognition.OcrRegionHeight,
                OcrLanguage = Recognition.OcrLanguage,
                Template = Recognition.Template.Clone(),
            },
            Privacy = new PrivacySettings
            {
                AutoRedactPasswordFields = Privacy.AutoRedactPasswordFields,
                EnableRegexRiskScan = Privacy.EnableRegexRiskScan,
                ScanPhone = Privacy.ScanPhone,
                ScanIdCard = Privacy.ScanIdCard,
                ScanBankCard = Privacy.ScanBankCard,
                ScanEmail = Privacy.ScanEmail,
                BlacklistProcesses = new List<string>(Privacy.BlacklistProcesses),
                DisableClipboardRead = Privacy.DisableClipboardRead,
            },
            Appearance = new AppearanceSettings
            {
                AccentColor = Appearance.AccentColor,
                LogoPath = Appearance.LogoPath,
                BadgeStyle = Appearance.BadgeStyle,
                Theme = Appearance.Theme,
                OverlayCorner = Appearance.OverlayCorner,
                OverlayLeft = Appearance.OverlayLeft,
                OverlayTop = Appearance.OverlayTop,
            },
            Storage = new StorageSettings
            {
                DataDirectory = Storage.DataDirectory,
                AutoCleanExportsDays = Storage.AutoCleanExportsDays,
                DeleteToRecycleBin = Storage.DeleteToRecycleBin,
            },
            ExportDefaults = new ExportDefaults
            {
                DefaultFormat = ExportDefaults.DefaultFormat,
                DefaultOutputDirectory = ExportDefaults.DefaultOutputDirectory,
                ImageMaxWidth = ExportDefaults.ImageMaxWidth,
                IncludeCover = ExportDefaults.IncludeCover,
                IncludeToc = ExportDefaults.IncludeToc,
                HtmlSingleFile = ExportDefaults.HtmlSingleFile,
                MarkdownEmbedBase64 = ExportDefaults.MarkdownEmbedBase64,
                GifWidth = ExportDefaults.GifWidth,
                GifFrameDurationMs = ExportDefaults.GifFrameDurationMs,
                Mp4Fps = ExportDefaults.Mp4Fps,
            },
            Hotkeys = new HotkeySettings
            {
                Bindings = Hotkeys.Bindings.ConvertAll(b => new HotkeyBinding(b.Id, b.Modifiers, b.VirtualKey)
                {
                    Enabled = b.Enabled,
                }),
            },
        };
        return clone;
    }

    /// <summary>把设置里的导出默认值套用到一份 ExportOptions 上。</summary>
    public ExportOptions BuildDefaultExportOptions(ExportFormat format)
    {
        var o = new ExportOptions
        {
            Format = format,
            IncludeCover = ExportDefaults.IncludeCover,
            IncludeToc = ExportDefaults.IncludeToc,
            ImageMaxWidth = ExportDefaults.ImageMaxWidth,
            FFMpegPath = string.IsNullOrWhiteSpace(FFMpegPath) ? null : FFMpegPath,
        };
        o.Html.SingleFile = ExportDefaults.HtmlSingleFile;
        o.Markdown.EmbedBase64 = ExportDefaults.MarkdownEmbedBase64;
        o.Gif.Width = ExportDefaults.GifWidth;
        o.Gif.FrameDurationMs = ExportDefaults.GifFrameDurationMs;
        o.Mp4.Fps = ExportDefaults.Mp4Fps;
        return o;
    }

    /// <summary>校验并夹紧非法值，防止手工编辑 settings.json 后崩溃。</summary>
    public void Normalize()
    {
        Capture.ScreenshotDelayMs = Math.Clamp(Capture.ScreenshotDelayMs, 0, 500);
        Capture.PreFrameBufferSize = Math.Clamp(Capture.PreFrameBufferSize, 1, 30);
        Capture.CropPaddingFactor = Math.Clamp(Capture.CropPaddingFactor, 0d, 3d);
        Capture.MinPaddingPx = Math.Clamp(Capture.MinPaddingPx, 0, 600);
        Capture.SuppressDuplicateClicksMs = Math.Clamp(Capture.SuppressDuplicateClicksMs, 0, 10000);
        Recognition.UiaTimeoutMs = Math.Clamp(Recognition.UiaTimeoutMs, 100, 5000);
        Recognition.OcrRegionWidth = Math.Clamp(Recognition.OcrRegionWidth, 40, 1200);
        Recognition.OcrRegionHeight = Math.Clamp(Recognition.OcrRegionHeight, 20, 800);
        ExportDefaults.ImageMaxWidth = Math.Clamp(ExportDefaults.ImageMaxWidth, 320, 4096);
        ExportDefaults.GifWidth = Math.Clamp(ExportDefaults.GifWidth, 240, 1920);
        ExportDefaults.GifFrameDurationMs = Math.Clamp(ExportDefaults.GifFrameDurationMs, 200, 10000);
        ExportDefaults.Mp4Fps = Math.Clamp(ExportDefaults.Mp4Fps, 5, 60);
        if (string.IsNullOrWhiteSpace(Appearance.AccentColor))
        {
            Appearance.AccentColor = "#E8590C";
        }

        Hotkeys.EnsureComplete();
    }
}
