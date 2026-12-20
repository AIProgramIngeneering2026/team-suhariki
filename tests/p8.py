"""Exercise P7 -> P8 on one disposable PostgreSQL volume with two API builds."""
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timedelta, timezone
import hmac
import io
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import threading
import time
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen
import uuid
import zipfile

from p7 import compose, encode, room, root

env = dict(os.environ, COMPOSE_PROJECT_NAME="p8test" + uuid.uuid4().hex,
           API_PORT="0", JWT_SECRET=uuid.uuid4().hex, DB_PASSWORD=uuid.uuid4().hex)
owner, first, second = [str(uuid.uuid4()) for _ in range(3)]
marker = "P8_PRIVATE_" + uuid.uuid4().hex
base = ""
migration = "src/ResourceBooking.Api/Migrations/004_proposals.sql"


def previous_revision():
    def git(*args):
        return subprocess.check_output(["git", *args], cwd=root).decode().strip()
    added = git("log", "-1", "--format=%H", "--diff-filter=A", "--", migration)
    previous = git("rev-parse", added + "^" if added else "HEAD")
    if git("ls-tree", "--name-only", previous, migration):
        raise RuntimeError("Need the full history including P7. Use git fetch --unshallow for a shallow clone.")
    return previous


def dc(*args):
    return subprocess.check_output([*compose(), "-f", "compose.yaml", "-f", "tests/compose.p8.yaml",
                                    *args], cwd=work, env=env).decode().strip()


def sql(statement):
    return dc("exec", "-T", "db", "psql", "-XAt", "-v", "ON_ERROR_STOP=1", "-U", "bookings", "-c", statement)


def calls():
    return int(dc("exec", "-T", "gateway", "python", "-c",
                  "import urllib.request; print(urllib.request.urlopen('http://127.0.0.1:8090/count').read().decode())"))


def token(actor):
    claims = dict(iss="resource-booking", aud="resource-booking-api", sub=actor, exp=int(time.time()) + 1800)
    if actor in (first, second):
        claims["managed_resource"] = room
    signed = encode(b'{"alg":"HS256","typ":"JWT"}') + "." + encode(json.dumps(claims).encode())
    return signed + "." + encode(hmac.digest(env["JWT_SECRET"].encode(), signed.encode(), "sha256"))


def request(path, actor=owner, method="GET", body=None, expected=(200,)):
    headers = {"Authorization": "Bearer " + token(actor)}
    if body is not None:
        headers["Content-Type"] = "application/json"
    if path == "":
        headers["Idempotency-Key"] = uuid.uuid4().hex
    req = Request(base + "/api/bookings" + path, method=method, headers=headers,
                  data=json.dumps(body).encode() if body is not None else None)
    try:
        response = urlopen(req, timeout=10)
    except HTTPError as e:
        response = e
    with response:
        data = json.load(response)
        assert response.status in expected, (method, path, response.status, data.get("error", {}).get("code"))
        return data, response.headers["X-Request-Id"]


def ready():
    global base
    base = "http://127.0.0.1:" + dc("port", "api", "8080").rsplit(":", 1)[1]
    for _ in range(90):
        try:
            with urlopen(base + "/health/ready", timeout=5) as response:
                if response.status == 200:
                    return
        except (URLError, OSError):
            pass
        time.sleep(0.5)
    raise RuntimeError("readiness timeout")


def race(left, right):
    gate = threading.Barrier(2, timeout=5)

    def synchronized(action):
        gate.wait()
        return action()

    with ThreadPoolExecutor(2) as pool:
        return list(pool.map(synchronized, (left, right)))


def create_old_jobs():
    start = datetime.now(timezone.utc) + timedelta(days=2)
    body = dict(resourceId=room, start=start.isoformat(), end=(start + timedelta(hours=1)).isoformat())
    jobs = []
    for expected in ("confirmed", "rejected", "rejected", "rejected"):
        job = "/" + request("", method="POST", body=body, expected=(202,))[0]["id"]
        for _ in range(6):
            time.sleep(0.5)
            item = request(job)[0]
            if item["status"] != "requested":
                break
        assert item["status"] == expected
        if expected == "rejected":
            assert item["reason"]["code"] == "interval_taken"
            jobs.append(job)
    for _ in range(30):
        if sql("select count(*) from notification_outbox where outcome='Accepted'") == "4":
            return jobs
        time.sleep(0.5)
    raise RuntimeError("expected four accepted P6 notifications")


