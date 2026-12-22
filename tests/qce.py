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
import shutil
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
            if self.server.on_get is not None:
                custom = self.server.on_get(self.path, headers)
                if custom is not None:
                    self.reply(custom[1], custom[0])
                    return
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
                if self.server.self_uin in self.server.groups_by_uin:
                    groups_page = self.server.groups_by_uin[self.server.self_uin] if page == "1" else []
                    self.reply({"success": True, "data": {"groups": groups_page, "hasNext": False}})
                else:
                    self.reply({"success": True, "data": {"groups": [
                        {"groupCode": "910002", "groupName": "Synthetic online group"} if page == "1"
                        else {"groupCode": "910003", "groupName": "Synthetic second page"}],
                        "hasNext": page == "1"}})
            elif self.authorized() and self.path == "/api/friends":
                if self.server.self_uin in self.server.friends_by_uin:
                    self.reply({"success": True, "data": {"friends": self.server.friends_by_uin[self.server.self_uin]}})
                else:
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
        server.groups_by_uin = {}
        server.friends_by_uin = {}
        server.hold = False
        server.on_task_poll = None
        server.on_get = None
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
                                                        "auto_control": True, "auto_close": False, "auto_sync_qce": False})["ok"]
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
                    assert not config["auto_sync_qce"] and config["qce_auto_control"]
                    assert not status["injected_qq"] and status["auto_control"]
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
    browser_chrome_lifecycle(binary)


def browser_chrome_lifecycle(binary):
    if os.environ.get("KOKOMI_SKIP_BROWSER") == "1":
        print("SKIP QCE Chrome lifecycle checks (no local Chromium executable)")
        return
    # 1) Quiet group returning skipped must NOT trigger failure alert in Chromium
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-ch1-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, _ = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        now = int(time.time())
        (data / "qce_export_state.json").write_text(json.dumps({
            "version": 2, "last_self_uin": "910001",
            "accounts": {"910001": {"groups": {"910002": {
                "name": "Synthetic online group", "earliest_done": now - 30 * DAY,
                "latest_done": now - 1200, "last_end": now - 1200,
                "history_complete": True, "history_complete_verified": True,
                "last_error": "", "last_export": now - 1200, "messages": 1, "file": "",
            }}, "friends": {}}},
            "unclaimed": {"groups": {}, "friends": {}},
        }), encoding="utf-8-sig")
        mock.on_task_poll = lambda _task: {"success": True, "data": {"status": "failed", "error": "result=2004000"}}
        env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
        with qce_backend(binary, home, data, env) as url:
            assert request(url, "/api/qce/config", {"export_dir": str(mock.exports), "groups": ["910002"], "auto_sync_qce": False})["ok"]
            subprocess.run(["node", str(Path(__file__).with_name("qce-chrome.mjs")), url, str(home), "skipped"],
                           check=True, timeout=60)

    # 2) #btnModalBackfill auto-saves modified checkboxes, friends, and new_group_days before backfill
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-ch2-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, _ = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        now_ch2 = int(time.time())
        mock.on_task_poll = lambda task: (
            {"success": True, "data": {"status": "failed", "error": "result=2004000"}}
            if int(task["export"]["filter"]["endTime"]) <= now_ch2 - 25 * DAY else None
        )
        env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
        with qce_backend(binary, home, data, env) as url:
            assert request(url, "/api/qce/config", {
                "export_dir": str(mock.exports), "groups": ["910002"],
                "qce_include_friends": False, "friends": [], "new_group_days": 30, "auto_sync_qce": False,
            })["ok"]
            subprocess.run(["node", str(Path(__file__).with_name("qce-chrome.mjs")), url, str(home), "modal_backfill"],
                           check=True, timeout=60)
            cfg = json.loads((data / "tiefsee_filter_config.json").read_text(encoding="utf-8-sig"))
            acct = cfg["qce_accounts"]["910001"]
            assert acct["groups"] == ["910003"], acct
            assert acct["include_friends"] is True and acct["friends"] == ["910020"], acct
            assert acct["new_group_days"] == 7, acct
            exported = [(t["export"]["peer"]["peerUin"], t["export"]["filter"]["endTime"] - t["export"]["filter"]["startTime"])
                        for t in mock.tasks.values()]
            assert ("910003", 30 * DAY) in exported and ("910020", 30 * DAY) in exported, exported

    # 3) Storage redline warning + trim button inside #qceModal
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-ch3-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, _ = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        res_dir = home / ".qq-chat-exporter/resources"
        res_dir.mkdir(parents=True)
        jsonl = home / ".qq-chat-exporter/resources.jsonl"
        line = b'{"msg":"synthetic-resource-log-entry-padding-0123456789abcdef0123456789abcdef"}\n'
        with jsonl.open("wb") as f:
            for _ in range((51 * 1024 * 1024) // len(line) + 1):
                f.write(line)
            f.write(b'{"tail":"keep-final-line"}\n')
        env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
        with qce_backend(binary, home, data, env) as url:
            assert request(url, "/api/qce/config", {"export_dir": str(mock.exports), "auto_sync_qce": False})["ok"]
            subprocess.run(["node", str(Path(__file__).with_name("qce-chrome.mjs")), url, str(home), "storage_trim"],
                           check=True, timeout=60)
            assert jsonl.stat().st_size < 10 * 1024 * 1024
            assert '{"tail":"keep-final-line"}' in jsonl.read_text(encoding="utf-8")

    # 4) #btnModalRecleanse auto-saves modified selection and invokes recleanse via Tier 2 bridge
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-ch4-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, install = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        with mock_bridge(install) as bridge:
            bridge.on_rpc = lambda m, p, c: (
                {"result": 0, "msgList": [make_raw_pic_msg("ch4-m1", 10, int(time.time()) - 100, "910010", "55000000000000000000000000000001")]}
                if m.endswith("getAioFirstViewLatestMsgs") else {"result": 0, "msgList": []}
            )
            (root / "processes").write_text(f"{bridge.bridge_pid}\n")
            env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
            with qce_backend(binary, home, data, env) as url:
                assert request(url, "/api/qce/config", {
                    "export_dir": str(mock.exports), "groups": ["910002"], "auto_sync_qce": False,
                })["ok"]
                subprocess.run(["node", str(Path(__file__).with_name("qce-chrome.mjs")), url, str(home), "modal_recleanse"],
                               check=True, timeout=60)
                cfg = json.loads((data / "tiefsee_filter_config.json").read_text(encoding="utf-8-sig"))
                assert cfg["qce_accounts"]["910001"]["groups"] == ["910003"], cfg["qce_accounts"]
                tsv_txt = (data / "image_sources.tsv").read_text(encoding="utf-8")
                assert "55000000000000000000000000000001\t910010\t910003" in tsv_txt, tsv_txt


    # 5) Unavailable group status='unavailable' MUST trigger #choiceModal alert in Chromium
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-ch5-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, _ = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
        with qce_backend(binary, home, data, env) as url:
            assert request(url, "/api/qce/config", {"export_dir": str(mock.exports), "groups": ["999888"], "auto_sync_qce": False})["ok"]
            subprocess.run(["node", str(Path(__file__).with_name("qce-chrome.mjs")), url, str(home), "unavailable"],
                           check=True, timeout=60)

    # 6) Inline QR image preview auto-open, reload, manual close, and post-login auto-close
    _run_qce_qr_chrome_preview(binary)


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
                "export_dir": str(mock.exports), "groups": ["910002"], "new_group_days": 60 if rate_limited else 0,
                "auto_sync_qce": False})["ok"]
            job = lambda: request(url, "/api/qce/status")["job"]
            checkpoint = lambda: json.loads(state_path.read_text(encoding="utf-8-sig"))["accounts"]["910001"]["groups"]["910002"]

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
            saved = json.loads((data / "qce_export_state.json").read_text(encoding="utf-8-sig"))["accounts"]["910001"]["groups"]["910003"]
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
            "version": 2,
            "last_self_uin": "910001",
            "accounts": {
                "910001": {
                    "groups": {
                        "910002": {
                            "name": "Synthetic online group",
                            "earliest_done": prev_earliest,
                            "latest_done": prev_latest,
                            "last_end": prev_latest,
                            "history_complete": True,
                            "history_complete_verified": True,
                            "last_error": "",
                            "last_export": prev_latest,
                            "messages": 5,
                            "file": "",
                        }
                    },
                    "friends": {},
                }
            },
            "unclaimed": {"groups": {}, "friends": {}},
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
            checkpoint = lambda: json.loads(state_path.read_text(encoding="utf-8-sig"))["accounts"]["910001"]["groups"]["910002"]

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
                "version": 2,
                "last_self_uin": "910001",
                "accounts": {
                    "910001": {
                        "groups": {
                            "910002": {
                                "name": "Synthetic online group",
                                "earliest_done": now2 - 90 * DAY,
                                "latest_done": prev_latest2,
                                "last_end": prev_latest2,
                                "history_complete": True,
                                "history_complete_verified": True,
                                "last_error": "",
                                "last_export": prev_latest2,
                                "messages": 10,
                                "file": "",
                            }
                        },
                        "friends": {},
                    }
                },
                "unclaimed": {"groups": {}, "friends": {}},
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
                "version": 2,
                "last_self_uin": "910001",
                "accounts": {
                    "910001": {
                        "groups": {
                            "910002": {
                                "name": "Synthetic online group",
                                "earliest_done": now3 - 30 * DAY,
                                "latest_done": now3 - 5 * DAY,
                                "last_end": now3 - 5 * DAY,
                                "history_complete": False,
                                "history_complete_verified": False,
                                "last_error": "result=2004007",
                                "last_export": now3 - 5 * DAY,
                                "messages": 2,
                                "file": "",
                            }
                        },
                        "friends": {},
                    }
                },
                "unclaimed": {"groups": {}, "friends": {}},
            }), encoding="utf-8-sig")
            assert request(url, "/api/qce/update", {"mode": "incremental"})["ok"]
            wait_for(lambda: not job()["running"], seconds=20)
            after_inc = checkpoint()
            assert after_inc["history_complete"] is False and "2004007" in after_inc["last_error"], after_inc

            # 4) 2004007 outer chunk whose sub-splits hit 2004000 must fail (NOT exit early as HitNoMoreFloor).
            state_path.write_text(json.dumps({
                "version": 2, "last_self_uin": "910001",
                "accounts": {"910001": {"groups": {}, "friends": {}}},
                "unclaimed": {"groups": {}, "friends": {}},
            }))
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
            saved = json.loads((data / "qce_export_state.json").read_text(encoding="utf-8-sig"))["accounts"]["910001"]["groups"]["910002"]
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
            assert request(url, "/api/qce/status")["backfill_count"] == 1
            friends_a = {f["code"]: f for f in request(url, "/api/qce/groups?include_friends=1")["friends"]}
            assert friends_a["910020"]["history_complete"] is False and friends_a["910020"]["last_export"], friends_a

            # Switch logged-in account to Account B (910002) with the same friend 910020.
            # Account B must NOT inherit Account A's config, checkpoint OR Account A's -910020 SourceArchive timestamp!
            mock.self_uin = "910002"
            st_b_pre = request(url, "/api/qce/status")
            assert st_b_pre["uin"] == "910002" and st_b_pre["include_friends"] is False and st_b_pre["backfill_count"] == 0, st_b_pre
            assert request(url, "/api/qce/config", {
                "export_dir": str(mock.exports), "groups": [], "qce_include_friends": True,
                "friends": ["910020"], "new_group_days": 7, "auto_sync_qce": False})["ok"]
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
            assert request(url, "/api/qce/status")["backfill_count"] == 1

            # Also verify backfill for Account C when Account C hasn't synced yet, and fallback when selfUin is unknown.
            mock.self_uin = "910003"
            now_c = int(time.time())

            def poll_acct_c(task):
                if task["polls"] == 1:
                    return {"success": True, "data": {"status": "running", "progress": 25}}
                exp = task["export"]
                end_t = int(exp["filter"]["endTime"])
                if end_t <= now_c - 30 * DAY:
                    empty_f = Path(exp["options"]["outputDir"]) / f"empty_c_{end_t}_{task['id']}.json"
                    empty_f.write_text(json.dumps({
                        "chatInfo": {"type": "private", "peerUid": exp["peer"]["peerUid"], "selfUin": "910003"},
                        "messages": [],
                    }), encoding="utf-8")
                    return {"success": True, "data": {"status": "completed", "messageCount": 0, "filePath": str(empty_f)}}
                return None

            mock.on_task_poll = poll_acct_c
            assert request(url, "/api/qce/config", {
                "export_dir": str(mock.exports), "groups": [], "qce_include_friends": True,
                "friends": ["910020"], "new_group_days": 7, "auto_sync_qce": False})["ok"]
            assert request(url, "/api/qce/update", {"mode": "backfill"})["ok"]
            wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=20)
            assert request(url, "/api/qce/status")["backfill_count"] == 1

            mock.self_uin = ""
            assert request(url, "/api/qce/status")["backfill_count"] == 1
            assert request(url, "/api/qce/update", {})["ok"]
            wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=20)
            assert request(url, "/api/qce/status")["backfill_count"] == 1
        print("PASS account-scoped friend/DM checkpoints and selfUin fallback isolation")


def streaming_json_bundle_and_failure_contract(binary):
    from library import png
    from images import scan

    md5_big_early = "a1000000000000000000000000000001"
    md5_big_late = "a1000000000000000000000000000002"
    md5_bundle_p1 = "b2000000000000000000000000000001"
    md5_bundle_p2 = "b2000000000000000000000000000002"
    md5_corrupt = "c3000000000000000000000000000001"
    md5_jsonl_trunc = "c3000000000000000000000000000002"
    md5_text_fake = "c3000000000000000000000000000003"
    md5_html = "d4000000000000000000000000000001"
    md5_ndjson = "ee000000000000000000000000000099"

    with tempfile.TemporaryDirectory(prefix="kokomi-qce-s1-", dir="/tmp") as tmp:
        root = Path(tmp).resolve()
        home, data, _ = fixture(root)
        pic = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ/nt_qq_s1/nt_data/Pic/2026-06/Ori"
        pic.mkdir(parents=True)
        for m in (md5_big_early, md5_big_late, md5_bundle_p1, md5_bundle_p2, md5_corrupt, md5_jsonl_trunc, md5_text_fake, md5_html, md5_ndjson):
            png(pic / f"{m}.png", {"Software": "NovelAI", "Description": f"img-{m}"})

        exports = home / "exports"
        exports.mkdir()
        env = {"KOKOMI_QCE_TEST_ROOT": str(root)}

        with qce_backend(binary, home, data, env) as url:
            recs = scan(url, pic, ai_only=False, dedupe=False)
            assert request(url, "/api/qce/config", {"export_dir": str(exports), "auto_sync_qce": False})["ok"]

            # 1) > 25 MB 2-space indented .json with UTF-8 BOM and chatInfo placed AFTER messages
            big_json = exports / "large_indented_trailing_chatinfo.json"
            pad = "padding-message-text-" + ("x" * 1024)
            ts_early = 1770001111
            ts_late = 1770002222
            with big_json.open("wb") as f:
                f.write(b"\xef\xbb\xbf{\n  \"messages\": [\n")
                first_msg = {
                    "id": "big-early",
                    "timestamp": ts_early,
                    "sender": {"uin": "910011", "nickname": "LargeEarly"},
                    "content": {"elements": [{"type": "image", "data": {"md5": md5_big_early, "filename": md5_big_early + ".png"}}]},
                }
                f.write(("    " + json.dumps(first_msg, indent=2, ensure_ascii=False).replace("\n", "\n    ")).encode("utf-8"))
                # Pad past 26 MB
                filler_obj = {
                    "id": "filler",
                    "timestamp": 1770001500,
                    "sender": {"uin": "910019", "nickname": "Filler"},
                    "content": {"elements": [{"type": "text", "data": {"text": pad}}]},
                }
                filler_block = ",\n    " + json.dumps(filler_obj, indent=2, ensure_ascii=False).replace("\n", "\n    ")
                filler_bytes = filler_block.encode("utf-8")
                written = 0
                while written < 26 * 1024 * 1024:
                    f.write(filler_bytes)
                    written += len(filler_bytes)
                last_msg = {
                    "id": "big-late",
                    "timestamp": ts_late,
                    "sender": {"uin": "910012", "nickname": "LargeLate"},
                    "content": {"elements": [{"type": "image", "data": {"md5": md5_big_late, "filename": md5_big_late + ".png"}}]},
                }
                f.write((",\n    " + json.dumps(last_msg, indent=2, ensure_ascii=False).replace("\n", "\n    ")).encode("utf-8"))
                trailing = {
                    "type": "group",
                    "peerUid": "910088",
                    "name": "Synthetic Large Indented Group",
                }
                f.write(("\n  ],\n  \"chatInfo\": " + json.dumps(trailing, indent=2, ensure_ascii=False).replace("\n", "\n  ") + "\n}\n").encode("utf-8"))
            assert big_json.stat().st_size > 25 * 1024 * 1024
            old_mtime = time.time() - 10
            os.utime(big_json, (old_mtime, old_mtime))

            sync1 = request(url, "/api/sync_qce_now", {}, timeout=15)
            assert sync1.get("ok") and sync1.get("files") == 1, sync1
            s_early = request(url, f"/api/image_sources?id={recs[md5_big_early + '.png']['id']}")
            s_late = request(url, f"/api/image_sources?id={recs[md5_big_late + '.png']['id']}")
            assert s_early.get("found") and s_early["primary"]["qq"] == "910011" and s_early["primary"]["group"] == "Synthetic Large Indented Group" and s_early["primary"]["time"], s_early
            assert s_late.get("found") and s_late["primary"]["qq"] == "910012" and s_late["primary"]["group"] == "Synthetic Large Indented Group" and s_late["primary"]["time"], s_late
            big_json.unlink()

            # 2) export-streaming-jsonl directory bundle (manifest.json + chunks/part_001.jsonl + part_002.jsonl)
            bundle = exports / "group_Bundle_910089_20261112_120000"
            (bundle / "chunks").mkdir(parents=True)
            (bundle / "manifest.json").write_bytes(b"\xef\xbb\xbf" + json.dumps({
                "chatInfo": {"type": "group", "peerUid": "910089", "name": "Synthetic Bundle Group"},
                "chunks": ["chunks/part_001.jsonl", {"path": "chunks/part_002.jsonl"}],
            }).encode("utf-8"))
            long_text = "B" * 80000  # > 64 KB single line crossing read chunk buffer
            p1_msg = {
                "id": "b-p1", "timestamp": 1770003333,
                "sender": {"uin": "910013", "nickname": "BundleP1"},
                "content": {"elements": [{"type": "text", "data": {"text": long_text}}, {"type": "image", "data": {"md5": md5_bundle_p1, "filename": md5_bundle_p1 + ".png"}}]},
            }
            p2_msg = {
                "id": "b-p2", "timestamp": 1770004444,
                "sender": {"uin": "910014", "nickname": "BundleP2"},
                "content": {"elements": [{"type": "image", "data": {"md5": md5_bundle_p2, "filename": md5_bundle_p2 + ".png"}}]},
            }
            (bundle / "chunks" / "part_001.jsonl").write_text(json.dumps(p1_msg) + "\n", encoding="utf-8")
            (bundle / "chunks" / "part_002.jsonl").write_text(json.dumps(p2_msg) + "\n", encoding="utf-8")
            for p in (bundle, bundle / "manifest.json", bundle / "chunks" / "part_001.jsonl", bundle / "chunks" / "part_002.jsonl"):
                os.utime(p, (old_mtime, old_mtime))

            sync2 = request(url, "/api/sync_qce_now", {})
            assert sync2.get("ok") and sync2.get("files") == 1, sync2
            s_p1 = request(url, f"/api/image_sources?id={recs[md5_bundle_p1 + '.png']['id']}")
            s_p2 = request(url, f"/api/image_sources?id={recs[md5_bundle_p2 + '.png']['id']}")
            assert s_p1.get("found") and s_p1["primary"]["qq"] == "910013" and s_p1["primary"]["group"] == "Synthetic Bundle Group" and s_p1["primary"]["time"], s_p1
            assert s_p2.get("found") and s_p2["primary"]["qq"] == "910014" and s_p2["primary"]["group"] == "Synthetic Bundle Group" and s_p2["primary"]["time"], s_p2
            synced_keys = set(json.loads((data / "qce_synced_files.json").read_text(encoding="utf-8-sig")))
            assert not any("part_001.jsonl" in k or "part_002.jsonl" in k or "manifest.json" in k for k in synced_keys), synced_keys
            assert request(url, "/api/sync_qce_now", {}).get("files") == 0
            shutil.rmtree(bundle)

            # 3) Strict failure contract: corrupt truncated JSON (with valid prefix + regex bait)
            corrupt_json = exports / "corrupt_trunc.json"
            corrupt_json.write_text(
                '{"chatInfo":{"type":"group","peerUid":"910091","name":"Bad"},"messages":['
                + json.dumps({"id": "bad1", "timestamp": 1770005555, "sender": {"uin": "910015"},
                              "content": {"elements": [{"type": "image", "data": {"md5": md5_corrupt, "filename": md5_corrupt + ".png"}}]}})
                + ',{"id":"half_cut","sender":{"uin":"910015"',
                encoding="utf-8",
            )
            os.utime(corrupt_json, (old_mtime, old_mtime))
            bad_sync = request(url, "/api/sync_qce_now", {})
            assert bad_sync.get("ok") is False, bad_sync
            bad_import = request(url, "/api/import_qq_export", {"paths": [str(corrupt_json)]})
            assert not bad_import.get("ok"), bad_import
            assert not request(url, f"/api/image_sources?id={recs[md5_corrupt + '.png']['id']}").get("found")
            health = request(url, "/api/sync_health")
            assert any(f["name"] == "corrupt_trunc.json" and f["error"] for f in health["files"]), health["files"]
            synced_after_bad = json.loads((data / "qce_synced_files.json").read_text(encoding="utf-8-sig"))
            assert not any("corrupt_trunc.json" in k for k in synced_after_bad), synced_after_bad
            corrupt_json.unlink()

            # 4) Truncated JSONL (line 1 valid, line 2 truncated)
            trunc_jsonl = exports / "trunc.jsonl"
            trunc_jsonl.write_text(
                json.dumps({"id": "j1", "timestamp": 1770006666, "sender": {"uin": "910016"},
                            "content": {"elements": [{"type": "image", "data": {"md5": md5_jsonl_trunc, "filename": md5_jsonl_trunc + ".png"}}]}})
                + '\n{"id":"j2","sender":{"uin":"910016"',
                encoding="utf-8",
            )
            os.utime(trunc_jsonl, (old_mtime, old_mtime))
            bad_jsonl = request(url, "/api/sync_qce_now", {})
            assert bad_jsonl.get("ok") is False, bad_jsonl
            assert not request(url, f"/api/image_sources?id={recs[md5_jsonl_trunc + '.png']['id']}").get("found")
            synced_after_jsonl = json.loads((data / "qce_synced_files.json").read_text(encoding="utf-8-sig"))
            assert not any("trunc.jsonl" in k for k in synced_after_jsonl), synced_after_jsonl
            trunc_jsonl.unlink()

            # 5) Bundle with missing chunk referenced in manifest.json
            bad_bundle = exports / "group_BadBundle_910092_20261112_120000"
            (bad_bundle / "chunks").mkdir(parents=True)
            (bad_bundle / "manifest.json").write_text(json.dumps({
                "chatInfo": {"type": "group", "peerUid": "910092", "name": "MissingChunkGroup"},
                "chunks": ["chunks/missing_001.jsonl"],
            }), encoding="utf-8")
            os.utime(bad_bundle, (old_mtime, old_mtime))
            os.utime(bad_bundle / "manifest.json", (old_mtime, old_mtime))
            bad_bundle_sync = request(url, "/api/sync_qce_now", {})
            assert bad_bundle_sync.get("ok") is False, bad_bundle_sync
            synced_after_bundle = json.loads((data / "qce_synced_files.json").read_text(encoding="utf-8-sig"))
            assert not any("BadBundle" in k for k in synced_after_bundle), synced_after_bundle
            shutil.rmtree(bad_bundle)

            # 6) Non-empty .json with zero valid JSON structure (plain text bait) -> must reject without ParseMacQceText fallback
            fake_json = exports / "fake_text.json"
            fake_json.write_text(f"2026-11-12 12:34:56 FakeUser(910017)\n[CQ:image,file={md5_text_fake}.png]\n", encoding="utf-8")
            os.utime(fake_json, (old_mtime, old_mtime))
            bad_fake = request(url, "/api/sync_qce_now", {})
            assert bad_fake.get("ok") is False, bad_fake
            assert not request(url, f"/api/image_sources?id={recs[md5_text_fake + '.png']['id']}").get("found")
            fake_json.unlink()

            # 7) Legitimate empty export + HTML export + GBK JSON + natural-sort bundle (no manifest chunks) via /api/import_qq_export
            empty_valid = exports / "empty_valid.json"
            empty_valid.write_text(json.dumps({"chatInfo": {"type": "group", "peerUid": "910093", "name": "EmptyGroup"}, "messages": []}), encoding="utf-8")
            html_file = exports / "group_HtmlGroup_910094_20261112_120000.html"
            html_file.write_text(f'<div data-qq="910018" data-nick="HtmlUser" data-time="2026-11-12 12:34:56"><img src="{md5_html}.png"></div>', encoding="utf-8")
            gbk_json = exports / "gbk_encoded.json"
            gbk_json.write_bytes(json.dumps({
                "chatInfo": {"type": "group", "peerUid": "910095", "name": "中文GBK群"},
                "messages": [{"id": "gbk-1", "timestamp": 1770007777, "sender": {"uin": "910022", "nickname": "中文发送者"},
                              "content": {"elements": [{"type": "image", "data": {"md5": md5_big_early, "filename": md5_big_early + ".png"}}]}}]
            }, ensure_ascii=False).encode("gbk"))
            for p in (empty_valid, html_file, gbk_json):
                os.utime(p, (old_mtime, old_mtime))
            ok_sync = request(url, "/api/sync_qce_now", {})
            assert ok_sync.get("ok") is True and ok_sync.get("files") == 3, ok_sync
            s_html = request(url, f"/api/image_sources?id={recs[md5_html + '.png']['id']}")
            assert s_html.get("found") and s_html["primary"]["qq"] == "910018", s_html

            # Natural-sort bundle without explicit "chunks" array, imported via /api/import_qq_export
            nat_bundle = home / "manual_bundle_910096"
            (nat_bundle / "chunks").mkdir(parents=True)
            (nat_bundle / "manifest.json").write_text(json.dumps({
                "chatInfo": {"type": "group", "peerUid": "910096", "name": "ManualBundleGroup"},
            }), encoding="utf-8")
            (nat_bundle / "chunks" / "part_10.jsonl").write_text(json.dumps({
                "id": "nb-10", "timestamp": 1770008888, "sender": {"uin": "910023", "nickname": "LaterTen"},
                "content": {"elements": [{"type": "image", "data": {"md5": md5_bundle_p2, "filename": md5_bundle_p2 + ".png"}}]}
            }) + "\n", encoding="utf-8")
            (nat_bundle / "chunks" / "part_2.jsonl").write_text(json.dumps({
                "id": "nb-2", "timestamp": 1770008800, "sender": {"uin": "910024", "nickname": "EarlierTwo"},
                "content": {"elements": [{"type": "image", "data": {"md5": md5_bundle_p2, "filename": md5_bundle_p2 + ".png"}}]}
            }) + "\n", encoding="utf-8")
            man_imp = request(url, "/api/import_qq_export", {"paths": [str(nat_bundle)]})
            assert man_imp.get("ok") and man_imp.get("files") == 1, man_imp
            s_nat = request(url, f"/api/image_sources?id={recs[md5_bundle_p2 + '.png']['id']}")
            assert any(g["name"] == "ManualBundleGroup" for g in s_nat["groups"]), s_nat

            # 8) Comma-separated NDJSON lines + "chatInfo": {...} header/trailer lines in JSONL stream
            ndjson_file = home / "comma_header_trailer.jsonl"
            ndjson_file.write_text(
                '\ufeff"chatInfo": {"type":"group","peerUid":"910097","name":"CommaHeaderGroup"},\n'
                + json.dumps({"id": "nd-1", "timestamp": 1770009100, "sender": {"uin": "910025", "nickname": "NdUser"},
                              "content": {"elements": [{"type": "image", "data": {"md5": md5_ndjson, "filename": md5_ndjson + ".png"}}]}})
                + ',\n'
                + '"chatInfo": {"type":"group","peerUid":"910097","name":"CommaTrailerGroup"}\n',
                encoding="utf-8",
            )
            nd_imp = request(url, "/api/import_qq_export", {"paths": [str(ndjson_file)]})
            assert nd_imp.get("ok") and nd_imp.get("files") == 1, nd_imp
            s_nd = request(url, f"/api/image_sources?id={recs[md5_ndjson + '.png']['id']}")
            assert s_nd.get("found") and s_nd["primary"]["qq"] == "910025" and any(g["name"] == "CommaTrailerGroup" for g in s_nd["groups"]), s_nd
            print("PASS Slice 1 >25MB indented BOM JSON (trailing chatInfo), streaming JSONL bundle, strict failure contract, GBK JSON, and HTML/empty exports")


