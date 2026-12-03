"""Check the real fork and exercise release asset selection through loopback HTTP."""
import json
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
import sys
import tempfile
import threading
import time

from host import backend, request, wait_for


FORK = "https://github.com/khkjdfkjhdsfakhds/Kokomi-AI-Image-Finder/releases"


def test(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-update-") as temp:
        home = Path(temp)
        with backend(binary, home, home / "real") as (_, url, _):
            status = request(url, "/api/update_status")
            assert status["page"] == FORK and not status["auto_check"], status
            actual = request(url, "/api/update_check", {}, timeout=15)["info"]
            assert actual.get("ok") and actual["page"] == FORK, actual
            print("PASS live fork GitHub Releases check (" + ("no release published" if actual.get("none") else actual["latest"]) + ")")

        requests = []
        names = ["Kokomi-AI-Image-Finder-Setup-v9.1.exe", "Kokomi-AI-Image-Finder-macos-x64-v9.1.zip",
                 "Kokomi-AI-Image-Finder-macos-arm64-v9.1.zip"]
        class Release(BaseHTTPRequestHandler):
            def do_GET(self):
                requests.append(self.path)
                data = json.dumps({"tag_name": "v9.1", "html_url": FORK + "/tag/v9.1",
                                   "assets": [{"name": name, "size": 4096, "browser_download_url":
                                               FORK + "/download/v9.1/" + name} for name in names]}).encode()
                self.send_response(200)
                self.send_header("Content-Length", str(len(data)))
                self.end_headers()
                self.wfile.write(data)

            def log_message(self, format, *args):
                pass

        with ThreadingHTTPServer(("127.0.0.1", 0), Release) as feed:
            thread = threading.Thread(target=feed.serve_forever, daemon=True)
            thread.start()
            env = {"KOKOMI_DEV_UPDATE_FEED": f"http://127.0.0.1:{feed.server_port}/release"}
            data = home / "feed-state"
            try:
                with backend(binary, home, data, env=env, args=("--dev",)) as (_, url, _):
                    time.sleep(0.5)
                    assert requests == [] and not request(url, "/api/update_status")["auto_check"]
                    info = request(url, "/api/update_check", {})["info"]
                    assert info["newer"] and info["asset_name"] == names[-1], info
                    assert request(url, "/api/update_install", {})["url"] == FORK + "/download/v9.1/" + names[-1]
                    assert request(url, "/api/update_settings", {"auto_check": True})["auto_check"]
                assert requests == ["/release"]
                with backend(binary, home, data, env=env, args=("--dev",)) as (_, url, _):
                    wait_for(lambda: len(requests) == 2)
                    wait_for(lambda: request(url, "/api/update_status")["info"])
                print("PASS Mac arm64 release asset selection, trusted download link, and disabled/enabled auto-check")
            finally:
                feed.shutdown()
                thread.join(timeout=3)


if __name__ == "__main__":
    test(Path(sys.argv[1]).resolve())
