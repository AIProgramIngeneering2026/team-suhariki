"""Isolated PostgreSQL 15 -> 16, HTTP correlation and DB outage test. Python 3.10+."""
import base64
from datetime import datetime, timedelta, timezone
import hmac
import json
import http.client
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import time
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen
import uuid

root = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(root))
from start import compose

owner = str(uuid.uuid4())
legacy_job = str(uuid.uuid4())
room = "6f1c2a9e-1d3b-4a51-9a0e-2b7c5d8e9f10"
marker = "P7_PRIVATE_" + uuid.uuid4().hex
env = {k: v for k, v in os.environ.items() if not k.startswith("COMPOSE_")}
env.update(COMPOSE_PROJECT_NAME="p7test" + uuid.uuid4().hex, API_PORT="0", NOTIFICATION_BASE_URL="")
for name in ("DB_PASSWORD", "JWT_SECRET"):
    env.pop(name, None)
report = []


def run(*args, data=None):
    return subprocess.run([*compose(), "-f", "compose.yaml", "-f", "tests/compose.p7.yaml", *args],
                          cwd=work, env=env, input=data, stdout=subprocess.PIPE, check=True).stdout


def sql(service, script):
    return run("exec", "-T", service, "psql", "-XAt", "-v", "ON_ERROR_STOP=1", "-U", "bookings",
               data=script.encode()).decode().strip()


def encode(data):
    return base64.urlsafe_b64encode(data).decode().rstrip("=")


def token():
    payload = {"iss": "resource-booking", "aud": "resource-booking-api",
               "sub": owner, "exp": int(time.time()) + 1800}
    signed = encode(b'{"alg":"HS256","typ":"JWT"}') + "." + encode(json.dumps(payload).encode())
    return signed + "." + encode(hmac.digest(config["JWT_SECRET"].encode(), signed.encode(), "sha256"))


def request(path, expected, body=None, key=None):
    headers = {"X-Request-Id": marker}
    if path.startswith("/api/"):
        headers["Authorization"] = "Bearer " + bearer
    if key:
        headers.update({"Idempotency-Key": key, "Content-Type": "application/json"})
    req = Request(base + path, headers=headers, data=json.dumps(body).encode() if body else None)
    try:
        response = urlopen(req, timeout=8)
    except HTTPError as exc:
        response = exc
    with response:
        assert response.status == expected, (path, response.status, expected)
        return json.load(response), str(uuid.UUID(response.headers["X-Request-Id"]))


def health(stage, expected):
    for attempt in range(60):
        try:
            ready, _ = request("/health/ready", expected)
            live, _ = request("/health/live", 200)
            assert live == {"status": "ok"}
            assert ready["checks"]["database"] == ("ok" if expected == 200 else "unavailable")
            break
        except (URLError, OSError, http.client.HTTPException, AssertionError):
            if attempt == 59:
                raise
            time.sleep(0.5)
    container = run("ps", "-q", "api").decode().strip()
    identity = subprocess.check_output(["docker", "inspect", "-f",
        "{{.Id}} {{.State.StartedAt}} {{.RestartCount}}", container], env=env).decode().strip()
    report.append(f"- {stage} — ready {expected}, live 200, API (ID, StartedAt, RestartCount) " + chr(96) + identity + chr(96))
    return identity


def migrate():
    run("up", "-d", "--wait", "legacy", "db")
    # Rebuild the P6 schema with its two embedded resource names.
    for path in sorted((work / "src/ResourceBooking.Api/Migrations").glob("00[12]_*.sql")):
        sql("legacy", path.read_text(encoding="utf-8-sig") +
            f"\nINSERT INTO schema_versions VALUES ('ResourceBooking.Api.Migrations.{path.name}');")
    start = datetime.now(timezone.utc) + timedelta(days=7)
    snapshot = dict(Id=legacy_job, UserId=owner, ResourceId=room, Start=start.isoformat(),
                    End=(start + timedelta(hours=1)).isoformat(), Status=1, CheckAttempt=1,
                    FailedChecks=0, IsCheckRunning=False, RejectReasonCode=None, LastCheckError=None)
    sql("legacy", f"""
        INSERT INTO bookings(id,snapshot) VALUES ('{legacy_job}','{json.dumps(snapshot)}');
        INSERT INTO booking_history(booking_id,status) VALUES
            ('{legacy_job}','requested'), ('{legacy_job}','confirmed');
        INSERT INTO creation_keys(owner_id,key,booking_id) VALUES ('{owner}','p7-legacy','{legacy_job}');
        INSERT INTO notification_outbox(booking_id,user_id,event) VALUES ('{legacy_job}','{owner}','confirmed');
    """)
    assert sql("legacy", "select id from bookings") == legacy_job
    dump = run("exec", "-T", "legacy", "pg_dump", "-U", "bookings", "--no-owner", "--no-acl", "bookings")
    run("exec", "-T", "db", "psql", "-X", "-v", "ON_ERROR_STOP=1", "-U", "bookings", data=dump)
    run("stop", "legacy")
    return snapshot


