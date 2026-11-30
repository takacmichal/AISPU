using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace SolarOps.Api.Features.Assistant;

/// <summary>
/// A Gemini call failed (timeout, error status, unusable answer). The message is internal and never contains the prompt,
/// the answer or the key; API clients get a generic 502 problem.
/// </summary>
public sealed class GeminiException(string message, Exception? innerException = null) : Exception(message, innerException);

/// <summary>The assistant has no API key (<c>Gemini:ApiKey</c>); API clients get 503.</summary>
public sealed class GeminiNotConfiguredException() : Exception("The Gemini API key (Gemini:ApiKey) is not configured.");

/// <summary>A function call predicted by the model.</summary>
/// <param name="Name">Name of the declared function.</param>
/// <param name="Id">Id of the call; echoed in the function response when present.</param>
/// <param name="Args">Arguments, an empty object when the model sent none.</param>
internal sealed record GeminiFunctionCall(string Name, string? Id, JsonObject Args);

/// <summary>Parsed answer of generateContent.</summary>
/// <param name="Content">The model content to append to the conversation verbatim (keeps thought signatures and call ids).</param>
/// <param name="FunctionCalls">Function calls in the order of the parts.</param>
/// <param name="Text">Text parts joined, without thoughts.</param>
/// <param name="FinishReason">finishReason of the first candidate.</param>
/// <param name="BlockReason">promptFeedback.blockReason when the prompt was blocked.</param>
internal sealed record GeminiResult(
    JsonObject? Content,
    IReadOnlyList<GeminiFunctionCall> FunctionCalls,
    string Text,
    string? FinishReason,
    string? BlockReason)
{
    private static readonly HashSet<string> SafetyFinishReasons = new(StringComparer.Ordinal)
    {
        "SAFETY", "PROHIBITED_CONTENT", "BLOCKLIST", "SPII",
    };

    /// <summary>The prompt or the answer was stopped by a safety filter.</summary>
    public bool IsBlocked => BlockReason is not null || (FinishReason is { } reason && SafetyFinishReasons.Contains(reason));
}

/// <summary>One generateContent call.</summary>
/// <param name="SystemInstruction">Fixed instruction; never contains user text.</param>
/// <param name="Contents">Conversation (user / model contents with their parts).</param>
/// <param name="FunctionDeclarations">Declarations offered to the model; null or empty offers no tools.</param>
/// <param name="ResponseJsonSchema">JSON Schema of a structured answer; null for plain text.</param>
internal sealed record GeminiRequest(
    string SystemInstruction,
    JsonArray Contents,
    JsonArray? FunctionDeclarations = null,
    JsonObject? ResponseJsonSchema = null);

internal interface IGeminiClient
{
    bool IsConfigured { get; }

    Task<GeminiResult> GenerateAsync(GeminiRequest request, CancellationToken ct);
}

/// <summary>
/// Gemini REST client (<c>POST {BaseUrl}/models/{model}:generateContent</c>). The key goes in the <c>x-goog-api-key</c>
/// header, never in the URL or the log. Every failure is a <see cref="GeminiException"/>; only a cancellation by the caller passes through.
/// </summary>
internal sealed class GeminiClient(HttpClient http, IOptions<GeminiOptions> options, ILogger<GeminiClient> logger) : IGeminiClient
{
    /// <summary>All documented Gemini harm categories, each blocked from medium probability.</summary>
    private static readonly string[] HarmCategories =
    [
        "HARM_CATEGORY_HARASSMENT",
        "HARM_CATEGORY_HATE_SPEECH",
        "HARM_CATEGORY_SEXUALLY_EXPLICIT",
        "HARM_CATEGORY_DANGEROUS_CONTENT",
        "HARM_CATEGORY_JAILBREAK",
    ];

    public bool IsConfigured => options.Value.IsConfigured;

    public async Task<GeminiResult> GenerateAsync(GeminiRequest request, CancellationToken ct)
    {
        var settings = options.Value;
        if (!settings.IsConfigured)
        {
            throw new GeminiNotConfiguredException();
        }

        var uri = new Uri($"{settings.BaseUrl.TrimEnd('/')}/models/{Uri.EscapeDataString(settings.Model)}:generateContent");
        using var message = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = new StringContent(BuildBody(request, settings).ToJsonString(), Encoding.UTF8, "application/json"),
        };
        message.Headers.Add("x-goog-api-key", settings.ApiKey);

