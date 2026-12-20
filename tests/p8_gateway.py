"""Local P6 receipt stub for the PostgreSQL upgrade test only."""
from http.server import BaseHTTPRequestHandler, HTTPServer
import json
import uuid


class Gateway(BaseHTTPRequestHandler):
    calls = 0

    def log_message(self, *args):
        pass

    def reply(self, status, value):
        data = json.dumps(value).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.send_header("X-Request-Id", str(uuid.uuid4()))
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):
        self.reply(200, Gateway.calls)

    def do_POST(self):
        if self.path != "/v1/notifications":
            return self.send_error(404)
        if self.headers.get("Transfer-Encoding") == "chunked":
            while True:
                size = int(self.rfile.readline().strip(), 16)
                self.rfile.read(size + 2)
                if not size:
                    break
        else:
            self.rfile.read(int(self.headers["Content-Length"]))
        Gateway.calls += 1
        self.reply(202, {"accepted": True, "notificationId": self.headers["Idempotency-Key"]})


HTTPServer(("0.0.0.0", 8090), Gateway).serve_forever()
