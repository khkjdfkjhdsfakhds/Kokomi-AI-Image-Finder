"""Verify the signed AppKit host through Launch Services, WebKit and localhost."""
import contextlib
import json
import os
from pathlib import Path
import plistlib
import signal
import shutil
import subprocess
import sys
import tempfile
from urllib.request import urlopen
import uuid

from PIL import Image

from host import fixture_command, request, wait_for
from images import picture, scan, scramble_square, stealth
from library import make_libraries, png
from qq import qq_pic


def process_command(pid):
    return subprocess.run(["ps", "-ww", "-p", str(pid), "-o", "command="],
                          text=True, capture_output=True, check=False).stdout.strip()


def fixture_pids(executable, data):
    rows = subprocess.check_output(["ps", "-axww", "-o", "pid=,command="], text=True)
    result = []
    for row in rows.splitlines():
        pid, _, command = row.strip().partition(" ")
        if fixture_command(command.lstrip(), executable, data):
            result.append(int(pid))
    return result


def signal_fixture(pid, executable, data, number):
    if fixture_command(process_command(pid), executable, data):
        with contextlib.suppress(ProcessLookupError):
            os.kill(pid, number)


def verify_bundle(app):
    subprocess.run(["codesign", "--verify", "--deep", "--strict", str(app)], check=True, timeout=20)
    plist = plistlib.loads((app / "Contents/Info.plist").read_bytes())
    assert not plist.get("LSUIElement", False), "The signed app must be a regular Dock application"
    assert plist["LSMinimumSystemVersion"] == "14.0"
    assert isinstance(plist.get("NSAppleEventsUsageDescription"), str) and plist["NSAppleEventsUsageDescription"].strip(), \
        "Missing NSAppleEventsUsageDescription in Info.plist"
    assert (app / "Contents/Resources" / plist["CFBundleIconFile"]).is_file()
    return plist


def isolated_bundle(app, home, plist):
    # A different Launch Services identity as well as a different executable path.
    copy = Path(shutil.copytree(app, home / app.name, symlinks=True))
    manifest = copy / "Contents/Info.plist"
    plist["CFBundleIdentifier"] += ".test-" + uuid.uuid4().hex
    manifest.write_bytes(plistlib.dumps(plist))
    subprocess.run(["codesign", "--force", "--sign", "-", "--timestamp=none", str(copy)],
                   check=True, timeout=20, capture_output=True)
    verify_bundle(copy)
    return copy


