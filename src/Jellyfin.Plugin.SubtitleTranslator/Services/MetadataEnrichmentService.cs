using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.SubtitleTranslator.Configuration;
using Jellyfin.Plugin.SubtitleTranslator.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubtitleTranslator.Services;

/// <summary>
/// Snapshot of live Jellyfin metadata plus external enrichment context for an episode or movie.
/// Jellyfin stays the single source of truth; this context is built live and never duplicated to disk.
/// </summary>
public sealed class MediaStoryContext
{
    public Guid ItemId { get; set; }
    public string SeriesKey { get; set; } = string.Empty;
    public string ShowTitle { get; set; } = string.Empty;
    public string OriginalTitle { get; set; } = string.Empty;
    public string EpisodeTitle { get; set; } = string.Empty;
    public int? SeasonNumber { get; set; }
    public int? EpisodeNumber { get; set; }
    public int? ProductionYear { get; set; }
    public List<string> Genres { get; set; } = [];
    public string SeriesOverview { get; set; } = string.Empty;
    public string EpisodeOverview { get; set; } = string.Empty;
    public List<(string Role, string Actor)> CastRoles { get; set; } = [];
    public Dictionary<string, string> ProviderIds { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool IsMovie { get; set; }
    public string? CollectionKey { get; set; }
}

/// <summary>
/// Deterministic metadata waterfall (v1): Jellyfin ILibraryManager -> Wikidata/Wikipedia -> TMDb,
/// with cross-check guard against Jellyfin's live Overview and People[].Role.
/// </summary>
public partial class MetadataEnrichmentService
{
    private static readonly Regex CharacterLineRegex = CreateCharacterLineRegex();
    private static readonly Regex HtmlTagStripRegex = CreateHtmlTagStripRegex();

    private readonly ILibraryManager _libraryManager;
    private readonly PluginDataStore _store;
    private readonly HttpClient _httpClient;
    private readonly ILogger<MetadataEnrichmentService> _logger;

