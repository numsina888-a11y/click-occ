using System.Windows;
using System.Windows.Media;
using ClickDoc.Core.Models;
using Microsoft.Win32;

namespace ClickDoc.App.Themes;

/// <summary>
/// 主题管理器：在 App 启动与系统主题变更时，切换 Light/Dark 资源字典，并注入品牌强调色。
/// 资源字典放置在 <c>Application.Resources.MergedDictionaries</c> 中，
/// 所有 XAML 通过 <c>{DynamicResource ...}</c> 引用，从而支持运行时热切换。
/// </summary>
public static class ThemeManager
{
    private const string LightUri = "pack://application:,,,/Themes/Light.xaml";
    private const string DarkUri = "pack://application:,,,/Themes/Dark.xaml";

    private static AppThemeMode _mode = AppThemeMode.System;
    private static string _accent = "#E8590C";
    private static bool _subscribed;

    /// <summary>
    /// 应用主题。会读取系统设置（当 mode=System 时）并在 Windows 主题变更时自动跟随。
    /// </summary>
    public static void Apply(AppThemeMode mode, string accentColor)
    {
        _mode = mode;
        _accent = string.IsNullOrWhiteSpace(accentColor) ? "#E8590C" : accentColor;
        ApplyEffective();
        EnsureSystemWatch();
    }

    private static void ApplyEffective()
    {
        if (Application.Current is not { } app)
        {
            return;
        }

        AppThemeMode effective = _mode == AppThemeMode.System ? ReadSystemTheme() : _mode;
        string uri = effective == AppThemeMode.Dark ? DarkUri : LightUri;

        var merged = app.Resources.MergedDictionaries;
        for (int i = merged.Count - 1; i >= 0; i--)
        {
            string? src = merged[i].Source?.OriginalString;
            if (src == LightUri || src == DarkUri)
            {
                merged.RemoveAt(i);
            }
        }

        var dict = new ResourceDictionary { Source = new Uri(uri, UriKind.Absolute) };

        // 用设置里的强调色覆盖主题默认 Accent（替换键，避免冻结资源无法改色）。
        if (ColorConverter.ConvertFromString(_accent) is Color accent)
        {
            dict["AccentBrush"] = new SolidColorBrush(accent);
        }

        merged.Add(dict);
    }

    /// <summary>读取 Windows 应用主题：AppsUseLightTheme=0 表示深色。</summary>
    private static AppThemeMode ReadSystemTheme()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            object? value = key?.GetValue("AppsUseLightTheme");
            if (value is int i)
            {
                return i == 0 ? AppThemeMode.Dark : AppThemeMode.Light;
            }
        }
        catch
        {
            // 注册表不可读时回退浅色，绝不抛异常阻断启动。
        }

        return AppThemeMode.Light;
    }

    private static void EnsureSystemWatch()
    {
        if (_subscribed)
        {
            return;
        }

        _subscribed = true;
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category != UserPreferenceCategory.General)
            {
                return;
            }

            if (Application.Current is { } app)
            {
                app.Dispatcher.Invoke(() =>
                {
                    if (_mode == AppThemeMode.System)
                    {
                        ApplyEffective();
                    }
                });
            }
        };
    }
}
