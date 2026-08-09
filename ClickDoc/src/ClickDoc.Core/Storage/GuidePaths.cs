using System.Text;
using ClickDoc.Core.Models;

namespace ClickDoc.Core.Storage;

/// <summary>
/// 目录/文件名约定的唯一实现。任何地方都不得手写路径字符串拼接。
/// 硬要求：整目录可拷贝 —— guide.json 内只存正斜杠相对路径。
/// </summary>
public static class GuidePaths
{
    public const string GuideFileName = "guide.json";
    public const string LockFileName = ".clickdoc-lock";
    public const string AssetsFolder = "assets";
    public const string RawFolder = "raw";
    public const string RenderedFolder = "rendered";
    public const string ExportsFolder = "exports";
    public const string AppFolderName = "ClickDoc";

    private static readonly char[] InvalidTitleChars = { '\\', '/', ':', '*', '?', '"', '<', '>', '|' };

    private const int MaxTitleLength = 60;

    /// <summary>默认数据根目录：%USERPROFILE%\Documents\ClickDoc。</summary>
    public static string DefaultRootDirectory
        => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            AppFolderName);

    /// <summary>%APPDATA%\ClickDoc。</summary>
    public static string AppDataDirectory
        => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            AppFolderName);

    /// <summary>%LOCALAPPDATA%\ClickDoc。</summary>
    public static string LocalAppDataDirectory
        => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            AppFolderName);

    public static string SettingsFilePath => Path.Combine(AppDataDirectory, "settings.json");

    public static string LogDirectory => Path.Combine(LocalAppDataDirectory, "logs");

    /// <summary>导出临时帧目录：%TEMP%\ClickDoc\{guideId}\。导出结束必删。</summary>
    public static string TempWorkDirectory(Guid guideId)
        => Path.Combine(Path.GetTempPath(), AppFolderName, guideId.ToString("N"));

    /// <summary>清洗标题：移除非法字符与控制字符，截断 60 字符，剔除首尾空格与点号。</summary>
    public static string SanitizeTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return "未命名指南";
        }

        var sb = new StringBuilder(title.Length);
        foreach (char c in title)
        {
            if (char.IsControl(c))
            {
                continue;
            }

            if (Array.IndexOf(InvalidTitleChars, c) >= 0)
            {
                continue;
            }

            sb.Append(c);
        }

        string cleaned = sb.ToString().Trim();
        if (cleaned.Length > MaxTitleLength)
        {
            cleaned = cleaned[..MaxTitleLength];
        }

        cleaned = cleaned.TrimEnd(' ', '.', '\t');
        return string.IsNullOrWhiteSpace(cleaned) ? "未命名指南" : cleaned;
    }

    /// <summary>目录名 = {yyyyMMdd}-{清洗后标题}，重名追加 -2 / -3。</summary>
    public static string BuildDirectoryName(string title, DateTimeOffset createdAt)
        => $"{createdAt:yyyyMMdd}-{SanitizeTitle(title)}";

    /// <summary>在 root 下生成唯一目录（不创建）。</summary>
    public static string EnsureUniqueDirectory(string root, string title, DateTimeOffset createdAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        string baseName = BuildDirectoryName(title, createdAt);
        string candidate = Path.Combine(root, baseName);
        int suffix = 2;
        while (Directory.Exists(candidate))
        {
            candidate = Path.Combine(root, $"{baseName}-{suffix}");
            suffix++;
            if (suffix > 9999)
            {
                candidate = Path.Combine(root, $"{baseName}-{Guid.NewGuid():N}");
                break;
            }
        }

        return candidate;
    }

    public static string GuideFile(string guideDir) => Path.Combine(guideDir, GuideFileName);

    public static string LockFile(string guideDir) => Path.Combine(guideDir, LockFileName);

    public static string RawDirectory(string guideDir) => Path.Combine(guideDir, AssetsFolder, RawFolder);

    public static string RenderedDirectory(string guideDir) => Path.Combine(guideDir, AssetsFolder, RenderedFolder);

    public static string ExportsDirectory(string guideDir) => Path.Combine(guideDir, ExportsFolder);

    /// <summary>创建完整目录骨架。</summary>
    public static void EnsureSkeleton(string guideDir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(guideDir);
        Directory.CreateDirectory(guideDir);
        Directory.CreateDirectory(RawDirectory(guideDir));
        Directory.CreateDirectory(RenderedDirectory(guideDir));
        Directory.CreateDirectory(ExportsDirectory(guideDir));
    }

    /// <summary>raw 相对路径：assets/raw/001-full.png。suffix 例如 "full" / "pre"。</summary>
    public static string RawRelative(int index, string suffix)
        => $"{AssetsFolder}/{RawFolder}/{index:D3}-{SanitizeSuffix(suffix)}.png";

    /// <summary>rendered 相对路径：assets/rendered/001.png。</summary>
    public static string RenderedRelative(int index)
        => $"{AssetsFolder}/{RenderedFolder}/{index:D3}.png";

    private static string SanitizeSuffix(string suffix)
    {
        if (string.IsNullOrWhiteSpace(suffix))
        {
            return "full";
        }

        var sb = new StringBuilder(suffix.Length);
        foreach (char c in suffix)
        {
            if (char.IsLetterOrDigit(c) || c == '-' || c == '_')
            {
                sb.Append(char.ToLowerInvariant(c));
            }
        }

        return sb.Length == 0 ? "full" : sb.ToString();
    }

    /// <summary>相对路径 → 绝对路径。已是绝对路径则原样返回。</summary>
    public static string ToAbsolute(string guideDir, string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(guideDir);
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return string.Empty;
        }

        if (Path.IsPathRooted(relativePath))
        {
            return Path.GetFullPath(relativePath);
        }

        string normalized = relativePath.Replace('/', Path.DirectorySeparatorChar);
        return Path.GetFullPath(Path.Combine(guideDir, normalized));
    }

    /// <summary>绝对路径 → 正斜杠相对路径。不在 guideDir 下时返回原路径（会破坏可拷贝性，调用方应避免）。</summary>
    public static string ToRelative(string guideDir, string absolutePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(guideDir);
        if (string.IsNullOrWhiteSpace(absolutePath))
        {
            return string.Empty;
        }

        string full = Path.GetFullPath(absolutePath);
        string root = Path.GetFullPath(guideDir);
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            return full.Replace('\\', '/');
        }

        string rel = Path.GetRelativePath(root, full);
        return rel.Replace('\\', '/');
    }

    /// <summary>为长路径加 \\?\ 前缀（Windows）。已加或非 Windows 时原样返回。</summary>
    public static string ToLongPath(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return path;
        }

        if (!OperatingSystem.IsWindows())
        {
            return path;
        }

        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return path;
        }

        if (path.Length < 248)
        {
            return path;
        }

        return path.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + path[2..]
            : @"\\?\" + path;
    }

    /// <summary>导出产物默认文件名（清洗标题 + 扩展名）。</summary>
    public static string DefaultExportFileName(string title, ExportFormat format)
    {
        string ext = format switch
        {
            ExportFormat.Markdown => ".md",
            ExportFormat.Html => ".html",
            ExportFormat.Pdf => ".pdf",
            ExportFormat.Gif => ".gif",
            ExportFormat.Mp4 => ".mp4",
            ExportFormat.Docx => ".docx",
            _ => ".out",
        };
        return SanitizeTitle(title) + ext;
    }

    /// <summary>判断一个目录是否是合法的指南目录。</summary>
    public static bool IsGuideDirectory(string dir)
        => !string.IsNullOrWhiteSpace(dir) && File.Exists(GuideFile(dir));
}
