"""Hermetic macOS QCE acceptance tests against a real Kokomi backend.

--dev without a valid KOKOMI_QCE_TEST_ROOT and KOKOMI_QCE_TEST_PORT
disables QCE network probes and process inspection/control. Fixtures use a
0700 root under /tmp containing HOME/DataDir (HOME may also be the root),
a loopback mock port,
an optional "processes" file with fixture PIDs, and an optional "open"
executable which records browser/QQ handoffs without invoking Launch Services.
Run this file with the backend path; append "browser" for the real WebKit case.
"""
import contextlib
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import socket
import subprocess
import tempfile
import threading
import time
from urllib.parse import parse_qs, quote, urlsplit

from host import fixture_command, request, start, wait_for


IMAGE_MD5 = "cefb06378b9742d5983bff957d0713b7"
DAY = 86400
TOKEN = "synthetic+token/with?symbols"


@contextlib.contextmanager
def qce_backend(binary, home, data, env):
    process = start(binary, home, data, env=env, args=("--dev",))
    try:
        def owned_listener():
            state = json.loads((data / "instance.json").read_text(encoding="utf-8-sig"))
            port = state["port"]
            assert state["pid"] == process.pid and process.poll() is None
            assert isinstance(port, int) and 0 < port < 65536
            owner = subprocess.run(["/usr/sbin/lsof", "-nP", "-a", "-p", str(process.pid),
                                    f"-iTCP:{port}", "-sTCP:LISTEN", "-Fn"],
                                   capture_output=True, text=True, timeout=3)
            return (f"http://127.0.0.1:{port}", state) if f"n127.0.0.1:{port}" in owner.stdout.splitlines() else None

        url, state = wait_for(owned_listener)
        assert request(url, "/api/health") == state
        yield url
    finally:
        if process.poll() is None:
            command = subprocess.check_output(["ps", "-ww", "-p", str(process.pid), "-o", "command="], text=True)
            if not fixture_command(command, binary, data):
                raise AssertionError("Refusing to signal a QCE backend outside its fixture")
            process.terminate()
        stdout, stderr = process.communicate(timeout=12)
        assert process.returncode == 0, (process.returncode, stdout, stderr)


def fixture(root, home=None):
    home = home or root / "home"
    data = root / "data"
    install = home / "qce/NapCat-QCE-macOS-arm64"
    (install / "config").mkdir(parents=True)
    (install / "launcher-user.sh").write_text("#!/bin/sh\nexit 0\n")
    (install / "README.txt").write_text("QCE 版本: v6.2.8\nNapCat 版本: v4.18.19\n")
    (install / "config/napcat_910001.json").write_text("{}")
    security = home / ".qq-chat-exporter/security.json"
    security.parent.mkdir()
    security.write_text(json.dumps({"accessToken": TOKEN}))
    qq = home / "Applications/QQ.app/Contents/MacOS/QQ"
    qq.parent.mkdir(parents=True)
    qq.write_text("#!/bin/sh\nexit 0\n")
    qq.chmod(0o700)
    data.mkdir()
    (data / "tiefsee_filter_config.json").write_text(json.dumps({
        "auto_check_update": False, "qce_dir": str(install),
    }))
    return home, data, install


def chat_export(path, group, name, message_time, chat_type="group"):
    path.write_text(json.dumps({
        "chatInfo": {"type": chat_type, "peerUid": group, "name": name},
        "messages": [{"id": f"synthetic-{group}-{message_time}", "timestamp": message_time,
                      "sender": {"uin": "910010", "nickname": "Synthetic sender"},
                      "content": {"elements": [{"type": "image", "data": {
                          "md5": IMAGE_MD5, "filename": IMAGE_MD5 + ".png"}}]}}]
    }), encoding="utf-8-sig")


@contextlib.contextmanager
def mock_service(deferred=False):
    class Handler(BaseHTTPRequestHandler):
        def do_GET(self):
            headers = dict(self.headers.items())
            self.server.requests.append((self.path, headers))
            if self.path == "/":
                self.reply({"success": True, "data": {"name": self.server.name, "version": "6.2.8",
                            "frontend": {"url": f"http://localhost:{self.server.server_port}/qce"}}})
            elif self.path == "/api/system/info":
                if self.server.redirect:
                    self.send_response(302)
                    self.send_header("Location", self.server.redirect)
                    self.end_headers()
                elif self.authorized():
                    napcat = {"online": self.server.online}
                    if self.server.self_uin:
                        napcat["selfInfo"] = {"uin": self.server.self_uin, "nick": "Synthetic account"}
                    self.reply({"success": True, "data": {"name": "QQChatExporter V6", "version": "6.2.8",
                                "napcat": napcat}})
                else:
                    self.reply({"success": False}, 401)
            elif self.authorized() and self.path.startswith("/api/groups?"):
                page = parse_qs(urlsplit(self.path).query)["page"][0]
                self.reply({"success": True, "data": {"groups": [
                    {"groupCode": "910002", "groupName": "Synthetic online group"} if page == "1"
                    else {"groupCode": "910003", "groupName": "Synthetic second page"}],
                    "hasNext": page == "1"}})
            elif self.authorized() and self.path == "/api/friends":
                self.reply({"success": True, "data": {"friends": [
                    {"uid": "u_fixture", "uin": "910020", "nick": "Synthetic friend"},
                    {"uid": "u_other", "uin": "910021", "nick": "Unselected friend"}]}})
            elif self.authorized() and self.path.startswith("/api/tasks/"):
                task = self.server.tasks[self.path.split("/")[-1]]
                task["polls"] += 1
                if self.server.on_task_poll is not None:
                    reply_body = self.server.on_task_poll(task)
                    if reply_body is not None:
                        self.reply(reply_body)
                        return
                if self.server.hold or task["polls"] == 1:
                    self.reply({"success": True, "data": {"status": "running", "progress": 37}})
                    return
                export = task["export"]
                group = export["peer"]["peerUid"]
                chat_type = "friend" if export["peer"]["chatType"] == 1 else "group"
                end = export["filter"]["endTime"]
                file = Path(export["options"]["outputDir"]) / f"{chat_type}_synthetic_{group}_{end}_{task['id']}.json"
                chat_export(file, export["peer"]["peerUin"], export["sessionName"], end, chat_type)
                self.reply({"success": True, "data": {"status": "completed", "messageCount": 1,
                                                       "filePath": str(file)}})
            else:
                self.reply({"success": False}, 404)

        def do_POST(self):
            if not self.authorized():
                self.reply({"success": False}, 401)
                return
            body = json.loads(self.rfile.read(int(self.headers.get("Content-Length", 0))))
            if self.path == "/api/messages/export":
                opts = body["options"]
                assert body["format"] == "JSON" and Path(opts["outputDir"]) == self.server.exports
                assert opts.get("includeResourceLinks") is True, opts
                assert opts.get("skipDownloadResourceTypes") == ["image", "video", "audio", "file"], opts
                task_id = str(len(self.server.tasks) + 1)
                self.server.tasks[task_id] = {"id": task_id, "export": body, "polls": 0, "cancelled": False}
                self.reply({"success": True, "data": {"taskId": task_id}})
            elif self.path.startswith("/api/tasks/") and self.path.endswith("/cancel"):
                self.server.tasks[self.path.split("/")[-2]]["cancelled"] = True
                self.reply({"success": True})
            else:
                self.reply({"success": False}, 404)

        def authorized(self):
            return (self.headers.get("Authorization") == "Bearer " + TOKEN
                    and self.headers.get("X-Access-Token") == TOKEN)

        def reply(self, body, status=200):
            self.send_response(status)
            self.send_header("Content-Type", "application/json")
            self.end_headers()
            self.wfile.write(json.dumps(body).encode())

        def log_message(self, *_):
            pass

    with ThreadingHTTPServer(("127.0.0.1", 0), Handler, bind_and_activate=False) as server:
        server.server_bind()
        server.requests = []
        server.name = "QQ聊天记录导出工具API"
        server.redirect = ""
        server.online = True
        server.self_uin = "910001"
        server.hold = False
        server.on_task_poll = None
        server.tasks = {}
        thread = threading.Thread(target=server.serve_forever, daemon=True)

        def activate():
            server.server_activate()
            thread.start()

        server.activate = activate
        if not deferred:
            activate()
        try:
            yield server
        finally:
            if thread.is_alive():
                server.shutdown()
                thread.join()


