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

    /// <summary>Model code, e.g. <c>gemini-3.8-flash</c>.</summary>
    [Required]
    [RegularExpression("^[A-Za-z0-9._-]+$")]
    public string Model { get; set; } = "gemini-3.8-flash";

    /// <summary>Base address of the Gemini API (generateContent is appended).</summary>
    [Required]
    public string BaseUrl { get; set; } = "https://generativelanguage.googleapis.com/v1beta";

    /// <summary>HTTP timeout of one Gemini call; a timeout answers 502.</summary>
    [Range(1, 300)]
    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>Rounds of function calls in one chat request before a fallback answer.</summary>
    [Range(1, 10)]
    public int MaxToolRounds { get; set; } = 5;

    /// <summary>Output limit of one Gemini call; on thinking models it includes the thinking tokens.</summary>
    [Range(64, 65536)]
    public int MaxOutputTokens { get; set; } = 1024;

    /// <summary>
    /// Thinking level of Gemini 3+ models (<c>low</c>, <c>medium</c>, <c>high</c>); empty leaves the model default.
    /// Low keeps the answers quick and leaves most of <see cref="MaxOutputTokens"/> for the answer.
    /// </summary>
    public string? ThinkingLevel { get; set; } = "low";

    /// <summary>Longest text of one chat message in characters.</summary>
    [Range(1, 10000)]
    public int MaxMessageLength { get; set; } = 1000;

    /// <summary>Most messages of one chat request (the whole conversation).</summary>
    [Range(1, 100)]
    public int MaxMessages { get; set; } = 20;

    /// <summary>Assistant requests per user and minute (all three endpoints together).</summary>
    [Range(1, 1000)]
    public int RateLimitPerMinute { get; set; } = 10;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ApiKey);
}
