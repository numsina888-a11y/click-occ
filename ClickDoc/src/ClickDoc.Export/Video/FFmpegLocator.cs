using System.Diagnostics;
using System.Text;
using FFMpegCore;

namespace ClickDoc.Export.Video;

/// <summary>
/// 找不到可用的 ffmpeg。UI 捕获后应引导用户「去设置里指定 ffmpeg 路径」或「下载 ffmpeg」。
/// </summary>
public sealed class FFmpegNotFoundException : Exception
{
    public FFmpegNotFoundException(IReadOnlyList<string> probedLocations)
        : base("未找到 ffmpeg。GIF / MP4 导出需要本机已安装 ffmpeg。\n" +
               "请在「设置 → 导出 → ffmpeg 路径」中指定 ffmpeg.exe，或把它加入系统 PATH 后重试。")
    {
        ProbedLocations = probedLocations ?? Array.Empty<string>();
    }

    /// <summary>已经探测过的位置，诊断页会原样列出。</summary>
    public IReadOnlyList<string> ProbedLocations { get; }
}

/// <summary>ffmpeg 进程返回非 0。<see cref="StdErrTail"/> 是排障关键。</summary>
public sealed class FFmpegExecutionException : Exception
{
    public FFmpegExecutionException(int exitCode, string arguments, string stdErrTail)
        : base($"ffmpeg 执行失败（退出码 {exitCode}）。\n{stdErrTail}")
    {
        ExitCode = exitCode;
        Arguments = arguments;
        StdErrTail = stdErrTail;
    }

    public int ExitCode { get; }

    public string Arguments { get; }

    public string StdErrTail { get; }
}

/// <summary>
/// ffmpeg 定位器与执行器。
///
/// <para>
/// <b>本软件不打包 ffmpeg 二进制</b>（体积 + 授权双重考虑），运行期按以下顺序探测：
/// </para>
/// <list type="number">
///   <item>设置项 <c>AppSettings.ExportDefaults.FFMpegPath</c></item>
///   <item>应用自身目录下的 <c>ffmpeg\ffmpeg.exe</c>（绿色版放这里即可）</item>
///   <item>系统 <c>PATH</c></item>
///   <item>winget / chocolatey / scoop / 常见手动安装目录</item>
/// </list>
///
/// <para>
/// <b>关于为什么直接起进程而不走 FFMpegCore 的流式 API：</b>
/// GIF 必须用 <c>palettegen</c> / <c>paletteuse</c> 两遍法，MP4 需要精确控制
/// <c>concat</c> demuxer + 滤镜链顺序。这类参数一旦被封装层重排就会静默产出错误结果，
/// 所以命令行字符串在这里是**完全显式**的。FFMpegCore 仍用于统一配置二进制目录
/// （<see cref="ApplyToFFMpegCore"/>），供后续可能的探测/转码功能复用。
/// </para>
/// </summary>
public static class FFmpegLocator
{
    private const string ExeName = "ffmpeg.exe";

    /// <summary>校验用超时（ffmpeg -version 正常在 200ms 内返回）。</summary>
    private static readonly TimeSpan ValidateTimeout = TimeSpan.FromSeconds(6);

    private static readonly object CacheGate = new();
    private static string? _cachedPath;
    private static string? _cachedFor;

    /// <summary>
    /// 定位 ffmpeg。找不到返回 null（不抛异常，供诊断页/设置页做"可用性"展示）。
    /// </summary>
    public static string? Locate(string? configuredPath)
    {
        string key = configuredPath ?? string.Empty;

        lock (CacheGate)
        {
            if (_cachedPath is not null &&
                string.Equals(_cachedFor, key, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(_cachedPath))
            {
                return _cachedPath;
            }
        }

        foreach (string candidate in EnumerateCandidates(configuredPath))
        {
            if (!IsExecutable(candidate))
            {
                continue;
            }

            lock (CacheGate)
            {
                _cachedPath = candidate;
                _cachedFor = key;
            }

            return candidate;
        }

        return null;
    }

    /// <summary>定位并返回，找不到直接抛 <see cref="FFmpegNotFoundException"/>。</summary>
    public static string Require(string? configuredPath)
    {
        string? path = Locate(configuredPath);
        if (path is not null)
        {
            return path;
        }

        throw new FFmpegNotFoundException(DescribeProbedLocations(configuredPath));
    }

    /// <summary>跑一次 <c>ffmpeg -version</c> 做真实校验。设置页"测试"按钮用。</summary>
    public static bool Validate(string? path, out string? versionLine)
    {
        versionLine = null;

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return false;
        }

        try
        {
            var psi = new ProcessStartInfo(path, "-version")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
            };

            using Process? process = Process.Start(psi);
            if (process is null)
            {
                return false;
            }

            string output = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit((int)ValidateTimeout.TotalMilliseconds))
            {
                TryKill(process);
                return false;
            }

            if (process.ExitCode != 0)
            {
                return false;
            }

