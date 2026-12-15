namespace FolderSync.Core;

/// <summary>
/// The one retry/backoff policy: exponential delay used for the persisted per-file cooldown
/// (there is no second retry layer in the HTTP client).
/// </summary>
public sealed record RetryPolicy(TimeSpan BaseDelay, TimeSpan MaxDelay)
{
    /// <summary>Delay after the given failed attempt (1-based): base * 2^(n-1), capped.</summary>
    public TimeSpan Delay(int attempt)
    {
        var seconds = BaseDelay.TotalSeconds * Math.Pow(2, Math.Max(0, attempt - 1));
        return TimeSpan.FromSeconds(Math.Max(0, Math.Min(seconds, MaxDelay.TotalSeconds)));
    }
}