def check_job(expected, data, key):
    created, correlation = request("/api/bookings?test=" + marker, 202, data, key)
    job = str(uuid.UUID(created["id"]))
    replay, replay_id = request("/api/bookings", 200, data, key)
    assert replay["id"] == job
    for _ in range(10):
        time.sleep(0.5)
        status, read = request("/api/bookings/" + job, 200)
        if status["status"] != "requested":
            break
    assert status["status"] == expected and status["id"] == job
    assert len({read, correlation, replay_id}) == 3
    if expected == "rejected":
        assert status["reason"]["code"] == "interval_taken"
    assert sql("db", f"select creation_request_id from bookings where id='{job}'") == correlation
    for _ in range(20):
        raw = run("logs", "--no-color", "--no-log-prefix", "api").decode()
        if read in raw and f'"outcome":"{expected}"' in raw:
            break
        time.sleep(0.1)
    for secret in (marker, owner, bearer, config["JWT_SECRET"], config["DB_PASSWORD"]):
        assert secret not in raw, "sensitive value in logs"
    events = [json.loads(line) for line in raw.splitlines() if line.startswith("{")]
    for op, result, cid in (("POST /api/bookings", "202", correlation),
                            ("booking.check.started", "started", correlation),
                            ("booking.check.finished", expected, correlation),
                            ("POST /api/bookings", "200", replay_id),
                            ("GET /api/bookings/{bookingId}", "200", read)):
        matches = [e for e in events if e["job_id"] == job and e["correlation_id"] == cid
                   and e["operation"] == op and e["outcome"] == result]
        assert len(matches) == 1 and matches[0]["level"] and matches[0]["time"], op
    report.append(f"- {job} — POST {correlation}, GET {read}, итог {expected}")


def launch():
    global base
    subprocess.run([sys.executable, "start.py"], cwd=work, env=env, check=True)
    port = run("port", "api", "8080").decode().strip().rsplit(":", 1)[1]
    base = "http://127.0.0.1:" + port


def verify():
    global config, bearer
    launch()
    config = dict(line.split("=", 1) for line in (work / ".env").read_text().splitlines()
                  if line and not line.startswith("#"))
    assert config["DB_PASSWORD"] and len(config["JWT_SECRET"]) >= 32
    health("Чистый запуск", 200)
    # Discard only this random project's blank instance, then import the P6 database.
    run("down", "-v")
    snapshot = migrate()
    launch()
    bearer = token()
    original = health("БД доступна", 200)
    old, _ = request("/api/bookings/" + legacy_job, 200)
    assert old["id"] == legacy_job and old["status"] == "confirmed"
    assert datetime.fromisoformat(old["start"]) == datetime.fromisoformat(snapshot["Start"])
    assert sql("db", "select count(*) from schema_versions") == "3"
    assert sql("db", "select count(*) from booking_history") == "2"
    assert sql("db", "select count(*) from bookings where creation_request_id is null") == "1"
    report.append(f"- PostgreSQL 15 → 16, 3 миграции, GET /api/bookings/{legacy_job} — 200 confirmed")
    run("stop", "db")
    stopped = health("БД остановлена", 503)
    assert stopped == original
    run("start", "db")
    recovered = health("БД восстановлена", 200)
    assert recovered == original
    after, _ = request("/api/bookings/" + legacy_job, 200)
    assert after == old
    start = datetime.now(timezone.utc) + timedelta(days=1)
    data = {"resourceId": room, "start": start.isoformat(), "end": (start + timedelta(hours=1)).isoformat()}
    request("/api/bookings", 400, dict(data, document=marker), marker)
    check_job("confirmed", data, marker + "_1")
    check_job("rejected", data, marker + "_2")


if __name__ == "__main__":
    subprocess.run(["docker", "version", "--format", "{{.Server.Version}}"], check=True)
    if not __debug__:
        raise RuntimeError("Run without -O so assertions are enabled")
    with tempfile.TemporaryDirectory(prefix="p7-") as directory:
        work = Path(directory)
        for path in ("start.py", ".env.example", ".dockerignore", "Dockerfile", "compose.yaml", "tests/compose.p7.yaml"):
            (work / path).parent.mkdir(exist_ok=True)
            shutil.copyfile(root / path, work / path)
        shutil.copytree(root / "src", work / "src", ignore=shutil.ignore_patterns("bin", "obj"))
        try:
            verify()
        finally:
            if (work / ".env").exists():
                run("down", "-v", "--remove-orphans")
    result = "## P7. PostgreSQL и HTTP\n\n" + "\n".join(report) + "\n"
    print(result)
    (root / "p7-results.md").write_text(result, encoding="utf-8")