            using var reader = new StringReader(output);
            versionLine = reader.ReadLine()?.Trim();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>把二进制目录同步给 FFMpegCore，让库内其它能力也能直接用。</summary>
    public static void ApplyToFFMpegCore(string ffmpegPath)
    {
        if (string.IsNullOrWhiteSpace(ffmpegPath))
        {
            return;
        }

        string? dir = Path.GetDirectoryName(ffmpegPath);
        if (string.IsNullOrEmpty(dir))
        {
            return;
        }

        GlobalFFOptions.Configure(new FFOptions
        {
            BinaryFolder = dir,
            TemporaryFilesFolder = Path.GetTempPath(),
        });
    }

    /// <summary>清空定位缓存（用户在设置里改了路径时调用）。</summary>
    public static void InvalidateCache()
    {
        lock (CacheGate)
        {
            _cachedPath = null;
            _cachedFor = null;
        }
    }

    /// <summary>诊断页展示用：本次会探测哪些位置。</summary>
    public static IReadOnlyList<string> DescribeProbedLocations(string? configuredPath)
        => new List<string>(EnumerateCandidates(configuredPath));

    // ============================================================
    //  执行
    // ============================================================

    /// <summary>
    /// 同步执行一次 ffmpeg。非 0 退出码抛 <see cref="FFmpegExecutionException"/>。
    /// </summary>
    /// <param name="onStdErrLine">ffmpeg 的进度全在 stderr，逐行回调给调用方解析。</param>
    public static async Task RunAsync(
        string ffmpegPath,
        string arguments,
        string workingDirectory,
        Action<string>? onStdErrLine,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ffmpegPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(arguments);

        var psi = new ProcessStartInfo(ffmpegPath, arguments)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardErrorEncoding = Encoding.UTF8,
            StandardOutputEncoding = Encoding.UTF8,
            WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory)
                ? Path.GetTempPath()
                : workingDirectory,
        };

        using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };

        // 只留最后 40 行，够定位问题又不至于把日志撑爆
        var tail = new Queue<string>(48);

        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null)
            {
                return;
            }

            lock (tail)
            {
                tail.Enqueue(e.Data);
                while (tail.Count > 40)
                {
                    tail.Dequeue();
                }
            }

            onStdErrLine?.Invoke(e.Data);
        };

        if (!process.Start())
        {
            throw new FFmpegExecutionException(-1, arguments, "无法启动 ffmpeg 进程。");
        }

        process.BeginErrorReadLine();
        process.BeginOutputReadLine();

        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }

        if (process.ExitCode != 0)
        {
            string tailText;
            lock (tail)
            {
                tailText = string.Join(Environment.NewLine, tail);
            }

            throw new FFmpegExecutionException(process.ExitCode, arguments, tailText);
        }
    }

    // ============================================================
    //  探测
    // ============================================================

    private static IEnumerable<string> EnumerateCandidates(string? configuredPath)
    {
        // 1) 显式配置
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            string configured = configuredPath.Trim().Trim('"');

            // 允许用户填目录而不是 exe
            if (Directory.Exists(configured))
            {
                yield return Path.Combine(configured, ExeName);
                yield return Path.Combine(configured, "bin", ExeName);
            }
            else
            {
                yield return configured;
            }
        }

        // 2) 应用自身目录（绿色版直接丢进来即可）
        string appDir = AppContext.BaseDirectory;
        yield return Path.Combine(appDir, ExeName);
        yield return Path.Combine(appDir, "ffmpeg", ExeName);
        yield return Path.Combine(appDir, "ffmpeg", "bin", ExeName);
        yield return Path.Combine(appDir, "tools", "ffmpeg", ExeName);

        // 3) PATH
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = dir.Trim().Trim('"');
                if (trimmed.Length == 0)
                {
                    continue;
                }

                string candidate;
                try
                {
                    candidate = Path.Combine(trimmed, ExeName);
                }
                catch (ArgumentException)
                {
                    // PATH 里有非法字符的条目，跳过
                    continue;
                }

                yield return candidate;
            }
        }

        // 4) 常见安装位置
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string systemDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";

        // winget（软链接目录）
        yield return Path.Combine(localAppData, "Microsoft", "WinGet", "Links", ExeName);

        // scoop
        yield return Path.Combine(userProfile, "scoop", "shims", ExeName);
        yield return Path.Combine(userProfile, "scoop", "apps", "ffmpeg", "current", "bin", ExeName);

        // chocolatey
        yield return Path.Combine(systemDrive, "ProgramData", "chocolatey", "bin", ExeName);

        // 手动解压的常见位置
        yield return Path.Combine(systemDrive, "ffmpeg", "bin", ExeName);
        yield return Path.Combine(systemDrive, "ffmpeg", ExeName);
        yield return Path.Combine(programFiles, "ffmpeg", "bin", ExeName);
        yield return Path.Combine(userProfile, "Downloads", "ffmpeg", "bin", ExeName);
    }

    private static bool IsExecutable(string path)
    {
        try
        {
            return !string.IsNullOrWhiteSpace(path) && File.Exists(path);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception)
        {
            // 进程可能刚好自己退了，忽略
        }
    }
}