@contextlib.contextmanager
def mock_bridge(scope_dir, *, allow_lsof=True):
    """Loopback RPC bridge fronted by a real `node` child process so OS lsof PID checks are genuine."""
    class BridgeHandler(BaseHTTPRequestHandler):
        def do_GET(self):
            self.server.get_requests.append((self.path, dict(self.headers.items())))
            if self.server.on_get is not None:
                custom = self.server.on_get(self.path)
                if custom is not None:
                    status, body = custom
                    self.reply(body, status)
                    return
            if self.path == "/healthz":
                self.reply({"ok": True})
            else:
                self.reply({"ok": False, "error": "not found"}, 404)

        def do_POST(self):
            raw = self.rfile.read(int(self.headers.get("Content-Length", 0)))
            body = json.loads(raw) if raw else {}
            self.server.rpc_calls.append(body)
            method = body.get("method", "")
            params = body.get("params") or []
            if method == "Core.selfInfo":
                if self.server.self_info_override is not None:
                    res = self.server.self_info_override()
                    if isinstance(res, tuple):
                        self.reply(res[1], res[0])
                    else:
                        self.reply({"id": 1, "ok": True, "result": res})
                    return
                self.reply({"id": 1, "ok": True, "result": {
                    "uin": self.server.self_uin, "uid": "u_self_" + self.server.self_uin, "nick": "Synthetic Bridge Self"
                }})
                return
            if self.server.on_rpc is not None:
                resp = self.server.on_rpc(method, params, self.server.rpc_calls)
                if resp is not None:
                    if isinstance(resp, tuple):
                        self.reply(resp[1], resp[0])
                    else:
                        self.reply({"id": len(self.server.rpc_calls), "ok": True, "result": resp})
                    return
            self.reply({"id": len(self.server.rpc_calls), "ok": False, "error": f"Unknown method: {method}"}, 200)

        def reply(self, body, status=200):
            self.send_response(status)
            self.send_header("Content-Type", "application/json")
            self.end_headers()
            self.wfile.write(json.dumps(body).encode("utf-8"))

        def log_message(self, *_):
            pass

    proxy_dir = Path(scope_dir) / "plugins/qce"
    proxy_dir.mkdir(parents=True, exist_ok=True)
    proxy_js = proxy_dir / "bridge-proxy.mjs"
    port_file = proxy_dir / f"bridge-port-{os.getpid()}-{time.monotonic_ns()}.txt"
    proxy_js.write_text(
        "import http from 'node:http';\n"
        "import fs from 'node:fs';\n"
        "const targetPort = parseInt(process.argv[2], 10);\n"
        "const portFile = process.argv[3];\n"
        "const server = http.createServer((req, res) => {\n"
        "  const chunks = [];\n"
        "  req.on('data', c => chunks.push(c));\n"
        "  req.on('end', () => {\n"
        "    const up = http.request({ host: '127.0.0.1', port: targetPort, path: req.url, method: req.method, headers: req.headers }, ures => {\n"
        "      res.writeHead(ures.statusCode || 500, ures.headers);\n"
        "      ures.pipe(res);\n"
        "    });\n"
        "    up.on('error', () => { if (!res.headersSent) res.writeHead(502); res.end('bad gateway'); });\n"
        "    if (chunks.length) up.write(Buffer.concat(chunks));\n"
        "    up.end();\n"
        "  });\n"
        "});\n"
        "server.listen(0, '127.0.0.1', () => {\n"
        "  fs.writeFileSync(portFile, String(server.address().port));\n"
        "});\n",
        encoding="utf-8",
    )

    with ThreadingHTTPServer(("127.0.0.1", 0), BridgeHandler) as server:
        server.get_requests = []
        server.rpc_calls = []
        server.self_uin = "910001"
        server.self_info_override = None
        server.on_get = None
        server.on_rpc = None
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        node_bin = shutil.which("node")
        assert node_bin, "node executable is required for bridge fixture"
        proc = subprocess.Popen([node_bin, str(proxy_js), str(server.server_port), str(port_file)],
                                stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        try:
            wait_for(lambda: port_file.exists() and port_file.read_text().strip().isdigit(), seconds=5)
            server.bridge_port = int(port_file.read_text().strip())
            server.bridge_pid = proc.pid
            yield server
        finally:
            if proc.poll() is None:
                proc.terminate()
                proc.wait(timeout=3)
            with contextlib.suppress(OSError):
                port_file.unlink()
            server.shutdown()
            thread.join(timeout=3)


def make_raw_pic_msg(msg_id, seq, msg_time, sender_uin, md5_hex, nick="SyntheticSender"):
    return {
        "msgId": str(msg_id),
        "msgSeq": str(seq),
        "msgTime": str(msg_time),
        "senderUin": str(sender_uin),
        "sendNickName": nick,
        "elements": [{"picElement": {"md5HexStr": md5_hex, "fileName": md5_hex + ".png", "fileSize": "1234"}}],
        "records": [],
    }


def bridge_discovery_verification_and_fallback(binary):
    from library import png
    from images import scan

    md5_t2_new = "11000000000000000000000000000001"
    md5_t1_old = "11000000000000000000000000000002"
    md5_reconn = "11000000000000000000000000000003"

    # 1) Ephemeral bridge discovery (runtime log + lsof), zombie rejection, and account mismatch fallback
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-t8s1a-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, install = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        log_dir = install / "logs"
        log_dir.mkdir(parents=True, exist_ok=True)
        runtime_log = log_dir / "qce-runtime.log"
        zombie_dir = root / "zombie_qce"
        zombie_dir.mkdir()

        with mock_bridge(zombie_dir) as zombie, mock_bridge(install) as bridge:
            # Put zombie PID in processes file AND write zombie port into runtime log -> MUST STILL BE REJECTED because zombie is outside install!
            (root / "processes").write_text(f"{zombie.bridge_pid}\n")
            runtime_log.write_text(f"[info] NapCat bridge: http://127.0.0.1:{zombie.bridge_port}\n", encoding="utf-8")
            env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
            with qce_backend(binary, home, data, env) as url:
                assert request(url, "/api/qce/config", {
                    "export_dir": str(mock.exports), "groups": ["910002"], "new_group_days": 7, "auto_sync_qce": False,
                })["ok"]
                st_z = request(url, "/api/qce/status")
                assert st_z.get("bridge_ready") is False, st_z
                assert st_z.get("bridge_port") != zombie.bridge_port, st_z
                # Update must degrade cleanly to Tier 1 HTTP (prettyFormat=False) and NEVER touch zombie RPC!
                assert request(url, "/api/qce/update", {})["ok"]
                wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=20)
                assert not zombie.rpc_calls, f"Zombie bridge must never receive RPCs: {zombie.rpc_calls}"
                assert len(mock.tasks) >= 1
                assert mock.tasks["1"]["export"]["options"].get("prettyFormat") is False, mock.tasks["1"]["export"]["options"]

                # Now register legitimate bridge PID; test Core.selfInfo.uin mismatch -> reject & fallback to Tier 1!
                (root / "processes").write_text(f"{zombie.bridge_pid}\n{bridge.bridge_pid}\n")
                runtime_log.write_text(f"[info] bridge ready on port {bridge.bridge_port}\n", encoding="utf-8")
                bridge.self_uin = "910099"  # Mismatch vs mock.self_uin ("910001")
                st_mis = request(url, "/api/qce/status")
                assert st_mis.get("bridge_ready") is False, st_mis
                tasks_before = len(mock.tasks)
                assert request(url, "/api/qce/update", {"mode": "incremental"})["ok"]
                wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=20)
                assert all(c.get("method") == "Core.selfInfo" for c in bridge.rpc_calls), bridge.rpc_calls
                assert len(mock.tasks) > tasks_before
                last_task = list(mock.tasks.values())[-1]["export"]
                assert last_task["options"].get("prettyFormat") is False, last_task["options"]

                # Fix selfInfo.uin -> bridge_ready becomes True and discovers random ephemeral bridge_port from runtime log!
                bridge.self_uin = "910001"
                st_ok = request(url, "/api/qce/status")
                assert st_ok.get("bridge_ready") is True and st_ok.get("bridge_port") == bridge.bridge_port, st_ok

                # Also verify discovery via pure lsof when runtime log has no bridge port line!
                runtime_log.unlink()
                st_lsof = request(url, "/api/qce/status")
                assert st_lsof.get("bridge_ready") is True and st_lsof.get("bridge_port") == bridge.bridge_port, st_lsof

    # 2) Mid-run bridge drop -> preserve unverified older range & seamless Tier 1 HTTP fallback + reconnect re-verification
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-t8s1b-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, install = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        pic = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ/nt_qq_t8s1/nt_data/Pic/2026-06/Ori"
        pic.mkdir(parents=True)
        for m in (md5_t2_new, md5_t1_old, md5_reconn):
            png(pic / f"{m}.png", {"Software": "NovelAI", "Description": f"t8s1-{m}"})

        now = int(time.time())
        t_new = now - 2 * DAY
        t_split = now - 5 * DAY
        t_old = now - 20 * DAY
        tier1_windows = []

        def poll_fallback(task):
            if task["polls"] == 1:
                tier1_windows.append((task["export"]["filter"].get("startTime", 0), task["export"]["filter"]["endTime"]))
                return {"success": True, "data": {"status": "running", "progress": 25}}
            exp = task["export"]
            flt = exp["filter"]
            assert exp["options"].get("prettyFormat") is False, exp["options"]
            out = Path(exp["options"]["outputDir"]) / f"fallback_{flt['endTime']}_{task['id']}.json"
            msgs = []
            if flt.get("startTime", 0) <= t_old <= flt["endTime"]:
                msgs.append({
                    "id": "t1-old-1", "timestamp": t_old,
                    "sender": {"uin": "910012", "nickname": "Tier1Older"},
                    "content": {"elements": [{"type": "image", "data": {"md5": md5_t1_old, "filename": md5_t1_old + ".png"}}]},
                })
            out.write_text(json.dumps({"chatInfo": {"type": "group", "peerUid": "910002", "name": "Synthetic online group"}, "messages": msgs}), encoding="utf-8")
            return {"success": True, "data": {"status": "completed", "messageCount": len(msgs), "filePath": str(out)}}

        mock.on_task_poll = poll_fallback
        env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}

        with mock_bridge(install) as bridge1:
            drop_after_first = True

            def rpc_drop(method, params, _calls):
                nonlocal drop_after_first
                if method.endswith("getAioFirstViewLatestMsgs"):
                    return {"result": 0, "msgList": [
                        make_raw_pic_msg("b-new-1", 200, t_new, "910011", md5_t2_new, "Tier2New"),
                        make_raw_pic_msg("b-new-2", 150, t_split, "910011", md5_t2_new, "Tier2New"),
                    ]}
                if method.endswith("getMsgsBySeqAndCount"):
                    if drop_after_first:
                        return (500, {"ok": False, "error": "simulated mid-run bridge socket drop"})
                    return {"result": 0, "msgList": []}
                return {"result": 0, "msgList": []}

            bridge1.on_rpc = rpc_drop
            (root / "processes").write_text(f"{bridge1.bridge_pid}\n")
            with qce_backend(binary, home, data, env) as url:
                recs = scan(url, pic.parents[2], ai_only=False, dedupe=False)
                assert request(url, "/api/qce/config", {
                    "export_dir": str(mock.exports), "groups": ["910002"], "new_group_days": 30, "auto_sync_qce": False,
                })["ok"]
                assert request(url, "/api/qce/update", {})["ok"]
                wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=30)
                job1 = request(url, "/api/qce/status")["job"]
                assert job1["done"] == 1 and job1["failed"] == 0, job1
                assert tier1_windows, "Tier 1 fallback MUST run after mid-run bridge drop"
                # Fallback must cover the older unverified window <= t_split + 1 (not skipping it!)
                assert any(s <= t_old <= e and e <= t_split + 5 for s, e in tier1_windows), tier1_windows
                assert request(url, f"/api/image_sources?id={recs[md5_t2_new + '.png']['id']}")["primary"]["qq"] == "910011"
                assert request(url, f"/api/image_sources?id={recs[md5_t1_old + '.png']['id']}")["primary"]["qq"] == "910012"
                log_txt = (data / "运行日志.log").read_text(encoding="utf-8-sig")
                assert "[ERROR]" not in log_txt, log_txt
                assert "降级" in log_txt or "桥接" in log_txt, log_txt

                # Reconnect verification: bridge1 stops and bridge2 comes up on a brand-new random ephemeral port
                old_port = bridge1.bridge_port
                with mock_bridge(install) as bridge2:
                    # The export captures its upper time bound before issuing the bridge RPC.
                    reconnect_time = int(time.time()) - 1
                    bridge2.on_rpc = lambda m, p, c: (
                        {"result": 0, "msgList": [make_raw_pic_msg("b-reconn", 205, reconnect_time, "910013", md5_reconn, "ReconnUser")]}
                        if m.endswith("getAioFirstViewLatestMsgs") else {"result": 0, "msgList": []}
                    )
                    (root / "processes").write_text(f"{bridge2.bridge_pid}\n")
                    st_re = request(url, "/api/qce/status")
                    assert st_re["bridge_ready"] is True and st_re["bridge_port"] == bridge2.bridge_port and st_re["bridge_port"] != old_port, st_re
                    tasks_before = len(mock.tasks)
                    assert request(url, "/api/qce/update", {"mode": "incremental"})["ok"]
                    wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=20)
                    assert len(mock.tasks) == tasks_before, "Reconnected bridge2 must handle incremental without Tier 1!"
                    reconnect_source = request(url, f"/api/image_sources?id={recs[md5_reconn + '.png']['id']}")
                    assert reconnect_source.get("primary", {}).get("qq") == "910013", reconnect_source
    print("PASS Ticket 08 Slice 1 bridge discovery, zombie/uin rejection, mid-run Tier 1 fallback, and reconnect re-verification")


def getmultimsg_drop_triggers_tier1_fallback(binary):
    from library import png
    from images import scan

    md5_fwd_drop = "11000000000000000000000000000091"
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-s2r-f1-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, install = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        pic = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ/nt_qq_s2f1/nt_data/Pic/2026-06/Ori"
        pic.mkdir(parents=True)
        png(pic / f"{md5_fwd_drop}.png", {"Software": "NovelAI", "Description": "s2f1-fwd"})

        t_msg = int(time.time()) - 1800

        def poll_tier1(task):
            if task["polls"] == 1:
                return {"success": True, "data": {"status": "running", "progress": 50}}
            exp = task["export"]
            out = Path(exp["options"]["outputDir"]) / f"tier1_fwd_{task['id']}.json"
            msgs = [{
                "id": "m-fwd-root", "timestamp": t_msg,
                "sender": {"uin": "910010", "nickname": "FwdSender"},
                "content": {"elements": [{"type": "forward", "data": {"messages": [{
                    "id": "m-fwd-inner", "timestamp": t_msg - 60,
                    "sender": {"uin": "910031", "nickname": "OrigAuthor"},
                    "content": {"elements": [{"type": "image", "data": {"md5": md5_fwd_drop, "filename": md5_fwd_drop + ".png"}}]},
                }]}}]},
            }]
            out.write_text(json.dumps({"chatInfo": {"type": "group", "peerUid": "910002", "name": "Synthetic online group"}, "messages": msgs}), encoding="utf-8")
            return {"success": True, "data": {"status": "completed", "messageCount": 1, "filePath": str(out)}}

        mock.on_task_poll = poll_tier1

        def on_rpc(method, params, _calls):
            if method.endswith("getAioFirstViewLatestMsgs"):
                return {"result": 0, "msgList": [{
                    "msgId": "m-fwd-root", "msgSeq": "10", "msgTime": str(t_msg),
                    "senderUin": "910010", "sendNickName": "FwdSender",
                    "elements": [{"multiForwardMsgElement": {"resId": "res-drop", "fileName": "fwd.xml"}}],
                    "records": [],
                }]}
            if method.endswith("getMultiMsg"):
                return (500, {"ok": False, "error": "bridge dropped during getMultiMsg"})
            return {"result": 0, "msgList": []}

        with mock_bridge(install) as bridge:
            bridge.on_rpc = on_rpc
            (root / "processes").write_text(f"{bridge.bridge_pid}\n")
            env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
            with qce_backend(binary, home, data, env) as url:
                recs = scan(url, pic.parents[2], ai_only=False, dedupe=False)
                assert request(url, "/api/qce/config", {
                    "export_dir": str(mock.exports), "groups": ["910002"], "new_group_days": 7, "auto_sync_qce": False,
                })["ok"]
                assert request(url, "/api/qce/update", {})["ok"]
                wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=25)
                job_res = request(url, "/api/qce/status")["job"]
                assert job_res["done"] == 1 and job_res["failed"] == 0, job_res
                assert len(mock.tasks) >= 1, f"getMultiMsg 500/drop MUST trigger Tier 1 HTTP fallback: {mock.tasks}"
                src = request(url, f"/api/image_sources?id={recs[md5_fwd_drop + '.png']['id']}")
                assert src.get("found") and src["forwards"][0]["author_qq"] == "910031", src
    print("PASS Stage2-Fix1 getMultiMsg 500/drop triggers Tier 1 HTTP fallback without silent loss")


def group_seq1_firstpage_drain_and_congestion_max_rounds(binary):
    from library import png
    from images import scan

    def md5_n(prefix, n):
        return f"{prefix:04x}{n:028x}"

    # Part A: first page has rawCount >= pageSize (5), pageMaxSeq=2, pageMinSeq=1 with 3 older seq=1 msgs behind
    seq1_md5s = [md5_n(0x2301, i) for i in range(7)]
    seq2_md5 = md5_n(0x2302, 1)
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-s2f2a-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, install = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        pic = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ/nt_qq_s2f2a/nt_data/Pic/2026-06/Ori"
        pic.mkdir(parents=True)
        for m in seq1_md5s + [seq2_md5]:
            png(pic / f"{m}.png", {"Software": "NovelAI", "Description": f"s2f2a-{m}"})

        t0 = int(time.time()) - 3600
        timeline = [make_raw_pic_msg(f"s1-{i}", 1, t0 + i, "910011", m, "SeqOneUser") for i, m in enumerate(seq1_md5s)]
        timeline.append(make_raw_pic_msg("s2-0", 2, t0 + 100, "910012", seq2_md5, "SeqTwoUser"))

        def on_rpc_a(method, params, _calls):
            if method.endswith("getAioFirstViewLatestMsgs"):
                count = int(params[1])
                return {"result": 0, "msgList": timeline[-count:]}
            if method.endswith("getMsgsBySeqAndCount"):
                anchor_seq = int(params[1])
                count = int(params[2])
                matched = [m for m in timeline if int(m["msgSeq"]) <= anchor_seq]
                return {"result": 0, "msgList": matched[-count:]}
            if method.endswith("getMsgsIncludeSelf") or method.endswith("getMsgHistory"):
                anchor_id = str(params[1])
                count = int(params[2])
                idx_map = {m["msgId"]: i for i, m in enumerate(timeline)}
                if anchor_id not in idx_map:
                    return {"result": 0, "msgList": []}
                end_idx = idx_map[anchor_id] + 1
                start_idx = max(0, end_idx - count)
                return {"result": 0, "msgList": timeline[start_idx:end_idx]}
            return {"result": 0, "msgList": []}

        with mock_bridge(install) as bridge:
            bridge.on_rpc = on_rpc_a
            (root / "processes").write_text(f"{bridge.bridge_pid}\n")
            env = {
                "KOKOMI_QCE_TEST_ROOT": str(root),
                "KOKOMI_QCE_TEST_PORT": str(mock.server_port),
                "KOKOMI_QCE_BRIDGE_PAGE_SIZE": "5",
            }
            with qce_backend(binary, home, data, env) as url:
                recs = scan(url, pic.parents[2], ai_only=False, dedupe=False)
                assert request(url, "/api/qce/config", {
                    "export_dir": str(mock.exports), "groups": ["910002"], "new_group_days": 0, "auto_sync_qce": False,
                })["ok"]
                assert request(url, "/api/qce/update", {})["ok"]
                wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=25)
                assert len(mock.tasks) == 0, mock.tasks
                for m in seq1_md5s + [seq2_md5]:
                    src = request(url, f"/api/image_sources?id={recs[m + '.png']['id']}")
                    assert src.get("found"), (m, src)

    # Part B: congestion exceeding max rounds MUST throw BridgeDropException -> Tier 1 fallback (no silent skip!)
    cong_md5s = [md5_n(0x2303, i) for i in range(20)]
    old49_md5 = md5_n(0x2304, 1)
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-s2f2b-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, install = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        pic = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ/nt_qq_s2f2b/nt_data/Pic/2026-06/Ori"
        pic.mkdir(parents=True)
        for m in cong_md5s + [old49_md5]:
            png(pic / f"{m}.png", {"Software": "NovelAI", "Description": f"s2f2b-{m}"})

        t0 = int(time.time()) - 3600
        timeline = [make_raw_pic_msg("old-49", 49, t0 - 100, "910014", old49_md5, "Old49")]
        for i, m in enumerate(cong_md5s):
            timeline.append(make_raw_pic_msg(f"c50-{i:02d}", 50, t0 + i, "910011", m, "SpamUser"))

        def poll_tier1_cong(task):
            if task["polls"] == 1:
                return {"success": True, "data": {"status": "running", "progress": 50}}
            exp = task["export"]
            flt = exp["filter"]
            out = Path(exp["options"]["outputDir"]) / f"cong_fallback_{task['id']}.json"
            msgs = []
            for raw in timeline:
                mt = int(raw["msgTime"])
                if flt.get("startTime", 0) <= mt <= flt["endTime"]:
                    msgs.append({
                        "id": raw["msgId"], "timestamp": mt,
                        "sender": {"uin": raw["senderUin"], "nickname": raw["sendNickName"]},
                        "content": {"elements": [{"type": "image", "data": {"md5": raw["elements"][0]["picElement"]["md5HexStr"], "filename": raw["elements"][0]["picElement"]["fileName"]}}]},
                    })
            out.write_text(json.dumps({"chatInfo": {"type": "group", "peerUid": "910002", "name": "Synthetic online group"}, "messages": msgs}), encoding="utf-8")
            return {"success": True, "data": {"status": "completed", "messageCount": len(msgs), "filePath": str(out)}}

        mock.on_task_poll = poll_tier1_cong

        def on_rpc_b(method, params, _calls):
            if method.endswith("getAioFirstViewLatestMsgs"):
                count = int(params[1])
                return {"result": 0, "msgList": timeline[-count:]}
            if method.endswith("getMsgsBySeqAndCount"):
                anchor_seq = int(params[1])
                count = int(params[2])
                matched = [m for m in timeline if int(m["msgSeq"]) <= anchor_seq]
                return {"result": 0, "msgList": matched[-count:]}
            if method.endswith("getMsgsIncludeSelf") or method.endswith("getMsgHistory"):
                anchor_id = str(params[1])
                count = int(params[2])
                idx_map = {m["msgId"]: i for i, m in enumerate(timeline)}
                if anchor_id not in idx_map:
                    return {"result": 0, "msgList": []}
                end_idx = idx_map[anchor_id] + 1
                start_idx = max(0, end_idx - count)
                return {"result": 0, "msgList": timeline[start_idx:end_idx]}
            return {"result": 0, "msgList": []}

        with mock_bridge(install) as bridge:
            bridge.on_rpc = on_rpc_b
            (root / "processes").write_text(f"{bridge.bridge_pid}\n")
            env = {
                "KOKOMI_QCE_TEST_ROOT": str(root),
                "KOKOMI_QCE_TEST_PORT": str(mock.server_port),
                "KOKOMI_QCE_BRIDGE_PAGE_SIZE": "5",
                "KOKOMI_QCE_BRIDGE_MAX_CONGESTION_ROUNDS": "3",
            }
            with qce_backend(binary, home, data, env) as url:
                recs = scan(url, pic.parents[2], ai_only=False, dedupe=False)
                assert request(url, "/api/qce/config", {
                    "export_dir": str(mock.exports), "groups": ["910002"], "new_group_days": 7, "auto_sync_qce": False,
                })["ok"]
                assert request(url, "/api/qce/update", {})["ok"]
                wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=25)
                assert len(mock.tasks) >= 1, f"Max congestion rounds MUST fall back to Tier 1 HTTP: {mock.tasks}"
                for m in cong_md5s + [old49_md5]:
                    src = request(url, f"/api/image_sources?id={recs[m + '.png']['id']}")
                    assert src.get("found"), (m, src)
                log_txt = (data / "运行日志.log").read_text(encoding="utf-8-sig")
                assert "窄游标安全上限" in log_txt or "降级" in log_txt, log_txt
    print("PASS Stage2-Fix2 first-page seq=1 drain and congestion max-rounds Tier 1 fallback")


def silent_failure_and_truncation_guards(binary):
    from library import png

    # 1) TryBuildQceTargetSignature must NOT forge signature & mark synced when chunks/ dir is unreadable
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-s2f3a-", dir="/tmp") as tmp:
        root = Path(tmp).resolve()
        home, data, _ = fixture(root)
        exports = home / "exports"
        bundle = exports / "bundle_unreadable_chunks"
        chunks = bundle / "chunks"
        chunks.mkdir(parents=True)
        manifest = bundle / "manifest.json"
        manifest.write_text(json.dumps({"chatInfo": {"type": "group", "peerUid": "910002", "name": "Unreadable"}, "chunks": []}), encoding="utf-8")
        old_t = time.time() - 10
        os.utime(manifest, (old_t, old_t))
        os.chmod(chunks, 0o000)
        try:
            env = {"KOKOMI_QCE_TEST_ROOT": str(root)}
            with qce_backend(binary, home, data, env) as url:
                assert request(url, "/api/qce/config", {"export_dir": str(exports), "auto_sync_qce": False})["ok"]
                res = request(url, "/api/sync_qce_now", {})
                assert res.get("files", -1) == 0, f"Unreadable chunks dir must not be marked synced: {res}"
                synced_p = data / "qce_synced_files.json"
                if synced_p.exists():
                    synced = json.loads(synced_p.read_text(encoding="utf-8-sig"))
                    assert str(bundle.resolve()) not in synced and str(bundle) not in synced, synced
                log_txt = (data / "运行日志.log").read_text(encoding="utf-8-sig")
                assert "分片目录签名失败" in log_txt or "chunks" in log_txt.lower(), log_txt
        finally:
            os.chmod(chunks, 0o755)

    # 2) SyncSingleQceFile must return false when image_sources.tsv write fails (SourcePendingRowCount() > 0)
    md5_tsv_fail = "55000000000000000000000000000001"
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-s2f3b-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, _ = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        tsv = data / "image_sources.tsv"
        tsv.write_text("#md5\tqq\tgroup\ttime\tkind\tactor\tmsg_id\n", encoding="utf-8")
        os.chmod(tsv, 0o444)
        t_msg = int(time.time()) - 600

        def poll_one_pic(task):
            if task["polls"] == 1:
                return {"success": True, "data": {"status": "running", "progress": 50}}
            exp = task["export"]
            out = Path(exp["options"]["outputDir"]) / f"tsv_fail_{task['id']}.json"
            out.write_text(json.dumps({
                "chatInfo": {"type": "group", "peerUid": "910002", "name": "TsvFail"},
                "messages": [{
                    "id": "m-tsv-1", "timestamp": t_msg,
                    "sender": {"uin": "910011", "nickname": "TsvUser"},
                    "content": {"elements": [{"type": "image", "data": {"md5": md5_tsv_fail, "filename": md5_tsv_fail + ".png"}}]},
                }],
            }), encoding="utf-8")
            return {"success": True, "data": {"status": "completed", "messageCount": 1, "filePath": str(out)}}

        mock.on_task_poll = poll_one_pic
        try:
            env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
            with qce_backend(binary, home, data, env) as url:
                assert request(url, "/api/qce/config", {
                    "export_dir": str(mock.exports), "groups": ["910002"], "new_group_days": 7, "auto_sync_qce": False,
                })["ok"]
                assert request(url, "/api/qce/update", {})["ok"]
                wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=25)
                job_fail = request(url, "/api/qce/status")["job"]
                assert job_fail["failed"] == 1 and job_fail["done"] == 0, job_fail
                state_path = data / "qce_export_state.json"
                if state_path.exists():
                    grp = json.loads(state_path.read_text(encoding="utf-8-sig"))["accounts"].get("910001", {}).get("groups", {}).get("910002", {})
                    assert grp.get("latest_done", 0) == 0 and grp.get("history_complete", False) is False, grp
        finally:
            os.chmod(tsv, 0o644)

    # 3) CommitRecleansePeerTransaction must return false when RebuildQqMapFromSourceArchiveLocked fails
    md5_rc_fail = "55000000000000000000000000000002"
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-s2f3c-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, _ = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        pic = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ/nt_qq_s2f3c/nt_data/Pic/2026-06/Ori"
        pic.mkdir(parents=True)
        png(pic / f"{md5_rc_fail}.png", {"Software": "NovelAI", "Description": "s2f3c"})
        qq_map = data / "qq_map.json"
        qq_map.write_text('{"dummy": "910099"}', encoding="utf-8")
        os.chmod(qq_map, 0o000)

        t_msg = int(time.time()) - 600
        def poll_rc(task):
            if task["polls"] == 1:
                return {"success": True, "data": {"status": "running", "progress": 50}}
            exp = task["export"]
            if exp["filter"]["endTime"] < t_msg - 86400:
                return {"success": True, "data": {"status": "failed", "error": "result=2004000"}}
            out = Path(exp["options"]["outputDir"]) / f"rc_fail_{task['id']}.json"
            out.write_text(json.dumps({
                "chatInfo": {"type": "group", "peerUid": "910002", "name": "RcFail"},
                "messages": [{
                    "id": "m-rc-1", "timestamp": t_msg,
                    "sender": {"uin": "910011", "nickname": "RcUser"},
                    "content": {"elements": [{"type": "image", "data": {"md5": md5_rc_fail, "filename": md5_rc_fail + ".png"}}]},
                }],
            }), encoding="utf-8")
            return {"success": True, "data": {"status": "completed", "messageCount": 1, "filePath": str(out)}}

        mock.on_task_poll = poll_rc
        try:
            env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
            with qce_backend(binary, home, data, env) as url:
                assert request(url, "/api/qce/config", {
                    "export_dir": str(mock.exports), "groups": ["910002"], "new_group_days": 7, "auto_sync_qce": False,
                })["ok"]
                assert request(url, "/api/qce/update", {"mode": "recleanse"})["ok"]
                wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=25)
                job_rc = request(url, "/api/qce/status")["job"]
                assert job_rc["failed"] == 1 and job_rc["done"] == 0, job_rc
                assert job_rc["results"][0]["status"] == "failed", job_rc
        finally:
            os.chmod(qq_map, 0o644)
    print("PASS Stage2-Fix3a unreadable bundle signature, blocked TSV checkpoint guard, and recleanse map failure propagation")


