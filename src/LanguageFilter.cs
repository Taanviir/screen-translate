using Lingua;

namespace ScreenTranslate;

/// <summary>Decides which text is worth translating, so a mostly English screen does not go through the model to stay English.</summary>
public sealed class LanguageFilter
{
    const double CloseCall = 0.6;
    readonly LanguageDetector? _detector;
    readonly Lingua.Language? _target;
    readonly Language _to;
    readonly HashSet<string?> _packs;

    static readonly Lock Building = new();
    static (string Languages, LanguageFilter Filter)? _last;

    /// <summary>The same one again while the languages stay the same, because building it is slow.</summary>
    public static LanguageFilter For(Settings settings)
    {
        var languages = string.Join(',', settings.PossibleSources.Select(l => l.Code)) + ">" + settings.Target.Code;
        using var _ = Building.EnterScope();
        if (_last?.Languages != languages) _last = (languages, new LanguageFilter(settings.PossibleSources, settings.Target));
        return _last.Value.Filter;
    }

    /// <param name="from">The languages the text can be in.</param>
    public LanguageFilter(IEnumerable<Language> from, Language to)
    {
        _target = Map(to);
        _to = to;
        var sources = from.ToArray();
        _packs = [.. sources.Select(l => l.Pack)];
        var candidates = sources.Select(Map).Append(_target).OfType<Lingua.Language>().Distinct().ToArray();
        if (_target != null && candidates.Length > 1)
            _detector = LanguageDetectorBuilder.FromLanguages(candidates).WithLowAccuracyMode().Build();
    }

    public bool NeedsTranslation(string text)
    {
        if (text.Count(char.IsLetter) < 2) return false;
        if (text.Contains("://") || text.Contains('@') && !text.Contains(' ')) return false;
        if (_detector == null) return true;
        if (MixedText.SourceIn(text, _to) is { } mixedIn && _packs.Contains(mixedIn.Pack)) return true;
        var ranked = _detector.ComputeLanguageConfidenceValues(text);
        if (ranked.Count == 0) return true;
        return !ranked.TryGetValue(_target!.Value, out var target) || target < ranked.Values.Max() * CloseCall;
    }

    static Lingua.Language? Map(Language language) => language.Code switch
    {
        "zh" or "zh-Hant" => Lingua.Language.Chinese,
        "nb" => Lingua.Language.Bokmal,
        "tl" => Lingua.Language.Tagalog,
        _ => Enum.TryParse<Lingua.Language>(language.Name, out var match) ? match : null,
    };
}
