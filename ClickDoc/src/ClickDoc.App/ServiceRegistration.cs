using ClickDoc.App.Services;
using ClickDoc.App.ViewModels;
using ClickDoc.App.Views;
using Microsoft.Extensions.DependencyInjection;

namespace ClickDoc.App;

/// <summary>App 层服务的汇总注册。被 <see cref="App.OnStartup"/> 调用。</summary>
public static class ServiceRegistration
{
    /// <summary>
    /// 注册 App 层的 ViewModel / Window / 基础设施服务。
    /// 生命周期约定：ViewModel 与 Window 为 Transient，对话框等基础设施为 Singleton。
    /// </summary>
    public static IServiceCollection AddClickDocApp(this IServiceCollection services)
    {
        services.AddTransient<MainViewModel>();
        services.AddTransient<MainWindow>();
        services.AddSingleton<IDialogService, DialogService>();
        services.AddSingleton<SettingsStore>();
        services.AddSingleton<TrayIconService>();
        services.AddTransient<SettingsViewModel>();
        services.AddTransient<SettingsWindow>();
        return services;
    }
}