def concurrency_and_zombie_node_guards(binary):
    import concurrent.futures

    # 1) SaveTargetCheckpoint must NOT clobber concurrent ClaimUnclaimedAndMergeAliases updates to qce_export_state.json
    md5_conc = "66000000000000000000000000000001"
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-s2f4a-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, _ = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        now = int(time.time())
        state_path = data / "qce_export_state.json"
        state_path.write_text(json.dumps({
            "version": 2,
            "last_self_uin": "910001",
            "accounts": {"910001": {"groups": {}, "friends": {}}},
            "unclaimed": {"groups": {
                "910003": {
                    "name": "PendingClaim", "earliest_done": now - 10 * DAY, "latest_done": now - 5 * DAY,
                    "last_end": now - 5 * DAY, "history_complete": False, "history_complete_verified": False,
                    "last_error": "", "last_export": now - 5 * DAY, "messages": 3,
                }
            }, "friends": {}},
        }), encoding="utf-8-sig")

        mock.groups_by_uin = {"910001": [{"groupCode": "910002", "groupName": "MainGroup"}]}
        export_started = threading.Event()
        claim_done = threading.Event()

        def poll_with_concurrent_claim(task):
            if task["polls"] == 1:
                export_started.set()
                claim_done.wait(timeout=10)
                return {"success": True, "data": {"status": "running", "progress": 50}}
            exp = task["export"]
            out = Path(exp["options"]["outputDir"]) / f"conc_{task['id']}.json"
            out.write_text(json.dumps({
                "chatInfo": {"type": "group", "peerUid": "910002", "name": "MainGroup"},
                "messages": [{
                    "id": "m-conc-1", "timestamp": now - 300,
                    "sender": {"uin": "910011", "nickname": "ConcUser"},
                    "content": {"elements": [{"type": "image", "data": {"md5": md5_conc, "filename": md5_conc + ".png"}}]},
                }],
            }), encoding="utf-8")
            return {"success": True, "data": {"status": "completed", "messageCount": 1, "filePath": str(out)}}

        mock.on_task_poll = poll_with_concurrent_claim
        env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
        with qce_backend(binary, home, data, env) as url:
            assert request(url, "/api/qce/config", {
                "export_dir": str(mock.exports), "groups": ["910002"], "new_group_days": 7, "auto_sync_qce": False,
            })["ok"]
            assert request(url, "/api/qce/update", {})["ok"]
            assert export_started.wait(timeout=10)
            # While RunQceUpdate is running with its initial state snapshot, let /api/qce/groups claim 910003!
            mock.groups_by_uin["910001"] = [
                {"groupCode": "910002", "groupName": "MainGroup"},
                {"groupCode": "910003", "groupName": "PendingClaim"},
            ]
            grp_res = request(url, "/api/qce/groups")
            assert any(g["code"] == "910003" for g in grp_res["groups"]), grp_res
            claim_done.set()
            wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=25)
            final_state = json.loads(state_path.read_text(encoding="utf-8-sig"))
            acct_groups = final_state["accounts"]["910001"]["groups"]
            assert "910002" in acct_groups and "910003" in acct_groups, final_state
            assert "910003" not in final_state.get("unclaimed", {}).get("groups", {}), final_state

            # Concurrent config/status reads/writes must not throw collection/race errors
            def stress_cfg(i):
                r = request(url, "/api/qce/config", {"new_group_days": 7 + (i % 5), "groups": ["910002"]})
                assert r.get("ok"), r
                s = request(url, "/api/qce/status")
                assert "job" in s, s
            with concurrent.futures.ThreadPoolExecutor(max_workers=4) as pool:
                list(pool.map(stress_cfg, range(12)))

    # 2) IsQceNodeProcess rejects pre-runtime zombie node when active runtime/launcher exists in info.Dir,
    #    and refuses to trust/kill a pre-runtime zombie bridge/node while still cleaning active descendants & standalone node
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-s2f4b-", dir="/tmp") as tmp, socket.socket() as reserved:
        root = Path(tmp).resolve()
        reserved.bind(("127.0.0.1", 0))
        home, data, install = fixture(root)
        process_bytes = build_fixture_process(root)
        hosted = install / "QQNapCatRuntime.app/Contents/MacOS/QQ"
        hosted.parent.mkdir(parents=True)
        hosted.write_bytes(process_bytes)
        hosted.chmod(0o700)
        qce_node = install / "bin/node"
        qce_node.parent.mkdir(parents=True)
        qce_node.write_bytes(process_bytes)
        qce_node.chmod(0o700)

        # Start zombie node BEFORE active launcher/runtime starts!
        zombie_node = subprocess.Popen([str(qce_node), f"{install}/plugins/qce/zombie.js", f"--data-dir={data}"])
        time.sleep(0.05)
        launcher = install / "launcher-user.sh"
        launcher.write_text(
            '#!/bin/sh\n'
            '"$PWD/bin/node" "$PWD/server.js" &\n'
            'echo "$!" > node.pid\n'
            'exec "$PWD/QQNapCatRuntime.app/Contents/MacOS/QQ" "--data-dir=$KOKOMI_TEST_DATA_DIR"\n'
        )
        launcher.chmod(0o700)
        try:
            env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(reserved.getsockname()[1]),
                   "KOKOMI_TEST_DATA_DIR": str(data)}
            with qce_backend(binary, home, data, env) as url:
                assert request(url, "/api/qce/config", {"auto_control": True})["ok"]
                (root / "processes").write_text("")
                assert request(url, "/api/qce/start", {"close_qq": True}).get("started")
                wait_for(lambda: (install / "node.pid").exists())
                child_node_pid = int((install / "node.pid").read_text().strip())
                (root / "processes").write_text(f"{zombie_node.pid}\n")
                st_active = request(url, "/api/qce/status")
                assert st_active["injected_qq"] == 2, st_active
                stop_res = request(url, "/api/qce/stop", {"reopen_qq": False}, timeout=12)
                assert stop_res.get("ok"), stop_res
                assert subprocess.run(["kill", "-0", str(child_node_pid)], capture_output=True).returncode != 0
                assert zombie_node.poll() is None, "Pre-runtime zombie node must NOT be misclassified/killed as active runtime node!"
        finally:
            terminate_fixture(zombie_node, qce_node, data)
            zombie_node.wait(timeout=3)
    print("PASS Stage2-Fix4 state merge on SaveTargetCheckpoint, config concurrency, and zombie pre-runtime node rejection")


def account_cold_start_and_legacy_v1_filtering(binary):
    # 1) Offline cold-start when LastSelfUin has 0 groups must still launch QCE and resolve activeSelfUin's groups
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-s2f5a-", dir="/tmp") as tmp, mock_service(deferred=True) as mock:
        root = Path(tmp).resolve()
        home, data, install = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        executable = build_fixture_process(root)
        hosted = install / "QQNapCatRuntime.app/Contents/MacOS/QQ"
        hosted.parent.mkdir(parents=True)
        hosted.write_bytes(executable)
        hosted.chmod(0o700)
        launcher = install / "launcher-user.sh"
        launcher.write_text('#!/bin/sh\nexec "$PWD/QQNapCatRuntime.app/Contents/MacOS/QQ" "--data-dir=$KOKOMI_TEST_DATA_DIR"\n')
        launcher.chmod(0o700)
        mock.groups_by_uin = {
            "910001": [{"groupCode": "910081", "groupName": "A Only"}],
            "910002": [{"groupCode": "910082", "groupName": "B Only"}],
            "910003": [{"groupCode": "910083", "groupName": "C Only"}],
        }
        (data / "tiefsee_filter_config.json").write_text(json.dumps({
            "auto_check_update": False, "auto_sync_qce": False, "qce_dir": str(install),
            "qce_export_dir": str(mock.exports), "qce_auto_control": True,
            "qce_accounts": {
                "910001": {"groups": [], "groups_set": True, "new_group_days": 7},
                "910002": {"groups": ["910082"], "groups_set": True, "new_group_days": 7},
                "910003": {"groups": [], "groups_set": True, "new_group_days": 7},
            },
        }), encoding="utf-8")
        (data / "qce_export_state.json").write_text(json.dumps({
            "version": 2, "last_self_uin": "910001",
            "accounts": {"910001": {"groups": {}, "friends": {}}, "910002": {"groups": {}, "friends": {}}},
            "unclaimed": {"groups": {}, "friends": {}},
        }), encoding="utf-8")
        env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port),
               "KOKOMI_TEST_DATA_DIR": str(data)}
        with qce_backend(binary, home, data, env) as url:
            try:
                # Account A (LastSelfUin) has 0 groups, but Account B logs in -> must succeed!
                mock.self_uin = "910002"
                start_res = request(url, "/api/qce/update", {})
                assert start_res.get("ok") and start_res.get("starting") is True, start_res
                mock.activate()
                wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=20)
                job_b = request(url, "/api/qce/status")["job"]
                assert job_b["done"] == 1 and job_b["failed"] == 0, job_b
                peers = [t["export"]["peer"]["peerUid"] for t in mock.tasks.values()]
                assert peers == ["910082"], peers
            finally:
                request(url, "/api/qce/stop", {"reopen_qq": False}, timeout=12)

            # Now QCE logged out/offline again and Account C (910003) logs in with 0 configured groups -> clean error inside RunQceUpdate
            mock.online = False
            mock.self_uin = "910003"
            start_c = request(url, "/api/qce/update", {})
            assert start_c.get("ok") and start_c.get("starting") is True, start_c
            mock.online = True
            wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=20)
            job_c = request(url, "/api/qce/status")["job"]
            assert job_c["phase"] == "error" and "还没有要导出的群" in job_c["message"], job_c

    # 2) Un-migrated v1 top-level qce_export_groups must be filtered against liveGroupCodes so Account A's exclusive group
    #    is NOT handed to Account B when qce_accounts is empty
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-s2f5b-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, install = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        mock.self_uin = "910002"
        mock.groups_by_uin = {
            "910002": [
                {"groupCode": "910002", "groupName": "Shared Group"},
                {"groupCode": "910082", "groupName": "Account B Group"},
            ],
        }
        (data / "tiefsee_filter_config.json").write_text(json.dumps({
            "auto_check_update": False, "auto_sync_qce": False, "qce_dir": str(install),
            "qce_export_dir": str(mock.exports), "qce_groups_set": True,
            "qce_export_groups": ["910002", "910081"], "qce_new_group_days": 7,
        }), encoding="utf-8")
        env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
        with qce_backend(binary, home, data, env) as url:
            grp_res = request(url, "/api/qce/groups")
            checked = {g["code"] for g in grp_res["groups"] if g["checked"]}
            assert checked == {"910002"}, f"Account B must NOT inherit Account A exclusive v1 group 910081: {grp_res['groups']}"

            assert request(url, "/api/qce/update", {})["ok"]
            wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=20)
            job_v1 = request(url, "/api/qce/status")["job"]
            assert job_v1["done"] == 1 and job_v1["failed"] == 0, job_v1
            peers = [t["export"]["peer"]["peerUid"] for t in mock.tasks.values()]
            assert peers == ["910002"], peers
    print("PASS Stage2-Fix5 offline cold-start 0-group deferral and v1 legacy group liveGroupCodes filtering")


def make_raw_pic_msg(msg_id, seq, msg_time, sender_uin, md5_hex, nick="SyntheticSender"):
    return {
        "msgId": str(msg_id),
        "msgSeq": str(seq),
        "msgTime": str(msg_time),
        "senderUin": str(sender_uin),
        "sendNickName": nick,
        "elements": [{"picElement": {"md5HexStr": md5_hex, "fileName": md5_hex + ".png", "fileSize": "1234"}}],
        "records": [],
    }


def tier2_group_seq_congestion_gap_and_watermark(binary):
    from library import png
    from images import scan

    def md5_n(prefix, n):
        return f"{prefix:04x}{n:028x}"

    congested_md5s = [md5_n(0x2201, i) for i in range(60)]
    recent_md5s = [md5_n(0x2202, i) for i in range(5)]
    older_md5s = [md5_n(0x2203, i) for i in range(25)]
    post_gap_md5s = [md5_n(0x2204, i) for i in range(6)]
    deep_md5 = md5_n(0x2205, 1)
    incr_md5s = [md5_n(0x2206, i) for i in range(2)]
    all_md5s = congested_md5s + recent_md5s + older_md5s + post_gap_md5s + [deep_md5] + incr_md5s

    with tempfile.TemporaryDirectory(prefix="kokomi-qce-t8s2g-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, install = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        pic = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ/nt_qq_t8s2g/nt_data/Pic/2026-06/Ori"
        pic.mkdir(parents=True)
        for m in all_md5s:
            png(pic / f"{m}.png", {"Software": "NovelAI", "Description": f"t8s2g-{m}"})

        now = int(time.time())
        t0 = now - 40 * DAY
        # Build chronological list [oldest .. newest]:
        # [0]: deep seq=180 (after text-only window seq=189..181)
        # [1..9]: text-only seq=181..189
        # [10..15]: post_gap seq=195..200
        # [16..40]: older seq=475..499 (25 msgs > page_size=20 so getMsgsBySeqAndCount hits seq 474!)
        # [41..100]: 60 congested messages all sharing seq=500!
        # [101..105]: recent seq=501..505
        timeline = []
        timeline.append(make_raw_pic_msg("g-deep-180", 180, t0 - 5000, "910018", deep_md5, "DeepUser"))
        for k in range(9):
            timeline.append({
                "msgId": f"g-txt-{181+k}", "msgSeq": str(181 + k), "msgTime": str(t0 - 4000 + k * 10),
                "senderUin": "910019", "sendNickName": "TextOnly",
                "elements": [{"textElement": {"content": "no image"}}], "records": [],
            })
        for idx, m in enumerate(post_gap_md5s):
            timeline.append(make_raw_pic_msg(f"g-postgap-{idx}", 195 + idx, t0 - 2000 + idx * 10, "910014", m, "GapUser"))
        for idx, m in enumerate(older_md5s):
            timeline.append(make_raw_pic_msg(f"g-older-{idx}", 475 + idx, t0 + idx * 10, "910012", m, "OlderUser"))
        for idx, m in enumerate(congested_md5s):
            timeline.append(make_raw_pic_msg(f"g-cong-{idx:02d}", 500, t0 + 1000 + idx, "910011", m, "CongestUser"))
        for idx, m in enumerate(recent_md5s):
            timeline.append(make_raw_pic_msg(f"g-recent-{idx}", 501 + idx, t0 + 2000 + idx * 10, "910010", m, "RecentUser"))

        rate_limit_hits = 0
        seq_calls = []

        def on_rpc(method, params, _calls):
            nonlocal rate_limit_hits
            if method.endswith("getAioFirstViewLatestMsgs"):
                count = int(params[1])
                return {"result": 0, "msgList": timeline[-count:]}
            if method.endswith("getMsgsBySeqAndCount"):
                anchor_seq = int(params[1])
                count = int(params[2])
                seq_calls.append(anchor_seq)
                if anchor_seq == 474 and rate_limit_hits < 2:
                    rate_limit_hits += 1
                    return {"result": 2004007, "errMsg": "reach max retry time limit"}
                # Simulate intermediate empty seq gap at seq 474..201 where getMsgsBySeqAndCount returns []
                if 201 <= anchor_seq <= 474:
                    return {"result": 0, "msgList": []}
                if anchor_seq >= 475:
                    matched = [m for m in timeline if 475 <= int(m["msgSeq"]) <= anchor_seq]
                else:
                    matched = [m for m in timeline if int(m["msgSeq"]) <= anchor_seq]
                return {"result": 0, "msgList": matched[-count:]}
            if method.endswith("getMsgsIncludeSelf") or method.endswith("getMsgHistory"):
                anchor_id = str(params[1])
                count = int(params[2])
                idx_map = {m["msgId"]: i for i, m in enumerate(timeline)}
                if anchor_id not in idx_map:
                    return {"result": 0, "msgList": []}
                end_idx = idx_map[anchor_id] + 1
                start_idx = max(0, end_idx - count)
                return {"result": 0, "msgList": timeline[start_idx:end_idx]}
            return {"result": 0, "msgList": []}

        with mock_bridge(install) as bridge:
            bridge.on_rpc = on_rpc
            (root / "processes").write_text(f"{bridge.bridge_pid}\n")
            env = {
                "KOKOMI_QCE_TEST_ROOT": str(root),
                "KOKOMI_QCE_TEST_PORT": str(mock.server_port),
                "KOKOMI_QCE_BRIDGE_PAGE_SIZE": "20",
            }
            with qce_backend(binary, home, data, env) as url:
                recs = scan(url, pic.parents[2], ai_only=False, dedupe=False)
                assert request(url, "/api/qce/config", {
                    "export_dir": str(mock.exports), "groups": ["910002"], "new_group_days": 0, "auto_sync_qce": False,
                })["ok"]
                assert request(url, "/api/qce/update", {})["ok"]
                wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=30)
                job1 = request(url, "/api/qce/status")["job"]
                assert job1["done"] == 1 and job1["failed"] == 0, job1
                assert rate_limit_hits == 2, f"Expected 2 in-place 2004007 retries, got {rate_limit_hits}"
                assert len(mock.tasks) == 0, f"Must not degrade to Tier 1 HTTP: {mock.tasks}"
                assert list(mock.exports.rglob("*.json*")) == [], "Tier 2 must write ZERO JSON export files"

                # Verify ALL 60 congested seq=500 images + recent + older + post-gap + deep image are attributed cleanly!
                for m in congested_md5s:
                    src = request(url, f"/api/image_sources?id={recs[m + '.png']['id']}")
                    assert src.get("found") and src["primary"]["qq"] == "910011", (m, src)
                for m in post_gap_md5s:
                    src = request(url, f"/api/image_sources?id={recs[m + '.png']['id']}")
                    assert src.get("found") and src["primary"]["qq"] == "910014", (m, src)
                src_deep = request(url, f"/api/image_sources?id={recs[deep_md5 + '.png']['id']}")
                assert src_deep.get("found") and src_deep["primary"]["qq"] == "910018", src_deep

                ckpt = json.loads((data / "qce_export_state.json").read_text(encoding="utf-8-sig"))["accounts"]["910001"]["groups"]["910002"]
                assert ckpt["history_complete"] is True and ckpt.get("history_complete_verified") is True, ckpt
                assert ckpt.get("latest_seq") == 505, ckpt

                # Verify ZERO resources.jsonl / resources/ side effects
                jsonl_p = home / ".qq-chat-exporter/resources.jsonl"
                res_p = home / ".qq-chat-exporter/resources"
                assert not jsonl_p.exists() or jsonl_p.stat().st_size == 0
                assert not res_p.exists() or sum(f.stat().st_size for f in res_p.rglob("*") if f.is_file()) == 0

                # Incremental watermark test: add 2 new messages (seq=506, 507 at now) and run incremental!
                # Must stop cleanly near watermark without re-pulling seq <= 480!
                t_now = int(time.time())
                timeline.append(make_raw_pic_msg("g-incr-0", 506, t_now - 10, "910015", incr_md5s[0], "IncrUser"))
                timeline.append(make_raw_pic_msg("g-incr-1", 507, t_now, "910015", incr_md5s[1], "IncrUser"))
                seq_calls.clear()
                calls_before = len(bridge.rpc_calls)
                assert request(url, "/api/qce/update", {"mode": "incremental"})["ok"]
                wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=20)
                assert all(s >= 485 for s in seq_calls), f"Incremental pulled too deep past watermark: {seq_calls}"
                assert len(bridge.rpc_calls) - calls_before <= 6, bridge.rpc_calls[calls_before:]
                for m in incr_md5s:
                    src = request(url, f"/api/image_sources?id={recs[m + '.png']['id']}")
                    assert src.get("found") and src["primary"]["qq"] == "910015", (m, src)
    print("PASS Ticket 08 Slice 2 group msgSeq cursor, 60-msg congestion, 2004007 retry, empty gap, watermark stop, and zero JSON/resources")


def tier2_friend_dm_opaque_msgid_and_elements(binary):
    from library import png
    from images import scan

    md5_dm_pic = [f"3300000000000000000000000000000{i}" for i in range(6)]
    md5_dm_file = "33000000000000000000000000000010"
    md5_dm_zip = "33000000000000000000000000000011"
    md5_dm_quote = "33000000000000000000000000000012"
    md5_dm_quote_nosender = "33000000000000000000000000000013"
    md5_dm_fwd = "33000000000000000000000000000014"
    md5_dm_fwd_nested = "33000000000000000000000000000015"
    all_md5s = md5_dm_pic + [md5_dm_file, md5_dm_zip, md5_dm_quote, md5_dm_quote_nosender, md5_dm_fwd, md5_dm_fwd_nested]

    with tempfile.TemporaryDirectory(prefix="kokomi-qce-t8s2d-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, install = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        pic = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ/nt_qq_t8s2d/nt_data/Pic/2026-06/Ori"
        file_ori = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ/nt_qq_t8s2d/nt_data/File/Ori"
        pic.mkdir(parents=True)
        file_ori.mkdir(parents=True)
        for m in all_md5s:
            png(pic / f"{m}.png", {"Software": "NovelAI", "Description": f"t8s2d-{m}"})
        file_img = file_ori / "dm_doc.png"
        png(file_img, {"Software": "NovelAI", "Description": "t8s2d-file"})
        import hashlib
        real_file_md5 = hashlib.md5(file_img.read_bytes()).hexdigest().lower()

        same_sec = int(time.time()) - 3600
        # 8 opaque non-numeric msgIds all sharing same_sec and msgSeq="0"!
        dm_timeline = [
            make_raw_pic_msg("op-zebra", 0, same_sec, "910020", md5_dm_pic[0], "Friend20"),
            make_raw_pic_msg("op-apple", 0, same_sec, "910001", md5_dm_pic[1], "Self01"),
            {
                "msgId": "op-mango", "msgSeq": "0", "msgTime": str(same_sec),
                "senderUin": "910020", "sendNickName": "Friend20",
                "elements": [
                    {"fileElement": {"fileMd5": real_file_md5, "fileName": "dm_doc.png", "fileSize": str(file_img.stat().st_size)}},
                    {"fileElement": {"fileMd5": md5_dm_zip, "fileName": "not_image.zip", "fileSize": "999"}},
                ],
                "records": [],
            },
            {
                "msgId": "op-quartz", "msgSeq": "0", "msgTime": str(same_sec),
                "senderUin": "910020", "sendNickName": "Friend20",
                "elements": [
                    {"replyElement": {"replayMsgId": "q-orig-2", "sourceMsgIdInRecords": "q-rec-2"}},
                    {"replyElement": {"replayMsgId": "q-orig-bad", "sourceMsgIdInRecords": "q-rec-bad"}},
                ],
                "records": [
                    {"msgId": "q-rec-bad", "senderUin": "0", "msgTime": "0", "elements": [{"picElement": {"md5HexStr": md5_dm_quote_nosender, "fileName": md5_dm_quote_nosender + ".png"}}]},
                    {"msgId": "q-rec-2", "senderUin": "910001", "sendNickName": "Self01", "msgTime": "0", "elements": [{"picElement": {"md5HexStr": md5_dm_quote, "fileName": md5_dm_quote + ".png"}}]},
                ],
            },
            make_raw_pic_msg("op-berry", 0, same_sec, "910020", md5_dm_pic[2], "Friend20"),
            {
                "msgId": "op-fwd-ok", "msgSeq": "0", "msgTime": str(same_sec),
                "senderUin": "910020", "sendNickName": "Friend20",
                "elements": [
                    {"multiForwardMsgElement": {"resId": "res-ok", "fileName": "fwd.xml"}},
                    {"multiForwardMsgElement": {"resId": "res-broken", "fileName": "broken.xml"}},
                ],
                "records": [],
            },
            make_raw_pic_msg("op-delta", 0, same_sec, "910001", md5_dm_pic[3], "Self01"),
            make_raw_pic_msg("op-alpha", 0, same_sec, "910020", md5_dm_pic[4], "Friend20"),
            make_raw_pic_msg("op-omega", 0, same_sec, "910020", md5_dm_pic[5], "Friend20"),
        ]

        def on_rpc(method, params, _calls):
            if method.endswith("getAioFirstViewLatestMsgs"):
                count = int(params[1])
                return {"result": 0, "msgList": dm_timeline[-count:]}
            if method.endswith("getMsgsIncludeSelf") or method.endswith("getMsgHistory"):
                anchor_id = str(params[1])
                count = int(params[2])
                idx_map = {m["msgId"]: i for i, m in enumerate(dm_timeline)}
                if anchor_id not in idx_map:
                    return {"result": 0, "msgList": []}
                # Inclusive anchor returned at end of slice!
                end_idx = idx_map[anchor_id] + 1
                start_idx = max(0, end_idx - count)
                return {"result": 0, "msgList": dm_timeline[start_idx:end_idx]}
            if method.endswith("getMultiMsg"):
                root_id, parent_id = str(params[1]), str(params[2])
                if parent_id == "op-fwd-ok":
                    # One level returns md5_dm_fwd + a nested forward whose parentMsgId="fwd-inner-1", AND an empty forward call
                    if len([c for c in _calls if c.get("method", "").endswith("getMultiMsg") and c.get("params", [None, None, None])[2] == "op-fwd-ok"]) >= 2:
                        return {"result": 0, "msgList": []}
                    return {"result": 0, "msgList": [
                        make_raw_pic_msg("fwd-inner-pic", 0, same_sec - 100, "910031", md5_dm_fwd, "Author31"),
                        {
                            "msgId": "fwd-inner-1", "msgSeq": "0", "msgTime": str(same_sec - 50),
                            "senderUin": "910032", "sendNickName": "InnerForwarder32",
                            "elements": [{"multiForwardMsgElement": {"resId": "res-lvl2", "fileName": "lvl2.xml"}}],
                            "records": [],
                        },
                    ]}
                if root_id == "op-fwd-ok" and parent_id == "fwd-inner-1":
                    return {"result": 0, "msgList": [
                        make_raw_pic_msg("fwd-lvl2-pic", 0, same_sec - 200, "910033", md5_dm_fwd_nested, "Author33"),
                    ]}
                return {"result": 0, "msgList": []}
            return {"result": 0, "msgList": []}

        with mock_bridge(install) as bridge:
            bridge.on_rpc = on_rpc
            (root / "processes").write_text(f"{bridge.bridge_pid}\n")
            env = {
                "KOKOMI_QCE_TEST_ROOT": str(root),
                "KOKOMI_QCE_TEST_PORT": str(mock.server_port),
                "KOKOMI_QCE_BRIDGE_PAGE_SIZE": "5",
            }
            with qce_backend(binary, home, data, env) as url:
                recs = scan(url, pic.parents[2], ai_only=False, dedupe=False)
                assert request(url, "/api/qce/config", {
                    "export_dir": str(mock.exports), "groups": [],
                    "qce_include_friends": True, "friends": ["910020"], "new_group_days": 0, "auto_sync_qce": False,
                })["ok"]
                assert request(url, "/api/qce/update", {})["ok"]
                wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=25)
                job_dm = request(url, "/api/qce/status")["job"]
                assert job_dm["done"] == 1 and job_dm["failed"] == 0, job_dm
                assert len(mock.tasks) == 0, mock.tasks
                assert list(mock.exports.rglob("*.json*")) == []

                # All 6 same-second picElements across opaque msgId pages
                for i, m in enumerate(md5_dm_pic):
                    src = request(url, f"/api/image_sources?id={recs[m + '.png']['id']}")
                    assert src.get("found"), (i, m, src)
                # File element matched by content_md5
                by_path = {it["path"]: it for it in request(url, "/api/query", {"source": "all"})["items"]}
                src_f = request(url, f"/api/image_sources?id={by_path[str(file_img)]['id']}")
                assert src_f.get("found") and src_f["primary"]["qq"] == "910020", src_f
                # Non-image zip unattributed
                assert not request(url, f"/api/image_sources?id={recs[md5_dm_zip + '.png']['id']}").get("found")
                # Quoted image with missing origTime -> 'q', origTime=0 -> primary.time == "", time_source != "chat"
                src_q = request(url, f"/api/image_sources?id={recs[md5_dm_quote + '.png']['id']}")
                assert src_q.get("found") and src_q["primary"]["kind"] == "q" and src_q["primary"]["qq"] == "910001" and src_q["primary"]["time"] == "", src_q
                q_quote_item = by_path[str(pic / f"{md5_dm_quote}.png")]
                assert q_quote_item["time_source"] != "chat" and q_quote_item["date"] == "2026-06-30 23:59", q_quote_item
                # Missing quoted senderUin -> unattributed
                assert not request(url, f"/api/image_sources?id={recs[md5_dm_quote_nosender + '.png']['id']}").get("found")
                # Forwarded & nested forwarded images -> 'f' with outerMostForwarder = 910020!
                src_fwd = request(url, f"/api/image_sources?id={recs[md5_dm_fwd + '.png']['id']}")
                assert src_fwd.get("found") and src_fwd["forwards"][0]["author_qq"] == "910031" and src_fwd["forwards"][0]["by_qq"] == "910020", src_fwd
                src_nested = request(url, f"/api/image_sources?id={recs[md5_dm_fwd_nested + '.png']['id']}")
                assert src_nested.get("found") and src_nested["forwards"][0]["author_qq"] == "910033" and src_nested["forwards"][0]["by_qq"] == "910020", src_nested

                ckpt = json.loads((data / "qce_export_state.json").read_text(encoding="utf-8-sig"))["accounts"]["910001"]["friends"]["910020"]
                assert ckpt["history_complete"] is True and ckpt.get("history_complete_verified") is True, ckpt
    print("PASS Ticket 08 Slice 2 friend DM opaque msgId, same-second pagination, reply/file/getMultiMsg forward, and zero JSON/resources")


