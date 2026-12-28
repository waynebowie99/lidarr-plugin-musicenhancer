using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using NzbDrone.Core.Music;

namespace NzbDrone.Core.Plugins;

/// <summary>Conservative title-marker matching; ordinary words inside song names are not versions.</summary>
public static class VersionMatcher
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;
    private static readonly Regex Commentary = new(@"\bcommentary\s*$", Options);
    private static readonly Regex NonMusic = new(@"\b(?:intro|interlude|skit|outro|featurette|behind[\s-]+the[\s-]+scenes|spoken[\s-]+word)\b", Options);
    private static readonly Regex Original = new(@"^\s*original\s+(?:version|mix)\s*$", Options);
    private static readonly Regex Qualifiers = new(@"\((?<marker>[^()]*)\)|\[(?<marker>[^\[\]]*)\]|\s[-–—]\s*(?<marker>[^\[\]()]*)$", Options);
    private static readonly Regex Suffix = new(@"\s+(?<marker>(?:radio|album|single|extended|club|instrumental|karaoke|sing[\s-]?along)\s+edit|(?:extended|alternative|alternate|short|single|album|live|acoustic|demo|instrumental|karaoke|sing[\s-]?along)\s+version|(?:instrumental|karaoke|sing[\s-]?along)\s+mix|extended\s+mix|live\s+(?:at|from)\s+.+|remixed\s+by\s+.+|remix|instrumental|karaoke|sing[\s-]?along|bootleg|mashup|rework|unplugged)\s*$", Options);

    private static readonly Regex[] CleanPatterns =
    {
        new(@"\(\s*clean(?:\s+(?:version|edit|mix|album|radio|single))?\s*\)", Options),
        new(@"\[\s*clean(?:\s+(?:version|edit|mix|album|radio|single))?\s*\]", Options),
        new(@"\bclean\s+(?:version|edit|mix|album|radio|single)\b", Options),
        new(@"\s[-–—]\s*clean(?:\s+(?:version|edit|mix|album|radio|single))?\s*$", Options)
    };

    private static readonly (VersionType Type, Regex Pattern)[] VersionPatterns =
    {
        // Instrumental first so "instrumental edit/version" is not claimed by Edit/Version.
        // Sing-along and karaoke tracks are instrumentals for filtering purposes.
        (VersionType.Instrumental, new Regex(@"(?:^|\s)(?:instrumental|karaoke|sing[\s-]?along)(?:\s+(?:version|mix|edit|track))?\s*$", Options)),
        (VersionType.Remix, new Regex(@"\b(?:remix|remixed|bootleg|reinterpretation|rework|flip|mashup|remake)\b", Options)),
        (VersionType.Edit, new Regex(@"\bedit\b", Options)),
        (VersionType.Live, new Regex(@"^live(?:\s+(?:at|from|in|on|version|recording|performance)\b.*)?$", Options)),
        (VersionType.Acoustic, new Regex(@"^(?:acoustic|unplugged)(?:\s+(?:version|mix|performance|session|live)\b.*)?$", Options)),
        (VersionType.Demo, new Regex(@"^demo(?:\s+(?:version|recording|mix)\b.*)?$", Options)),
        (VersionType.Version, new Regex(@"\bversion\b|\bextended\s+mix\b", Options))
    };

    public static VersionMatchResult? MatchVersion(Track track)
    {
        ArgumentNullException.ThrowIfNull(track);
        if (string.IsNullOrWhiteSpace(track.Title)) return null;

        var title = track.Title.Trim();
        var markers = new List<string>();
        foreach (Match match in Qualifiers.Matches(title))
        {
            markers.Add(match.Groups["marker"].Value.Trim());
        }
        var suffix = Suffix.Match(title);
        if (suffix.Success) markers.Add(suffix.Groups["marker"].Value.Trim());

        if (Commentary.IsMatch(title) || markers.Any(marker => Commentary.IsMatch(marker)))
        {
            return new VersionMatchResult(VersionType.Commentary, "Detected commentary marker");
        }
        // Non-music: marker as qualifier/suffix or anywhere for featurette/
        // behind-the-scenes. Plain song titles merely containing e.g.
        // "Intro" mid-title are not matched unless it is a qualifier or
        // trailing word.
        if (markers.Any(marker => NonMusic.IsMatch(marker)) ||
            Regex.IsMatch(title, @"\b(?:intro|interlude|skit|outro)\s*$", Options) ||
            Regex.IsMatch(title, @"\b(?:featurette|behind[\s-]+the[\s-]+scenes|spoken[\s-]+word)\b", Options))
        {
            return new VersionMatchResult(VersionType.NonMusic, "Detected intro/interlude/skit/featurette marker");
        }
        // All very short tracks (<30s) are treated as intros/interludes/
        // spoken bits, whatever the title (e.g. "!!!!!!!", 14s).
        if (track.Duration > 0 && track.Duration < 30000)
        {
            return new VersionMatchResult(VersionType.NonMusic, "Track under 30 seconds");
        }
        if (CleanPatterns.Any(pattern => pattern.IsMatch(title)))
        {
            return new VersionMatchResult(VersionType.Clean, "Detected clean version marker");
        }

        foreach (var marker in markers.Where(marker => !Original.IsMatch(marker)))
        {
            foreach (var (type, pattern) in VersionPatterns)
            {
                if (pattern.IsMatch(marker)) return new VersionMatchResult(type, $"Detected {type} title marker");
            }
        }
        return null;
    }

    /// <summary>
    /// Title with qualifier groups, trailing dash markers and trailing version
    /// suffixes removed, for comparing whether two titles name the same song.
    /// </summary>
    public static string BaseTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return string.Empty;
        var result = Regex.Replace(title.Trim(), @"\([^()]*\)|\[[^\[\]]*\]", " ");
        result = Regex.Replace(result, @"\s[-–—]\s*[^\[\]()]*$", " ");
        var suffix = Suffix.Match(result);
        if (suffix.Success) result = result[..suffix.Index];
        return Regex.Replace(result, @"\s+", " ").Trim().Trim('-', '–', '—').Trim();
    }

    /// <summary>
    /// Base title (version qualifiers stripped) reduced to lowercase
    /// letters/digits with single spaces, so punctuation and casing
    /// differences do not block a same-song comparison.
    /// </summary>
    public static string NormalizeTitle(string? title)
    {
        var baseTitle = BaseTitle(title);
        var builder = new StringBuilder(baseTitle.Length);
        var lastWasSpace = true;
        foreach (var c in baseTitle)
        {
            if (c is '\'' or '’' or '`')
            {
                // Apostrophes join, not split: "don't" must equal "dont".
                continue;
            }
            if (char.IsLetterOrDigit(c))
            {
                builder.Append(char.ToLowerInvariant(c));
                lastWasSpace = false;
            }
            else if (!lastWasSpace)
            {
                builder.Append(' ');
                lastWasSpace = true;
            }
        }
        return builder.ToString().Trim();
    }
}
