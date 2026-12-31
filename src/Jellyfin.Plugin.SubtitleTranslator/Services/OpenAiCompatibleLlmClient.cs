using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.SubtitleTranslator.Configuration;
using Jellyfin.Plugin.SubtitleTranslator.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubtitleTranslator.Services;

/// <summary>
/// Result of a single LLM completion call including parsed token usage when reported by the endpoint.
/// </summary>
public sealed record LlmCompletionResult(string Content, LlmTokenUsage Usage);

/// <summary>
/// Abstraction for tool-free chat completions against any OpenAI-compatible LLM endpoint.
/// </summary>
public interface ILlmChatClient
{
    Task<LlmCompletionResult> CompleteAsync(
        EffectiveTranslationSettings settings,
        bool isPass1,
        string systemPrompt,
        string userPrompt,
        CancellationToken cancellationToken);

    Task<(bool Success, string Message, string? ModelEcho)> TestConnectionAsync(
        string baseUrl,
        string? apiKey,
        string model,
        int timeoutSeconds,
        CancellationToken cancellationToken);

    Task<(bool Success, List<string> Models, string Message)> ListModelsAsync(
        string baseUrl,
        string? apiKey,
        int timeoutSeconds,
        CancellationToken cancellationToken);
}

/// <summary>
/// Tool-free OpenAI-compatible HTTP client supporting Ollama, LM Studio, llama.cpp, vLLM, and cloud APIs,
/// with optional split Pass 1 / Pass 2 model configuration, &lt;think&gt; stripping, and exponential backoff.
/// </summary>
public partial class OpenAiCompatibleLlmClient : ILlmChatClient
{
    private static readonly Regex ThinkBlockRegex = CreateThinkBlockRegex();
    private static readonly Regex JsonFenceRegex = CreateJsonFenceRegex();

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<OpenAiCompatibleLlmClient> _logger;
    private readonly PluginDataStore? _store;

