using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.SubtitleTranslator.Configuration;
using Jellyfin.Plugin.SubtitleTranslator.Models;

namespace Jellyfin.Plugin.SubtitleTranslator.Services;

/// <summary>
/// Materializes a canonical tokenized IR (*.ir.json) into final localized subtitle text/bytes
/// for any target profile by resolving entity placeholders from the live Series Glossary,
/// applying the profile's namingPolicy and postNormalizer (OpenccNetLib + Regional Term Table),
/// and rendering single-language or zero-cost bilingual output.
/// </summary>
public partial class SubtitleMaterializer
{
    private static readonly Regex PlaceholderRegex = CreatePlaceholderRegex();

    private readonly PluginDataStore _store;
    private readonly PostNormalizerService _postNormalizer;
    private readonly ConcurrentDictionary<string, byte[]> _memoryCache = new(StringComparer.Ordinal);

    public SubtitleMaterializer(PluginDataStore store, PostNormalizerService postNormalizer)
    {
        _store = store;
        _postNormalizer = postNormalizer;
    }

    /// <summary>
    /// Materializes every cue of an IR for a given target profile.
    /// </summary>
    public List<MaterializedCue> MaterializeCues(
        CanonicalSubtitleIr ir,
        TargetProfile profile,
        SeriesGlossary? glossary = null,
        RegionalTermTable? regionalTerms = null)
    {
        glossary ??= _store.LoadGlossary(ir.SeriesKey);
        regionalTerms ??= _store.LoadRegionalTerms();

        var entryById = new Dictionary<string, GlossaryEntry>(StringComparer.OrdinalIgnoreCase);
        if (glossary is not null)
        {
            foreach (var entry in glossary.Entries)
            {
                if (!string.IsNullOrWhiteSpace(entry.Id))
                {
                    entryById[entry.Id] = entry;
                    entryById[$"{entry.Category}:{entry.Id}"] = entry;
                }
            }
        }

        var result = new List<MaterializedCue>(ir.Cues.Count);
        foreach (var cue in ir.Cues)
        {
            var resolved = ResolvePlaceholders(cue.TokenizedText, entryById, profile);
            var normalized = _postNormalizer.Normalize(resolved, profile.PostNormalizer, profile.Locale, regionalTerms);

            result.Add(new MaterializedCue(
                cue.Index,
                cue.StartMs,
                cue.EndMs,
                normalized,
                cue.SourceText,
                cue.HasItalics,
                cue.TopAligned,
                cue.IsSdhOnly,
                cue.VttSettings));
        }

        return result;
    }

    /// <summary>
    /// Materializes and renders an IR into UTF-8 subtitle bytes with memory + optional disk caching.
    /// Cache keys include the live glossary and regional-term version numbers so edits reflect immediately.
    /// </summary>
    public byte[] MaterializeBytes(
        CanonicalSubtitleIr ir,
        TargetProfile profile,
        string? format,
        bool enableDiskCache,
        long startPositionTicks = 0,
        long endPositionTicks = 0,
        bool copyTimestamps = false,
        bool addVttTimeMap = false)
    {
        var glossary = _store.LoadGlossary(ir.SeriesKey);
        var regionalTerms = _store.LoadRegionalTerms();
        var fmt = string.IsNullOrWhiteSpace(format) ? "srt" : format.Trim().TrimStart('.').ToLowerInvariant();

        var cacheKey = string.Join(
            '|',
            ir.ItemId.ToString("N", CultureInfo.InvariantCulture),
            ir.TemplateKey,
            ir.ContentHash,
            profile.Id,
            profile.Locale,
            profile.NamingPolicy,
            profile.PostNormalizer,
            profile.Bilingual,
            profile.StripSdhCues,
            glossary?.Version ?? 0,
            regionalTerms.Version,
            fmt,
            startPositionTicks,
            endPositionTicks,
            copyTimestamps,
            addVttTimeMap);

        if (_memoryCache.TryGetValue(cacheKey, out var memHit))
        {
            return memHit;
        }

        if (enableDiskCache)
        {
            var diskHit = _store.TryReadCachedSubtitle(cacheKey);
            if (diskHit is not null)
            {
                CacheInMemory(cacheKey, diskHit);
                return diskHit;
            }
        }

        var cues = MaterializeCues(ir, profile, glossary, regionalTerms);
        var rendered = SubtitleRenderer.Render(
            cues,
            fmt,
            profile.Bilingual,
            profile.StripSdhCues,
            startPositionTicks,
            endPositionTicks,
            copyTimestamps,
            addVttTimeMap);

        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(rendered);
        CacheInMemory(cacheKey, bytes);
        if (enableDiskCache)
        {
            _store.WriteCachedSubtitle(cacheKey, bytes);
        }

        return bytes;
    }

