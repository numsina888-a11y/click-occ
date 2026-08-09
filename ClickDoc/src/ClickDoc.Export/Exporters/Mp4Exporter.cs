using System.Diagnostics;
using System.Globalization;
using ClickDoc.Core.Abstractions;
using ClickDoc.Core.Models;
using ClickDoc.Export.Video;
using Microsoft.Extensions.Logging;

namespace ClickDoc.Export.Exporters;

/// <summary>
/// MP4 导出（ffmpeg 一遍法，libx264 + yuv420p + faststart）。
///
/// <para>
/// 与 GIF 不同，MP4 用 H.264 硬件友好编码，体积与兼容性都更好，是"操作演示视频"的首选产物。
/// 帧序列复用 <see cref="FrameSequenceBuilder"/>（与 GIF 共用 concat demuxer + Ken Burns + 交叉淡入），
/// 只是最后的编码参数换成 libx264：<c>-pix_fmt yuv420p</c> 保证 QuickTime / 浏览器可播，
/// <c>-movflags +faststart</c> 把索引前置，便于网络流式播放。
/// </para>
/// </summary>
public sealed class Mp4Exporter : IExporter
{
    private readonly ILogger<Mp4Exporter> _logger;

    public Mp4Exporter(ILogger<Mp4Exporter> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public ExportFormat Format => ExportFormat.Mp4;

    /// <inheritdoc />
    public async Task<ExportResult> ExportAsync(
        IExportContext context,
        ExportOptions options,
        IProgress<ExportProgress>? progress,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.OutputPath);

        var sw = Stopwatch.StartNew();

        // 缺 ffmpeg 时抛 FFmpegNotFoundException，由 ExportService 转成失败结果，UI 负责引导
        string ffmpeg = FFmpegLocator.Require(options.FFMpegPath);
        FFmpegLocator.ApplyToFFMpegCore(ffmpeg);

        Mp4Options mp4 = options.Mp4;
        int fps = Math.Clamp(mp4.Fps <= 0 ? 30 : mp4.Fps, 1, 120);
        int crf = Math.Clamp(mp4.Crf, 0, 51);

        string outputPath = Path.GetFullPath(options.OutputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);

        string frameDir = Path.Combine(context.WorkDir, "mp4-frames");

        progress?.Report(new ExportProgress(0, 3, "合成帧序列"));

        FrameSequence sequence = await Task.Run(
            () => FrameSequenceBuilder.Build(
                context,
                mp4,
                kenBurns: mp4.KenBurns,
                crossfadeFrames: mp4.CrossfadeFrames,
                fps: fps,
                frameDirectory: frameDir,
                progress: null,
                ct: ct),
            ct).ConfigureAwait(false);

        if (sequence.Frames.Count == 0)
        {
            return ExportResult.Fail(ExportFormat.Mp4, "没有可用于生成 MP4 的画面。");
        }

        string list = Quote(sequence.ConcatListPath);

        // ---------- 编码 MP4 ----------
        progress?.Report(new ExportProgress(1, 3, "编码视频"));

        string pass =
            $"-hide_banner -loglevel error -y -f concat -safe 0 -i {list} " +
            $"-vf \"fps={fps.ToString(CultureInfo.InvariantCulture)},format=yuv420p\" " +
            $"-c:v libx264 -crf {crf.ToString(CultureInfo.InvariantCulture)} " +
            $"-pix_fmt yuv420p -r {fps.ToString(CultureInfo.InvariantCulture)} " +
            $"-movflags +faststart " +
            $"{Quote(outputPath)}";

        await FFmpegLocator.RunAsync(ffmpeg, pass, frameDir, null, ct).ConfigureAwait(false);

        sw.Stop();

        if (!File.Exists(outputPath))
        {
            return ExportResult.Fail(ExportFormat.Mp4, "ffmpeg 未产出 MP4 文件，请检查 ffmpeg 版本是否支持 libx264。");
        }

        long size = new FileInfo(outputPath).Length;

        ExportResult result = ExportResult.Ok(ExportFormat.Mp4, outputPath, size, sw.ElapsedMilliseconds);

        _logger.LogInformation(
            "MP4 导出完成：{Path}（{Size} 字节，{Frames} 帧 / {Seconds:0.0}s，{Ms} ms）",
            outputPath,
            size,
            sequence.Frames.Count,
            sequence.TotalSeconds,
            sw.ElapsedMilliseconds);

        progress?.Report(new ExportProgress(3, 3, "完成"));
        return result;
    }

    private static string Quote(string path) => "\"" + path + "\"";
}
