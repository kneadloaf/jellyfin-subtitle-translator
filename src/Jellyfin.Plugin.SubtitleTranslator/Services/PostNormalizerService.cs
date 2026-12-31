using System.Collections.Concurrent;
using Jellyfin.Plugin.SubtitleTranslator.Models;
using OpenccNetLib;

namespace Jellyfin.Plugin.SubtitleTranslator.Services;

/// <summary>
/// Pluggable deterministic post-normalizer supporting bundled OpenccNetLib script/phrase conversion
/// (e.g. opencc:t2hk, opencc:t2twp, opencc:t2s, opencc:s2hk) plus global Regional Term Table overrides.
/// </summary>
public class PostNormalizerService
{
    private readonly ConcurrentDictionary<OpenccConfig, Opencc> _converters = new();

    /// <summary>
    /// Applies the configured deterministic post-normalizer and global Regional Term Table overrides.
    /// </summary>
    public string Normalize(string text, string? postNormalizerSpec, string targetLocale, RegionalTermTable? regionalTerms = null)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        var result = ApplyPostNormalizerSpec(text, postNormalizerSpec);

        if (regionalTerms is { Terms.Count: > 0 } && !string.IsNullOrWhiteSpace(targetLocale))
        {
            result = ApplyRegionalTermOverrides(result, targetLocale, regionalTerms);
        }

        return result;
    }

    /// <summary>
    /// Applies only the OpenCC or pluggable normalizer spec (e.g. "opencc:t2hk", "opencc:t2twp", "none").
    /// </summary>
    public string ApplyPostNormalizerSpec(string text, string? spec)
    {
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(spec))
        {
            return text;
        }

        var trimmed = spec.Trim();
        if (trimmed.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            return text;
        }

        if (trimmed.StartsWith("opencc:", StringComparison.OrdinalIgnoreCase))
        {
            var chain = trimmed["opencc:".Length..].Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var current = text;
            foreach (var profileName in chain)
            {
                if (TryResolveOpenccConfig(profileName, out var config))
                {
                    var converter = _converters.GetOrAdd(config, static c => new Opencc(c));
                    current = converter.Convert(current, false);
                }
            }

            return current;
        }

        return text;
    }

    /// <summary>
    /// Applies user-defined global Regional Term Table replacements (longest match first).
    /// </summary>
    public static string ApplyRegionalTermOverrides(string text, string targetLocale, RegionalTermTable table)
    {
        if (string.IsNullOrEmpty(text) || table.Terms.Count == 0)
        {
            return text;
        }

        var pairs = new List<(string Match, string Replacement)>();
        foreach (var entry in table.Terms)
        {
            if (!TryGetLocaleValue(entry.Replacements, targetLocale, out var replacement)
                || string.IsNullOrEmpty(replacement))
            {
                continue;
            }

            foreach (var match in entry.Matches)
            {
                if (!string.IsNullOrWhiteSpace(match) && !string.Equals(match, replacement, StringComparison.Ordinal))
                {
                    pairs.Add((match, replacement));
                }
            }
        }

        if (pairs.Count == 0)
        {
            return text;
        }

        // Longest matches first prevent partial substring collisions.
        pairs.Sort((a, b) => b.Match.Length.CompareTo(a.Match.Length));

        var result = text;
        foreach (var (match, replacement) in pairs)
        {
            result = result.Replace(match, replacement, StringComparison.Ordinal);
        }

        return result;
    }

    internal static bool TryResolveOpenccConfig(string name, out OpenccConfig config)
    {
        var normalized = name.Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace("_", string.Empty, StringComparison.Ordinal)
            .Trim();

        return Enum.TryParse(normalized, ignoreCase: true, out config);
    }

    private static bool TryGetLocaleValue(Dictionary<string, string> map, string locale, out string value)
    {
        if (map.TryGetValue(locale, out var exact) && !string.IsNullOrWhiteSpace(exact))
        {
            value = exact;
            return true;
        }

        var dash = locale.IndexOf('-');
        if (dash > 0)
        {
            var baseLang = locale[..dash];
            if (map.TryGetValue(baseLang, out var fallback) && !string.IsNullOrWhiteSpace(fallback))
            {
                value = fallback;
                return true;
            }
        }

        value = string.Empty;
        return false;
    }
}
