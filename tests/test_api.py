import base64
from concurrent.futures import ThreadPoolExecutor
import hashlib
import hmac
import json
import os
import sys
import time
import unittest
import uuid
from datetime import datetime, timedelta, timezone
from urllib.request import Request, urlopen
from urllib.error import HTTPError, URLError

import yaml
from openapi_schema_validator import OAS30Validator

with open("docs/api/openapi.yaml", encoding="utf-8-sig") as f:
    contract = yaml.safe_load(f)
validator = OAS30Validator(contract)
room = "6f1c2a9e-1d3b-4a51-9a0e-2b7c5d8e9f10"
owner = str(uuid.UUID(int=1))
other = str(uuid.UUID(int=2))
base = "/api/bookings"
seen_requests = set()


def encoded(data):
    return base64.urlsafe_b64encode(data).decode().rstrip("=")


def token(subject):
    def part(data):
        return encoded(json.dumps(data).encode())
    payload = part({"iss": "resource-booking", "aud": "resource-booking-api",
                    "sub": subject, "exp": int(time.time()) + 1800})
    signed = part({"alg": "HS256", "typ": "JWT"}) + "." + payload
    signature = hmac.digest(os.environ["JWT_SECRET"].encode(), signed.encode(), hashlib.sha256)
    return signed + "." + encoded(signature)


def request(method, path, expected, *, subject=owner, data=None, key=None, code=None):
    headers = {"Authorization": "Bearer " + token(subject), "Content-Type": "application/json"}
    if key:
        headers["Idempotency-Key"] = key
    req = Request("http://api:8080" + path, method=method, headers=headers,
                  data=json.dumps(data).encode() if data is not None else None)
    try:
        response = urlopen(req, timeout=10)
    except HTTPError as exc:
        response = exc
    with response:
        body = json.load(response)
        assert response.status == expected, (method, path, response.status, body)
        path_template = path.split("?")[0]
        for segment in path_template.split("/"):
            if len(segment) == 36:
                path_template = path_template.replace(segment, "{bookingId}")
        operation = contract["paths"][path_template][method.lower()]
        spec = operation["responses"][str(expected)]
        if "$ref" in spec:
            spec = contract["components"]["responses"][spec["$ref"].split("/")[-1]]
        schema = spec["content"]["application/json"]["schema"]
        validator.evolve(schema=schema).validate(body)
        correlation = uuid.UUID(response.headers["X-Request-Id"])
        assert correlation not in seen_requests
        seen_requests.add(correlation)
        if code:
            assert body["error"]["code"] == code, body
            assert body["error"]["requestId"] == response.headers["X-Request-Id"]
        return body


def wait_ready():
    for _ in range(100):
        try:
            request("GET", "/health", 200)
            return
        except (URLError, ConnectionError):
            time.sleep(0.3)
    raise AssertionError("API не запустился")


class ApiTests(unittest.TestCase):
    def test_health_endpoints(self):
        self.assertEqual(request("GET", "/health/live", 200), {"status": "ok"})
        self.assertEqual(request("GET", "/health/ready", 200), request("GET", "/health", 200))

    def test_list_when_limit_is_at_bounds_returns_ok(self):
        for limit in (1, 100):
            with self.subTest(limit=limit):
                request("GET", base + "?limit=" + str(limit), 200)

    def test_list_when_limit_is_outside_bounds_returns_invalid_params(self):
        for limit in (0, 101):
            with self.subTest(limit=limit):
                request("GET", base + "?limit=" + str(limit), 400, code="invalid_params")

    def test_booking_lifecycle(self):
        start = datetime.now(timezone.utc) + timedelta(days=1)
        data = {"resourceId": room, "start": start.isoformat(), "end": (start + timedelta(hours=1)).isoformat()}
        def create(payload, status, code=None):
            return request("POST", base, status, data=payload, key="test-key-one", code=code)
        create(dict(data, status="confirmed"), 400, "invalid_params")
        create(dict(data, end=data["start"]), 400, "invalid_interval")
        first = create(data, 202)
        self.assertEqual(first["status"], "requested")
        path = base + "/" + first["id"]
        request("GET", path, 404, subject=other, code="booking_not_found")
        request("POST", path + "/check-in", 404, code="booking_not_found")
        create(dict(data, resourceId=str(uuid.uuid4())), 409, "idempotency_key_conflict")
        for _ in range(40):
            result = request("GET", path, 200)
            if result["status"] == "confirmed":
                break
            time.sleep(0.25)
        self.assertEqual(result["status"], "confirmed")
        self.assertIsNone(result["reason"])
        self.assertTrue(result["canCancel"])
        self.assertEqual(create(data, 200), result)
        with ThreadPoolExecutor(max_workers=2) as pool:
            replay_ids = list(pool.map(lambda _: create(data, 200)["id"], range(2)))
        self.assertEqual(replay_ids, [first["id"], first["id"]])
        self.assertEqual(len(request("GET", base, 200)["items"]), 1)
        request("POST", path + "/cancel", 503, code="service_unavailable")
        self.assertEqual(request("GET", path, 200)["status"], "confirmed")
        self.assertEqual(request("POST", path + "/cancel", 200)["status"], "cancelled")
        cancelled = request("POST", path + "/cancel", 200)
        self.assertEqual(cancelled["updatedAt"], request("GET", path, 200)["updatedAt"])
        request("POST", path + "/check-in", 404, code="booking_not_found")


if __name__ == "__main__":
    wait_ready()
    if sys.argv[1:] == ["ready"]:
        sys.exit(0)
    if sys.argv[1:] == ["restart"]:
        rows = request("GET", base, 200)["items"]
        assert len(rows) == 1 and rows[0]["status"] == "cancelled"
        b = rows[0]
        replay = request("POST", base, 200, key="test-key-one",
                         data={"resourceId": room, "start": b["start"], "end": b["end"]})
        assert replay["id"] == b["id"] and replay["updatedAt"] == b["updatedAt"]
    else:
        unittest.main()