def scoped_transactional_recleanse_and_idempotency(binary):
    import sqlite3
    from library import png
    from images import scan

    m1 = "44000000000000000000000000000001"
    m2 = "44000000000000000000000000000002"
    m_orphan = "44000000000000000000000000000003"
    m_b = "44000000000000000000000000000004"
    m_gb = "44000000000000000000000000000005"

    with tempfile.TemporaryDirectory(prefix="kokomi-qce-t8s3-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, install = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        pic = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ/nt_qq_t8s3/nt_data/Pic/2026-06/Ori"
        pic.mkdir(parents=True)
        for m in (m1, m2, m_orphan, m_b, m_gb):
            png(pic / f"{m}.png", {"Software": "NovelAI", "Description": f"t8s3-{m}"})

        # Pre-seed dirty legacy image_sources.tsv and dirty qq_map.json
        tsv_path = data / "image_sources.tsv"
        dirty_tsv = "\n".join([
            "#md5\tqq\tgroup\ttime\tkind(d=直接发送,q=被引用,f=合并转发)\tactor(引用者/转发者)\tmsg_id\tfile_size\tfile_ext\tself_uin\telem_path",
            f"{m1}\t910099\t910002\t0\td\t0\tmsg-100",
            f"{m1}\t910010\t910002\t0\tq\t910099\tmsg-100",
            f"{m2}\t910088\t910002\t0\td\t0\tmsg-101",
            f"{m_orphan}\t910077\t910002\t1700000050\td\t0\t0",
            f"{m_b}\t910066\t910002\t1700000060\td\t0\tmsg-b1\t0\t\t910002\te0",
            f"{m_gb}\t910044\t910003\t1700000070\td\t0\tmsg-gb1\t0\t\t910001\te0",
        ]) + "\n"
        tsv_path.write_text(dirty_tsv, encoding="utf-8")

        qq_map_path = data / "qq_map.json"
        dirty_map = {
            m1: "910099",
            m1 + ".png": "910099",
            m2: "910088",
            m_orphan: "910077",
            m_b: "910066",
            m_gb: "910044",
            "manual_custom_file.png": "910055",
        }
        qq_map_path.write_bytes(b"\xef\xbb\xbf" + json.dumps(dirty_map, ensure_ascii=False).encode("utf-8"))

        # Canonical messages for Group A (910002)
        canonical_msgs = [
            {
                "msgId": "msg-100", "msgSeq": "100", "msgTime": "1700000150",
                "senderUin": "910099", "sendNickName": "ReplierB",
                "elements": [{"replyElement": {"replayMsgId": "orig-100", "sourceMsgIdInRecords": "rec-100", "replayMsgRootSeq": "90"}}],
                "records": [
                    {"msgId": "rec-100", "senderUin": "910010", "sendNickName": "TrueAuthorA", "msgTime": "1700000100",
                     "elements": [{"picElement": {"md5HexStr": m1, "fileName": m1 + ".png"}}]},
                ],
            },
            {
                "msgId": "msg-101", "msgSeq": "101", "msgTime": "1700000250",
                "senderUin": "910088", "sendNickName": "ReplierC",
                "elements": [{"replyElement": {"replayMsgId": "orig-101", "sourceMsgIdInRecords": "rec-101", "replayMsgRootSeq": "95"}}],
                "records": [
                    {"msgId": "rec-101", "senderUin": "910010", "sendNickName": "TrueAuthorA", "msgTime": "1700000200",
                     "elements": [{"picElement": {"md5HexStr": m2, "fileName": m2 + ".png"}}]},
                ],
            },
        ]

        fail_pull = True

        def on_rpc(method, params, _calls):
            if method.endswith("getAioFirstViewLatestMsgs"):
                return {"result": 0, "msgList": canonical_msgs}
            if method.endswith("getMsgsBySeqAndCount"):
                if fail_pull:
                    return (500, {"ok": False, "error": "simulated recleanse drop"})
                return {"result": 0, "msgList": []}
            return {"result": 0, "msgList": []}

        # Also fail Tier 1 fallback when fail_pull=True so the whole peer pull fails -> transactional rollback!
        mock.on_task_poll = lambda _task: (
            {"success": True, "data": {"status": "failed", "error": "simulated fallback abort"}} if fail_pull else None
        )

        with mock_bridge(install) as bridge:
            bridge.on_rpc = on_rpc
            (root / "processes").write_text(f"{bridge.bridge_pid}\n")
            env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
            with qce_backend(binary, home, data, env) as url:
                recs = scan(url, pic.parents[2], ai_only=False, dedupe=False)
                assert request(url, "/api/qce/config", {
                    "export_dir": str(mock.exports), "groups": ["910002"], "new_group_days": 30, "auto_sync_qce": False,
                })["ok"]

                # Pre-check dirty state
                assert request(url, f"/api/image_sources?id={recs[m1 + '.png']['id']}")["primary"]["qq"] == "910099"
                assert request(url, f"/api/image_sources?id={recs[m2 + '.png']['id']}")["primary"]["qq"] == "910088"

                # 1) Failed recleanse MUST leave dirty TSV & qq_map 100% untouched!
                tsv_before_fail = tsv_path.read_bytes()
                map_before_fail = qq_map_path.read_bytes()
                assert request(url, "/api/qce/update", {"mode": "recleanse", "groups": ["910002"]})["ok"]
                wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=25)
                job_fail = request(url, "/api/qce/status")["job"]
                assert job_fail["failed"] == 1 and job_fail["done"] == 0, job_fail
                assert tsv_path.read_bytes() == tsv_before_fail, "Failed recleanse must NOT mutate image_sources.tsv!"
                assert qq_map_path.read_bytes() == map_before_fail, "Failed recleanse must NOT mutate qq_map.json!"

                # 1b) Cancelled recleanse mid-fallback MUST ALSO leave dirty TSV & qq_map 100% untouched!
                mock.hold = True
                assert request(url, "/api/qce/update", {"mode": "recleanse", "groups": ["910002"]})["ok"]
                wait_for(lambda: any(t["polls"] >= 1 for t in mock.tasks.values()), seconds=15)
                assert request(url, "/api/qce/cancel", {})["ok"]
                wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=15)
                job_cancel = request(url, "/api/qce/status")["job"]
                assert job_cancel["phase"] == "cancelled", job_cancel
                assert tsv_path.read_bytes() == tsv_before_fail, "Cancelled recleanse must NOT mutate image_sources.tsv!"
                assert qq_map_path.read_bytes() == map_before_fail, "Cancelled recleanse must NOT mutate qq_map.json!"
                mock.hold = False

                # 2) Successful recleanse for Group A (910002)
                fail_pull = False
                assert request(url, "/api/qce/update", {"mode": "recleanse", "groups": ["910002"]})["ok"]
                wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=25)
                job1 = request(url, "/api/qce/status")["job"]
                assert job1["done"] == 1 and job1["failed"] == 0, job1
                assert job1.get("unmapped_legacy_rows", 0) == 1, job1
                assert job1["results"][0].get("unmapped_legacy_rows") == 1, job1["results"][0]
                assert job1["results"][0].get("replaced_rows") == 3, job1["results"][0]
                assert job1["results"][0].get("canonical_rows") == 2, job1["results"][0]

                # Live API & loaded query must immediately reflect cleansed primary sender & display_time!
                s1 = request(url, f"/api/image_sources?id={recs[m1 + '.png']['id']}")
                s2 = request(url, f"/api/image_sources?id={recs[m2 + '.png']['id']}")
                assert s1["primary"]["qq"] == "910010" and s1["primary"]["kind"] == "q" and s1["primary"]["time"], s1
                assert s2["primary"]["qq"] == "910010" and s2["primary"]["kind"] == "q" and s2["primary"]["time"], s2
                assert request(url, f"/api/image_sources?id={recs[m_orphan + '.png']['id']}")["primary"]["qq"] == "910077"
                assert request(url, f"/api/image_sources?id={recs[m_b + '.png']['id']}")["primary"]["qq"] == "910066"
                assert request(url, f"/api/image_sources?id={recs[m_gb + '.png']['id']}")["primary"]["qq"] == "910044"

                q_items = {it["name"]: it for it in request(url, "/api/query", {"source": "all"})["items"]}
                assert q_items[m1 + ".png"]["sender_qq"] == "910010", q_items[m1 + ".png"]
                assert q_items[m2 + ".png"]["sender_qq"] == "910010", q_items[m2 + ".png"]
                assert int(q_items[m1 + ".png"]["display_time"]) != 0

                # Verify qq_map.json rebuilt cleanly without dirty 910099/910088 while preserving manual & untouched entries
                rebuilt_map = json.loads(qq_map_path.read_text(encoding="utf-8-sig"))
                assert rebuilt_map.get(m1) == "910010", rebuilt_map
                assert (m1 + ".png") not in rebuilt_map, rebuilt_map
                assert rebuilt_map.get(m2) == "910010", rebuilt_map
                assert "910088" not in rebuilt_map.values(), rebuilt_map
                assert rebuilt_map.get(m_orphan) == "910077", rebuilt_map
                assert rebuilt_map.get(m_b) == "910066", rebuilt_map
                assert rebuilt_map.get(m_gb) == "910044", rebuilt_map
                assert rebuilt_map.get("manual_custom_file.png") == "910055", rebuilt_map

                # Verify SQLite source_sighting updated cleanly
                sqlite_path = data / "tiefsee_filter_cache.sqlite"
                with sqlite3.connect(f"file:{sqlite_path}?mode=ro", uri=True) as conn:
                    rows_m1 = conn.execute("SELECT qq, kind, time, self_uin, msg_id FROM source_sighting WHERE md5 = ?", (m1,)).fetchall()
                    assert rows_m1 == [(910010, "q", 1700000100, 910001, "msg-100")], rows_m1
                    rows_m2 = conn.execute("SELECT qq, kind, time, self_uin, msg_id FROM source_sighting WHERE md5 = ?", (m2,)).fetchall()
                    assert rows_m2 == [(910010, "q", 1700000200, 910001, "msg-101")], rows_m2
                    rows_b = conn.execute("SELECT qq, self_uin, msg_id FROM source_sighting WHERE md5 = ?", (m_b,)).fetchall()
                    assert rows_b == [(910066, 910002, "msg-b1")], rows_b

                # 3) Second run idempotency: TSV bytes, qq_map bytes, and results MUST be 100% identical!
                tsv_run1 = tsv_path.read_bytes()
                map_run1 = qq_map_path.read_bytes()
                assert request(url, "/api/qce/update", {"mode": "recleanse", "groups": ["910002"]})["ok"]
                wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=25)
                job2 = request(url, "/api/qce/status")["job"]
                assert job2["done"] == 1 and job2["failed"] == 0, job2
                assert job2.get("unmapped_legacy_rows") == 1, job2
                assert job2["results"][0].get("canonical_rows") == 2, job2["results"][0]
                assert tsv_path.read_bytes() == tsv_run1, "Second recleanse must be byte-identical on image_sources.tsv!"
                assert qq_map_path.read_bytes() == map_run1, "Second recleanse must be byte-identical on qq_map.json!"
    print("PASS Ticket 08 Slice 3 scoped transactional recleanse, orphan/account/group isolation, qq_map rebuild, and 2nd-run idempotency")


def batch_recleanse_multi_peer_deferred_rebuild(binary):
    import sqlite3
    from library import png
    from images import scan

    m_g2_a = "48000000000000000000000000000001"
    m_g2_b = "48000000000000000000000000000002"
    m_g3_a = "48000000000000000000000000000003"
    m_orphan = "48000000000000000000000000000004"
    m_other_acct = "48000000000000000000000000000005"

    with tempfile.TemporaryDirectory(prefix="kokomi-qce-batch-rc-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, install = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        pic = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ/nt_qq_batchrc/nt_data/Pic/2026-06/Ori"
        pic.mkdir(parents=True)
        for m in (m_g2_a, m_g2_b, m_g3_a, m_orphan, m_other_acct):
            png(pic / f"{m}.png", {"Software": "NovelAI", "Description": f"batchrc-{m}"})

        tsv_path = data / "image_sources.tsv"
        dirty_tsv = "\n".join([
            "#md5\tqq\tgroup\ttime\tkind(d=直接发送,q=被引用,f=合并转发)\tactor(引用者/转发者)\tmsg_id\tfile_size\tfile_ext\tself_uin\telem_path",
            f"{m_g2_a}\t910099\t910002\t0\td\t0\tmsg-g2-1\t0\t\t910001\te0",
            f"{m_g2_b}\t910098\t910002\t0\td\t0\tmsg-g2-2",
            f"{m_g3_a}\t910097\t910003\t0\td\t0\tmsg-g3-1\t0\t\t910001\te0",
            f"{m_orphan}\t910077\t910002\t1700000050\td\t0\t0",
            f"{m_other_acct}\t910066\t910002\t1700000060\td\t0\tmsg-acct2\t0\t\t910002\te0",
        ]) + "\n"
        tsv_path.write_text(dirty_tsv, encoding="utf-8")

        qq_map_path = data / "qq_map.json"
        dirty_map = {
            m_g2_a: "910099",
            m_g2_a + ".png": "910099",
            m_g2_b: "910098",
            m_g3_a: "910097",
            m_orphan: "910077",
            m_other_acct: "910066",
            "manual_batch_keep.png": "910055",
        }
        qq_map_path.write_bytes(b"\xef\xbb\xbf" + json.dumps(dirty_map, ensure_ascii=False).encode("utf-8"))

        canonical_g2 = [
            {
                "msgId": "msg-g2-1", "msgSeq": "201", "msgTime": "1700001100",
                "senderUin": "910099", "sendNickName": "ReplierG2",
                "elements": [{"replyElement": {"replayMsgId": "orig-g2-1", "sourceMsgIdInRecords": "rec-g2-1", "replayMsgRootSeq": "190"}}],
                "records": [
                    {"msgId": "rec-g2-1", "senderUin": "910010", "sendNickName": "TrueG2A", "msgTime": "1700001000",
                     "elements": [{"picElement": {"md5HexStr": m_g2_a, "fileName": m_g2_a + ".png"}}]},
                ],
            },
            {
                "msgId": "msg-g2-2", "msgSeq": "202", "msgTime": "1700001200",
                "senderUin": "910098", "sendNickName": "ReplierG2B",
                "elements": [{"replyElement": {"replayMsgId": "orig-g2-2", "sourceMsgIdInRecords": "rec-g2-2", "replayMsgRootSeq": "195"}}],
                "records": [
                    {"msgId": "rec-g2-2", "senderUin": "910011", "sendNickName": "TrueG2B", "msgTime": "1700001050",
                     "elements": [{"picElement": {"md5HexStr": m_g2_b, "fileName": m_g2_b + ".png"}}]},
                ],
            },
        ]
        canonical_g3 = [
            {
                "msgId": "msg-g3-1", "msgSeq": "301", "msgTime": "1700002100",
                "senderUin": "910097", "sendNickName": "ReplierG3",
                "elements": [{"replyElement": {"replayMsgId": "orig-g3-1", "sourceMsgIdInRecords": "rec-g3-1", "replayMsgRootSeq": "290"}}],
                "records": [
                    {"msgId": "rec-g3-1", "senderUin": "910012", "sendNickName": "TrueG3A", "msgTime": "1700002000",
                     "elements": [{"picElement": {"md5HexStr": m_g3_a, "fileName": m_g3_a + ".png"}}]},
                ],
            },
        ]

        mock.groups_by_uin = {
            "910001": [
                {"groupCode": "910002", "groupName": "BatchGroupTwo"},
                {"groupCode": "910003", "groupName": "BatchGroupThree"},
            ],
        }

        def on_rpc(method, params, _calls):
            if method.endswith("getAioFirstViewLatestMsgs"):
                peer_uid = str((params[0] or {}).get("peerUid", ""))
                if peer_uid == "910002":
                    return {"result": 0, "msgList": canonical_g2}
                if peer_uid == "910003":
                    return {"result": 0, "msgList": canonical_g3}
            return {"result": 0, "msgList": []}

        with mock_bridge(install) as bridge:
            bridge.on_rpc = on_rpc
            (root / "processes").write_text(f"{bridge.bridge_pid}\n")
            env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
            with qce_backend(binary, home, data, env) as url:
                recs = scan(url, pic.parents[2], ai_only=False, dedupe=False)
                assert request(url, "/api/qce/config", {
                    "export_dir": str(mock.exports), "groups": ["910002", "910003"], "new_group_days": 30, "auto_sync_qce": False,
                })["ok"]

                assert request(url, "/api/qce/update", {"mode": "recleanse", "groups": ["910002", "910003"]})["ok"]
                wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=25)
                job1 = request(url, "/api/qce/status")["job"]
                assert job1["done"] == 2 and job1["failed"] == 0, job1
                assert not (data / "qq_map_pending_prune.txt").exists(), "Deferred batch recleanse must clean up qq_map_pending_prune.txt!"

                assert request(url, f"/api/image_sources?id={recs[m_g2_a + '.png']['id']}")["primary"]["qq"] == "910010"
                assert request(url, f"/api/image_sources?id={recs[m_g2_b + '.png']['id']}")["primary"]["qq"] == "910011"
                assert request(url, f"/api/image_sources?id={recs[m_g3_a + '.png']['id']}")["primary"]["qq"] == "910012"
                assert request(url, f"/api/image_sources?id={recs[m_orphan + '.png']['id']}")["primary"]["qq"] == "910077"
                assert request(url, f"/api/image_sources?id={recs[m_other_acct + '.png']['id']}")["primary"]["qq"] == "910066"

                q_items = {it["name"]: it for it in request(url, "/api/query", {"source": "all"})["items"]}
                assert q_items[m_g2_a + ".png"]["sender_qq"] == "910010", q_items[m_g2_a + ".png"]
                assert q_items[m_g2_b + ".png"]["sender_qq"] == "910011", q_items[m_g2_b + ".png"]
                assert q_items[m_g3_a + ".png"]["sender_qq"] == "910012", q_items[m_g3_a + ".png"]

                rebuilt_map = json.loads(qq_map_path.read_text(encoding="utf-8-sig"))
                assert rebuilt_map.get(m_g2_a) == "910010" and (m_g2_a + ".png") not in rebuilt_map, rebuilt_map
                assert rebuilt_map.get(m_g2_b) == "910011", rebuilt_map
                assert rebuilt_map.get(m_g3_a) == "910012", rebuilt_map
                assert rebuilt_map.get(m_orphan) == "910077", rebuilt_map
                assert rebuilt_map.get(m_other_acct) == "910066", rebuilt_map
                assert rebuilt_map.get("manual_batch_keep.png") == "910055", rebuilt_map
                assert not any(v in ("910099", "910098", "910097") for v in rebuilt_map.values()), rebuilt_map

                tsv_cols = [ln.split("\t") for ln in tsv_path.read_text(encoding="utf-8").splitlines() if ln and not ln.startswith("#")]
                assert not any(cols[1] in ("910099", "910098", "910097") for cols in tsv_cols), tsv_cols

                sqlite_path = data / "tiefsee_filter_cache.sqlite"
                with sqlite3.connect(f"file:{sqlite_path}?mode=ro", uri=True) as conn:
                    assert conn.execute("SELECT qq FROM source_sighting WHERE md5 = ?", (m_g2_a,)).fetchall() == [(910010,)]
                    assert conn.execute("SELECT qq FROM source_sighting WHERE md5 = ?", (m_g2_b,)).fetchall() == [(910011,)]
                    assert conn.execute("SELECT qq FROM source_sighting WHERE md5 = ?", (m_g3_a,)).fetchall() == [(910012,)]

                tsv_run1 = tsv_path.read_bytes()
                map_run1 = qq_map_path.read_bytes()
                assert request(url, "/api/qce/update", {"mode": "recleanse", "groups": ["910002", "910003"]})["ok"]
                wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=25)
                job2 = request(url, "/api/qce/status")["job"]
                assert job2["done"] == 2 and job2["failed"] == 0, job2
                assert all(r.get("changed_rows") == 0 for r in job2["results"]), job2["results"]
                assert tsv_path.read_bytes() == tsv_run1, "Second batch recleanse must be byte-identical on image_sources.tsv!"
                assert qq_map_path.read_bytes() == map_run1, "Second batch recleanse must be byte-identical on qq_map.json!"
                log_txt = (data / "运行日志.log").read_text(encoding="utf-8-sig")
                assert "[ERROR]" not in log_txt, log_txt
                assert log_txt.count("批量重洗后完成 QQ 映射表与来源索引重建") == 2, log_txt
    print("PASS multi-peer batch recleanse with deferred qq_map/SQLite rebuild and 2nd-run idempotency")


def structured_attribution_and_elem_path(binary):
    import sqlite3
    from library import png
    from images import scan

    md5_reply_only = "e1000000000000000000000000000001"
    md5_reply_notime = "e1000000000000000000000000000002"
    md5_same_msg = "e2000000000000000000000000000001"
    md5_forward = "e3000000000000000000000000000001"
    md5_orphan_res = "e4000000000000000000000000000001"
    md5_reply_nosender = "e4000000000000000000000000000002"
    md5_bad_mime_file = "e4000000000000000000000000000003"
    md5_zip_file = "e4000000000000000000000000000004"
    md5_enriched_file = "e5000000000000000000000000000001"

    with tempfile.TemporaryDirectory(prefix="kokomi-qce-s2-", dir="/tmp") as tmp:
        root = Path(tmp).resolve()
        home, data, _ = fixture(root)
        pic = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ/nt_qq_s2/nt_data/Pic/2026-06/Ori"
        file_ori = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ/nt_qq_s2/nt_data/File/Ori"
        pic.mkdir(parents=True)
        file_ori.mkdir(parents=True)
        for m in (md5_reply_only, md5_reply_notime, md5_same_msg, md5_forward, md5_orphan_res, md5_reply_nosender, md5_bad_mime_file, md5_zip_file):
            png(pic / f"{m}.png", {"Software": "NovelAI", "Description": f"s2-{m}"})
        enriched_path = file_ori / "enriched_photo.png"
        png(enriched_path, {"Software": "NovelAI", "Description": "s2-enriched"})
        # Write actual content md5 matching md5_enriched_file? Compute real md5 of enriched_path:
        import hashlib
        real_enriched_md5 = hashlib.md5(enriched_path.read_bytes()).hexdigest().lower()

        # Pre-seed an old schema source_sighting table without msg_id/self_uin/elem_path to test schema migration!
        # Also test numeric QQ preservation in qq_map.json
        (data / "qq_map.json").write_bytes(b"\xef\xbb\xbf" + json.dumps({"legacy_numeric_key": 910099}).encode("utf-8"))

        exports = home / "exports"
        exports.mkdir()
        env = {"KOKOMI_QCE_TEST_ROOT": str(root)}

        with qce_backend(binary, home, data, env) as url:
            recs = scan(url, pic.parents[2], ai_only=False, dedupe=False)
            assert request(url, "/api/qce/config", {"export_dir": str(exports), "auto_sync_qce": False})["ok"]

            # Simulate old SQLite schema for source_sighting (missing msg_id, self_uin, elem_path)
            sqlite_path = data / "tiefsee_filter_cache.sqlite"
            # Verify initial state then inject legacy source_sighting schema on restart:
            assert request(url, "/api/sync_health")["ok"]

        with sqlite3.connect(sqlite_path) as conn:
            conn.execute("DROP TABLE IF EXISTS source_sighting;")
            conn.execute("DELETE FROM source_archive_file;")
            conn.execute("""
                CREATE TABLE source_sighting (
                    sighting_key INTEGER PRIMARY KEY,
                    md5 TEXT NOT NULL,
                    qq INTEGER NOT NULL,
                    grp INTEGER NOT NULL,
                    time INTEGER NOT NULL,
                    kind TEXT NOT NULL,
                    actor INTEGER NOT NULL,
                    file_size INTEGER NOT NULL DEFAULT 0,
                    file_ext TEXT NOT NULL DEFAULT ''
                );
            """)
            conn.commit()

        user_a = "910051"
        user_b = "910052"
        user_c = "910053"
        self_uin = "910001"
        t_base = 1770100000

        export_doc = {
            "chatInfo": {"type": "group", "peerUid": "910077", "name": "Attribution Group", "selfUin": self_uin},
            "messages": [
                # Case A1: B replies quoting A's image (no prior 'd' for A), and QCE duplicates md5_reply_only in msg.resources
                {
                    "id": "msg-a1", "timestamp": t_base + 50,
                    "sender": {"uin": user_b, "nickname": "UserB"},
                    "content": {"elements": [
                        {"type": "reply", "data": {
                            "senderUin": user_a, "senderName": "UserA", "timestamp": t_base,
                            "previewElements": [{"type": "image", "data": {"md5": md5_reply_only, "filename": md5_reply_only + ".png"}}],
                        }},
                        {"type": "text", "data": {"text": "nice pic"}},
                    ]},
                    "resources": [{"type": "image", "md5": md5_reply_only, "filename": md5_reply_only + ".png"}],
                },
                # Case A2: B replies quoting A's image WITHOUT reply origTime -> must record origTime=0, NEVER replier's t!
                {
                    "id": "msg-a2", "timestamp": t_base + 60,
                    "sender": {"uin": user_b, "nickname": "UserB"},
                    "content": {"elements": [
                        {"type": "reply", "data": {
                            "senderUin": user_a, "senderName": "UserA",
                            "previewElements": [{"type": "image", "data": {"md5": md5_reply_notime, "filename": md5_reply_notime + ".png"}}],
                        }},
                    ]},
                },
                # Case B: B replies quoting A's md5_same_msg AND ALSO directly sends md5_same_msg in the SAME message!
                {
                    "id": "msg-b1", "timestamp": t_base + 100,
                    "sender": {"uin": user_b, "nickname": "UserB"},
                    "content": {"elements": [
                        {"type": "reply", "data": {
                            "senderUin": user_a, "senderName": "UserA", "timestamp": t_base + 10,
                            "previewElements": [{"type": "image", "data": {"md5": md5_same_msg, "filename": md5_same_msg + ".png"}}],
                        }},
                        {"type": "image", "data": {"md5": md5_same_msg, "filename": md5_same_msg + ".png"}},
                    ]},
                    "resources": [{"type": "image", "md5": md5_same_msg, "filename": md5_same_msg + ".png"}],
                },
                # Case C1: C sends merged forward containing A's md5_forward
                {
                    "id": "msg-c1", "timestamp": t_base + 200,
                    "sender": {"uin": user_c, "nickname": "UserC"},
                    "content": {"elements": [
                        {"type": "forward", "data": {"messages": [
                            {
                                "id": "inner-1", "timestamp": t_base + 150,
                                "sender": {"uin": user_a, "nickname": "UserA"},
                                "content": {"elements": [{"type": "image", "data": {"md5": md5_forward, "filename": md5_forward + ".png"}}]},
                            }
                        ]}},
                    ]},
                },
                # Case C2: Orphan msg.resources & reply without senderUin & invalid file elements
                {
                    "id": "msg-c2", "timestamp": t_base + 300,
                    "sender": {"uin": user_b, "nickname": "UserB"},
                    "content": {"elements": [
                        {"type": "text", "data": {"text": "orphan test"}},
                        {"type": "reply", "data": {
                            "senderName": "Anon",
                            "previewElements": [{"type": "image", "data": {"md5": md5_reply_nosender, "filename": md5_reply_nosender + ".png"}}],
                        }},
                        {"type": "file", "data": {"filename": "plain_no_md5.png", "fileSize": 100}},
                        {"type": "file", "data": {"filename": "bad_mime.png", "md5": md5_bad_mime_file, "mimeType": "application/pdf", "fileSize": 100}},
                        {"type": "file", "data": {"filename": "archive.zip", "md5": md5_zip_file, "fileSize": 100}},
                        # Valid file element whose md5/size are enriched from matching resource by filename/elementId
                        {"type": "file", "elementId": "el-enrich-1", "data": {"filename": "enriched_photo.png"}},
                    ]},
                    "resources": [
                        {"type": "image", "md5": md5_orphan_res, "filename": md5_orphan_res + ".png"},
                        {"type": "image", "md5": md5_reply_nosender, "filename": md5_reply_nosender + ".png"},
                        {"type": "file", "elementId": "el-enrich-1", "md5": real_enriched_md5, "filename": "enriched_photo.png", "mimeType": "image/png", "fileSize": enriched_path.stat().st_size},
                    ],
                },
            ],
        }
        exp_path = exports / "group_Attribution_910077_20261112_130000.json"
        exp_path.write_text(json.dumps(export_doc), encoding="utf-8")
        old_mtime = time.time() - 10
        os.utime(exp_path, (old_mtime, old_mtime))

        with qce_backend(binary, home, data, env) as url:
            recs = scan(url, pic.parents[2], ai_only=False, dedupe=False)
            sync_res = request(url, "/api/sync_qce_now", {})
            assert sync_res.get("ok") and sync_res.get("files") == 1, sync_res

            # Case A1: reply-only attributes A ('q', actor=B), NEVER B ('d')
            src_a1 = request(url, f"/api/image_sources?id={recs[md5_reply_only + '.png']['id']}")
            assert src_a1["found"] and src_a1["primary"]["qq"] == user_a and src_a1["primary"]["kind"] == "q", src_a1
            assert src_a1["senders"] == [], src_a1
            assert src_a1["quote_count"] == 1 and src_a1["quotes"][0]["by_qq"] == user_b, src_a1

            # Case A2: missing origTime in reply -> time=0 -> quotes[0].orig_time == "" and primary.time == "", time_source != "chat"
            src_a2 = request(url, f"/api/image_sources?id={recs[md5_reply_notime + '.png']['id']}")
            assert src_a2["found"] and src_a2["primary"]["qq"] == user_a and src_a2["primary"]["time"] == "", src_a2
            assert src_a2["quotes"][0]["orig_time"] == "", src_a2
            q_a2 = {it["name"]: it for it in request(url, "/api/query", {"source": "all"})["items"]}[md5_reply_notime + ".png"]
            assert q_a2["time_source"] != "chat" and q_a2["date"] == "2026-06-30 23:59", q_a2

            # Case B: same-msg reply + direct send retains BOTH 'q' (qq=A, actor=B) AND 'd' (qq=B, actor=0)
            src_b = request(url, f"/api/image_sources?id={recs[md5_same_msg + '.png']['id']}")
            assert src_b["found"] and src_b["quote_count"] == 1, src_b
            assert src_b["quotes"][0]["by_qq"] == user_b, src_b
            assert [s["qq"] for s in src_b["senders"]] == [user_b], src_b
            assert src_b["primary"]["qq"] == user_b and src_b["primary"]["kind"] == "d", src_b

            # Case C1: merged forward -> 'f' (qq=A, actor=C)
            src_c1 = request(url, f"/api/image_sources?id={recs[md5_forward + '.png']['id']}")
            assert src_c1["found"] and src_c1["forward_count"] == 1, src_c1
            assert src_c1["forwards"][0]["author_qq"] == user_a and src_c1["forwards"][0]["by_qq"] == user_c, src_c1

            # Case C2: orphan resources, missing senderUin, bad MIME, and non-image zip stay unattributed
            for bad_md5 in (md5_orphan_res, md5_reply_nosender, md5_bad_mime_file, md5_zip_file):
                assert not request(url, f"/api/image_sources?id={recs[bad_md5 + '.png']['id']}").get("found"), bad_md5

            # Enriched file element matched via content_md5
            by_path = {it["path"]: it for it in request(url, "/api/query", {"source": "all"})["items"]}
            src_enr = request(url, f"/api/image_sources?id={by_path[str(enriched_path)]['id']}")
            assert src_enr.get("found") and src_enr["primary"]["qq"] == user_b, src_enr

        # Check TSV columns (col 10 self_uin, col 11 elem_path), SQLite columns, and qq_map.json cleanliness + numeric preservation
        tsv_lines = [ln.split("\t") for ln in (data / "image_sources.tsv").read_text(encoding="utf-8").splitlines() if ln and not ln.startswith("#")]
        same_rows = [cols for cols in tsv_lines if cols[0] == md5_same_msg]
        assert len(same_rows) == 2, same_rows
        by_kind = {cols[4]: cols for cols in same_rows}
        assert by_kind["q"][1] == user_a and by_kind["q"][5] == user_b and len(by_kind["q"]) >= 11 and by_kind["q"][9] == self_uin and by_kind["q"][10] == "e0/p0", by_kind["q"]
        assert by_kind["d"][1] == user_b and by_kind["d"][5] == "0" and len(by_kind["d"]) >= 11 and by_kind["d"][9] == self_uin and by_kind["d"][10] == "e1", by_kind["d"]

        fwd_rows = [cols for cols in tsv_lines if cols[0] == md5_forward]
        assert len(fwd_rows) == 1 and fwd_rows[0][4] == "f" and fwd_rows[0][10] == "e0/m0/e0" and fwd_rows[0][9] == self_uin, fwd_rows

        qq_map = json.loads((data / "qq_map.json").read_text(encoding="utf-8-sig"))
        assert qq_map.get("legacy_numeric_key") == "910099", qq_map
        for forbidden in ("plain_no_md5.png", "plain_no_md5", md5_orphan_res, md5_reply_nosender, md5_bad_mime_file, md5_zip_file, "enriched_photo.png"):
            assert forbidden not in qq_map, (forbidden, qq_map)
        assert qq_map.get(md5_reply_only) == user_a, qq_map

        with sqlite3.connect(f"file:{sqlite_path}?mode=ro", uri=True) as conn:
            cols = {row[1] for row in conn.execute("PRAGMA table_info(source_sighting);")}
            assert {"msg_id", "self_uin", "elem_path"} <= cols, cols
            db_same = conn.execute("SELECT kind, qq, actor, self_uin, elem_path, msg_id FROM source_sighting WHERE md5 = ?", (md5_same_msg,)).fetchall()
            assert len(db_same) == 2, db_same
            assert ("q", int(user_a), int(user_b), int(self_uin), "e0/p0", "msg-b1") in db_same, db_same
            assert ("d", int(user_b), 0, int(self_uin), "e1", "msg-b1") in db_same, db_same
        print("PASS Slice 2 structured event model (self_uin, elem_path), same-msg reply+direct, forward, orphan/file guards, SQLite migration, and qq_map hygiene")


