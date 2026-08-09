using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using ClickDoc.Core.Models;

namespace ClickDoc.Core.Serialization;

/// <summary>guide.json / settings.json 结构错误。Core 层唯一自定义异常。</summary>
public sealed class GuideSchemaException : Exception
{
    public GuideSchemaException(string message)
        : base(message)
    {
    }

    public GuideSchemaException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>RectI ⇄ [x, y, w, h]，让 guide.json 紧凑且可人读。</summary>
public sealed class RectIJsonConverter : JsonConverter<RectI>
{
    public override RectI Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return RectI.Empty;
        }

        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException("RectI 必须序列化为 [x, y, w, h] 数组。");
        }

        Span<int> v = stackalloc int[4];
        int i = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (i < 4)
            {
                v[i] = reader.TokenType == JsonTokenType.Number
                    ? (reader.TryGetInt32(out int n) ? n : (int)Math.Round(reader.GetDouble()))
                    : 0;
            }

            i++;
        }

        if (i < 4)
        {
            throw new JsonException($"RectI 需要 4 个元素，实际 {i} 个。");
        }

        return new RectI(v[0], v[1], v[2], v[3]);
    }

    public override void Write(Utf8JsonWriter writer, RectI value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        writer.WriteNumberValue(value.X);
        writer.WriteNumberValue(value.Y);
        writer.WriteNumberValue(value.Width);
        writer.WriteNumberValue(value.Height);
        writer.WriteEndArray();
    }
}

/// <summary>PointI ⇄ [x, y]。</summary>
public sealed class PointIJsonConverter : JsonConverter<PointI>
{
    public override PointI Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return PointI.Empty;
        }

        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException("PointI 必须序列化为 [x, y] 数组。");
        }

        Span<int> v = stackalloc int[2];
        int i = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (i < 2)
            {
                v[i] = reader.TokenType == JsonTokenType.Number
                    ? (reader.TryGetInt32(out int n) ? n : (int)Math.Round(reader.GetDouble()))
                    : 0;
            }

            i++;
        }

        if (i < 2)
        {
            throw new JsonException($"PointI 需要 2 个元素，实际 {i} 个。");
        }

        return new PointI(v[0], v[1]);
    }

    public override void Write(Utf8JsonWriter writer, PointI value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        writer.WriteNumberValue(value.X);
        writer.WriteNumberValue(value.Y);
        writer.WriteEndArray();
    }
}

/// <summary>
/// 全解决方案唯一的 JSON 配置来源。任何地方都不得自行 new JsonSerializerOptions。
/// </summary>
public static class GuideJson
{
    public const int CurrentSchemaVersion = 1;

    public static JsonSerializerOptions Options { get; } = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var o = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DictionaryKeyPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            PropertyNameCaseInsensitive = true,
            NumberHandling = JsonNumberHandling.AllowReadingFromString,
        };
        o.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: true));
        o.Converters.Add(new RectIJsonConverter());
        o.Converters.Add(new PointIJsonConverter());
        return o;
    }

    public static string Serialize(Guide guide)
    {
        ArgumentNullException.ThrowIfNull(guide);
        guide.SchemaVersion = CurrentSchemaVersion;
        return JsonSerializer.Serialize(guide, Options);
    }

    public static Guide Deserialize(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new GuideSchemaException("guide.json 为空。");
        }

        Guide? guide;
        try
        {
            guide = JsonSerializer.Deserialize<Guide>(json, Options);
        }
        catch (JsonException ex)
        {
            throw new GuideSchemaException($"guide.json 解析失败：{ex.Message}", ex);
        }

        if (guide is null)
        {
            throw new GuideSchemaException("guide.json 反序列化结果为 null。");
        }

        NormalizeAfterLoad(guide);
        return guide;
    }

    /// <summary>补齐历史文件缺失的字段，保证内存模型永远自洽。</summary>
    public static void NormalizeAfterLoad(Guide guide)
    {
        ArgumentNullException.ThrowIfNull(guide);

        if (guide.SchemaVersion <= 0)
        {
            guide.SchemaVersion = CurrentSchemaVersion;
        }

        if (guide.SchemaVersion > CurrentSchemaVersion)
        {
            throw new GuideSchemaException(
                $"guide.json 的 schemaVersion={guide.SchemaVersion} 高于本程序支持的 {CurrentSchemaVersion}，请升级 ClickDoc。");
        }

        guide.Context ??= new GuideContext();
        guide.Theme ??= new GuideTheme();
        guide.Steps ??= new List<Step>();
        guide.Tags ??= new List<string>();

        if (guide.Id == Guid.Empty)
        {
            guide.Id = Guid.NewGuid();
        }

        foreach (var step in guide.Steps)
        {
            if (step.Id == Guid.Empty)
            {
                step.Id = Guid.NewGuid();
            }

            step.Annotations ??= new List<Annotation>();
            step.Redactions ??= new List<Redaction>();
            step.Risks ??= new List<RiskHint>();
            step.GeneratedText ??= string.Empty;

            foreach (var a in step.Annotations)
            {
                if (a.Id == Guid.Empty)
                {
                    a.Id = Guid.NewGuid();
                }
            }

            foreach (var r in step.Redactions)
            {
                if (r.Id == Guid.Empty)
                {
                    r.Id = Guid.NewGuid();
                }

                if (r.Intensity < 10)
                {
                    r.Intensity = 10;
                }
            }

            if (step.Target is not null)
            {
                step.Target.AncestorNames ??= new List<string>();
            }

            if (step.Screenshot is not null && step.Screenshot.DpiScale <= 0d)
            {
                step.Screenshot.DpiScale = 1.0d;
            }
        }

        guide.Reindex();
    }

    /// <summary>原子写：tmp → Flush → File.Replace，防断电产生半个文件。</summary>
    public static async Task SaveAtomicAsync(string targetPath, Guide guide, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        ArgumentNullException.ThrowIfNull(guide);

        string dir = Path.GetDirectoryName(targetPath)
            ?? throw new ArgumentException("targetPath 必须包含目录。", nameof(targetPath));
        Directory.CreateDirectory(dir);

        string tmp = targetPath + ".tmp";
        string json = Serialize(guide);

        await using (var fs = new FileStream(
            tmp, FileMode.Create, FileAccess.Write, FileShare.None, 8192, FileOptions.WriteThrough))
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(json);
            await fs.WriteAsync(bytes, ct).ConfigureAwait(false);
            await fs.FlushAsync(ct).ConfigureAwait(false);
            fs.Flush(flushToDisk: true);
        }

        if (File.Exists(targetPath))
        {
            File.Replace(tmp, targetPath, destinationBackupFileName: null, ignoreMetadataErrors: true);
        }
        else
        {
            File.Move(tmp, targetPath);
        }
    }

    public static async Task<Guide> LoadAsync(string path, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"未找到 guide.json：{path}", path);
        }

        string json = await File.ReadAllTextAsync(path, System.Text.Encoding.UTF8, ct).ConfigureAwait(false);
        return Deserialize(json);
    }

    /// <summary>通用对象序列化（settings.json 复用同一套约定）。</summary>
    public static string SerializeObject<T>(T value) => JsonSerializer.Serialize(value, Options);

    public static T? DeserializeObject<T>(string json) => JsonSerializer.Deserialize<T>(json, Options);
}