    /// <summary>
    /// Clears all in-memory and disk materialized subtitle caches.
    /// </summary>
    public int ClearAllCaches()
    {
        var memCount = _memoryCache.Count;
        _memoryCache.Clear();
        var diskCount = _store.ClearMaterializedCache();
        return memCount + diskCount;
    }

    /// <summary>
    /// Resolves {{char:id}}, {{place:id}}, {{org:id}}, and {{term:id}} tokens according to the glossary and naming policy.
    /// </summary>
    public static string ResolvePlaceholders(
        string text,
        IReadOnlyDictionary<string, GlossaryEntry> entries,
        TargetProfile profile)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains("{{", StringComparison.Ordinal))
        {
            return text;
        }

        return PlaceholderRegex.Replace(text, match =>
        {
            var category = match.Groups["cat"].Value.Trim().ToLowerInvariant();
            var id = match.Groups["id"].Value.Trim();
            var formKey = match.Groups["form"].Success ? match.Groups["form"].Value.Trim() : null;

            if (!entries.TryGetValue($"{category}:{id}", out var entry)
                && !entries.TryGetValue(id, out entry))
            {
                // Graceful fallback: turn slug "sarah_chen" into readable "Sarah Chen" instead of leaking raw braces.
                return HumanizeSlug(string.IsNullOrWhiteSpace(formKey) ? id : formKey);
            }

            if (!string.IsNullOrWhiteSpace(formKey))
            {
                return ResolveFormValue(entry, formKey, profile);
            }

            return ResolveEntryValue(entry, profile);
        });
    }

    internal static string ResolveFormValue(GlossaryEntry entry, string formKey, TargetProfile profile)
    {
        var form = entry.Forms.FirstOrDefault(f =>
            string.Equals(f.Key, formKey, StringComparison.OrdinalIgnoreCase)
            || string.Equals(f.Source, formKey, StringComparison.OrdinalIgnoreCase));

        if (form is not null)
        {
            var policy = (profile.NamingPolicy ?? "hybrid").Trim().ToLowerInvariant();
            if (TryGetLocaleValue(form.Values, form.Provenance, profile, requireProvenance: GlossaryProvenance.User, out var userVal))
            {
                return userVal;
            }

            if (policy == "keep-source" && !string.IsNullOrWhiteSpace(form.Source))
            {
                return form.Source;
            }

            if (policy == "hybrid" && string.Equals(entry.Category, "char", StringComparison.OrdinalIgnoreCase))
            {
                var hasOfficial = HasOfficialProvenance(form.Provenance, profile);
                if (!hasOfficial && !string.IsNullOrWhiteSpace(form.Source))
                {
                    return form.Source;
                }
            }

            if (TryGetLocaleValue(form.Values, form.Provenance, profile, requireProvenance: null, out var localized))
            {
                return localized;
            }

            var baseLang = SourceTrackSelector.NormalizeLanguageBase(profile.Locale);
            foreach (var kv in form.Values)
            {
                if (!string.IsNullOrWhiteSpace(kv.Value)
                    && string.Equals(SourceTrackSelector.NormalizeLanguageBase(kv.Key), baseLang, StringComparison.OrdinalIgnoreCase))
                {
                    return kv.Value;
                }
            }

            if (!string.IsNullOrWhiteSpace(form.Source))
            {
                return form.Source;
            }
        }

        // Graceful fallback if an older glossary lacks explicit Forms: support splitting on middle-dot or space.
        var canonical = ResolveEntryValue(entry, profile);
        var parts = canonical.Split(['·', '・', ' '], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
        {
            if (formKey.Equals("given", StringComparison.OrdinalIgnoreCase) || formKey.Equals("first", StringComparison.OrdinalIgnoreCase))
            {
                return parts[0];
            }

            if (formKey.Equals("family", StringComparison.OrdinalIgnoreCase) || formKey.Equals("last", StringComparison.OrdinalIgnoreCase))
            {
                return parts[^1];
            }
        }

        return canonical;
    }

    internal static string ResolveEntryValue(GlossaryEntry entry, TargetProfile profile)
    {
        var policy = (profile.NamingPolicy ?? "hybrid").Trim().ToLowerInvariant();

        // User override ALWAYS wins regardless of namingPolicy (checks profile.Locale first, then TmdbLanguage e.g. yue-HK -> zh-HK).
        if (TryGetLocaleValue(entry.Values, entry.Provenance, profile, requireProvenance: GlossaryProvenance.User, out var userVal))
        {
            return userVal;
        }

        if (policy == "keep-source" && !string.IsNullOrWhiteSpace(entry.SourceName))
        {
            return entry.SourceName;
        }

        // In hybrid policy, keep personal character names in source form unless a localized value was explicitly set by user or official wiki/tmdb,
        // while always localizing places, orgs, titles, and in-universe terms.
        if (policy == "hybrid" && string.Equals(entry.Category, "char", StringComparison.OrdinalIgnoreCase))
        {
            var hasOfficial = HasOfficialProvenance(entry.Provenance, profile);
            if (!hasOfficial && !string.IsNullOrWhiteSpace(entry.SourceName))
            {
                return entry.SourceName;
            }
        }

        if (TryGetLocaleValue(entry.Values, entry.Provenance, profile, requireProvenance: null, out var localized))
        {
            return localized;
        }

        // Fall back to same base language (e.g. zh-TW -> zh-HK) before source name.
        var baseLang = SourceTrackSelector.NormalizeLanguageBase(profile.Locale);
        foreach (var kv in entry.Values)
        {
            if (!string.IsNullOrWhiteSpace(kv.Value)
                && string.Equals(SourceTrackSelector.NormalizeLanguageBase(kv.Key), baseLang, StringComparison.OrdinalIgnoreCase))
            {
                return kv.Value;
            }
        }

        return !string.IsNullOrWhiteSpace(entry.SourceName) ? entry.SourceName : HumanizeSlug(entry.Id);
    }

    private static bool TryGetLocaleValue(
        Dictionary<string, string> values,
        Dictionary<string, string> provenance,
        TargetProfile profile,
        string? requireProvenance,
        out string value)
    {
        foreach (var loc in GetPreferredLocales(profile))
        {
            if (requireProvenance is not null
                && (!provenance.TryGetValue(loc, out var prov)
                    || !string.Equals(prov, requireProvenance, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (values.TryGetValue(loc, out var found) && !string.IsNullOrWhiteSpace(found))
            {
                value = found;
                return true;
            }
        }

        value = string.Empty;
        return false;
    }

    private static bool HasOfficialProvenance(Dictionary<string, string> provenance, TargetProfile profile)
    {
        foreach (var loc in GetPreferredLocales(profile))
        {
            if (provenance.TryGetValue(loc, out var p)
                && (string.Equals(p, GlossaryProvenance.Wiki, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(p, GlossaryProvenance.Tmdb, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static IEnumerable<string> GetPreferredLocales(TargetProfile profile)
    {
        if (!string.IsNullOrWhiteSpace(profile.Locale))
        {
            yield return profile.Locale.Trim();
        }

        if (!string.IsNullOrWhiteSpace(profile.TmdbLanguage)
            && !string.Equals(profile.TmdbLanguage.Trim(), profile.Locale?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            yield return profile.TmdbLanguage.Trim();
        }
    }

    private void CacheInMemory(string key, byte[] bytes)
    {
        if (_memoryCache.Count > 256)
        {
            _memoryCache.Clear();
        }

        _memoryCache[key] = bytes;
    }

    private static string HumanizeSlug(string slug)
    {
        if (string.IsNullOrWhiteSpace(slug))
        {
            return string.Empty;
        }

        var parts = slug.Split(['_', '-'], StringSplitOptions.RemoveEmptyEntries);
        return string.Join(' ', parts.Select(p => char.ToUpperInvariant(p[0]) + (p.Length > 1 ? p[1..] : string.Empty)));
    }

    [GeneratedRegex(@"\{\{\s*(?<cat>char|place|org|term)\s*:\s*(?<id>[a-zA-Z0-9_\-]+)(?:\.(?<form>[a-zA-Z0-9_\-]+))?\s*\}\}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CreatePlaceholderRegex();
}
