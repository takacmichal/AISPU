using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace SolarOps.Api.Features.Assistant;

/// <summary>One message of the conversation with the assistant.</summary>
public sealed record AssistantChatMessage
{
    public const string UserRole = "user";
    public const string ModelRole = "model";

    /// <summary><c>user</c> for the person, <c>model</c> for an earlier answer of the assistant.</summary>
    [Required]
    public string? Role { get; init; }

    /// <summary>Plain text of the message.</summary>
    [Required]
    public string? Text { get; init; }
}

/// <summary>
/// The whole conversation; the last message is the new question of the user. Limits come from the <c>Gemini</c>
/// settings: at most <c>MaxMessages</c> messages of at most <c>MaxMessageLength</c> characters.
/// </summary>
public sealed record AssistantChatRequest : IValidatableObject
{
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
            else if (message.Text.Trim().Length > settings.MaxMessageLength)
            {
                yield return new ValidationResult(
                    $"Správa môže mať najviac {settings.MaxMessageLength} znakov.", [$"messages[{i}].text"]);
            }
        }

        if (Messages[^1] is { } last && last.Role != AssistantChatMessage.UserRole)
        {
            yield return new ValidationResult("Posledná správa musí byť od používateľa.", ["messages"]);
        }
    }
}

/// <summary>Answer of the assistant: plain Slovak text without HTML.</summary>
/// <param name="Reply">Text of the answer.</param>
public sealed record AssistantChatResponse(string Reply);

/// <summary>Plain-language explanation of a fault risk assessment.</summary>
/// <param name="Text">Slovak plain text without HTML.</param>
public sealed record RiskExplanationResponse(string Text);

/// <summary>Suggested title and description of a service ticket for a recommendation; nothing is created.</summary>
/// <param name="Title">Suggested title, at most 200 characters.</param>
/// <param name="Description">Suggested description, at most 2000 characters.</param>
/// <param name="Available">True for a real draft; false when a safety filter blocked it and title and description hold the refusal.</param>
public sealed record TicketDraftResponse(string Title, string Description, bool Available);
