using System.Linq;
using System.Windows;
using ClickDoc.App.Views;
using Microsoft.Extensions.DependencyInjection;

namespace ClickDoc.App.Services;

/// <summary>
/// 托盘图标服务：只负责「显示主窗口 / 设置 / 退出」这些行为。
/// <para>
/// <see cref="TaskbarIcon"/> 本身改由 <c>MainWindow.xaml</c> 在可视化树里声明。
/// 原因（H.NotifyIcon 已知坑）：纯代码后台 new 出来的 <see cref="TaskbarIcon"/> 永不触发
/// <c>Loaded</c>，Win32 托盘图标永远不会被创建 —— 表现为「点关闭后窗口消失、托盘里却没有图标、
/// 再也打不开」。放进可视化树后由 WPF 正常加载，生命周期随主窗口走，关闭即释放。
/// 右键菜单与双击的接线在 <c>MainWindow.xaml(.cs)</c>。
/// </para>
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private readonly IServiceProvider _services;

    public TrayIconService(IServiceProvider services)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
    }

    /// <summary>把主窗口从托盘恢复：可见 + 还原 + 激活 + 短暂置顶。</summary>
    public void ShowMainWindow()
    {
        if (Application.Current.MainWindow is not MainWindow w)
        {
            return;
        }

        if (w.Visibility != Visibility.Visible)
        {
            // 从托盘恢复时把任务栏条目一并恢复（隐藏到托盘时已经摘掉）
            w.ShowInTaskbar = true;
            w.Visibility = Visibility.Visible;
        }

        if (w.WindowState == WindowState.Minimized)
        {
            w.WindowState = WindowState.Normal;
        }

        w.Activate();
        // 短暂置顶，确保从托盘恢复时窗口抬到前台
        w.Topmost = true;
        w.Topmost = false;
    }

    /// <summary>先恢复主窗口，再打开（或激活已存在的）设置窗口。</summary>
    public void OpenSettings()
    {
        ShowMainWindow();
        if (App.Services is not { } services)
        {
            return;
        }

        if (Application.Current.Windows.OfType<SettingsWindow>().FirstOrDefault() is { } existing)
        {
            existing.Activate();
            return;
        }

        SettingsWindow win = services.GetRequiredService<SettingsWindow>();
        win.Owner = Application.Current.MainWindow as MainWindow;
        win.Show();
    }

    /// <summary>真正退出：走主窗口的强制退出通道（解除关闭拦截并 Shutdown）。</summary>
    public void Exit()
    {
        if (Application.Current.MainWindow is MainWindow w)
        {
            w.ForceCloseAndExit();
        }
        else
        {
            Application.Current.Shutdown();
        }
    }

    /// <summary>XAML 声明的 <see cref="TaskbarIcon"/> 会随主窗口关闭由 WPF 自动释放，此处无需额外操作。</summary>
    public void Dispose()
    {
    }
}
