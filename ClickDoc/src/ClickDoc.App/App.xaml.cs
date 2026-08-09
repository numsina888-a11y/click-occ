using System.IO;
using System.Windows;
using ClickDoc.App.Services;
using ClickDoc.App.Themes;
using ClickDoc.App.ViewModels;
using ClickDoc.App.Views;
using ClickDoc.Core;
using ClickDoc.Capture;
using ClickDoc.Export;
using ClickDoc.Rendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;
using Serilog.Extensions.Hosting;

namespace ClickDoc.App;

/// <summary>
/// 应用入口。职责：建主机（DI + 日志）→ 解析主窗口 → 显示 → 初始化托盘。
/// 不在此处 new 任何业务服务（架构红线：App 层只做组合）。
/// </summary>
public partial class App : Application
{
    /// <summary>根 DI 容器，供窗口/托盘在代码后置中解析依赖（如设置窗、历史窗）。</summary>
    public static IServiceProvider? Services { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        string logDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ClickDoc", "logs");
        Directory.CreateDirectory(logDir);

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(
                Path.Combine(logDir, "clickdoc-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 7)
            .CreateLogger();

        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Services.AddClickDocCore();
        builder.Services.AddClickDocCapture();
        builder.Services.AddClickDocRendering();
        builder.Services.AddClickDocExport();
        builder.Services.AddClickDocApp();
        builder.Logging.AddSerilog(Log.Logger, dispose: false);

        IHost host = builder.Build();
        Services = host.Services;

        SettingsStore settings = host.Services.GetRequiredService<SettingsStore>();
        ThemeManager.Apply(settings.Settings.Appearance.Theme, settings.Settings.Appearance.AccentColor);

        MainWindow window = host.Services.GetRequiredService<MainWindow>();
        window.Show();

        // 启动最小化到托盘：窗口短暂 Show 以触发 H.NotifyIcon 的 Loaded（创建 Win32 托盘图标），
        // 随后隐藏。普通关闭也会回落到托盘，因此这里只是省去首屏闪现。
        if (settings.Settings.StartMinimized)
        {
            window.Hide();
        }
        // 托盘图标由 MainWindow.xaml 在可视化树中声明（H.NotifyIcon 必须在树中才创建 Win32 图标）
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (Services is { } services)
        {
            services.GetService<TrayIconService>()?.Dispose();
        }

        base.OnExit(e);
    }
}
