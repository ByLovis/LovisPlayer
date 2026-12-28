using System.Text.Json.Serialization;

namespace LovisPlayer.Core;

// This is part of the protected profile. Never include credentials in a record's generated ToString().
public sealed class SubtitleTranslationOptions
{
    public const string OpenAiBase = "https://api.openai.com/v1";
    public const string DefaultModel = "gpt-4.1-mini";
    public string Endpoint { get; init; } = "";
    public string Model { get; init; } = DefaultModel;
    public string ApiKey { get; init; } = "";
    public string TargetLanguage { get; init; } = "";
    public bool IncludeContext { get; init; } = true;
    public int Concurrency { get; init; } = 3;

    [JsonIgnore] public bool Configured => !string.IsNullOrWhiteSpace(Endpoint) && !string.IsNullOrWhiteSpace(Model);

    public string Target(string uiLanguage) => string.IsNullOrWhiteSpace(TargetLanguage) ? uiLanguage : TargetLanguage.Trim();

    public Uri ChatEndpoint()
    {
        if (Endpoint.Length > 2048 || Endpoint.Any(char.IsControl) ||
            !Uri.TryCreate(Endpoint.Trim(), UriKind.Absolute, out var uri) ||
            !(uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new ArgumentException("请输入不含账号、密钥和查询参数的 HTTPS 接口地址。本机服务也可用 HTTP。");

        string path = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        if (uri.AbsolutePath == "/") path += "/v1";
        if (!path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)) path += "/chat/completions";
        return new Uri(path);
    }

    public void Validate()
    {
        Uri uri = ChatEndpoint();
        if (string.IsNullOrWhiteSpace(Model) || Model.Length > 160 || Model.Any(char.IsWhiteSpace) || Model.Any(char.IsControl))
            throw new ArgumentException("请填写有效的模型名称。");
        if (TargetLanguage.Length > 64 || TargetLanguage.Any(char.IsControl))
            throw new ArgumentException("请填写简短的目标语言名称或语言代码。");
        string key = KeyFor(uri);
        if (!uri.IsLoopback && key.Length == 0) throw new ArgumentException("请填写翻译服务的 API 密钥。");
        if (key.Length > 4096 || key.Any(c => c is < '!' or > '~'))
            throw new ArgumentException("请检查 API 密钥中是否有空格或无效字符。");
    }

    // Never forward an environment credential to a custom gateway, even one with a similar hostname.
    internal string KeyFor(Uri uri) => ApiKey.Trim() is { Length: > 0 } key ? key :
        uri.AbsoluteUri == OpenAiBase + "/chat/completions" ? EnvironmentKey() : "";

    public static bool HasOpenAiKey => EnvironmentKey().Length > 0;

    // A running desktop app does not inherit variables saved after launch. Recheck the
    // Windows user settings when the process has no key. Never copy it into the profile.
    private static string EnvironmentKey()
    {
        const string name = "OPENAI_API_KEY";
        if (Environment.GetEnvironmentVariable(name)?.Trim() is { Length: > 0 } key) return key;
        try
        {
            return Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User)?.Trim() is { Length: > 0 } user
                ? user : Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.Machine)?.Trim() ?? "";
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException) { return ""; }
    }
}

/// <summary>Times are media milliseconds. Model output never controls cue timing.</summary>
public sealed record SubtitleCue(int StartMs, int EndMs, string Text)
{
    public const int MaxCount = 25000;
    public const int MaxLength = 4096;

    /// <summary>Comparison only. Preserve speaker labels, case and punctuation in the dialogue.</summary>
    public static string NormalizeText(string text)
    {
        static bool Han(char c) => c is >= '\u3400' and <= '\u9fff' or >= '\uf900' and <= '\ufaff';

        Span<char> buffer = text.Length <= 512 ? stackalloc char[text.Length] : new char[text.Length];
        int count = 0;
        bool space = false;
        foreach (char c in text)
        {
            if (c is '\u200b' or '\ufeff') continue;
            if (char.IsWhiteSpace(c))
            {
                space = count != 0;
                continue;
            }
            // A line break in Chinese can occur in the middle of a word.
            if (space && !(Han(buffer[count - 1]) && Han(c))) buffer[count++] = ' ';
            space = false;
            buffer[count++] = c;
        }
        var value = buffer[..count].SequenceEqual(text.AsSpan()) ? text : new string(buffer[..count]);
        return value.IsNormalized() ? value : value.Normalize();
    }

    public static bool IsText(string? codec) => codec?.ToLowerInvariant() is
        "ass" or "ssa" or "subrip" or "srt" or "webvtt" or "vtt" or "mov_text" or "text" or
        "sami" or "microdvd" or "subviewer" or "subviewer1" or "mpl2" or "lrc" or "ttml" or "realtext";

    public static void Validate(IReadOnlyList<SubtitleCue> cues)
    {
        if (cues.Count == 0) throw new InvalidDataException("这条字幕没有可翻译的文本。请选择文字字幕。");
        if (cues.Count > MaxCount || cues.Any(c => c == null || c.StartMs < 0 || c.EndMs <= c.StartMs ||
                string.IsNullOrWhiteSpace(c.Text) || c.Text.Length > MaxLength || c.Text.Contains('\0')) ||
            cues.Sum(c => c.Text.Length) > 2_000_000)
            throw new InvalidDataException("字幕过大或时间轴无效，请换一条文字字幕。");
    }
}