def symlink_export_dir_and_batch_persist(binary):
    from library import png
    from images import scan

    md5_sym = "f2000000000000000000000000000001"
    md5_c1 = "f2000000000000000000000000000002"
    md5_c2 = "f2000000000000000000000000000003"

    with tempfile.TemporaryDirectory(prefix="kokomi-qce-s3-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, _ = fixture(root)
        real_exports = home / "real_exports"
        real_exports.mkdir()
        link_exports = home / "link_exports"
        link_exports.symlink_to(real_exports)
        mock.exports = real_exports

        pic = home / "images"
        pic.mkdir()
        for m in (md5_sym, md5_c1, md5_c2):
            png(pic / f"{m}.png", {"Software": "NovelAI", "Description": f"s3-{m}"})

        sym_file = real_exports / "group_Sym_910081_20261112_150000.json"
        chat_export(sym_file, "910081", "Symlink Group", 1770300000)
        old_t = time.time() - 10
        os.utime(sym_file, (old_t, old_t))

        env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
        with qce_backend(binary, home, data, env) as url:
            recs = scan(url, pic, ai_only=False, dedupe=False)

            # 1) Symlinked qce_export_dir must NOT re-parse the same underlying file twice
            assert request(url, "/api/qce/config", {"export_dir": str(real_exports), "auto_sync_qce": False})["ok"]
            s1 = request(url, "/api/sync_qce_now", {})
            assert s1.get("ok") and s1.get("files") == 1, s1
            assert request(url, "/api/qce/config", {"export_dir": str(link_exports), "auto_sync_qce": False})["ok"]
            s2 = request(url, "/api/sync_qce_now", {})
            assert s2.get("ok") and s2.get("files") == 0, s2

            # 2) Multi-chunk batch update flushes image_sources.tsv per chunk, while deferring qq_map.json write to once at end
            qq_map_path = data / "qq_map.json"
            qq_map_before = qq_map_path.read_text(encoding="utf-8-sig")
            tsv_path = data / "image_sources.tsv"
            chunk_seen = {"c1_tsv_ready": False, "c1_map_deferred": False}

            def poll_two_chunks(task):
                tid = task["id"]
                if task["polls"] == 1:
                    return {"success": True, "data": {"status": "running", "progress": 50}}
                export = task["export"]
                end = export["filter"]["endTime"]
                out_file = Path(export["options"]["outputDir"]) / f"group_batch_910002_{end}_{tid}.json"
                if tid == "1":
                    out_file.write_text(json.dumps({
                        "chatInfo": {"type": "group", "peerUid": "910002", "name": "Synthetic online group"},
                        "messages": [{"id": "c1-m1", "timestamp": end - 100, "sender": {"uin": "910011", "nickname": "C1"},
                                      "content": {"elements": [{"type": "image", "data": {"md5": md5_c1, "filename": md5_c1 + ".png"}}]}}]
                    }), encoding="utf-8")
                else:
                    # During chunk 2, chunk 1 must ALREADY be in image_sources.tsv, while qq_map.json has NOT been rewritten yet!
                    tsv_now = tsv_path.read_text(encoding="utf-8") if tsv_path.exists() else ""
                    chunk_seen["c1_tsv_ready"] = md5_c1 in tsv_now
                    chunk_seen["c1_map_deferred"] = md5_c1 not in qq_map_path.read_text(encoding="utf-8-sig")
                    out_file.write_text(json.dumps({
                        "chatInfo": {"type": "group", "peerUid": "910002", "name": "Synthetic online group"},
                        "messages": [{"id": "c2-m1", "timestamp": end - 100, "sender": {"uin": "910012", "nickname": "C2"},
                                      "content": {"elements": [{"type": "image", "data": {"md5": md5_c2, "filename": md5_c2 + ".png"}}]}}]
                    }), encoding="utf-8")
                return {"success": True, "data": {"status": "completed", "messageCount": 1, "filePath": str(out_file)}}

            mock.on_task_poll = poll_two_chunks
            assert request(url, "/api/qce/config", {
                "export_dir": str(real_exports), "groups": ["910002"], "new_group_days": 60, "auto_sync_qce": False,
            })["ok"]
            assert request(url, "/api/qce/update", {})["ok"]
            wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=30)
            assert chunk_seen["c1_tsv_ready"] is True, "Chunk 1 must flush image_sources.tsv immediately"
            assert chunk_seen["c1_map_deferred"] is True, "qq_map.json write must be deferred during multi-chunk batch"
            qq_map_after = json.loads(qq_map_path.read_text(encoding="utf-8-sig"))
            assert qq_map_after.get(md5_c1) == "910011" and qq_map_after.get(md5_c2) == "910012", qq_map_after
            assert qq_map_after != json.loads(qq_map_before)
            assert request(url, f"/api/image_sources?id={recs[md5_c1 + '.png']['id']}")["primary"]["qq"] == "910011"
            assert request(url, f"/api/image_sources?id={recs[md5_c2 + '.png']['id']}")["primary"]["qq"] == "910012"
        print("PASS Slice 3 symlink qce_export_dir deduplication and batch-deferred single qq_map.json write")


def dual_account_isolation_and_v1_migration(binary):
    # 1) Dual-account config/checkpoint isolation & cold-start re-resolution
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-t7s1a-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, _ = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        mock.groups_by_uin = {
            "910001": [
                {"groupCode": "910002", "groupName": "Shared Group"},
                {"groupCode": "910081", "groupName": "Account A Only Group"},
            ],
            "910002": [
                {"groupCode": "910002", "groupName": "Shared Group"},
                {"groupCode": "910082", "groupName": "Account B Only Group"},
            ],
        }
        mock.friends_by_uin = {
            "910001": [
                {"uid": "u_shared", "uin": "910020", "nick": "Shared Friend"},
                {"uid": "u_a", "uin": "910021", "nick": "Account A Friend"},
            ],
            "910002": [
                {"uid": "u_shared", "uin": "910020", "nick": "Shared Friend"},
                {"uid": "u_b", "uin": "910022", "nick": "Account B Friend"},
            ],
        }
        env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
        with qce_backend(binary, home, data, env) as url:
            mock.self_uin = "910001"
            assert request(url, "/api/qce/config", {
                "export_dir": str(mock.exports),
                "groups": ["910002", "910081"],
                "qce_include_friends": True,
                "friends": ["910020", "910021"],
                "new_group_days": 7,
                "quick_login_uin": "910001",
                "auto_sync_qce": False,
            })["ok"]
            assert request(url, "/api/qce/update", {})["ok"]
            wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=20)
            state_a = json.loads((data / "qce_export_state.json").read_text(encoding="utf-8-sig"))
            assert state_a.get("version") == 2 and state_a.get("last_self_uin") == "910001", state_a
            assert set(state_a["accounts"]["910001"]["groups"].keys()) == {"910002", "910081"}, state_a
            assert set(state_a["accounts"]["910001"]["friends"].keys()) == {"910020", "910021"}, state_a

            # Switch to Account B (910002): must NOT inherit Account A's config or checkpoints
            mock.self_uin = "910002"
            st_b = request(url, "/api/qce/status")
            assert st_b["uin"] == "910002" and st_b["include_friends"] is False and st_b["new_group_days"] == 30, st_b
            assert st_b["backfill_count"] == 0, st_b
            grp_b0 = request(url, "/api/qce/groups?include_friends=1")
            assert all(not g["checked"] for g in grp_b0["groups"]), grp_b0["groups"]
            assert all(not f["checked"] for f in grp_b0["friends"]), grp_b0["friends"]

            # Save Account B settings: must NEVER wipe Account A's exclusive config or checkpoints
            assert request(url, "/api/qce/config", {
                "groups": ["910002", "910082"],
                "qce_include_friends": True,
                "friends": ["910022"],
                "new_group_days": 14,
            })["ok"]
            cfg_saved = json.loads((data / "tiefsee_filter_config.json").read_text(encoding="utf-8-sig"))
            assert cfg_saved["qce_accounts"]["910001"]["groups"] == ["910002", "910081"], cfg_saved["qce_accounts"]
            assert cfg_saved["qce_accounts"]["910001"]["friends"] == ["910020", "910021"], cfg_saved["qce_accounts"]
            assert cfg_saved["qce_accounts"]["910001"]["new_group_days"] == 7, cfg_saved["qce_accounts"]
            assert cfg_saved["qce_accounts"]["910002"]["groups"] == ["910002", "910082"], cfg_saved["qce_accounts"]

            tasks_before = len(mock.tasks)
            assert request(url, "/api/qce/update", {})["ok"]
            wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=20)
            job_b = request(url, "/api/qce/status")["job"]
            assert job_b["failed"] == 0 and job_b["done"] == 3, job_b
            b_peers = [t["export"]["peer"]["peerUin"] for t in list(mock.tasks.values())[tasks_before:]]
            assert set(b_peers) == {"910002", "910082", "910022"}, b_peers
            assert "910081" not in b_peers and "910021" not in b_peers, b_peers

            # Switch back to Account A: settings & checkpoints remain intact
            mock.self_uin = "910001"
            grp_a = request(url, "/api/qce/groups?include_friends=1")
            checked_a_groups = {g["code"] for g in grp_a["groups"] if g["checked"]}
            checked_a_friends = {f["code"] for f in grp_a["friends"] if f["checked"]}
            assert checked_a_groups == {"910002", "910081"}, grp_a["groups"]
            assert checked_a_friends == {"910020", "910021"}, grp_a["friends"]

    # 2) Cold-start account switch: offline last_self_uin is Account A, QCE comes online as Account B
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-t7s1b-", dir="/tmp") as tmp, mock_service(deferred=True) as mock:
        root = Path(tmp).resolve()
        home, data, install = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        executable = build_fixture_process(root)
        hosted = install / "QQNapCatRuntime.app/Contents/MacOS/QQ"
        hosted.parent.mkdir(parents=True)
        hosted.write_bytes(executable)
        hosted.chmod(0o700)
        launcher = install / "launcher-user.sh"
        launcher.write_text('#!/bin/sh\nexec "$PWD/QQNapCatRuntime.app/Contents/MacOS/QQ" "--data-dir=$KOKOMI_TEST_DATA_DIR"\n')
        launcher.chmod(0o700)
        mock.groups_by_uin = {
            "910001": [{"groupCode": "910081", "groupName": "A Only"}],
            "910002": [{"groupCode": "910082", "groupName": "B Only"}],
        }
        mock.self_uin = "910002"
        (data / "tiefsee_filter_config.json").write_text(json.dumps({
            "auto_check_update": False, "auto_sync_qce": False, "qce_dir": str(install),
            "qce_export_dir": str(mock.exports), "qce_auto_control": True,
            "qce_accounts": {
                "910001": {"groups": ["910081"], "groups_set": True, "new_group_days": 7},
                "910002": {"groups": ["910082"], "groups_set": True, "new_group_days": 14},
            },
        }), encoding="utf-8")
        (data / "qce_export_state.json").write_text(json.dumps({
            "version": 2, "last_self_uin": "910001",
            "accounts": {"910001": {"groups": {}, "friends": {}}, "910002": {"groups": {}, "friends": {}}},
            "unclaimed": {"groups": {}, "friends": {}},
        }), encoding="utf-8")
        env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port),
               "KOKOMI_TEST_DATA_DIR": str(data)}
        with qce_backend(binary, home, data, env) as url:
            try:
                assert request(url, "/api/qce/update", {})["starting"] is True
                mock.activate()
                wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=20)
                job_cold = request(url, "/api/qce/status")["job"]
                assert job_cold["done"] == 1 and job_cold["failed"] == 0, job_cold
                peers = [t["export"]["peer"]["peerUid"] for t in mock.tasks.values()]
                assert peers == ["910082"], peers
            finally:
                request(url, "/api/qce/stop", {"reopen_qq": False}, timeout=12)

    # 3) Legacy v1 migration: ownerless groups -> unclaimed, unverified history_complete downgraded,
    #    selective claiming by live /api/groups, no archiveLatest borrowing, friend UID/UIN alias merge
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-t7s1c-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, _ = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        now = int(time.time())
        mock.self_uin = "910002"
        mock.groups_by_uin = {
            "910002": [
                {"groupCode": "910002", "groupName": "Shared Group"},
                {"groupCode": "910082", "groupName": "Account B Group"},
            ],
        }
        mock.friends_by_uin = {
            "910002": [{"uid": "u_shared", "uin": "910020", "nick": "Shared Friend"}],
        }
        seed_src = home / "group_B_910082_20261112_120000.json"
        chat_export(seed_src, "910082", "Account B Group", now - 2 * DAY)
        (data / "qce_export_state.json").write_text(json.dumps({
            "version": 1,
            "groups": {
                "910002": {
                    "name": "Shared Group", "earliest_done": now - 60 * DAY, "latest_done": now - 5 * DAY,
                    "last_end": now - 5 * DAY, "history_complete": True, "last_error": "", "last_export": now - 5 * DAY, "messages": 10,
                },
                "910088": {
                    "name": "Account A Exclusive", "earliest_done": now - 60 * DAY, "latest_done": now - 5 * DAY,
                    "last_end": now - 5 * DAY, "history_complete": True, "last_error": "", "last_export": now - 5 * DAY, "messages": 10,
                },
            },
            "friends": {
                "910002:u_shared": {
                    "name": "Shared Alias", "self_uin": "910002", "earliest_done": now - 20 * DAY, "latest_done": now - 10 * DAY,
                    "last_end": now - 10 * DAY, "history_complete": True, "last_error": "", "last_export": now - 10 * DAY, "messages": 2,
                },
                "910002:910020": {
                    "name": "Shared Friend", "self_uin": "910002", "earliest_done": now - 12 * DAY, "latest_done": now - 3 * DAY,
                    "last_end": now - 3 * DAY, "history_complete": False, "last_error": "", "last_export": now - 3 * DAY, "messages": 4,
                },
            },
        }), encoding="utf-8-sig")
        env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
        with qce_backend(binary, home, data, env) as url:
            assert request(url, "/api/import_qq_export", {"paths": [str(seed_src)]})["ok"]
            groups_res = request(url, "/api/qce/groups?include_friends=1")
            migrated = json.loads((data / "qce_export_state.json").read_text(encoding="utf-8-sig"))
            assert migrated.get("version") == 2, migrated
            assert "910088" in migrated["unclaimed"]["groups"], migrated
            assert migrated["unclaimed"]["groups"]["910088"]["history_complete"] is False, migrated
            assert "910088" not in migrated["accounts"]["910002"]["groups"], migrated
            claimed_shared = migrated["accounts"]["910002"]["groups"]["910002"]
            assert claimed_shared["history_complete"] is False, claimed_shared
            assert claimed_shared["earliest_done"] == now - 60 * DAY and claimed_shared["latest_done"] == now - 5 * DAY, claimed_shared

            b_friends = migrated["accounts"]["910002"]["friends"]
            assert "u_shared" not in b_friends and "910020" in b_friends, b_friends
            assert b_friends["910020"]["earliest_done"] == now - 20 * DAY and b_friends["910020"]["latest_done"] == now - 3 * DAY, b_friends
            assert b_friends["910020"]["history_complete"] is False, b_friends

            # Must NOT skip Account B's 910082 history using image_sources.tsv (now - 2*DAY)
            assert request(url, "/api/qce/config", {
                "export_dir": str(mock.exports), "groups": ["910082"], "new_group_days": 30, "auto_sync_qce": False,
            })["ok"]
            assert request(url, "/api/qce/update", {})["ok"]
            wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=20)
            flt_82 = list(mock.tasks.values())[0]["export"]["filter"]
            assert flt_82["endTime"] - flt_82["startTime"] == 30 * DAY, flt_82
    print("PASS Slice 1 dual-account isolation, cold-start re-resolution, safe v1 migration, alias merge, and no archiveLatest skip")


def state_machine_boundaries(binary):
    # 1) Sync-before-checkpoint (missing file & corrupt file), no fake history_complete on finite days,
    #    2004007 span recovery (30 -> 14 -> 7 -> 1 -> 2 -> 4 -> 8 -> 16 -> 30), and 0-day consecutive empty cutoff.
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-t7s2a-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, _ = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        state_path = data / "qce_export_state.json"
        env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
        with qce_backend(binary, home, data, env) as url:
            assert request(url, "/api/qce/config", {
                "export_dir": str(mock.exports), "groups": ["910002"], "new_group_days": 30, "auto_sync_qce": False,
            })["ok"]
            job = lambda: request(url, "/api/qce/status")["job"]
            ckpt = lambda: json.loads(state_path.read_text(encoding="utf-8-sig"))["accounts"]["910001"]["groups"]["910002"]

            # 1a) Missing file on completed export must NOT advance checkpoint
            mock.on_task_poll = lambda task: (
                {"success": True, "data": {"status": "running", "progress": 50}} if task["polls"] == 1
                else {"success": True, "data": {"status": "completed", "messageCount": 3,
                                               "filePath": str(mock.exports / "does_not_exist.json")}}
            )
            assert request(url, "/api/qce/update", {})["ok"]
            wait_for(lambda: not job()["running"], seconds=20)
            j1 = job()
            assert j1["failed"] == 1 and j1["done"] == 0, j1
            c1 = ckpt()
            assert c1["latest_done"] == 0 and c1["earliest_done"] == 0 and c1["messages"] == 0 and c1["last_error"], c1

            # 1b) Corrupt truncated JSON on completed export must NOT advance checkpoint
            bad_file = mock.exports / "trunc_chunk.json"
            bad_file.write_text('{"chatInfo":{"type":"group","peerUid":"910002"},"messages":[{"id":"m1"', encoding="utf-8")
            mock.on_task_poll = lambda task: (
                {"success": True, "data": {"status": "running", "progress": 50}} if task["polls"] == 1
                else {"success": True, "data": {"status": "completed", "messageCount": 1, "filePath": str(bad_file)}}
            )
            assert request(url, "/api/qce/update", {})["ok"]
            wait_for(lambda: not job()["running"], seconds=20)
            j2 = job()
            assert j2["failed"] == 1 and j2["done"] == 0, j2
            c2 = ckpt()
            assert c2["latest_done"] == 0 and c2["earliest_done"] == 0 and c2["messages"] == 0 and c2["last_error"], c2
            bad_file.unlink()

            # 2) Finite new_group_days=30 valid export must keep history_complete=False and backfill_count=1
            mock.on_task_poll = None
            assert request(url, "/api/qce/update", {})["ok"]
            wait_for(lambda: not job()["running"], seconds=20)
            c3 = ckpt()
            assert c3["history_complete"] is False and c3.get("history_complete_verified", False) is False, c3
            assert request(url, "/api/qce/status")["backfill_count"] == 1

            # 3) Backfill hits temporary 2004007 once, drops 30->14->7->1, then recovers 1->2->4->8->16->30
            spans = []
            hit_rate_limit_once = True

            def poll_recovery(task):
                nonlocal hit_rate_limit_once
                flt = task["export"]["filter"]
                span_days = round((flt["endTime"] - flt.get("startTime", 0)) / DAY)
                if task["polls"] == 1:
                    spans.append((flt.get("startTime", 0), flt["endTime"], span_days))
                if hit_rate_limit_once and span_days > 1:
                    return {"success": True, "data": {"status": "failed", "error": "result=2004007"}}
                if hit_rate_limit_once and span_days <= 1:
                    hit_rate_limit_once = False
                    return None
                # After recovery across > 60 days, return 2004000 floor so backfill finishes
                first_end = c3["earliest_done"]
                if flt["endTime"] <= first_end - 60 * DAY:
                    return {"success": True, "data": {"status": "failed", "error": "result=2004000"}}
                if task["polls"] == 1:
                    return {"success": True, "data": {"status": "running", "progress": 25}}
                return None

            mock.on_task_poll = poll_recovery
            assert request(url, "/api/qce/update", {"mode": "backfill"})["ok"]
            wait_for(lambda: not job()["running"], seconds=90)
            span_seq = [s[2] for s in spans]
            # Backoff sequence drops 30 -> 14 -> 7 -> 1, then recovers 1 -> 2 -> 4 -> 8 -> 16 -> 30
            idx_one = span_seq.index(1)
            backoff_unique = []
            for d in span_seq[:idx_one + 1]:
                if not backoff_unique or backoff_unique[-1] != d:
                    backoff_unique.append(d)
            assert backoff_unique == [30, 14, 7, 1], span_seq
            recovery_unique = []
            for d in span_seq[idx_one:]:
                if not recovery_unique or recovery_unique[-1] != d:
                    recovery_unique.append(d)
            assert recovery_unique[:6] == [1, 2, 4, 8, 16, 30], span_seq
            c4 = ckpt()
            assert c4["history_complete"] is True and c4["history_complete_verified"] is True, c4
            assert request(url, "/api/qce/status")["backfill_count"] == 0

            # 4) new_group_days=0 with repeated completed + messageCount=0 pauses after 3 empty 30d chunks WITHOUT false history_complete
            assert request(url, "/api/qce/config", {"groups": ["910003"], "new_group_days": 0})["ok"]
            empty_tasks = []

            def poll_empty_completed(task):
                if task["polls"] == 1:
                    empty_tasks.append(task["id"])
                    return {"success": True, "data": {"status": "running", "progress": 50}}
                export = task["export"]
                end = export["filter"]["endTime"]
                out = Path(export["options"]["outputDir"]) / f"empty_{end}_{task['id']}.json"
                out.write_text(json.dumps({"chatInfo": {"type": "group", "peerUid": "910003", "name": "Empty"}, "messages": []}), encoding="utf-8")
                return {"success": True, "data": {"status": "completed", "messageCount": 0, "filePath": str(out)}}

            mock.on_task_poll = poll_empty_completed
            assert request(url, "/api/qce/update", {})["ok"]
            wait_for(lambda: not job()["running"], seconds=25)
            assert len(empty_tasks) == 3, empty_tasks
            c_empty = json.loads(state_path.read_text(encoding="utf-8-sig"))["accounts"]["910001"]["groups"]["910003"]
            assert c_empty["history_complete"] is False and c_empty.get("history_complete_verified") is False, c_empty
            assert "90" in c_empty.get("last_error", "") and "暂停" in c_empty.get("last_error", ""), c_empty

    # 5) Unresolved gap must NOT be silently cleared on partial/2004000 gap failure
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-t7s2b-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, _ = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        now = int(time.time())
        state_path = data / "qce_export_state.json"
        state_path.write_text(json.dumps({
            "version": 2,
            "last_self_uin": "910001",
            "accounts": {
                "910001": {
                    "groups": {
                        "910002": {
                            "name": "Synthetic online group",
                            "earliest_done": now - 120 * DAY,
                            "latest_done": now - 90 * DAY,
                            "last_end": now - 90 * DAY,
                            "pending_gap_start": now - 90 * DAY,
                            "pending_gap_end": now - 40 * DAY,
                            "pending_tail_end": now,
                            "gap_prior_complete": True,
                            "history_complete": False,
                            "history_complete_verified": False,
                            "last_error": "result=2004007",
                            "last_export": now - 5 * DAY,
                            "messages": 5,
                            "file": "",
                        }
                    },
                    "friends": {},
                }
            },
            "unclaimed": {"groups": {}, "friends": {}},
        }), encoding="utf-8-sig")

        def poll_partial_gap_2004000(task):
            flt = task["export"]["filter"]
            # First 30d chunk [now-70d, now-40d] succeeds; older chunk inside gap [now-90d, now-70d] returns 2004000
            if flt["endTime"] >= now - 45 * DAY:
                return None
            return {"success": True, "data": {"status": "failed", "error": "result=2004000"}}

        mock.on_task_poll = poll_partial_gap_2004000
        env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
        with qce_backend(binary, home, data, env) as url:
            assert request(url, "/api/qce/config", {"export_dir": str(mock.exports), "groups": ["910002"], "auto_sync_qce": False})["ok"]
            assert request(url, "/api/qce/update", {"mode": "incremental"})["ok"]
            wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=25)
            after_gap = json.loads(state_path.read_text(encoding="utf-8-sig"))["accounts"]["910001"]["groups"]["910002"]
            assert after_gap.get("pending_gap_end", 0) > after_gap.get("pending_gap_start", 0), after_gap
            assert after_gap["latest_done"] <= now - 90 * DAY, after_gap
            assert after_gap["history_complete"] is False, after_gap

    # 6) qce_auto_control=false obedience: offline must fail cleanly for "", "incremental", "backfill"; online succeeds
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-t7s2c-", dir="/tmp") as tmp, mock_service(deferred=True) as mock:
        root = Path(tmp).resolve()
        home, data, install = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        executable = build_fixture_process(root)
        plain_path = home / "Applications/QQ.app/Contents/MacOS/QQ"
        plain_path.write_bytes(executable)
        plain_path.chmod(0o700)
        marker = install / "should_not_run"
        launcher = install / "launcher-user.sh"
        launcher.write_text(f'#!/bin/sh\ntouch "{marker}"\nexit 0\n')
        launcher.chmod(0o700)
        plain = subprocess.Popen([str(plain_path), f"--data-dir={data}"])
        try:
            (root / "processes").write_text(str(plain.pid))
            env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
            with qce_backend(binary, home, data, env) as url:
                assert request(url, "/api/qce/config", {
                    "export_dir": str(mock.exports), "groups": ["910002"],
                    "auto_control": False, "auto_sync_qce": False,
                })["ok"]
                for m in ("", "incremental", "backfill"):
                    payload = {"mode": m, "close_qq": True} if m else {"close_qq": True}
                    res = request(url, "/api/qce/update", payload)
                    assert res.get("error") and not res.get("ok"), (m, res)
                assert plain.poll() is None and not marker.exists()

                mock.activate()
                wait_for(lambda: request(url, "/api/qce/status")["online"])
                cutoff = int(time.time()) - 10 * DAY
                mock.on_task_poll = lambda task: (
                    {"success": True, "data": {"status": "failed", "error": "result=2004000"}}
                    if task["export"]["filter"]["endTime"] < cutoff else None
                )
                assert request(url, "/api/qce/config", {"new_group_days": 7})["ok"]
                for m in ("", "incremental", "backfill"):
                    payload = {"mode": m} if m else {}
                    res = request(url, "/api/qce/update", payload)
                    assert res.get("ok"), (m, res)
                    wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=35)
        finally:
            terminate_fixture(plain, plain_path, data)
            plain.wait(timeout=3)
    print("PASS Slice 2 sync-before-checkpoint, finite days non-complete, 2004007 recovery, 0-day empty cutoff, unresolved gap, and auto_control obedience")


