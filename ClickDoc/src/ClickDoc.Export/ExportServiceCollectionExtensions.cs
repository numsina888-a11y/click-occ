using ClickDoc.Core.Abstractions;
using ClickDoc.Core.Models;
using ClickDoc.Export.Exporters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace ClickDoc.Export;

/// <summary>导出层的唯一注册入口。依赖 <c>AddClickDocCore()</c> 与 <c>AddClickDocRendering()</c> 已就绪。</summary>
public static class ExportServiceCollectionExtensions
{
    /// <summary>
    /// 注册全部导出能力。每种格式 = 一个 <see cref="IExporter"/> 实现，
    /// <see cref="ExportService"/> 通过 <see cref="IEnumerable{IExporter}"/> 自动收集并派发。
    /// </summary>
    public static IServiceCollection AddClickDocExport(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        // 全部注册为 IExporter，ExportService 的 IEnumerable<IExporter> 才能收集到
        services.AddSingleton<IExporter, MarkdownExporter>();
        services.AddSingleton<IExporter, HtmlExporter>();
        services.AddSingleton<IExporter, PdfExporter>();
        services.AddSingleton<IExporter, GifExporter>();
        services.AddSingleton<IExporter, Mp4Exporter>();

        // 图片批量导出：PNG 原样复制，JPEG 重编码。一个实现挂两个格式
        services.AddSingleton<IExporter>(sp =>
            new ImageExporter(ExportFormat.Png, sp.GetRequiredService<ILogger<ImageExporter>>()));
        services.AddSingleton<IExporter>(sp =>
            new ImageExporter(ExportFormat.Jpeg, sp.GetRequiredService<ILogger<ImageExporter>>()));

        services.TryAddSingleton<ExportService>();
        services.TryAddSingleton<IExportService>(sp => sp.GetRequiredService<ExportService>());

        return services;
    }
}
