"""Exercise the compiled backend with synthetic state and real loopback sockets."""
import contextlib
import json
import os
from pathlib import Path
import shlex
import signal
import socket
import subprocess
import tempfile
import time
from urllib.request import Request, urlopen


def record_api_access(route):
    evidence = os.environ.get("KOKOMI_API_EVIDENCE")
    path = route.partition("?")[0]
    if evidence and path.startswith("/api/"):
        with open(evidence, "a") as out:
            out.write(path + "\n")


def request(url, route, body=None, timeout=3):
    payload = None if body is None else json.dumps(body).encode()
    req = Request(url + route, payload, {"Content-Type": "application/json"})
    with urlopen(req, timeout=timeout) as result:
        data = result.read()
        record_api_access(route)
        return json.loads(data) if result.headers.get_content_type() == "application/json" else data


def wait_for(check, seconds=12):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        try:
            value = check()
            if value:
                return value
        except (OSError, ValueError, KeyError):
            pass
        time.sleep(0.05)
    raise AssertionError("Timed out waiting for " + check.__name__)


def start(binary, home, data, port=0, env=None, args=()):
    test_data = data or home / "Library/Application Support/Kokomi-AI-Image-Finder"
    test_data.mkdir(parents=True, exist_ok=True)
    config = test_data / "tiefsee_filter_config.json"
    if not config.exists():
        config.write_text(json.dumps({"auto_check_update": False}))
    command = [str(binary), "--no-browser", f"--port={port}", f"--data-dir={test_data}", *args]
    return subprocess.Popen(command, cwd=home, env={**os.environ, "HOME": str(home), **(env or {})},
                            stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)


def ready(data):
    def healthy():
        port = json.loads((data / "instance.json").read_text(encoding="utf-8-sig"))["port"]
        url = f"http://127.0.0.1:{port}"
        return (url, request(url, "/api/health"))
    return wait_for(healthy)


@contextlib.contextmanager
def backend(binary, home, data, port=0, env=None, args=()):
    process = start(binary, home, data, port, env, args)
    actual = data or home / "Library/Application Support/Kokomi-AI-Image-Finder"
    try:
        url, health = ready(actual)
        assert health["pid"] == process.pid, health
        yield process, url, actual
    finally:
        if process.poll() is None:
            command = subprocess.check_output(["ps", "-ww", "-p", str(process.pid), "-o", "command="], text=True)
            if not fixture_command(command, binary.resolve(), actual):
                raise AssertionError("Refusing to signal a process outside this backend fixture")
            process.terminate()
        stdout, stderr = process.communicate(timeout=12)
        assert process.returncode == 0, (process.returncode, stdout, stderr)


def fixture_command(command, executable, data):
    parts = shlex.split(command)
    return bool(parts) and Path(parts[0]).resolve() == executable.resolve() and f"--data-dir={data}" in parts


def signal_backend(process, binary, data, number):
    if process.poll() is not None:
        return
    command = subprocess.check_output(["ps", "-ww", "-p", str(process.pid), "-o", "command="], text=True)
    if not fixture_command(command, binary, data):
        raise AssertionError("Refusing to signal a process outside this backend fixture")
    process.send_signal(number)


def test(binary):
    before = set(binary.parent.rglob("*"))
    with tempfile.TemporaryDirectory(prefix="kokomi-host-") as tmp:
        home = Path(tmp)
        data = home / "数据 state"
        with socket.socket() as occupied:
            occupied.bind(("127.0.0.1", 0))
            occupied.listen()
            blocked = occupied.getsockname()[1]
            with backend(binary, home, data, blocked) as (process, url, _):
                assert int(url.rsplit(":", 1)[-1]) != blocked
                config = request(url, "/api/config")
                assert config["data_dir"] == str(data.resolve())
                assert config["handle_noinherit"]
                print(f"PASS occupied port {blocked} switched to {url.rsplit(':', 1)[1]}")
                assert b"<!doctype html>" in request(url, "/").lower()
                assert request(url, "/api/set_options", {"page_size": 73, "auto_sync_qce": False})["ok"]
                duplicate = start(binary, home, data)
                stdout, stderr = duplicate.communicate(timeout=12)
                assert duplicate.returncode == 0 and url in stdout, (stdout, stderr)
                assert request(url, "/api/health")["pid"] == process.pid
                assert request(url, "/api/set_options", {"grid_cols": 5})["ok"]
                assert request(url, "/api/shutdown", {})["ok"]
                assert process.wait(timeout=12) == 0
                assert not (data / "instance.json").exists()
                print("PASS loopback fallback, single instance, embedded UI, HTTP shutdown")

        with backend(binary, home, data) as (_, url, _):
            assert request(url, "/api/config")["page_size"] == 73
            assert request(url, "/api/config")["grid_cols"] == 5
            assert list(data.glob("tiefsee_filter_config.json.bak"))
            assert not list(data.glob("*.tmp"))
            assert json.loads((data / "tiefsee_filter_config.json").read_text(encoding="utf-8-sig"))["page_size"] == 73
            print("PASS config survives restart and atomic replacement")

        with backend(binary, home, None) as (process, url, default):
            assert request(url, "/api/config")["data_dir"] == str(default.resolve())
            signal_backend(process, binary, default, signal.SIGTERM)
            assert process.wait(timeout=12) == 0
            assert not (default / "instance.json").exists()
            print("PASS Application Support default and clean SIGTERM")

    assert set(binary.parent.rglob("*")) == before
    print("PASS executable directory unchanged (5 checks)")


if __name__ == "__main__":
    import sys
    test(Path(sys.argv[1]).resolve())