def verify(previous):
    dc("up", "-d", "--build", "api")
    ready()
    assert sql("select count(*) from schema_versions") == "3"
    job, parallel, clash = create_old_jobs()
    original = request(job)[0]
    count = calls()
    assert count == 4
    before = sql("select md5(string_agg(snapshot::text,'' order by id)) from bookings")
    dc("stop", "api")
    shutil.copytree(root / "src", work / "src", dirs_exist_ok=True, ignore=shutil.ignore_patterns("bin", "obj"))
    dc("up", "-d", "--build", "--no-deps", "--force-recreate", "api")
    ready()
    assert sql("select count(*) from schema_versions") == "4"
    assert request(job)[0] == original
    path = job + "/proposal"
    assert request(path, first, expected=(404,))[0]["error"]["code"] == "proposal_not_found"
    assert request(path, owner, "POST", expected=(404,))[0]["error"]["code"] == "booking_not_found"
    assert sql("select count(*) from booking_proposals") == "0"

    proposal, analysis_id = request(path, first, "POST")
    assert proposal["status"] == "pending" and proposal["decision"] is None
    assert proposal["advice"]["evidence"] == [{"field": "status", "value": "rejected"}]
    key = proposal["proposalId"]
    decision_path = path + "/" + key + "/decision"
    body = {"choice": "accepted", "comment": marker}
    result, decision_id = request(decision_path, first, "POST", body)
    assert result["decision"]["comment"] == marker and result["decision"]["operatorId"] == first
    assert result["status"] == "accepted" and result["advice"] == proposal["advice"]
    assert request(decision_path, first, "POST", dict(body, comment="changed"), (409,))[0]["error"]["code"] == "decision_conflict"

    def analyze(actor):
        return request(parallel + "/proposal", actor, "POST")[0]
    a, b = race(lambda: analyze(first), lambda: analyze(second))
    assert a == b and a["status"] == "pending"
    other = clash + "/proposal"
    pid = request(other, first, "POST")[0]["proposalId"]
    def vote(actor, choice):
        return request(other + "/" + pid + "/decision", actor, "POST",
                       {"choice": choice, "comment": marker}, (200, 409))[0]
    votes = race(lambda: vote(first, "accepted"), lambda: vote(second, "declined"))
    assert [v["error"]["code"] for v in votes if "error" in v] == ["decision_conflict"]
    winner, = [v for v in votes if "decision" in v]
    assert request(other, second)[0] == winner
    assert sql("select count(*) from booking_proposals") == "3"

    dc("restart", "api")
    ready()
    assert request(path, second)[0] == result
    assert request(decision_path, first, "POST", body)[0] == result
    assert request(job)[0] == original
    assert sql("select md5(string_agg(snapshot::text,'' order by id)) from bookings") == before
    assert calls() == count and sql("select count(*) from notification_outbox") == "4"
    raw = dc("logs", "--no-log-prefix", "--no-color", "api")
    assert all(value not in raw for value in (marker, env["JWT_SECRET"], first, second, owner))
    events = [json.loads(line) for line in raw.splitlines() if line.startswith("{")]
    assert analysis_id != decision_id
    for correlation in (analysis_id, decision_id):
        assert any(e.get("correlation_id") == correlation and e.get("proposal_id") == key
                   and e.get("job_id") == original["id"] for e in events)
    assert any(e.get("correlation_id") == decision_id and e.get("decision") == "accepted" for e in events)
    return dict(previous=previous, job=original["id"], status=original["status"], reason=original["reason"]["code"],
                proposal=key, choice=result["status"], time=result["decision"]["decidedAt"],
                analysis=analysis_id, decision=decision_id, calls=count, migrations=4, unchanged=True)


if __name__ == "__main__":
    if not __debug__:
        raise RuntimeError("Run without -O")
    subprocess.run(["docker", "version", "--format", "{{.Server.Version}}"], check=True)
    revision = previous_revision()
    archive = subprocess.check_output(["git", "archive", "--format=zip", revision, "src", "Dockerfile",
                                       "compose.yaml", ".dockerignore"], cwd=root)
    with tempfile.TemporaryDirectory(prefix="suhariki-p8-") as directory:
        work = Path(directory)
        with zipfile.ZipFile(io.BytesIO(archive)) as old:
            old.extractall(work)
        (work / "tests").mkdir()
        for filename in ("compose.p8.yaml", "p8_gateway.py"):
            shutil.copyfile(root / "tests" / filename, work / "tests" / filename)
        try:
            report = verify(revision)
            report["current"] = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root).decode().strip()
        finally:
            dc("down", "-v", "--remove-orphans")
    output = json.dumps(report, indent=2)
    print(output)
    (root / "p8-results.json").write_text(output + "\n", encoding="utf-8")
