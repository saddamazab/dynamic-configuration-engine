# Dynamic Configuration Engine

[![Build and test](https://github.com/saddamazab/dynamic-configuration-engine/actions/workflows/ci.yml/badge.svg)](https://github.com/saddamazab/dynamic-configuration-engine/actions/workflows/ci.yml)

**If a settings update succeeds while Redis is offline, what stops yesterday's value from coming back?**

A small .NET 10 API stores three fictional quote settings in SQLite. Each successful edit advances a revision. Readers use that revision in the Redis key, so an old entry cannot become current just because a delete failed. Simultaneous readers of one revision share the same in-flight work.

## Run with Docker Compose

```sh
docker compose up --build -d
docker compose logs -f config
```

When the API is listening, open a second terminal. Redis is internal to the Compose network. Only the API is exposed on loopback. A named volume keeps the SQLite database across restarts.

### 1. Read a setting twice

```sh
base=http://127.0.0.1:5082
url="$base/v1/settings/quote-minutes"
curl -i "$url"
curl -i "$url"
curl -sS "$base/v1/metrics"
```

On a fresh run, the value is 15 and the ETag is `"v1"`. Check `X-Config-Source`. The first read comes from SQLite and the second from Redis. The JSON body stays the same.

### 2. Edit during a cache outage

```sh
docker compose stop redis
curl -i -X PUT "$url" -H 'Content-Type: application/json' \
  -H 'If-Match: "v1"' -d '{"value":25}'
curl -i "$url"
curl -sS "$base/v1/metrics"
docker compose start redis
```

Use the tag returned by your own GET if the database already contains edits. The write returns version 2 on a fresh database. During the outage, the next read returns 25 from SQLite. Once Redis reconnects, a read fills the current key and another returns 25 from Redis.

### 3. Replay a stale edit

```sh
curl -i -X PUT "$url" -H 'Content-Type: application/json' \
  -H 'If-Match: "v1"' -d '{"value":40}'
```

Expect HTTP 412. The other editor's change survives. Refresh before deciding whether to submit another value. A missing precondition returns 428. This API accepts one strong version tag. It rejects malformed tags and out-of-range values with 400. Unknown names return 404.

| Setting | Allowed values | Initial value |
| --- | --- | --- |
| `quote-minutes` | 1–120 | 15 |
| `group-limit` | 1–500 | 50 |
| `renewal-days` | 1–90 | 30 |

Use `docker compose down` to stop the demo. To start with the same values next time, keep the named volume.

## How the design handles races

```mermaid
sequenceDiagram
    participant A as Reader A
    participant S as Settings API
    participant D as SQLite
    participant R as Redis
    A->>S: Read quote lifetime
    S->>R: GET revision 1
    R-->>S: Miss
    S->>D: SELECT setting
    D-->>S: 15 minutes, revision 1
    Note over S,D: Concurrent edit arrives
    S->>D: Change to 25 if revision is 1
    D-->>S: Committed revision 2
    S->>S: Switch new readers to revision 2
    S->>R: Delete revision 1 if possible
    S->>R: Late fill for revision 1
    S-->>A: Earlier snapshot may return 15
    A->>S: Read after successful edit
    S->>R: GET revision 2
    R-->>S: Miss
    S->>D: SELECT setting
    D-->>S: 25 minutes, revision 2
    S-->>A: 25 minutes
```

SQLite initializes a database identifier and stores every value with a revision. Startup loads the small revision catalog. A Redis key includes the database identifier, setting name and revision. An obsolete entry expires even if a late read recreates it.

- [Setting.cs](Setting.cs) keeps one pending read per setting and generation. Each caller can cancel its own wait without cancelling the shared load. A completed task is never used as a local cache.
- [SettingsStore.cs](SettingsStore.cs) uses a parameterized `UPDATE ... WHERE version = $expected RETURNING version`. The database enforces the precondition atomically. A per-setting writer gate keeps successful edits in publication order.
- [RedisCache.cs](RedisCache.cs) uses a single connection multiplexer, finite expiry and fail-fast behavior when disconnected. A missing, malformed, mismatched or out-of-range value triggers a database read. A fill or eviction failure leaves the database result intact.
- [Program.cs](Program.cs) exposes the conditional update contract. Content headers identify the source while the resource body carries the value and revision.

## Local development and integration tests

Use the .NET 10 SDK and Python 3.11 or later. The integration suite expects a disposable Redis 7.4 instance on loopback. No Python packages are required.

```sh
docker run -d --rm --name settings-lab-cache -p 127.0.0.1:6379:6379 redis:7.4-alpine
dotnet restore --locked-mode
dotnet build -c Release --no-restore
python3 test_settings.py
docker stop settings-lab-cache
```

The [tests](test_settings.py) launch Kestrel on ephemeral ports with temporary SQLite files. They check expiry, a 12-client cold burst, invalid payload repair, competing writers, late fills, a failed eviction followed by a restart, and input validation. The outage test leaves Redis running while an API process points to an unavailable local port. It then restarts against the original cache, where the obsolete value can still exist.

To start without Docker, run the following command after the build. Omit `REDIS_ENDPOINT` for SQLite-only mode.

```sh
REDIS_ENDPOINT=127.0.0.1:6379 dotnet bin/Release/net10.0/Settings.dll --urls http://127.0.0.1:5082
```

| Variable | Default | Purpose |
| --- | --- | --- |
| `SETTINGS_DB` | `settings.db` | SQLite path. The container stores it under `/state`. |
| `REDIS_ENDPOINT` | disabled | Optional StackExchange.Redis endpoint |
| `CACHE_TTL_SECONDS` | 30 | Redis expiry, 1–3,600 seconds |
| `LAB_READ_DELAY_MS` | 0 | Delay before a value SELECT, 0–1,000 ms. Set 400 to demonstrate overlapping requests. |
| `TEST_REDIS_PORT` | 6379 | Host port used only by the integration suite |

Inspect `GET /v1/metrics` for Redis hits, misses, invalid entries, evictions, cache errors, joined reads, database reads and writes. The counters describe the current process. Database reads count value loads and exclude startup metadata. A single request can record two cache errors when both lookup and refill fail.

## Operating assumptions

One application process owns the database. All edits pass through that process. An in-flight GET may finish with its earlier snapshot. A GET started after a successful PUT uses the new generation. Multiple writers in different processes would require coordinated revision publication or a fresh shared version check. A separate configuration service is another option.

SQLite is the authority. If it fails on a cache miss, the request fails. Redis must be trusted because validation cannot detect every plausible substitution. This local lab has no authentication or authorization and stores only fictional, non-sensitive numeric settings. Keep it off public networks. Store credentials separately in a dedicated secret manager.
