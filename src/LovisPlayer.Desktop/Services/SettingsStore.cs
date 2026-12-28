using System.Security.Cryptography;
using System.Text.Json;

namespace LovisPlayer.Desktop.Services;

internal sealed class SettingsWriteException(string message) : IOException(message);

internal sealed class SettingsStore
{
    private static readonly JsonSerializerOptions Json = new() { RespectNullableAnnotations = true };
    private readonly Lock _writeGate = new();
    private readonly string _path;
    private byte[]? _diskVersion, _savedContent;
    private string? _readOnly;

    public PlayerSettings Value { get; } = new();
    public string? LoadWarning { get; }
    public string DirectoryPath { get; }

    public SettingsStore(string? directory = null)
    {
        DirectoryPath = directory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LovisPlayer");
        Directory.CreateDirectory(DirectoryPath);
        _path = Path.Combine(DirectoryPath, "profile.bin");

        byte[] encrypted;
        try { encrypted = File.ReadAllBytes(_path); }
        catch (FileNotFoundException) { return; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A sharing violation is not evidence that the file is corrupt. Never overwrite a profile we could not read.
            LoadWarning = _readOnly = "配置暂时无法读取，本次运行无法保存设置。请检查文件占用和目录权限后重启。";
            return;
        }

        _diskVersion = SHA256.HashData(encrypted);
        try
        {
            byte[] data = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            try
            {
                var value = JsonSerializer.Deserialize<PlayerSettings>(data, Json) ?? throw new JsonException();
                Validate(value);
                // Normalize only persisted preferences. Programmatic playback may use a smaller budget.
                value.Player.BufferMb = VideoCachePolicy.NormalizeMiB(value.Player.BufferMb);
                MigrateStreamRules(value.SkipRules);
                Value = value;
                _savedContent = SHA256.HashData(data);
            }
            finally { CryptographicOperations.ZeroMemory(data); }
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            try
            {
                // Back up the exact bytes that failed validation, even if the on-disk file has since changed.
                WriteNew(_path + $".unreadable-{Guid.NewGuid():N}", encrypted);
                LoadWarning = "配置无法解密或格式无效，已备份原文件并恢复默认设置。";
            }
            catch (Exception backup) when (backup is IOException or UnauthorizedAccessException)
            {
                LoadWarning = _readOnly = "配置无法读取或备份，原文件已保留。本次运行无法保存设置，请检查目录权限后重启。";
            }
        }
    }

    private static void MigrateStreamRules(Dictionary<string, SkipRule> rules)
    {
        // Old direct links were keyed by "/" + the entire URL. Keep the newer
        // rule if both keys exist and defer persistence until the next normal save.
        foreach (string key in rules.Keys.Where(k => k.StartsWith('/')).ToArray())
        {
            string address = key[1..];
            if (!FileLibrary.IsStream(address)) continue;
            rules.TryAdd(PlayItem.StreamRuleKey(address), rules[key]);
            rules.Remove(key);
        }
    }

    private static void Validate(PlayerSettings value)
    {
        if (!Enum.IsDefined(value.Appearance)) value.Appearance = GlassAppearance.Automatic;
        if (!Enum.IsDefined(value.VersionPreference)) value.VersionPreference = MediaVersionPreference.ServerOrder;
        if (value.VersionChoices is null || value.VersionChoices.Values.Any(choice => choice is null))
            throw new JsonException();
        // Nullable annotations do not cover elements inside collections.
        if (value.Sources is null || value.History is null || value.SkipRules is null ||
            value.Player is null || value.Danmaku is null || value.SubtitleTranslation is null ||
            value.SpeechRecognition is null || value.Sources.Any(s => s is null) ||
            value.History.Any(h => h is null) || value.SkipRules.Values.Any(r => r is null))
            throw new JsonException();

        // The active server is constructed during startup, before there is a window to recover
        // from malformed login data. Inactive servers can also be opened from playback history.
        foreach (var source in value.Sources)
            if (source.Kind == SourceKind.Emby &&
                (string.IsNullOrEmpty(source.UserId) || string.IsNullOrEmpty(source.Secret) ||
                 !Uri.TryCreate(source.Address, UriKind.Absolute, out var origin) ||
                 !Endpoints.IsWeb(origin) || origin.UserInfo.Length != 0))
                throw new JsonException();
    }

    public void Save()
    {
        lock (_writeGate)
        {
            if (_readOnly != null) throw new SettingsWriteException(_readOnly);
            Validate(Value);
            byte[] data = JsonSerializer.SerializeToUtf8Bytes(Value, Json);
            try
            {
                var content = SHA256.HashData(data);
                if (_savedContent != null && content.AsSpan().SequenceEqual(_savedContent)) return;
                var encrypted = ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser);
                WriteNew(Path.Combine(DirectoryPath, Path.GetRandomFileName()), encrypted, Publish);
                _diskVersion = SHA256.HashData(encrypted);
                _savedContent = content;
            }
            finally { CryptographicOperations.ZeroMemory(data); }
        }
    }

    private void Publish(string temp)
    {
        // Coordinate the version check and rename, including independent stores in different processes.
        // The lock file is empty. An OS handle, not the file's existence, owns the lock.
        using var guard = new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        if (!MatchesDisk())
        {
            _readOnly = "配置已被其他程序更改。为避免覆盖，本次运行无法继续保存设置，请重启后重试。";
            throw new SettingsWriteException(_readOnly);
        }
        File.Move(temp, _path, overwrite: _diskVersion != null);
    }

    private bool MatchesDisk()
    {
        try
        {
            using var file = File.OpenRead(_path);
            return _diskVersion != null && SHA256.HashData(file).AsSpan().SequenceEqual(_diskVersion);
        }
        catch (FileNotFoundException) { return _diskVersion == null; }
    }

    private static void WriteNew(string path, byte[] data, Action<string>? publish = null)
    {
        // Only remove a file we created. A name collision must leave the other file intact.
        var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (file)
            {
                file.Write(data);
                file.Flush(flushToDisk: true);
            }
            publish?.Invoke(path);
        }
        catch
        {
            try { File.Delete(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }
}
