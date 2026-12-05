"""Exercise release status and asset selection through isolated HTTP fixtures."""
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
            print("PASS fork release page and automatic update checks disabled by default")

        requests = []
        names = ["Kokomi-AI-Image-Finder-Setup-v9.1.exe", "Kokomi-AI-Image-Finder-macos-x64-v9.1.zip",
                 "Kokomi-AI-Image-Finder-macos-arm64-v9.1.zip"]
        mode = {"status": 200, "assets": [
            {"name": name, "size": 4096, "browser_download_url": FORK + "/download/v9.1/" + name}
            for name in names
        ], "tag": "v9.1", "html_url": FORK + "/tag/v9.1"}

        class Release(BaseHTTPRequestHandler):
            def do_GET(self):
                requests.append(self.path)
                if mode["status"] == 404:
                    self.send_response(404)
                    self.end_headers()
                    return
                data = json.dumps({"tag_name": mode["tag"], "html_url": mode["html_url"],
                                   "assets": mode["assets"]}).encode()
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

                    # Upstream Windows .exe-only releases must not produce an .exe install URL on macOS.
                    mode["tag"] = "v9.2"
                    mode["html_url"] = FORK + "/tag/v9.2"
                    mode["assets"] = [{"name": "Kokomi-AI-Image-Finder-Setup-v9.2.exe", "size": 4096,
                                       "browser_download_url": FORK + "/download/v9.2/Kokomi-AI-Image-Finder-Setup-v9.2.exe"}]
                    exe_only = request(url, "/api/update_check", {})["info"]
                    assert exe_only["newer"] and "asset_name" not in exe_only, exe_only
                    assert request(url, "/api/update_install", {}) == {"ok": True, "url": FORK, "page": FORK}

                    # Non-fork download URLs (e.g. upstream repo) must be rejected and locked back to FORK.
                    mode["tag"] = "v9.3"
                    mode["assets"] = [{"name": "Kokomi-AI-Image-Finder-macos-arm64-v9.3.zip", "size": 4096,
                                       "browser_download_url": "https://github.com/kokomichanchan/Kokomi-AI-Image-Finder/releases/download/v9.3/Kokomi-AI-Image-Finder-macos-arm64-v9.3.zip"}]
                    untrusted = request(url, "/api/update_check", {})["info"]
                    assert untrusted["newer"] and untrusted["asset_name"].endswith(".zip"), untrusted
                    assert request(url, "/api/update_install", {}) == {"ok": True, "url": FORK, "page": FORK}

                    # 404 release feed reports none without falling back to upstream Gitee.
                    mode["status"] = 404
                    none_res = request(url, "/api/update_check", {})["info"]
                    assert none_res["ok"] and none_res["none"] and not none_res["newer"] and none_res["page"] == FORK, none_res

                    assert request(url, "/api/update_settings", {"auto_check": True})["auto_check"]
                assert requests == ["/release", "/release", "/release", "/release"]
                mode["status"] = 200
                mode["tag"] = "v9.1"
                mode["html_url"] = FORK + "/tag/v9.1"
                mode["assets"] = [{"name": name, "size": 4096, "browser_download_url": FORK + "/download/v9.1/" + name}
                                  for name in names]
                with backend(binary, home, data, env=env, args=("--dev",)) as (_, url, _):
                    wait_for(lambda: len(requests) == 5)
                    wait_for(lambda: request(url, "/api/update_status")["info"])
                # Unreachable primary (--update-no-github) must keep fork page lock and never fall back to upstream kokomichan Gitee.
                with backend(binary, home, home / "offline-state", env=env, args=("--dev", "--update-no-github")) as (_, url, _):
                    offline = request(url, "/api/update_check", {})["info"]
                    assert not offline["ok"] and offline["page"] == FORK, offline
                    assert "gitee" not in json.dumps(offline).lower(), offline
                    assert request(url, "/api/update_status")["page"] == FORK
                print("PASS Mac arm64 release asset selection, fork lock, .exe/untrusted rejection, and no upstream Gitee fallback")
            finally:
                feed.shutdown()
                thread.join(timeout=3)


if __name__ == "__main__":
    test(Path(sys.argv[1]).resolve())
