using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ClickDoc.App.ViewModels;
using ClickDoc.Core.Models;
using Microsoft.Win32;

namespace ClickDoc.App.Views;

public partial class SettingsWindow : Window
{
    /// <summary>正在录制按键的绑定（null = 未录制）。</summary>
    private HotkeyBinding? _capturingBinding;

    public SettingsWindow(SettingsViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        PreviewKeyDown += SettingsWindow_PreviewKeyDown;
    }

    private void BrowseDataDir_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "选择数据目录",
            Multiselect = false,
        };

        // InitialDirectory：用当前设置值（若存在）
        if (DataContext is SettingsViewModel vm && !string.IsNullOrWhiteSpace(vm.Model.Storage.DataDirectory))
        {
            dlg.InitialDirectory = vm.Model.Storage.DataDirectory;
        }

        bool? ok = dlg.ShowDialog();
        if (ok == true && DataContext is SettingsViewModel vm2 && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            vm2.Model.Storage.DataDirectory = dlg.FolderName;
            vm2.RaiseModelChanged();
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    // ---------- 快捷键录制 ----------
    private void CaptureHotkey_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: HotkeyBinding binding })
        {
            return;
        }

        _capturingBinding = binding;
        CaptureHint.Visibility = Visibility.Visible;
        // 把焦点移开按钮，避免按钮吞掉按键
        Focus();
    }

    private void SettingsWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_capturingBinding is null)
        {
            return;
        }

        e.Handled = true;

        if (e.Key == Key.Escape)
        {
            EndCapture();
            return;
        }

        // 仅修饰键（无主键）时忽略，等待主键
        if (e.Key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.System)
        {
            return;
        }

        var mods = Keyboard.Modifiers;
        var hk = HotkeyModifiers.None;
        if (mods.HasFlag(ModifierKeys.Control))
        {
            hk |= HotkeyModifiers.Control;
        }

        if (mods.HasFlag(ModifierKeys.Alt))
        {
            hk |= HotkeyModifiers.Alt;
        }

        if (mods.HasFlag(ModifierKeys.Shift))
        {
            hk |= HotkeyModifiers.Shift;
        }

        if (mods.HasFlag(ModifierKeys.Windows))
        {
            hk |= HotkeyModifiers.Win;
        }

        int vk = KeyInterop.VirtualKeyFromKey(e.Key);
        if (vk == 0)
        {
            return;
        }

        _capturingBinding.Modifiers = hk;
        _capturingBinding.VirtualKey = vk;

        // 刷新显示 + 立即重新探测冲突
        if (DataContext is SettingsViewModel vm)
        {
            vm.RaiseHotkeysChanged();
        }

        EndCapture();
    }

    private void EndCapture()
    {
        _capturingBinding = null;
        CaptureHint.Visibility = Visibility.Collapsed;
    }
}
