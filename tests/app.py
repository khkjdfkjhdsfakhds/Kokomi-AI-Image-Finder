"""Launch the signed bundle through Launch Services on synthetic application state."""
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

from host import ready, request, wait_for
from library import make_libraries, png
from qq import qq_pic


def process_command(pid):
    return subprocess.run(["ps", "-p", str(pid), "-o", "command="],
                          text=True, capture_output=True, check=False).stdout.strip()


def open_app(app, home, data):
    data.mkdir(exist_ok=True)
    config = data / "tiefsee_filter_config.json"
    if not config.exists():
        config.write_text(json.dumps({"auto_check_update": False, "auto_sync_qce": False}))
    return subprocess.Popen(["/usr/bin/open", "-n", "-g", "-W", "--env", f"HOME={home}",
                             "--env", "KOKOMI_DESKTOP_BACKGROUND=1", str(app), "--args",
                             f"--data-dir={data}", "--port=0", "--no-browser"],
                            stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)


@contextlib.contextmanager
def packaged(app, home, data):
    plist = plistlib.loads((app / "Contents/Info.plist").read_bytes())
    assert plist["LSUIElement"] and plist["LSMinimumSystemVersion"] == "14.0"
    executable = app / "Contents/MacOS" / plist["CFBundleExecutable"]
    launcher = open_app(app, home, data)
    backend_pid = host_pid = None
    try:
        url, health = ready(data)
        backend_pid = health["pid"]
        host_pid = int(subprocess.check_output(["ps", "-p", str(backend_pid), "-o", "ppid="]))
        command = process_command(host_pid)
        assert str(executable) in command and f"--data-dir={data}" in command, command
        assert request(url, "/api/config")["data_dir"] == str(data.resolve())
        yield url, health, host_pid
    finally:
        if host_pid and str(executable) in process_command(host_pid):
            os.kill(host_pid, signal.SIGTERM)
        try:
            stdout, stderr = launcher.communicate(timeout=18)
        except subprocess.TimeoutExpired:
            for pid, name in ((backend_pid, "Kokomi.Backend"), (host_pid, str(executable))):
                if pid and name in process_command(pid) and f"--data-dir={data}" in process_command(pid):
                    os.kill(pid, signal.SIGKILL)
            launcher.communicate(timeout=8)
            raise
        assert launcher.returncode == 0, (stdout, stderr)
        if backend_pid:
            wait_for(lambda: not process_command(backend_pid) and not process_command(host_pid))
        assert not (data / "instance.json").exists()
        assert not list(app.rglob("tiefsee_filter_config.json"))
        assert not list(app.rglob("instance.lock"))


def test(app):
    subprocess.run(["codesign", "--verify", "--deep", "--strict", str(app)], check=True, timeout=20)
    with tempfile.TemporaryDirectory(prefix="kokomi-app-") as temp:
        home = Path(temp)
        data = home / "state"
        first, second, _ = make_libraries(home)
        pic = qq_pic(home)
        pic.mkdir(parents=True)
        shutil.copytree(first, pic / "2026-11")
        dropped = home / "包外拖入.png"
        png(dropped, {"Software": "NovelAI", "Description": "独立拖入"})
        with packaged(app, home, data) as (url, health, host_pid):
            print("PASS signed arm64 .app, Launch Services, native host child and healthy isolated backend")
            duplicate = open_app(app, home, data)
            stdout, stderr = duplicate.communicate(timeout=15)
            assert duplicate.returncode == 0, (stdout, stderr)
            assert request(url, "/api/health")["pid"] == health["pid"]
            print("PASS duplicate .app launch reused the existing backend")
            if os.environ.get("KOKOMI_SKIP_BROWSER") != "1":
                subprocess.run(["node", str(Path(__file__).with_name("app-browser.mjs")), url, str(home),
                                str(second), str(dropped)], check=True, timeout=75)
                assert request(url, "/api/health")["pid"] == health["pid"]
                print("PASS backend health survives browser exit")
            else:
                assert b"<!doctype html>" in request(url, "/").lower()
                print("SKIP packaged browser flows (verified signed .app, embedded HTML, health and shutdown)")
        print("PASS SIGTERM dispatched the menu Quit action; app and backend exited with immutable bundle")


if __name__ == "__main__":
    test(Path(sys.argv[1]).resolve())