def headless_launcher_pipe_and_quick_login(binary):
    # 1) Live QR prompt, bridge port detection, and quick_login_uin -q arg within < 5s
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-t7s3a-", dir="/tmp") as tmp, mock_service(deferred=True) as mock:
        root = Path(tmp).resolve()
        home, data, install = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        executable = build_fixture_process(root)
        hosted = install / "QQNapCatRuntime.app/Contents/MacOS/QQ"
        hosted.parent.mkdir(parents=True)
        hosted.write_bytes(executable)
        hosted.chmod(0o700)
        qr_img = install / "qrcode.png"
        qr_img.write_bytes(b"fake-png")
        launcher = install / "launcher-user.sh"
        launcher.write_text(
            '#!/bin/sh\n'
            'printf "%s\\n" "$@" > launched-args\n'
            f'echo "请使用手机QQ扫描二维码登录 https://xui.ptlogin2.qq.com/qr_test {qr_img}"\n'
            'echo "NapCat bridge: http://127.0.0.1:41999"\n'
            'exec "$PWD/QQNapCatRuntime.app/Contents/MacOS/QQ" "--data-dir=$KOKOMI_TEST_DATA_DIR"\n'
        )
        launcher.chmod(0o700)
        env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port),
               "KOKOMI_TEST_DATA_DIR": str(data)}
        with qce_backend(binary, home, data, env) as url:
            try:
                assert request(url, "/api/qce/config", {
                    "export_dir": str(mock.exports), "groups": ["910002"],
                    "auto_control": True, "quick_login_uin": "910001", "auto_sync_qce": False,
                })["ok"]
                assert request(url, "/api/qce/update", {"close_qq": True})["starting"] is True
                qr_state = wait_for(lambda: (st if (st := request(url, "/api/qce/status")).get("need_qr") else None), seconds=5)
                assert qr_state.get("bridge_port") == 41999, qr_state
                assert "qr_test" in qr_state.get("qr_url", ""), qr_state
                assert str(qr_img) == qr_state.get("qr_path", ""), qr_state
                assert "扫码" in qr_state["job"]["message"] or "二维码" in qr_state["job"]["message"], qr_state["job"]
                args_txt = (install / "launched-args").read_text().splitlines()
                assert args_txt == ["-q", "910001"], args_txt

                mock.activate()
                wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=20)
                after = request(url, "/api/qce/status")
                assert after["need_qr"] is False and after["job"]["done"] == 1, after
            finally:
                with contextlib.suppress(Exception):
                    request(url, "/api/qce/stop", {"reopen_qq": False}, timeout=12)

    # 2) Early launcher [Error] + crash aborts immediately (< 5s), NOT waiting 180s!
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-t7s3b-", dir="/tmp") as tmp, mock_service(deferred=True) as mock:
        root = Path(tmp).resolve()
        home, data, install = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        executable = build_fixture_process(root)
        plain_path = home / "Applications/QQ.app/Contents/MacOS/QQ"
        plain_path.write_bytes(executable)
        plain_path.chmod(0o700)
        launcher = install / "launcher-user.sh"
        launcher.write_text('#!/bin/sh\necho "[Error] Fatal QQ auth failure" >&2\nexit 1\n')
        launcher.chmod(0o700)
        opener = root / "open"
        opener.write_text('#!/bin/sh\nprintf "%s" "$1" > "${0}ed"\n')
        opener.chmod(0o700)
        plain = subprocess.Popen([str(plain_path), f"--data-dir={data}"])
        try:
            (root / "processes").write_text(str(plain.pid))
            # Deliberately NO KOKOMI_QCE_TEST_READY_ATTEMPTS override so default 180s timeout would hang if broken!
            env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port),
                   "KOKOMI_TEST_DATA_DIR": str(data)}
            with qce_backend(binary, home, data, env) as url:
                assert request(url, "/api/qce/config", {
                    "export_dir": str(mock.exports), "groups": ["910002"],
                    "auto_control": True, "auto_sync_qce": False,
                })["ok"]
                t0 = time.monotonic()
                assert request(url, "/api/qce/update", {"close_qq": True})["starting"] is True
                final = wait_for(lambda: (j if not (j := request(url, "/api/qce/status")["job"])["running"] else None), seconds=6)
                elapsed = time.monotonic() - t0
                assert elapsed < 5.0, f"Took too long to abort on launcher crash: {elapsed:.2f}s"
                assert final["phase"] == "error" and "Fatal QQ auth failure" in final["message"], final
                assert (root / "opened").read_text() == str(plain_path.parents[2])
        finally:
            terminate_fixture(plain, plain_path, data)
            plain.wait(timeout=3)
    print("PASS Slice 3 headless launcher live QR pipe, quick_login_uin -q, and fast early-crash abort")


def stop_qce_node_cleanup(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-t7s3c-", dir="/tmp") as tmp, socket.socket() as reserved:
        root = Path(tmp).resolve()
        reserved.bind(("127.0.0.1", 0))
        home, data, install = fixture(root)
        process_bytes = build_fixture_process(root)
        hosted = install / "QQNapCatRuntime.app/Contents/MacOS/QQ"
        hosted.parent.mkdir(parents=True)
        hosted.write_bytes(process_bytes)
        hosted.chmod(0o700)
        qce_node = install / "bin/node"
        qce_node.parent.mkdir(parents=True)
        qce_node.write_bytes(process_bytes)
        qce_node.chmod(0o700)
        ext_node = root / "ext/node"
        ext_node.parent.mkdir(parents=True)
        ext_node.write_bytes(process_bytes)
        ext_node.chmod(0o700)
        unrelated_node = root / "other/node"
        unrelated_node.parent.mkdir(parents=True)
        unrelated_node.write_bytes(process_bytes)
        unrelated_node.chmod(0o700)
        unrelated_sleep = root / "other/sleep_proc"
        unrelated_sleep.write_bytes(process_bytes)
        unrelated_sleep.chmod(0o700)

        unrel_node_proc = subprocess.Popen([str(unrelated_node), f"{root}/other/unrelated.js", f"--data-dir={data}"])
        unrel_sleep_proc = subprocess.Popen([str(unrelated_sleep), f"--data-dir={data}"])
        ext_qce_proc = None
        launcher = install / "launcher-user.sh"
        launcher.write_text(
            '#!/bin/sh\n'
            '"$PWD/bin/node" "$PWD/server.js" &\n'
            'echo "$!" > node.pid\n'
            'exec "$PWD/QQNapCatRuntime.app/Contents/MacOS/QQ" "--data-dir=$KOKOMI_TEST_DATA_DIR"\n'
        )
        launcher.chmod(0o700)
        try:
            (root / "processes").write_text(f"{unrel_node_proc.pid}\n{unrel_sleep_proc.pid}\n")
            env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(reserved.getsockname()[1]),
                   "KOKOMI_TEST_DATA_DIR": str(data)}
            with qce_backend(binary, home, data, env) as url:
                assert request(url, "/api/qce/config", {"auto_control": True})["ok"]
                # 1) Launcher-owned install/bin/node + QQNapCatRuntime
                assert request(url, "/api/qce/start", {"close_qq": True}).get("started")
                wait_for(lambda: (install / "node.pid").exists())
                child_node_pid = int((install / "node.pid").read_text().strip())
                assert request(url, "/api/qce/status")["injected_qq"] >= 2
                stop_res = request(url, "/api/qce/stop", {"reopen_qq": False}, timeout=12)
                assert stop_res.get("ok"), stop_res
                assert request(url, "/api/qce/status")["injected_qq"] == 0
                assert subprocess.run(["kill", "-0", str(child_node_pid)], capture_output=True).returncode != 0
                assert unrel_node_proc.poll() is None, "Unrelated node process must NOT be terminated!"
                assert unrel_sleep_proc.poll() is None, "Unrelated process must NOT be terminated!"

                # 2) External node process outside install dir whose args reference install dir
                ext_qce_proc = subprocess.Popen([str(ext_node), f"{install}/plugins/qce/server.js", f"--data-dir={data}"])
                (root / "processes").write_text(f"{ext_qce_proc.pid}\n{unrel_node_proc.pid}\n{unrel_sleep_proc.pid}\n")
                assert request(url, "/api/qce/status")["injected_qq"] == 1
                stop_res2 = request(url, "/api/qce/stop", {"reopen_qq": False}, timeout=12)
                assert stop_res2.get("ok"), stop_res2
                assert ext_qce_proc.wait(timeout=3) < 0
                assert request(url, "/api/qce/status")["injected_qq"] == 0
                assert unrel_node_proc.poll() is None, "Unrelated node process must NOT be terminated!"
                assert unrel_sleep_proc.poll() is None, "Unrelated process must NOT be terminated!"
        finally:
            for proc, exe in ((ext_qce_proc, ext_node), (unrel_node_proc, unrelated_node), (unrel_sleep_proc, unrelated_sleep)):
                if proc is not None:
                    terminate_fixture(proc, exe, data)
                    proc.wait(timeout=3)
    print("PASS Slice 3 StopQce cleans QCE-owned node processes while leaving unrelated processes alive")


def resources_storage_governance(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-t7s3d-", dir="/tmp") as tmp:
        root = Path(tmp).resolve()
        home, data, _ = fixture(root)
        res_dir = home / ".qq-chat-exporter/resources"
        res_dir.mkdir(parents=True)
        jsonl = home / ".qq-chat-exporter/resources.jsonl"
        line = b'{"msg":"synthetic-resource-log-entry-0123456789abcdef0123456789abcdef0123456789"}\n'
        with jsonl.open("wb") as f:
            for _ in range((51 * 1024 * 1024) // len(line) + 1):
                f.write(line)
            f.write(b'{"tail":"marker-1"}\n{"tail":"marker-2"}\n')
        env = {"KOKOMI_QCE_TEST_ROOT": str(root)}
        with qce_backend(binary, home, data, env) as url:
            st = request(url, "/api/qce/status")
            hl = request(url, "/api/sync_health")
            for payload in (st, hl):
                assert payload["resources_jsonl_warn"] is True, payload
                assert payload["resources_jsonl_bytes"] > 50 * 1024 * 1024, payload
                assert payload["resources_dir_files"] == 0 and payload["resources_dir_bytes"] == 0, payload
                assert payload["resources_dir_warn"] is False, payload
            assert any("resources.jsonl" in w for w in hl["warnings"]), hl["warnings"]

            stray = res_dir / "stray.png"
            stray.write_bytes(b"stray")
            st_stray = request(url, "/api/qce/status")
            assert st_stray["resources_dir_files"] == 1 and st_stray["resources_dir_bytes"] == 5 and st_stray["resources_dir_warn"] is True, st_stray
            stray.unlink()

            trim = request(url, "/api/qce/trim_resources_log", {})
            assert trim.get("ok") and trim.get("trimmed") is True, trim
            assert trim["after_bytes"] <= 10 * 1024 * 1024 and trim["after_bytes"] < trim["before_bytes"], trim
            assert trim["resources_dir_files"] == 0 and trim["resources_dir_bytes"] == 0, trim
            assert not (home / ".qq-chat-exporter/resources.jsonl.bak").exists()
            text = jsonl.read_text(encoding="utf-8")
            assert text.splitlines()[-2:] == ['{"tail":"marker-1"}', '{"tail":"marker-2"}'], text[-120:]

            st2 = request(url, "/api/qce/status")
            hl2 = request(url, "/api/sync_health")
            assert st2["resources_jsonl_warn"] is False and hl2["resources_jsonl_warn"] is False
    print("PASS Slice 3 resources/ 0 B enforcement, resources.jsonl >50MB warning, and safe tail trim")


def recleanse_partial_range_and_ownerless_rows_preserved(binary):
    from library import png
    m_ancient = "45000000000000000000000000000001"
    m_recent = "45000000000000000000000000000002"
    m_time0 = "45000000000000000000000000000003"
    m_v1_matched = "45000000000000000000000000000004"
    m_v1_other = "45000000000000000000000000000005"

    with tempfile.TemporaryDirectory(prefix="kokomi-qce-t10-item6-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, _ = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        pic = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ/nt_qq_i6/nt_data/Pic/2026-06/Ori"
        pic.mkdir(parents=True)
        for m in (m_ancient, m_recent, m_time0, m_v1_matched, m_v1_other):
            png(pic / f"{m}.png", {"Software": "NovelAI", "Description": f"i6-{m}"})

        now = int(time.time())
        tsv_path = data / "image_sources.tsv"
        tsv_path.write_text("\n".join([
            "#md5\tqq\tgroup\ttime\tkind\tactor\tmsg_id\tfile_size\tfile_ext\tself_uin\telem_path",
            f"{m_ancient}\t910071\t910002\t{now - 150 * 86400}\td\t0\tmsg-ancient\t0\t\t910001\te0",
            f"{m_recent}\t910099\t910002\t{now - 10 * 86400}\td\t0\tmsg-recent\t0\t\t910001\te0",
            f"{m_time0}\t910072\t910002\t0\td\t0\tmsg-time0-unreached\t0\t\t910001\te0",
            f"{m_v1_matched}\t910099\t910002\t0\td\t0\tmsg-recent/e1",
            f"{m_v1_other}\t910088\t910002\t{now - 5 * 86400}\td\t0\tmsg-other-acct-only",
        ]) + "\n", encoding="utf-8")

        chunk_counter = [0]

        def on_task_poll(task):
            if task["polls"] == 1:
                return {"success": True, "data": {"status": "running", "progress": 40}}
            chunk_counter[0] += 1
            export = task["export"]
            end_t = int(export["filter"]["endTime"])
            if chunk_counter[0] == 1:
                fpath = Path(export["options"]["outputDir"]) / f"group_910002_{end_t}_c1.json"
                fpath.write_text(json.dumps({
                    "chatInfo": {"selfUin": "910001", "groupCode": "910002"},
                    "messages": [{
                        "id": "msg-recent",
                        "timestamp": now - 10 * 86400,
                        "sender": {"uin": "910010", "name": "TrueSender", "nickname": "TrueSender"},
                        "content": {"elements": [
                            {"type": "image", "data": {"md5": m_recent, "filename": m_recent + ".png"}},
                            {"type": "image", "data": {"md5": m_v1_matched, "filename": m_v1_matched + ".png"}},
                        ]},
                    }],
                }), encoding="utf-8")
                return {"success": True, "data": {"status": "completed", "messageCount": 1, "filePath": str(fpath)}}
            # Next 3 chunks cover >= 90 days with 0 messages -> HTTP 90-day pause (partial range!)
            return {"success": True, "data": {"status": "completed", "messageCount": 0, "filePath": ""}}

        mock.on_task_poll = on_task_poll
        env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
        with qce_backend(binary, home, data, env) as url:
            assert request(url, "/api/qce/config", {
                "export_dir": str(mock.exports), "groups": ["910002"], "new_group_days": 30, "auto_sync_qce": False,
            })["ok"]
            assert request(url, "/api/qce/update", {"mode": "recleanse", "groups": ["910002"]})["ok"]
            wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=25)
            job = request(url, "/api/qce/status")["job"]
            assert job["done"] == 1 and job["failed"] == 0, job

        rows_by_md5 = {}
        for ln in tsv_path.read_text(encoding="utf-8").splitlines():
            if not ln or ln.startswith("#"):
                continue
            cols = ln.split("\t")
            rows_by_md5.setdefault(cols[0], []).append(cols)

        assert rows_by_md5.get(m_recent) and rows_by_md5[m_recent][0][1] == "910010", rows_by_md5
        assert rows_by_md5.get(m_v1_matched) and rows_by_md5[m_v1_matched][0][1] == "910010", rows_by_md5
        assert rows_by_md5.get(m_ancient) and rows_by_md5[m_ancient][0][1] == "910071", (
            f"Older row before 90-day HTTP empty pause was wiped! {rows_by_md5}"
        )
        assert rows_by_md5.get(m_time0) and rows_by_md5[m_time0][0][1] == "910072", (
            f"time==0 row unvisited during partial recleanse was wiped! {rows_by_md5}"
        )
        assert rows_by_md5.get(m_v1_other) and rows_by_md5[m_v1_other][0][1] == "910088", (
            f"Unmatched ownerless self_uin==0 row inside window was falsely deleted! {rows_by_md5}"
        )
    print("PASS Item 6 HTTP 90-day pause partial recleanse preserves older history and unmatched self_uin==0 rows")


def recleanse_qq_map_pending_prune_recovery(binary):
    import stat as _stat
    from library import png
    m_gone = "46000000000000000000000000000001"
    m_keep = "46000000000000000000000000000002"

    with tempfile.TemporaryDirectory(prefix="kokomi-qce-t10-item7-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, _ = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        pic = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ/nt_qq_i7/nt_data/Pic/2026-06/Ori"
        pic.mkdir(parents=True)
        for m in (m_gone, m_keep):
            png(pic / f"{m}.png", {"Software": "NovelAI", "Description": f"i7-{m}"})

        now = int(time.time())
        tsv_path = data / "image_sources.tsv"
        tsv_path.write_text("\n".join([
            "#md5\tqq\tgroup\ttime\tkind\tactor\tmsg_id\tfile_size\tfile_ext\tself_uin\telem_path",
            f"{m_gone}\t910099\t910002\t{now - 120}\td\t0\tmsg-gone\t0\t\t910001\te0",
            f"{m_keep}\t910099\t910002\t{now - 90}\td\t0\tmsg-keep\t0\t\t910001\te0",
        ]) + "\n", encoding="utf-8")

        qq_map_path = data / "qq_map.json"
        qq_map_path.write_text(json.dumps({
            m_gone: "910099",
            m_keep: "910099",
            "manual_keep.png": "910055",
        }), encoding="utf-8")

        def on_task_poll(task):
            if task["polls"] == 1:
                return {"success": True, "data": {"status": "running", "progress": 50}}
            export = task["export"]
            start_t = int(export["filter"].get("startTime", 0))
            end_t = int(export["filter"]["endTime"])
            if end_t < now - 86400:
                return {"success": True, "data": {"status": "failed", "error": "result=2004000"}}
            fpath = Path(export["options"]["outputDir"]) / f"group_910002_{end_t}_{start_t}_{task['id']}.json"
            fpath.write_text(json.dumps({
                "chatInfo": {"selfUin": "910001", "groupCode": "910002"},
                "messages": [{
                    "id": "msg-keep",
                    "timestamp": now - 90,
                    "sender": {"uin": "910010", "name": "TrueSender", "nickname": "TrueSender"},
                    "content": {"elements": [{"type": "image", "data": {"md5": m_keep, "filename": m_keep + ".png"}}]},
                }],
            }), encoding="utf-8")
            return {"success": True, "data": {"status": "completed", "messageCount": 1, "filePath": str(fpath)}}

        mock.on_task_poll = on_task_poll
        env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
        with qce_backend(binary, home, data, env) as url:
            assert request(url, "/api/qce/config", {
                "export_dir": str(mock.exports), "groups": ["910002"], "new_group_days": 30, "auto_sync_qce": False,
            })["ok"]

            orig_mode = _stat.S_IMODE(qq_map_path.stat().st_mode)
            qq_map_path.chmod(0)
            try:
                assert request(url, "/api/qce/update", {"mode": "recleanse", "groups": ["910002"]})["ok"]
                wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=25)
                job1 = request(url, "/api/qce/status")["job"]
                assert job1["failed"] == 1, job1
                assert (data / "qq_map_pending_prune.txt").exists(), "Pending prune list must persist when qq_map write fails!"
            finally:
                qq_map_path.chmod(orig_mode)

            # Retry recleanse after qq_map.json becomes writable again
            assert request(url, "/api/qce/update", {"mode": "recleanse", "groups": ["910002"]})["ok"]
            wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=25)
            job2 = request(url, "/api/qce/status")["job"]
            assert job2["done"] == 1 and job2["failed"] == 0, job2

            assert not (data / "qq_map_pending_prune.txt").exists(), "Pending prune file must be removed after qq_map succeeds!"
            rebuilt = json.loads(qq_map_path.read_text(encoding="utf-8-sig"))
            assert m_gone not in rebuilt, f"Stale m_gone leaked into qq_map.json on retry! {rebuilt}"
            assert rebuilt.get(m_keep) == "910010" and rebuilt.get("manual_keep.png") == "910055", rebuilt
    print("PASS Item 7 recleanse qq_map write failure recovery via qq_map_pending_prune.txt")


def batch_chunk_reuses_source_import_keys(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-t10-item14-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, _ = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        (data / "image_sources.tsv").write_text(
            "#md5\tqq\tgroup\ttime\tkind\tactor\tmsg_id\n"
            "47000000000000000000000000000001\t910011\t910002\t1700000001\td\t0\tseed-1\n",
            encoding="utf-8",
        )

        chunk_no = [0]

        def on_task_poll(task):
            if task["polls"] == 1:
                return {"success": True, "data": {"status": "running", "progress": 50}}
            chunk_no[0] += 1
            if chunk_no[0] > 3:
                return {"success": True, "data": {"status": "failed", "error": "result=2004000"}}
            export = task["export"]
            end_t = int(export["filter"]["endTime"])
            md5_x = f"4700000000000000000000000000010{chunk_no[0]}"
            fpath = Path(export["options"]["outputDir"]) / f"group_910002_{end_t}_c{chunk_no[0]}.json"
            fpath.write_text(json.dumps({
                "chatInfo": {"selfUin": "910001", "groupCode": "910002"},
                "messages": [{
                    "id": f"chunk-msg-{chunk_no[0]}",
                    "timestamp": end_t - 60,
                    "sender": {"uin": "910012", "name": "S", "nickname": "S"},
                    "content": {"elements": [{"type": "image", "data": {"md5": md5_x, "filename": md5_x + ".png"}}]},
                }],
            }), encoding="utf-8")
            return {"success": True, "data": {"status": "completed", "messageCount": 1, "filePath": str(fpath)}}

        mock.on_task_poll = on_task_poll
        env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
        with qce_backend(binary, home, data, env) as url:
            assert request(url, "/api/qce/config", {
                "export_dir": str(mock.exports), "groups": ["910002"], "new_group_days": 80, "auto_sync_qce": False,
            })["ok"]
            assert request(url, "/api/sync_qce_now", {})["ok"]
            log_path = data / "运行日志.log"
            off1 = len(log_path.read_text(encoding="utf-8-sig"))
            assert request(url, "/api/qce/update", {"mode": "backfill"})["ok"]
            wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=45)
            seg1 = log_path.read_text(encoding="utf-8-sig")[off1:]
            loads_in_batch = seg1.count("图片来源去重键已载入：")
            assert loads_in_batch == 1, f"Expected _srcKeys reused across 3 batch chunks (1 load), got {loads_in_batch}:\n{seg1}"

            # Drop an extra standalone export and sync -> verifies EndQceQqMapBatch() released _srcKeys!
            off2 = len(log_path.read_text(encoding="utf-8-sig"))
            extra = mock.exports / "group_manual_910002_20260601_1.json"
            m_extra = "47000000000000000000000000000201"
            extra.write_text(json.dumps({
                "chatInfo": {"selfUin": "910001", "groupCode": "910002"},
                "messages": [{
                    "id": "extra-msg-1", "timestamp": int(time.time()) - 10,
                    "sender": {"uin": "910012", "name": "S", "nickname": "S"},
                    "content": {"elements": [{"type": "image", "data": {"md5": m_extra, "filename": m_extra + ".png"}}]},
                }],
            }), encoding="utf-8")
            past = time.time() - 30
            os.utime(extra, (past, past))
            sync_res = request(url, "/api/sync_qce_now", {})
            assert sync_res["ok"] and sync_res["files"] == 1, sync_res
            seg2 = log_path.read_text(encoding="utf-8-sig")[off2:]
            assert seg2.count("图片来源去重键已载入：") == 1, f"Expected EndQceQqMapBatch to release _srcKeys:\n{seg2}"
    print("PASS Item 14 multi-chunk batch reuses _srcKeys and EndQceQqMapBatch releases keys")


def cross_account_config_and_export_identity_binding(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-t10-item8-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, _ = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        mock.groups_by_uin["910001"] = [{"groupCode": "910002", "groupName": "Acct1Group"}]
        mock.groups_by_uin["910099"] = [{"groupCode": "910002", "groupName": "Acct99Group"}]
        env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
        with qce_backend(binary, home, data, env) as url:
            # 1) /api/qce/groups returns account_uin matching effective account
            mock.self_uin = "910001"
            grps = request(url, "/api/qce/groups")
            assert grps.get("account_uin") == "910001" and grps.get("self_uin") == "910001", grps

            # 2) Save /api/qce/config while QCE switched to 910099 MUST be rejected when account_uin == "910001"
            mock.self_uin = "910099"
            bad_save = request(url, "/api/qce/config", {
                "export_dir": str(mock.exports), "groups": ["910002"], "account_uin": "910001", "auto_sync_qce": False,
            })
            assert "error" in bad_save, f"Cross-account save should be rejected: {bad_save}"
            cfg_now = json.loads((data / "tiefsee_filter_config.json").read_text(encoding="utf-8-sig"))
            assert "910099" not in (cfg_now.get("qce_accounts") or {}), cfg_now

            # 3) Start /api/qce/update with mismatched expected_account_uin MUST be rejected
            bad_upd = request(url, "/api/qce/update", {"expected_account_uin": "910001", "groups": ["910002"]})
            assert "error" in bad_upd, f"Cross-account update should be rejected: {bad_upd}"

            # 4) Configure legitimately under 910001, then switch QCE account mid-export during chunk poll
            mock.self_uin = "910001"
            assert request(url, "/api/qce/config", {
                "export_dir": str(mock.exports), "groups": ["910002"], "account_uin": "910001",
                "new_group_days": 30, "auto_sync_qce": False,
            })["ok"]

            def on_task_poll(task):
                if task["polls"] == 1:
                    return {"success": True, "data": {"status": "running", "progress": 20}}
                # Account switches mid-export right as chunk finishes -> CommitChunkCompletion must abort!
                mock.self_uin = "910099"
                export = task["export"]
                end_t = int(export["filter"]["endTime"])
                m_bad = "48000000000000000000000000000001"
                fpath = Path(export["options"]["outputDir"]) / f"group_910002_{end_t}_{task['id']}.json"
                fpath.write_text(json.dumps({
                    "chatInfo": {"selfUin": "910099", "groupCode": "910002"},
                    "messages": [{
                        "id": "mid-switch-msg", "timestamp": end_t - 30,
                        "sender": {"uin": "910015", "name": "OtherAcct", "nickname": "OtherAcct"},
                        "content": {"elements": [{"type": "image", "data": {"md5": m_bad, "filename": m_bad + ".png"}}]},
                    }],
                }), encoding="utf-8")
                return {"success": True, "data": {"status": "completed", "messageCount": 1, "filePath": str(fpath)}}

            mock.on_task_poll = on_task_poll
            assert request(url, "/api/qce/update", {"mode": "incremental", "expected_account_uin": "910001"})["ok"]
            wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=25)
            job = request(url, "/api/qce/status")["job"]
            assert job["failed"] == 1 and job["done"] == 0, job
            tsv_now = (data / "image_sources.tsv").read_text(encoding="utf-8") if (data / "image_sources.tsv").exists() else ""
            assert "mid-switch-msg" not in tsv_now, f"Switched account chunk must NOT commit to TSV: {tsv_now}"
            st_file = data / "qce_export_state.json"
            if st_file.exists():
                st_data = json.loads(st_file.read_text(encoding="utf-8-sig"))
                entry = ((st_data.get("accounts") or {}).get("910001", {}).get("groups") or {}).get("910002", {})
                assert entry.get("earliest_done", 0) == 0 and entry.get("latest_done", 0) == 0 and entry.get("messages", 0) == 0 and entry.get("last_error"), st_data
    print("PASS Item 8 cross-account config rejection, expected_account_uin guard, and mid-export switch abort")


def claim_unclaimed_and_merge_aliases_concurrent_safe(binary):
    import threading
    from urllib.request import Request as _Req, urlopen as _urlopen
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-t10-item9-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, _ = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        now = int(time.time())
        mock.groups_by_uin["910001"] = [
            {"groupCode": "910002", "groupName": "GroupTwo"},
            {"groupCode": "910003", "groupName": "GroupThreeUnclaimed"},
        ]
        # Pre-seed an unclaimed legacy group (910003) that GetQceGroupsForUi will claim on arrival
        (data / "qce_export_state.json").write_text(json.dumps({
            "version": 2,
            "last_self_uin": "910001",
            "accounts": {"910001": {"groups": {}, "friends": {}}},
            "unclaimed": {"groups": {"910003": {
                "name": "GroupThreeUnclaimed",
                "earliest_done": now - 86400,
                "latest_done": now - 3600,
                "last_end": now - 3600,
                "history_complete": False,
                "history_complete_verified": False,
                "messages": 5,
            }}, "friends": {}},
        }), encoding="utf-8")

        friends_entered = threading.Event()
        friends_release = threading.Event()
        hold_friends = [True]

        def on_get(path, _headers):
            if path == "/api/friends" and hold_friends[0]:
                hold_friends[0] = False
                friends_entered.set()
                friends_release.wait(timeout=15)
            return None

        mock.on_get = on_get
        env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
        with qce_backend(binary, home, data, env) as url:
            assert request(url, "/api/qce/config", {
                "export_dir": str(mock.exports), "groups": ["910002"], "new_group_days": 30, "auto_sync_qce": False,
            })["ok"]

            ui_res = {}
            def fetch_ui_groups():
                req = _Req(url + "/api/qce/groups?include_friends=1")
                with _urlopen(req, timeout=20) as resp:
                    ui_res["data"] = json.loads(resp.read())

            t_ui = threading.Thread(target=fetch_ui_groups)
            t_ui.start()
            assert friends_entered.wait(timeout=10), "GetQceGroupsForUi did not enter FetchQceFriends"

            # While GetQceGroupsForUi is paused mid-network (holding pre-network stateAll), run update for 910002
            assert request(url, "/api/qce/update", {"groups": ["910002"]})["ok"]
            wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=20)
            st_mid = json.loads((data / "qce_export_state.json").read_text(encoding="utf-8-sig"))
            assert "910002" in st_mid["accounts"]["910001"]["groups"], st_mid

            # Now release /api/friends so GetQceGroupsForUi enters ClaimUnclaimedAndMergeAliases
            friends_release.set()
            t_ui.join(timeout=15)
            assert "data" in ui_res, ui_res

            st_after = json.loads((data / "qce_export_state.json").read_text(encoding="utf-8-sig"))
            acct_groups = st_after["accounts"]["910001"]["groups"]
            assert "910003" in acct_groups, f"Unclaimed 910003 should be claimed: {st_after}"
            assert "910002" in acct_groups, f"Concurrent 910002 checkpoint overwritten by stale UI snapshot! {st_after}"
    print("PASS Item 9 ClaimUnclaimedAndMergeAliases reloads fresh state under _qceStateLock without clobbering concurrent checkpoints")


