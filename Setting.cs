namespace Settings;

public sealed record Rule(string Name, int Min, int Max, int Initial)
{
    public bool Accepts(int value) => value >= Min && value <= Max;

    public static IReadOnlyList<Rule> All { get; } =
    [
        new("quote-minutes", 1, 120, 15),
        new("group-limit", 1, 500, 50),
        new("renewal-days", 1, 90, 30)
    ];
}

public sealed record SettingValue(string Name, int Value, long Version);
public sealed record Reading(SettingValue Value, string Source);

public sealed class Setting(Rule rule, long initialVersion, SettingsStore store,
    RedisCache cache, Counters counters, int readDelayMs)
{
    private readonly object sync = new();
    private readonly SemaphoreSlim writer = new(1, 1);
    private long version = initialVersion;
    private Task<Reading>? pending;
    public Rule Rule => rule;

    public Task<Reading> ReadAsync(CancellationToken caller)
    {
        Task<Reading> shared;
        lock (sync)
        {
            // Only overlapping calls share a task. A completed task never acts as an L1 cache.
            if (pending is { IsCompleted: false })
                Interlocked.Increment(ref counters.JoinedReads);
            else
                pending = LoadAsync(version);
            shared = pending;
        }
        // The first disconnected client cannot cancel another client's load.
        return shared.WaitAsync(caller);
    }

    private async Task<Reading> LoadAsync(long requestedVersion)
    {
        // Start I/O outside the short lock even if Redis is disabled.
        await Task.Yield();
        var hit = await cache.FindAsync(Rule, requestedVersion);
        if (hit is not null) return new Reading(hit, "redis");

        if (readDelayMs > 0) await Task.Delay(readDelayMs);
        Interlocked.Increment(ref counters.DatabaseReads);
        var fresh = store.Read(Rule);
        // A concurrent update can finish between a miss and this SELECT.
        // Neither a late read nor a failed deletion may repopulate the newer key.
        if (fresh.Version == requestedVersion) await cache.FillAsync(fresh);
        return new Reading(fresh, "sqlite");
    }

    public async Task<SettingValue?> ChangeAsync(long expected, int value, CancellationToken caller)
    {
        await writer.WaitAsync(caller);
        try
        {
            var saved = store.CompareAndSet(Rule.Name, expected, value);
            if (saved is null) return null;
            Interlocked.Increment(ref counters.Writes);

            // The durable change has committed. Publish the new generation before
            // any best-effort Redis operation and detach old in-flight readers.
            lock (sync)
            {
                version = saved.Version;
                pending = null;
            }
            await cache.EvictAsync(Rule.Name, expected);
            return saved;
        }
        finally { writer.Release(); }
    }
}
