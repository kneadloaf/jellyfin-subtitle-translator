using System.Collections.Concurrent;
using System.Text;
using Jellyfin.Plugin.SubtitleTranslator.Configuration;
using Jellyfin.Plugin.SubtitleTranslator.Models;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubtitleTranslator.Services;

/// <summary>
/// Summary of a zero-LLM source-timing re-sync check for a single canonical IR.
/// </summary>
public sealed record TimingResyncResult(
    bool Checked,
    bool Applied,
    int UpdatedCues,
    int MatchedCues,
    int TotalCues,
    string Reason);

/// <summary>
/// Automatically keeps canonical subtitle IR cue timestamps (<c>StartMs</c>/<c>EndMs</c>) in sync
/// with external source subtitle files on disk whenever tools such as Bazarr subsync, ffsubsync,
/// or alass rewrite the source file after translation — at zero LLM cost.
/// </summary>
public class SourceTimingResyncService
{
    private const double MinMatchRatio = 0.80;
    private const int LookaheadWindow = 15;

    private readonly PluginDataStore _store;
    private readonly SubtitleMaterializer _materializer;
    private readonly ILibraryManager _libraryManager;
    private readonly IMediaSourceManager? _mediaSourceManager;
    private readonly ILogger<SourceTimingResyncService> _logger;
    private readonly ConcurrentDictionary<string, object> _irLocks = new(StringComparer.OrdinalIgnoreCase);

    public SourceTimingResyncService(
        PluginDataStore store,
        SubtitleMaterializer materializer,
        ILibraryManager libraryManager,
        ILogger<SourceTimingResyncService> logger,
        IMediaSourceManager? mediaSourceManager = null)
    {
        _store = store;
        _materializer = materializer;
        _libraryManager = libraryManager;
        _logger = logger;
        _mediaSourceManager = mediaSourceManager;
    }

