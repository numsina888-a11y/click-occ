using System.Diagnostics;
using System.Globalization;
using ClickDoc.Core.Abstractions;
using ClickDoc.Core.Models;
using ClickDoc.Export.Video;
using Microsoft.Extensions.Logging;

namespace ClickDoc.Export.Exporters;

/// <summary>
/// GIF 导出（ffmpeg 两遍法）。
///
/// <para>
/// 直接一遍出 GIF 会用默认的 256 色通用调色板，截图里的界面渐变会脏得没法看。
/// 标准做法是两遍：先 <c>palettegen</c> 针对本片内容算最优调色板，
/// 再 <c>paletteuse</c> 按这张调色板量化。多花一遍编码，画质差距是数量级的。
/// </para>
///
/// <para>
/// <c>stats_mode=diff</c> 让调色板偏向"帧间变化的区域"——对操作指南来说，
/// 变化区域正是高亮框和被点的控件，也就是观众真正在看的地方。
/// </para>
///
/// <para>产物超过 10MB 时在 <see cref="ExportResult.Message"/> 里回带预警文案（PRD 要求）。</para>
/// </summary>
public sealed class GifExporter : IExporter
{
    /// <summary>体积预警阈值：10MB。</summary>
    public const long WarnSizeBytes = 10L * 1024 * 1024;

    private readonly ILogger<GifExporter> _logger;

    public GifExporter(ILogger<GifExporter> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public ExportFormat Format => ExportFormat.Gif;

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

        GifOptions gif = options.Gif;
        int fps = Math.Clamp(gif.Fps <= 0 ? 10 : gif.Fps, 1, 50);

        string outputPath = Path.GetFullPath(options.OutputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);

        string frameDir = Path.Combine(context.WorkDir, "gif-frames");
        string palettePath = Path.Combine(frameDir, "palette.png");

        progress?.Report(new ExportProgress(0, 3, "合成帧序列"));

        FrameSequence sequence = await Task.Run(
            () => FrameSequenceBuilder.Build(
                context,
                gif,

                // GIF 不做 Ken Burns：每一帧都不同会让调色板差分完全失效，体积直接翻数倍
                kenBurns: false,
                crossfadeFrames: gif.CrossfadeFrames,
                fps: fps,
                frameDirectory: frameDir,
                progress: null,
                ct: ct),
            ct).ConfigureAwait(false);

        if (sequence.Frames.Count == 0)
        {
            return ExportResult.Fail(ExportFormat.Gif, "没有可用于生成 GIF 的画面。");
        }

        string list = Quote(sequence.ConcatListPath);

        // ---------- 第一遍：生成调色板 ----------
        progress?.Report(new ExportProgress(1, 3, "计算调色板"));

        string pass1 =
            $"-hide_banner -loglevel error -y -f concat -safe 0 -i {list} " +
            $"-vf \"fps={fps.ToString(CultureInfo.InvariantCulture)},palettegen=stats_mode=diff\" " +
            $"{Quote(palettePath)}";

        await FFmpegLocator.RunAsync(ffmpeg, pass1, frameDir, null, ct).ConfigureAwait(false);

        // ---------- 第二遍：按调色板量化 ----------
        progress?.Report(new ExportProgress(2, 3, "编码 GIF"));

        int loop = gif.LoopCount <= 0 ? 0 : gif.LoopCount;

        string pass2 =
            $"-hide_banner -loglevel error -y -f concat -safe 0 -i {list} -i {Quote(palettePath)} " +
            $"-lavfi \"fps={fps.ToString(CultureInfo.InvariantCulture)}[x];" +
            "[x][1:v]paletteuse=dither=bayer:bayer_scale=3:diff_mode=rectangle\" " +
            $"-loop {loop.ToString(CultureInfo.InvariantCulture)} " +
            $"{Quote(outputPath)}";

        await FFmpegLocator.RunAsync(ffmpeg, pass2, frameDir, null, ct).ConfigureAwait(false);

        sw.Stop();

        if (!File.Exists(outputPath))
        {
            return ExportResult.Fail(ExportFormat.Gif, "ffmpeg 未产出 GIF 文件，请检查 ffmpeg 版本。");
        }

        long size = new FileInfo(outputPath).Length;

        ExportResult result = ExportResult.Ok(ExportFormat.Gif, outputPath, size, sw.ElapsedMilliseconds);

        if (size > WarnSizeBytes)
        {
            result.Message =
                $"GIF 体积 {FormatSize(size)}，超过 10MB，很多 IM / 论坛会拒收或自动压缩。" +
                "建议降低宽度、缩短每帧停留，或改用 MP4。";

            _logger.LogWarning("GIF 体积偏大：{Size} 字节 → {Path}", size, outputPath);
        }

        _logger.LogInformation(
            "GIF 导出完成：{Path}（{Size} 字节，{Frames} 帧 / {Seconds:0.0}s，{Ms} ms）",
            outputPath,
            size,
            sequence.Frames.Count,
            sequence.TotalSeconds,
            sw.ElapsedMilliseconds);

        progress?.Report(new ExportProgress(3, 3, "完成"));
        return result;
    }

    private static string Quote(string path) => "\"" + path + "\"";

    private static string FormatSize(long bytes)
    {
        double mb = bytes / 1024d / 1024d;
        return mb >= 1d
            ? mb.ToString("0.0", CultureInfo.InvariantCulture) + " MB"
            : (bytes / 1024d).ToString("0", CultureInfo.InvariantCulture) + " KB";
    }
}
