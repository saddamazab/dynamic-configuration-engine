"""Run against a disposable, unauthenticated Redis instance on loopback."""

from concurrent.futures import ThreadPoolExecutor
from contextlib import closing, contextmanager
import json
import os
from pathlib import Path
import re
import socket
import sqlite3
import subprocess
import tempfile
import time
import unittest
import urllib.error
import urllib.request

REDIS_PORT = int(os.environ.get("TEST_REDIS_PORT", 6379))
REDIS = f"127.0.0.1:{REDIS_PORT}"
KEY = "/v1/settings/quote-minutes"


class Client:
    def __init__(self, base):
        self.base = base

    def call(self, path=KEY, *, value=None, tag=None, expected=200):
        headers = {"If-Match": tag} if tag else {}
        data = None
        if value is not None:
            headers["Content-Type"] = "application/json"
            data = json.dumps({"value": value}).encode()
        request = urllib.request.Request(self.base + path, data, headers, method="PUT" if data else "GET")
        opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
        try:
            response = opener.open(request, timeout=10)
        except urllib.error.HTTPError as error:
            response = error
        with response:
            body = response.read()
            if expected is not None and response.status != expected:
                raise AssertionError(f"{path} returned {response.status}, expected {expected}: {body!r}")
            return response.status, response.headers, json.loads(body) if body else None

    def metrics(self):
        return self.call("/v1/metrics")[2]


@contextmanager
def running(db, *, redis=REDIS, ttl=90, delay=0):
    log = db.with_suffix(".log")
    env = {**os.environ, "SETTINGS_DB": str(db), "REDIS_ENDPOINT": redis,
           "CACHE_TTL_SECONDS": str(ttl), "LAB_READ_DELAY_MS": str(delay),
           "Logging__LogLevel__Microsoft.Hosting.Lifetime": "Information"}
    with log.open("w") as output:
        process = subprocess.Popen(
            ["dotnet", "bin/Release/net10.0/Settings.dll", "--urls", "http://127.0.0.1:0"],
            stdout=output, stderr=subprocess.STDOUT, env=env)
        try:
            until = time.monotonic() + 30
            while process.poll() is None and time.monotonic() < until:
                match = re.search(r"Now listening on: (http://127[.]0[.]0[.]1:[0-9]+)", log.read_text())
                if match:
                    client = Client(match.group(1))
                    state = client.metrics()["connection"]
                    if redis == REDIS and state != "connected":
                        raise RuntimeError(f"Start a disposable Redis server on {REDIS} first.")
                    yield client
                    return
                time.sleep(.04)
            raise RuntimeError("Kestrel did not start. " + log.read_text())
        finally:
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait()


def inject_cache_fixture(db, value):
    # Issue one bounded SET with an expiry in this test database's random namespace.
    with closing(sqlite3.connect(db)) as connection:
        database_id = connection.execute("SELECT id FROM metadata").fetchone()[0]
    parts = ["SET", f"settings:{database_id}:quote-minutes:v1", value, "EX", "90"]
    request = b"*5\r\n" + b"".join(f"${len(p)}\r\n{p}\r\n".encode("ascii") for p in parts)
    with socket.create_connection(("127.0.0.1", REDIS_PORT), timeout=3) as sock:
        sock.sendall(request)
        with sock.makefile("rb") as reply:
            if reply.readline() != b"+OK\r\n":
                raise AssertionError("Unable to write the test fixture")