def item10_empty_payload_missing_seq_backfill_and_finite_2004000(binary):
    from library import png
    m_older = "49000000000000000000000000000001"
    m_http = "49000000000000000000000000000002"
    m_bf = "49000000000000000000000000000003"

    # 10a) Empty {"messages":[{}]} with messageCount=1 MUST fail chunk instead of marking synced/complete
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-t10-10a-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, _ = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()

        def poll_empty_msg_obj(task):
            if task["polls"] == 1:
                return {"success": True, "data": {"status": "running", "progress": 50}}
            exp = task["export"]
            fpath = Path(exp["options"]["outputDir"]) / f"empty_obj_{task['id']}.json"
            fpath.write_text(json.dumps({
                "chatInfo": {"selfUin": "910001", "groupCode": "910002"},
                "messages": [{}],
            }), encoding="utf-8")
            return {"success": True, "data": {"status": "completed", "messageCount": 1, "filePath": str(fpath)}}

        mock.on_task_poll = poll_empty_msg_obj
        env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
        with qce_backend(binary, home, data, env) as url:
            assert request(url, "/api/qce/config", {
                "export_dir": str(mock.exports), "groups": ["910002"], "new_group_days": 30, "auto_sync_qce": False,
            })["ok"]
            assert request(url, "/api/qce/update", {})["ok"]
            wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=25)
            job = request(url, "/api/qce/status")["job"]
            assert job["failed"] == 1 and job["done"] == 0, f"10a expected failed chunk on empty messages:[{{}}]: {job}"
            st_file = data / "qce_export_state.json"
            if st_file.exists():
                st_data = json.loads(st_file.read_text(encoding="utf-8-sig"))
                g = ((st_data.get("accounts") or {}).get("910001", {}).get("groups") or {}).get("910002", {})
                assert g.get("history_complete") is not True and g.get("earliest_done", 0) == 0, st_data

    # 10b) Bridge group page with MinSeq <= 0 MUST probe via msgId OR fall back to Tier 1 HTTP (never HitNoMoreFloor!)
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-t10-10b-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, install = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        pic = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ/nt_qq_10b/nt_data/Pic/2026-06/Ori"
        pic.mkdir(parents=True)
        png(pic / f"{m_older}.png", {"Software": "NovelAI", "Description": "10b-older"})
        png(pic / f"{m_http}.png", {"Software": "NovelAI", "Description": "10b-http"})

        now = int(time.time())
        tier1_called = [0]

        def poll_fallback(task):
            if task["polls"] == 1:
                return {"success": True, "data": {"status": "running", "progress": 50}}
            tier1_called[0] += 1
            exp = task["export"]
            end_t = int(exp["filter"]["endTime"])
            if end_t < now - 7 * 86400:
                return {"success": True, "data": {"status": "failed", "error": "result=2004000"}}
            out = Path(exp["options"]["outputDir"]) / f"fb_10b_{task['id']}.json"
            out.write_text(json.dumps({
                "chatInfo": {"type": "group", "peerUid": "910002", "selfUin": "910001"},
                "messages": [{
                    "id": "m-http-10b", "timestamp": now - 100,
                    "sender": {"uin": "910022", "nickname": "HttpSender"},
                    "content": {"elements": [{"type": "image", "data": {"md5": m_http, "filename": m_http + ".png"}}]},
                }],
            }), encoding="utf-8")
            return {"success": True, "data": {"status": "completed", "messageCount": 1, "filePath": str(out)}}

        mock.on_task_poll = poll_fallback
        probe_mode = ["succeed"]

        def on_rpc(method, params, _calls):
            if method.endswith("getAioFirstViewLatestMsgs"):
                return {"result": 0, "msgList": [{
                    "msgId": "m-no-seq", "msgSeq": "0", "msgTime": str(now - 60),
                    "senderUin": "910010", "sendNickName": "NoSeqSender", "elements": [],
                }]}
            if method.endswith("getMsgsIncludeSelf"):
                if probe_mode[0] == "succeed":
                    return {"result": 0, "msgList": [{
                        "msgId": "m-older-seq", "msgSeq": "50", "msgTime": str(now - 300),
                        "senderUin": "910011", "sendNickName": "OlderSender",
                        "elements": [{"picElement": {"md5HexStr": m_older, "fileName": m_older + ".png"}}],
                    }]}
                return {"result": -1, "errMsg": "Method not found"}
            if method.endswith("getMsgsBySeqAndCount"):
                return {"result": 2004000, "errMsg": "no any more msg", "msgList": []}
            return {"result": 0, "msgList": []}

        with mock_bridge(install) as bridge:
            bridge.on_rpc = on_rpc
            (root / "processes").write_text(f"{bridge.bridge_pid}\n")
            env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
            with qce_backend(binary, home, data, env) as url:
                # 10b-1: Probe succeeds -> recovers m_older via getMsgsIncludeSelf!
                assert request(url, "/api/qce/config", {
                    "export_dir": str(mock.exports), "groups": ["910002"], "new_group_days": 30, "auto_sync_qce": False,
                })["ok"]
                assert request(url, "/api/qce/update", {"mode": "backfill"})["ok"]
                wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=25)
                tsv_1 = (data / "image_sources.tsv").read_text(encoding="utf-8") if (data / "image_sources.tsv").exists() else ""
                assert m_older in tsv_1, f"10b-1 missing-msgSeq first page skipped TryProbeAcrossSeqGapViaMsgId! {tsv_1}"

                # 10b-2: Probe unsupported on 910003 -> throws BridgeDropException -> triggers Tier 1 HTTP fallback (NOT false history_complete!)
                probe_mode[0] = "unsupported"
                assert request(url, "/api/qce/config", {
                    "export_dir": str(mock.exports), "groups": ["910003"], "new_group_days": 30, "auto_sync_qce": False,
                })["ok"]
                assert request(url, "/api/qce/update", {"mode": "backfill"})["ok"]
                wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=25)
                assert tier1_called[0] >= 1, "10b-2 missing-msgSeq without probe must throw BridgeDropException and fall back to HTTP!"

    # 10c & 10d) isBackfill desiredFloor=0 (past new_group_days=7) AND finite window 2004000 stays history_complete=false
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-t10-10cd-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, _ = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        now = int(time.time())
        seen_starts = []
        mode_10 = ["finite_2004000"]

        def poll_10cd(task):
            if task["polls"] == 1:
                return {"success": True, "data": {"status": "running", "progress": 50}}
            exp = task["export"]
            st_t = int(exp["filter"].get("startTime", 0))
            end_t = int(exp["filter"]["endTime"])
            seen_starts.append(st_t)
            if mode_10[0] == "finite_2004000":
                return {"success": True, "data": {"status": "failed", "error": "result=2004000"}}
            # backfill: pull older than 7 days cleanly!
            if end_t < now - 45 * 86400:
                return {"success": True, "data": {"status": "failed", "error": "result=2004000"}}
            fpath = Path(exp["options"]["outputDir"]) / f"bf_{end_t}_{task['id']}.json"
            fpath.write_text(json.dumps({
                "chatInfo": {"selfUin": "910001", "groupCode": "910002"},
                "messages": [{
                    "id": f"bf-{end_t}", "timestamp": end_t - 3600,
                    "sender": {"uin": "910010", "nickname": "S"},
                    "content": {"elements": [{"type": "image", "data": {"md5": m_bf, "filename": m_bf + ".png"}}]},
                }],
            }), encoding="utf-8")
            return {"success": True, "data": {"status": "completed", "messageCount": 1, "filePath": str(fpath)}}

        mock.on_task_poll = poll_10cd
        env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
        with qce_backend(binary, home, data, env) as url:
            assert request(url, "/api/qce/config", {
                "export_dir": str(mock.exports), "groups": ["910002"], "new_group_days": 7, "auto_sync_qce": False,
            })["ok"]
            # 10d) Normal incremental (finite 7-day window, rangeStart > 0) hitting 2004000 MUST be skipped & NOT history_complete!
            assert request(url, "/api/qce/update", {})["ok"]
            wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=25)
            job_d = request(url, "/api/qce/status")["job"]
            assert job_d["results"][0]["status"] == "skipped", job_d
            st_d = json.loads((data / "qce_export_state.json").read_text(encoding="utf-8-sig")) if (data / "qce_export_state.json").exists() else {}
            g_d = ((st_d.get("accounts") or {}).get("910001", {}).get("groups") or {}).get("910002", {})
            assert g_d.get("history_complete") is not True, f"10d finite window 2004000 falsely set history_complete=true! {st_d}"

            # 10c) Backfill on never-exported group with new_group_days=7 MUST set desiredFloor=0 (pull > 7 days!)
            mode_10[0] = "backfill"
            seen_starts.clear()
            assert request(url, "/api/qce/update", {"mode": "backfill"})["ok"]
            wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=25)
            assert any(s < now - 20 * 86400 for s in seen_starts), f"10c backfill stopped at new_group_days=7: {seen_starts}"
    print("PASS Item 10 empty messages:[{}], Bridge MinSeq<=0, backfill desiredFloor=0, and finite 2004000 guards")


def item11_getmultimsg_non_ratelimit_error_triggers_fallback(binary):
    from library import png
    m_fwd = "49100000000000000000000000000001"
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-t10-item11-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, install = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        pic = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ/nt_qq_11/nt_data/Pic/2026-06/Ori"
        pic.mkdir(parents=True)
        png(pic / f"{m_fwd}.png", {"Software": "NovelAI", "Description": "item11-fwd"})

        t_msg = int(time.time()) - 900
        tier1_calls = [0]

        def poll_t1(task):
            if task["polls"] == 1:
                return {"success": True, "data": {"status": "running", "progress": 50}}
            tier1_calls[0] += 1
            exp = task["export"]
            out = Path(exp["options"]["outputDir"]) / f"item11_{task['id']}.json"
            out.write_text(json.dumps({
                "chatInfo": {"type": "group", "peerUid": "910002", "selfUin": "910001"},
                "messages": [{
                    "id": "m-fwd-root", "timestamp": t_msg,
                    "sender": {"uin": "910010", "nickname": "FwdSender"},
                    "content": {"elements": [{"type": "forward", "data": {"messages": [{
                        "id": "m-fwd-inner", "timestamp": t_msg - 30,
                        "sender": {"uin": "910031", "nickname": "TrueInner"},
                        "content": {"elements": [{"type": "image", "data": {"md5": m_fwd, "filename": m_fwd + ".png"}}]},
                    }]}}]},
                }],
            }), encoding="utf-8")
            return {"success": True, "data": {"status": "completed", "messageCount": 1, "filePath": str(out)}}

        mock.on_task_poll = poll_t1

        def on_rpc(method, params, _calls):
            if method.endswith("getAioFirstViewLatestMsgs"):
                return {"result": 0, "msgList": [{
                    "msgId": "m-fwd-root", "msgSeq": "10", "msgTime": str(t_msg),
                    "senderUin": "910010", "sendNickName": "FwdSender",
                    "elements": [{"multiForwardMsgElement": {"resId": "res-err", "fileName": "fwd.xml"}}],
                }]}
            if method.endswith("getMultiMsg"):
                # Non-rate-limit RPC error (not 2004007 and not HTTP 500) -> MUST still throw BridgeDropException!
                return {"result": 100500, "errMsg": "unexpected forward storage failure"}
            return {"result": 0, "msgList": []}

        with mock_bridge(install) as bridge:
            bridge.on_rpc = on_rpc
            (root / "processes").write_text(f"{bridge.bridge_pid}\n")
            env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
            with qce_backend(binary, home, data, env) as url:
                assert request(url, "/api/qce/config", {
                    "export_dir": str(mock.exports), "groups": ["910002"], "new_group_days": 30, "auto_sync_qce": False,
                })["ok"]
                assert request(url, "/api/qce/update", {})["ok"]
                wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=25)
                assert tier1_calls[0] >= 1, "getMultiMsg non-rate-limit error should drop Bridge and trigger HTTP fallback!"
                tsv = (data / "image_sources.tsv").read_text(encoding="utf-8") if (data / "image_sources.tsv").exists() else ""
                assert m_fwd in tsv and "910031" in tsv, tsv

                # Also verify Bridge RPC ok=False wrapper on getMultiMsg drops Bridge cleanly to HTTP fallback
                calls_before_ok_false = tier1_calls[0]
                bridge.on_rpc = lambda m, p, c: (
                    {"result": 0, "msgList": [{
                        "msgId": "m-fwd-root-2", "msgSeq": "11", "msgTime": str(t_msg + 60),
                        "senderUin": "910010", "sendNickName": "FwdSender",
                        "elements": [{"multiForwardMsgElement": {"resId": "res-err-2", "fileName": "fwd2.xml"}}],
                    }]} if m.endswith("getAioFirstViewLatestMsgs")
                    else ((200, {"ok": False, "error": "broken forward rpc error"}) if m.endswith("getMultiMsg") else {"result": 0, "msgList": []})
                )
                assert request(url, "/api/qce/config", {
                    "export_dir": str(mock.exports), "groups": ["910003"], "new_group_days": 30, "auto_sync_qce": False,
                })["ok"]
                assert request(url, "/api/qce/update", {})["ok"]
                wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=25)
                assert tier1_calls[0] > calls_before_ok_false, "getMultiMsg ok=False RPC error must also drop Bridge!"
    print("PASS Item 11 getMultiMsg non-rate-limit failure throws BridgeDropException and triggers HTTP fallback")


def item12_13_15_symlink_toctou_log_redaction_and_unavailable_status(binary):
    # Item 12a: resources.jsonl symlink inside root MUST NOT follow symlink target or overwrite it!
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-t10-i12a-", dir="/tmp") as tmp:
        root = Path(tmp).resolve()
        home, data, _ = fixture(root)
        qce_dir = home / ".qq-chat-exporter"
        qce_dir.mkdir(parents=True, exist_ok=True)
        target_file = qce_dir / "important_target.txt"
        secret_bytes = b"DO_NOT_OVERWRITE_SECRET_CONTENT\n" * 64
        target_file.write_bytes(secret_bytes)
        jsonl_link = qce_dir / "resources.jsonl"
        jsonl_link.symlink_to(target_file)
        env = {"KOKOMI_QCE_TEST_ROOT": str(root)}
        with qce_backend(binary, home, data, env) as url:
            res = request(url, "/api/qce/trim_resources_log", {"clear": True})
            assert res.get("error") and "符号链接" in res["error"], f"12a expected symlink error: {res}"
            assert jsonl_link.is_symlink(), "12a symlink entry itself must not be overwritten!"
            assert target_file.read_bytes() == secret_bytes, "12a symlink target was corrupted!"

    # Item 12b: ~/.qq-chat-exporter base dir itself as symlink MUST NOT be followed/trimmed!
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-t10-i12b-", dir="/tmp") as tmp:
        root = Path(tmp).resolve()
        home, data, _ = fixture(root)
        shutil.rmtree(home / ".qq-chat-exporter", ignore_errors=True)
        real_dir = home / "real_qce_dir"
        real_dir.mkdir(parents=True)
        real_jsonl = real_dir / "resources.jsonl"
        orig_bytes = b'{"keep":"real-dir-data"}\n'
        real_jsonl.write_bytes(orig_bytes)
        (home / ".qq-chat-exporter").symlink_to(real_dir)
        env = {"KOKOMI_QCE_TEST_ROOT": str(root)}
        with qce_backend(binary, home, data, env) as url:
            res = request(url, "/api/qce/trim_resources_log", {"clear": True})
            assert res.get("error") and "符号链接" in res["error"], f"12b expected base-dir symlink error: {res}"
            assert real_jsonl.read_bytes() == orig_bytes, "12b real target file behind symlink dir was modified!"

    # Item 13 (macOS log redaction) + Item 15 ('unavailable' status vs quiet 'skipped'):
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-t10-i13-15-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, install = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        mock.groups_by_uin["910001"] = [{"groupCode": "910002", "groupName": "SYNTHETIC_SECRET_GROUP_991"}]
        now = int(time.time())
        (data / "qce_export_state.json").write_text(json.dumps({
            "version": 2, "last_self_uin": "910001",
            "accounts": {"910001": {"groups": {"910002": {
                "name": "SYNTHETIC_SECRET_GROUP_991", "earliest_done": now - 30 * DAY,
                "latest_done": now - 1200, "last_end": now - 1200,
                "history_complete": True, "history_complete_verified": True,
                "last_error": "", "last_export": now - 1200, "messages": 1, "file": "",
            }}, "friends": {}}},
            "unclaimed": {"groups": {}, "friends": {}},
        }), encoding="utf-8-sig")
        mock.on_task_poll = lambda _task: {"success": True, "data": {"status": "failed", "error": "result=2004000"}}

        with mock_bridge(install) as bridge:
            bridge.on_rpc = lambda _m, _p, _c: {"result": 100500, "errMsg": "bridge_down_for_log_test"}
            (root / "processes").write_text(f"{bridge.bridge_pid}\n")
            env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
            with qce_backend(binary, home, data, env) as url:
                assert request(url, "/api/qce/config", {
                    "export_dir": str(mock.exports),
                    "groups": ["910002", "999888"],
                    "qce_include_friends": True,
                    "friends": ["999777"],
                    "auto_sync_qce": False,
                })["ok"]
                assert request(url, "/api/qce/update", {})["ok"]
                wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=25)
                job = request(url, "/api/qce/status")["job"]
                by_code = {r["code"]: r for r in job["results"]}
                assert by_code["999888"]["status"] == "unavailable", f"15 expected left group status='unavailable': {by_code}"
                assert by_code["999777"]["status"] == "unavailable", f"15 expected missing friend status='unavailable': {by_code}"
                assert by_code["910002"]["status"] == "skipped", f"15 expected quiet 2004000 group to stay 'skipped': {by_code}"

                log_text = (data / "运行日志.log").read_text(encoding="utf-8") if (data / "运行日志.log").exists() else ""
                assert "SYNTHETIC_SECRET_GROUP_991" not in log_text, f"13 PII group name leaked into log!\n{log_text}"
    print("PASS Items 12, 13 & 15 symlink TOCTOU refusal, macOS log group-name redaction, and unavailable status")


def test_bridge_ntqq_null_element_properties_preserve_reply_and_forward(binary):
    from library import png
    from images import scan

    md5_direct = "51000000000000000000000000000001"
    md5_reply = "51000000000000000000000000000002"
    md5_fwd = "51000000000000000000000000000003"

    with tempfile.TemporaryDirectory(prefix="kokomi-qce-null-elem-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, install = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        pic = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ/nt_qq_null_elem/nt_data/Pic/2026-06/Ori"
        pic.mkdir(parents=True)
        for m in (md5_direct, md5_reply, md5_fwd):
            png(pic / f"{m}.png", {"Software": "NovelAI", "Description": f"null-elem-{m}"})

        t0 = int(time.time()) - 1800
        msgs = [
            {
                "msgId": "msg-null-1",
                "msgSeq": "11",
                "msgTime": str(t0),
                "senderUin": "910010",
                "sendNickName": "DirectUser",
                "elements": [{
                    "picElement": {"md5HexStr": md5_direct, "fileName": md5_direct + ".png", "fileSize": "1234"},
                    "fileElement": None,
                    "replyElement": None,
                    "multiForwardMsgElement": None,
                }],
                "records": [],
            },
            {
                "msgId": "msg-null-2",
                "msgSeq": "12",
                "msgTime": str(t0 + 10),
                "senderUin": "910020",
                "sendNickName": "ReplierUser",
                "elements": [{
                    "picElement": None,
                    "fileElement": None,
                    "replyElement": {
                        "replayMsgId": "orig-null-2",
                        "sourceMsgIdInRecords": "rec-null-2",
                        "replayMsgRootSeq": "5",
                    },
                    "multiForwardMsgElement": None,
                }],
                "records": [{
                    "msgId": "rec-null-2",
                    "senderUin": "910021",
                    "sendNickName": "QuotedOrig",
                    "msgTime": str(t0 - 100),
                    "elements": [{
                        "picElement": {"md5HexStr": md5_reply, "fileName": md5_reply + ".png", "fileSize": "1234"},
                        "fileElement": None,
                        "replyElement": None,
                        "multiForwardMsgElement": None,
                    }],
                }],
            },
            {
                "msgId": "msg-null-3",
                "msgSeq": "13",
                "msgTime": str(t0 + 20),
                "senderUin": "910030",
                "sendNickName": "ForwarderUser",
                "elements": [{
                    "picElement": None,
                    "fileElement": None,
                    "replyElement": None,
                    "multiForwardMsgElement": {"resId": "res-null-3", "fileName": "fwd.xml"},
                }],
                "records": [],
            },
            {
                "msgId": "msg-null-4",
                "msgSeq": "14",
                "msgTime": str(t0 + 30),
                "senderUin": "910040",
                "sendNickName": "TextUser",
                "elements": [{
                    "picElement": None,
                    "fileElement": None,
                    "replyElement": None,
                    "multiForwardMsgElement": None,
                    "textElement": {"content": "plain text message"},
                }],
                "records": [],
            },
        ]

        def on_rpc(method, params, _calls):
            if method.endswith("getAioFirstViewLatestMsgs"):
                return {"result": 0, "msgList": msgs}
            if method.endswith("getMultiMsg"):
                if len(params) >= 3 and params[2] == "msg-null-3":
                    return {"result": 0, "msgList": [{
                        "msgId": "inner-null-3",
                        "msgTime": str(t0 - 50),
                        "senderUin": "910031",
                        "sendNickName": "InnerAuthor",
                        "elements": [{
                            "picElement": {"md5HexStr": md5_fwd, "fileName": md5_fwd + ".png", "fileSize": "1234"},
                            "fileElement": None,
                            "replyElement": None,
                            "multiForwardMsgElement": None,
                        }],
                    }]}
                return {"result": 0, "msgList": []}
            return {"result": 0, "msgList": []}

        with mock_bridge(install) as bridge:
            bridge.on_rpc = on_rpc
            (root / "processes").write_text(f"{bridge.bridge_pid}\n")
            env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
            with qce_backend(binary, home, data, env) as url:
                scan(url, pic.parents[2], ai_only=False, dedupe=False)
                assert request(url, "/api/qce/config", {
                    "export_dir": str(mock.exports), "groups": ["910002"], "new_group_days": 30, "auto_sync_qce": False,
                })["ok"]
                assert request(url, "/api/qce/update", {})["ok"]
                wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=25)
                job = request(url, "/api/qce/status")["job"]
                assert job["done"] == 1 and job["failed"] == 0, job
                assert len(mock.tasks) == 0, f"Unexpected Tier 1 HTTP fallback: {mock.tasks}"

                multi_calls = [c for c in bridge.rpc_calls if str(c.get("method", "")).endswith(".getMultiMsg")]
                assert len(multi_calls) == 1, f"Expected exactly 1 getMultiMsg call (none for null elements), got {len(multi_calls)}: {multi_calls}"
                assert len(multi_calls[0]["params"]) >= 3 and multi_calls[0]["params"][2] == "msg-null-3", multi_calls

                tsv_path = data / "image_sources.tsv"
                rows = [ln.split("\t") for ln in tsv_path.read_text(encoding="utf-8").splitlines() if ln and not ln.startswith("#")]
                by_md5 = {cols[0]: cols for cols in rows}
                assert md5_direct in by_md5 and by_md5[md5_direct][4] == "d" and by_md5[md5_direct][1] == "910010", by_md5
                assert md5_reply in by_md5 and by_md5[md5_reply][4] == "q" and by_md5[md5_reply][1] == "910021" and by_md5[md5_reply][5] == "910020", by_md5
                assert md5_fwd in by_md5 and by_md5[md5_fwd][4] == "f" and by_md5[md5_fwd][1] == "910031" and by_md5[md5_fwd][5] == "910030", by_md5
    print("PASS test_bridge_ntqq_null_element_properties_preserve_reply_and_forward")


