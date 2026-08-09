using System.Collections.ObjectModel;
using System.Linq;
using ClickDoc.App.Services;
using ClickDoc.App.Themes;
using ClickDoc.Capture.Hooks;
using ClickDoc.Capture.Recognition;
using ClickDoc.Core.Abstractions;
using ClickDoc.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClickDoc.App.ViewModels;

/// <summary>
/// 设置面板 VM。直接读写 <see cref="SettingsStore"/>.Settings（同一实例，SettingsStore 持有它），
/// 「保存」时落盘 + 主题即时生效 + OCR 引擎语言缓存失效 + 数据目录同步到仓储根。
/// 快捷键在此编辑并即时探测冲突（真正的常驻注册发生在录制开始时，由 MainViewModel 完成）。
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly SettingsStore _store;
    private readonly IGuideRepository _repository;
    private readonly OcrTextResolver _ocr;
    private readonly HotkeyManager _hotkey;
    private string _ocrLanguageAtOpen;
    private IReadOnlyList<HotkeyConflict> _conflicts = Array.Empty<HotkeyConflict>();

    public AppSettings Model => _store.Settings;

    public ObservableCollection<string> OcrLanguages { get; }

    public IReadOnlyList<AppThemeMode> ThemeModes { get; } =
        new[] { AppThemeMode.Light, AppThemeMode.Dark, AppThemeMode.System };

    public IReadOnlyList<BadgeStyle> BadgeStyles { get; } =
        new[] { BadgeStyle.Circle, BadgeStyle.RoundedSquare, BadgeStyle.Pill };

    public IReadOnlyList<ExportFormat> ExportFormats { get; } = System.Enum.GetValues<ExportFormat>().ToList();

    /// <summary>当前快捷键绑定（可直接编辑，编辑即时反映到 Model.Hotkeys.Bindings）。</summary>
    public IReadOnlyList<HotkeyBinding> Hotkeys => Model.Hotkeys.Bindings;

    /// <summary>最近一次「探测」发现的热键冲突（绑定/占用）。</summary>
    public IReadOnlyList<HotkeyConflict> HotkeyConflicts
    {
        get => _conflicts;
        private set
        {
            _conflicts = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasHotkeyConflicts));
        }
    }

    public bool HasHotkeyConflicts => _conflicts.Count > 0;

    public SettingsViewModel(SettingsStore store, IGuideRepository repository, OcrTextResolver ocr, HotkeyManager hotkey)
    {
        _store = store;
        _repository = repository;
        _ocr = ocr;
        _hotkey = hotkey;
        _ocrLanguageAtOpen = Model.Recognition.OcrLanguage;

        OcrLanguages = new ObservableCollection<string> { "zh-Hans", "zh-Hant", "en-US", "ja", "ko" };
        if (!OcrLanguages.Contains(Model.Recognition.OcrLanguage))
        {
            OcrLanguages.Add(Model.Recognition.OcrLanguage);
        }

        // 打开设置即先探测一次，提示已存在的冲突
        HotkeyConflicts = _hotkey.Probe(Model.Hotkeys.Bindings);
    }

    [RelayCommand]
    private void Apply()
    {
        // 主题立即生效（热切换资源字典）
        ThemeManager.Apply(Model.Appearance.Theme, Model.Appearance.AccentColor);

        // 数据目录变更 → 更新仓储根目录（影响历史记录读取位置）
        if (!string.IsNullOrWhiteSpace(Model.Storage.DataDirectory))
        {
            _repository.RootDirectory = Model.Storage.DataDirectory;
        }

        // OCR 语言变更 → 让引擎缓存失效，下次识别用新语言重建引擎
        if (!string.Equals(_ocrLanguageAtOpen, Model.Recognition.OcrLanguage, StringComparison.OrdinalIgnoreCase))
        {
            _ocr.Invalidate();
            _ocrLanguageAtOpen = Model.Recognition.OcrLanguage;
        }

        _store.Save();

        // 保存后重新探测冲突，让用户立刻看到是否还有被占用的组合键
        HotkeyConflicts = _hotkey.Probe(Model.Hotkeys.Bindings);
    }

    /// <summary>用户改完某个组合键后刷新显示。</summary>
    public void RaiseHotkeysChanged() => OnPropertyChanged(nameof(Hotkeys));

    [RelayCommand]
    private void Reset()
    {
        AppSettings def = AppSettings.CreateDefault();
        Model.Hotkeys = def.Hotkeys;
        Model.Capture = def.Capture;
        Model.Recognition = def.Recognition;
        Model.Privacy = def.Privacy;
        Model.Appearance = def.Appearance;
        Model.Storage = def.Storage;
        Model.ExportDefaults = def.ExportDefaults;
        Model.FFMpegPath = def.FFMpegPath;
        Model.StartMinimized = def.StartMinimized;
        Model.OpenEditorAfterRecording = def.OpenEditorAfterRecording;
        _ocrLanguageAtOpen = Model.Recognition.OcrLanguage;

        Apply();
        // 重刷所有 Model.* 绑定（Reset 整体替换了嵌套对象）
        OnPropertyChanged(nameof(Model));
    }

    /// <summary>供「浏览」按钮在直接改 Model.Storage.DataDirectory 后通知界面刷新。</summary>
    public void RaiseModelChanged() => OnPropertyChanged(nameof(Model));
}
