using Settings;

var builder = WebApplication.CreateBuilder(args);
var ttl = builder.Configuration.GetValue("CACHE_TTL_SECONDS", 30);
var delay = builder.Configuration.GetValue("LAB_READ_DELAY_MS", 0);
if (ttl is < 1 or > 3600 || delay is < 0 or > 1000)
    throw new ArgumentException("TTL must be 1–3600 seconds and the lab delay 0–1000 ms.");

var file = builder.Configuration["SETTINGS_DB"] ?? "settings.db";
var repo = new SettingsStore(file);
var catalog = repo.Initialize();
var counters = new Counters();
builder.Services.AddSingleton(_ => new RedisCache(builder.Configuration["REDIS_ENDPOINT"],
    catalog.DatabaseId, TimeSpan.FromSeconds(ttl), counters));
var app = builder.Build();
var cache = app.Services.GetRequiredService<RedisCache>();
var settings = Rule.All.ToDictionary(r => r.Name, r =>
    new Setting(r, catalog.Versions[r.Name], repo, cache, counters, delay), StringComparer.Ordinal);

app.MapGet("/", () => new
{
    description = "Editable non-sensitive settings for a fictional quote service.",
    example = "/v1/settings/quote-minutes",
    settings = Rule.All,
    ttlSeconds = ttl,
    metrics = "/v1/metrics"
});

app.MapGet("/v1/metrics", () => counters.Snapshot(cache.ConnectionState));

app.MapGet("/v1/settings/{name}", async Task<IResult> (string name, HttpContext context) =>
{
    if (!settings.TryGetValue(name, out var setting)) return Results.NotFound();
    var read = await setting.ReadAsync(context.RequestAborted);
    Headers(context, read.Value.Version, read.Source);
    return Results.Ok(read.Value);
});

app.MapPut("/v1/settings/{name}", async Task<IResult> (string name, Update input, HttpContext context) =>
{
    if (!settings.TryGetValue(name, out var setting)) return Results.NotFound();
    if (!setting.Rule.Accepts(input.Value))
        return Results.BadRequest(new { error = "Value outside the configured range.", setting.Rule.Min, setting.Rule.Max });

    var tag = context.Request.Headers.IfMatch.ToString();
    if (tag.Length == 0)
        return Results.Json(new { error = "Send the ETag from a GET in If-Match." }, statusCode: 428);

    // This small API accepts exactly one strong tag in its own format.
    if (tag.Length < 4 || !tag.StartsWith("\"v", StringComparison.Ordinal) ||
        tag[^1] != '"' || !long.TryParse(tag[2..^1], out var expected) || tag != Tag(expected) || expected < 1)
        return Results.BadRequest(new { error = "Expected a single strong version tag." });

    var result = await setting.ChangeAsync(expected, input.Value, context.RequestAborted);
    if (result is null)
        return Results.Json(new { error = "A newer value exists. Read it before editing again." }, statusCode: 412);
    Headers(context, result.Version, "sqlite");
    return Results.Ok(result);
});

app.Run();

static string Tag(long version) => $"\"v{version}\"";
static void Headers(HttpContext context, long version, string source)
{
    context.Response.Headers.ETag = Tag(version);
    context.Response.Headers.CacheControl = "no-store";
    context.Response.Headers["X-Config-Source"] = source;
}

internal sealed record Update(int Value);
