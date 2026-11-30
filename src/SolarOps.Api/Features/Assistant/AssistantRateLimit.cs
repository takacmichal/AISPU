using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;
using SolarOps.Api.Infrastructure.CurrentUser;

namespace SolarOps.Api.Features.Assistant;

/// <summary>
/// Per-user limit of the assistant endpoints (policy <c>assistant</c>): a fixed window of
/// <see cref="GeminiOptions.RateLimitPerMinute"/> requests per minute, shared by all three endpoints. The global rate limiter
/// middleware runs before authentication, so it cannot see the user; this limiter is an endpoint filter that runs after it.
/// Partition: the user id, the client IP when the user has none.
/// </summary>
internal sealed class AssistantRateLimiter(IOptions<GeminiOptions> options) : IDisposable
{
    public const string PolicyName = "assistant";

    private readonly PartitionedRateLimiter<string> _limiter = PartitionedRateLimiter.Create<string, string>(key =>
        RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = options.Value.RateLimitPerMinute,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
        }));

    public RateLimitLease Acquire(string partitionKey) => _limiter.AttemptAcquire(partitionKey);

    public void Dispose() => _limiter.Dispose();
}

/// <summary>Applies <see cref="AssistantRateLimiter"/>; a rejected request gets 429 problem details with Retry-After.</summary>
internal sealed class AssistantRateLimitFilter(AssistantRateLimiter limiter) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var httpContext = context.HttpContext;
        var userId = httpContext.RequestServices.GetRequiredService<ICurrentUser>().UserId;
        var key = userId is { } id
            ? $"{AssistantRateLimiter.PolicyName}:user:{id}"
            : $"{AssistantRateLimiter.PolicyName}:ip:{httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown"}";

        using var lease = limiter.Acquire(key);
        if (!lease.IsAcquired)
        {
            if (lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
            {
                httpContext.Response.Headers.RetryAfter =
                    ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
            }

            return TypedResults.Problem(
                title: "Too many requests",
                detail: "Rate limit exceeded. Try again later.",
                statusCode: StatusCodes.Status429TooManyRequests);
        }

        return await next(context);
    }
}
