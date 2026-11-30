using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using SolarOps.Api.Features.Installations;
using SolarOps.Api.Features.Maintenance;
using SolarOps.Api.Infrastructure.CurrentUser;
using SolarOps.Api.Infrastructure.Errors;

namespace SolarOps.Api.Features.Assistant;

public interface IAssistantService
{
    /// <summary>Answers the last user message of the conversation; read-only tools run as the current user.</summary>
    Task<AssistantChatResponse> ChatAsync(AssistantChatRequest request, CancellationToken ct);

    /// <summary>Explains a visible fault risk assessment; 404 for a missing or foreign one.</summary>
    Task<RiskExplanationResponse> ExplainRiskAsync(Guid assessmentId, CancellationToken ct);

    /// <summary>Drafts the title and description of a ticket for a recommendation; creates nothing.</summary>
    Task<TicketDraftResponse> DraftTicketAsync(Guid recommendationId, CancellationToken ct);
}

/// <summary>
/// The AI assistant (Gemini). User text goes only into user contents, never into the system instruction. The model gets
/// only technical data through the tools or the prompts, and its answer is filtered before it reaches the client.
/// The log holds metadata only (user, endpoint, tools, finish reason, duration), never the prompt or the answer.
/// </summary>
internal sealed class AssistantService(
    IGeminiClient gemini,
    IAssistantTools tools,
    IMaintenanceRiskService risks,
    IMaintenanceRecommendationService recommendations,
    IInstallationService installations,
    ICurrentUser currentUser,
    AssistantUsageLimiter limiter,
    AssistantReplySigner signer,
    IOptions<GeminiOptions> options,
    ILogger<AssistantService> logger) : IAssistantService
{
    public const int DraftTitleMaxLength = 200;
    public const int DraftDescriptionMaxLength = 2000;

    /// <summary>Title of the draft when a safety filter blocked it; the description is the refusal.</summary>
    public const string BlockedDraftTitle = "Návrh tiketu nie je k dispozícii";

    private const string MaxTokensFinishReason = "MAX_TOKENS";

    /// <summary>Calls answered in one round; further parallel calls get an error response.</summary>
    private const int MaxCallsPerRound = 5;

    private const string FaultCauseGlossary =
        "Príčiny porúch: Soiling = znečistenie panelov, Shading = tienenie, StringOutage = výpadok stringu, "
        + "Derating = obmedzenie výkonu meniča, InverterFault = porucha meniča, None = bez poruchy.";

    private const string ExplanationInstruction =
        AssistantGuardrails.SystemInstruction + "\n\n"
        + "Úloha: Používateľ dostane údaje jedného posúdenia rizika poruchy elektrárne vo formáte JSON. Vysvetli ich zrozumiteľne "
        + "aj pre neodborníka v najviac šiestich vetách obyčajného textu: čo znamená hodnota rizika v porovnaní s prahom upozornenia "
        + "(riziko je skóre modelu na porovnanie elektrární, nie presná pravdepodobnosť), ktorá porucha je najpravdepodobnejšia, "
        + "čo ju zvyčajne spôsobuje a čo sa s tým dá urobiť. Keď je riziko pod prahom, povedz, že nie je dôvod na zásah. "
        + FaultCauseGlossary;

    private const string TicketDraftInstruction =
        AssistantGuardrails.SystemInstruction + "\n\n"
        + "Úloha: Používateľ dostane údaje odporúčanej údržby elektrárne vo formáte JSON. Navrhni servisný tiket: vráť JSON "
        + "s poľami title (najviac 120 znakov, výstižný názov s akciou a elektrárňou) a description (najviac 1500 znakov: čo sa "
        + "má urobiť, prečo, pravdepodobná príčina, očakávaná strata a termín). Používaj len hodnoty z údajov. "
        + "Akcie: Monitor = sledovanie, RemoteDiagnostics = vzdialená diagnostika, CustomerCheck = kontrola zákazníkom zo zeme, "
        + "PreventiveInspection = preventívna kontrola pri plánovanej návšteve, PanelCleaning = čistenie panelov, "
        + "TechnicianVisit = výjazd technika, VegetationTrimming = orezanie vegetácie. " + FaultCauseGlossary;

    private static readonly JsonObject TicketDraftSchema = new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["title"] = new JsonObject
            {
                ["type"] = "string", ["description"] = "Názov tiketu, najviac 120 znakov.", ["maxLength"] = DraftTitleMaxLength,
            },
            ["description"] = new JsonObject
            {
                ["type"] = "string", ["description"] = "Popis tiketu, najviac 1500 znakov.", ["maxLength"] = DraftDescriptionMaxLength,
            },
        },
        ["required"] = new JsonArray("title", "description"),
    };

    public Task<AssistantChatResponse> ChatAsync(AssistantChatRequest request, CancellationToken ct) =>
        RunAsync("chat", async (log, token) =>
        {
            using var chat = limiter.BeginChat(UserKey);
            var contents = new JsonArray();
            foreach (var message in request.Messages!)
            {
                contents.Add(TextContent(message.Role!, AssistantGuardrails.SanitizeInput(message.Text!)));
            }

            var declarations = tools.DeclarationsForCurrentUser();
            for (var round = 0; ; round++)
            {
                var result = await GenerateAsync(new GeminiRequest(AssistantGuardrails.SystemInstruction, contents, declarations), token);
                log.FinishReason = result.BlockReason ?? result.FinishReason;
                if (result.IsBlocked)
                {
                    return SignedReply(AssistantGuardrails.RefusalText);
                }

                if (result.FunctionCalls.Count == 0)
                {
                    return SignedReply(TextAnswer(result));
                }

                if (round >= options.Value.MaxToolRounds || result.Content is null)
                {
                    log.FinishReason = "TOOL_ROUNDS_EXCEEDED";
                    return SignedReply(AssistantGuardrails.ToolRoundsExceededText);
                }

                // The model content goes back unchanged: Gemini 3+ validates the thought signatures of its function calls.
                contents.Add(result.Content);
                var responses = new JsonArray();
                for (var i = 0; i < result.FunctionCalls.Count; i++)
                {
                    var call = result.FunctionCalls[i];
                    log.Tools.Add(call.Name.Length <= 64 ? call.Name : call.Name[..64]);
                    // Sequential on purpose: the tools share the scoped DbContext.
                    var output = i < MaxCallsPerRound
                        ? await tools.ExecuteAsync(call.Name, call.Args, token)
                        : new JsonObject { ["error"] = $"At most {MaxCallsPerRound} calls are answered at once." };
                    var functionResponse = new JsonObject { ["name"] = call.Name, ["response"] = output };
                    if (call.Id is not null)
                    {
                        functionResponse["id"] = call.Id;
                    }

                    responses.Add(new JsonObject { ["functionResponse"] = functionResponse });
                }

                contents.Add(new JsonObject { ["role"] = AssistantChatMessage.UserRole, ["parts"] = responses });
            }
        }, ct);

    public Task<RiskExplanationResponse> ExplainRiskAsync(Guid assessmentId, CancellationToken ct) =>
        RunAsync("risk-explanation", async (log, token) =>
        {
            var risk = await risks.GetAsync(assessmentId, token);
            var data = new
            {
                installationName = FreeText.Of(risk.InstallationName),
                plannedPowerKwp = await PlannedPowerAsync(risk.InstallationId, token),
                day = risk.Day,
                risk = Math.Round(risk.Risk, 3),
                riskThreshold = Math.Round(risk.RiskThreshold, 3),
                aboveThreshold = risk.Risk >= risk.RiskThreshold,
                likelyCause = risk.LikelyCause,
                probabilities = risk.Probabilities,
                modelVersion = risk.ModelVersion,
            };

            var result = await GenerateAsync(new GeminiRequest(ExplanationInstruction, DataContents(data)), token);
            log.FinishReason = result.BlockReason ?? result.FinishReason;
            return new RiskExplanationResponse(result.IsBlocked ? AssistantGuardrails.RefusalText : TextAnswer(result));
        }, ct);

    public Task<TicketDraftResponse> DraftTicketAsync(Guid recommendationId, CancellationToken ct) =>
        RunAsync("ticket-draft", async (log, token) =>
        {
            var r = await recommendations.GetAsync(recommendationId, token);
            var data = new
            {
                installationName = FreeText.Of(r.InstallationName),
                plannedPowerKwp = await PlannedPowerAsync(r.InstallationId, token),
                assessedDay = r.Day,
                action = r.Action,
                rule = r.Rule,
                likelyCause = r.LikelyCause,
                risk = Math.Round(r.Risk, 3),
                riskThreshold = Math.Round(r.RiskThreshold, 3),
                expectedLossKwh = Math.Round(r.ExpectedLossKwh, 1),
                expectedLossEur = r.ExpectedLossEur,
                costEur = r.CostEur,
                benefitEur = r.BenefitEur,
                netBenefitEur = r.NetBenefitEur,
                dueOn = r.DueOn,
                priority = r.Priority,
                rainExpected = r.RainExpected,
                plannedVisitOn = r.PlannedVisitOn,
                // Generated by the decision table, but redacted anyway in case it was edited by a person.
                rationale = FreeText.Of(r.Rationale, 1000),
            };

            var result = await GenerateAsync(
                new GeminiRequest(TicketDraftInstruction, DataContents(data), ResponseJsonSchema: TicketDraftSchema), token);
            log.FinishReason = result.BlockReason ?? result.FinishReason;
            if (result.IsBlocked)
            {
                return new TicketDraftResponse(BlockedDraftTitle, AssistantGuardrails.RefusalText, Available: false);
            }

            // Cut-off JSON cannot be parsed reliably; MaxOutputTokens (thinking included) is too low for the draft.
            return result.FinishReason == MaxTokensFinishReason
                ? throw new GeminiException("The ticket draft was cut off at Gemini:MaxOutputTokens (finish reason MAX_TOKENS).")
                : ParseDraft(RequireText(result));
        }, ct);

    /// <summary>Checks the structured answer; anything unusable is a <see cref="GeminiException"/> (502).</summary>
    internal static TicketDraftResponse ParseDraft(string json)
    {
        if (AssistantGuardrails.LeaksInstruction(json) || AssistantGuardrails.LeaksInstruction(AssistantGuardrails.CleanOutput(json)))
        {
            throw new GeminiException("The ticket draft leaks the instruction.");
        }

        JsonObject? draft;
        try
        {
            draft = JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException ex)
        {
            throw new GeminiException("The ticket draft is not valid JSON.", ex);
        }

        var title = Clean(draft?["title"]);
        var description = Clean(draft?["description"]);
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(description))
        {
            throw new GeminiException("The ticket draft has an empty title or description.");
        }

        return new TicketDraftResponse(
            AssistantGuardrails.Truncate(title, DraftTitleMaxLength),
            AssistantGuardrails.Truncate(description, DraftDescriptionMaxLength),
            Available: true);

        // The fields are checked again after parsing and cleaning: JSON escapes, tags or invisible characters could hide the marker.
        static string? Clean(JsonNode? node)
        {
            if (node is not JsonValue value || !value.TryGetValue<string>(out var text))
            {
                return null;
            }

            var cleaned = AssistantGuardrails.CleanOutput(text);
            return AssistantGuardrails.LeaksInstruction(text) || AssistantGuardrails.LeaksInstruction(cleaned)
                ? throw new GeminiException("The ticket draft leaks the instruction.")
                : cleaned;
        }
    }

    private string UserKey => currentUser.UserId?.ToString() ?? "anonymous";

    /// <summary>
    /// Common frame of the endpoints: 503 without a key, the overall deadline (<see cref="GeminiOptions.RequestTimeoutSeconds"/>,
    /// a timeout is a <see cref="GeminiException"/>, so 502) and one metadata log line.
    /// </summary>
    private async Task<T> RunAsync<T>(string endpoint, Func<CallLog, CancellationToken, Task<T>> work, CancellationToken ct)
    {
        EnsureConfigured();
        var log = new CallLog(endpoint);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(options.Value.RequestTimeoutSeconds));
        try
        {
            return await work(log, deadline.Token);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            log.Failure = "Deadline exceeded.";
            throw new GeminiException("The assistant request exceeded its deadline.", ex);
        }
        catch (GeminiException ex)
        {
            log.Failure = ex.Message;
            throw;
        }
        catch (AssistantLimitException ex)
        {
            log.Failure = $"Limit {ex.StatusCode}.";
            throw;
        }
        finally
        {
            Log(log);
        }
    }

    /// <summary>One Gemini call within the cost limits: a slot of the global cap, then one call of the daily quota.</summary>
    private async Task<GeminiResult> GenerateAsync(GeminiRequest request, CancellationToken ct)
    {
        using var slot = await limiter.AcquireCallSlotAsync(ct);
        limiter.ConsumeDailyCall(UserKey);
        return await gemini.GenerateAsync(request, ct);
    }

    private AssistantChatResponse SignedReply(string reply) => new(reply, signer.Sign(currentUser.UserId, reply));

    private void EnsureConfigured()
    {
        if (!gemini.IsConfigured)
        {
            throw new GeminiNotConfiguredException();
        }
    }

    /// <summary>Planned power of a visible installation; null when it is not set or not visible.</summary>
    private async Task<decimal?> PlannedPowerAsync(Guid installationId, CancellationToken ct)
    {
        try
        {
            return (await installations.GetAsync(installationId, ct)).Installation.PlannedPowerKwp;
        }
        catch (NotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// The filtered text answer. One cut off at the output token limit keeps its text and says so; without any text it is 502.
    /// </summary>
    private static string TextAnswer(GeminiResult result)
    {
        var text = RequireText(result);
        if (result.FinishReason != MaxTokensFinishReason)
        {
            return AssistantGuardrails.FilterOutput(text);
        }

        var cut = AssistantGuardrails.FilterOutput(text, AssistantGuardrails.MaxReplyLength - AssistantGuardrails.TruncatedSuffix.Length);
        return cut == AssistantGuardrails.RefusalText ? cut : cut + AssistantGuardrails.TruncatedSuffix;
    }

    private static string RequireText(GeminiResult result)
    {
        var text = result.Text.Trim();
        return text.Length > 0 ? text : throw new GeminiException($"Gemini returned no text (finish reason {result.FinishReason}).");
    }

    private static JsonObject TextContent(string role, string text) => new()
    {
        ["role"] = role,
        ["parts"] = new JsonArray(new JsonObject { ["text"] = text }),
    };

    private static JsonArray DataContents(object data) =>
        new(TextContent(AssistantChatMessage.UserRole, "Údaje (JSON):\n" + JsonSerializer.Serialize(data, AssistantTools.Json)));

    private void Log(CallLog log) =>
        logger.LogInformation(
            "Assistant {Endpoint} for user {UserId}: tools [{Tools}], finish reason {FinishReason}, failure {Failure}, {ElapsedMs} ms",
            log.Endpoint,
            currentUser.UserId,
            string.Join(", ", log.Tools),
            log.FinishReason ?? "none",
            log.Failure ?? "none",
            (long)Stopwatch.GetElapsedTime(log.Started).TotalMilliseconds);

    private sealed class CallLog(string endpoint)
    {
        public string Endpoint { get; } = endpoint;

        public long Started { get; } = Stopwatch.GetTimestamp();

        public List<string> Tools { get; } = [];

        public string? FinishReason { get; set; }

        /// <summary>Internal message of a <see cref="GeminiException"/>; never contains the prompt or the answer.</summary>
        public string? Failure { get; set; }
    }
}
