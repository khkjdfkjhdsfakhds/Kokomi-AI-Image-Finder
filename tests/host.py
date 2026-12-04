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
    try:
        arguments = shlex.split(command)
        actual_executable = Path(arguments[0]).resolve(strict=True)
        expected_executable = Path(executable).resolve(strict=True)
        expected_data = Path(data).resolve(strict=True)
    except (IndexError, OSError, ValueError):
        return False

    if actual_executable != expected_executable:
        return False

    data_values = []
    for index, argument in enumerate(arguments[1:], start=1):
        if argument == "--data-dir" and index + 1 < len(arguments):
            data_values.append(arguments[index + 1])
        elif argument.startswith("--data-dir="):
            data_values.append(argument.partition("=")[2])
    if len(data_values) != 1:
        return _raw_data_dir_matches(command, expected_data)
    try:
        if Path(data_values[0]).resolve(strict=True) == expected_data:
            return True
    except (OSError, ValueError):
        pass
    return _raw_data_dir_matches(command, expected_data)


def _raw_data_dir_matches(command, expected_data):
    expected_paths = [str(expected_data)]
    if str(expected_data).startswith("/private/tmp/"):
        expected_paths.append(str(expected_data).replace("/private/tmp/", "/tmp/", 1))

    occurrences = []
    cursor = 0
    while True:
        index = command.find("--data-dir", cursor)
        if index < 0:
            break
        cursor = index + len("--data-dir")
        if index > 0 and not command[index - 1].isspace():
            continue
        if cursor < len(command) and command[cursor] == "=":
            value_start = cursor + 1
        elif cursor < len(command) and command[cursor].isspace():
            while cursor < len(command) and command[cursor].isspace():
                cursor += 1
            value_start = cursor
        else:
            continue

        matched = any(
            command.startswith(path, value_start)
            and (value_start + len(path) == len(command)
                 or command[value_start + len(path)].isspace())
            for path in expected_paths
        )
        occurrences.append(matched)
    return len(occurrences) == 1 and occurrences[0]


def signal_backend(process, binary, data, number):
    if process.poll() is not None:
        return
    command = subprocess.check_output(["ps", "-ww", "-p", str(process.pid), "-o", "command="], text=True)
    if not fixture_command(command, binary, data):
        raise AssertionError("Refusing to signal a process outside this backend fixture")
    process.send_signal(number)


def test(binary):
    before = set(binary.parent.rglob("*"))
    with tempfile.TemporaryDirectory(prefix="kokomi-host-", dir="/tmp") as tmp:
        home = Path(tmp)
        data = home / "数据 state"
        data.mkdir(parents=True)
        command = shlex.join([str(binary), f"--data-dir={data}"])
        assert fixture_command(command, binary, data)
        ps_style_command = f"{binary} --data-dir={data} --port=123"
        assert fixture_command(ps_style_command, binary, data)
        assert not fixture_command(f"{binary} --data-dir={data}-prefix --port=123", binary, data)
        assert fixture_command(command, binary, Path(str(data).replace("/tmp/", "/private/tmp/", 1)))
        executable_alias = home / "backend alias"
        executable_alias.symlink_to(binary)
        assert fixture_command(shlex.join([str(executable_alias), "--data-dir", str(data)]), binary, data)
        assert not fixture_command(shlex.join([str(binary) + "-prefix", f"--data-dir={data}"]), binary, data)
        assert not fixture_command(shlex.join([str(binary), f"--data-dir={data}-prefix"]), binary, data)
        print("PASS fixture command identity rejects executable and data-directory prefixes")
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
