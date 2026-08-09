using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using ClickDoc.Core.Models;

namespace ClickDoc.App.Services;

/// <summary>
/// 设置存储：把 <see cref="AppSettings"/> 持久化为
/// %LOCALAPPDATA%\ClickDoc\settings.json。读取失败或文件缺失时回退到默认值，绝不抛异常。
/// 当前主要用于启动时决定 UI 主题与强调色；后续设置面板可直接复用。
/// </summary>
public sealed class SettingsStore
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ClickDoc", "settings.json");

    public AppSettings Settings { get; }

    public SettingsStore()
    {
        Settings = Load();
    }

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                string json = File.ReadAllText(FilePath);
                AppSettings? loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (loaded is not null)
                {
                    loaded.Normalize();
                    return loaded;
                }
            }
        }
        catch
        {
            // 解析失败 → 回退默认，不让启动崩溃。
        }

        AppSettings fallback = AppSettings.CreateDefault();
        fallback.Normalize();
        return fallback;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(Settings, JsonOptions));
        }
        catch
        {
            // 写入失败（权限/磁盘）时尽力而为，不阻断主流程。
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };
}