def test_bridge_group_default_page_size_500_and_deferred_sqlite_sync(binary):
    from library import png
    from images import scan

    # Subtest A: default Bridge page size is 500 when KOKOMI_QCE_BRIDGE_PAGE_SIZE is unset
    md5_oldest = "52000000000000000000000000000001"
    md5_newest = "52000000000000000000000000000002"
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-pg500-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, install = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        pic = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ/nt_qq_pg500/nt_data/Pic/2026-06/Ori"
        pic.mkdir(parents=True)
        for m in (md5_oldest, md5_newest):
            png(pic / f"{m}.png", {"Software": "NovelAI", "Description": f"pg500-{m}"})

        t0 = int(time.time()) - 3600
        timeline = []
        timeline.append(make_raw_pic_msg("pg-1", 1, t0, "910011", md5_oldest, "OldestUser"))
        for seq in range(2, 1120):
            timeline.append({
                "msgId": f"pg-{seq}",
                "msgSeq": str(seq),
                "msgTime": str(t0 + seq),
                "senderUin": "910012",
                "sendNickName": "MidUser",
                "elements": [{"textElement": {"content": f"m{seq}"}}],
                "records": [],
            })
        timeline.append(make_raw_pic_msg("pg-1120", 1120, t0 + 1120, "910013", md5_newest, "NewestUser"))

        def on_rpc_a(method, params, _calls):
            if method.endswith("getAioFirstViewLatestMsgs"):
                count = int(params[1])
                return {"result": 0, "msgList": timeline[-count:]}
            if method.endswith("getMsgsBySeqAndCount"):
                anchor_seq = int(params[1])
                count = int(params[2])
                matched = [m for m in timeline if int(m["msgSeq"]) <= anchor_seq]
                return {"result": 0, "msgList": matched[-count:]}
            return {"result": 0, "msgList": []}

        with mock_bridge(install) as bridge:
            bridge.on_rpc = on_rpc_a
            (root / "processes").write_text(f"{bridge.bridge_pid}\n")
            env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
            assert "KOKOMI_QCE_BRIDGE_PAGE_SIZE" not in os.environ
            with qce_backend(binary, home, data, env) as url:
                scan(url, pic.parents[2], ai_only=False, dedupe=False)
                assert request(url, "/api/qce/config", {
                    "export_dir": str(mock.exports), "groups": ["910002"], "new_group_days": 30, "auto_sync_qce": False,
                })["ok"]
                assert request(url, "/api/qce/update", {})["ok"]
                wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=30)
                job = request(url, "/api/qce/status")["job"]
                assert job["done"] == 1 and job["failed"] == 0, job
                assert len(mock.tasks) == 0, f"Unexpected HTTP fallback: {mock.tasks}"

                latest_calls = [c for c in bridge.rpc_calls if str(c.get("method", "")).endswith(".getAioFirstViewLatestMsgs")]
                seq_calls = [c for c in bridge.rpc_calls if str(c.get("method", "")).endswith(".getMsgsBySeqAndCount")]
                assert len(latest_calls) >= 1 and all(int(c["params"][1]) == 500 for c in latest_calls), latest_calls
                assert len(seq_calls) >= 2 and all(int(c["params"][2]) == 500 for c in seq_calls), seq_calls

                tsv_txt = (data / "image_sources.tsv").read_text(encoding="utf-8")
                assert md5_oldest in tsv_txt and md5_newest in tsv_txt

    # Subtest B: multi-peer recleanse defers SQLite source sync across concurrent UI polling
    m_g2_a = "53000000000000000000000000000001"
    m_g2_b = "53000000000000000000000000000002"
    m_g3_a = "53000000000000000000000000000003"
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-defer-sql-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, install = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        pic = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ/nt_qq_defersql/nt_data/Pic/2026-06/Ori"
        pic.mkdir(parents=True)
        for m in (m_g2_a, m_g2_b, m_g3_a):
            png(pic / f"{m}.png", {"Software": "NovelAI", "Description": f"defersql-{m}"})

        tsv_path = data / "image_sources.tsv"
        tsv_path.write_text("\n".join([
            "#md5\tqq\tgroup\ttime\tkind(d=直接发送,q=被引用,f=合并转发)\tactor(引用者/转发者)\tmsg_id\tfile_size\tfile_ext\tself_uin\telem_path",
            f"{m_g2_a}\t910099\t910002\t0\td\t0\tmsg-dg2-1\t0\t\t910001\te0",
            f"{m_g2_b}\t910098\t910002\t0\td\t0\tmsg-dg2-2\t0\t\t910001\te0",
            f"{m_g3_a}\t910097\t910003\t0\td\t0\tmsg-dg3-1\t0\t\t910001\te0",
        ]) + "\n", encoding="utf-8")

        canonical_g2 = [
            {
                "msgId": "msg-dg2-1", "msgSeq": "201", "msgTime": "1700001100",
                "senderUin": "910099", "sendNickName": "ReplierDG2A",
                "elements": [{"replyElement": {"replayMsgId": "orig-dg2-1", "sourceMsgIdInRecords": "rec-dg2-1", "replayMsgRootSeq": "190"}}],
                "records": [{"msgId": "rec-dg2-1", "senderUin": "910010", "sendNickName": "TrueDG2A", "msgTime": "1700001000",
                             "elements": [{"picElement": {"md5HexStr": m_g2_a, "fileName": m_g2_a + ".png"}}]}],
            },
            {
                "msgId": "msg-dg2-2", "msgSeq": "202", "msgTime": "1700001200",
                "senderUin": "910098", "sendNickName": "ReplierDG2B",
                "elements": [{"replyElement": {"replayMsgId": "orig-dg2-2", "sourceMsgIdInRecords": "rec-dg2-2", "replayMsgRootSeq": "195"}}],
                "records": [{"msgId": "rec-dg2-2", "senderUin": "910011", "sendNickName": "TrueDG2B", "msgTime": "1700001050",
                             "elements": [{"picElement": {"md5HexStr": m_g2_b, "fileName": m_g2_b + ".png"}}]}],
            },
        ]
        canonical_g3 = [
            {
                "msgId": "msg-dg3-1", "msgSeq": "301", "msgTime": "1700002100",
                "senderUin": "910097", "sendNickName": "ReplierDG3A",
                "elements": [{"replyElement": {"replayMsgId": "orig-dg3-1", "sourceMsgIdInRecords": "rec-dg3-1", "replayMsgRootSeq": "290"}}],
                "records": [{"msgId": "rec-dg3-1", "senderUin": "910012", "sendNickName": "TrueDG3A", "msgTime": "1700002000",
                             "elements": [{"picElement": {"md5HexStr": m_g3_a, "fileName": m_g3_a + ".png"}}]}],
            },
        ]
        mock.groups_by_uin = {
            "910001": [
                {"groupCode": "910002", "groupName": "DeferGroupTwo"},
                {"groupCode": "910003", "groupName": "DeferGroupThree"},
            ],
        }

        g3_entered = threading.Event()
        g3_release = threading.Event()

        def on_rpc_b(method, params, _calls):
            if method.endswith("getAioFirstViewLatestMsgs"):
                peer_uid = str((params[0] or {}).get("peerUid", ""))
                if peer_uid == "910002":
                    return {"result": 0, "msgList": canonical_g2}
                if peer_uid == "910003":
                    g3_entered.set()
                    g3_release.wait(timeout=15)
                    return {"result": 0, "msgList": canonical_g3}
            return {"result": 0, "msgList": []}

        with mock_bridge(install) as bridge:
            bridge.on_rpc = on_rpc_b
            (root / "processes").write_text(f"{bridge.bridge_pid}\n")
            env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
            with qce_backend(binary, home, data, env) as url:
                scan(url, pic.parents[2], ai_only=False, dedupe=False)
                assert request(url, "/api/save_favs", {
                    "fav_qqs": [{"qq": "910099", "note": ""}, {"qq": "910010", "note": ""}]
                })["ok"]
                st_pre = request(url, "/api/scan_status")
                assert st_pre["fav_counts"]["910099"] == 1 and st_pre["fav_counts"]["910010"] == 0, st_pre["fav_counts"]
                assert request(url, "/api/sync_health")["ok"]
                assert request(url, "/api/qce/config", {
                    "export_dir": str(mock.exports), "groups": ["910002", "910003"], "new_group_days": 30, "auto_sync_qce": False,
                })["ok"]

                log_path = data / "运行日志.log"
                log_offset = len(log_path.read_text(encoding="utf-8-sig"))

                assert request(url, "/api/qce/update", {"mode": "recleanse", "groups": ["910002", "910003"]})["ok"]
                assert g3_entered.wait(timeout=15), "Peer 2 (910003) never entered on_rpc_b"

                # Simulate real UI polling between Peer 1 commit and Peer 2 commit!
                for _ in range(3):
                    st_mid = request(url, "/api/scan_status")
                    assert "fav_counts" in st_mid, st_mid
                    assert request(url, "/api/sync_health")["ok"]
                    assert "groups" in request(url, "/api/facets")
                    assert "items" in request(url, "/api/query", {"source": "all"})

                g3_release.set()
                wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=25)
                job = request(url, "/api/qce/status")["job"]
                assert job["done"] == 2 and job["failed"] == 0, job

                st_post = request(url, "/api/scan_status")
                assert st_post["fav_counts"]["910010"] == 1 and st_post["fav_counts"]["910099"] == 0, st_post["fav_counts"]
                assert request(url, "/api/sync_health")["ok"]
                assert "groups" in request(url, "/api/facets")

                log_seg = log_path.read_text(encoding="utf-8-sig")[log_offset:]
                assert "[ERROR]" not in log_seg, log_seg
                assert log_seg.count("来源档案事务重洗完成") == 2, log_seg
                assert log_seg.count("批量重洗后完成 QQ 映射表与来源索引重建") == 1, log_seg
                assert log_seg.count("图片来源档案已索引") == 1, f"Expected exactly 1 post-batch SQLite index rebuild:\n{log_seg}"
                first_commit = log_seg.index("来源档案事务重洗完成")
                last_commit = log_seg.rindex("来源档案事务重洗完成")
                idx_pos = log_seg.index("图片来源档案已索引")
                rebuild_pos = log_seg.index("批量重洗后完成 QQ 映射表与来源索引重建")
                assert log_seg[first_commit:last_commit].count("图片来源档案已索引") == 0, log_seg
                assert last_commit < idx_pos < rebuild_pos, log_seg
    print("PASS test_bridge_group_default_page_size_500_and_deferred_sqlite_sync")


def test_bridge_windowed_recleanse_cutoff_preserves_older_rows_and_checkpoint(binary):
    from library import png
    from images import scan

    m_old = "54000000000000000000000000000001"
    m_old_canon = "54000000000000000000000000000002"
    m_new = "54000000000000000000000000000003"
    m_g3_new = "54000000000000000000000000000004"

    with tempfile.TemporaryDirectory(prefix="kokomi-qce-winrc-", dir="/tmp") as tmp, mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, install = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        pic = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ/nt_qq_winrc/nt_data/Pic/2026-06/Ori"
        pic.mkdir(parents=True)
        for m in (m_old, m_old_canon, m_new, m_g3_new):
            png(pic / f"{m}.png", {"Software": "NovelAI", "Description": f"winrc-{m}"})

        now = int(time.time())
        cutoff = now - 86400 * 10
        t_old = cutoff - 10000
        t_old2 = cutoff - 5000
        t_new = cutoff + 3600

        old_legacy_line = f"{m_old}\t910071\t910002\t{t_old}\td\t0\tmsg-old"
        old_canon_line = f"{m_old_canon}\t910072\t910002\t{t_old2}\td\t0\tmsg-old-canon\t0\t\t910001\te0"
        dirty_new_line = f"{m_new}\t910099\t910002\t{t_new}\td\t0\tmsg-new"
        dirty_g3_line = f"{m_g3_new}\t910088\t910003\t{t_new}\td\t0\tmsg-g3-new\t0\t\t910001\te0"

        tsv_path = data / "image_sources.tsv"
        tsv_path.write_text("\n".join([
            "#md5\tqq\tgroup\ttime\tkind(d=直接发送,q=被引用,f=合并转发)\tactor(引用者/转发者)\tmsg_id\tfile_size\tfile_ext\tself_uin\telem_path",
            old_legacy_line,
            old_canon_line,
            dirty_new_line,
            dirty_g3_line,
        ]) + "\n", encoding="utf-8")

        state_path = data / "qce_export_state.json"
        state_path.write_text(json.dumps({
            "version": 2,
            "last_self_uin": "910001",
            "accounts": {
                "910001": {
                    "groups": {
                        "910002": {
                            "name": "WinGroupTwo",
                            "earliest_done": cutoff - 86400,
                            "latest_done": cutoff + 1000,
                            "last_end": cutoff + 1000,
                            "earliest_seq": 5,
                            "latest_seq": 12,
                            "messages": 50,
                            "history_complete": False,
                            "history_complete_verified": False,
                            "last_error": "",
                            "last_export": cutoff + 1000,
                            "file": "",
                        },
                        "910003": {
                            "name": "WinGroupThree",
                            "earliest_done": cutoff - 172800,
                            "latest_done": cutoff + 1000,
                            "last_end": cutoff + 1000,
                            "earliest_seq": 2,
                            "latest_seq": 15,
                            "messages": 80,
                            "history_complete": True,
                            "history_complete_verified": True,
                            "last_error": "",
                            "last_export": cutoff + 1000,
                            "file": "",
                        },
                    },
                    "friends": {},
                }
            },
            "unclaimed": {"groups": {}, "friends": {}},
        }), encoding="utf-8")

        page_g2_latest = [
            {
                "msgId": "msg-boundary", "msgSeq": "11", "msgTime": str(cutoff - 120),
                "senderUin": "910019", "sendNickName": "BoundaryTxt",
                "elements": [{"textElement": {"content": "before cutoff"}}], "records": [],
            },
            {
                "msgId": "msg-new", "msgSeq": "15", "msgTime": str(t_new),
                "senderUin": "910010", "sendNickName": "TrueNewG2",
                "elements": [{"picElement": {"md5HexStr": m_new, "fileName": m_new + ".png"}}], "records": [],
            },
            {
                "msgId": "msg-tail-txt", "msgSeq": "20", "msgTime": str(now - 60),
                "senderUin": "910019", "sendNickName": "TailTxt",
                "elements": [{"textElement": {"content": "tail"}}], "records": [],
            },
        ]
        page_g2_older = [
            {
                "msgId": "msg-too-old-12d", "msgSeq": "5", "msgTime": str(now - 13 * 86400),
                "senderUin": "910071", "sendNickName": "Old12d",
                "elements": [{"picElement": {"md5HexStr": m_old, "fileName": m_old + ".png"}}], "records": [],
            },
            {
                "msgId": "msg-old-canon", "msgSeq": "8", "msgTime": str(t_old2),
                "senderUin": "910072", "sendNickName": "OldCanon",
                "elements": [{"picElement": {"md5HexStr": m_old_canon, "fileName": m_old_canon + ".png"}}], "records": [],
            },
        ]
        page_g3_latest = [
            {
                "msgId": "msg-g3-boundary", "msgSeq": "11", "msgTime": str(cutoff - 120),
                "senderUin": "910019", "sendNickName": "BoundaryTxt3",
                "elements": [{"textElement": {"content": "before cutoff 3"}}], "records": [],
            },
            {
                "msgId": "msg-g3-new", "msgSeq": "16", "msgTime": str(t_new),
                "senderUin": "910011", "sendNickName": "TrueNewG3",
                "elements": [{"picElement": {"md5HexStr": m_g3_new, "fileName": m_g3_new + ".png"}}], "records": [],
            },
        ]
        mock.groups_by_uin = {
            "910001": [
                {"groupCode": "910002", "groupName": "WinGroupTwo"},
                {"groupCode": "910003", "groupName": "WinGroupThree"},
            ],
        }
        seq_calls = []

        def on_rpc(method, params, _calls):
            peer_uid = str((params[0] or {}).get("peerUid", "")) if params else ""
            if method.endswith("getAioFirstViewLatestMsgs"):
                if peer_uid == "910002":
                    return {"result": 0, "msgList": page_g2_latest}
                if peer_uid == "910003":
                    return {"result": 0, "msgList": page_g3_latest}
            if method.endswith("getMsgsBySeqAndCount"):
                seq_calls.append((peer_uid, params[1], params[2]))
                if peer_uid == "910002":
                    anchor_seq = int(params[1])
                    return {"result": 0, "msgList": [m for m in page_g2_older if int(m["msgSeq"]) <= anchor_seq]}
                return {"result": 0, "msgList": []}
            return {"result": 0, "msgList": []}

        with mock_bridge(install) as bridge:
            bridge.on_rpc = on_rpc
            (root / "processes").write_text(f"{bridge.bridge_pid}\n")
            env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
            with qce_backend(binary, home, data, env) as url:
                scan(url, pic.parents[2], ai_only=False, dedupe=False)
                assert request(url, "/api/qce/config", {
                    "export_dir": str(mock.exports), "groups": ["910002", "910003"], "new_group_days": 10, "auto_sync_qce": False,
                })["ok"]

                # 1) Explicit recleanse_start=cutoff across 910002 (incomplete) and 910003 (verified complete)
                assert request(url, "/api/qce/update", {
                    "mode": "recleanse", "groups": ["910002", "910003"], "recleanse_start": cutoff,
                })["ok"]
                wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=25)
                job = request(url, "/api/qce/status")["job"]
                assert job["done"] == 2 and job["failed"] == 0, job
                assert seq_calls == [], f"Windowed recleanse must stop at boundary without calling getMsgsBySeqAndCount: {seq_calls}"

                tsv_lines = [ln for ln in tsv_path.read_text(encoding="utf-8").splitlines() if ln and not ln.startswith("#")]
                assert old_legacy_line in tsv_lines, f"Pre-cutoff legacy 7-col row missing: {tsv_lines}"
                assert old_canon_line in tsv_lines, f"Pre-cutoff canonical 11-col row missing: {tsv_lines}"
                assert dirty_new_line not in tsv_lines, f"Post-cutoff dirty row should be replaced: {tsv_lines}"
                assert dirty_g3_line not in tsv_lines, f"Post-cutoff dirty g3 row should be replaced: {tsv_lines}"
                new_rows = [ln.split("\t") for ln in tsv_lines if ln.startswith(m_new + "\t")]
                assert len(new_rows) == 1 and len(new_rows[0]) == 11 and new_rows[0][1] == "910010" and new_rows[0][9] == "910001", new_rows
                g3_rows = [ln.split("\t") for ln in tsv_lines if ln.startswith(m_g3_new + "\t")]
                assert len(g3_rows) == 1 and g3_rows[0][1] == "910011" and g3_rows[0][9] == "910001", g3_rows

                st_after = json.loads(state_path.read_text(encoding="utf-8-sig"))["accounts"]["910001"]["groups"]
                g2_st = st_after["910002"]
                assert g2_st["earliest_done"] <= cutoff - 86400, g2_st
                assert g2_st["earliest_seq"] == 5, g2_st
                assert g2_st["latest_seq"] >= 20, g2_st
                assert g2_st["messages"] >= 50, g2_st
                assert g2_st["history_complete"] is False and g2_st.get("history_complete_verified") is False, g2_st

                g3_st = st_after["910003"]
                assert g3_st["history_complete"] is True and g3_st.get("history_complete_verified") is True, g3_st
                assert g3_st["earliest_done"] <= cutoff - 172800, g3_st

                # 2) use_new_group_days=True with config new_group_days=10 must also stop at ~10d watermark without pulling < now-12d page
                seq_calls.clear()
                assert request(url, "/api/qce/update", {
                    "mode": "recleanse", "groups": ["910002"], "use_new_group_days": True,
                })["ok"]
                wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=25)
                job2 = request(url, "/api/qce/status")["job"]
                assert job2["done"] == 1 and job2["failed"] == 0, job2
                assert seq_calls == [], f"use_new_group_days=True must stop at ~10d watermark without calling getMsgsBySeqAndCount: {seq_calls}"
                tsv_lines2 = [ln for ln in tsv_path.read_text(encoding="utf-8").splitlines() if ln and not ln.startswith("#")]
                assert old_legacy_line in tsv_lines2 and old_canon_line in tsv_lines2, tsv_lines2
    print("PASS test_bridge_windowed_recleanse_cutoff_preserves_older_rows_and_checkpoint")


def _write_test_qr_png(path, color=(12, 34, 56)):
    from PIL import Image

    path.parent.mkdir(parents=True, exist_ok=True)
    img = Image.new("RGB", (64, 64), color)
    img.save(path, format="PNG")
    return path.read_bytes()


def _fetch_qr_response(url, version=None):
    from urllib.error import HTTPError
    from urllib.request import Request, urlopen

    route = "/api/qce/qr" if version is None else f"/api/qce/qr?v={version}"
    req = Request(url + route)
    try:
        with urlopen(req, timeout=3) as resp:
            headers = {k.lower(): v for k, v in resp.headers.items()}
            return resp.status, headers, resp.read()
    except HTTPError as err:
        headers = {k.lower(): v for k, v in err.headers.items()}
        return err.code, headers, err.read()


def _run_qce_qr_chrome_preview(binary):
    from library import png
    from images import scan

    with tempfile.TemporaryDirectory(prefix="kokomi-qce-qr-ui-", dir="/tmp") as tmp, mock_service(deferred=True) as mock:
        root = Path(tmp).resolve()
        home, data, install = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        pic = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ/nt_qq_qrui/nt_data/Pic/2026-06/Ori"
        pic.mkdir(parents=True)
        png(pic / "seed_qr_ui.png", {"Software": "NovelAI", "Description": "seed"})

        executable = build_fixture_process(root)
        hosted = install / "QQNapCatRuntime.app/Contents/MacOS/QQ"
        hosted.parent.mkdir(parents=True)
        hosted.write_bytes(executable)
        hosted.chmod(0o700)

        qr_img = install / "cache/qrcode.png"
        qr_bytes_1 = _write_test_qr_png(qr_img, (10, 20, 30))
        qr_symlink_arg = "/tmp/" + str(qr_img).removeprefix("/private/tmp/")
        launcher = install / "launcher-user.sh"
        launcher.write_text(
            "#!/bin/sh\n"
            "echo '[Error] 快速登录失败，错误码: 140022010'\n"
            f'echo "二维码已保存到 {qr_symlink_arg}"\n'
            'exec "$PWD/QQNapCatRuntime.app/Contents/MacOS/QQ" "--data-dir=$KOKOMI_TEST_DATA_DIR"\n'
        )
        launcher.chmod(0o700)

        env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port),
               "KOKOMI_TEST_DATA_DIR": str(data)}
        with qce_backend(binary, home, data, env) as url:
            try:
                scan(url, pic.parents[2], ai_only=False, dedupe=False)
                assert request(url, "/api/qce/config", {
                    "export_dir": str(mock.exports), "groups": ["910002"],
                    "auto_control": True, "auto_close": False, "auto_sync_qce": False,
                })["ok"]
                assert request(url, "/api/qce/update", {"close_qq": True}).get("starting") is True
                qr_st = wait_for(lambda: (
                    st if (st := request(url, "/api/qce/status")).get("need_qr") and st.get("qr_mtime", 0) > 0 else None
                ), seconds=6)
                code, hdrs, body = _fetch_qr_response(url, qr_st["qr_mtime"])
                assert code == 200, (code, hdrs, body)
                assert hdrs.get("content-type") == "image/png", hdrs
                assert hdrs.get("cache-control") == "no-store", hdrs
                assert body == qr_bytes_1

                if os.environ.get("KOKOMI_SKIP_BROWSER") == "1":
                    print("SKIP QCE inline QR Chrome preview (KOKOMI_SKIP_BROWSER=1)")
                    mock.activate()
                else:
                    chrome_proc = subprocess.Popen(
                        ["node", str(Path(__file__).with_name("qce-chrome.mjs")), url, str(home), "qr_preview"],
                        stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True,
                    )
                    try:
                        refresh_flag = home / "qr_ready_refresh.flag"
                        wait_for(lambda: True if refresh_flag.exists() else (
                            (_ for _ in ()).throw(AssertionError(
                                f"Chrome exited early ({chrome_proc.returncode}): {chrome_proc.stderr.read()}"
                            )) if chrome_proc.poll() is not None else None
                        ), seconds=25)

                        qr_bytes_2 = _write_test_qr_png(qr_img, (45, 90, 135))
                        new_mtime = max(time.time() + 3.0, (qr_st["qr_mtime"] / 1000.0) + 3.0)
                        os.utime(qr_img, (new_mtime, new_mtime))
                        qr_st2 = wait_for(lambda: (
                            st if (st := request(url, "/api/qce/status")).get("qr_mtime", 0) > qr_st["qr_mtime"] else None
                        ), seconds=6)
                        code2, hdrs2, body2 = _fetch_qr_response(url, qr_st2["qr_mtime"])
                        assert code2 == 200 and hdrs2.get("content-type") == "image/png" and hdrs2.get("cache-control") == "no-store"
                        assert body2 == qr_bytes_2

                        activate_flag = home / "qr_ready_activate.flag"
                        wait_for(lambda: True if activate_flag.exists() else (
                            (_ for _ in ()).throw(AssertionError(
                                f"Chrome exited early ({chrome_proc.returncode}): {chrome_proc.stderr.read()}"
                            )) if chrome_proc.poll() is not None else None
                        ), seconds=25)

                        mock.activate()
                        wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=25)
                        stdout, stderr = chrome_proc.communicate(timeout=25)
                        assert chrome_proc.returncode == 0, (chrome_proc.returncode, stdout, stderr)
                    finally:
                        if chrome_proc.poll() is None:
                            chrome_proc.terminate()
                            chrome_proc.wait(timeout=5)

                after = wait_for(lambda: (
                    st if (st := request(url, "/api/qce/status")).get("online") and not st.get("need_qr") else None
                ), seconds=10)
                assert after.get("qr_mtime") == 0, after
                code_after, _, _ = _fetch_qr_response(url)
                assert code_after == 404, code_after
            finally:
                with contextlib.suppress(Exception):
                    request(url, "/api/qce/stop", {"reopen_qq": False}, timeout=12)
    print("PASS _run_qce_qr_chrome_preview")


def test_mac_qce_qr_endpoint_and_inline_ui_preview(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-qce-qr-", dir="/tmp") as tmp, \
            tempfile.TemporaryDirectory(prefix="kokomi-qce-outside-", dir="/tmp") as outside_tmp, \
            mock_service(deferred=True) as mock:
        root = Path(tmp).resolve()
        outside_dir = Path(outside_tmp).resolve()
        home, data, install = fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        executable = build_fixture_process(root)
        hosted = install / "QQNapCatRuntime.app/Contents/MacOS/QQ"
        hosted.parent.mkdir(parents=True)
        hosted.write_bytes(executable)
        hosted.chmod(0o700)

        outside_png = outside_dir / "outside.png"
        _write_test_qr_png(outside_png, (200, 10, 10))
        symlink_qr = install / "cache/symlink_qr.png"
        symlink_qr.parent.mkdir(parents=True, exist_ok=True)
        symlink_qr.symlink_to(outside_png)
        non_png_txt = install / "cache/not_png.txt"
        non_png_txt.write_text("not-a-png", encoding="utf-8")
        fake_png = install / "cache/fake.png"
        fake_png.write_bytes(b"not-a-valid-png-magic-bytes")
        valid_qr = install / "cache/qrcode.png"
        valid_bytes = _write_test_qr_png(valid_qr, (15, 25, 35))

        launcher = install / "launcher-user.sh"

        def write_launcher(qr_line):
            launcher.write_text(
                "#!/bin/sh\n"
                f'echo "{qr_line}"\n'
                'exec "$PWD/QQNapCatRuntime.app/Contents/MacOS/QQ" "--data-dir=$KOKOMI_TEST_DATA_DIR"\n'
            )
            launcher.chmod(0o700)

        env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port),
               "KOKOMI_TEST_DATA_DIR": str(data)}
        with qce_backend(binary, home, data, env) as url:
            assert request(url, "/api/qce/config", {
                "export_dir": str(mock.exports), "groups": ["910002"],
                "auto_control": True, "auto_close": False, "auto_sync_qce": False,
            })["ok"]

            # 1) Before need_qr: GET /api/qce/qr -> 404 and qr_mtime == 0
            st0 = request(url, "/api/qce/status")
            assert st0.get("need_qr") is False and st0.get("qr_mtime") == 0, st0
            code0, _, _ = _fetch_qr_response(url)
            assert code0 == 404, code0

            try:
                # 2) Security containment & validation boundaries
                for bad_label, bad_path in (
                    ("outside PNG", outside_png),
                    ("symlink outside PNG", symlink_qr),
                    ("non-PNG txt", non_png_txt),
                    ("invalid magic .png", fake_png),
                ):
                    write_launcher(f"二维码已保存到 {bad_path}")
                    assert request(url, "/api/qce/start", {"close_qq": True}).get("started") is True
                    bad_st = wait_for(lambda: (st if (st := request(url, "/api/qce/status")).get("need_qr") else None), seconds=6)
                    assert bad_st.get("qr_mtime") == 0, (bad_label, bad_st)
                    bad_code, _, _ = _fetch_qr_response(url)
                    assert bad_code == 404, (bad_label, bad_code)
                    assert request(url, "/api/qce/stop", {"reopen_qq": False}, timeout=12).get("ok")

                # 3) Valid PNG inside install referenced via ~/...
                write_launcher("二维码已保存到 ~/qce/NapCat-QCE-macOS-arm64/cache/qrcode.png")
                assert request(url, "/api/qce/start", {"close_qq": True}).get("started") is True
                tilde_st = wait_for(lambda: (
                    st if (st := request(url, "/api/qce/status")).get("need_qr") and st.get("qr_mtime", 0) > 0 else None
                ), seconds=6)
                code_t, hdrs_t, body_t = _fetch_qr_response(url, tilde_st["qr_mtime"])
                assert code_t == 200 and hdrs_t.get("content-type") == "image/png" and hdrs_t.get("cache-control") == "no-store"
                assert body_t == valid_bytes
                assert request(url, "/api/qce/stop", {"reopen_qq": False}, timeout=12).get("ok")

                # 4) Valid PNG inside install referenced via canonical/symlink path, then online transition clears QR
                write_launcher(f"二维码已保存到 {valid_qr}")
                assert request(url, "/api/qce/start", {"close_qq": True}).get("started") is True
                ok_st = wait_for(lambda: (
                    st if (st := request(url, "/api/qce/status")).get("need_qr") and st.get("qr_mtime", 0) > 0 else None
                ), seconds=6)
                code_ok, hdrs_ok, body_ok = _fetch_qr_response(url, ok_st["qr_mtime"])
                assert code_ok == 200 and hdrs_ok.get("content-type") == "image/png" and hdrs_ok.get("cache-control") == "no-store"
                assert body_ok == valid_bytes

                mock.activate()
                done_st = wait_for(lambda: (
                    st if (st := request(url, "/api/qce/status")).get("online") else None
                ), seconds=8)
                assert done_st.get("need_qr") is False and done_st.get("qr_mtime") == 0, done_st
                code_gone, _, _ = _fetch_qr_response(url)
                assert code_gone == 404, code_gone
            finally:
                with contextlib.suppress(Exception):
                    request(url, "/api/qce/stop", {"reopen_qq": False}, timeout=12)

    _run_qce_qr_chrome_preview(binary)
    print("PASS test_mac_qce_qr_endpoint_and_inline_ui_preview")


if __name__ == "__main__":
    import sys
    os.environ["no_proxy"] = "127.0.0.1,localhost"
    binary = Path(sys.argv[1]).resolve()
    for case in (test_mac_qce_qr_endpoint_and_inline_ui_preview,
                 test_bridge_windowed_recleanse_cutoff_preserves_older_rows_and_checkpoint,
                 test_bridge_ntqq_null_element_properties_preserve_reply_and_forward,
                 test_bridge_group_default_page_size_500_and_deferred_sqlite_sync,
                 recleanse_partial_range_and_ownerless_rows_preserved,
                 recleanse_qq_map_pending_prune_recovery,
                 batch_chunk_reuses_source_import_keys,
                 cross_account_config_and_export_identity_binding,
                 claim_unclaimed_and_merge_aliases_concurrent_safe,
                 item10_empty_payload_missing_seq_backfill_and_finite_2004000,
                 item11_getmultimsg_non_ratelimit_error_triggers_fallback,
                 item12_13_15_symlink_toctou_log_redaction_and_unavailable_status,
                 bridge_discovery_verification_and_fallback,
                 getmultimsg_drop_triggers_tier1_fallback,
                 group_seq1_firstpage_drain_and_congestion_max_rounds,
                 silent_failure_and_truncation_guards,
                 concurrency_and_zombie_node_guards,
                 account_cold_start_and_legacy_v1_filtering,
                 tier2_group_seq_congestion_gap_and_watermark,
                 tier2_friend_dm_opaque_msgid_and_elements,
                 scoped_transactional_recleanse_and_idempotency,
                 batch_recleanse_multi_peer_deferred_rebuild,
                 dual_account_isolation_and_v1_migration,
                 state_machine_boundaries,
                 headless_launcher_pipe_and_quick_login,
                 stop_qce_node_cleanup,
                 resources_storage_governance,
                 streaming_json_bundle_and_failure_contract,
                 structured_attribution_and_elem_path,
                 symlink_export_dir_and_batch_persist,
                 gap_no_skip_and_cancel, empty_group_no_backfill_loop, account_scoped_dm_checkpoints,
                 no_older_messages, rate_limit_backfill, friend_export, real_error_surfacing,
                 discovery, isolation, passwordless, control, incremental, auto_close,
                 cancel_before_ready, readiness_failure):
        if len(sys.argv) == 2 or case.__name__ == sys.argv[2]:
            case(binary)

    if len(sys.argv) == 3 and sys.argv[2] == "browser":
        browser(binary)
    if len(sys.argv) == 3 and sys.argv[2] == "signed":
        signed(binary)