class SettingsTests(unittest.TestCase):
    def setUp(self):
        self.db = Path(self.enterContext(tempfile.TemporaryDirectory())) / "test.db"

    def test_cold_read_hit_and_expiry(self):
        with running(self.db, ttl=2) as client:
            _, headers, row = client.call()
            self.assertEqual(row, {"name": "quote-minutes", "value": 15, "version": 1})
            self.assertEqual(headers["ETag"], '"v1"')
            self.assertEqual(headers["X-Config-Source"], "sqlite")
            self.assertEqual(client.call()[1]["X-Config-Source"], "redis")
            time.sleep(2.1)
            self.assertEqual(client.call()[1]["X-Config-Source"], "sqlite")
            self.assertEqual(client.metrics()["databaseReads"], 2)

    def test_one_sql_read_for_a_cold_burst(self):
        with running(self.db, delay=400) as client, ThreadPoolExecutor(12) as pool:
            responses = list(pool.map(lambda _: client.call(), range(12)))
            self.assertTrue(all(r[2]["value"] == 15 for r in responses))
            counters = client.metrics()
            self.assertEqual(counters["databaseReads"], 1)
            self.assertGreater(counters["joinedReads"], 0)

    def test_invalid_cache_is_repaired(self):
        with running(self.db) as client:
            for value in ["{", '{"Name":"quote-minutes","Version":2,"Value":9}',
                          '{"Name":"quote-minutes","Version":1,"Value":900}',
                          '{"Name":"group-limit","Version":1,"Value":10}']:
                inject_cache_fixture(self.db, value)
                _, headers, row = client.call()
                self.assertEqual(headers["X-Config-Source"], "sqlite")
                self.assertEqual(row["value"], 15)
                self.assertEqual(client.call()[1]["X-Config-Source"], "redis")
            self.assertEqual(client.metrics()["invalidPayloads"], 4)

    def test_conditional_writers_and_invalidation(self):
        with running(self.db) as client, ThreadPoolExecutor(2) as pool:
            tag = client.call()[1]["ETag"]
            writes = list(pool.map(lambda n: client.call(value=n, tag=tag, expected=None), [20, 25]))
            self.assertEqual(sorted(result[0] for result in writes), [200, 412])
            winner = next(result[2] for result in writes if result[0] == 200)
            self.assertEqual(winner["version"], 2)
            self.assertEqual(client.call()[2], winner)
            self.assertEqual(client.call()[1]["X-Config-Source"], "redis")
            self.assertEqual(client.metrics()["evictions"], 1)
            self.assertEqual(client.metrics()["writes"], 1)

    def test_late_fill_cannot_become_the_current_generation(self):
        with running(self.db, delay=600) as client, ThreadPoolExecutor(1) as pool:
            first = pool.submit(client.call)
            until = time.monotonic() + 3
            while client.metrics()["misses"] == 0 and time.monotonic() < until:
                time.sleep(.01)
            self.assertFalse(first.done(), "Expected an in-flight cold load")
            client.call(value=33, tag='"v1"')
            first.result()
            # Simulate late completion of a stale fill after the writer's eviction.
            inject_cache_fixture(self.db, '{"Name":"quote-minutes","Version":1,"Value":15}')
            self.assertEqual(client.call()[2]["value"], 33)
            self.assertEqual(client.call()[1]["ETag"], '"v2"')

    def test_restart_after_failed_invalidation_ignores_old_redis_key(self):
        with running(self.db) as client:
            client.call()
            self.assertEqual(client.call()[1]["X-Config-Source"], "redis")
        # Reserve a local port without listening. This leaves the actual Redis service untouched.
        with socket.socket() as unused:
            unused.bind(("127.0.0.1", 0))
            with running(self.db, redis=f"127.0.0.1:{unused.getsockname()[1]}") as offline:
                self.assertEqual(offline.call()[2]["value"], 15)
                offline.call(value=45, tag='"v1"')
                self.assertEqual(offline.call()[2]["value"], 45)
                self.assertGreater(offline.metrics()["cacheErrors"], 0)
        with running(self.db) as recovered:
            self.assertEqual(recovered.call()[2]["value"], 45)
            self.assertEqual(recovered.call()[1]["X-Config-Source"], "redis")

    def test_validation_and_sqlite_only_mode(self):
        with running(self.db, redis="") as client:
            self.assertEqual(client.metrics()["connection"], "disabled")
            client.call("/v1/settings/unknown", expected=404)
            client.call(value=15, expected=428)
            for tag in ["*", 'W/"v1"', '"v01"', '"v1", "v2"']:
                client.call(value=10, tag=tag, expected=400)
            client.call(value=121, tag='"v1"', expected=400)
            self.assertEqual(client.call()[2]["version"], 1)
            self.assertEqual(client.call("/v1/settings/group-limit")[2]["value"], 50)
            self.assertEqual(client.metrics()["databaseReads"], 2)


if __name__ == "__main__":
    unittest.main(verbosity=2)
