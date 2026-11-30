using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Options;

namespace SolarOps.Api.Features.Assistant;

/// <summary>A cost or load limit of the assistant was hit; the detail is Slovak and goes to the client as it is.</summary>
public sealed class AssistantLimitException(int statusCode, string detail) : Exception(detail)
{
    public const string DailyQuotaDetail = "Denný limit AI asistenta je vyčerpaný, skúste to zajtra.";
    public const string BusyDetail = "AI asistent je momentálne vyťažený, skúste to o chvíľu.";
    public const string OverloadedDetail = "AI asistent je dočasne preťažený, skúste to neskôr.";
    public const string ChatInProgressDetail = "Predchádzajúca otázka sa ešte spracúva. Počkajte na odpoveď.";

    public int StatusCode { get; } = statusCode;
}

/// <summary>
/// Cost limits of the assistant, in memory (the API runs as one replica): a daily quota of Gemini calls per user and UTC
/// day (every call counts, tool rounds too), a global cap of calls in flight and one chat at a time per user.
/// </summary>
internal sealed class AssistantUsageLimiter(IOptions<GeminiOptions> options, TimeProvider timeProvider) : IDisposable
{
    /// <summary>How long a call waits for a free slot of <see cref="GeminiOptions.MaxConcurrentCalls"/>.</summary>
    private static readonly TimeSpan SlotWait = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _slots = new(options.Value.MaxConcurrentCalls, options.Value.MaxConcurrentCalls);
    private readonly ConcurrentDictionary<string, int> _dailyCalls = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _chatsInFlight = new(StringComparer.Ordinal);
    private DateOnly _day = DateOnly.MinValue;

    /// <summary>Counts one Gemini call of the user; throws 429 when the daily quota is used up.</summary>
    public void ConsumeDailyCall(string userKey)
    {
        var today = DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);
        if (today != _day)
        {
            // A new day: the counters of the previous days are no longer needed.
            _day = today;
            foreach (var key in _dailyCalls.Keys.Where(k => !k.StartsWith(DayPrefix(today), StringComparison.Ordinal)))
            {
                _dailyCalls.TryRemove(key, out _);
            }
        }

        var calls = _dailyCalls.AddOrUpdate(DayPrefix(today) + userKey, 1, (_, count) => count + 1);
        if (calls > options.Value.DailyCallsPerUser)
        {
            throw new AssistantLimitException(StatusCodes.Status429TooManyRequests, AssistantLimitException.DailyQuotaDetail);
        }
    }

    /// <summary>Waits for a free slot of the global cap; 503 when none frees up in a few seconds. Dispose the result to release it.</summary>
    public async Task<IDisposable> AcquireCallSlotAsync(CancellationToken ct)
    {
        if (!await _slots.WaitAsync(SlotWait, ct))
        {
            throw new AssistantLimitException(StatusCodes.Status503ServiceUnavailable, AssistantLimitException.BusyDetail);
        }

        return new Release(() => _slots.Release());
    }

    /// <summary>Marks a chat of the user as running; a second parallel chat is 429. Dispose the result when the chat ends.</summary>
    public IDisposable BeginChat(string userKey)
    {
        if (!_chatsInFlight.TryAdd(userKey, 0))
        {
            throw new AssistantLimitException(StatusCodes.Status429TooManyRequests, AssistantLimitException.ChatInProgressDetail);
        }

        return new Release(() => _chatsInFlight.TryRemove(userKey, out _));
    }

    public void Dispose() => _slots.Dispose();

    private static string DayPrefix(DateOnly day) => day.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ":";

    private sealed class Release(Action release) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                release();
            }
        }
    }
}