    public MetadataEnrichmentService(
        ILibraryManager libraryManager,
        PluginDataStore store,
        IHttpClientFactory httpClientFactory,
        ILogger<MetadataEnrichmentService> logger)
    {
        _libraryManager = libraryManager;
        _store = store;
        _httpClient = httpClientFactory.CreateClient("SubtitleTranslator.Metadata");
        _httpClient.Timeout = TimeSpan.FromSeconds(25);
        if (!_httpClient.DefaultRequestHeaders.UserAgent.Any())
        {
            _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Jellyfin-SubtitleTranslator/1.0 (https://jellyfin.org)");
        }

        _logger = logger;
    }

    /// <summary>
    /// Reads live metadata from Jellyfin and resolves the deterministic glossary scope key.
    /// </summary>
    public MediaStoryContext BuildLiveContext(BaseItem item)
    {
        var context = new MediaStoryContext
        {
            ItemId = item.Id
        };

        BaseItem scopeItem = item;
        if (item is Episode episode)
        {
            context.IsMovie = false;
            context.EpisodeTitle = episode.Name ?? string.Empty;
            context.EpisodeOverview = episode.Overview ?? string.Empty;
            context.SeasonNumber = episode.ParentIndexNumber;
            context.EpisodeNumber = episode.IndexNumber;

            var series = episode.Series;
            if (series is not null)
            {
                scopeItem = series;
                context.ShowTitle = series.Name ?? string.Empty;
                context.OriginalTitle = series.OriginalTitle ?? series.Name ?? string.Empty;
                context.SeriesOverview = series.Overview ?? string.Empty;
                context.ProductionYear = series.ProductionYear;
                context.Genres = series.Genres?.ToList() ?? [];
                CopyProviderIds(series.ProviderIds, context.ProviderIds);
            }
            else
            {
                context.ShowTitle = episode.SeriesName ?? episode.Name ?? string.Empty;
                context.OriginalTitle = episode.OriginalTitle ?? context.ShowTitle;
                context.ProductionYear = episode.ProductionYear;
                context.Genres = episode.Genres?.ToList() ?? [];
                CopyProviderIds(episode.ProviderIds, context.ProviderIds);
            }
        }
        else
        {
            context.IsMovie = item is Movie;
            context.ShowTitle = item.Name ?? string.Empty;
            context.OriginalTitle = item.OriginalTitle ?? item.Name ?? string.Empty;
            context.SeriesOverview = item.Overview ?? string.Empty;
            context.ProductionYear = item.ProductionYear;
            context.Genres = item.Genres?.ToList() ?? [];
            CopyProviderIds(item.ProviderIds, context.ProviderIds);

            // Check if the movie belongs to a Jellyfin Collection (BoxSet).
            if (context.IsMovie)
            {
                var boxSet = FindContainingBoxSet(item);
                if (boxSet is not null)
                {
                    context.CollectionKey = $"jf_boxset_{boxSet.Id:N}";
                }
            }
        }

        // Pull People[].Role live from Jellyfin (both series/movie and episode).
        var seenRoles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in new[] { scopeItem, item }.Distinct())
        {
            try
            {
                var people = _libraryManager.GetPeople(target);
                foreach (var p in people)
                {
                    if (!string.IsNullOrWhiteSpace(p.Role) && seenRoles.Add(p.Role.Trim()))
                    {
                        context.CastRoles.Add((p.Role.Trim(), p.Name?.Trim() ?? string.Empty));
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not read People for item {ItemId}", target.Id);
            }
        }

        // Check manual glossary link override first.
        var seriesOverride = _store.GetSeriesOverride(
            scopeItem.Id.ToString("N", CultureInfo.InvariantCulture),
            item.Id.ToString("N", CultureInfo.InvariantCulture));

        if (!string.IsNullOrWhiteSpace(seriesOverride?.LinkedSeriesKey))
        {
            context.SeriesKey = PluginDataStore.SanitizeFileName(seriesOverride.LinkedSeriesKey);
        }
        else
        {
            context.SeriesKey = ComputeSeriesKey(context, scopeItem);
        }

        return context;
    }

    /// <summary>
    /// Enriches and persists the SeriesGlossary from Jellyfin cast + Wikidata/Wikipedia + optional TMDb,
    /// applying the cross-check guard before accepting external entries.
    /// </summary>
    public async Task<SeriesGlossary> EnrichGlossaryAsync(
        MediaStoryContext context,
        TargetProfile profile,
        PluginConfiguration config,
        CancellationToken cancellationToken)
    {
        // Step 1: Optional TMDb lookup first if movie (may discover belongs_to_collection for franchise sharing).
        TmdbEnrichmentResult? tmdbResult = null;
        if (!string.IsNullOrWhiteSpace(config.TmdbApiKey))
        {
            tmdbResult = await TryFetchTmdbAsync(context, profile, config, cancellationToken).ConfigureAwait(false);
            if (tmdbResult is not null
                && context.IsMovie
                && !string.IsNullOrWhiteSpace(tmdbResult.CollectionId)
                && string.IsNullOrWhiteSpace(context.CollectionKey))
            {
                // Automatically share glossary across movies in the same TMDb collection unless manually overridden.
                var seriesOverride = _store.GetSeriesOverride(context.ItemId.ToString("N", CultureInfo.InvariantCulture));
                if (string.IsNullOrWhiteSpace(seriesOverride?.LinkedSeriesKey))
                {
                    context.CollectionKey = $"tmdb_col_{tmdbResult.CollectionId}";
                    context.SeriesKey = context.CollectionKey;
                }
            }
        }

        var glossary = _store.LoadOrCreateGlossary(context.SeriesKey, context.ShowTitle);
        var dirty = false;

        // Seed base character roles directly from Jellyfin's live People[].Role (zero network cost).
        foreach (var (role, actor) in context.CastRoles.Take(40))
        {
            var cleanRole = CleanCharacterRole(role);
            if (string.IsNullOrWhiteSpace(cleanRole))
            {
                continue;
            }

            if (EnsureEntryExists(glossary, "char", cleanRole, actorNotes: string.IsNullOrWhiteSpace(actor) ? string.Empty : $"Played by {actor}"))
            {
                dirty = true;
            }
        }

        // Step 2: Wikidata -> Target Wikipedia cast lookup (free, no key).
        if (config.EnableWikipediaLookup && !string.IsNullOrWhiteSpace(profile.WikipediaSite))
        {
            var wikiData = await TryFetchWikipediaCastAsync(context, profile, cancellationToken).ConfigureAwait(false);
            if (wikiData is not null && PassesCrossCheckGuard(context, wikiData.PageTitle, wikiData.CandidateNames))
            {
                foreach (var (sourceName, localizedName) in wikiData.CharacterMappings)
                {
                    if (MergeEntryValue(glossary, "char", sourceName, profile.Locale, localizedName, GlossaryProvenance.Wiki))
                    {
                        dirty = true;
                    }
                }
            }
            else if (wikiData is not null)
            {
                _logger.LogWarning(
                    "Cross-check guard rejected Wikipedia result '{Title}' for '{Show}' ({SeriesKey}) to prevent provider ID poisoning.",
                    wikiData.PageTitle,
                    context.ShowTitle,
                    context.SeriesKey);
            }
        }

        // Step 3: Merge TMDb localized roles if cross-check passes.
        if (tmdbResult is not null && PassesCrossCheckGuard(context, tmdbResult.LocalizedTitle ?? tmdbResult.OriginalTitle, tmdbResult.CharacterNames))
        {
            foreach (var (sourceRole, localizedRole) in tmdbResult.CharacterMappings)
            {
                if (MergeEntryValue(glossary, "char", sourceRole, profile.Locale, localizedRole, GlossaryProvenance.Tmdb))
                {
                    dirty = true;
                }
            }
        }

        if (dirty || _store.LoadGlossary(glossary.SeriesKey) is null)
        {
            _store.SaveGlossary(glossary);
        }

        return glossary;
    }

    /// <summary>
    /// Verifies external metadata against Jellyfin's live title, overview, and cast so mismatched
    /// provider IDs never poison a series glossary.
    /// </summary>
    public static bool PassesCrossCheckGuard(
        MediaStoryContext context,
        string? externalTitle,
        IEnumerable<string> externalCandidateNames)
    {
        var jfTitleTokens = TokenizeForMatch($"{context.ShowTitle} {context.OriginalTitle}");
        var extTitleTokens = TokenizeForMatch(externalTitle ?? string.Empty);

        // 1. Direct title overlap (handles ASCII/Latin or matching CJK titles).
        if (jfTitleTokens.Count > 0 && extTitleTokens.Count > 0)
        {
            var overlap = jfTitleTokens.Intersect(extTitleTokens, StringComparer.OrdinalIgnoreCase).Count();
            if (overlap > 0)
            {
                return true;
            }
        }

        // 2. Character/cast overlap with Jellyfin People[].Role or Overview.
        var jfEvidence = $"{context.SeriesOverview} {context.EpisodeOverview} {string.Join(' ', context.CastRoles.Select(r => $"{r.Role} {r.Actor}"))}";
        if (string.IsNullOrWhiteSpace(jfEvidence))
        {
            // When Jellyfin has no local metadata at all, accept verified ID lookup cautiously.
            return true;
        }

        var matches = 0;
        foreach (var candidate in externalCandidateNames)
        {
            var trimmed = candidate.Trim();
            if (trimmed.Length >= 3 && jfEvidence.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                matches++;
                if (matches >= 1)
                {
                    return true;
                }
            }
        }

        // If external returned no character names to check against (only localized non-Latin title),
        // reject only if we had plenty of external names that matched nothing.
        var candidateCount = externalCandidateNames.Count();
        return candidateCount == 0;
    }

    /// <summary>
    /// Merges a localized value into the glossary respecting provenance priority (User > Wiki > Tmdb > Llm).
    /// Returns true if the glossary changed.
    /// </summary>
    public static bool MergeEntryValue(
        SeriesGlossary glossary,
        string category,
        string sourceName,
        string targetLocale,
        string localizedValue,
        string provenance,
        string? notes = null)
    {
        if (string.IsNullOrWhiteSpace(sourceName) || string.IsNullOrWhiteSpace(targetLocale) || string.IsNullOrWhiteSpace(localizedValue))
        {
            return false;
        }

        var entry = FindOrCreateEntry(glossary, category, sourceName, notes);
        var existingProv = entry.Provenance.TryGetValue(targetLocale, out var p) ? p : null;

        // Never overwrite higher-priority provenance (especially User overrides).
        if (GlossaryProvenance.Rank(existingProv) > GlossaryProvenance.Rank(provenance))
        {
            return false;
        }

        var changed = !entry.Values.TryGetValue(targetLocale, out var currentVal)
            || !string.Equals(currentVal, localizedValue.Trim(), StringComparison.Ordinal)
            || !string.Equals(existingProv, provenance, StringComparison.OrdinalIgnoreCase);

        entry.Values[targetLocale] = localizedValue.Trim();
        entry.Provenance[targetLocale] = provenance;

        if (!string.IsNullOrWhiteSpace(notes) && string.IsNullOrWhiteSpace(entry.Notes))
        {
            entry.Notes = notes.Trim();
            changed = true;
        }

        return changed;
    }

    /// <summary>
    /// Merges a named alias/short-name form into an existing or newly created glossary entry
    /// while respecting provenance priority (User > Wiki > Tmdb > Llm).
    /// </summary>
    public static bool MergeEntryForm(
        SeriesGlossary glossary,
        string category,
        string parentSourceName,
        string formKey,
        string formSource,
        string targetLocale,
        string localizedValue,
        string provenance)
    {
        if (string.IsNullOrWhiteSpace(parentSourceName)
            || string.IsNullOrWhiteSpace(formSource)
            || string.IsNullOrWhiteSpace(targetLocale)
            || string.IsNullOrWhiteSpace(localizedValue))
        {
            return false;
        }

        var entry = FindOrCreateEntry(glossary, category, parentSourceName);
        var slug = MakeEntitySlug(string.IsNullOrWhiteSpace(formKey) ? formSource : formKey);

        var form = entry.Forms.FirstOrDefault(f =>
            string.Equals(f.Key, slug, StringComparison.OrdinalIgnoreCase)
            || string.Equals(f.Source, formSource.Trim(), StringComparison.OrdinalIgnoreCase));

        var created = false;
        if (form is null)
        {
            form = new GlossaryForm
            {
                Key = slug,
                Source = formSource.Trim()
            };
            entry.Forms.Add(form);
            created = true;
        }

        if (!entry.Aliases.Any(a => string.Equals(a, form.Source, StringComparison.OrdinalIgnoreCase))
            && !string.Equals(entry.SourceName, form.Source, StringComparison.OrdinalIgnoreCase))
        {
            entry.Aliases.Add(form.Source);
        }

        var existingProv = form.Provenance.TryGetValue(targetLocale, out var p) ? p : null;
        if (GlossaryProvenance.Rank(existingProv) > GlossaryProvenance.Rank(provenance))
        {
            return created;
        }

        var trimmedVal = localizedValue.Trim();
        var changed = created
            || !form.Values.TryGetValue(targetLocale, out var oldVal)
            || !string.Equals(oldVal, trimmedVal, StringComparison.Ordinal)
            || !string.Equals(existingProv, provenance, StringComparison.OrdinalIgnoreCase);

        form.Values[targetLocale] = trimmedVal;
        form.Provenance[targetLocale] = provenance;
        return changed;
    }

    internal static GlossaryEntry FindOrCreateEntry(SeriesGlossary glossary, string category, string sourceName, string? notes = null)
    {
        var normSource = sourceName.Trim();
        var slug = MakeEntitySlug(normSource);

        var existing = glossary.Entries.FirstOrDefault(e =>
            string.Equals(e.Id, slug, StringComparison.OrdinalIgnoreCase)
            || string.Equals(e.SourceName, normSource, StringComparison.OrdinalIgnoreCase)
            || e.Aliases.Any(a => string.Equals(a, normSource, StringComparison.OrdinalIgnoreCase)));

        if (existing is not null)
        {
            if (!string.IsNullOrWhiteSpace(notes) && string.IsNullOrWhiteSpace(existing.Notes))
            {
                existing.Notes = notes.Trim();
            }

            return existing;
        }

        var created = new GlossaryEntry
        {
            Id = slug,
            Category = string.IsNullOrWhiteSpace(category) ? "term" : category.Trim().ToLowerInvariant(),
            SourceName = normSource,
            Notes = notes?.Trim() ?? string.Empty
        };

        glossary.Entries.Add(created);
        return created;
    }

    private static bool EnsureEntryExists(SeriesGlossary glossary, string category, string sourceName, string actorNotes)
    {
        var before = glossary.Entries.Count;
        FindOrCreateEntry(glossary, category, sourceName, actorNotes);
        return glossary.Entries.Count != before;
    }

    private async Task<WikiCastResult?> TryFetchWikipediaCastAsync(
        MediaStoryContext context,
        TargetProfile profile,
        CancellationToken cancellationToken)
    {
        try
        {
            var sitelinkTitle = await ResolveWikipediaSitelinkFromWikidataAsync(context, profile.WikipediaSite, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(sitelinkTitle))
            {
                return null;
            }

            var langHost = profile.WikipediaSite.EndsWith("wiki", StringComparison.OrdinalIgnoreCase)
                ? profile.WikipediaSite[..^4]
                : "en";

            var variantParam = string.IsNullOrWhiteSpace(profile.WikipediaVariant)
                ? string.Empty
                : $"&variant={Uri.EscapeDataString(profile.WikipediaVariant)}";

            var sectionsUrl = $"https://{langHost}.wikipedia.org/w/api.php?action=parse&format=json&prop=sections&page={Uri.EscapeDataString(sitelinkTitle)}{variantParam}";
            using var secResp = await _httpClient.GetAsync(sectionsUrl, cancellationToken).ConfigureAwait(false);
            if (!secResp.IsSuccessStatusCode)
            {
                return null;
            }

            using var secDoc = JsonDocument.Parse(await secResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            if (!secDoc.RootElement.TryGetProperty("parse", out var parseEl)
                || !parseEl.TryGetProperty("sections", out var sectionsEl))
            {
                return null;
            }

            string? castSectionIndex = null;
            foreach (var sec in sectionsEl.EnumerateArray())
            {
                var line = sec.TryGetProperty("line", out var l) ? l.GetString() ?? string.Empty : string.Empty;
                if (IsCastSectionHeading(line))
                {
                    castSectionIndex = sec.TryGetProperty("index", out var idx) ? idx.GetString() : null;
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(castSectionIndex))
            {
                return new WikiCastResult(sitelinkTitle, [], []);
            }

            var textUrl = $"https://{langHost}.wikipedia.org/w/api.php?action=parse&format=json&prop=text&section={Uri.EscapeDataString(castSectionIndex)}&page={Uri.EscapeDataString(sitelinkTitle)}{variantParam}";
            using var txtResp = await _httpClient.GetAsync(textUrl, cancellationToken).ConfigureAwait(false);
            if (!txtResp.IsSuccessStatusCode)
            {
                return null;
            }

            using var txtDoc = JsonDocument.Parse(await txtResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            var html = txtDoc.RootElement.GetProperty("parse").GetProperty("text").GetProperty("*").GetString() ?? string.Empty;
            var plain = System.Net.WebUtility.HtmlDecode(HtmlTagStripRegex.Replace(html, "\n"));

            var mappings = ExtractWikiCharacterMappings(plain, context.CastRoles);
            var candidateNames = mappings.Select(m => m.Source).Concat(mappings.Select(m => m.Localized)).Distinct().ToList();
            return new WikiCastResult(sitelinkTitle, mappings, candidateNames);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Wikipedia lookup skipped for {ShowTitle}", context.ShowTitle);
            return null;
        }
    }

    private async Task<string?> ResolveWikipediaSitelinkFromWikidataAsync(
        MediaStoryContext context,
        string wikipediaSite,
        CancellationToken cancellationToken)
    {
        var clauses = new List<string>();
        if (context.ProviderIds.TryGetValue("Imdb", out var imdb) && !string.IsNullOrWhiteSpace(imdb))
        {
            clauses.Add($"{{ ?item wdt:P345 \"{EscapeSparql(imdb.Trim())}\" . }}");
        }

        if (context.ProviderIds.TryGetValue("Tmdb", out var tmdb) && !string.IsNullOrWhiteSpace(tmdb))
        {
            var prop = context.IsMovie ? "P4947" : "P4983";
            clauses.Add($"{{ ?item wdt:{prop} \"{EscapeSparql(tmdb.Trim())}\" . }}");
        }

        if (clauses.Count == 0)
        {
            return null;
        }

        var langHost = wikipediaSite.EndsWith("wiki", StringComparison.OrdinalIgnoreCase)
            ? wikipediaSite[..^4]
            : "en";

        var sparql = $"SELECT ?title WHERE {{ {string.Join(" UNION ", clauses)} ?article schema:about ?item ; schema:isPartOf <https://{langHost}.wikipedia.org/> ; schema:name ?title . }} LIMIT 1";
        var url = "https://query.wikidata.org/sparql?format=json&query=" + Uri.EscapeDataString(sparql);

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/sparql-results+json"));

        using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return null;
        }

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        var bindings = doc.RootElement.GetProperty("results").GetProperty("bindings");
        if (bindings.GetArrayLength() == 0)
        {
            return null;
        }

        return bindings[0].GetProperty("title").GetProperty("value").GetString();
    }

    private async Task<TmdbEnrichmentResult?> TryFetchTmdbAsync(
        MediaStoryContext context,
        TargetProfile profile,
        PluginConfiguration config,
        CancellationToken cancellationToken)
    {
        if (!context.ProviderIds.TryGetValue("Tmdb", out var tmdbId) || string.IsNullOrWhiteSpace(tmdbId))
        {
            return null;
        }

        try
        {
            var mediaType = context.IsMovie ? "movie" : "tv";
            var langChain = new List<string>();
            if (!string.IsNullOrWhiteSpace(profile.TmdbLanguage))
            {
                langChain.Add(profile.TmdbLanguage.Trim());
            }

            if (config.TmdbFallbackLanguages is { Length: > 0 })
            {
                langChain.AddRange(config.TmdbFallbackLanguages.Where(l => !string.IsNullOrWhiteSpace(l)));
            }

            if (langChain.Count == 0)
            {
                langChain.Add("en-US");
            }

            var primaryLang = langChain[0];
            var detailsUrl = $"https://api.themoviedb.org/3/{mediaType}/{Uri.EscapeDataString(tmdbId.Trim())}?language={Uri.EscapeDataString(primaryLang)}";
            using var detailsDoc = await SendTmdbGetAsync(detailsUrl, config.TmdbApiKey, cancellationToken).ConfigureAwait(false);
            if (detailsDoc is null)
            {
                return null;
            }

            var root = detailsDoc.RootElement;
            var localizedTitle = root.TryGetProperty(context.IsMovie ? "title" : "name", out var tEl) ? tEl.GetString() : null;
            var originalTitle = root.TryGetProperty(context.IsMovie ? "original_title" : "original_name", out var oEl) ? oEl.GetString() : null;
            string? collectionId = null;
            if (context.IsMovie
                && root.TryGetProperty("belongs_to_collection", out var colEl)
                && colEl.ValueKind == JsonValueKind.Object
                && colEl.TryGetProperty("id", out var cidEl)
                && cidEl.TryGetInt64(out var cid))
            {
                collectionId = cid.ToString(CultureInfo.InvariantCulture);
            }

            var creditsPath = context.IsMovie ? "credits" : "aggregate_credits";
            var creditsUrl = $"https://api.themoviedb.org/3/{mediaType}/{Uri.EscapeDataString(tmdbId.Trim())}/{creditsPath}?language={Uri.EscapeDataString(primaryLang)}";
            using var creditsDoc = await SendTmdbGetAsync(creditsUrl, config.TmdbApiKey, cancellationToken).ConfigureAwait(false);

            var mappings = new List<(string Source, string Localized)>();
            var names = new List<string>();
            if (creditsDoc is not null && creditsDoc.RootElement.TryGetProperty("cast", out var castEl))
            {
                foreach (var member in castEl.EnumerateArray().Take(40))
                {
                    var actorName = member.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? string.Empty : string.Empty;
                    if (!string.IsNullOrWhiteSpace(actorName))
                    {
                        names.Add(actorName);
                    }

                    string? roleName = null;
                    if (member.TryGetProperty("character", out var chEl))
                    {
                        roleName = chEl.GetString();
                    }
                    else if (member.TryGetProperty("roles", out var rolesEl) && rolesEl.ValueKind == JsonValueKind.Array && rolesEl.GetArrayLength() > 0)
                    {
                        roleName = rolesEl[0].TryGetProperty("character", out var rcEl) ? rcEl.GetString() : null;
                    }

                    var cleaned = CleanCharacterRole(roleName);
                    if (!string.IsNullOrWhiteSpace(cleaned))
                    {
                        names.Add(cleaned);
                        // Pair against Jellyfin cast by actor name when available.
                        var jfRole = context.CastRoles
                            .FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.Actor)
                                && r.Actor.Equals(actorName, StringComparison.OrdinalIgnoreCase)).Role;

                        var sourceRole = CleanCharacterRole(jfRole);
                        if (!string.IsNullOrWhiteSpace(sourceRole) && !string.Equals(sourceRole, cleaned, StringComparison.OrdinalIgnoreCase))
                        {
                            mappings.Add((sourceRole, cleaned));
                        }
                    }
                }
            }

            return new TmdbEnrichmentResult(localizedTitle, originalTitle, collectionId, mappings, names);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "TMDb lookup skipped for {ShowTitle}", context.ShowTitle);
            return null;
        }
    }

    private async Task<JsonDocument?> SendTmdbGetAsync(string url, string apiKey, CancellationToken cancellationToken)
    {
        var trimmedKey = apiKey.Trim();
        var isBearer = trimmedKey.Length > 40 || trimmedKey.Contains('.', StringComparison.Ordinal);
        var fullUrl = isBearer ? url : $"{url}&api_key={Uri.EscapeDataString(trimmedKey)}";

        using var req = new HttpRequestMessage(HttpMethod.Get, fullUrl);
        if (isBearer)
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", trimmedKey);
        }

        using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return null;
        }