        try
        {
            using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                var status = await ReadErrorStatusAsync(response, ct);
                logger.LogWarning("Gemini returned {StatusCode} {ErrorStatus}", (int)response.StatusCode, status);
                throw new GeminiException($"Gemini returned {(int)response.StatusCode} ({status}).");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var root = await JsonNode.ParseAsync(stream, cancellationToken: ct) as JsonObject
                ?? throw new GeminiException("Gemini returned an empty answer.");
            return Parse(root);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new GeminiException("Gemini timed out.", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new GeminiException("Gemini cannot be reached.", ex);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            throw new GeminiException("Gemini returned an invalid answer.", ex);
        }
    }

    internal static JsonObject BuildBody(GeminiRequest request, GeminiOptions settings)
    {
        // temperature/topP/topK are deprecated since Gemini 3.6 (ignored now, an error in future models), so they are not sent.
        var generationConfig = new JsonObject { ["maxOutputTokens"] = settings.MaxOutputTokens };
        if (!string.IsNullOrWhiteSpace(settings.ThinkingLevel))
        {
            generationConfig["thinkingConfig"] = new JsonObject { ["thinkingLevel"] = settings.ThinkingLevel.Trim() };
        }

        if (request.ResponseJsonSchema is { } schema)
        {
            generationConfig["responseMimeType"] = "application/json";
            generationConfig["responseJsonSchema"] = schema.DeepClone();
        }

        var safetySettings = new JsonArray();
        foreach (var category in HarmCategories)
        {
            safetySettings.Add(new JsonObject { ["category"] = category, ["threshold"] = "BLOCK_MEDIUM_AND_ABOVE" });
        }

        var body = new JsonObject
        {
            ["systemInstruction"] = new JsonObject
            {
                ["parts"] = new JsonArray(new JsonObject { ["text"] = request.SystemInstruction }),
            },
            ["contents"] = request.Contents.DeepClone(),
            ["safetySettings"] = safetySettings,
            ["generationConfig"] = generationConfig,
        };

        if (request.FunctionDeclarations is { Count: > 0 } declarations)
        {
            body["tools"] = new JsonArray(new JsonObject { ["functionDeclarations"] = declarations.DeepClone() });
            body["toolConfig"] = new JsonObject
            {
                ["functionCallingConfig"] = new JsonObject { ["mode"] = "AUTO" },
            };
        }

        return body;
    }

    internal static GeminiResult Parse(JsonObject root)
    {
        var blockReason = root["promptFeedback"]?["blockReason"]?.GetValue<string>();
        if ((root["candidates"] as JsonArray)?.FirstOrDefault() is not JsonObject candidate)
        {
            return blockReason is not null
                ? new GeminiResult(null, [], string.Empty, null, blockReason)
                : throw new GeminiException("Gemini returned no candidate.");
        }

        var finishReason = candidate["finishReason"]?.GetValue<string>();
        var content = candidate["content"] as JsonObject;
        var calls = new List<GeminiFunctionCall>();
        var text = new StringBuilder();
        foreach (var part in (content?["parts"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (part["functionCall"] is JsonObject call)
            {
                var name = call["name"]?.GetValue<string>() ?? string.Empty;
                var args = call["args"] as JsonObject;
                calls.Add(new GeminiFunctionCall(name, call["id"]?.GetValue<string>(), (JsonObject?)args?.DeepClone() ?? new JsonObject()));
                continue;
            }

            if (part["thought"]?.GetValue<bool>() == true)
            {
                continue;
            }

            if (part["text"]?.GetValue<string>() is { } partText)
            {
                text.Append(partText);
            }
        }

        JsonObject? modelContent = null;
        if (content is not null)
        {
            modelContent = (JsonObject)content.DeepClone();
            modelContent["role"] = "model";
        }

        return new GeminiResult(modelContent, calls, text.ToString(), finishReason, blockReason);
    }

    /// <summary>Only the status name of a Google error (e.g. INVALID_ARGUMENT); the message may quote the request.</summary>
    private static async Task<string> ReadErrorStatusAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            return JsonNode.Parse(body)?["error"]?["status"]?.GetValue<string>() ?? "unknown";
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return "unknown";
        }
    }
}