    public OpenAiCompatibleLlmClient(
        IHttpClientFactory httpClientFactory,
        ILogger<OpenAiCompatibleLlmClient> logger,
        PluginDataStore? store = null)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _store = store;
    }

    /// <summary>
    /// Builds the OpenAI-compatible chat completions request body including optional thinking/reasoning controls.
    /// </summary>
    public static Dictionary<string, object> BuildChatPayload(
        string model,
        double temperature,
        string systemPrompt,
        string userPrompt,
        string? thinkingLevel)
    {
        var payload = new Dictionary<string, object>
        {
            ["model"] = model.Trim(),
            ["temperature"] = Math.Clamp(temperature, 0.0, 1.5),
            ["messages"] = new object[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = userPrompt }
            }
        };

        var level = EffectiveTranslationSettings.NormalizeThinkingLevel(thinkingLevel);
        if (string.Equals(level, "off", StringComparison.OrdinalIgnoreCase))
        {
            payload["thinking"] = new { type = "disabled" };
        }
        else if (!string.IsNullOrEmpty(level))
        {
            payload["reasoning_effort"] = level;
        }

        return payload;
    }

    /// <inheritdoc />
    public async Task<LlmCompletionResult> CompleteAsync(
        EffectiveTranslationSettings settings,
        bool isPass1,
        string systemPrompt,
        string userPrompt,
        CancellationToken cancellationToken)
    {
        var baseUrl = isPass1 ? settings.Pass1BaseUrl : settings.Pass2BaseUrl;
        var apiKey = isPass1 ? settings.Pass1ApiKey : settings.Pass2ApiKey;
        var model = isPass1 ? settings.Pass1Model : settings.Pass2Model;
        var thinkingLevel = isPass1 ? settings.Pass1ThinkingLevel : settings.Pass2ThinkingLevel;

        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(model))
        {
            throw new InvalidOperationException("LLM base URL and model must be configured before translating.");
        }

        var endpoint = BuildChatCompletionsUrl(baseUrl);
        var timeout = TimeSpan.FromSeconds(Math.Clamp(settings.TimeoutSeconds, 15, 900));

        var payload = BuildChatPayload(model, settings.Temperature, systemPrompt, userPrompt, thinkingLevel);
        var jsonBody = JsonSerializer.Serialize(payload);
        var maxAttempts = 3;

        Exception? lastException = null;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sw = Stopwatch.StartNew();

            try
            {
                var client = _httpClientFactory.CreateClient("SubtitleTranslator.Llm");
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(timeout);

                using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
                {
                    Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
                };

                if (!string.IsNullOrWhiteSpace(apiKey))
                {
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
                }

                using var resp = await client.SendAsync(req, cts.Token).ConfigureAwait(false);
                var body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                sw.Stop();

                if (!resp.IsSuccessStatusCode)
                {
                    var transient = resp.StatusCode == HttpStatusCode.TooManyRequests
                        || (int)resp.StatusCode >= 500;

                    var msg = $"LLM endpoint returned HTTP {(int)resp.StatusCode}: {Truncate(body, 300)}";
                    WriteDebugLogIfEnabled(settings, isPass1, model, thinkingLevel, attempt, (int)resp.StatusCode, sw.ElapsedMilliseconds, systemPrompt, userPrompt, null, null, null, msg);

                    if (transient && attempt < maxAttempts)
                    {
                        _logger.LogWarning("Transient LLM error on attempt {Attempt}/{Max}: {Message}", attempt, maxAttempts, msg);
                        await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    throw new HttpRequestException(msg);
                }

                using var doc = JsonDocument.Parse(body);
                var messageEl = doc.RootElement
                    .GetProperty("choices")[0]
                    .GetProperty("message");
                var content = messageEl.TryGetProperty("content", out var contentEl)
                    ? contentEl.GetString() ?? string.Empty
                    : string.Empty;
                var reasoningContent = messageEl.TryGetProperty("reasoning_content", out var rcEl)
                    ? rcEl.GetString()
                    : null;

                var usage = ParseTokenUsage(doc.RootElement);
                WriteDebugLogIfEnabled(settings, isPass1, model, thinkingLevel, attempt, (int)resp.StatusCode, sw.ElapsedMilliseconds, systemPrompt, userPrompt, reasoningContent, content, usage, null);
                return new LlmCompletionResult(StripThinkingTags(content), usage);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (attempt < maxAttempts)
            {
                sw.Stop();
                WriteDebugLogIfEnabled(settings, isPass1, model, thinkingLevel, attempt, 0, sw.ElapsedMilliseconds, systemPrompt, userPrompt, null, null, null, ex.Message);
                lastException = ex;
                _logger.LogWarning(ex, "LLM request attempt {Attempt}/{Max} failed; retrying.", attempt, maxAttempts);
                await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                sw.Stop();
                WriteDebugLogIfEnabled(settings, isPass1, model, thinkingLevel, attempt, 0, sw.ElapsedMilliseconds, systemPrompt, userPrompt, null, null, null, ex.Message);
                lastException = ex;
                break;
            }
        }

        throw new InvalidOperationException($"LLM request failed after {maxAttempts} attempts: {lastException?.Message}", lastException);
    }

    private void WriteDebugLogIfEnabled(
        EffectiveTranslationSettings settings,
        bool isPass1,
        string model,
        string thinkingLevel,
        int attempt,
        int httpStatus,
        long durationMs,
        string systemPrompt,
        string userPrompt,
        string? reasoningContent,
        string? content,
        LlmTokenUsage? usage,
        string? error)
    {
        if (!settings.EnableLlmDebugLog || _store is null)
        {
            return;
        }

        _store.AppendLlmDebugLog(
            new
            {
                timestampUtc = DateTime.UtcNow,
                pass = isPass1 ? "pass1" : "pass2",
                model = model.Trim(),
                thinkingLevel = string.IsNullOrEmpty(thinkingLevel) ? "default" : thinkingLevel,
                attempt,
                httpStatus,
                durationMs,
                promptTokens = usage?.PromptTokens ?? 0,
                completionTokens = usage?.CompletionTokens ?? 0,
                reasoningTokens = usage?.ReasoningTokens ?? 0,
                totalTokens = usage?.TotalTokens ?? 0,
                systemPrompt,
                userPrompt,
                reasoningContent,
                content,
                error
            },
            settings.LlmDebugLogRetentionDays);
    }

    /// <inheritdoc />
    public async Task<(bool Success, string Message, string? ModelEcho)> TestConnectionAsync(
        string baseUrl,
        string? apiKey,
        string model,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(model))
        {
            return (false, "Base URL and Model are required.", null);
        }

        try
        {
            var endpoint = BuildChatCompletionsUrl(baseUrl);
            var client = _httpClientFactory.CreateClient("SubtitleTranslator.Llm");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 10, 120)));

            var payload = new
            {
                model = model.Trim(),
                temperature = 0.0,
                max_tokens = 256,
                messages = new object[]
                {
                    new { role = "user", content = "Reply with OK only." }
                }
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };

            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
            }

            using var resp = await client.SendAsync(req, cts.Token).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return (false, $"HTTP {(int)resp.StatusCode}: {Truncate(body, 220)}", null);
            }

            using var doc = JsonDocument.Parse(body);
            var modelEcho = doc.RootElement.TryGetProperty("model", out var m) ? m.GetString() : model;
            var reply = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? string.Empty;
            var clean = StripThinkingTags(reply).Trim();
            return (true, $"Connected ({modelEcho}): \"{Truncate(clean, 60)}\"", modelEcho);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    /// <inheritdoc />
    public async Task<(bool Success, List<string> Models, string Message)> ListModelsAsync(
        string baseUrl,
        string? apiKey,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return (false, [], "Base URL is required.");
        }

        try
        {
            var endpoint = BuildModelsUrl(baseUrl);
            var client = _httpClientFactory.CreateClient("SubtitleTranslator.Llm");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 5, 60)));

            using var req = new HttpRequestMessage(HttpMethod.Get, endpoint);
            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
            }

            using var resp = await client.SendAsync(req, cts.Token).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return (false, [], $"HTTP {(int)resp.StatusCode}: {Truncate(body, 220)}");
            }

            var models = ParseModelIds(body);
            return models.Count > 0
                ? (true, models, $"Loaded {models.Count} model(s) from endpoint.")
                : (true, [], "Endpoint responded, but returned no model IDs.");
        }
        catch (Exception ex)
        {
            return (false, [], ex.Message);
        }
    }

    internal static List<string> ParseModelIds(string jsonBody)
    {
        var result = new List<string>();
        using var doc = JsonDocument.Parse(jsonBody);
        var root = doc.RootElement;

        if (root.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in dataEl.EnumerateArray())
            {
                if (item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                {
                    var id = idEl.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(id))
                    {
                        result.Add(id);
                    }
                }
            }
        }
        else if (root.TryGetProperty("models", out var modelsEl) && modelsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in modelsEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var id = item.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(id))
                    {
                        result.Add(id);
                    }
                }
                else if (item.ValueKind == JsonValueKind.Object)
                {
                    var id = item.TryGetProperty("id", out var idEl) ? idEl.GetString()?.Trim()
                        : item.TryGetProperty("name", out var nameEl) ? nameEl.GetString()?.Trim() : null;
                    if (!string.IsNullOrEmpty(id))
                    {
                        result.Add(id);
                    }
                }
            }
        }

        return result.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal static string BuildModelsUrl(string baseUrl)
    {
        var trimmed = baseUrl.Trim().TrimEnd('/');
        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^"/chat/completions".Length];
        }

        if (trimmed.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        return trimmed + "/models";
    }

    /// <summary>
    /// Strips reasoning blocks (&lt;think&gt;...&lt;/think&gt;) emitted by thinking models (Qwen3, DeepSeek-R1, etc.).
    /// </summary>
    public static string StripThinkingTags(string raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        return ThinkBlockRegex.Replace(raw, string.Empty).Trim();
    }

    /// <summary>
    /// Extracts the outermost JSON object or array from an LLM response (handling markdown fences and prose wrappers).
    /// </summary>
    public static string ExtractJsonPayload(string raw)
    {
        var cleaned = StripThinkingTags(raw);
        var fenceMatch = JsonFenceRegex.Match(cleaned);
        if (fenceMatch.Success)
        {
            return fenceMatch.Groups[1].Value.Trim();
        }

        var firstObj = cleaned.IndexOf('{');
        var lastObj = cleaned.LastIndexOf('}');
        if (firstObj >= 0 && lastObj > firstObj)
        {
            return cleaned[firstObj..(lastObj + 1)];
        }

        var firstArr = cleaned.IndexOf('[');
        var lastArr = cleaned.LastIndexOf(']');
        if (firstArr >= 0 && lastArr > firstArr)
        {
            return cleaned[firstArr..(lastArr + 1)];
        }

        return cleaned;
    }

    /// <summary>
    /// Extracts OpenAI-compatible token usage counts (prompt, completion, reasoning, total) from a response root.
    /// </summary>
    public static LlmTokenUsage ParseTokenUsage(JsonElement root)
    {
        var usage = new LlmTokenUsage { LlmCalls = 1 };
        if (!root.TryGetProperty("usage", out var u) || u.ValueKind != JsonValueKind.Object)
        {
            return usage;
        }

        if (u.TryGetProperty("prompt_tokens", out var pt) && pt.TryGetInt64(out var pVal))
        {
            usage.PromptTokens = pVal;
        }

        if (u.TryGetProperty("completion_tokens", out var ct) && ct.TryGetInt64(out var cVal))
        {
            usage.CompletionTokens = cVal;
        }

        if (u.TryGetProperty("total_tokens", out var tt) && tt.TryGetInt64(out var tVal))
        {
            usage.TotalTokens = tVal;
        }
        else
        {
            usage.TotalTokens = usage.PromptTokens + usage.CompletionTokens;
        }

        if (u.TryGetProperty("completion_tokens_details", out var details)
            && details.ValueKind == JsonValueKind.Object
            && details.TryGetProperty("reasoning_tokens", out var rt)
            && rt.TryGetInt64(out var rVal))
        {
            usage.ReasoningTokens = rVal;
        }

        return usage;
    }

    internal static string BuildChatCompletionsUrl(string baseUrl)
    {
        var trimmed = baseUrl.Trim().TrimEnd('/');
        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        return trimmed + "/chat/completions";
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "...";

    [GeneratedRegex(@"<think>[\s\S]*?</think>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CreateThinkBlockRegex();

    [GeneratedRegex(@"```(?:json)?\s*([\s\S]*?)\s*```", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CreateJsonFenceRegex();
}