        var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonDocument.Parse(body);
    }

    private BoxSet? FindContainingBoxSet(BaseItem movie)
    {
        try
        {
            var boxSets = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = [BaseItemKind.BoxSet],
                Recursive = true
            });

            foreach (var candidate in boxSets.OfType<BoxSet>())
            {
                var linked = candidate.LinkedChildren;
                if (linked is not null && linked.Any(c => c.ItemId == movie.Id))
                {
                    return candidate;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not inspect BoxSet memberships for movie {ItemId}", movie.Id);
        }

        return null;
    }

    private static string ComputeSeriesKey(MediaStoryContext context, BaseItem scopeItem)
    {
        if (!string.IsNullOrWhiteSpace(context.CollectionKey))
        {
            return context.CollectionKey;
        }

        if (context.ProviderIds.TryGetValue("Imdb", out var imdb) && !string.IsNullOrWhiteSpace(imdb))
        {
            return PluginDataStore.SanitizeFileName($"imdb_{imdb.Trim().ToLowerInvariant()}");
        }

        if (context.ProviderIds.TryGetValue("Tmdb", out var tmdb) && !string.IsNullOrWhiteSpace(tmdb))
        {
            var prefix = context.IsMovie ? "tmdb_movie" : "tmdb_tv";
            return PluginDataStore.SanitizeFileName($"{prefix}_{tmdb.Trim()}");
        }

        return context.IsMovie
            ? $"jf_item_{scopeItem.Id:N}"
            : $"jf_series_{scopeItem.Id:N}";
    }

