using Microsoft.Extensions.AI;

namespace Pmad.DiffGuard;

/// <summary>
/// Configuration options for <see cref="LlmDiffSecurityJudge"/>.
/// </summary>
public sealed class LlmDiffSecurityJudgeOptions
{
    /// <summary>
    /// Maximum bytes per diff chunk passed to the LLM judge. Default: 120,000 (~30,000 tokens).
    /// </summary>
    public int MaxChunkBytes { get; set; } = 120_000;

    /// <summary>
    /// Whether to compress large contiguous deletions to conserve prompt tokens. Default: false.
    /// </summary>
    public bool FilterDeletedLines { get; set; } = false;

    /// <summary>
    /// Maximum consecutive deleted lines retained before compression triggers when <see cref="FilterDeletedLines"/> is true. Default: 3.
    /// </summary>
    public int MaxConsecutiveDeletedLines { get; set; } = 3;

    /// <summary>
    /// Sampling temperature for the LLM judge request. Default: 0.0f (deterministic).
    /// </summary>
    public float Temperature { get; set; } = 0.0f;

    /// <summary>
    /// Optional model identifier override for the underlying chat client.
    /// </summary>
    public string? ModelId { get; set; }

    /// <summary>
    /// Whether to instruct the LLM judge to detect prompt injection attempts in diff comments/strings. Default: false.
    /// </summary>
    public bool IncludePromptInjectionCheck { get; set; } = false;

    /// <summary>
    /// Whether to return a high-severity finding if evaluation fails (e.g. timeout, malformed JSON, network error). Default: true.
    /// </summary>
    public bool FailClosedOnError { get; set; } = true;

    /// <summary>
    /// Optional custom system prompt overriding the default judge instructions.
    /// </summary>
    public string? CustomSystemPrompt { get; set; }

    /// <summary>
    /// Reasoning effort level requested for reasoning-capable LLM models. Default: <see cref="Microsoft.Extensions.AI.ReasoningEffort.Low"/>.
    /// </summary>
    public ReasoningEffort? ReasoningEffort { get; set; } = Microsoft.Extensions.AI.ReasoningEffort.Low;

    /// <summary>
    /// Per-request timeout for each LLM chunk evaluation. Default: 180 seconds.
    /// </summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(180);

    /// <summary>
    /// When <see langword="true"/>, runs a lightweight liveness probe after a chunk timeout and semantically splits the chunk in half if the backend responds. Default: true.
    /// </summary>
    public bool SplitChunkOnTimeout { get; set; } = true;

    /// <summary>
    /// Maximum recursive split depth when retrying timed-out chunks. Default: 3.
    /// </summary>
    public int MaxTimeoutSplitDepth { get; set; } = 3;

    /// <summary>
    /// Minimum chunk byte size below which timeout splitting stops. Default: 4,000 bytes.
    /// </summary>
    public int MinSplitChunkBytes { get; set; } = 4_000;

    /// <summary>
    /// Timeout for the lightweight liveness probe executed before splitting a timed-out chunk. Default: 30 seconds.
    /// </summary>
    public TimeSpan ProbeTimeout { get; set; } = TimeSpan.FromSeconds(30);
}