class SignedHost:
    def __init__(self, app, home, data, executable):
        self.app = app
        self.home = home
        self.data = data
        self.executable = app / "Contents/MacOS" / executable
        self.backend = app / "Contents/Resources/Backend/Kokomi.Backend"
        data.mkdir(exist_ok=True)
        config = data / "tiefsee_filter_config.json"
        if not config.exists():
            config.write_text(json.dumps({"auto_check_update": False, "auto_sync_qce": False}))
        self.launchers = []

    def launch(self, *, data=None, background=False, observe=True, env=None):
        args = ["--dev", f"--data-dir={data or self.data}", "--port=0"]
        if observe:
            args.append("--host-test")
        if background:
            args.append("--no-browser")
        evidence = os.environ.get("KOKOMI_API_EVIDENCE")
        env_args = ["--env", f"KOKOMI_API_EVIDENCE={evidence}"] if evidence and "KOKOMI_API_EVIDENCE" not in (env or {}) else []
        for k, v in (env or {}).items():
            env_args.extend(["--env", f"{k}={v}"])
        launcher = subprocess.Popen(
            ["/usr/bin/open", "-n", "-g", "-W", "--env", f"HOME={self.home}", *env_args, "--env",
             "KOKOMI_DESKTOP_BACKGROUND=1", str(self.app), "--args", *args],
            stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
        self.launchers.append((launcher, data or self.data))
        return launcher

    def ready(self):
        def fixture_is_listening():
            state = json.loads((self.data / "instance.json").read_text(encoding="utf-8-sig"))
            pid, port = state["pid"], state["port"]
            assert isinstance(pid, int) and pid > 1 and isinstance(port, int) and 0 < port < 65536
            if not fixture_command(process_command(pid), self.backend, self.data):
                return False
            ppid = int(subprocess.check_output(["ps", "-p", str(pid), "-o", "ppid="]))
            if not fixture_command(process_command(ppid), self.executable, self.data):
                return False
            # Do not send HTTP merely because a file contained a port.
            listener = subprocess.run(
                ["/usr/sbin/lsof", "-nP", "-a", "-p", str(pid), f"-iTCP:{port}", "-sTCP:LISTEN", "-Fn"],
                text=True, capture_output=True, check=False)
            if f"n127.0.0.1:{port}" not in listener.stdout.splitlines():
                return False
            url = f"http://127.0.0.1:{port}"
            health = request(url, "/api/health")
            assert health == state
            assert request(url, "/api/config")["data_dir"] == str(self.data)
            self.url, self.health, self.pid = url, health, ppid
            return True

        wait_for(fixture_is_listening)

    def control(self, op, **payload):
        assert fixture_command(process_command(self.pid), self.executable, self.data)
        directory = self.data / "host-test"
        assert directory.is_dir(), "Build with KOKOMI_BUILD_HOST_TESTING=1 and launch isolated --dev"
        nonce = uuid.uuid4().hex
        staged = directory / "request.tmp"
        staged.write_text(json.dumps({"id": nonce, "pid": self.pid, "op": op, **payload}))
        staged.replace(directory / "request.json")

        def received_response():
            response = json.loads((directory / "response.json").read_text())
            return response if response["id"] == nonce else None

        result = wait_for(received_response)
        assert result["error"] is None, result["error"]
        return result["value"]

    def javascript(self, script):
        return self.control("javascript", body=script)

    def visible(self):
        return self.control("state")["visible"]

    def reopen(self):
        assert fixture_command(process_command(self.pid), self.executable, self.data)
        subprocess.run(["/usr/bin/open", "-g", str(self.app)], check=True, timeout=10)

    def finished(self, launcher):
        stdout, stderr = launcher.communicate(timeout=18)
        assert launcher.returncode == 0, (stdout, stderr)

    def exited(self, launcher):
        self.finished(launcher)
        wait_for(lambda: not process_command(self.health["pid"]) and not process_command(self.pid))
        assert not (self.data / "instance.json").exists()

    def clean_up(self):
        for launcher, data in reversed(self.launchers):
            for pid in fixture_pids(self.executable, data):
                signal_fixture(pid, self.executable, data, signal.SIGTERM)
            try:
                self.finished(launcher)
            except subprocess.TimeoutExpired:
                for executable in (self.backend, self.executable):
                    for pid in fixture_pids(executable, data):
                        signal_fixture(pid, executable, data, signal.SIGKILL)
                launcher.communicate(timeout=8)
                raise
            assert not fixture_pids(self.executable, data)
            assert not fixture_pids(self.backend, data)


@contextlib.contextmanager
def packaged(app, home, data, plist, **launch):
    host = SignedHost(app, home, data, plist["CFBundleExecutable"])
    try:
        launcher = host.launch(**launch)
        host.ready()
        yield host, launcher
    finally:
        host.clean_up()


def check_native_menus(state):
    assert [item.split(" / ")[-1] for item in state["statusMenu"]] == [
        "Show Main Window", "Open in Browser", "Open Data Folder", "Launch at Login", "Quit",
    ]
    assert [menu["title"] for menu in state["mainMenu"]] == ["扣扣米原图检索器", "编辑", "显示", "窗口"]
    actions = {item["key"]: item["action"] for menu in state["mainMenu"] for item in menu["shortcuts"]}
    assert {key: actions[key] for key in "cvxazrwq"} == {
        "c": "copy:", "v": "paste:", "x": "cut:", "a": "selectAll:", "z": "undo:",
        "r": "reload", "w": "performClose:", "q": "terminate:",
    }


def wait_for_web_ui(host):
    wait_for(lambda: host.javascript("return document.body?.dataset.platform === 'macos'"))
    assert host.control("state")["url"] == host.url + "/"


def check_keyboard(host):
    # The launcher stays in the background. This opt-in exercise focuses only the fixture
    # window because WebKit edits text through the active AppKit responder chain.
    host.control("focus")
    if not host.control("state")["active"]:
        subprocess.run(["/usr/bin/open", str(host.app)], check=True, timeout=10)
        host.control("focus")
    wait_for(lambda: host.control("state")["active"])
    assert host.javascript("""
        const field = document.querySelector('#folderInput');
        field.value = 'synthetic';
        field.focus();
        field.setSelectionRange(0, 0);
        return document.activeElement === field;
    """)
    assert host.control("key", key="a")
    wait_for(lambda: host.javascript("""
        const field = document.querySelector('#folderInput');
        return field.selectionStart === 0 && field.selectionEnd === 9;
    """))
    assert host.javascript("return document.execCommand('insertText', false, 'edited');")
    assert host.javascript("return document.querySelector('#folderInput').value;") == "edited"
    assert host.control("key", key="z")
    wait_for(lambda: host.javascript("return document.querySelector('#folderInput').value === 'synthetic'"))
    assert host.control("key", key="w")
    wait_for(lambda: not host.visible())
    assert request(host.url, "/api/health") == host.health
    host.reopen()
    wait_for(host.visible)
    assert host.control("key", key="q")


def resolve_release_browser():
    if os.environ.get("KOKOMI_SKIP_BROWSER") == "1":
        if os.environ.get("KOKOMI_ALLOW_SKIP_BROWSER") != "1":
            raise SystemExit("ERROR: KOKOMI_SKIP_BROWSER=1 requires explicit KOKOMI_ALLOW_SKIP_BROWSER=1 under --release")
        return None
    explicit = os.environ.get("KOKOMI_CHROME", "").strip()
    if explicit:
        if not (os.path.isfile(explicit) and os.access(explicit, os.X_OK)):
            raise SystemExit(f"ERROR: KOKOMI_CHROME must point to an executable: {explicit}")
        return explicit
    for candidate in (
        "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
        "/Applications/Google Chrome Beta.app/Contents/MacOS/Google Chrome Beta",
        "/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge",
    ):
        if os.path.isfile(candidate) and os.access(candidate, os.X_OK):
            return candidate
    if os.environ.get("KOKOMI_ALLOW_SKIP_BROWSER") == "1":
        print("SKIP Chrome release smoke (KOKOMI_ALLOW_SKIP_BROWSER=1; no Chromium executable found)")
        return None
    raise SystemExit("ERROR: No Chromium executable found for --release smoke (set KOKOMI_CHROME or pass KOKOMI_ALLOW_SKIP_BROWSER=1)")


def test(app, *, window_only=False, release=False, keyboard=False):
    plist = verify_bundle(app)
    release_browser = resolve_release_browser() if release else None
    with tempfile.TemporaryDirectory(prefix="kokomi-app-", dir="/tmp") as temp:
        home = Path(temp).resolve()
        app = isolated_bundle(app, home, plist)
        data = home / "state"
        if release:
            first, _, _ = make_libraries(home)
            alpha = stealth(picture(), True)
            scramble_square(alpha).save(first / "混淆.png", compress_level=0)
            data.mkdir(exist_ok=True)
            (data / "tiefsee_filter_config.json").write_text(json.dumps({
                "auto_check_update": False,
                "auto_sync_qce": False,
                "ai_only": False,
                "last_folder": str(first),
                "last_library_kind": "folder",
                "last_recursive": True,
            }), encoding="utf-8")
            release_evidence = home / "release-routes.txt"
            board = "com.kokomi.release." + uuid.uuid4().hex
            readback = home / "read-pasteboard"
            window_check = home / "check-window"
            subprocess.run(["swiftc", "-O", str(Path(__file__).with_name("PasteboardRead.swift")),
                            "-o", str(readback)], timeout=45, check=True)
            subprocess.run(["swiftc", "-O", str(Path(__file__).with_name("WindowCheck.swift")),
                            "-o", str(window_check)], timeout=45, check=True)
            try:
                release_env = {
                    "KOKOMI_PASTEBOARD_NAME": board,
                    "KOKOMI_API_EVIDENCE": str(release_evidence),
                }
                with packaged(app, home, data, plist, background=False, observe=False, env=release_env) as (host, launcher):
                    assert not (data / "host-test").exists(), "Release bundle must not compile HostTestDriver"
                    assert not (home / "web").exists()
                    assert not (app / "Contents/Resources/Backend/web").exists()
                    assert b"/api/m/info" in request(host.url, "/m"), "Release bundle must embed mobile.html"
                    # Verify real Quartz NSWindow >= 400x300 without stealing focus
                    win_info = wait_for(lambda: (
                        lambda proc: json.loads(proc.stdout) if proc.returncode == 0 else None
                    )(subprocess.run([str(window_check), str(host.pid), "400", "300"],
                                     text=True, capture_output=True, timeout=5)), seconds=15)
                    assert any(w["width"] >= 400 and w["height"] >= 300 and w["layer"] == 0 for w in win_info), win_info

                    # Verify WKWebView rendered web/index.html and autonomously called config/scan_status/query/thumb BEFORE Python queries!
                    def wkwebview_rendered_routes():
                        if not release_evidence.exists():
                            return False
                        lines = release_evidence.read_text(encoding="utf-8").splitlines()
                        return (
                            lines.count("GET /api/config 200") >= 2
                            and "GET /api/scan_status 200" in lines
                            and "POST /api/query 200" in lines
                            and "GET /api/thumb 200" in lines
                        )

                    try:
                        wait_for(wkwebview_rendered_routes, seconds=25)
                    except AssertionError as err:
                        ev_dump = release_evidence.read_text(encoding="utf-8") if release_evidence.exists() else "<missing>"
                        raise AssertionError(f"WKWebView routes missing: {ev_dump!r}") from err
                    with urlopen(host.url + "/", timeout=5) as resp:
                        assert resp.status == 200
                        html = resp.read().decode("utf-8", errors="replace")
                    assert "id='grid'" in html and "id='sideImg'" in html

                    wait_for(lambda: not request(host.url, "/api/scan_status")["scanning"])
                    q_res = request(host.url, "/api/query", {"source": "all", "page_size": 20})
                    assert q_res["total"] == 6 and len(q_res["items"]) == 6, q_res
                    records = {it["name"]: it for it in q_res["items"]}
                    tomato_id = records["混淆.png"]["id"]
                    wait_for(lambda: tomato_id in request(host.url, "/api/tomato_flags", {"ids": [tomato_id]})["ids"])
                    target = records["角色.png"]
                    thumb = request(host.url, f"/api/thumb?id={target['id']}")
                    assert isinstance(thumb, (bytes, bytearray)) and len(thumb) > 64

                    copied = request(host.url, "/api/copy_image", {"id": target["id"]})
                    assert copied.get("ok") and copied.get("with_bitmap"), copied
                    out_png = home / "release-read.png"
                    pb_info = json.loads(subprocess.check_output([str(readback), board, str(out_png)], timeout=5))
                    assert Path(pb_info["path"]).name == "角色.png", pb_info
                    assert {"public.file-url", "public.png"} <= set(pb_info["types"].split(",")), pb_info
                    assert Image.open(out_png).convert("RGB").tobytes() == picture().tobytes()

                    if release_browser is not None:
                        browser_env = dict(os.environ)
                        browser_env["KOKOMI_CHROME"] = release_browser
                        subprocess.run(["node", str(Path(__file__).with_name("app-browser.mjs")),
                                        "--release", host.url, str(home), "6"], check=True, timeout=60, env=browser_env)

                    signal_fixture(host.pid, host.executable, data, signal.SIGTERM)
                    host.exited(launcher)
                    assert not fixture_pids(host.executable, data)
                    assert not fixture_pids(host.backend, data)

                outer_evidence = os.environ.get("KOKOMI_API_EVIDENCE")
                if outer_evidence and release_evidence.exists():
                    with open(outer_evidence, "a", encoding="utf-8") as ef:
                        ef.write(release_evidence.read_text(encoding="utf-8"))

                log_text = (data / "运行日志.log").read_text(encoding="utf-8-sig")
                err_lines = [ln for ln in log_text.splitlines() if "[ERROR]" in ln]
                assert not err_lines, "\n".join(err_lines)
                assert not list(app.rglob("tiefsee_filter_config.json"))
                assert not list(app.rglob("tiefsee_filter_cache.sqlite"))
                assert not list(app.rglob("instance.lock"))
            finally:
                subprocess.run([str(readback), board, "--release"], timeout=5, check=False)
            print("PASS signed release bundle (no test hooks), real Quartz NSWindow + WKWebView routes, scan/thumb, native pasteboard, Chrome smoke, zero errors, and clean exit")
            return

        first, second, _ = make_libraries(home)
        pic = qq_pic(home)
        pic.mkdir(parents=True)
        shutil.copytree(first, pic / "2026-11")
        dropped = home / "包外拖入.png"
        png(dropped, {"Software": "NovelAI", "Description": "独立拖入"})
        with packaged(app, home, data, plist) as (host, launcher):
            state = host.control("state")
            assert state["pid"] == host.pid and state["regular"], state
            assert state["visible"] and state["resizable"] and not state["active"], state
            wait_for_web_ui(host)
            print("PASS signed Launch Services app, regular AppKit window, and live embedded macOS UI")
            if window_only:
                return
            check_native_menus(state)
            if keyboard:
                check_keyboard(host)
                host.exited(launcher)
                print("PASS Command+A/Z in WebKit, Command+W hides, Command+Q quits cleanly")
                return

            host.javascript("window.kokomiReloadTest = true; return true;")
            assert host.control("key", key="r")
            wait_for(lambda: host.javascript("return window.kokomiReloadTest === undefined;"))
            wait_for_web_ui(host)
            print("PASS native menu shortcut wiring and WebKit reload")

            x, y, width, height = state["frame"]
            host.control("frame", frame=[x + 20, y + 16, width - 70, height - 55])
            saved_frame = host.control("state")["frame"]
            assert saved_frame != state["frame"]
            host.control("close")
            assert not host.visible() and request(host.url, "/api/health") == host.health
            host.reopen()
            wait_for(host.visible)
            host.control("close")
            host.control("status", action="showWindow")
            wait_for(host.visible)
            host.control("close")
            print("PASS window close leaves HTTP healthy and both Launch Services and status menu restore it")

            with packaged(app, home, home / "other-state", plist, background=True) as (other, other_launcher):
                assert other.health["pid"] != host.health["pid"] and other.url != host.url
                assert not other.visible(), "A background launch should wait for a request to show its window"
                alias = home / "alias-state"
                alias.symlink_to(data, target_is_directory=True)
                host.finished(host.launch(data=alias, background=True, observe=False))
                wait_for(host.visible)
                assert not other.visible(), "Activation must affect only the matching Data Directory"
                assert request(host.url, "/api/health") == host.health
                assert request(other.url, "/api/health") == other.health
                assert fixture_pids(host.backend, host.data) == [host.health["pid"]]
                other.control("status", action="quit")
                other.exited(other_launcher)
            print("PASS duplicate Launch Services launch through a Data Directory alias reuses only its original host and backend")

            if os.environ.get("KOKOMI_SKIP_BROWSER") != "1":
                subprocess.run(["node", str(Path(__file__).with_name("app-browser.mjs")), host.url, str(home),
                                str(second), str(dropped)], check=True, timeout=75)
                assert request(host.url, "/api/health") == host.health
                print("PASS backend health survives browser exit")

            host.control("status", action="quit")
            host.exited(launcher)
            print("PASS status-menu Quit leaves zero host/backend processes")

        with packaged(app, home, data, plist, background=True) as (host, launcher):
            assert not host.visible()
            host.reopen()
            wait_for(host.visible)
            assert host.control("state")["frame"] == saved_frame
            wait_for_web_ui(host)

            folder = json.dumps(str(first))
            host.javascript(f"""
                document.querySelector('#folderInput').value = {folder};
                document.querySelector('#btnScan').click();
                return true;
            """)
            host.control("close")
            wait_for(lambda: len(request(host.url, "/api/query", {})["items"]) == 5)
            host.reopen()
            wait_for(lambda: host.javascript("return document.querySelectorAll('#grid .card').length === 5"))
            print("PASS restored window frame, synthetic library scan while hidden, and rendered WebKit image grid")

            host.javascript("""
                document.querySelector('button[onclick="shutdownApp()"]').click();
                return true;
            """)
            wait_for(lambda: host.javascript("return document.querySelector('#choiceModal').style.display === 'flex'"))
            host.javascript("""
                setTimeout(() => document.querySelector('#choiceFoot button.danger').click(), 100);
                return true;
            """)
            host.exited(launcher)
            print("PASS web UI Quit leaves zero host/backend processes")

        assert not list(app.rglob("tiefsee_filter_config.json"))
        assert not list(app.rglob("instance.lock"))
        print("PASS runtime state stayed outside the immutable bundle")


if __name__ == "__main__":
    app = Path(sys.argv[1]).resolve()
    if "--bundle-only" in sys.argv:
        verify_bundle(app)
        print("PASS signed Dock application configuration and app icon")
    else:
        test(app, window_only="--window-only" in sys.argv, release="--release" in sys.argv,
             keyboard="--keyboard" in sys.argv)
