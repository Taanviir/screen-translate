using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace ScreenTranslate;

/// <summary>Translations made before, also in earlier runs, because the menus and labels of an app rarely change. The file is encrypted for this Windows user.</summary>
public sealed class TranslationMemory
{
    const int Most = 20_000, KeptWhenFull = 15_000;
    static readonly string FilePath = Path.Combine(Settings.Folder, "translations.dat");

    readonly Dictionary<string, string> _lasting = Load(), _passing = [];
    readonly Lock _writing = new();
    bool _changed;

    /// <summary>Each translator and pair of languages has its own translations.</summary>
    public static string ScopeOf(Settings settings) => $"{settings.Engine}/{settings.From}/{settings.To}/";

    public string? Find(string scope, string text) => _lasting.GetValueOrDefault(scope + text) ?? _passing.GetValueOrDefault(scope + text);

    /// <param name="lasting">False for the work of a stand-in, which the chosen translator should replace later.</param>
    public void Keep(string scope, string text, string translation, bool lasting)
    {
        (lasting ? _lasting : _passing)[scope + text] = translation;
        _changed |= lasting;
    }

    public void Forget() => _passing.Clear();

    public Task SaveAsync()
    {
        if (!_changed) return Task.CompletedTask;
        _changed = false;
        if (_lasting.Count > Most)
            foreach (var oldest in _lasting.Keys.Take(_lasting.Count - KeptWhenFull).ToList()) _lasting.Remove(oldest);
        var copy = new Dictionary<string, string>(_lasting);
        return Task.Run(() =>
        {
            try
            {
                using var _ = _writing.EnterScope();
                var unfinished = FilePath + ".new";
                File.WriteAllBytes(unfinished, ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(copy), null, DataProtectionScope.CurrentUser));
                File.Move(unfinished, FilePath, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException) { ErrorLog.Write("saving translations", e); }
        });
    }

    static Dictionary<string, string> Load()
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(ProtectedData.Unprotect(File.ReadAllBytes(FilePath), null, DataProtectionScope.CurrentUser)) ?? []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException or JsonException) { return []; }
    }
}
