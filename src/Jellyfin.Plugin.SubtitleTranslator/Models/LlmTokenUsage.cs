namespace Jellyfin.Plugin.SubtitleTranslator.Models;

/// <summary>
/// Accumulated LLM token usage reported by OpenAI-compatible /chat/completions endpoints.
/// </summary>
public sealed class LlmTokenUsage
{
    public long PromptTokens { get; set; }
    public long CompletionTokens { get; set; }
    public long ReasoningTokens { get; set; }
    public long TotalTokens { get; set; }
    public int LlmCalls { get; set; }

    public void Add(LlmTokenUsage? other)
    {
        if (other is null)
        {
            return;
        }

        PromptTokens += other.PromptTokens;
        CompletionTokens += other.CompletionTokens;
        ReasoningTokens += other.ReasoningTokens;
        TotalTokens += other.TotalTokens;
        LlmCalls += other.LlmCalls;
    }

    public LlmTokenUsage Clone() => new()
    {
        PromptTokens = PromptTokens,
        CompletionTokens = CompletionTokens,
        ReasoningTokens = ReasoningTokens,
        TotalTokens = TotalTokens,
        LlmCalls = LlmCalls
    };
}

/// <summary>
/// Single active-provider token counter that automatically resets whenever the configured LLM provider changes.
/// </summary>
public sealed class ProviderUsageStats
{
    public string ProviderKey { get; set; } = string.Empty;
    public long PromptTokens { get; set; }
    public long CompletionTokens { get; set; }
    public long ReasoningTokens { get; set; }
    public long TotalTokens { get; set; }
    public int LlmCalls { get; set; }
    public DateTime StartedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}