    internal static List<(string Source, string Localized)> ExtractWikiCharacterMappings(
        string plainText,
        List<(string Role, string Actor)> jfCastRoles)
    {
        var results = new List<(string Source, string Localized)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawLine in plainText.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length < 4 || line.Length > 300)
            {
                continue;
            }

            // Match patterns like "莎拉·陳（Sarah Chen）" or "Sarah Chen (莎拉·陳)".
            foreach (Match m in CharacterLineRegex.Matches(line))
            {
                var left = m.Groups["left"].Value.Trim();
                var right = m.Groups["right"].Value.Trim();
                if (left.Length < 2 || right.Length < 2)
                {
                    continue;
                }

                // Determine which side matches a known Jellyfin character role.
                var matchedRole = jfCastRoles
                    .Select(r => CleanCharacterRole(r.Role))
                    .FirstOrDefault(r => !string.IsNullOrWhiteSpace(r)
                        && (r.Equals(right, StringComparison.OrdinalIgnoreCase)
                            || r.Equals(left, StringComparison.OrdinalIgnoreCase)));

                if (!string.IsNullOrWhiteSpace(matchedRole))
                {
                    var localized = matchedRole.Equals(right, StringComparison.OrdinalIgnoreCase) ? left : right;
                    if (!string.Equals(matchedRole, localized, StringComparison.OrdinalIgnoreCase) && seen.Add(matchedRole))
                    {
                        results.Add((matchedRole, localized));
                    }
                }
            }
        }

        return results;
    }

    private static bool IsCastSectionHeading(string heading)
    {
        var h = heading.ToLowerInvariant();
        return h.Contains("cast", StringComparison.Ordinal)
            || h.Contains("character", StringComparison.Ordinal)
            || h.Contains("演員", StringComparison.Ordinal)
            || h.Contains("演员", StringComparison.Ordinal)
            || h.Contains("角色", StringComparison.Ordinal)
            || h.Contains("登場人物", StringComparison.Ordinal)
            || h.Contains("人物", StringComparison.Ordinal)
            || h.Contains("reparto", StringComparison.Ordinal)
            || h.Contains("distribution", StringComparison.Ordinal);
    }

    public static string MakeEntitySlug(string name)
    {
        var cleaned = CleanCharacterRole(name).ToLowerInvariant();
        var chars = new List<char>(cleaned.Length);
        var prevUnderscore = false;
        foreach (var ch in cleaned)
        {
            if (char.IsLetterOrDigit(ch))
            {
                chars.Add(ch);
                prevUnderscore = false;
            }
            else if (!prevUnderscore && chars.Count > 0)
            {
                chars.Add('_');
                prevUnderscore = true;
            }
        }

        var slug = new string(chars.ToArray()).Trim('_');
        return string.IsNullOrEmpty(slug) ? "entity_" + Math.Abs(name.GetHashCode(StringComparison.Ordinal)) : slug;
    }

    internal static string CleanCharacterRole(string? role)
    {
        if (string.IsNullOrWhiteSpace(role))
        {
            return string.Empty;
        }

        var cleaned = role.Split(['/', '('])[0].Trim();
        return cleaned;
    }

    private static HashSet<string> TokenizeForMatch(string text)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(text))
        {
            return set;
        }

        foreach (var token in text.Split([' ', ':', '-', '_', '/', '(', ')', '·', '・', '（', '）'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.Length >= 2)
            {
                set.Add(token);
            }
        }

        return set;
    }

    private static void CopyProviderIds(Dictionary<string, string>? source, Dictionary<string, string> target)
    {
        if (source is null)
        {
            return;
        }

        foreach (var kv in source)
        {
            if (!string.IsNullOrWhiteSpace(kv.Value))
            {
                target[kv.Key] = kv.Value;
            }
        }
    }

    private static string EscapeSparql(string s) => s.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

    private sealed record WikiCastResult(string PageTitle, List<(string Source, string Localized)> CharacterMappings, List<string> CandidateNames);
    private sealed record TmdbEnrichmentResult(string? LocalizedTitle, string? OriginalTitle, string? CollectionId, List<(string Source, string Localized)> CharacterMappings, List<string> CharacterNames);

    [GeneratedRegex(@"(?<left>[^\n\r()（）,，;；:：]{2,32})\s*[（(]\s*(?<right>[^\n\r()（）,，;；:：]{2,40})\s*[）)]", RegexOptions.CultureInvariant)]
    private static partial Regex CreateCharacterLineRegex();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.CultureInvariant)]
    private static partial Regex CreateHtmlTagStripRegex();
}
