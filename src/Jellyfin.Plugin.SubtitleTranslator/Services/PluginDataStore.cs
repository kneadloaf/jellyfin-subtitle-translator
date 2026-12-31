using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.SubtitleTranslator.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubtitleTranslator.Services;

/// <summary>
/// Thread-safe, atomic JSON persistence layer under Jellyfin's plugin data directory for
/// series glossaries, canonical IRs, Pass 2 checkpoints, jobs, regional terms, and series overrides.
/// </summary>
public class PluginDataStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private const int MaxCachedSubtitles = 500;
    private const int PruneCachedSubtitlesTarget = 400;
    private const int CachePruneInterval = 25;

    private readonly string _rootDir;
    private readonly string _glossariesDir;
    private readonly string _irDir;
    private readonly string _checkpointsDir;
    private readonly string _cacheDir;
    private readonly string _llmDebugDir;
    private readonly ILogger<PluginDataStore> _logger;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _fileLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _debugLogLock = new();
    private int _cacheWriteCounter;
    private DateOnly _lastDebugPruneDate = DateOnly.MinValue;

    /// <summary>
    /// Initializes a new instance of the <see cref="PluginDataStore"/> class.
    /// </summary>
    public PluginDataStore(string dataPath, string cachePath, ILogger<PluginDataStore> logger)
    {
        _logger = logger;
        _rootDir = Path.Combine(dataPath, "plugins", "SubtitleTranslator");
        _glossariesDir = Path.Combine(_rootDir, "glossaries");
        _irDir = Path.Combine(_rootDir, "ir");
        _checkpointsDir = Path.Combine(_rootDir, "checkpoints");
        _cacheDir = Path.Combine(cachePath, "subtitle-translator");
        _llmDebugDir = Path.Combine(_cacheDir, "llm-debug");

        Directory.CreateDirectory(_glossariesDir);
        Directory.CreateDirectory(_irDir);
        Directory.CreateDirectory(_checkpointsDir);
        Directory.CreateDirectory(_cacheDir);
    }

    public string RootDirectory => _rootDir;

    public string CacheDirectory => _cacheDir;

    public string LlmDebugDirectory => _llmDebugDir;

    // --- Glossaries ---

    public SeriesGlossary? LoadGlossary(string seriesKey)
    {
        var path = GetGlossaryPath(seriesKey);
        return ReadJson<SeriesGlossary>(path);
    }

    public SeriesGlossary LoadOrCreateGlossary(string seriesKey, string displayTitle)
    {
        var existing = LoadGlossary(seriesKey);
        if (existing is not null)
        {
            if (string.IsNullOrWhiteSpace(existing.DisplayTitle) && !string.IsNullOrWhiteSpace(displayTitle))
            {
                existing.DisplayTitle = displayTitle;
            }

            return existing;
        }

        return new SeriesGlossary
        {
            SeriesKey = seriesKey,
            DisplayTitle = displayTitle,
            Version = 1,
            UpdatedAtUtc = DateTime.UtcNow
        };
    }

    public void SaveGlossary(SeriesGlossary glossary)
    {
        glossary.Version++;
        glossary.UpdatedAtUtc = DateTime.UtcNow;
        WriteJsonAtomic(GetGlossaryPath(glossary.SeriesKey), glossary);
    }

    public List<SeriesGlossary> ListGlossaries()
    {
        var list = new List<SeriesGlossary>();
        if (!Directory.Exists(_glossariesDir))
        {
            return list;
        }

        foreach (var file in Directory.EnumerateFiles(_glossariesDir, "*.json"))
        {
            var g = ReadJson<SeriesGlossary>(file);
            if (g is not null)
            {
                list.Add(g);
            }
        }

        return list.OrderByDescending(g => g.UpdatedAtUtc).ToList();
    }

    // --- Canonical IR ---

    public CanonicalSubtitleIr? LoadIr(Guid itemId, string templateKey)
    {
        return ReadJson<CanonicalSubtitleIr>(GetIrPath(itemId, templateKey));
    }

    public bool HasIr(Guid itemId, string templateKey)
    {
        return File.Exists(GetIrPath(itemId, templateKey));
    }

    public List<CanonicalSubtitleIr> ListItemIrs(Guid itemId)
    {
        var dir = Path.Combine(_irDir, itemId.ToString("N", CultureInfo.InvariantCulture));
        if (!Directory.Exists(dir))
        {
            return [];
        }

        var result = new List<CanonicalSubtitleIr>();
        foreach (var file in Directory.EnumerateFiles(dir, "*.ir.json"))
        {
            var ir = ReadJson<CanonicalSubtitleIr>(file);
            if (ir is not null)
            {
                result.Add(ir);
            }
        }

        return result;
    }

    public List<CanonicalSubtitleIr> ListAllIrsForSeries(string seriesKey)
    {
        var result = new List<CanonicalSubtitleIr>();
        if (!Directory.Exists(_irDir))
        {
            return result;
        }

        foreach (var file in Directory.EnumerateFiles(_irDir, "*.ir.json", SearchOption.AllDirectories))
        {
            var ir = ReadJson<CanonicalSubtitleIr>(file);
            if (ir is not null && string.Equals(ir.SeriesKey, seriesKey, StringComparison.OrdinalIgnoreCase))
            {
                result.Add(ir);
            }
        }

        return result;
    }

    public void SaveIr(CanonicalSubtitleIr ir)
    {
        ir.UpdatedAtUtc = DateTime.UtcNow;
        ir.ContentHash = ComputeIrHash(ir);
        var path = GetIrPath(ir.ItemId, ir.TemplateKey);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        WriteJsonAtomic(path, ir);
    }

    // --- Checkpoints ---

    public TranslationCheckpoint? LoadCheckpoint(Guid itemId, string templateKey)
    {
        return ReadJson<TranslationCheckpoint>(GetCheckpointPath(itemId, templateKey));
    }

    public void SaveCheckpoint(TranslationCheckpoint checkpoint)
    {
        checkpoint.UpdatedAtUtc = DateTime.UtcNow;
        var path = GetCheckpointPath(checkpoint.ItemId, checkpoint.TemplateKey);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        WriteJsonAtomic(path, checkpoint);
    }

    public void DeleteCheckpoint(Guid itemId, string templateKey)
    {
        var path = GetCheckpointPath(itemId, templateKey);
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "Failed to remove checkpoint file {Path}", path);
        }
    }

    // --- Jobs ---

    public List<TranslationJob> LoadJobs()
    {
        var path = Path.Combine(_rootDir, "jobs.json");
        return ReadJson<List<TranslationJob>>(path) ?? [];
    }

    public void SaveJobs(List<TranslationJob> jobs)
    {
        WriteJsonAtomic(Path.Combine(_rootDir, "jobs.json"), jobs);
    }

    // --- Active-Provider Token Stats (auto-clears whenever provider changes) ---

    public ProviderUsageStats GetProviderUsage(string activeProviderKey)
    {
        var normKey = NormalizeProviderKey(activeProviderKey);
        var path = Path.Combine(_rootDir, "provider-usage.json");
        var stats = ReadJson<ProviderUsageStats>(path);
        if (stats is null || !string.Equals(stats.ProviderKey, normKey, StringComparison.OrdinalIgnoreCase))
        {
            return new ProviderUsageStats { ProviderKey = normKey };
        }

        return stats;
    }

    public ProviderUsageStats RecordProviderUsage(string activeProviderKey, LlmTokenUsage delta)
    {
        var normKey = NormalizeProviderKey(activeProviderKey);
        var path = Path.Combine(_rootDir, "provider-usage.json");
        var existing = ReadJson<ProviderUsageStats>(path);
        if (existing is null || !string.Equals(existing.ProviderKey, normKey, StringComparison.OrdinalIgnoreCase))
        {
            existing = new ProviderUsageStats
            {
                ProviderKey = normKey,
                StartedAtUtc = DateTime.UtcNow
            };
        }

        existing.PromptTokens += delta.PromptTokens;
        existing.CompletionTokens += delta.CompletionTokens;
        existing.ReasoningTokens += delta.ReasoningTokens;
        existing.TotalTokens += delta.TotalTokens;
        existing.LlmCalls += delta.LlmCalls;
        existing.UpdatedAtUtc = DateTime.UtcNow;

        WriteJsonAtomic(path, existing);
        return existing;
    }

    public ProviderUsageStats ResetProviderUsage(string activeProviderKey)
    {
        var fresh = new ProviderUsageStats
        {
            ProviderKey = NormalizeProviderKey(activeProviderKey),
            StartedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow
        };
        WriteJsonAtomic(Path.Combine(_rootDir, "provider-usage.json"), fresh);
        return fresh;
    }

    public static string NormalizeProviderKey(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return string.Empty;
        }

        return baseUrl.Trim().TrimEnd('/').ToLowerInvariant();
    }

    // --- Global Regional Term Table ---

    public RegionalTermTable LoadRegionalTerms()
    {
        var path = Path.Combine(_rootDir, "regional-terms.json");
        return ReadJson<RegionalTermTable>(path) ?? new RegionalTermTable();
    }

    public void SaveRegionalTerms(RegionalTermTable table)
    {
        table.Version++;
        table.UpdatedAtUtc = DateTime.UtcNow;
        WriteJsonAtomic(Path.Combine(_rootDir, "regional-terms.json"), table);
    }

    // --- Per-series Overrides ---

    public Dictionary<string, SeriesOverrideEntry> LoadSeriesOverrides()
    {
        var path = Path.Combine(_rootDir, "overrides.json");
        var list = ReadJson<List<SeriesOverrideEntry>>(path) ?? [];
        return list
            .Where(o => !string.IsNullOrWhiteSpace(o.ItemOrSeriesId))
            .ToDictionary(o => o.ItemOrSeriesId, StringComparer.OrdinalIgnoreCase);
    }

    public SeriesOverrideEntry? GetSeriesOverride(params string?[] candidateIds)
    {
        var all = LoadSeriesOverrides();
        foreach (var id in candidateIds)
        {
            if (!string.IsNullOrWhiteSpace(id) && all.TryGetValue(id, out var entry))
            {
                return entry;
            }
        }

        return null;
    }

    public void SaveSeriesOverride(SeriesOverrideEntry entry)
    {
        var all = LoadSeriesOverrides();
        all[entry.ItemOrSeriesId] = entry;
        WriteJsonAtomic(Path.Combine(_rootDir, "overrides.json"), all.Values.ToList());
    }

    // --- Materialized Disk Cache ---

    public byte[]? TryReadCachedSubtitle(string cacheKey)
    {
        var path = Path.Combine(_cacheDir, HashKey(cacheKey) + ".sub");
        try
        {
            return File.Exists(path) ? File.ReadAllBytes(path) : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    public void WriteCachedSubtitle(string cacheKey, byte[] bytes)
    {
        var path = Path.Combine(_cacheDir, HashKey(cacheKey) + ".sub");
        try
        {
            Directory.CreateDirectory(_cacheDir);
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, path, overwrite: true);

            if (Interlocked.Increment(ref _cacheWriteCounter) % CachePruneInterval == 0)
            {
                PruneMaterializedCache(MaxCachedSubtitles, PruneCachedSubtitlesTarget);
            }
        }
        catch (IOException ex)
        {
            _logger.LogDebug(ex, "Failed to write materialized subtitle cache {Path}", path);
        }
    }

    /// <summary>
    /// Bounds the materialized subtitle disk cache by deleting the oldest files whenever count exceeds <paramref name="maxFiles"/>.
    /// </summary>
    public int PruneMaterializedCache(int maxFiles = MaxCachedSubtitles, int targetFiles = PruneCachedSubtitlesTarget)
    {
        if (!Directory.Exists(_cacheDir))
        {
            return 0;
        }

        try
        {
            var files = new DirectoryInfo(_cacheDir).GetFiles("*.sub");
            if (files.Length <= maxFiles)
            {
                return 0;
            }

            var toRemove = files.Length - Math.Clamp(targetFiles, 0, maxFiles);
            var removed = 0;
            foreach (var file in files.OrderBy(f => f.LastWriteTimeUtc).Take(toRemove))
            {
                try
                {
                    file.Delete();
                    removed++;
                }
                catch (IOException)
                {
                }
            }

            return removed;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    // --- Daily-Rotated Verbatim LLM Debug Logs ---

    /// <summary>
    /// Appends one verbatim JSONL record to today's LLM debug log file and prunes log files older than <paramref name="retentionDays"/>.
    /// </summary>
    public void AppendLlmDebugLog(object entry, int retentionDays = 3, DateTime? utcNowOverride = null)
    {
        var nowUtc = utcNowOverride ?? DateTime.UtcNow;
        var today = DateOnly.FromDateTime(nowUtc);
        var keepDays = Math.Clamp(retentionDays, 1, 30);

        lock (_debugLogLock)
        {
            try
            {
                Directory.CreateDirectory(_llmDebugDir);
                var fileName = $"llm-debug-{today:yyyy-MM-dd}.jsonl";
                var path = Path.Combine(_llmDebugDir, fileName);
                var line = JsonSerializer.Serialize(entry, CompactJsonOptions) + Environment.NewLine;
                File.AppendAllText(path, line, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

                if (_lastDebugPruneDate != today || utcNowOverride.HasValue)
                {
                    PruneLlmDebugLogsLocked(today, keepDays);
                    _lastDebugPruneDate = today;
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to append LLM debug log entry.");
            }
        }
    }

    private void PruneLlmDebugLogsLocked(DateOnly today, int keepDays)
    {
        if (!Directory.Exists(_llmDebugDir))
        {
            return;
        }

        var cutoff = today.AddDays(-(keepDays - 1));
        foreach (var file in Directory.EnumerateFiles(_llmDebugDir, "llm-debug-*.jsonl"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            const string prefix = "llm-debug-";
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (DateOnly.TryParseExact(name[prefix.Length..], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var fileDate)
                && fileDate < cutoff)
            {
                try
                {
                    File.Delete(file);
                }
                catch (IOException)
                {
                }
            }
        }
    }

    public int ClearMaterializedCache()
    {
        var count = 0;
        if (!Directory.Exists(_cacheDir))
        {
            return 0;
        }

        foreach (var file in Directory.EnumerateFiles(_cacheDir, "*.sub"))
        {
            try
            {
                File.Delete(file);
                count++;
            }
            catch (IOException)
            {
            }
        }

        return count;
    }

    // --- Helpers ---

    private string GetGlossaryPath(string seriesKey) =>
        Path.Combine(_glossariesDir, SanitizeFileName(seriesKey) + ".json");

    private string GetIrPath(Guid itemId, string templateKey) =>
        Path.Combine(_irDir, itemId.ToString("N", CultureInfo.InvariantCulture), SanitizeFileName(templateKey) + ".ir.json");

    private string GetCheckpointPath(Guid itemId, string templateKey) =>
        Path.Combine(_checkpointsDir, itemId.ToString("N", CultureInfo.InvariantCulture), SanitizeFileName(templateKey) + ".checkpoint.json");

    private T? ReadJson<T>(string path) where T : class
    {
        var sem = _fileLocks.GetOrAdd(path, static _ => new SemaphoreSlim(1, 1));
        sem.Wait();
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var text = File.ReadAllText(path, Encoding.UTF8);
            return JsonSerializer.Deserialize<T>(text, JsonOptions);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read JSON file {Path}", path);
            return null;
        }
        finally
        {
            sem.Release();
        }
    }

    private void WriteJsonAtomic<T>(string path, T payload)
    {
        var sem = _fileLocks.GetOrAdd(path, static _ => new SemaphoreSlim(1, 1));
        sem.Wait();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var json = JsonSerializer.Serialize(payload, JsonOptions);
            File.WriteAllText(tmp, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            sem.Release();
        }
    }

    private static string ComputeIrHash(CanonicalSubtitleIr ir)
    {
        var sb = new StringBuilder();
        sb.Append(ir.ItemId).Append('|').Append(ir.TemplateKey).Append('|').Append(ir.Cues.Count);
        foreach (var cue in ir.Cues)
        {
            sb.Append('|').Append(cue.Index).Append(':').Append(cue.StartMs).Append('-').Append(cue.EndMs).Append(':').Append(cue.TokenizedText);
        }

        return HashKey(sb.ToString());
    }

    private static string HashKey(string input)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static string SanitizeFileName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "default";
        }

        var chars = raw.Trim()
            .Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_')
            .ToArray();
        return new string(chars);
    }
}
