using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;
using SolarOps.Api.Infrastructure.CurrentUser;

namespace SolarOps.Api.Features.Assistant;

/// <summary>One message of the conversation with the assistant.</summary>
public sealed record AssistantChatMessage
{
    public const string UserRole = "user";
    public const string ModelRole = "model";
    public const int MaxSignatureLength = 2000;

    /// <summary><c>user</c> for the person, <c>model</c> for an earlier answer of the assistant.</summary>
    [Required]
    public string? Role { get; init; }

    /// <summary>Plain text of the message; a <c>model</c> message must be the exact <c>reply</c> the API returned.</summary>
    [Required]
    public string? Text { get; init; }

    /// <summary>
    /// Required for <c>model</c> messages: the <c>replySignature</c> returned with that reply. It is bound to the user and the
    /// text and expires; an invalid one is 400 and the client starts a new conversation. Ignored for <c>user</c> messages.
    /// </summary>
    public string? Signature { get; init; }
}

/// <summary>
/// The whole conversation; the last message is the new question of the user. Limits come from the <c>Gemini</c>
/// settings: at most <c>MaxMessages</c> messages of at most <c>MaxMessageLength</c> characters.
/// </summary>
public sealed record AssistantChatRequest : IValidatableObject
{
    public const string ExpiredConversation = "Konverzácia vypršala alebo bola zmenená. Začnite novú konverzáciu.";

    /// <summary>Messages, oldest first; the last one must have the role <c>user</c>.</summary>
    [Required(ErrorMessage = "Konverzácia musí obsahovať aspoň jednu správu.")]
    public IReadOnlyList<AssistantChatMessage>? Messages { get; init; }

    /// <summary>Messages are in Slovak because the frontend shows them to the user as they are.</summary>
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Messages is null)
        {
            yield break;
        }

        var settings = (validationContext.GetService(typeof(IOptions<GeminiOptions>)) as IOptions<GeminiOptions>)?.Value
            ?? new GeminiOptions();
        var signer = validationContext.GetService(typeof(AssistantReplySigner)) as AssistantReplySigner;
        var userId = (validationContext.GetService(typeof(ICurrentUser)) as ICurrentUser)?.UserId;

        if (Messages.Count == 0)
        {
            yield return new ValidationResult("Konverzácia musí obsahovať aspoň jednu správu.", ["messages"]);
            yield break;
        }

        if (Messages.Count > settings.MaxMessages)
        {
            yield return new ValidationResult($"Konverzácia môže mať najviac {settings.MaxMessages} správ.", ["messages"]);
            yield break;
        }

        for (var i = 0; i < Messages.Count; i++)
        {
            var message = Messages[i];
            if (message is null)
            {
                yield return new ValidationResult("Správa nesmie chýbať.", [$"messages[{i}]"]);
                continue;
            }

            if (message.Role is not (AssistantChatMessage.UserRole or AssistantChatMessage.ModelRole))
            {
                yield return new ValidationResult("Rola správy musí byť user alebo model.", [$"messages[{i}].role"]);
            }

            if (message.Text is null || AssistantGuardrails.SanitizeInput(message.Text).Length == 0)
            {
                yield return new ValidationResult("Správa nesmie byť prázdna.", [$"messages[{i}].text"]);
            }
            else if (message.Role == AssistantChatMessage.UserRole && message.Text.Trim().Length > settings.MaxMessageLength)
            {
                yield return new ValidationResult(
                    $"Správa môže mať najviac {settings.MaxMessageLength} znakov.", [$"messages[{i}].text"]);
            }
            else if (message.Role == AssistantChatMessage.ModelRole && message.Text.Length > AssistantGuardrails.MaxReplyLength)
            {
                yield return new ValidationResult(
                    $"Odpoveď asistenta môže mať najviac {AssistantGuardrails.MaxReplyLength} znakov.", [$"messages[{i}].text"]);
            }
            else if (message.Role == AssistantChatMessage.ModelRole
                && (signer is null
                    || message.Signature is not { Length: <= AssistantChatMessage.MaxSignatureLength }
                    || !signer.IsValid(userId, message.Text, message.Signature)))
            {
                yield return new ValidationResult(ExpiredConversation, [$"messages[{i}].signature"]);
            }
        }

        if (Messages.Sum(m => m?.Text?.Length ?? 0) > settings.MaxConversationLength)
        {
            yield return new ValidationResult(
                $"Konverzácia je príliš dlhá (najviac {settings.MaxConversationLength} znakov). Začnite novú konverzáciu.", ["messages"]);
        }

        if (Messages[^1] is { } last && last.Role != AssistantChatMessage.UserRole)
        {
            yield return new ValidationResult("Posledná správa musí byť od používateľa.", ["messages"]);
        }
    }
}

/// <summary>Answer of the assistant: plain Slovak text without HTML.</summary>
/// <param name="Reply">Text of the answer.</param>
/// <param name="ReplySignature">Send it back unchanged as <c>signature</c> of this answer when it is part of the next request's history.</param>
public sealed record AssistantChatResponse(string Reply, string ReplySignature);

/// <summary>Plain-language explanation of a fault risk assessment.</summary>
/// <param name="Text">Slovak plain text without HTML.</param>
public sealed record RiskExplanationResponse(string Text);

/// <summary>Suggested title and description of a service ticket for a recommendation; nothing is created.</summary>
/// <param name="Title">Suggested title, at most 200 characters.</param>
/// <param name="Description">Suggested description, at most 2000 characters.</param>
/// <param name="Available">True for a real draft; false when a safety filter blocked it and title and description hold the refusal.</param>
public sealed record TicketDraftResponse(string Title, string Description, bool Available);
