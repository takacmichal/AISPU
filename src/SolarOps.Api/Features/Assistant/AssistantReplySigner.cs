using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace SolarOps.Api.Features.Assistant;

/// <summary>
/// Signs the answers of the assistant, so a client can send back as <c>model</c> history only answers this API gave to the
/// same user (a forged model turn could steer the model). The signature is a time-limited Data Protection token over
/// SHA-256 of the user id and the exact answer text; it expires after <see cref="GeminiOptions.ConversationLifetimeHours"/>
/// and when the Data Protection keys change (e.g. a restart without persisted keys), which only ends the conversation.
/// </summary>
internal sealed class AssistantReplySigner(IDataProtectionProvider provider, IOptions<GeminiOptions> options)
{
    public const string Purpose = "SolarOps.Assistant.Reply.v1";

    private readonly ITimeLimitedDataProtector _protector = provider.CreateProtector(Purpose).ToTimeLimitedDataProtector();

    public string Sign(Guid? userId, string text) =>
        _protector.Protect(Digest(userId, text), TimeSpan.FromHours(options.Value.ConversationLifetimeHours));

    public bool IsValid(Guid? userId, string text, string? signature)
    {
        if (string.IsNullOrEmpty(signature))
        {
            return false;
        }

        try
        {
            var signed = _protector.Unprotect(signature, out _);
            return CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(signed), Encoding.ASCII.GetBytes(Digest(userId, text)));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return false;
        }
    }

    private static string Digest(Guid? userId, string text) =>
        Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes($"{userId?.ToString() ?? "anonymous"}\n{text}")));
}
