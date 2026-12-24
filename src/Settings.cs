using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Input;

namespace ScreenTranslate;

public enum Engine { Local, DeepL, Google }

public sealed record Hotkey(ModifierKeys Modifiers, Key Key)
{
    public override string ToString()
    {
        var parts = new List<string>();
        if (Modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        if (Modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (Modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (Modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        parts.Add(Key is >= Key.D0 and <= Key.D9 ? Key.ToString()[1..] : Key.ToString());
        return string.Join("+", parts);
    }
}

public sealed class Settings
{
    public static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScreenTranslate");
    static readonly string FilePath = Path.Combine(Folder, "settings.json");
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public string? From { get; set; }
    public string To { get; set; } = "en";

    /// <summary>The languages to look for when From is not set. Empty means any.</summary>
    public List<string> LookFor { get; set; } = [];
    public Engine Engine { get; set; } = Engine.Local;
    public Hotkey ScreenHotkey { get; set; } = new(ModifierKeys.Control | ModifierKeys.Alt, Key.T);
    public Hotkey RegionHotkey { get; set; } = new(ModifierKeys.Control | ModifierKeys.Alt, Key.R);
    public Hotkey CopyHotkey { get; set; } = new(ModifierKeys.Control | ModifierKeys.Alt, Key.C);
    public Hotkey PeekHotkey { get; set; } = new(ModifierKeys.Control | ModifierKeys.Alt, Key.O);
    public Hotkey LastAreaHotkey { get; set; } = new(ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift, Key.R);
    public Hotkey PauseHotkey { get; set; } = new(ModifierKeys.Control | ModifierKeys.Alt, Key.P);

    /// <summary>Without Alt, because pressing that closes an open menu before it can be snipped.</summary>
    public Hotkey SnipHotkey { get; set; } = new(ModifierKeys.Windows | ModifierKeys.Shift, Key.X);
    public Box? LastArea { get; set; }
    public List<string> RecentLanguages { get; set; } = [];
    public string? DeepLKeyEncrypted { get; set; }
    public string? GoogleKeyEncrypted { get; set; }

    [JsonIgnore] public string DeepLKey { get => Decrypt(DeepLKeyEncrypted); set => DeepLKeyEncrypted = Encrypt(value); }
    [JsonIgnore] public string GoogleKey { get => Decrypt(GoogleKeyEncrypted); set => GoogleKeyEncrypted = Encrypt(value); }
    [JsonIgnore] public Language Target => Languages.Find(To) ?? Languages.Find("en")!;
    [JsonIgnore] public Language? Source => Languages.Find(From);
    [JsonIgnore] public Language[] PossibleSources => Source is { } source ? [source]
        : LookFor.Select(Languages.Find).OfType<Language>().ToArray() is { Length: > 0 } chosen ? chosen : Languages.Readable;

    /// <summary>The text recognizers to try. The main one always takes part, because it reads the English around the rest.</summary>
    [JsonIgnore] public string[]? Packs => Source is { } source ? [source.Pack!]
        : LookFor.Count == 0 ? null : [.. PossibleSources.Select(l => l.Pack!).Prepend(Languages.Main).Distinct()];

    public void SetLanguages(string? from, string to)
    {
        const int MostRecent = 5;
        (From, To) = (from, to);
        RecentLanguages = new[] { to, from }.OfType<string>().Concat(RecentLanguages).Distinct().Take(MostRecent).ToList();
    }

    public static Settings Load()
    {
        try { return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath), Json) ?? new(); }
        catch (Exception e) when (e is IOException or JsonException) { return new(); }
    }

    public void Save()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
    }

    static string? Encrypt(string value) => value.Length == 0 ? null
        : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));

    static string Decrypt(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(value), null, DataProtectionScope.CurrentUser)); }
        catch (Exception e) when (e is CryptographicException or FormatException) { return ""; }
    }
}
