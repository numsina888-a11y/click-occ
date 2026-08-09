using ClickDoc.Core.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ClickDoc.Rendering;

/// <summary>渲染层的唯一注册入口。依赖 <c>AddClickDocCore()</c> 已提供 <see cref="IGuideRepository"/>。</summary>
public static class RenderingServiceCollectionExtensions
{
    public static IServiceCollection AddClickDocRendering(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        // 默认主题，供不走导出选项的场景（编辑器画布预览）直接取用
        services.TryAddSingleton(_ => RenderTheme.Default);

        // 渲染器无状态（AssetResolver 在构造时定死走仓储），单例即可
        services.TryAddSingleton<AnnotationRenderer>();
        services.TryAddSingleton<IAnnotationRenderer>(sp => sp.GetRequiredService<AnnotationRenderer>());

        return services;
    }
}
