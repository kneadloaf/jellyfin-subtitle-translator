using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.SubtitleTranslator.Configuration;
using Jellyfin.Plugin.SubtitleTranslator.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubtitleTranslator.Services;

/// <summary>
/// Progress callback emitted by <see cref="TranslationPipelineService"/> during Pass 1 and Pass 2.
/// </summary>
public delegate void TranslationProgressCallback(string stage, int completedWindows, int totalWindows, LlmTokenUsage? usageSnapshot = null);

/// <summary>
/// Orchestrates the deterministic two-pass context-aware subtitle translation pipeline:
/// Pass 1 (Story Bible &amp; Series Delta Glossary) + Pass 2 (sequential overlapping scene windows
/// with prior translated tail, source lookahead, cue/placeholder validation, smaller-chunk retry,
/// plain-text warning fallback, and per-window checkpointing).
/// </summary>
public partial class TranslationPipelineService
{
    private const int MinChunkSize = 10;
    private static readonly Regex PlaceholderTokenRegex = CreatePlaceholderTokenRegex();
    private static readonly Regex BrokenBraceRegex = CreateBrokenBraceRegex();

    private readonly ILibraryManager _libraryManager;
    private readonly IMediaSourceManager _mediaSourceManager;
    private readonly ISubtitleEncoder _subtitleEncoder;
    private readonly MetadataEnrichmentService _metadataService;
    private readonly ILlmChatClient _llmClient;
    private readonly PluginDataStore _store;
    private readonly SubtitleMaterializer _materializer;
    private readonly ILogger<TranslationPipelineService> _logger;

    public TranslationPipelineService(
        ILibraryManager libraryManager,
        IMediaSourceManager mediaSourceManager,
        ISubtitleEncoder subtitleEncoder,
        MetadataEnrichmentService metadataService,
        ILlmChatClient llmClient,
        PluginDataStore store,
        SubtitleMaterializer materializer,
        ILogger<TranslationPipelineService> logger)
    {
        _libraryManager = libraryManager;
        _mediaSourceManager = mediaSourceManager;
        _subtitleEncoder = subtitleEncoder;
        _metadataService = metadataService;
        _llmClient = llmClient;
        _store = store;
        _materializer = materializer;
        _logger = logger;
    }

