using System.Globalization;
using System.Net.Mime;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.SubtitleTranslator.Configuration;
using Jellyfin.Plugin.SubtitleTranslator.Models;
using Jellyfin.Plugin.SubtitleTranslator.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.SubtitleTranslator.Api;

public sealed class TestLlmRequest
{
    public string BaseUrl { get; set; } = string.Empty;
    public string? ApiKey { get; set; }
    public string Model { get; set; } = string.Empty;
    public int TimeoutSeconds { get; set; } = 30;
}

public sealed class ListLlmModelsRequest
{
    public string BaseUrl { get; set; } = string.Empty;
    public string? ApiKey { get; set; }
    public int TimeoutSeconds { get; set; } = 20;
}

public sealed class EnqueueTranslationRequest
{
    public Guid ItemId { get; set; }
    public List<string> ProfileIds { get; set; } = [];
    public bool ForceRetranslate { get; set; }
}

public sealed class ExportSidecarRequest
{
    public Guid ItemId { get; set; }
    public string ProfileId { get; set; } = string.Empty;
}

public sealed class ResyncTimingsRequest
{
    public Guid ItemId { get; set; }
    public bool Force { get; set; }
}

public sealed class SaveGlossaryRequest
{
    public string DisplayTitle { get; set; } = string.Empty;
    public string ToneNotes { get; set; } = string.Empty;
    public List<GlossaryEntry> Entries { get; set; } = [];
}

/// <summary>
/// Admin REST API powering the Context-Aware Subtitle Translator Dashboard UI.
/// </summary>
[ApiController]
[Route("Plugins/SubtitleTranslator")]
[Authorize(Policy = "RequiresElevation")]
public class SubtitleTranslatorController : ControllerBase
{
    private static readonly JsonSerializerOptions CamelJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly ILibraryManager _libraryManager;
    private readonly PluginDataStore _store;
    private readonly ILlmChatClient _llmClient;
    private readonly TranslationJobQueueService _jobQueue;
    private readonly TranslationPipelineService _pipeline;
    private readonly SubtitleMaterializer _materializer;
    private readonly SourceTimingResyncService _resyncService;

    public SubtitleTranslatorController(
        ILibraryManager libraryManager,
        PluginDataStore store,
        ILlmChatClient llmClient,
        TranslationJobQueueService jobQueue,
        TranslationPipelineService pipeline,
        SubtitleMaterializer materializer,
        SourceTimingResyncService resyncService)
    {
        _libraryManager = libraryManager;
        _store = store;
        _llmClient = llmClient;
        _jobQueue = jobQueue;
        _pipeline = pipeline;
        _materializer = materializer;
        _resyncService = resyncService;
    }

    [HttpGet("status")]
    [Produces(MediaTypeNames.Application.Json)]
    public IActionResult GetStatus()
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var jobs = _jobQueue.GetJobs();
        var glossaries = _store.ListGlossaries();
        var providerUsage = _store.GetProviderUsage(config.LlmBaseUrl);