    /// <summary>
    /// Checks whether the external source subtitle file backing <paramref name="ir"/> has changed on disk
    /// (for example after Bazarr subsync / ffsubsync) and re-applies its updated cue timings in place.
    /// Fast-paths via a single file stat when unchanged.
    /// </summary>
    public TimingResyncResult EnsureUpToDate(CanonicalSubtitleIr ir, PluginConfiguration config, bool forceParse = false)
    {
        if (ir.Cues.Count == 0)
        {
            return new TimingResyncResult(false, false, 0, 0, 0, "empty-ir");
        }

        var lockKey = $"{ir.ItemId:N}:{ir.TemplateKey}";
        var gate = _irLocks.GetOrAdd(lockKey, static _ => new object());

        lock (gate)
        {
            var (sourcePath, sourceFormat, backfilled) = ResolveExternalSourceFile(ir, config);
            if (string.IsNullOrWhiteSpace(sourcePath))
            {
                return new TimingResyncResult(false, false, 0, 0, ir.Cues.Count, "no-external-source");
            }

            FileInfo fi;
            try
            {
                fi = new FileInfo(sourcePath);
                if (!fi.Exists)
                {
                    return new TimingResyncResult(false, false, 0, 0, ir.Cues.Count, "source-missing");
                }
            }
            catch (IOException)
            {
                return new TimingResyncResult(false, false, 0, 0, ir.Cues.Count, "source-stat-error");
            }

            var currentTicks = fi.LastWriteTimeUtc.Ticks;
            var currentLength = fi.Length;

            if (!forceParse)
            {
                // Fast O(1) stat check: already synced with this exact file version.
                if (ir.SourceLastWriteTicks == currentTicks && ir.SourceFileLength == currentLength)
                {
                    return new TimingResyncResult(true, false, 0, ir.Cues.Count, ir.Cues.Count, "unchanged");
                }

                // For older IRs that predate SourcePath tracking, skip reparsing if the source file
                // has not been touched since the IR was built; just stamp its metadata once.
                if (backfilled && ir.SourceLastWriteTicks == 0 && fi.LastWriteTimeUtc <= ir.UpdatedAtUtc)
                {
                    ir.SourcePath = sourcePath;
                    ir.SourceFormat = sourceFormat;
                    ir.SourceLastWriteTicks = currentTicks;
                    ir.SourceFileLength = currentLength;
                    _store.SaveIr(ir);
                    return new TimingResyncResult(true, false, 0, ir.Cues.Count, ir.Cues.Count, "stamped-legacy-ir");
                }
            }

            string rawText;
            try
            {
                rawText = File.ReadAllText(sourcePath, Encoding.UTF8);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Skipping auto-resync because source subtitle '{Path}' could not be read", sourcePath);
                return new TimingResyncResult(true, false, 0, 0, ir.Cues.Count, "source-read-error");
            }

            var parsedCues = SubtitleParser.Parse(rawText, sourceFormat);
            var (updatedCues, matchedCues, applied) = ApplySyncedTimings(ir, parsedCues);

            ir.SourcePath = sourcePath;
            ir.SourceFormat = sourceFormat;
            ir.SourceLastWriteTicks = currentTicks;
            ir.SourceFileLength = currentLength;

            if (!applied)
            {
                // Record the stat so we don't repeatedly re-parse an unrelated replacement script on every request.
                _store.SaveIr(ir);
                _logger.LogWarning(
                    "Skipped automatic timing re-sync for Item={ItemId} Template={TemplateKey}: only {Matched}/{Total} cues matched updated source '{Path}'",
                    ir.ItemId,
                    ir.TemplateKey,
                    matchedCues,
                    ir.Cues.Count,
                    sourcePath);
                return new TimingResyncResult(true, false, 0, matchedCues, ir.Cues.Count, "match-below-threshold");
            }

            _store.SaveIr(ir);
            if (updatedCues > 0)
            {
                _materializer.ClearAllCaches();
                _logger.LogInformation(
                    "Auto-resynced {Updated}/{Total} cue timings for Item={ItemId} Template={TemplateKey} from '{Path}' (0 LLM calls)",
                    updatedCues,
                    ir.Cues.Count,
                    ir.ItemId,
                    ir.TemplateKey,
                    sourcePath);
            }

            return new TimingResyncResult(true, true, updatedCues, matchedCues, ir.Cues.Count, updatedCues > 0 ? "resynced" : "timings-identical");
        }
    }

    /// <summary>
    /// Deterministically copies updated <c>StartMs</c>/<c>EndMs</c> timings from <paramref name="sourceCues"/>
    /// onto <paramref name="ir"/> when cue text alignment passes the safety threshold (>= 80% match).
    /// </summary>
    public static (int UpdatedCues, int MatchedCues, bool Applied) ApplySyncedTimings(
        CanonicalSubtitleIr ir,
        IReadOnlyList<SubtitleCue> sourceCues)
    {
        if (ir.Cues.Count == 0 || sourceCues.Count == 0)
        {
            return (0, 0, false);
        }

        // 1. Fast path: exact same cue count (the standard outcome of ffsubsync / alass / Bazarr subsync).
        if (sourceCues.Count == ir.Cues.Count)
        {
            var exactMatches = 0;
            for (var i = 0; i < ir.Cues.Count; i++)
            {
                if (TextsMatch(ir.Cues[i].SourceText, sourceCues[i].Text))
                {
                    exactMatches++;
                }
            }

            if ((double)exactMatches / ir.Cues.Count >= MinMatchRatio)
            {
                var updated = 0;
                for (var i = 0; i < ir.Cues.Count; i++)
                {
                    var target = ir.Cues[i];
                    var src = sourceCues[i];
                    if (target.StartMs != src.StartMs || target.EndMs != src.EndMs)
                    {
                        target.StartMs = src.StartMs;
                        target.EndMs = src.EndMs;
                        updated++;
                    }
                }

                return (updated, exactMatches, true);
            }
        }

        // 2. Fallback path: monotonic bounded-lookahead matching when a sync tool dropped/merged a few cues.
        var matchedPairs = new List<(CanonicalSubtitleCue Target, SubtitleCue Source)>(ir.Cues.Count);
        var srcPos = 0;
        for (var i = 0; i < ir.Cues.Count && srcPos < sourceCues.Count; i++)
        {
            var target = ir.Cues[i];
            var limit = Math.Min(sourceCues.Count, srcPos + LookaheadWindow);
            for (var j = srcPos; j < limit; j++)
            {
                if (TextsMatch(target.SourceText, sourceCues[j].Text))
                {
                    matchedPairs.Add((target, sourceCues[j]));
                    srcPos = j + 1;
                    break;
                }
            }
        }

        if ((double)matchedPairs.Count / ir.Cues.Count < MinMatchRatio)
        {
            return (0, matchedPairs.Count, false);
        }

        var updatedFallback = 0;
        foreach (var (target, src) in matchedPairs)
        {
            if (target.StartMs != src.StartMs || target.EndMs != src.EndMs)
            {
                target.StartMs = src.StartMs;
                target.EndMs = src.EndMs;
                updatedFallback++;
            }
        }

        return (updatedFallback, matchedPairs.Count, true);
    }

