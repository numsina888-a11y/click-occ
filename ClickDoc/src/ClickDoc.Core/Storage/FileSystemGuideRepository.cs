using System.Collections.Concurrent;
using System.Globalization;
using ClickDoc.Core.Abstractions;
using ClickDoc.Core.Models;
using ClickDoc.Core.Serialization;

namespace ClickDoc.Core.Storage;

/// <summary>
/// 文件系统仓储。一个指南 = 一个目录，人类可读、可备份、可 Git、可整目录拷走。
/// </summary>
public sealed class FileSystemGuideRepository : IGuideRepository
{
    private readonly ConcurrentDictionary<Guid, string> _directories = new();
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private string _rootDirectory;

    public FileSystemGuideRepository()
        : this(GuidePaths.DefaultRootDirectory)
    {
    }

    public FileSystemGuideRepository(string rootDirectory)
    {
        _rootDirectory = string.IsNullOrWhiteSpace(rootDirectory)
            ? GuidePaths.DefaultRootDirectory
            : rootDirectory;
    }

    /// <summary>数据根目录。设置里修改数据目录后由 App 层调用 setter。</summary>
    public string RootDirectory
    {
        get => _rootDirectory;
        set => _rootDirectory = string.IsNullOrWhiteSpace(value) ? GuidePaths.DefaultRootDirectory : value;
    }

    public async Task<Guide> CreateAsync(string title, GuideContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        var now = DateTimeOffset.Now;
        Directory.CreateDirectory(_rootDirectory);
        string dir = GuidePaths.EnsureUniqueDirectory(_rootDirectory, title, now);
        GuidePaths.EnsureSkeleton(dir);

        var guide = new Guide
        {
            SchemaVersion = GuideJson.CurrentSchemaVersion,
            Id = Guid.NewGuid(),
            Title = GuidePaths.SanitizeTitle(title),
            CreatedAt = now,
            UpdatedAt = now,
            RecordingMode = RecordingMode.Snapshot,
            Context = context,
        };

        _directories[guide.Id] = dir;
        WriteLock(guide);
        await SaveAsync(guide, ct).ConfigureAwait(false);
        return guide;
    }

    public async Task<Guide> LoadAsync(string guideDir, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(guideDir);
        string file = GuidePaths.GuideFile(guideDir);
        var guide = await GuideJson.LoadAsync(file, ct).ConfigureAwait(false);
        _directories[guide.Id] = Path.GetFullPath(guideDir);
        return guide;
    }