        return CamelOk(new
        {
            enabled = config.Enabled,
            activeProfiles = config.TargetProfiles.Count(p => p.Enabled),
            totalProfiles = config.TargetProfiles.Length,
            glossaryCount = glossaries.Count,
            queuedJobs = jobs.Count(j => j.Status == TranslationJobStatus.Queued),
            runningJobs = jobs.Count(j => j.Status == TranslationJobStatus.Running),
            failedJobs = jobs.Count(j => j.Status == TranslationJobStatus.Failed),
            warningJobs = jobs.Count(j => j.Status == TranslationJobStatus.CompletedWithWarnings),
            providerUsage
        });
    }

    [HttpPost("usage/reset")]
    [Produces(MediaTypeNames.Application.Json)]
    public IActionResult ResetProviderUsage()
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var fresh = _store.ResetProviderUsage(config.LlmBaseUrl);
        return CamelOk(fresh);
    }

    [HttpGet("defaults")]
    [Produces(MediaTypeNames.Application.Json)]
    public IActionResult GetBuiltInDefaults()
    {
        return Ok(new
        {
            temperature = TranslationDefaults.Temperature,
            sceneWindowSize = TranslationDefaults.SceneWindowSize,
            sceneContextOverlap = TranslationDefaults.SceneContextOverlap,
            pass1SampleLines = TranslationDefaults.Pass1SampleLines,
            pass1GlossaryCap = TranslationDefaults.Pass1GlossaryCap,
            pass2GlossaryCap = TranslationDefaults.Pass2GlossaryCap,
            pass1SystemPrompt = TranslationDefaults.Pass1SystemPrompt,
            pass2SystemPrompt = TranslationDefaults.Pass2SystemPrompt,
            presets = TargetProfile.CreatePresetCatalog()
        });
    }

    [HttpPost("llm/test")]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<IActionResult> TestLlmConnection([FromBody] TestLlmRequest request, CancellationToken cancellationToken)
    {
        if (request is null)
        {
            return BadRequest(new { success = false, message = "Request body is required." });
        }

        var (success, message, modelEcho) = await _llmClient.TestConnectionAsync(
            request.BaseUrl,
            request.ApiKey,
            request.Model,
            request.TimeoutSeconds <= 0 ? 30 : request.TimeoutSeconds,
            cancellationToken).ConfigureAwait(false);

        return Ok(new { success, message, modelEcho });
    }

    [HttpPost("llm/models")]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<IActionResult> ListLlmModels([FromBody] ListLlmModelsRequest request, CancellationToken cancellationToken)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.BaseUrl))
        {
            return BadRequest(new { success = false, models = Array.Empty<string>(), message = "Base URL is required." });
        }

        var (success, models, message) = await _llmClient.ListModelsAsync(
            request.BaseUrl,
            request.ApiKey,
            request.TimeoutSeconds <= 0 ? 20 : request.TimeoutSeconds,
            cancellationToken).ConfigureAwait(false);

        return CamelOk(new { success, models, message });
    }

    [HttpGet("libraries")]
    [Produces(MediaTypeNames.Application.Json)]
    public IActionResult GetLibraries()
    {
        var folders = _libraryManager.GetVirtualFolders()
            .Select(f => new
            {
                id = f.ItemId,
                name = f.Name,
                collectionType = f.CollectionType?.ToString() ?? string.Empty
            })
            .ToList();

        return Ok(folders);
    }

    [HttpGet("items")]
    [Produces(MediaTypeNames.Application.Json)]
    public IActionResult BrowseItems([FromQuery] string? query, [FromQuery] string? parentId, [FromQuery] int limit = 40)
    {
        var queryObj = new InternalItemsQuery
        {
            Recursive = true,
            Limit = Math.Clamp(limit, 1, 100),
            IncludeItemTypes = [BaseItemKind.Series, BaseItemKind.Season, BaseItemKind.Episode, BaseItemKind.Movie]
        };

        if (!string.IsNullOrWhiteSpace(query))
        {
            queryObj.SearchTerm = query.Trim();
        }

        if (Guid.TryParse(parentId, out var parsedParent) && parsedParent != Guid.Empty)
        {
            queryObj.AncestorIds = [parsedParent];
        }

        var items = _libraryManager.GetItemList(queryObj);
        var payload = items.Select(item =>
        {
            var irs = item is Movie or Episode ? _store.ListItemIrs(item.Id) : [];
            return new
            {
                id = item.Id.ToString("N", CultureInfo.InvariantCulture),
                name = item.Name,
                type = item.GetBaseItemKind().ToString(),
                seriesName = item is Episode ep ? ep.SeriesName : (item is Season s ? s.SeriesName : null),
                seasonNumber = item is Episode ep2 ? ep2.ParentIndexNumber : (item is Season s2 ? s2.IndexNumber : null),
                episodeNumber = item is Episode ep3 ? ep3.IndexNumber : null,
                year = item.ProductionYear,
                translatedTemplates = irs.Select(ir => ir.TemplateKey).ToList(),
                hasWarnings = irs.Any(ir => ir.Warnings.Count > 0)
            };
        }).ToList();

        return Ok(payload);
    }

    [HttpGet("jobs")]
    [Produces(MediaTypeNames.Application.Json)]
    public IActionResult GetJobs()
    {
        return CamelOk(_jobQueue.GetJobs());
    }

    [HttpPost("jobs/enqueue")]
    [Produces(MediaTypeNames.Application.Json)]
    public IActionResult Enqueue([FromBody] EnqueueTranslationRequest request)
    {
        if (request is null || request.ItemId == Guid.Empty)
        {
            return BadRequest(new { message = "A valid itemId is required." });
        }

        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var profileIds = request.ProfileIds is { Count: > 0 }
            ? request.ProfileIds
            : config.TargetProfiles.Where(p => p.Enabled).Select(p => p.Id).ToList();

        if (profileIds.Count == 0)
        {
            return BadRequest(new { message = "Select or enable at least one target profile." });
        }

        var jobs = _jobQueue.EnqueueItemOrContainer(
            request.ItemId,
            profileIds,
            triggerSource: "dashboard",
            priority: 5,
            forceRetranslate: request.ForceRetranslate);

        return CamelOk(new { enqueuedCount = jobs.Count, jobs });
    }

    [HttpPost("jobs/{jobId}/retry")]
    [Produces(MediaTypeNames.Application.Json)]
    public IActionResult RetryJob(string jobId)
    {
        return _jobQueue.RetryJob(jobId) ? Ok(new { retried = true }) : NotFound(new { message = "Job not found or currently running." });
    }

    [HttpPost("jobs/{jobId}/cancel")]
    [Produces(MediaTypeNames.Application.Json)]
    public IActionResult CancelJob(string jobId)
    {
        return _jobQueue.CancelJob(jobId) ? Ok(new { cancelled = true }) : NotFound(new { message = "Job not found or already finished." });
    }

    [HttpPost("jobs/clear")]
    [Produces(MediaTypeNames.Application.Json)]
    public IActionResult ClearFinishedJobs()
    {
        var cleared = _jobQueue.ClearFinishedJobs();
        return Ok(new { cleared });
    }

    [HttpPost("export")]
    [Produces(MediaTypeNames.Application.Json)]
    public IActionResult ExportSidecar([FromBody] ExportSidecarRequest request)
    {
        if (request is null || request.ItemId == Guid.Empty || string.IsNullOrWhiteSpace(request.ProfileId))
        {
            return BadRequest(new { message = "itemId and profileId are required." });
        }

        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var profile = config.TargetProfiles.FirstOrDefault(p =>
            string.Equals(p.Id, request.ProfileId, StringComparison.OrdinalIgnoreCase));

        if (profile is null)
        {
            return NotFound(new { message = $"Profile '{request.ProfileId}' was not found." });
        }

        try
        {
            var ir = _store.LoadIr(request.ItemId, profile.GetTemplateKey());
            if (ir is not null)
            {
                _resyncService.EnsureUpToDate(ir, config);
            }

            var path = _pipeline.ExportSidecarSrt(request.ItemId, profile, config.EnableDiskCache);
            return Ok(new { exportedPath = path });
        }
        catch (Exception ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    [HttpGet("regional-terms")]
    [Produces(MediaTypeNames.Application.Json)]
    public IActionResult GetRegionalTerms()
    {
        return CamelOk(_store.LoadRegionalTerms());
    }

    [HttpPut("regional-terms")]
    [Produces(MediaTypeNames.Application.Json)]
    public IActionResult SaveRegionalTerms([FromBody] RegionalTermTable table)
    {
        if (table is null)
        {
            return BadRequest(new { message = "Regional term table is required." });
        }

        foreach (var entry in table.Terms)
        {
            if (string.IsNullOrWhiteSpace(entry.Id))
            {
                entry.Id = Guid.NewGuid().ToString("N")[..8];
            }
        }

        _store.SaveRegionalTerms(table);
        _materializer.ClearAllCaches();
        return CamelOk(table);
    }

    [HttpGet("glossaries")]
    [Produces(MediaTypeNames.Application.Json)]
    public IActionResult ListGlossaries()
    {
        var glossaries = _store.ListGlossaries()
            .Select(g => new
            {
                seriesKey = g.SeriesKey,
                displayTitle = string.IsNullOrWhiteSpace(g.DisplayTitle) ? g.SeriesKey : g.DisplayTitle,
                entryCount = g.Entries.Count,
                version = g.Version,
                updatedAtUtc = g.UpdatedAtUtc
            })
            .ToList();

        return Ok(glossaries);
    }

    [HttpGet("glossaries/{seriesKey}")]
    [Produces(MediaTypeNames.Application.Json)]
    public IActionResult GetGlossary(string seriesKey)
    {
        var glossary = _store.LoadGlossary(seriesKey);
        if (glossary is null)
        {
            return NotFound(new { message = $"Glossary '{seriesKey}' was not found." });
        }

        var relatedIrs = _store.ListAllIrsForSeries(seriesKey)
            .Select(ir =>
            {
                var item = _libraryManager.GetItemById(ir.ItemId);
                return new
                {
                    itemId = ir.ItemId.ToString("N", CultureInfo.InvariantCulture),
                    title = item is Episode ep
                        ? $"S{ep.ParentIndexNumber ?? 0:00}E{ep.IndexNumber ?? 0:00} - {ep.Name}"
                        : (item?.Name ?? ir.ItemId.ToString("N", CultureInfo.InvariantCulture)),
                    templateKey = ir.TemplateKey,
                    cueCount = ir.Cues.Count,
                    warnings = ir.Warnings
                };
            })
            .ToList();

        return CamelOk(new { glossary, episodes = relatedIrs });
    }

    [HttpPut("glossaries/{seriesKey}")]
    [Produces(MediaTypeNames.Application.Json)]
    public IActionResult SaveGlossary(string seriesKey, [FromBody] SaveGlossaryRequest request)
    {
        if (request is null)
        {
            return BadRequest(new { message = "Glossary payload is required." });
        }

        var glossary = _store.LoadOrCreateGlossary(seriesKey, request.DisplayTitle);
        if (!string.IsNullOrWhiteSpace(request.DisplayTitle))
        {
            glossary.DisplayTitle = request.DisplayTitle.Trim();
        }

        glossary.ToneNotes = request.ToneNotes?.Trim() ?? string.Empty;

        // Preserve existing entries' provenance except where edited; mark any modified or new locale value as "user" override.
        var previousById = glossary.Entries.ToDictionary(e => e.Id, StringComparer.OrdinalIgnoreCase);
        var updatedEntries = new List<GlossaryEntry>();

        foreach (var incoming in request.Entries)
        {
            if (string.IsNullOrWhiteSpace(incoming.SourceName))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(incoming.Id))
            {
                incoming.Id = MetadataEnrichmentService.MakeEntitySlug(incoming.SourceName);
            }

            if (string.IsNullOrWhiteSpace(incoming.Category))
            {
                incoming.Category = "term";
            }

            previousById.TryGetValue(incoming.Id, out var prev);
            foreach (var kv in incoming.Values)
            {
                if (string.IsNullOrWhiteSpace(kv.Value))
                {
                    continue;
                }

                var changed = prev is null
                    || !prev.Values.TryGetValue(kv.Key, out var oldVal)
                    || !string.Equals(oldVal, kv.Value, StringComparison.Ordinal);

                if (changed || !incoming.Provenance.ContainsKey(kv.Key))
                {
                    incoming.Provenance[kv.Key] = GlossaryProvenance.User;
                }
            }

            foreach (var form in incoming.Forms)
            {
                if (string.IsNullOrWhiteSpace(form.Key) && !string.IsNullOrWhiteSpace(form.Source))
                {
                    form.Key = MetadataEnrichmentService.MakeEntitySlug(form.Source);
                }

                var prevForm = prev?.Forms.FirstOrDefault(f =>
                    string.Equals(f.Key, form.Key, StringComparison.OrdinalIgnoreCase));

                foreach (var kv in form.Values)
                {
                    if (string.IsNullOrWhiteSpace(kv.Value))
                    {
                        continue;
                    }

                    var changed = prevForm is null
                        || !prevForm.Values.TryGetValue(kv.Key, out var oldFormVal)
                        || !string.Equals(oldFormVal, kv.Value, StringComparison.Ordinal);

                    if (changed || !form.Provenance.ContainsKey(kv.Key))
                    {
                        form.Provenance[kv.Key] = GlossaryProvenance.User;
                    }
                }
            }

            updatedEntries.Add(incoming);
        }

        glossary.Entries = updatedEntries;
        _store.SaveGlossary(glossary);
        var cleared = _materializer.ClearAllCaches();

        return CamelOk(new { glossary, invalidatedCacheEntries = cleared });
    }

    [HttpGet("preview")]
    [Produces(MediaTypeNames.Application.Json)]
    public IActionResult PreviewMaterializedCues(
        [FromQuery] Guid itemId,
        [FromQuery] string profileId,
        [FromQuery] int limit = 60,
        [FromQuery] int offset = 0,
        [FromQuery] string? query = null)
    {
        if (itemId == Guid.Empty || string.IsNullOrWhiteSpace(profileId))
        {
            return BadRequest(new { message = "itemId and profileId are required." });
        }

        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var profile = config.TargetProfiles.FirstOrDefault(p =>
            string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase));

        if (profile is null)
        {
            return NotFound(new { message = $"Profile '{profileId}' was not found." });
        }

        var ir = _store.LoadIr(itemId, profile.GetTemplateKey());
        if (ir is null)
        {
            return NotFound(new { message = "No translated template exists for this item and profile yet." });
        }

        _resyncService.EnsureUpToDate(ir, config);

        var materialized = _materializer.MaterializeCues(ir, profile);
        var allRows = materialized.Select((m, idx) =>
        {
            var rawCue = ir.Cues[idx];
            var matText = profile.StripSdhCues ? SubtitleRenderer.StripSdhAnnotations(m.TargetText) : m.TargetText;
            return new
            {
                index = m.Index,
                startMs = m.StartMs,
                endMs = m.EndMs,
                sourceText = m.SourceText,
                tokenizedText = rawCue.TokenizedText,
                materializedText = matText,
                hasFallbackWarning = rawCue.HasFallbackWarning
            };
        });

        var q = query?.Trim();
        if (!string.IsNullOrEmpty(q))
        {
            allRows = allRows.Where(r =>
                r.sourceText.Contains(q, StringComparison.OrdinalIgnoreCase)
                || r.materializedText.Contains(q, StringComparison.OrdinalIgnoreCase)
                || r.tokenizedText.Contains(q, StringComparison.OrdinalIgnoreCase)
                || r.index.ToString(CultureInfo.InvariantCulture) == q);
        }

        var filteredList = allRows.ToList();
        var skip = Math.Max(0, offset);
        var take = Math.Clamp(limit, 1, 500);
        var rows = filteredList.Skip(skip).Take(take).ToList();

        return Ok(new
        {
            itemId = itemId.ToString("N", CultureInfo.InvariantCulture),
            profileId = profile.Id,
            templateKey = ir.TemplateKey,
            totalCues = ir.Cues.Count,
            matchedCues = filteredList.Count,
            offset = skip,
            warnings = ir.Warnings,
            cues = rows
        });
    }

    [HttpPost("resync-timings")]
    [Produces(MediaTypeNames.Application.Json)]
    public IActionResult ResyncTimings([FromBody] ResyncTimingsRequest request)
    {
        if (request is null || request.ItemId == Guid.Empty)
        {
            return BadRequest(new { message = "A valid itemId is required." });
        }

        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var item = _libraryManager.GetItemById(request.ItemId);
        var itemIds = new List<Guid>();
        if (item is Series or Season)
        {
            var children = _libraryManager.GetItemList(new InternalItemsQuery
            {
                AncestorIds = [request.ItemId],
                IncludeItemTypes = [BaseItemKind.Episode],
                Recursive = true
            });
            itemIds.AddRange(children.Select(c => c.Id));
        }
        else
        {
            itemIds.Add(request.ItemId);
        }

        var results = new List<object>();
        var totalUpdatedCues = 0;
        var resyncedTemplates = 0;

        foreach (var id in itemIds)
        {
            foreach (var ir in _store.ListItemIrs(id))
            {
                var r = _resyncService.EnsureUpToDate(ir, config, forceParse: request.Force);
                totalUpdatedCues += r.UpdatedCues;
                if (r.Applied && r.UpdatedCues > 0)
                {
                    resyncedTemplates++;
                }

                results.Add(new
                {
                    itemId = id.ToString("N", CultureInfo.InvariantCulture),
                    templateKey = ir.TemplateKey,
                    applied = r.Applied,
                    updatedCues = r.UpdatedCues,
                    matchedCues = r.MatchedCues,
                    totalCues = r.TotalCues,
                    reason = r.Reason
                });
            }
        }

        return CamelOk(new
        {
            checkedTemplates = results.Count,
            resyncedTemplates,
            totalUpdatedCues,
            results
        });
    }

    [HttpPost("cache/clear")]
    [Produces(MediaTypeNames.Application.Json)]
    public IActionResult ClearCache()
    {
        var cleared = _materializer.ClearAllCaches();
        return Ok(new { cleared });
    }

    private ContentResult CamelOk(object payload) =>
        Content(JsonSerializer.Serialize(payload, CamelJsonOptions), MediaTypeNames.Application.Json);
}
