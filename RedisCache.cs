using System.Text.Json;
using StackExchange.Redis;

namespace Settings;

public sealed class Counters
{
    public long DatabaseReads, JoinedReads, Writes, RedisHits, Misses, CacheErrors, InvalidPayloads, Evictions;

    public object Snapshot(string connection) => new
    {
        connection,
        databaseReads = Interlocked.Read(ref DatabaseReads),
        joinedReads = Interlocked.Read(ref JoinedReads),
        writes = Interlocked.Read(ref Writes),
        redisHits = Interlocked.Read(ref RedisHits),
        misses = Interlocked.Read(ref Misses),
        cacheErrors = Interlocked.Read(ref CacheErrors),
        invalidPayloads = Interlocked.Read(ref InvalidPayloads),
        evictions = Interlocked.Read(ref Evictions)
    };
}

public sealed class RedisCache : IDisposable
{
    private readonly string databaseId;
    private readonly TimeSpan ttl;
    private readonly Counters counters;
    private readonly ConnectionMultiplexer? connection;
    private readonly IDatabase? redis;

    public RedisCache(string? endpoint, string databaseId, TimeSpan ttl, Counters counters)
    {
        this.databaseId = databaseId;
        this.ttl = ttl;
        this.counters = counters;
        if (string.IsNullOrWhiteSpace(endpoint)) return;
        var config = ConfigurationOptions.Parse(endpoint);
        config.AbortOnConnectFail = false;
        config.ConnectRetry = 1;
        config.ConnectTimeout = 800;
        config.AsyncTimeout = 700;
        config.BacklogPolicy = BacklogPolicy.FailFast;
        connection = ConnectionMultiplexer.Connect(config);
        redis = connection.GetDatabase();
    }

    public string ConnectionState => connection is null ? "disabled" :
        connection.IsConnected ? "connected" : "disconnected";

    private string Key(string name, long version) => $"settings:{databaseId}:{name}:v{version}";

    public async Task<SettingValue?> FindAsync(Rule rule, long version)
    {
        if (redis is null) return null;
        try
        {
            var raw = await redis.StringGetAsync(Key(rule.Name, version));
            if (raw.IsNull)
            {
                Interlocked.Increment(ref counters.Misses);
                return null;
            }
            var cached = JsonSerializer.Deserialize<SettingValue>(raw.ToString());
            if (cached is not null && cached.Name == rule.Name && cached.Version == version && rule.Accepts(cached.Value))
            {
                Interlocked.Increment(ref counters.RedisHits);
                return cached;
            }
            Interlocked.Increment(ref counters.InvalidPayloads);
        }
        catch (JsonException) { Interlocked.Increment(ref counters.InvalidPayloads); }
        catch (Exception ex) when (IsCacheFailure(ex)) { Interlocked.Increment(ref counters.CacheErrors); }
        return null;
    }

    public async Task FillAsync(SettingValue value)
    {
        if (redis is null) return;
        try
        {
            await redis.StringSetAsync(Key(value.Name, value.Version), JsonSerializer.Serialize(value), ttl);
        }
        catch (Exception ex) when (IsCacheFailure(ex)) { Interlocked.Increment(ref counters.CacheErrors); }
    }

    public async Task EvictAsync(string name, long version)
    {
        if (redis is null) return;
        try
        {
            if (await redis.KeyDeleteAsync(Key(name, version)))
                Interlocked.Increment(ref counters.Evictions);
        }
        catch (Exception ex) when (IsCacheFailure(ex)) { Interlocked.Increment(ref counters.CacheErrors); }
    }

    private static bool IsCacheFailure(Exception ex) => ex is RedisException or TimeoutException;
    public void Dispose() => connection?.Dispose();
}