    /// <summary>
    /// Runs the full Pass 1 + Pass 2 translation pipeline for an item and target profile.
    /// </summary>
    public async Task<CanonicalSubtitleIr> TranslateItemAsync(
        Guid itemId,
        TargetProfile profile,
        PluginConfiguration config,
        bool forceRetranslate,
        TranslationProgressCallback? onProgress,
        CancellationToken cancellationToken)
    {
        var templateKey = profile.GetTemplateKey();
        if (!forceRetranslate)
        {
            var existingIr = _store.LoadIr(itemId, templateKey);
            if (existingIr is not null && existingIr.Cues.Count > 0)
            {
                // Still enrich glossary for the requested locale in case another swapGroup member anchored the IR.
                var existingItem = _libraryManager.GetItemById(itemId);
                if (existingItem is not null)
                {
                    var liveCtx = _metadataService.BuildLiveContext(existingItem);
                    await _metadataService.EnrichGlossaryAsync(liveCtx, profile, config, cancellationToken).ConfigureAwait(false);
                }

                onProgress?.Invoke("Completed (reused canonical template)", 1, 1);
                return existingIr;
            }
        }

        var item = _libraryManager.GetItemById(itemId)
            ?? throw new InvalidOperationException($"Jellyfin item {itemId} was not found.");

        var mediaSources = _mediaSourceManager.GetStaticMediaSources(item, false);
        var mediaSource = mediaSources.FirstOrDefault()
            ?? throw new InvalidOperationException($"Item '{item.Name}' has no media sources.");

        var context = _metadataService.BuildLiveContext(item);
        var seriesOverride = _store.GetSeriesOverride(
            item is MediaBrowser.Controller.Entities.TV.Episode ep && ep.SeriesId != Guid.Empty
                ? ep.SeriesId.ToString("N", CultureInfo.InvariantCulture)
                : null,
            item.Id.ToString("N", CultureInfo.InvariantCulture));

        var sourceStream = SourceTrackSelector.SelectBestSourceTrack(mediaSource.MediaStreams, config, seriesOverride)
            ?? throw new InvalidOperationException($"Item '{item.Name}' has no text subtitle tracks available for translation.");

        onProgress?.Invoke("Extracting source subtitles", 0, 1);
        var sourceFormat = NormalizeExtractorFormat(sourceStream.Codec);
        string rawSubtitles;
        await using (var subStream = await _subtitleEncoder.GetSubtitles(
            item,
            mediaSource.Id ?? itemId.ToString("N", CultureInfo.InvariantCulture),
            sourceStream.Index,
            sourceFormat,
            0,
            0,
            false,
            cancellationToken).ConfigureAwait(false))
        {
            using var reader = new StreamReader(subStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            rawSubtitles = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        }

        var cues = SubtitleParser.Parse(rawSubtitles, sourceFormat);
        if (cues.Count == 0)
        {
            throw new InvalidOperationException($"Source subtitle track #{sourceStream.Index} on '{item.Name}' parsed zero dialogue cues.");
        }

        // Step 1: Deterministic metadata waterfall (Jellyfin -> Wikidata/Wikipedia -> TMDb).
        onProgress?.Invoke("Enriching metadata & glossary", 0, 1);
        var glossary = await _metadataService.EnrichGlossaryAsync(context, profile, config, cancellationToken).ConfigureAwait(false);

        // Step 2: Check for an existing Pass 2 checkpoint to resume from.
        var fingerprint = ComputeSourceFingerprint(sourceStream.Index, cues);
        var checkpoint = forceRetranslate ? null : _store.LoadCheckpoint(itemId, templateKey);
        if (checkpoint is not null && !string.Equals(checkpoint.SourceFingerprint, fingerprint, StringComparison.Ordinal))
        {
            checkpoint = null;
        }

        // Resolve effective 3-tier settings (Built-in Default -> Global Override -> Per-Profile Override).
        var effective = EffectiveTranslationSettings.Resolve(config, profile);
        var episodeUsage = new LlmTokenUsage();

        void RecordCallUsage(LlmTokenUsage delta)
        {
            episodeUsage.Add(delta);
            _store.RecordProviderUsage(config.LlmBaseUrl, delta);
        }

        // Step 3: Pass 1 — Episode Story Bible & Series Delta Glossary (skip if already saved in checkpoint).
        string episodeBrief;
        if (checkpoint is not null && !string.IsNullOrWhiteSpace(checkpoint.EpisodeBrief))
        {
            episodeBrief = checkpoint.EpisodeBrief;
        }
        else
        {
            onProgress?.Invoke("Pass 1: Building story bible & glossary", 0, 1, episodeUsage.Clone());
            episodeBrief = await RunPass1StoryBibleAsync(context, glossary, cues, profile, effective, RecordCallUsage, cancellationToken).ConfigureAwait(false);
        }

        // Step 4: Partition cues into scene-sized windows (40-60 cues, splitting near pauses >= 2s).
        var targetWindowSize = effective.SceneWindowSize;
        var overlapSize = effective.SceneContextOverlap;
        var windows = PartitionIntoSceneWindows(cues, targetWindowSize);

        checkpoint ??= new TranslationCheckpoint
        {
            ItemId = itemId,
            TemplateKey = templateKey,
            SeriesKey = context.SeriesKey,
            AnchorProfileId = profile.Id,
            SourceFingerprint = fingerprint,
            EpisodeBrief = episodeBrief,
            TotalWindows = windows.Count,
            CompletedWindows = 0
        };
        checkpoint.TotalWindows = windows.Count;

        // Step 5: Pass 2 — Sequential overlapping scene windows with prior translated tail + source lookahead.
        var validPlaceholders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in glossary.Entries)
        {
            validPlaceholders.Add(entry.PlaceholderToken);
            foreach (var form in entry.Forms)
            {
                if (!string.IsNullOrWhiteSpace(form.Key))
                {
                    validPlaceholders.Add(entry.GetFormToken(form.Key));
                }
            }
        }

        for (var w = 0; w < windows.Count; w++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var window = windows[w];

            // Skip windows already completed in the checkpoint.
            if (window.All(c => checkpoint.TranslatedCueTexts.ContainsKey(c.Index)))
            {
                checkpoint.CompletedWindows = Math.Max(checkpoint.CompletedWindows, w + 1);
                continue;
            }

            onProgress?.Invoke($"Pass 2: Translating scene {w + 1}/{windows.Count}", w, windows.Count, episodeUsage.Clone());

            var priorTranslated = BuildPriorTranslatedTail(cues, window[0].Index, checkpoint.TranslatedCueTexts, overlapSize);
            var sourceLookahead = BuildSourceLookahead(cues, window[^1].Index, overlapSize);

            await TranslateWindowWithAdaptiveRetryAsync(
                window,
                context,
                glossary,
                episodeBrief,
                priorTranslated,
                sourceLookahead,
                profile,
                effective,
                validPlaceholders,
                checkpoint,
                w + 1,
                RecordCallUsage,
                cancellationToken).ConfigureAwait(false);

            checkpoint.CompletedWindows = w + 1;
            _store.SaveCheckpoint(checkpoint);
            onProgress?.Invoke($"Pass 2: Completed scene {w + 1}/{windows.Count}", w + 1, windows.Count, episodeUsage.Clone());
        }

        // Step 6: Assemble Canonical IR, save atomically, remove checkpoint, clear materialized cache.
        var irCues = new List<CanonicalSubtitleCue>(cues.Count);
        foreach (var cue in cues)
        {
            var translated = checkpoint.TranslatedCueTexts.TryGetValue(cue.Index, out var t) ? t : cue.Text;
            irCues.Add(new CanonicalSubtitleCue
            {
                Index = cue.Index,
                StartMs = cue.StartMs,
                EndMs = cue.EndMs,
                SourceText = cue.Text,
                TokenizedText = translated,
                HasItalics = cue.HasItalics,
                TopAligned = cue.TopAligned,
                IsSdhOnly = cue.IsSdhOnly,
                VttSettings = cue.VttSettings,
                HasFallbackWarning = checkpoint.FallbackCueIndices.Contains(cue.Index)
            });
        }

        string sourcePath = string.Empty;
        long sourceLastWriteTicks = 0;
        long sourceFileLength = 0;
        if (sourceStream.IsExternal && !string.IsNullOrWhiteSpace(sourceStream.Path))
        {
            sourcePath = sourceStream.Path;
            try
            {
                var fi = new FileInfo(sourcePath);
                if (fi.Exists)
                {
                    sourceLastWriteTicks = fi.LastWriteTimeUtc.Ticks;
                    sourceFileLength = fi.Length;
                }
            }
            catch (IOException)
            {
                // Ignore stat failures; auto-resync will retry on demand.
            }
        }

        var ir = new CanonicalSubtitleIr
        {
            ItemId = itemId,
            MediaSourceId = mediaSource.Id ?? itemId.ToString("N", CultureInfo.InvariantCulture),
            TemplateKey = templateKey,
            AnchorProfileId = profile.Id,
            AnchorLocale = profile.Locale,
            SeriesKey = context.SeriesKey,
            SourceStreamIndex = sourceStream.Index,
            SourceLanguage = sourceStream.Language ?? string.Empty,
            SourceWasSdh = SourceTrackSelector.IsSdhTrack(sourceStream),
            SourcePath = sourcePath,
            SourceFormat = sourceFormat,
            SourceLastWriteTicks = sourceLastWriteTicks,
            SourceFileLength = sourceFileLength,
            EpisodeBrief = episodeBrief,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
            Warnings = checkpoint.Warnings.Distinct().ToList(),
            Usage = episodeUsage.Clone(),
            Pass1ModelUsed = effective.Pass1Model,
            Pass2ModelUsed = effective.Pass2Model,
            Cues = irCues
        };

        _store.SaveIr(ir);
        _store.DeleteCheckpoint(itemId, templateKey);
        _materializer.ClearAllCaches();

        onProgress?.Invoke("Completed", windows.Count, windows.Count, episodeUsage.Clone());
        return ir;
    }

