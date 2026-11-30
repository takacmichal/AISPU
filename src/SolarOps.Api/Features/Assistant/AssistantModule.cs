using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using SolarOps.Api.Infrastructure.Identity;
using SolarOps.Api.Infrastructure.Modules;
using SolarOps.Api.Infrastructure.Validation;

namespace SolarOps.Api.Features.Assistant;

/// <summary>
/// AI assistant on Gemini: a chat over the user's own data through read-only tools, an explanation of a fault risk and
/// a draft of a ticket for a maintenance recommendation. Nothing is created or changed. Without <c>Gemini:ApiKey</c> the
/// endpoints answer 503.
/// </summary>
public sealed class AssistantModule : IModule
{
    private const string NotConfiguredDetail = "AI assistant is not configured.";
    private const string UnavailableDetail = "AI assistant is unavailable. Try again later.";

    /// <summary>Largest request body of the assistant endpoints: 20 messages with long replies and their signatures fit.</summary>
    private const long MaxRequestBodyBytes = 256 * 1024;

    public void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<GeminiOptions>()
            .Bind(configuration.GetSection(GeminiOptions.SectionName))
            .ValidateDataAnnotations()
            // The key travels in a header, so plain http is allowed only for a local stub.
            .Validate(
                o => Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var uri)
                    && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)),
                "Gemini:BaseUrl must be an absolute https address (http only for localhost).")
            .Validate(
                o => o.EffectiveSafetyCategories.All(c => c.StartsWith("HARM_CATEGORY_", StringComparison.Ordinal) && c.All(ch => char.IsAsciiLetterUpper(ch) || ch == '_')),
                "Gemini:SafetyCategories may contain only HARM_CATEGORY_* names.")
            .ValidateOnStart();

        services.AddHttpClient<IGeminiClient, GeminiClient>()
            .ConfigureHttpClient((provider, client) =>
            {
                var settings = provider.GetRequiredService<IOptions<GeminiOptions>>().Value;
                client.Timeout = TimeSpan.FromSeconds(Math.Max(1, settings.TimeoutSeconds));
            })
            .RedactLoggedHeaders(["x-goog-api-key"]);

        // Signs the answers that come back as model history; the default key ring, as the password reset tokens use.
        services.AddDataProtection();
        services.AddSingleton<AssistantReplySigner>();
        services.AddSingleton<AssistantUsageLimiter>();
        services.AddSingleton<AssistantRateLimiter>();
        services.AddScoped<IAssistantTools, AssistantTools>();
        services.AddScoped<IAssistantService, AssistantService>();
    }

    public void MapEndpoints(IEndpointRouteBuilder endpoints)
    {
        // The rate limit filter is on the group, so it runs before the validation of each endpoint.
        var group = endpoints.MapGroup("/api/assistant")
            .WithTags("Assistant")
            .WithMetadata(new RequestSizeLimitAttribute(MaxRequestBodyBytes))
            .AddEndpointFilter<AssistantRateLimitFilter>();

        group.MapPost("/chat", Chat)
            .WithName("AssistantChat")
            .WithSummary("Ask the AI assistant about the user's installations, production, risks, recommendations and tickets")
            .WithDescription("Send the whole conversation (oldest first, the last message with role user). Every model message must be "
                + "the exact reply of an earlier answer with its replySignature as signature (bound to the user, expires); otherwise 400 on "
                + "messages[i].signature and the client starts a new conversation. The assistant reads data "
                + "through read-only tools as the current user, so a customer gets only its own data; it never creates or changes anything. "
                + "A request blocked by the safety filters is 200 with a fixed refusal. Limits: Gemini:MaxMessages messages, a user message of at most "
                + "Gemini:MaxMessageLength characters, a model message of at most 4000, Gemini:MaxConversationLength in total, Gemini:RateLimitPerMinute requests per user and "
                + "minute (all assistant endpoints), Gemini:DailyCallsPerUser Gemini calls per user and UTC day, one chat at a time per user (429). "
                + "503: no API key configured, too many calls in flight or the Gemini quota is exhausted; 502: Gemini failed or the request exceeded its deadline.")
            .WithValidation<AssistantChatRequest>()
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .RequireAuthorization(AuthorizationPolicies.AssistantUse);

        // Same policy as GET /api/maintenance/risks/{id}.
        group.MapPost("/risks/{assessmentId:guid}/explanation", ExplainRisk)
            .WithName("ExplainRiskAssessment")
            .WithSummary("Plain-language explanation of a fault risk assessment")
            .WithDescription("Gemini explains the stored assessment (risk, threshold, likely cause, probabilities) in Slovak. "
                + "An assessment of another customer's installation is 404. 503: no API key configured; 502: Gemini failed or timed out.")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .RequireAuthorization(AuthorizationPolicies.ProductionRead);

        // Same policy as the maintenance recommendations.
        group.MapPost("/recommendations/{id:guid}/ticket-draft", DraftTicket)
            .WithName("DraftRecommendationTicket")
            .WithSummary("Suggested ticket title and description for a maintenance recommendation")
            .WithDescription("Only drafts text (title at most 200, description at most 2000 characters); nothing is created. "
                + "Accepting the recommendation still creates the ticket. A draft blocked by the safety filters is 200 with available false, "
                + "a fixed title and the refusal as the description; a real draft has available true. 503: no API key configured; 502: Gemini failed, timed out or returned an unusable draft.")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .RequireAuthorization(AuthorizationPolicies.TicketsManage);
    }

    internal static Task<Results<Ok<AssistantChatResponse>, ProblemHttpResult>> Chat(
        AssistantChatRequest request, IAssistantService service, CancellationToken ct) =>
        Run(() => service.ChatAsync(request, ct));

    internal static Task<Results<Ok<RiskExplanationResponse>, ProblemHttpResult>> ExplainRisk(
        Guid assessmentId, IAssistantService service, CancellationToken ct) =>
        Run(() => service.ExplainRiskAsync(assessmentId, ct));

    internal static Task<Results<Ok<TicketDraftResponse>, ProblemHttpResult>> DraftTicket(
        Guid id, IAssistantService service, CancellationToken ct) =>
        Run(() => service.DraftTicketAsync(id, ct));

    /// <summary>Maps the Gemini failures; a missing record (404) goes through the global exception handler.</summary>
    private static async Task<Results<Ok<T>, ProblemHttpResult>> Run<T>(Func<Task<T>> action)
    {
        try
        {
            return TypedResults.Ok(await action());
        }
        catch (AssistantLimitException ex)
        {
            return TypedResults.Problem(ex.Message, statusCode: ex.StatusCode);
        }
        catch (GeminiNotConfiguredException)
        {
            return TypedResults.Problem(NotConfiguredDetail, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        catch (GeminiException)
        {
            return TypedResults.Problem(UnavailableDetail, statusCode: StatusCodes.Status502BadGateway);
        }
    }
}
