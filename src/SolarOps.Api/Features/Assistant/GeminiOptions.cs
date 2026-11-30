using System.ComponentModel.DataAnnotations;

namespace SolarOps.Api.Features.Assistant;

/// <summary>
/// Gemini settings of the AI assistant (<c>Gemini</c> section). The API key is a secret: locally from
/// <c>dotnet user-secrets</c>, in Docker and Azure from the <c>Gemini__ApiKey</c> environment variable, never from git.
/// With an empty key the API still starts and the assistant endpoints answer 503.
/// </summary>
public sealed class GeminiOptions
{
    public const string SectionName = "Gemini";

    /// <summary>Gemini API key; empty disables the assistant.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Model code, e.g. <c>gemini-3.5-flash-lite</c>.</summary>
    [Required]
    [RegularExpression("^[A-Za-z0-9._-]+$")]
    public string Model { get; set; } = "gemini-3.5-flash-lite";

    /// <summary>Base address of the Gemini API (generateContent is appended).</summary>
    [Required]
    public string BaseUrl { get; set; } = "https://generativelanguage.googleapis.com/v1beta";

    /// <summary>HTTP timeout of one Gemini call; a timeout answers 502.</summary>
    [Range(1, 300)]
    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>Rounds of function calls in one chat request before a fallback answer.</summary>
    [Range(1, 10)]
    public int MaxToolRounds { get; set; } = 3;

    /// <summary>Output limit of one Gemini call; on thinking models it includes the thinking tokens.</summary>
    [Range(64, 65536)]
    public int MaxOutputTokens { get; set; } = 4096;

    /// <summary>
    /// Thinking level of Gemini 3+ models (<c>low</c>, <c>medium</c>, <c>high</c>); empty leaves the model default.
    /// Not sent by default, because Flash-Lite models may not accept it; set e.g. <c>low</c> for Flash models.
    /// </summary>
    public string? ThinkingLevel { get; set; }

    /// <summary>
    /// Harm categories sent to Gemini with <c>BLOCK_MEDIUM_AND_ABOVE</c>; empty entries are skipped. Null uses
    /// <see cref="DefaultSafetyCategories"/>. If Gemini rejects a category (400 about safety_settings), remove it here.
    /// </summary>
    public string[]? SafetyCategories { get; set; }

    /// <summary>All harm categories of the generateContent reference, including the jailbreak filter.</summary>
    public static readonly IReadOnlyList<string> DefaultSafetyCategories =
    [
        "HARM_CATEGORY_HARASSMENT",
        "HARM_CATEGORY_HATE_SPEECH",
        "HARM_CATEGORY_SEXUALLY_EXPLICIT",
        "HARM_CATEGORY_DANGEROUS_CONTENT",
        "HARM_CATEGORY_JAILBREAK",
    ];

    /// <summary>The categories actually sent.</summary>
    public IReadOnlyList<string> EffectiveSafetyCategories =>
        SafetyCategories is null
            ? DefaultSafetyCategories
            : SafetyCategories.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>Longest text of one <c>user</c> chat message in characters (a <c>model</c> message may be a whole reply).</summary>
    [Range(1, 10000)]
    public int MaxMessageLength { get; set; } = 1000;

    /// <summary>Most messages of one chat request (the whole conversation).</summary>
    [Range(1, 100)]
    public int MaxMessages { get; set; } = 20;

    /// <summary>Longest conversation of one chat request: the characters of all messages together.</summary>
    [Range(1, 200000)]
    public int MaxConversationLength { get; set; } = 30000;

    /// <summary>Assistant requests per user and minute (all three endpoints together).</summary>
    [Range(1, 1000)]
    public int RateLimitPerMinute { get; set; } = 10;

    /// <summary>Gemini calls per user and UTC day, every call counts (each tool round too). Limits the cost of one account.</summary>
    [Range(1, 100000)]
    public int DailyCallsPerUser { get; set; } = 200;

    /// <summary>Gemini calls in flight across all users; a call waits a few seconds for a free slot, then 503.</summary>
    [Range(1, 100)]
    public int MaxConcurrentCalls { get; set; } = 4;

    /// <summary>Deadline of one assistant request including all tool rounds; when it passes the answer is 502.</summary>
    [Range(1, 600)]
    public int RequestTimeoutSeconds { get; set; } = 45;

    /// <summary>How long a signed answer may be sent back as history before the conversation expires.</summary>
    [Range(1, 720)]
    public int ConversationLifetimeHours { get; set; } = 24;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ApiKey);
}