def discovery(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-", dir="/tmp") as temp:
        root = Path(temp).resolve()
        home, data, install = fixture(root)
        env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_DESKTOP_BACKGROUND": "1"}
        with qce_backend(binary, home, data, env) as url:
            detected = request(url, "/api/qce/detect", {"dir": str(install)})
            assert detected.get("edition") == "macos", detected
            assert detected["qce_version"] == "6.2.8", detected
            assert detected["napcat_version"] == "v4.18.19", detected
            assert detected["accounts"] == ["910001"] and detected["qq_path_known"], detected
            found = request(url, "/api/qce/find")
            assert str(install) in [entry["dir"] for entry in found["candidates"]], found
            state = request(url, "/api/qce/status")
            assert state["configured"] and not state["auto_control"], state
            assert request(url, "/api/qce/config", {"qce_dir": ""})["ok"]
            found = request(url, "/api/qce/find")
            assert str(install) in [entry["dir"] for entry in found["candidates"]], found
            print("PASS macOS QCE manual detection, auto-discovery, QQ installation, and opt-in")


def isolation(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-", dir="/tmp") as tmp, mock_service() as mock, socket.socket() as unused:
        root = Path(tmp).resolve()
        home, data, _ = fixture(root)
        unused.bind(("127.0.0.1", 0))
        unused_port = unused.getsockname()[1]
        for candidate_root, port in (
            ("", str(mock.server_port)), (str(root), ""), (str(root), "invalid"),
            (str(root), str(unused_port)),
        ):
            env = {"KOKOMI_QCE_TEST_ROOT": candidate_root, "KOKOMI_QCE_TEST_PORT": port}
            with qce_backend(binary, home, data, env) as url:
                state = request(url, "/api/qce/status")
                assert not state["port_up"] and not state["plain_qq"] and not state["injected_qq"], state
                assert not request(url, "/api/open_qce", {}).get("ok")
                assert not request(url, "/api/qce/start", {"close_qq": True}).get("ok")
                assert not request(url, "/api/qce/stop", {"reopen_qq": True}).get("ok")
        assert not mock.requests
        print("PASS dev-mode fail-closed root and port defaults")


def passwordless(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-", dir="/tmp") as tmp, mock_service() as mock, mock_service() as other:
        root = Path(tmp).resolve()
        home, data, _ = fixture(root)
        marker = root / "opened"
        opener = root / "open"
        opener.write_text('#!/bin/sh\nprintf "%s" "$1" > "${0}ed"\n')
        opener.chmod(0o700)
        env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
        with qce_backend(binary, home, data, env) as url:
            mock.name = "Unrelated localhost server"
            assert request(url, "/api/open_qce", {}).get("error"), "unrecognized localhost server must be rejected"
            assert mock.requests and all("Authorization" not in headers and "X-Access-Token" not in headers
                                         for _, headers in mock.requests)
            assert not marker.exists()

            mock.name = "QQ聊天记录导出工具API"
            mock.redirect = f"http://127.0.0.1:{other.server_port}/steal"
            assert request(url, "/api/open_qce", {}).get("error"), "redirect must fail closed"
            assert not other.requests and not marker.exists()

            mock.redirect = ""
            state = request(url, "/api/qce/status")
            assert state["api_ok"] and state["online"] and state["uin"] == "910001", state
            reply = request(url, "/api/open_qce", {})
            assert reply.get("ok") and TOKEN not in str(reply), reply
            assert marker.read_text() == f"http://127.0.0.1:{mock.server_port}/qce/auth?token={quote(TOKEN, safe='')}"
            assert TOKEN not in (data / "运行日志.log").read_text(encoding="utf-8-sig")
            print("PASS untrusted port, redirect rejection, authenticated readiness, passwordless browser handoff")


def build_fixture_process(root):
    """A signalable executable with a genuine macOS process path."""
    source = root / "fixture.c"
    source.write_text("#include <unistd.h>\nint main(void) { for (;;) pause(); }\n")
    binary = root / "fixture-process"
    subprocess.run(["/usr/bin/clang", str(source), "-o", str(binary)], check=True)
    return binary.read_bytes()


def terminate_fixture(process, executable, data):
    if process.poll() is not None:
        return
    command = subprocess.check_output(["ps", "-ww", "-p", str(process.pid), "-o", "command="], text=True)
    if not fixture_command(command, executable, data):
        raise AssertionError("Refusing to signal a process outside its QQ fixture")
    process.terminate()


def control(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-", dir="/tmp") as tmp, socket.socket() as reserved:
        root = Path(tmp).resolve()
        reserved.bind(("127.0.0.1", 0))
        home, data, install = fixture(root)
        process_bytes = build_fixture_process(root)
        qq = home / "Custom Apps/Custom QQ.app/Contents/MacOS/QQ"
        hosted = install / "QQNapCatRuntime.app/Contents/MacOS/QQ"
        unrelated = root / "Unrelated/QQ.app/Contents/MacOS/QQ"
        for path in (qq, hosted, unrelated):
            path.parent.mkdir(parents=True)
            path.write_bytes(process_bytes)
            path.chmod(0o700)
        (install / "config/qq_path.txt").write_text(str(qq))
        launcher = install / "launcher-user.sh"
        launcher.write_text(
            '#!/bin/sh\nprintf "%s" "$NAPCAT_QQ_PATH" > launched-with\n'
            'exec "$PWD/QQNapCatRuntime.app/Contents/MacOS/QQ" "--data-dir=$KOKOMI_TEST_DATA_DIR"\n')
        launcher.chmod(0o700)
        opener = root / "open"
        opener.write_text('#!/bin/sh\nprintf "%s" "$1" > "${0}ed"\n')
        opener.chmod(0o700)

        plain, other = (subprocess.Popen([str(path), f"--data-dir={data}"]) for path in (qq, unrelated))
        try:
            (root / "processes").write_text(f"{plain.pid}\n{other.pid}\n")
            env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(reserved.getsockname()[1]),
                   "KOKOMI_TEST_DATA_DIR": str(data)}
            with qce_backend(binary, home, data, env) as url:
                start = lambda **opt: request(url, "/api/qce/start", opt, timeout=12)
                status = lambda: request(url, "/api/qce/status")
                assert status()["plain_qq"] == 1, status()
                assert start(close_qq=True).get("error") and plain.poll() is None
                assert request(url, "/api/qce/config", {"auto_control": True})["ok"]
                assert start(keep_qq=True).get("need_confirm") == "close_qq"
                assert plain.poll() is None and not (install / "launched-with").exists()
                try:
                    assert start(close_qq=True).get("started")
                    assert plain.wait(timeout=3) < 0 and other.poll() is None
                    wait_for(lambda: (install / "launched-with").exists() and status()["injected_qq"] == 1)
                    assert (install / "launched-with").read_text() == str(qq)
                    reply = request(url, "/api/qce/stop", {"reopen_qq": True}, timeout=12)
                    assert reply.get("reopened") and not status()["injected_qq"], reply
                    assert (root / "opened").read_text() == str(qq.parents[2]) and other.poll() is None
                finally:
                    request(url, "/api/qce/stop", {"reopen_qq": False}, timeout=12)
            print("PASS opt-in, path-scoped conflict confirmation, launch, stop, and reopen")
        finally:
            for process in (plain, other):
                path = qq if process is plain else unrelated
                terminate_fixture(process, path, data)
                process.wait(timeout=3)


def incremental(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, _ = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        initial = home / "group_source_910004_20261112_123456.json"
        chat_export(initial, "910004", "Synthetic source archive group", 1770000000)

        env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
        with qce_backend(binary, home, data, env) as url:
            assert request(url, "/api/import_qq_export", {"paths": [str(initial)]})["ok"]
            reply = request(url, "/api/qce/config", {
                "export_dir": str(mock.exports), "groups": ["910002"], "new_group_days": 7, "auto_sync_qce": False})
            assert reply["ok"], reply
            groups = lambda: {entry["code"]: entry for entry in request(url, "/api/qce/groups")["groups"]}
            before = groups()
            assert set(before) == {"910002", "910003", "910004"}, before
            assert before["910002"]["checked"] and not before["910003"]["checked"]
            assert before["910004"]["known"] and not before["910004"]["in_qce"]
            assert not before["910002"]["last_export"]

            assert request(url, "/api/qce/update", {}) == {"ok": True, "groups": 1, "starting": False}
            job = lambda: request(url, "/api/qce/status")["job"]
            progress = wait_for(lambda: (current if "37%" in (current := job())["message"] else None))
            assert progress["running"] and progress["current"] == "Synthetic online group", progress
            wait_for(lambda: not job()["running"])
            done = job()
            assert done["done"] == 1 and done["messages"] == 1 and done["phase"] == "done", done
            first = mock.tasks["1"]["export"]
            window = first["filter"]
            assert first["peer"]["peerUid"] == "910002" and window["endTime"] - window["startTime"] == 604800
            after = groups()["910002"]
            assert after["known"] and after["last_export"], after

            mock.hold = True
            assert request(url, "/api/qce/update", {})["ok"]
            wait_for(lambda: "37%" in job()["message"])
            incremental_window = mock.tasks["2"]["export"]["filter"]
            assert incremental_window["startTime"] == window["endTime"] - 600
            assert 0 <= int(time.time()) - incremental_window["endTime"] < 10
            assert request(url, "/api/qce/cancel", {})["ok"]
            wait_for(lambda: not job()["running"])
            cancelled = job()
            assert mock.tasks["2"]["cancelled"] and cancelled["results"][0]["status"] == "cancelled", cancelled
            assert cancelled["phase"] == "cancelled" and cancelled["failed"] == 0, cancelled
            assert groups()["910002"]["last_export"] == after["last_export"]
            print("PASS paginated group merge, selection, lookback, incremental overlap, progress, cancel, and archive sync")


def auto_close(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-", dir="/tmp") as tmp, mock_service(deferred=True) as mock:
        root = Path(tmp).resolve()
        home, data, install = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        executable = build_fixture_process(root)
        plain_path = home / "Applications/QQ.app/Contents/MacOS/QQ"
        plain_path.write_bytes(executable)
        hosted = install / "QQNapCatRuntime.app/Contents/MacOS/QQ"
        hosted.parent.mkdir(parents=True)
        hosted.write_bytes(executable)
        hosted.chmod(0o700)
        launcher = install / "launcher-user.sh"
        launcher.write_text('#!/bin/sh\nprintf "%s" "$$" > running.pid\nexec "$PWD/QQNapCatRuntime.app/Contents/MacOS/QQ" "--data-dir=$KOKOMI_TEST_DATA_DIR"\n')
        launcher.chmod(0o700)
        opener = root / "open"
        opener.write_text('#!/bin/sh\nprintf "%s" "$1" > "${0}ed"\n')
        opener.chmod(0o700)
        plain = subprocess.Popen([str(plain_path), f"--data-dir={data}"])
        try:
            (root / "processes").write_text(str(plain.pid))
            env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port),
                   "KOKOMI_TEST_DATA_DIR": str(data)}
            with qce_backend(binary, home, data, env) as url:
                assert request(url, "/api/qce/config", {"export_dir": str(mock.exports), "groups": ["910002"],
                                                        "auto_control": False, "auto_close": False, "auto_sync_qce": False})["ok"]
                confirmation = request(url, "/api/qce/update", {"mode": "incremental", "keep_qq": True})
                assert confirmation.get("need_confirm") == "close_qq", confirmation
                assert plain.poll() is None and not (install / "running.pid").exists()
                try:
                    assert request(url, "/api/qce/update", {"mode": "incremental", "close_qq": True}).get("starting")
                    wait_for(lambda: (install / "running.pid").exists())
                    assert plain.wait(timeout=3) < 0
                    mock.activate()
                    wait_for(lambda: (status := request(url, "/api/qce/status"))["injected_qq"] and status["online"])

                    def stop_mock_when_launcher_exits():
                        def launcher_stopped():
                            return not request(url, "/api/qce/status")["injected_qq"]
                        wait_for(launcher_stopped, seconds=18)
                        mock.shutdown()
                        mock.server_close()

                    monitor = threading.Thread(target=stop_mock_when_launcher_exits, daemon=True)
                    monitor.start()
                    def finished():
                        job = request(url, "/api/qce/status")["job"]
                        return job if not job["running"] else None
                    final = wait_for(finished, seconds=18)
                    assert final["done"] == 1 and "失败" not in final["message"], final
                    monitor.join(timeout=3)
                    assert not monitor.is_alive()
                    config = json.loads((data / "tiefsee_filter_config.json").read_text(encoding="utf-8-sig"))
                    status = request(url, "/api/qce/status")
                    assert not config["auto_sync_qce"] and not config["qce_auto_control"]
                    assert not status["injected_qq"] and not status["auto_control"]
                    assert (root / "opened").read_text() == str(plain_path.parents[2])
                finally:
                    request(url, "/api/qce/stop", {}, timeout=12)
            print("PASS one-click conflict confirmation, waiting for readiness, export, auto-close, and QQ restore")
        finally:
            terminate_fixture(plain, plain_path, data)
            plain.wait(timeout=3)


def cancel_before_ready(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-", dir="/tmp") as tmp, mock_service(deferred=True) as mock:
        root = Path(tmp).resolve()
        home, data, install = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        executable = build_fixture_process(root)
        plain_path = home / "Applications/QQ.app/Contents/MacOS/QQ"
        plain_path.write_bytes(executable)
        plain_path.chmod(0o700)
        hosted = install / "QQNapCatRuntime.app/Contents/MacOS/QQ"
        hosted.parent.mkdir(parents=True)
        hosted.write_bytes(executable)
        hosted.chmod(0o700)
        launcher = install / "launcher-user.sh"
        launcher.write_text(
            '#!/bin/sh\nprintf "%s" "$$" > running.pid\n'
            'exec "$PWD/QQNapCatRuntime.app/Contents/MacOS/QQ" "--data-dir=$KOKOMI_TEST_DATA_DIR"\n')
        launcher.chmod(0o700)
        opener = root / "open"
        opener.write_text('#!/bin/sh\nprintf "%s" "$1" > "${0}ed"\n')
        opener.chmod(0o700)
        plain = subprocess.Popen([str(plain_path), f"--data-dir={data}"])
        try:
            (root / "processes").write_text(str(plain.pid))
            env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port),
                   "KOKOMI_TEST_DATA_DIR": str(data)}
            with qce_backend(binary, home, data, env) as url:
                try:
                    assert request(url, "/api/qce/config", {
                        "export_dir": str(mock.exports), "groups": ["910002"],
                        "auto_control": True, "auto_close": True})["ok"]
                    assert request(url, "/api/qce/update", {"close_qq": True}).get("starting")
                    wait_for(lambda: (install / "running.pid").exists())
                    assert plain.wait(timeout=3) < 0
                    assert request(url, "/api/qce/cancel", {})["ok"]
                    status = wait_for(lambda: (current if not (current := request(url, "/api/qce/status")["job"])["running"] else None))
                    assert status["phase"] == "cancelled", status
                    assert status["done"] == 0 and not status["failed"], status
                    assert request(url, "/api/qce/status")["injected_qq"] == 0
                    assert (root / "opened").read_text() == str(plain_path.parents[2])
                finally:
                    with contextlib.suppress(Exception):
                        request(url, "/api/qce/stop", {"reopen_qq": False}, timeout=12)
            print("PASS cancel before QCE readiness stops launched process and restores closed QQ")
        finally:
            terminate_fixture(plain, plain_path, data)
            plain.wait(timeout=3)


def readiness_failure(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-", dir="/tmp") as tmp, mock_service(deferred=True) as mock:
        root = Path(tmp).resolve()
        home, data, install = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        executable = build_fixture_process(root)
        plain_path = home / "Applications/QQ.app/Contents/MacOS/QQ"
        plain_path.write_bytes(executable)
        plain_path.chmod(0o700)
        hosted = install / "QQNapCatRuntime.app/Contents/MacOS/QQ"
        hosted.parent.mkdir(parents=True)
        hosted.write_bytes(executable)
        hosted.chmod(0o700)
        launcher = install / "launcher-user.sh"
        launcher.write_text(
            '#!/bin/sh\nprintf "%s" "$$" > running.pid\n'
            'exec "$PWD/QQNapCatRuntime.app/Contents/MacOS/QQ" "--data-dir=$KOKOMI_TEST_DATA_DIR"\n')
        launcher.chmod(0o700)
        opener = root / "open"
        opener.write_text('#!/bin/sh\nprintf "%s" "$1" > "${0}ed"\n')
        opener.chmod(0o700)
        plain = subprocess.Popen([str(plain_path), f"--data-dir={data}"])
        try:
            (root / "processes").write_text(str(plain.pid))
            env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port),
                   "KOKOMI_TEST_DATA_DIR": str(data), "KOKOMI_QCE_TEST_READY_ATTEMPTS": "1"}
            with qce_backend(binary, home, data, env) as url:
                try:
                    assert request(url, "/api/qce/config", {
                        "export_dir": str(mock.exports), "groups": ["910002"],
                        "auto_control": True, "auto_close": True})["ok"]
                    assert request(url, "/api/qce/update", {"close_qq": True}).get("starting")
                    wait_for(lambda: (install / "running.pid").exists())
                    assert plain.wait(timeout=3) < 0
                    status = wait_for(
                        lambda: (current if not (current := request(url, "/api/qce/status")["job"])["running"] else None),
                        seconds=8)
                    assert status["phase"] == "error", status
                    assert request(url, "/api/qce/status")["injected_qq"] == 0
                    assert (root / "opened").read_text() == str(plain_path.parents[2])
                finally:
                    with contextlib.suppress(Exception):
                        request(url, "/api/qce/cancel", {})
                        wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=8)
                        request(url, "/api/qce/stop", {"reopen_qq": True}, timeout=12)
            print("PASS readiness failure stops launched process and restores closed QQ")
        finally:
            terminate_fixture(plain, plain_path, data)
            plain.wait(timeout=3)