    /// <summary>
    /// Exports a materialized physical .srt sidecar next to the video file when explicitly requested by the user.
    /// </summary>
    public string ExportSidecarSrt(Guid itemId, TargetProfile profile, bool enableDiskCache)
    {
        var item = _libraryManager.GetItemById(itemId)
            ?? throw new InvalidOperationException($"Item {itemId} was not found.");

        if (string.IsNullOrWhiteSpace(item.Path))
        {
            throw new InvalidOperationException($"Item '{item.Name}' does not have a local file path for sidecar export.");
        }

        var ir = _store.LoadIr(itemId, profile.GetTemplateKey())
            ?? throw new InvalidOperationException($"No translation exists yet for '{item.Name}' ({profile.DisplayName}).");

        var bytes = _materializer.MaterializeBytes(ir, profile, "srt", enableDiskCache);
        var dir = Path.GetDirectoryName(item.Path)
            ?? throw new InvalidOperationException("Cannot determine media folder path.");
        var baseName = Path.GetFileNameWithoutExtension(item.Path);
        var langTag = PluginDataStore.SanitizeFileName(profile.Locale);
        var outPath = Path.Combine(dir, $"{baseName}.{langTag}.llm.srt");

        var tmp = outPath + ".tmp";
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, outPath, overwrite: true);
        return outPath;
    }

    /// <summary>
    /// Partitions cues into scene-sized windows targeting <paramref name="targetWindowSize"/> cues,
    /// preferring natural time gaps (>= 2 seconds) near the window boundary.
    /// </summary>
    public static List<List<SubtitleCue>> PartitionIntoSceneWindows(IReadOnlyList<SubtitleCue> cues, int targetWindowSize)
    {
        var windows = new List<List<SubtitleCue>>();
        if (cues.Count == 0)
        {
            return windows;
        }

        var minSize = Math.Max(15, targetWindowSize - 10);
        var maxSize = targetWindowSize + 10;
        var pos = 0;

        while (pos < cues.Count)
        {
            var remaining = cues.Count - pos;
            if (remaining <= maxSize)
            {
                windows.Add(cues.Skip(pos).ToList());
                break;
            }

            var bestSplit = Math.Min(pos + targetWindowSize, cues.Count);
            var bestGap = -1L;

            var searchStart = Math.Min(pos + minSize, cues.Count - 1);
            var searchEnd = Math.Min(pos + maxSize, cues.Count - 1);
            for (var i = searchStart; i <= searchEnd; i++)
            {
                var gap = cues[i].StartMs - cues[i - 1].EndMs;
                if (gap >= 2000 && gap > bestGap)
                {
                    bestGap = gap;
                    bestSplit = i;
                }
            }

            var count = bestSplit - pos;
            windows.Add(cues.Skip(pos).Take(count).ToList());
            pos = bestSplit;
        }

        return windows;
    }

    /// <summary>
    /// Validates a translated chunk response against expected cue indices and valid placeholder tokens.
    /// </summary>
    public static (bool IsValid, bool HasPlaceholderIssue, string? Reason) ValidateChunkTranslations(
        IReadOnlyList<SubtitleCue> window,
        IReadOnlyDictionary<int, string> parsed,
        IReadOnlySet<string> validPlaceholders)
    {
        foreach (var cue in window)
        {
            if (!parsed.TryGetValue(cue.Index, out var text) || string.IsNullOrWhiteSpace(text))
            {
                return (false, false, $"Missing translation for cue #{cue.Index}.");
            }

            if (BrokenBraceRegex.IsMatch(text))
            {
                return (false, true, $"Malformed placeholder braces in cue #{cue.Index}.");
            }

            foreach (Match m in PlaceholderTokenRegex.Matches(text))
            {
                if (validPlaceholders.Count > 0 && !validPlaceholders.Contains(m.Value))
                {
                    return (false, true, $"Unknown placeholder '{m.Value}' in cue #{cue.Index}.");
                }
            }
        }

        // Conservative cue-slip detector: only trigger when >= 2 structural anchors desync in the same window
        // (prevents false positives on single stylistic variations while catching multi-cue shifts like Ollivander #241-250).
        var slipSignals = 0;
        var firstSlipCue = 0;
        for (var i = 0; i < window.Count; i++)
        {
            var src = window[i].Text;
            var tgt = parsed[window[i].Index];

            // Signal 1: Two-speaker source cue ("- Line A\n- Line B") collapsed into a single statement with no second turn.
            var srcLines = src.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var srcTwoSpeakers = srcLines.Length >= 2 && srcLines.Count(l => l.TrimStart().StartsWith('-')) >= 2;
            if (srcTwoSpeakers)
            {
                var dashCount = tgt.Count(c => c is '-' or '－' or '—');
                var hasBreakOrSlash = tgt.Contains('\n') || tgt.Contains('／') || tgt.Contains('/');
                if (dashCount < 2 && !hasBreakOrSlash)
                {
                    slipSignals++;
                    if (firstSlipCue == 0) firstSlipCue = window[i].Index;
                }
            }

            // Signal 2: Clear source question ("?") lost its question mark while cue +1 or +2 gained one (classic +1/+2 shift).
            var srcHasQ = src.Contains('?') && src.Length >= 15;
            var tgtHasQ = tgt.Contains('？') || tgt.Contains('?');
            if (srcHasQ && !tgtHasQ)
            {
                var shiftedToNeighbor = false;
                for (var offset = 1; offset <= 2 && i + offset < window.Count; offset++)
                {
                    var neighborSrc = window[i + offset].Text;
                    var neighborTgt = parsed[window[i + offset].Index];
                    if (!neighborSrc.Contains('?') && (neighborTgt.Contains('？') || neighborTgt.Contains('?')))
                    {
                        shiftedToNeighbor = true;
                        break;
                    }
                }

                if (shiftedToNeighbor)
                {
                    slipSignals++;
                    if (firstSlipCue == 0) firstSlipCue = window[i].Index;
                }
            }
        }

        if (slipSignals >= 2)
        {
            return (false, false, $"Detected cue-ID alignment slip ({slipSignals} structural mismatches starting near cue #{firstSlipCue}).");
        }

        return (true, false, null);
    }

    private async Task<string> RunPass1StoryBibleAsync(
        MediaStoryContext context,
        SeriesGlossary glossary,
        List<SubtitleCue> cues,
        TargetProfile profile,
        EffectiveTranslationSettings effective,
        Action<LlmTokenUsage> onUsage,
        CancellationToken cancellationToken)
    {
        var digestLines = BuildScriptDigest(cues, maxLines: effective.Pass1SampleLines);
        var existingEntriesText = glossary.Entries.Count == 0
            ? "(none yet)"
            : string.Join('\n', glossary.Entries.Take(effective.Pass1GlossaryCap).Select(e =>
            {
                var formsHint = e.Forms.Count == 0
                    ? string.Empty
                    : " | forms: " + string.Join(", ", e.Forms.Select(f =>
                        $"{e.GetFormToken(f.Key)}={f.Source}->{SubtitleMaterializer.ResolveFormValue(e, f.Key, profile)}"));
                return $"- {e.PlaceholderToken} | source: {e.SourceName} | {profile.Locale}: {SubtitleMaterializer.ResolveEntryValue(e, profile)}{formsHint} | notes: {e.Notes}";
            }));

        var systemPrompt = BuildPass1SystemPrompt(effective);

        var userPrompt = new StringBuilder();
        userPrompt.AppendLine($"Target Locale: {profile.Locale} | Register: {profile.Register} | Naming Policy: {profile.NamingPolicy}");
        if (!string.IsNullOrWhiteSpace(profile.StyleNotes))
        {
            userPrompt.AppendLine($"Profile Style Notes: {profile.StyleNotes}");
        }

        userPrompt.AppendLine($"Show: {context.ShowTitle} (Original: {context.OriginalTitle}, Year: {context.ProductionYear}, Genres: {string.Join(", ", context.Genres)})");
        if (!string.IsNullOrWhiteSpace(context.EpisodeTitle))
        {
            userPrompt.AppendLine($"Episode: S{context.SeasonNumber ?? 0:00}E{context.EpisodeNumber ?? 0:00} - {context.EpisodeTitle}");
        }

        if (!string.IsNullOrWhiteSpace(context.SeriesOverview))
        {
            userPrompt.AppendLine($"Series Synopsis: {context.SeriesOverview}");
        }

        if (!string.IsNullOrWhiteSpace(context.EpisodeOverview))
        {
            userPrompt.AppendLine($"Episode Synopsis: {context.EpisodeOverview}");
        }

        userPrompt.AppendLine("\nExisting Glossary:\n" + existingEntriesText);
        userPrompt.AppendLine("\nSampled Script Cues:\n" + digestLines);

        try
        {
            var completion = await _llmClient.CompleteAsync(effective, isPass1: true, systemPrompt, userPrompt.ToString(), cancellationToken).ConfigureAwait(false);
            onUsage(completion.Usage);
            var json = OpenAiCompatibleLlmClient.ExtractJsonPayload(completion.Content);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var brief = root.TryGetProperty("episodeBrief", out var bEl) ? bEl.GetString() ?? string.Empty : string.Empty;
            var toneNotes = root.TryGetProperty("toneNotes", out var tEl) ? tEl.GetString() ?? string.Empty : string.Empty;

            var dirty = false;
            if (!string.IsNullOrWhiteSpace(toneNotes) && string.IsNullOrWhiteSpace(glossary.ToneNotes))
            {
                glossary.ToneNotes = toneNotes.Trim();
                dirty = true;
            }

            if (root.TryGetProperty("entries", out var entriesEl) && entriesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in entriesEl.EnumerateArray())
                {
                    var cat = item.TryGetProperty("category", out var cEl) ? cEl.GetString() ?? "term" : "term";
                    var src = item.TryGetProperty("sourceName", out var sEl) ? sEl.GetString() ?? string.Empty : string.Empty;
                    var loc = item.TryGetProperty("localized", out var lEl) ? lEl.GetString() ?? string.Empty : string.Empty;
                    var notes = item.TryGetProperty("notes", out var nEl) ? nEl.GetString() : null;

                    if (cat is not ("char" or "place" or "org" or "term"))
                    {
                        cat = "term";
                    }

                    if (MetadataEnrichmentService.MergeEntryValue(glossary, cat, src, profile.Locale, loc, GlossaryProvenance.Llm, notes))
                    {
                        dirty = true;
                    }

                    if (item.TryGetProperty("forms", out var formsEl) && formsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var fItem in formsEl.EnumerateArray())
                        {
                            var fKey = fItem.TryGetProperty("key", out var fkEl) ? fkEl.GetString() ?? string.Empty : string.Empty;
                            var fSrc = fItem.TryGetProperty("source", out var fsEl) ? fsEl.GetString() ?? string.Empty : string.Empty;
                            var fLoc = fItem.TryGetProperty("localized", out var flEl) ? flEl.GetString() ?? string.Empty : string.Empty;
                            if (MetadataEnrichmentService.MergeEntryForm(glossary, cat, src, fKey, fSrc, profile.Locale, fLoc, GlossaryProvenance.Llm))
                            {
                                dirty = true;
                            }
                        }
                    }
                }
            }

            if (dirty)
            {
                _store.SaveGlossary(glossary);
            }

            return !string.IsNullOrWhiteSpace(brief) ? brief.Trim() : $"{context.ShowTitle} ({profile.Register})";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Pass 1 Story Bible extraction returned non-JSON or failed; continuing with metadata brief.");
            return $"{context.ShowTitle}: {context.EpisodeOverview}".Trim();
        }
    }

    private async Task TranslateWindowWithAdaptiveRetryAsync(
        List<SubtitleCue> window,
        MediaStoryContext context,
        SeriesGlossary glossary,
        string episodeBrief,
        List<(int Index, string Text)> priorTranslated,
        List<(int Index, string Text)> sourceLookahead,
        TargetProfile profile,
        EffectiveTranslationSettings effective,
        HashSet<string> validPlaceholders,
        TranslationCheckpoint checkpoint,
        int windowNumber,
        Action<LlmTokenUsage> onUsage,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (success, parsed, reason, placeholderOnlyIssue) = await TryTranslateChunkOnceAsync(
            window,
            context,
            glossary,
            episodeBrief,
            priorTranslated,
            sourceLookahead,
            profile,
            effective,
            validPlaceholders,
            usePlaceholders: validPlaceholders.Count > 0,
            onUsage,
            cancellationToken).ConfigureAwait(false);

        if (success)
        {
            foreach (var cue in window)
            {
                checkpoint.TranslatedCueTexts[cue.Index] = parsed[cue.Index];
            }

            return;
        }

        // Deterministic smaller-chunk retry when validation fails.
        if (window.Count > MinChunkSize)
        {
            _logger.LogWarning(
                "Window #{WindowNumber} ({Count} cues) failed validation ({Reason}); splitting into smaller chunks.",
                windowNumber,
                window.Count,
                reason);

            var mid = window.Count / 2;
            var left = window.Take(mid).ToList();
            var right = window.Skip(mid).ToList();

            var leftLookahead = right.Take(Math.Min(effective.SceneContextOverlap, right.Count))
                .Select(c => (c.Index, c.Text)).ToList();

            await TranslateWindowWithAdaptiveRetryAsync(
                left, context, glossary, episodeBrief, priorTranslated, leftLookahead,
                profile, effective, validPlaceholders, checkpoint, windowNumber, onUsage, cancellationToken).ConfigureAwait(false);

            var rightPrior = left.TakeLast(Math.Min(effective.SceneContextOverlap, left.Count))
                .Select(c => (c.Index, checkpoint.TranslatedCueTexts.TryGetValue(c.Index, out var t) ? t : c.Text)).ToList();

            await TranslateWindowWithAdaptiveRetryAsync(
                right, context, glossary, episodeBrief, rightPrior, sourceLookahead,
                profile, effective, validPlaceholders, checkpoint, windowNumber, onUsage, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Micro-chunk fallback: if placeholders were the only issue and we already got all cues, strip broken braces and accept with warning.
        if (placeholderOnlyIssue && window.All(c => parsed.TryGetValue(c.Index, out var t) && !string.IsNullOrWhiteSpace(t)))
        {
            AcceptWithFallbackWarning(window, parsed, checkpoint, windowNumber, $"Window #{windowNumber} micro-chunk accepted without strict placeholders ({reason}).");
            return;
        }

        // Final micro-chunk plain-text retry without placeholders.
        var (fallbackOk, fallbackParsed, fallbackReason, _) = await TryTranslateChunkOnceAsync(
            window,
            context,
            glossary,
            episodeBrief,
            priorTranslated,
            sourceLookahead,
            profile,
            effective,
            validPlaceholders: new HashSet<string>(),
            usePlaceholders: false,
            onUsage,
            cancellationToken).ConfigureAwait(false);

        if (fallbackOk)
        {
            AcceptWithFallbackWarning(window, fallbackParsed, checkpoint, windowNumber, $"Window #{windowNumber} fell back to plain localized cues without placeholders.");
            return;
        }

        // If even plain-text micro-chunk failed, preserve any partial cues and keep source text for missing ones with a clear warning.
        var partialMap = new Dictionary<int, string>();
        foreach (var cue in window)
        {
            if (fallbackParsed.TryGetValue(cue.Index, out var t) && !string.IsNullOrWhiteSpace(t))
            {
                partialMap[cue.Index] = t;
            }
            else if (parsed.TryGetValue(cue.Index, out var t2) && !string.IsNullOrWhiteSpace(t2))
            {
                partialMap[cue.Index] = t2;
            }
            else
            {
                partialMap[cue.Index] = cue.Text;
            }
        }

        AcceptWithFallbackWarning(window, partialMap, checkpoint, windowNumber, $"Window #{windowNumber} micro-chunk fallback used ({fallbackReason ?? reason}).");
    }

    private static void AcceptWithFallbackWarning(
        List<SubtitleCue> window,
        Dictionary<int, string> parsed,
        TranslationCheckpoint checkpoint,
        int windowNumber,
        string warning)
    {
        foreach (var cue in window)
        {
            var sanitized = BrokenBraceRegex.Replace(parsed[cue.Index], string.Empty).Trim();
            checkpoint.TranslatedCueTexts[cue.Index] = string.IsNullOrWhiteSpace(sanitized) ? cue.Text : sanitized;
            checkpoint.FallbackCueIndices.Add(cue.Index);
        }

        checkpoint.Warnings.Add(warning);
    }

    private async Task<(bool Success, Dictionary<int, string> Parsed, string? Reason, bool PlaceholderIssue)> TryTranslateChunkOnceAsync(
        List<SubtitleCue> window,
        MediaStoryContext context,
        SeriesGlossary glossary,
        string episodeBrief,
        List<(int Index, string Text)> priorTranslated,
        List<(int Index, string Text)> sourceLookahead,
        TargetProfile profile,
        EffectiveTranslationSettings effective,
        HashSet<string> validPlaceholders,
        bool usePlaceholders,
        Action<LlmTokenUsage> onUsage,
        CancellationToken cancellationToken)
    {
        var glossarySlice = SelectRelevantGlossaryEntries(glossary, window, effective.Pass2GlossaryCap);
        var usePlaceholderMode = usePlaceholders && glossarySlice.Count > 0;
        var systemPrompt = BuildPass2SystemPrompt(effective, usePlaceholderMode);

        var userPrompt = new StringBuilder();
        userPrompt.AppendLine($"Show: {context.ShowTitle} | Episode Brief: {episodeBrief}");
        if (!string.IsNullOrWhiteSpace(glossary.ToneNotes))
        {
            userPrompt.AppendLine($"Series Tone Notes: {glossary.ToneNotes}");
        }

        if (glossarySlice.Count > 0)
        {
            userPrompt.AppendLine("\nGlossary Entities:");
            foreach (var entry in glossarySlice)
            {
                var localized = SubtitleMaterializer.ResolveEntryValue(entry, profile);
                var tokenHint = usePlaceholderMode ? $"{entry.PlaceholderToken} = " : string.Empty;
                var formsLine = entry.Forms.Count == 0
                    ? string.Empty
                    : " | aliases: " + string.Join(", ", entry.Forms.Select(f =>
                    {
                        var fLoc = SubtitleMaterializer.ResolveFormValue(entry, f.Key, profile);
                        var fTok = usePlaceholderMode ? $"{entry.GetFormToken(f.Key)} = " : string.Empty;
                        return $"{fTok}{f.Source} -> {fLoc}";
                    }));
                userPrompt.AppendLine($"- {tokenHint}{entry.SourceName} -> {localized}{formsLine}" + (string.IsNullOrWhiteSpace(entry.Notes) ? string.Empty : $" ({entry.Notes})"));
            }
        }

        if (priorTranslated.Count > 0)
        {
            userPrompt.AppendLine("\n[READ-ONLY PRIOR TRANSLATED LINES — DO NOT REPEAT IN OUTPUT]");
            foreach (var (idx, text) in priorTranslated)
            {
                userPrompt.AppendLine($"{idx}: {text.Replace("\n", " / ", StringComparison.Ordinal)}");
            }
        }

        userPrompt.AppendLine("\n[TRANSLATE THESE CUES]");
        foreach (var cue in window)
        {
            userPrompt.AppendLine($"{cue.Index}: {cue.Text.Replace("\n", "\\n", StringComparison.Ordinal)}");
        }

        if (sourceLookahead.Count > 0)
        {
            userPrompt.AppendLine("\n[READ-ONLY UPCOMING SOURCE LINES — FOR CONTEXT ONLY, DO NOT TRANSLATE]");
            foreach (var (idx, text) in sourceLookahead)
            {
                userPrompt.AppendLine($"{idx}: {text.Replace("\n", " / ", StringComparison.Ordinal)}");
            }
        }

        try
        {
            var completion = await _llmClient.CompleteAsync(effective, isPass1: false, systemPrompt, userPrompt.ToString(), cancellationToken).ConfigureAwait(false);
            onUsage(completion.Usage);
            var parsed = ParseCueTranslationResponse(completion.Content);
            var (ok, placeholderIssue, reason) = ValidateChunkTranslations(
                window,
                parsed,
                usePlaceholderMode ? validPlaceholders : new HashSet<string>());

            return (ok, parsed, reason, placeholderIssue);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, [], ex.Message, false);
        }
    }

    internal static Dictionary<int, string> ParseCueTranslationResponse(string raw)
    {
        var result = new Dictionary<int, string>();
        var json = OpenAiCompatibleLlmClient.ExtractJsonPayload(raw);
        using var doc = JsonDocument.Parse(json);

        JsonElement arrayEl;
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            arrayEl = doc.RootElement;
        }
        else if (doc.RootElement.TryGetProperty("cues", out var cuesEl) && cuesEl.ValueKind == JsonValueKind.Array)
        {
            arrayEl = cuesEl;
        }
        else
        {
            return result;
        }

        foreach (var item in arrayEl.EnumerateArray())
        {
            int id = 0;
            if (item.TryGetProperty("id", out var idEl))
            {
                if (idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt32(out var num))
                {
                    id = num;
                }
                else if (idEl.ValueKind == JsonValueKind.String && int.TryParse(idEl.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedId))
                {
                    id = parsedId;
                }
            }

            if (id <= 0)
            {
                continue;
            }

            var text = item.TryGetProperty("text", out var tEl) ? tEl.GetString() ?? string.Empty : string.Empty;
            text = text.Replace("\\n", "\n", StringComparison.Ordinal).Trim();
            if (!string.IsNullOrEmpty(text))
            {
                result[id] = text;
            }
        }

        return result;
    }

    internal static string BuildPass1SystemPrompt(EffectiveTranslationSettings effective)
    {
        return effective.Pass1SystemPromptBase + "\n\n" +
            "Return STRICT JSON only (no markdown, no explanation) with keys:\n" +
            "{\n" +
            "  \"episodeBrief\": \"2-4 sentences summarizing tone, era, speaker relationships, and translation register guidance\",\n" +
            "  \"toneNotes\": \"short series-level character dynamics, era, and honorific guidance (profile-agnostic: do not hardcode written-vs-spoken dialect rules here)\",\n" +
            "  \"entries\": [ { \"category\": \"char|place|org|term\", \"sourceName\": \"...\", \"localized\": \"...\", \"notes\": \"...\", \"forms\": [ { \"key\": \"short_slug\", \"source\": \"short name or nickname\", \"localized\": \"...\" } ] } ]\n" +
            "}\n" +
            "Only include recurring proper nouns (characters, places, organizations, in-universe terms) that need consistent translation. Attach short names, surnames, and nicknames under each character's `forms` array.";
    }

    internal static string BuildPass2SystemPrompt(EffectiveTranslationSettings effective, bool usePlaceholderMode)
    {
        var sb = new StringBuilder();
        sb.AppendLine(effective.Pass2SystemPromptBase);
        if (usePlaceholderMode)
        {
            sb.AppendLine("PLACEHOLDER RULE: Emit {{char:id}} ONLY when the full name is spoken. When a short name, surname, or nickname appears, emit its matching alias token (e.g. {{char:thomas_reed.tom}} for 'Tom', {{char:thomas_reed.reed}} for 'Mr. Reed')—NEVER expand a first name into a full name. For a one-off nickname not listed in the glossary, write the natural localized name directly and NEVER invent new placeholders.");
        }

        sb.AppendLine("ALIGNMENT RULE: Strictly preserve 1-to-1 cue timestamp alignment—every cue id must translate ONLY the spoken words of that exact id. Never split one source cue across two ids, never shift clauses into the next id, and never drop cues at the end of the block.");
        sb.Append("Return STRICT JSON only with the exact shape: { \"cues\": [ { \"id\": 12, \"text\": \"- Line A\\n- Line B\" } ] } matching every requested cue id in order.");
        return sb.ToString();
    }

    private static List<GlossaryEntry> SelectRelevantGlossaryEntries(SeriesGlossary glossary, List<SubtitleCue> window, int maxEntries)
    {
        var cap = Math.Clamp(maxEntries, 10, 150);
        if (glossary.Entries.Count <= cap)
        {
            return glossary.Entries;
        }

        var windowText = string.Join(' ', window.Select(c => c.Text));
        var matched = new List<GlossaryEntry>();
        foreach (var entry in glossary.Entries)
        {
            if ((!string.IsNullOrWhiteSpace(entry.SourceName) && windowText.Contains(entry.SourceName, StringComparison.OrdinalIgnoreCase))
                || entry.Aliases.Any(a => !string.IsNullOrWhiteSpace(a) && windowText.Contains(a, StringComparison.OrdinalIgnoreCase))
                || entry.Forms.Any(f => !string.IsNullOrWhiteSpace(f.Source) && windowText.Contains(f.Source, StringComparison.OrdinalIgnoreCase)))
            {
                matched.Add(entry);
            }
        }

        // Always keep top recurring cast entries even if referenced indirectly.
        var baseKeep = Math.Min(15, cap);
        foreach (var entry in glossary.Entries.Take(baseKeep))
        {
            if (!matched.Contains(entry))
            {
                matched.Add(entry);
            }
        }

        return matched.Take(cap).ToList();
    }

    private static List<(int Index, string Text)> BuildPriorTranslatedTail(
        List<SubtitleCue> allCues,
        int firstWindowCueIndex,
        Dictionary<int, string> translatedMap,
        int overlapSize)
    {
        if (overlapSize <= 0)
        {
            return [];
        }

        var pos = allCues.FindIndex(c => c.Index == firstWindowCueIndex);
        if (pos <= 0)
        {
            return [];
        }

        var start = Math.Max(0, pos - overlapSize);
        var tail = new List<(int, string)>();
        for (var i = start; i < pos; i++)
        {
            var cue = allCues[i];
            if (translatedMap.TryGetValue(cue.Index, out var t))
            {
                tail.Add((cue.Index, t));
            }
        }

        return tail;
    }

    private static List<(int Index, string Text)> BuildSourceLookahead(
        List<SubtitleCue> allCues,
        int lastWindowCueIndex,
        int overlapSize)
    {
        if (overlapSize <= 0)
        {
            return [];
        }

        var pos = allCues.FindIndex(c => c.Index == lastWindowCueIndex);
        if (pos < 0 || pos >= allCues.Count - 1)
        {
            return [];
        }

        return allCues.Skip(pos + 1).Take(overlapSize).Select(c => (c.Index, c.Text)).ToList();
    }

    private static string BuildScriptDigest(List<SubtitleCue> cues, int maxLines)
    {
        if (cues.Count <= maxLines)
        {
            return string.Join('\n', cues.Select(c => $"{c.Index}: {c.Text.Replace("\n", " / ", StringComparison.Ordinal)}"));
        }

        var step = (double)cues.Count / maxLines;
        var sampled = new List<string>(maxLines);
        for (var i = 0; i < maxLines; i++)
        {
            var c = cues[Math.Min(cues.Count - 1, (int)(i * step))];
            sampled.Add($"{c.Index}: {c.Text.Replace("\n", " / ", StringComparison.Ordinal)}");
        }

        return string.Join('\n', sampled);
    }

    private static string ComputeSourceFingerprint(int streamIndex, List<SubtitleCue> cues)
    {
        var sb = new StringBuilder();
        sb.Append(streamIndex).Append('|').Append(cues.Count);
        foreach (var c in cues.Take(20).Concat(cues.TakeLast(10)))
        {
            sb.Append('|').Append(c.StartMs).Append(':').Append(c.Text);
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    }

    private static string NormalizeExtractorFormat(string? codec)
    {
        return (codec ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "ass" => "ass",
            "ssa" => "ssa",
            "vtt" or "webvtt" => "vtt",
            _ => "srt"
        };
    }

    [GeneratedRegex(@"\{\{(?:char|place|org|term):[a-zA-Z0-9_\-]+(?:\.[a-zA-Z0-9_\-]+)?\}\}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CreatePlaceholderTokenRegex();

    [GeneratedRegex(@"\{\{(?!(?:char|place|org|term):[a-zA-Z0-9_\-]+(?:\.[a-zA-Z0-9_\-]+)?\}\})|\{\{[^}]*$|^[^{]*\}\}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CreateBrokenBraceRegex();
}