    public async Task SaveAsync(Guide guide, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(guide);
        string dir = GetGuideDirectory(guide);
        GuidePaths.EnsureSkeleton(dir);
        guide.Reindex();
        guide.Touch();

        await _saveGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await GuideJson.SaveAtomicAsync(GuidePaths.GuideFile(dir), guide, ct).ConfigureAwait(false);
        }
        finally
        {
            _saveGate.Release();
        }
    }

    public async Task<IReadOnlyList<GuideSummary>> ListAsync(string? keyword, DateTimeOffset? since = null, CancellationToken ct = default)
    {
        var result = new List<GuideSummary>();
        if (!Directory.Exists(_rootDirectory))
        {
            return result;
        }

        foreach (string dir in Directory.EnumerateDirectories(_rootDirectory))
        {
            ct.ThrowIfCancellationRequested();
            if (!GuidePaths.IsGuideDirectory(dir))
            {
                continue;
            }

            Guide guide;
            try
            {
                guide = await GuideJson.LoadAsync(GuidePaths.GuideFile(dir), ct).ConfigureAwait(false);
            }
            catch (GuideSchemaException)
            {
                continue;
            }
            catch (IOException)
            {
                continue;
            }

            _directories[guide.Id] = Path.GetFullPath(dir);

            if (!MatchesKeyword(guide, keyword))
            {
                continue;
            }

            // 时间筛选（历史记录默认最近7天）：UpdatedAt 早于 since 的直接跳过
            if (since is not null && guide.UpdatedAt < since.Value)
            {
                continue;
            }

            string? cover = null;
            var coverStep = guide.CoverStep();
            if (coverStep?.Screenshot is not null)
            {
                string rel = string.IsNullOrWhiteSpace(coverStep.Screenshot.Rendered)
                    ? coverStep.Screenshot.Raw
                    : coverStep.Screenshot.Rendered!;
                string abs = GuidePaths.ToAbsolute(dir, rel);
                cover = File.Exists(abs) ? abs : null;
            }

            result.Add(guide.ToSummary(Path.GetFullPath(dir), cover, File.Exists(GuidePaths.LockFile(dir))));
        }

        result.Sort(static (a, b) =>
        {
            if (a.Pinned != b.Pinned)
            {
                return a.Pinned ? -1 : 1;
            }

            return b.UpdatedAt.CompareTo(a.UpdatedAt);
        });
        return result;
    }

    /// <summary>标题 + 步骤文本（EffectiveText）+ 标签的全文搜索。</summary>
    private static bool MatchesKeyword(Guide guide, string? keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword))
        {
            return true;
        }

        string k = keyword.Trim();
        if (guide.Title.Contains(k, StringComparison.OrdinalIgnoreCase)
            || guide.Description.Contains(k, StringComparison.OrdinalIgnoreCase)
            || guide.Context.PrimaryApp.Contains(k, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (string tag in guide.Tags)
        {
            if (tag.Contains(k, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        foreach (var step in guide.Steps)
        {
            if (step.EffectiveText().Contains(k, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (!string.IsNullOrEmpty(step.Note)
                && step.Note!.Contains(k, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public Task DeleteAsync(string guideDir, bool toRecycleBin, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(guideDir);
        if (!Directory.Exists(guideDir))
        {
            return Task.CompletedTask;
        }

        // Core 不引用 Windows Shell API，因此"回收站"在这里降级为移动到 .trash 子目录，
        // 由 App 层（有 Shell 能力）在需要时覆写。这样 Core 保持零 Windows 依赖且可单测。
        if (toRecycleBin)
        {
            string trashRoot = Path.Combine(_rootDirectory, ".trash");
            Directory.CreateDirectory(trashRoot);
            string name = Path.GetFileName(guideDir.TrimEnd(Path.DirectorySeparatorChar));
            string target = Path.Combine(
                trashRoot,
                $"{name}-{DateTimeOffset.Now:yyyyMMddHHmmss}");
            Directory.Move(guideDir, target);
        }
        else
        {
            Directory.Delete(guideDir, recursive: true);
        }

        foreach (var kv in _directories)
        {
            if (string.Equals(kv.Value, Path.GetFullPath(guideDir), StringComparison.OrdinalIgnoreCase))
            {
                _directories.TryRemove(kv.Key, out _);
            }
        }

        return Task.CompletedTask;
    }

    public string GetGuideDirectory(Guide guide)
    {
        ArgumentNullException.ThrowIfNull(guide);
        if (_directories.TryGetValue(guide.Id, out string? dir) && !string.IsNullOrEmpty(dir))
        {
            return dir;
        }

        // 未登记（例如手工构造的 Guide）：按约定推导一个目录并登记。
        string derived = GuidePaths.EnsureUniqueDirectory(_rootDirectory, guide.Title, guide.CreatedAt);
        _directories[guide.Id] = derived;
        return derived;
    }

    public void RegisterDirectory(Guide guide, string directory)
    {
        ArgumentNullException.ThrowIfNull(guide);
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directories[guide.Id] = Path.GetFullPath(directory);
    }

    public string ResolveAsset(Guide guide, string relativePath)
        => GuidePaths.ToAbsolute(GetGuideDirectory(guide), relativePath);

    public async Task<string> SaveRawFrameAsync(
        Guide guide, int index, string suffix, byte[] png, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(guide);
        ArgumentNullException.ThrowIfNull(png);
        if (png.Length == 0)
        {
            throw new ArgumentException("PNG 数据为空。", nameof(png));
        }

        string dir = GetGuideDirectory(guide);
        Directory.CreateDirectory(GuidePaths.RawDirectory(dir));
        string rel = GuidePaths.RawRelative(index, suffix);
        string abs = GuidePaths.ToAbsolute(dir, rel);
        await File.WriteAllBytesAsync(abs, png, ct).ConfigureAwait(false);
        return rel;
    }

    public async Task<string> SaveRenderedAsync(Guide guide, int index, byte[] png, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(guide);
        ArgumentNullException.ThrowIfNull(png);

        string dir = GetGuideDirectory(guide);
        Directory.CreateDirectory(GuidePaths.RenderedDirectory(dir));
        string rel = GuidePaths.RenderedRelative(index);
        string abs = GuidePaths.ToAbsolute(dir, rel);
        await File.WriteAllBytesAsync(abs, png, ct).ConfigureAwait(false);
        return rel;
    }

    public Task<IReadOnlyList<string>> FindUnfinishedAsync(CancellationToken ct)
    {
        var result = new List<string>();
        if (!Directory.Exists(_rootDirectory))
        {
            return Task.FromResult<IReadOnlyList<string>>(result);
        }

        foreach (string dir in Directory.EnumerateDirectories(_rootDirectory))
        {
            ct.ThrowIfCancellationRequested();
            if (File.Exists(GuidePaths.LockFile(dir)) && GuidePaths.IsGuideDirectory(dir))
            {
                result.Add(Path.GetFullPath(dir));
            }
        }

        return Task.FromResult<IReadOnlyList<string>>(result);
    }

    public void WriteLock(Guide guide)
    {
        ArgumentNullException.ThrowIfNull(guide);
        string dir = GetGuideDirectory(guide);
        Directory.CreateDirectory(dir);
        string content = string.Join(
            Environment.NewLine,
            $"pid={Environment.ProcessId}",
            $"startedAt={DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture)}",
            $"guideId={guide.Id}");
        try
        {
            File.WriteAllText(GuidePaths.LockFile(dir), content);
        }
        catch (IOException)
        {
            // 锁文件只用于崩溃恢复提示，写失败不应阻断录制。
        }
    }

    public void ClearLock(Guide guide)
    {
        ArgumentNullException.ThrowIfNull(guide);
        string path = GuidePaths.LockFile(GetGuideDirectory(guide));
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // 同上，静默忽略。
        }
    }

    public async Task<string> RenameAsync(Guide guide, string newTitle, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(guide);
        string cleaned = GuidePaths.SanitizeTitle(newTitle);
        string oldDir = GetGuideDirectory(guide);
        guide.Title = cleaned;

        string parent = Path.GetDirectoryName(oldDir) ?? _rootDirectory;
        string newDir = GuidePaths.EnsureUniqueDirectory(parent, cleaned, guide.CreatedAt);

        if (!string.Equals(oldDir, newDir, StringComparison.OrdinalIgnoreCase) && Directory.Exists(oldDir))
        {
            Directory.Move(oldDir, newDir);
        }

        _directories[guide.Id] = newDir;
        await SaveAsync(guide, ct).ConfigureAwait(false);
        return newDir;
    }
}