    private (string? SourcePath, string SourceFormat, bool Backfilled) ResolveExternalSourceFile(
        CanonicalSubtitleIr ir,
        PluginConfiguration config)
    {
        if (!string.IsNullOrWhiteSpace(ir.SourcePath))
        {
            var fmt = !string.IsNullOrWhiteSpace(ir.SourceFormat)
                ? ir.SourceFormat
                : InferFormatFromPath(ir.SourcePath);
            return (ir.SourcePath, fmt, false);
        }

        if (_mediaSourceManager is null || ir.ItemId == Guid.Empty)
        {
            return (null, "srt", false);
        }

        var item = _libraryManager.GetItemById(ir.ItemId);
        if (item is null)
        {
            return (null, "srt", false);
        }

        var mediaSources = _mediaSourceManager.GetStaticMediaSources(item, false);
        var mediaSource = mediaSources.FirstOrDefault(s =>
                !string.IsNullOrWhiteSpace(ir.MediaSourceId)
                && string.Equals(s.Id, ir.MediaSourceId, StringComparison.OrdinalIgnoreCase))
            ?? mediaSources.FirstOrDefault();

        if (mediaSource?.MediaStreams is null)
        {
            return (null, "srt", false);
        }

        var stream = mediaSource.MediaStreams.FirstOrDefault(s =>
                s.Type == MediaStreamType.Subtitle
                && s.Index == ir.SourceStreamIndex
                && s.IsExternal
                && !string.IsNullOrWhiteSpace(s.Path))
            ?? SourceTrackSelector.SelectBestSourceTrack(mediaSource.MediaStreams, config);

        if (stream is null || !stream.IsExternal || string.IsNullOrWhiteSpace(stream.Path))
        {
            return (null, "srt", false);
        }

        return (stream.Path, InferFormatFromCodecOrPath(stream.Codec, stream.Path), true);
    }

    private static bool TextsMatch(string a, string b)
    {
        var na = NormalizeForMatch(a);
        var nb = NormalizeForMatch(b);
        if (na.Length == 0 && nb.Length == 0)
        {
            return true;
        }

        return string.Equals(na, nb, StringComparison.Ordinal);
    }

    private static string NormalizeForMatch(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
            }
        }

        return sb.ToString();
    }

    private static string InferFormatFromCodecOrPath(string? codec, string path)
    {
        var c = (codec ?? string.Empty).Trim().ToLowerInvariant();
        if (c is "ass" or "ssa" or "vtt" or "webvtt")
        {
            return c == "webvtt" ? "vtt" : c;
        }

        return InferFormatFromPath(path);
    }

    private static string InferFormatFromPath(string path)
    {
        var ext = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        return ext switch
        {
            "vtt" or "webvtt" => "vtt",
            "ass" => "ass",
            "ssa" => "ssa",
            _ => "srt"
        };
    }
}
