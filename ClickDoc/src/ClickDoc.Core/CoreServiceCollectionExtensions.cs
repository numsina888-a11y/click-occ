using ClickDoc.Core.Abstractions;
using ClickDoc.Core.Diagnostics;
using ClickDoc.Core.Pipeline;
using ClickDoc.Core.Storage;
using ClickDoc.Core.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ClickDoc.Core;

/// <summary>每层只暴露一个 Add{Layer}()，App 层不 new 任何服务。</summary>
public static class CoreServiceCollectionExtensions
{
    public static IServiceCollection AddClickDocCore(
        this IServiceCollection services, string? dataRootDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<ISessionMetrics, SessionMetrics>();
        services.TryAddSingleton<IDescriptionGenerator, DescriptionGenerator>();

        // 降噪状态机是有状态的，每次录制会话取一个新实例
        services.TryAddTransient<IEventNoiseFilter, EventNoiseFilter>();

        services.TryAddSingleton<FileSystemGuideRepository>(_ =>
            new FileSystemGuideRepository(
                string.IsNullOrWhiteSpace(dataRootDirectory)
                    ? GuidePaths.DefaultRootDirectory
                    : dataRootDirectory));
        services.TryAddSingleton<IGuideRepository>(sp => sp.GetRequiredService<FileSystemGuideRepository>());

        return services;
    }
}
