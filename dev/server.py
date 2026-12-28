#!/usr/bin/env python3
"""CleanMonitor browser dev sandbox.

Serves dev/index.html and proxies the live app's sensor data so the replica
renders real values with no CORS and no rebuild of the WPF app.

  /            -> dev/index.html
  /<file>      -> dev/<file>
  /icon.png    -> project-root icon.png (single source, not copied)
  /metrics     -> proxied from http://127.0.0.1:8765/metrics
  /__reload    -> latest mtime of dev files (polled by the page for auto-reload)

Run:  python dev/server.py [port]   (default 8123)
"""
import http.server, os, sys, time, urllib.request

DEV = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(DEV)
APP_METRICS = "http://127.0.0.1:8765/metrics"
PORT = int(sys.argv[1]) if len(sys.argv) > 1 else 8123


def _mtime():
    latest = 0.0
    for name in os.listdir(DEV):
        if name.endswith((".html", ".css", ".js")):
            latest = max(latest, os.path.getmtime(os.path.join(DEV, name)))
    return latest


class Handler(http.server.SimpleHTTPRequestHandler):
    def __init__(self, *a, **kw):
        super().__init__(*a, directory=DEV, **kw)

    def do_GET(self):
        path = self.path.split("?", 1)[0]
        if path == "/metrics":
            try:
                with urllib.request.urlopen(APP_METRICS, timeout=2) as r:
                    body = r.read()
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)
            except Exception as e:
                body = ('{"ok":false,"error":"%s"}' % str(e)).encode()
                self.send_response(502)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)
            return
        if path == "/__reload":
            body = str(_mtime()).encode()
            self.send_response(200)
            self.send_header("Content-Type", "text/plain")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)
            return
        if path == "/icon.png":
            p = os.path.join(ROOT, "icon.png")
            if os.path.exists(p):
                with open(p, "rb") as f:
                    body = f.read()
                self.send_response(200)
                self.send_header("Content-Type", "image/png")
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)
                return
        super().do_GET()

    def log_message(self, *a):
        pass


if __name__ == "__main__":
    print(f"CleanMonitor dev sandbox on http://127.0.0.1:{PORT}  (metrics <- {APP_METRICS})")
    http.server.ThreadingHTTPServer(("127.0.0.1", PORT), Handler).serve_forever()