def browser(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, _ = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        mock.hold = True
        now = int(time.time())
        (data / "qce_export_state.json").write_text(json.dumps({
            "version": 1,
            "groups": {},
            "friends": {
                "910001:910020": {
                    "name": "Synthetic friend",
                    "self_uin": "910001",
                    "earliest_done": now - 7 * DAY,
                    "latest_done": now - 2 * DAY,
                    "last_end": now - 2 * DAY,
                    "history_complete": False,
                    "last_error": "",
                    "last_export": now - 2 * DAY,
                    "messages": 3,
                    "file": "",
                }
            },
        }), encoding="utf-8-sig")
        runner = root / "qce-browser"
        subprocess.run(["/usr/bin/xcrun", "swiftc", "-parse-as-library",
                        str(Path(__file__).with_name("qce-browser.swift")), "-o", str(runner)], check=True)
        env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
        with qce_backend(binary, home, data, env) as url:
            source_fixture(url, home)
            assert request(url, "/api/qce/config", {"export_dir": str(mock.exports), "groups": ["910002"], "auto_sync_qce": False})["ok"]
            subprocess.run([str(runner), url], check=True, timeout=80, env={**os.environ, "HOME": str(home)})
            assert mock.tasks["1"]["cancelled"]


def signed(app):
    """Use #11's signed-host WebKit seam with the QCE fixture."""
    from app import SignedHost, isolated_bundle, verify_bundle

    with tempfile.TemporaryDirectory(prefix="kokomi-app-qce-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, _ = fixture(root, home=root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        mock.hold = True
        plist = verify_bundle(app)
        host = SignedHost(isolated_bundle(app, home, plist), home, data, plist["CFBundleExecutable"])
        args = ["/usr/bin/open", "-n", "-g", "-W"]
        for name, value in {
            "HOME": str(home), "KOKOMI_DESKTOP_BACKGROUND": "1",
            "KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port),
        }.items():
            args.extend(["--env", f"{name}={value}"])
        args.extend([str(host.app), "--args", "--dev", "--host-test", f"--data-dir={data}", "--port=0"])
        launcher = subprocess.Popen(args, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
        host.launchers.append((launcher, data))
        try:
            host.ready()
            assert request(host.url, "/api/qce/config", {
                "export_dir": str(mock.exports), "groups": ["910002"]})["ok"]
            def visible_text(selector, content):
                return host.javascript(
                    f"return document.querySelector({json.dumps(selector)})?.textContent.includes({json.dumps(content)});")
            status = request(host.url, "/api/qce/status")
            assert status["online"] and status["configured"], status
            wait_for(lambda: host.javascript('return document.body?.dataset.platform === "macos";'))
            assert host.visible()
            host.javascript('document.querySelector("#qceTrigger").click()')
            wait_for(lambda: visible_text("#qceTriggerText", "运行中"))
            host.javascript('document.querySelector("#btnQceUpdate").click()')
            wait_for(lambda: visible_text("#qceTriggerText", "更新中"))
            host.javascript('document.querySelector("#qceTrigger").click()')
            wait_for(lambda: visible_text("#qceJob", "37%"))
            host.javascript('document.querySelector("#btnQceCancel").click()')
            wait_for(lambda: visible_text("#syncHint", "已取消"))
            assert mock.tasks["1"]["cancelled"]
            mock.shutdown()
            mock.server_close()
            plain_path = home / "Applications/QQ.app/Contents/MacOS/QQ"
            plain_path.write_bytes(build_fixture_process(root))
            plain = subprocess.Popen([str(plain_path), f"--data-dir={data}"])
            try:
                (root / "processes").write_text(str(plain.pid))
                assert request(host.url, "/api/qce/config", {"auto_control": True})["ok"]
                host.javascript('document.querySelector("#qceTrigger").click(); document.querySelector("#qceTrigger").click()')
                wait_for(lambda: visible_text("#qcePowerText", "开启 QCE"))
                host.javascript('document.querySelector("#btnQcePower").click()')
                wait_for(lambda: visible_text("#choiceBody", "共用登录名额和聊天数据"))
                host.javascript('document.querySelector("#choiceFoot button").click()')
                wait_for(lambda: host.javascript('return document.querySelector("#choiceModal").style.display === "none";'))
                assert plain.poll() is None
            finally:
                terminate_fixture(plain, plain_path, data)
                plain.wait(timeout=3)
            assert request(host.url, "/api/shutdown", {})["ok"]
            host.exited(launcher)
            print("PASS isolated signed app, WebKit export/progress/cancel, QQ conflict confirmation, and clean quit")
        finally:
            host.clean_up()


def source_fixture(url, home):
    from library import png
    from images import scan

    folder = home / "images"
    folder.mkdir(exist_ok=True)
    png(folder / (IMAGE_MD5 + ".png"), {"Software": "NovelAI", "Description": "synthetic AI"})
    png(folder / "unmatched.png", {"Software": "NovelAI", "Description": "another AI"})
    png(folder / "plain.png", {})
    records = scan(url, folder, ai_only=False, dedupe=False)
    return f"/api/image_sources?id={records[IMAGE_MD5 + '.png']['id']}"


def chunked_history(binary, code):
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, _ = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        config = data / "tiefsee_filter_config.json"
        config.write_text(config.read_text(), encoding="utf-8-sig")
        state_path = data / "qce_export_state.json"
        rate_limited = code == 2004007
        fail_older = True
        first = None
        observed = []

        def poll(task):
            nonlocal first
            flt = task["export"]["filter"]
            window = (flt.get("startTime", 0), flt["endTime"])
            if task["polls"] == 1:
                observed.append(window)
            if first is None:
                first = window
            if window[1] == first[1]:
                return None
            if window[1] >= first[0] - 2 * DAY and rate_limited and fail_older:
                error = 2004007
            elif rate_limited and window[1] >= first[0] - 2 * DAY:
                return None
            else:
                error = 2004000
            return {"success": True, "data": {"status": "failed", "error": f"result={error}"}}

        mock.on_task_poll = poll
        env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
        with qce_backend(binary, home, data, env) as url:
            sources = source_fixture(url, home)
            assert request(url, "/api/qce/config", {
                "export_dir": str(mock.exports), "groups": ["910002"], "new_group_days": 60,
                "auto_sync_qce": False})["ok"]
            job = lambda: request(url, "/api/qce/status")["job"]
            checkpoint = lambda: json.loads(state_path.read_text(encoding="utf-8-sig"))["groups"]["910002"]

            assert request(url, "/api/qce/update", {})["ok"]
            wait_for(lambda: len(observed) >= 2 or not job()["running"], seconds=25)
            assert first[1] - first[0] == 30 * DAY, observed
            assert request(url, sources)["total"] == 1, "first chunk must sync before the next finishes"
            wait_for(lambda: not job()["running"], seconds=40)
            saved = checkpoint()
            assert saved["earliest_done"] == first[0] and saved["latest_done"] == saved["last_end"] == first[1], saved
            assert saved["last_export"] > 0 and saved["messages"] == 1, saved
            assert {30, 14, 7, 1} <= {round((end - start) / DAY) for start, end in observed[1:]}, observed
            assert all(end < first[1] for _, end in observed[1:]), observed
            assert job()["failed"] == int(rate_limited), job()

            if rate_limited:
                assert "2004007" in saved["last_error"] and saved["history_complete"] is False, saved
                state_path.write_text(state_path.read_text(encoding="utf-8-sig"), encoding="utf-8-sig")
                fail_older = False
                count = len(observed)
                assert request(url, "/api/qce/update", {"mode": "backfill"})["ok"]
                wait_for(lambda: not job()["running"], seconds=40)
                resumed = checkpoint()
                assert observed[count][1] in (first[0], first[0] - 1), observed
                assert resumed["latest_done"] == first[1] and resumed["earliest_done"] < first[0], resumed
                assert resumed["history_complete"] and not resumed["last_error"], resumed
                assert request(url, sources)["total"] >= 2
            else:
                assert saved["history_complete"] and not saved["last_error"], saved
            print(f"PASS reverse chunk checkpoint, immediate archive sync and {code} handling")


def no_older_messages(binary):
    chunked_history(binary, 2004000)


def rate_limit_backfill(binary):
    chunked_history(binary, 2004007)


def friend_export(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, _ = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
        with qce_backend(binary, home, data, env) as url:
            source = source_fixture(url, home)
            endpoints = ("/api/scan_status", "/api/qce/status")
            assert all(request(url, route)["unmatched_ai_count"] == 2 for route in endpoints)
            assert not request(url, source)["found"]
            request(url, "/api/qce/groups")
            assert not any(path == "/api/friends" for path, _ in mock.requests)
            assert request(url, "/api/qce/config", {"export_dir": str(mock.exports), "groups": [],
                           "qce_include_friends": True, "friends": ["910020"], "auto_sync_qce": False})["ok"]
            assert request(url, "/api/qce/update", {})["ok"]
            wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"])
            assert any(path == "/api/friends" for path, _ in mock.requests)
            task, = mock.tasks.values()
            peer = task["export"]["peer"]
            assert (peer["chatType"], peer["peerUid"], peer["peerUin"]) == (1, "u_fixture", "910020"), peer
            sources = request(url, source)
            assert sources["primary"]["group"] == "私聊 · Synthetic friend", sources
            assert all(request(url, route)["unmatched_ai_count"] == 1 for route in endpoints)
            assert sum(f.stat().st_size for f in mock.exports.glob("**/resources/**/*") if f.is_file()) == 0
        with qce_backend(binary, home, data, env) as url:
            source = source_fixture(url, home)
            assert request(url, source)["primary"]["group"] == "私聊 · Synthetic friend"
        print("PASS opt-in selected friend export, durable DM attribution and unmatched AI counts")


def real_error_surfacing(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, _ = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        mock.on_task_poll = lambda _task: {
            "success": True,
            "data": {"status": "failed", "error": "获取消息失败: 原生消息查询失败 result=-2"},
        }
        env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
        with qce_backend(binary, home, data, env) as url:
            assert request(url, "/api/qce/config", {
                "export_dir": str(mock.exports), "groups": ["910003"], "auto_sync_qce": False})["ok"]
            assert request(url, "/api/qce/update", {})["ok"]
            wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=15)
            failed = request(url, "/api/qce/status")["job"]
            assert failed["done"] == 0 and failed["failed"] == 1, failed
            assert len(mock.tasks) == 1, mock.tasks
            assert "result=-2" in failed["results"][0]["error"], failed
            saved = json.loads((data / "qce_export_state.json").read_text(encoding="utf-8-sig"))["groups"]["910003"]
            assert "result=-2" in saved["last_error"] and saved["history_complete"] is False, saved
        print("PASS real non-backoff error surfacing and checkpoint persistence")


def gap_no_skip_and_cancel(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, _ = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        state_path = data / "qce_export_state.json"
        env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}

        # 1) Gap 60d -> newest 30d chunk succeeds, middle [prevLatest, chunk1.start] fails with 2004007.
        #    Incremental and backfill MUST both resume the middle gap instead of skipping it.
        now = int(time.time())
        prev_earliest = now - 90 * DAY
        prev_latest = now - 60 * DAY
        state_path.write_text(json.dumps({
            "version": 1,
            "groups": {
                "910002": {
                    "name": "Synthetic online group",
                    "earliest_done": prev_earliest,
                    "latest_done": prev_latest,
                    "last_end": prev_latest,
                    "history_complete": True,
                    "last_error": "",
                    "last_export": prev_latest,
                    "messages": 5,
                    "file": "",
                }
            },
            "friends": {},
        }), encoding="utf-8-sig")

        fail_middle = True
        hold_middle = False
        observed = []

        def poll(task):
            flt = task["export"]["filter"]
            window = (flt.get("startTime", 0), flt["endTime"])
            if task["polls"] == 1:
                observed.append(window)
            if window[1] <= now - 29 * DAY:
                if hold_middle:
                    return {"success": True, "data": {"status": "running", "progress": 25}}
                if fail_middle:
                    return {"success": True, "data": {"status": "failed", "error": "result=2004007"}}
            return None

        mock.on_task_poll = poll
        with qce_backend(binary, home, data, env) as url:
            assert request(url, "/api/qce/config", {
                "export_dir": str(mock.exports), "groups": ["910002"], "new_group_days": 30,
                "auto_sync_qce": False})["ok"]
            job = lambda: request(url, "/api/qce/status")["job"]
            checkpoint = lambda: json.loads(state_path.read_text(encoding="utf-8-sig"))["groups"]["910002"]

            assert request(url, "/api/qce/update", {"mode": "incremental"})["ok"]
            wait_for(lambda: not job()["running"], seconds=35)
            after_fail = checkpoint()
            assert after_fail["history_complete"] is False, after_fail
            assert "2004007" in after_fail["last_error"], after_fail
            has_gap = (after_fail["latest_done"] <= prev_latest or
                       after_fail.get("pending_gap_end", 0) > after_fail.get("pending_gap_start", 0))
            assert has_gap, after_fail
            assert request(url, "/api/qce/status")["backfill_count"] == 1

            # Next incremental run (even BEFORE backfill) must close the unresolved middle gap!
            fail_middle = False
            before_resume = len(observed)
            assert request(url, "/api/qce/update", {"mode": "incremental"})["ok"]
            wait_for(lambda: not job()["running"], seconds=35)
            resumed_windows = observed[before_resume:]
            assert any(s <= prev_latest <= e for s, e in resumed_windows), resumed_windows
            assert any(prev_latest + 20 * DAY <= e <= now - 29 * DAY for _, e in resumed_windows), resumed_windows
            after_resume = checkpoint()
            assert after_resume["latest_done"] >= now - 5, after_resume
            assert after_resume["history_complete"] is True and not after_resume["last_error"], after_resume
            assert request(url, "/api/qce/status")["backfill_count"] == 0

            # 2) Cancel during middle chunk must NEVER restore history_complete=true or skip the gap.
            now2 = int(time.time())
            prev_latest2 = now2 - 60 * DAY
            state_path.write_text(json.dumps({
                "version": 1,
                "groups": {
                    "910002": {
                        "name": "Synthetic online group",
                        "earliest_done": now2 - 90 * DAY,
                        "latest_done": prev_latest2,
                        "last_end": prev_latest2,
                        "history_complete": True,
                        "last_error": "",
                        "last_export": prev_latest2,
                        "messages": 10,
                        "file": "",
                    }
                },
                "friends": {},
            }), encoding="utf-8-sig")
            now = now2
            hold_middle = True
            before_cancel = len(observed)
            assert request(url, "/api/qce/update", {"mode": "incremental"})["ok"]
            wait_for(lambda: len(observed) > before_cancel + 1 and observed[-1][1] <= now2 - 29 * DAY, seconds=20)
            assert request(url, "/api/qce/cancel", {})["ok"]
            wait_for(lambda: not job()["running"], seconds=15)
            after_cancel = checkpoint()
            assert after_cancel["history_complete"] is False, after_cancel
            assert request(url, "/api/qce/status")["backfill_count"] == 1

            hold_middle = False
            before_backfill = len(observed)
            assert request(url, "/api/qce/update", {"mode": "backfill"})["ok"]
            wait_for(lambda: not job()["running"], seconds=35)
            bf_windows = observed[before_backfill:]
            assert any(s <= prev_latest2 <= e for s, e in bf_windows), bf_windows
            assert any(prev_latest2 + 20 * DAY <= e <= now2 - 29 * DAY for _, e in bf_windows), bf_windows
            after_bf = checkpoint()
            assert after_bf["history_complete"] is True and not after_bf["last_error"], after_bf
            assert after_bf["latest_done"] >= now2 - 5, after_bf

            # 3) Incremental must not clear last_error while history_complete is still false.
            now3 = int(time.time())
            state_path.write_text(json.dumps({
                "version": 1,
                "groups": {
                    "910002": {
                        "name": "Synthetic online group",
                        "earliest_done": now3 - 30 * DAY,
                        "latest_done": now3 - 5 * DAY,
                        "last_end": now3 - 5 * DAY,
                        "history_complete": False,
                        "last_error": "result=2004007",
                        "last_export": now3 - 5 * DAY,
                        "messages": 2,
                        "file": "",
                    }
                },
                "friends": {},
            }), encoding="utf-8-sig")
            assert request(url, "/api/qce/update", {"mode": "incremental"})["ok"]
            wait_for(lambda: not job()["running"], seconds=20)
            after_inc = checkpoint()
            assert after_inc["history_complete"] is False and "2004007" in after_inc["last_error"], after_inc

            # 4) 2004007 outer chunk whose sub-splits hit 2004000 must fail (NOT exit early as HitNoMoreFloor).
            state_path.write_text(json.dumps({"version": 1, "groups": {}, "friends": {}}))
            def poll_split_2004000(task):
                flt = task["export"]["filter"]
                span = flt["endTime"] - flt.get("startTime", 0)
                if span >= 29 * DAY:
                    return {"success": True, "data": {"status": "failed", "error": "result=2004007"}}
                return {"success": True, "data": {"status": "failed", "error": "result=2004000"}}

            mock.on_task_poll = poll_split_2004000
            assert request(url, "/api/qce/update", {"mode": "backfill"})["ok"]
            wait_for(lambda: not job()["running"], seconds=25)
            split_job = job()
            assert split_job["failed"] == 1 and split_job["done"] == 0, split_job
            split_saved = checkpoint()
            assert split_saved["history_complete"] is False and "2004007" in split_saved["last_error"], split_saved
        print("PASS QCE gap resume (backfill & incremental), cancel safety, error preservation, and 2004007/2004000 split")


def empty_group_no_backfill_loop(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, _ = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        mock.on_task_poll = lambda _task: {"success": True, "data": {"status": "failed", "error": "result=2004000"}}
        env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
        with qce_backend(binary, home, data, env) as url:
            assert request(url, "/api/qce/config", {
                "export_dir": str(mock.exports), "groups": ["910002"], "new_group_days": 30,
                "auto_sync_qce": False})["ok"]
            assert request(url, "/api/qce/status")["backfill_count"] == 1
            assert request(url, "/api/qce/update", {"mode": "backfill"})["ok"]
            wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=25)
            job = request(url, "/api/qce/status")["job"]
            assert job["failed"] == 0, job
            saved = json.loads((data / "qce_export_state.json").read_text(encoding="utf-8-sig"))["groups"]["910002"]
            assert saved["history_complete"] is True and saved["last_error"] == "" and saved["messages"] == 0, saved
            assert saved["latest_done"] > 0, saved
            assert request(url, "/api/qce/status")["backfill_count"] == 0
            second = request(url, "/api/qce/update", {"mode": "backfill"})
            assert "error" in second, second
        print("PASS empty 2004000 group marks history_complete=true and stops backfill loop")


def account_scoped_dm_checkpoints(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, _ = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
        with qce_backend(binary, home, data, env) as url:
            assert request(url, "/api/qce/config", {
                "export_dir": str(mock.exports), "groups": [], "qce_include_friends": True,
                "friends": ["910020"], "new_group_days": 7, "auto_sync_qce": False})["ok"]
            mock.self_uin = "910001"
            assert request(url, "/api/qce/update", {})["ok"]
            wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=20)
            assert request(url, "/api/qce/status")["backfill_count"] == 0
            friends_a = {f["code"]: f for f in request(url, "/api/qce/groups?include_friends=1")["friends"]}
            assert friends_a["910020"]["history_complete"] is True and friends_a["910020"]["last_export"], friends_a

            # Switch logged-in account to Account B (910002) with the same friend 910020.
            # Account B must NOT inherit Account A's checkpoint OR Account A's -910020 SourceArchive timestamp!
            mock.self_uin = "910002"
            st_b = request(url, "/api/qce/status")
            assert st_b["uin"] == "910002" and st_b["backfill_count"] == 1, st_b
            friends_b = {f["code"]: f for f in request(url, "/api/qce/groups?include_friends=1")["friends"]}
            assert friends_b["910020"]["history_complete"] is False and not friends_b["910020"]["last_export"], friends_b

            # Incremental for Account B must cover the full new_group_days (7d) rather than jumping to Account A's archive timestamp.
            tasks_before = len(mock.tasks)
            assert request(url, "/api/qce/update", {"mode": "incremental"})["ok"]
            wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=20)
            assert len(mock.tasks) == tasks_before + 1, mock.tasks
            flt_b = list(mock.tasks.values())[-1]["export"]["filter"]
            assert flt_b["endTime"] - flt_b["startTime"] == 7 * DAY, flt_b
            assert request(url, "/api/qce/status")["backfill_count"] == 0

            # Also verify backfill for Account B when Account B hasn't synced yet, and fallback when selfUin is unknown.
            mock.self_uin = "910003"
            assert request(url, "/api/qce/update", {"mode": "backfill"})["ok"]
            wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=20)
            assert request(url, "/api/qce/status")["backfill_count"] == 0

            mock.self_uin = ""
            assert request(url, "/api/qce/status")["backfill_count"] == 1
            assert request(url, "/api/qce/update", {})["ok"]
            wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=20)
            assert request(url, "/api/qce/status")["backfill_count"] == 0
        print("PASS account-scoped friend/DM checkpoints and selfUin fallback isolation")


if __name__ == "__main__":
    import sys
    os.environ["no_proxy"] = "127.0.0.1,localhost"
    binary = Path(sys.argv[1]).resolve()
    for case in (gap_no_skip_and_cancel, empty_group_no_backfill_loop, account_scoped_dm_checkpoints,
                 no_older_messages, rate_limit_backfill, friend_export, real_error_surfacing,
                 discovery, isolation, passwordless, control, incremental, auto_close,
                 cancel_before_ready, readiness_failure):
        if len(sys.argv) == 2 or case.__name__ == sys.argv[2]:
            case(binary)

    if len(sys.argv) == 3 and sys.argv[2] == "browser":
        browser(binary)
    if len(sys.argv) == 3 and sys.argv[2] == "signed":
        signed(binary)
