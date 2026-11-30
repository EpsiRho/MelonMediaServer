using System.Text.RegularExpressions;

namespace Melon.LocalClasses;

/// <summary>
/// Guesses the scanner makes when a file's tags leave something out. Each guess only fills a blank: a value the tags
/// do have always wins. Release types use the MusicBrainz names ("album", "single", "ep", "live", "dj-mix",
/// "soundtrack", "compilation", "remix") so they match files tagged by Picard and friends.
/// </summary>
public static class ScannerInference
{
    private const RegexOptions Opts = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;

    // Order matters: "Live at the BBC (DJ Mix)" is a DJ mix first. Each rule looks at the release name only.
    private static readonly (string Type, Regex Pattern)[] NameRules =
    [
        ("dj-mix", new Regex(@"\bdj[\s-]?(mix|set)\b|\bmixed by\b|\bcontinuous mix\b|\(mixed\)|\[mixed\]|\bessential mix\b|\bboiler room\b|\bmixtape\b", Opts)),
        ("live", new Regex(@"\blive (at|in|from|on)\b|[\(\[]live[^\)\]]*[\)\]]|\s-\s*live\b|\bunplugged\b|\bin concert\b|\blive recordings?\b", Opts)),
        ("soundtrack", new Regex(@"\bsoundtrack\b|\bo\.?s\.?t\.?\b|\boriginal (motion picture |video game |game |series |television )?(score|music)\b|\bmusic from (and inspired by )?the (motion picture|film|series|game|video game)\b", Opts)),
        ("remix", new Regex(@"\bremixe[sd]\b|\bthe remixes\b|\bremix album\b|[\(\[]remixes[\)\]]", Opts)),
        ("compilation", new Regex(@"\bgreatest hits\b|\bbest of\b|\bthe very best\b|\banthology\b|\bessentials\b|\bcompilation\b|\bb-sides\b|\brarities\b", Opts)),
        ("ep", new Regex(@"(\s-\s*|\(|\[|\s)ep[\)\]]?\s*$", Opts)),
        ("single", new Regex(@"(\s-\s*|\(|\[)single[\)\]]?\s*$", Opts)),
    ];

    /// <summary>Names that mean "many artists": an album credited to one of them is a compilation.</summary>
    private static readonly HashSet<string> VariousArtists = new(StringComparer.OrdinalIgnoreCase)
    {
        "Various Artists", "Various", "VA", "V.A.", "Multiple Artists",
    };

    /// <summary>The release type a release name points to, or "" when the name says nothing.</summary>
    public static string ReleaseTypeFromName(string releaseName)
    {
        if (string.IsNullOrWhiteSpace(releaseName)) return "";
        foreach (var (type, pattern) in NameRules)
            if (pattern.IsMatch(releaseName)) return type;
        return "";
    }

    /// <summary>
    /// The release type for an album whose files carry none: the release name first, then a Various Artists credit,
    /// then its size, following the usual store rules (up to 3 tracks and under 30 minutes is a single, up to 6 and
    /// under 30 minutes an EP, anything bigger an album).
    /// </summary>
    public static string ReleaseType(string releaseName, IEnumerable<string> albumArtists, int trackCount, TimeSpan totalLength)
    {
        var byName = ReleaseTypeFromName(releaseName);
        if (byName != "") return byName;
        if (albumArtists != null && albumArtists.Any(VariousArtists.Contains)) return "compilation";
        if (trackCount <= 0) return "";
        bool shortRelease = totalLength > TimeSpan.Zero && totalLength < TimeSpan.FromMinutes(30);
        if (trackCount <= 3 && shortRelease) return "single";
        if (trackCount <= 6 && shortRelease) return "ep";
        return "album";
    }

    /// <summary>The track's title, or its file name when the title tag is empty.</summary>
    public static string Title(string tagTitle, string path)
    {
        if (!string.IsNullOrWhiteSpace(tagTitle)) return tagTitle.Trim();
        var name = Path.GetFileNameWithoutExtension(path) ?? "";
        // "04 - Title" / "1-04. Title": the number is already read into the track position.
        var stripped = Regex.Replace(name, @"^\s*(\d{1,2}\s*[-.]\s*)?\d{1,3}\s*[-._)]*\s+", "");
        return string.IsNullOrWhiteSpace(stripped) ? name : stripped.Trim();
    }
}
