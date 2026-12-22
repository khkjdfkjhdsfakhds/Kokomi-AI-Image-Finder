"""T8 (#31) tests: LaunchAgent AutoStart, Takoma import/focus, Finder/viewer parity, and dual-account QCE non-regression."""
import json
import os
from pathlib import Path
import plistlib
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import uuid
from urllib.error import HTTPError

from PIL import Image, PngImagePlugin

from desktop import _capture_running_viewers, _close_fixture_windows
from host import backend, request, wait_for
from images import drop, picture, scan, scramble_square, stealth
from library import png
import qce as qce_mod


def _make_fake_app_bundle(parent, name="Kokomi-AI-Image-Finder.app",
                          bundle_id="io.github.khkjdfkjhdsfakhds.kokomi-image-finder"):
    app = Path(parent) / name
    macos_dir = app / "Contents" / "MacOS"
    macos_dir.mkdir(parents=True, exist_ok=True)
    exe = macos_dir / "KokomiMenu"
    exe.write_text("#!/bin/sh\nexit 0\n", encoding="utf-8")
    exe.chmod(0o755)
    (app / "Contents" / "Info.plist").write_bytes(plistlib.dumps({
        "CFBundleExecutable": "KokomiMenu",
        "CFBundleIdentifier": bundle_id,
        "CFBundleName": "Kokomi AI Image Finder",
        "CFBundlePackageType": "APPL",
    }))
    return app, exe


def _assert_zero_error_logs(data_dir):
    log_path = Path(data_dir) / "运行日志.log"
    if not log_path.exists():
        return
    text = log_path.read_text(encoding="utf-8-sig")
    errors = [ln for ln in text.splitlines() if "[ERROR]" in ln]
    assert not errors, "Unexpected [ERROR] lines in log:\n" + "\n".join(errors)


def test_launchagent_autostart(binary):
    """Slice 1: isolated LaunchAgent lifecycle, independent status fields, target repair, and installed-target overwrite guard."""
    real_agents = Path.home() / "Library" / "LaunchAgents"
    real_before = sorted(p.name for p in real_agents.glob("*.plist")) if real_agents.is_dir() else []

    with tempfile.TemporaryDirectory(prefix="kokomi-t8-autostart-", dir="/tmp") as tmp:
        root = Path(tmp).resolve()
        home = root / "home"
        home.mkdir()
        agents_dir = root / "LaunchAgents"
        label = "io.github.khkjdfkjhdsfakhds.kokomi-image-finder.test." + uuid.uuid4().hex[:12]
        plist_path = agents_dir / f"{label}.plist"

        app_v1, exe_v1 = _make_fake_app_bundle(root / "InstallV1")
        data = root / "state"
        env_v1 = {
            "KOKOMI_TEST_LAUNCHAGENTS_DIR": str(agents_dir),
            "KOKOMI_TEST_LAUNCHAGENT_LABEL": label,
            "KOKOMI_TEST_APP_BUNDLE_PATH": str(app_v1),
        }

        # 1) Fresh state -> enable -> plist written with --no-browser & RunAtLoad=true -> target deletion reported separately
        with backend(binary, home, data, env=env_v1) as (_, url, runtime):
            st0 = request(url, "/api/autostart")
            assert st0.get("ok") is True, st0
            assert st0["enabled"] is False, st0
            assert st0["plist_exists"] is False, st0
            assert st0["target_path"] == "", st0
            assert st0["target_valid"] is False, st0
            assert request(url, "/api/config").get("autostart") is False

            on_res = request(url, "/api/autostart", {"enabled": True})
            assert on_res.get("ok") is True and not on_res.get("error"), on_res
            assert on_res["enabled"] is True, on_res
            assert on_res["plist_exists"] is True, on_res
            assert Path(on_res["target_path"]).resolve() == exe_v1.resolve(), on_res
            assert on_res["target_valid"] is True, on_res
            assert plist_path.is_file(), f"Expected plist at {plist_path}"

            parsed = plistlib.loads(plist_path.read_bytes())
            assert parsed["Label"] == label, parsed
            assert parsed["RunAtLoad"] is True, parsed
            prog_args = parsed["ProgramArguments"]
            assert Path(prog_args[0]).resolve() == exe_v1.resolve(), prog_args
            assert "--no-browser" in prog_args, prog_args
            assert request(url, "/api/config").get("autostart") is True

            # Remove the target bundle while plist remains -> desired state & plist_exists stay true, target_valid becomes false
            shutil.rmtree(app_v1)
            stale = request(url, "/api/autostart")
            assert stale.get("ok") is True, stale
            assert stale["enabled"] is True, stale
            assert stale["plist_exists"] is True, stale
            assert Path(stale["target_path"]) == Path(on_res["target_path"]), stale
            assert stale["target_valid"] is False, stale
            _assert_zero_error_logs(runtime)

        # 2) Moved/upgraded .app bundle startup repairs stale target path automatically
        app_v2, exe_v2 = _make_fake_app_bundle(root / "InstallV2")
        env_v2 = {
            "KOKOMI_TEST_LAUNCHAGENTS_DIR": str(agents_dir),
            "KOKOMI_TEST_LAUNCHAGENT_LABEL": label,
            "KOKOMI_TEST_APP_BUNDLE_PATH": str(app_v2),
        }
        with backend(binary, home, data, env=env_v2) as (_, url, runtime):
            repaired = request(url, "/api/autostart")
            assert repaired.get("ok") is True, repaired
            assert repaired["enabled"] is True, repaired
            assert repaired["plist_exists"] is True, repaired
            assert Path(repaired["target_path"]).resolve() == exe_v2.resolve(), repaired
            assert repaired["target_valid"] is True, repaired
            parsed_v2 = plistlib.loads(plist_path.read_bytes())
            assert Path(parsed_v2["ProgramArguments"][0]).resolve() == exe_v2.resolve(), parsed_v2

            # Disable -> removes plist and updates desired state
            off_res = request(url, "/api/autostart", {"enabled": False})
            assert off_res.get("ok") is True and not off_res.get("error"), off_res
            assert off_res["enabled"] is False, off_res
            assert off_res["plist_exists"] is False, off_res
            assert off_res["target_path"] == "", off_res
            assert off_res["target_valid"] is False, off_res
            assert not plist_path.exists(), "Disabling autostart must remove plist"
            _assert_zero_error_logs(runtime)

        # 3) Overwrite Guard: existing installed /Applications/Kokomi-AI-Image-Finder.app target
        #    MUST NOT be overwritten or deleted by --dev, /tmp, or worktree/build-output bundles!
        installed_exe = "/Applications/Kokomi-AI-Image-Finder.app/Contents/MacOS/KokomiMenu"
        agents_dir.mkdir(parents=True, exist_ok=True)
        protected_bytes = plistlib.dumps({
            "Label": label,
            "ProgramArguments": [installed_exe, "--no-browser", "--autostart"],
            "RunAtLoad": True,
        })
        plist_path.write_bytes(protected_bytes)

        guard_cases = [
            ("dev-flag", ["--dev"], {"KOKOMI_TEST_APP_BUNDLE_PATH": str(app_v2)}),
            ("temp-bundle", [], {"KOKOMI_TEST_APP_BUNDLE_PATH": str(app_v2)}),
            ("worktree-raw-binary", [], {}),
        ]
        for case_name, extra_args, extra_env in guard_cases:
            guard_data = root / f"guard-state-{case_name}"
            guard_env = {
                "KOKOMI_TEST_LAUNCHAGENTS_DIR": str(agents_dir),
                "KOKOMI_TEST_LAUNCHAGENT_LABEL": label,
                **extra_env,
            }
            with backend(binary, home, guard_data, env=guard_env, args=tuple(extra_args)) as (_, url, runtime):
                # Startup FixAutoStartPath must NOT have touched the installed /Applications target
                assert plist_path.read_bytes() == protected_bytes, f"{case_name}: startup clobbered installed plist"
                st_guard = request(url, "/api/autostart")
                assert st_guard["plist_exists"] is True, (case_name, st_guard)
                assert st_guard["target_path"] == installed_exe, (case_name, st_guard)

                refused_on = request(url, "/api/autostart", {"enabled": True})
                assert refused_on.get("error") and refused_on.get("refused") is True, (case_name, refused_on)
                assert plist_path.read_bytes() == protected_bytes, f"{case_name}: enable clobbered installed plist"

                refused_off = request(url, "/api/autostart", {"enabled": False})
                assert refused_off.get("error") and refused_off.get("refused") is True, (case_name, refused_off)
                assert plist_path.read_bytes() == protected_bytes, f"{case_name}: disable deleted installed plist"
                _assert_zero_error_logs(runtime)

    real_after = sorted(p.name for p in real_agents.glob("*.plist")) if real_agents.is_dir() else []
    assert real_after == real_before, (real_before, real_after)
    print("PASS Slice 1: LaunchAgent AutoStart lifecycle, independent status fields, target repair, and overwrite guard")


def _compile_pasteboard_helpers(temp_dir):
    readback = Path(temp_dir) / "read-pasteboard"
    swift_read = Path(__file__).with_name("PasteboardRead.swift")
    subprocess.run(["swiftc", "-O", str(swift_read), "-o", str(readback)], timeout=45, check=True)

    mutator_src = Path(temp_dir) / "PasteboardMutate.swift"
    mutator_src.write_text(
        'import AppKit\n'
        'let args = CommandLine.arguments\n'
        'let pb = NSPasteboard(name: .init(args[1]))\n'
        'pb.clearContents()\n'
        'pb.setString(args.count > 2 ? args[2] : "overwritten-by-other-app", forType: .string)\n',
        encoding="utf-8",
    )
    mutator = Path(temp_dir) / "mutate-pasteboard"
    subprocess.run(["swiftc", "-O", str(mutator_src), "-o", str(mutator)], timeout=45, check=True)
    return readback, mutator


def _write_takoma_opener_script(script_path, state_file, log_file, mutator_bin):
    script_path.write_text(
        f"""#!{sys.executable}
import json, os, subprocess, sys, time
from pathlib import Path

action = sys.argv[1] if len(sys.argv) > 1 else ""
target_url = sys.argv[2] if len(sys.argv) > 2 else ""
cfg = json.loads(Path({str(state_file)!r}).read_text(encoding="utf-8"))
mode = cfg.get("mode", "focused")
browser = cfg.get("browser", "Google Chrome")
delay = float(cfg.get("delay", 0.0))
log_path = Path({str(log_file)!r})

start_ts = time.time()
active_marker = log_path.with_suffix(".active")
if action == "focus":
    if mode == "timeout":
        pid_file = cfg.get("pid_file")
        if pid_file:
            Path(pid_file).write_text(str(os.getpid()), encoding="utf-8")
        time.sleep(15.0)
        print(json.dumps({{"focused": False, "status": "timeout"}}))
        sys.exit(0)
    overlapped = False
    try:
        active_marker.mkdir()
    except FileExistsError:
        overlapped = True
    try:
        if delay > 0:
            time.sleep(delay)
        if mode == "overwrite":
            pb_name = os.environ.get("KOKOMI_TEST_PASTEBOARD") or os.environ.get("KOKOMI_PASTEBOARD_NAME") or ""
            subprocess.run([{str(mutator_bin)!r}, pb_name, "hijacked"], check=True)
        end_ts = time.time()
        with log_path.open("a", encoding="utf-8") as fh:
            fh.write(json.dumps({{"action": action, "url": target_url, "mode": mode, "start": start_ts, "end": end_ts, "pid": os.getpid(), "overlapped": overlapped}}) + "\\n")
    finally:
        if not overlapped:
            try:
                active_marker.rmdir()
            except OSError:
                pass
    if mode in ("focused", "overwrite"):
        print(json.dumps({{"focused": True, "browser": browser}}))
        sys.exit(0)
    if mode == "denied":
        sys.stderr.write("execution error: Google Chrome got an error: Not authorized to send Apple events to Google Chrome. (-1743)\\n")
        sys.exit(1)
    print(json.dumps({{"focused": False, "status": "not_found"}}))
    sys.exit(0)
elif action == "open":
    end_ts = time.time()
    with log_path.open("a", encoding="utf-8") as fh:
        fh.write(json.dumps({{"action": action, "url": target_url, "mode": mode, "start": start_ts, "end": end_ts, "pid": os.getpid()}}) + "\\n")
    if cfg.get("open_fail"):
        sys.stderr.write("simulated browser open failure\\n")
        sys.exit(1)
    print(json.dumps({{"opened": True, "browser": cfg.get("open_browser", "Default Browser")}}))
    sys.exit(0)
elif action in ("focus_app", "open_app"):
    end_ts = time.time()
    with log_path.open("a", encoding="utf-8") as fh:
        fh.write(json.dumps({{"action": action, "bundle": target_url, "mode": mode, "start": start_ts, "end": end_ts, "pid": os.getpid()}}) + "\\n")
    if cfg.get("fail_app"):
        sys.stderr.write("simulated pwa open failure\\n")
        sys.exit(1)
    print(json.dumps({{"ok": True, "action": action, "bundle": target_url}}))
    sys.exit(0)
elif action == "paste":
    paste_mode = cfg.get("paste_mode", "denied")
    t_kind = sys.argv[2] if len(sys.argv) > 2 else ""
    t_match = sys.argv[3] if len(sys.argv) > 3 else ""
    fresh_open = sys.argv[4] if len(sys.argv) > 4 else "0"
    exp_cc = sys.argv[5] if len(sys.argv) > 5 else "-1"
    if cfg.get("log_paste"):
        with log_path.open("a", encoding="utf-8") as fh:
            fh.write(json.dumps({{"action": action, "target_kind": t_kind, "target_match": t_match, "fresh_open": fresh_open, "expected_cc": exp_cc}}) + "\\n")
    if paste_mode == "pasted":
        print(json.dumps({{"ok": True, "trusted": True, "pasted": True, "clipboard_intact": True, "reason": ""}}))
    elif paste_mode == "overwrite":
        pb_name = os.environ.get("KOKOMI_TEST_PASTEBOARD") or os.environ.get("KOKOMI_PASTEBOARD_NAME") or ""
        subprocess.run([{str(mutator_bin)!r}, pb_name, "hijacked-during-paste"], check=True)
        print(json.dumps({{"ok": True, "trusted": True, "pasted": False, "clipboard_intact": False, "reason": "clipboard_changed"}}))
    elif paste_mode in ("focus_lost", "page_not_ready", "not_frontmost"):
        print(json.dumps({{"ok": True, "trusted": True, "pasted": False, "clipboard_intact": True, "reason": paste_mode}}))
    else:
        print(json.dumps({{"ok": True, "trusted": False, "pasted": False, "clipboard_intact": True, "reason": "accessibility_denied"}}))
    sys.exit(0)
sys.exit(2)
""",
        encoding="utf-8",
    )
    script_path.chmod(0o755)


def test_takoma_import_and_focus(binary):
    """Slice 2: serialized Takoma import/focus, Tomato metadata-preserving pasteboard readback, 3s hard-kill timeout, denied, fallback open, and clipboard-intact detection."""
    with tempfile.TemporaryDirectory(prefix="kokomi-t8-takoma-", dir="/tmp") as tmp:
        root = Path(tmp).resolve()
        home = root / "home"
        home.mkdir()
        lib = home / "lib"
        lib.mkdir()

        # Fixture 1: Normal NovelAI PNG with tEXt chunks
        base_img = picture()
        nai_png = lib / "nai_plain.png"
        meta = PngImagePlugin.PngInfo()
        meta.add_text("Software", "NovelAI")
        meta.add_text("Description", "1girl, silver hair, takoma_plain_marker")
        meta.add_text("Comment", json.dumps({"prompt": "1girl, silver hair, takoma_plain_marker", "steps": 28, "seed": 424242}))
        base_img.save(nai_png, format="PNG", pnginfo=meta)

        # Fixture 2: Second normal PNG for concurrent serialization test
        second_png = lib / "nai_second.png"
        meta2 = PngImagePlugin.PngInfo()
        meta2.add_text("Software", "NovelAI")
        meta2.add_text("Description", "1girl, golden eyes, takoma_second_marker")
        base_img.save(second_png, format="PNG", pnginfo=meta2)

        # Fixture 3: Tomato-scrambled image containing Stealth PNG alpha metadata
        alpha_img = stealth(base_img, True)
        tomato_png = lib / "tomato_takoma.png"
        scramble_square(alpha_img).save(tomato_png, format="PNG", compress_level=0)

        readback, mutator = _compile_pasteboard_helpers(root)
        board = "com.kokomi.t8.takoma." + uuid.uuid4().hex
        opener_state = root / "opener_state.json"
        opener_log = root / "opener_log.jsonl"
        opener_script = root / "takoma_opener.py"
        _write_takoma_opener_script(opener_script, opener_state, opener_log, mutator)

        def set_opener(**kwargs):
            opener_state.write_text(json.dumps(kwargs), encoding="utf-8")

        env = {
            "KOKOMI_TEST_PASTEBOARD": board,
            "KOKOMI_TEST_TAKOMA_OPENER": str(opener_script),
            "KOKOMI_DESKTOP_BACKGROUND": "1",
        }
        try:
            with backend(binary, home, root / "state", env=env) as (_, url, runtime):
                records = scan(url, lib)
                plain_id = records["nai_plain.png"]["id"]
                second_id = records["nai_second.png"]["id"]
                tomato_id = records["tomato_takoma.png"]["id"]
                wait_for(lambda: tomato_id in request(url, "/api/tomato_flags", {"ids": [tomato_id]})["ids"])

                # 1) /api/takoma_focus outcomes: focused, not_found->open, timeout (3s hard-kill)->open, denied->open
                set_opener(mode="focused", browser="Google Chrome")
                f_ok = request(url, "/api/takoma_focus", {})
                assert f_ok.get("ok") is True and f_ok.get("focused") is True and f_ok.get("opened") is False, f_ok
                assert f_ok.get("browser") == "Google Chrome" and not f_ok.get("error"), f_ok

                set_opener(mode="not_found", open_browser="Safari")
                f_open = request(url, "/api/takoma_focus", {})
                assert f_open.get("ok") is True and f_open.get("focused") is False and f_open.get("opened") is True, f_open

                timeout_pid_file = root / "timeout_focus.pid"
                set_opener(mode="timeout", pid_file=str(timeout_pid_file))
                t0 = time.monotonic()
                f_to = request(url, "/api/takoma_focus", {}, timeout=10)
                elapsed = time.monotonic() - t0
                assert 2.5 <= elapsed <= 5.5, f"Expected ~3s bounded timeout, got {elapsed:.2f}s"
                assert f_to.get("ok") is True and f_to.get("focused") is False and f_to.get("opened") is True, f_to
                assert f_to.get("focus_status") == "timeout", f_to
                assert timeout_pid_file.exists(), "Timeout opener never started"
                killed_pid = int(timeout_pid_file.read_text(encoding="utf-8").strip())
                # Verify child process was hard-killed
                wait_for(lambda: subprocess.run(["kill", "-0", str(killed_pid)], stderr=subprocess.DEVNULL).returncode != 0, seconds=3)

                set_opener(mode="denied")
                f_den = request(url, "/api/takoma_focus", {})
                assert f_den.get("ok") is True and f_den.get("focused") is False and f_den.get("opened") is True, f_den
                assert f_den.get("focus_status") == "denied", f_den

                # 2) /api/takoma_import on normal NovelAI PNG -> focused, clipboard_intact, pasteboard PNG preserves tEXt metadata!
                set_opener(mode="focused", browser="Safari")
                imp_plain = request(url, "/api/takoma_import", {"id": plain_id}, timeout=10)
                assert imp_plain.get("ok") is True and imp_plain.get("copied") is True, imp_plain
                assert imp_plain.get("focused") is True and imp_plain.get("opened") is False, imp_plain
                assert imp_plain.get("clipboard_intact") is True and imp_plain.get("pasted") is False, imp_plain
                assert "⌘V" in (imp_plain.get("hint") or ""), imp_plain
                assert imp_plain.get("browser") == "Safari" and not imp_plain.get("error"), imp_plain

                pb_png = root / "pb_plain.png"
                pb_info = json.loads(subprocess.check_output([str(readback), board, str(pb_png)], timeout=5))
                assert Path(pb_info["path"]).resolve() == nai_png.resolve(), pb_info
                re_plain = drop(url, pb_png)
                assert re_plain.get("source") == "novelai" and "takoma_plain_marker" in (re_plain.get("raw") or re_plain.get("prompt") or ""), re_plain

                # 3) /api/takoma_import on Tomato-scrambled image -> restored PNG + metadata preserved on pasteboard!
                set_opener(mode="focused", browser="Arc")
                imp_tom = request(url, "/api/takoma_import", {"id": tomato_id}, timeout=10)
                assert imp_tom.get("ok") is True and imp_tom.get("copied") is True, imp_tom
                assert imp_tom.get("focused") is True and imp_tom.get("clipboard_intact") is True, imp_tom
                assert "⌘V" in (imp_tom.get("hint") or ""), imp_tom

                pb_tom = root / "pb_tomato.png"
                pb_tom_info = json.loads(subprocess.check_output([str(readback), board, str(pb_tom)], timeout=5))
                assert Path(pb_tom_info["path"]).name == "tomato_takoma_已还原.png", pb_tom_info
                assert Image.open(pb_tom).tobytes() == alpha_img.tobytes(), "Pasteboard PNG must be unscrambled"
                assert Image.open(pb_tom_info["path"]).tobytes() == alpha_img.tobytes(), "Pasteboard fileURL must be unscrambled"
                re_tom = drop(url, pb_tom)
                assert re_tom.get("source") == "novelai" and not re_tom.get("untomato"), f"Restored PNG should carry recovered Stealth metadata directly: {re_tom}"

                # 4) /api/takoma_import fallback open + denied + clipboard overwritten mid-operation
                set_opener(mode="not_found")
                imp_open = request(url, "/api/takoma_import", {"id": plain_id}, timeout=10)
                assert imp_open.get("ok") is True and imp_open.get("copied") is True and imp_open.get("focused") is False and imp_open.get("opened") is True, imp_open
                assert imp_open.get("clipboard_intact") is True and "⌘V" in (imp_open.get("hint") or ""), imp_open

                set_opener(mode="denied")
                imp_den = request(url, "/api/takoma_import", {"id": plain_id}, timeout=10)
                assert imp_den.get("ok") is True and imp_den.get("copied") is True and imp_den.get("opened") is True, imp_den
                assert imp_den.get("focus_status") == "denied" and imp_den.get("clipboard_intact") is True, imp_den

                set_opener(mode="overwrite", browser="Brave Browser")
                imp_ov = request(url, "/api/takoma_import", {"id": plain_id}, timeout=10)
                assert imp_ov.get("ok") is True and imp_ov.get("copied") is True and imp_ov.get("focused") is True, imp_ov
                assert imp_ov.get("clipboard_intact") is False, f"Expected clipboard_intact=False after overwrite: {imp_ov}"

                # 5) Serialized concurrent /api/takoma_import requests (strict non-overlapping lock!)
                opener_log.write_text("", encoding="utf-8")
                set_opener(mode="focused", browser="Vivaldi", delay=0.30)
                results = [None, None]
                errs = []

                def worker(idx, rec_id):
                    try:
                        results[idx] = request(url, "/api/takoma_import", {"id": rec_id}, timeout=15)
                    except Exception as exc:
                        errs.append(exc)

                t1 = threading.Thread(target=worker, args=(0, plain_id))
                t2 = threading.Thread(target=worker, args=(1, second_id))
                t1.start()
                time.sleep(0.03)
                t2.start()
                t1.join(timeout=15)
                t2.join(timeout=15)
                assert not errs, errs
                for idx, res in enumerate(results):
                    assert res and res.get("ok") is True and res.get("copied") is True and res.get("clipboard_intact") is True, (idx, res)
                entries = [json.loads(ln) for ln in opener_log.read_text(encoding="utf-8").splitlines() if ln.strip()]
                assert len(entries) == 2, entries
                assert all(not e.get("overlapped") for e in entries), f"Concurrent Takoma imports overlapped! {entries}"
                entries.sort(key=lambda e: e["start"])
                assert entries[0]["end"] <= entries[1]["start"] + 0.005, f"Concurrent Takoma imports overlapped! {entries}"

                # 6) Invalid ID returns error
                bad_imp = request(url, "/api/takoma_import", {"id": -1})
                assert bad_imp.get("error") and not bad_imp.get("ok"), bad_imp

                _assert_zero_error_logs(runtime)
        finally:
            subprocess.run([str(readback), board, "--release"], timeout=5, check=False)
    print("PASS Slice 2: Takoma serialized import/focus, Tomato metadata-preserving copy, 3s hard-kill timeout, denied, open fallback, and clipboard_intact")


def _compile_sleeping_binary(target_path):
    target_path.parent.mkdir(parents=True, exist_ok=True)
    subprocess.run(
        ["cc", "-x", "c", "-", "-o", str(target_path)],
        input="#include <unistd.h>\nint main(void) { sleep(60); return 0; }\n",
        text=True,
        timeout=30,
        check=True,
    )
    target_path.chmod(0o755)


def test_takoma_applescript_and_pwa_priority(binary):
    """Regression: AppleScript &tab& collision fix, real dictionary osacompile, and Takoma PWA prioritization."""
    # 1) Static + live osascript/osacompile checks
    mac_takoma_src = (Path(__file__).resolve().parents[1] / "platform" / "macos" / "MacTakoma.cs").read_text(encoding="utf-8")
    assert '"focused|"' in mac_takoma_src and "& tab &" not in mac_takoma_src, "MacTakoma.cs still contains bare AppleScript tab token"

    chrome_concat = subprocess.check_output(
        ["osascript", "-e", 'tell application "Google Chrome" to return "focused|" & "Google Chrome"'],
        text=True,
        timeout=10,
    ).strip()
    assert chrome_concat == "focused|Google Chrome", f"Unexpected AppleScript string concat: {chrome_concat!r}"

    tier_probe_script = """
on takomaUrlTier(u)
  if u is missing value then return 0
  set s to u as text
  repeat with h in {"https://staging.takoma.app", "https://takoma.app", "https://www.takoma.app"}
    set hText to h as text
    set imgPrefix to hText & "/image"
    if s starts with imgPrefix then
      if (length of s) is (length of imgPrefix) then return 2
      set nextCh to character ((length of imgPrefix) + 1) of s
      if nextCh is "/" or nextCh is "?" or nextCh is "#" then return 2
    end if
    if s is hText or s is (hText & "/") then return 1
    if s starts with (hText & "/?") or s starts with (hText & "/#") then return 1
  end repeat
  return 0
end takomaUrlTier
set outList to {}
repeat with u in {"https://staging.takoma.app/image/", "https://staging.takoma.app/image?a=1", "https://takoma.app/image#top", "https://www.takoma.app/image", "https://staging.takoma.app/", "https://staging.takoma.app", "https://staging.takoma.app/?x=1", "https://staging.takoma.app/admin", "https://staging.takoma.app/images-other", "https://takoma-nai-admin.pages.dev/", missing value}
  set end of outList to (my takomaUrlTier(u) as text)
end repeat
return outList
"""
    tiers_raw = subprocess.check_output(["osascript", "-e", tier_probe_script], text=True, timeout=10).strip()
    assert [x.strip() for x in tiers_raw.split(",")] == ["2", "2", "2", "2", "1", "1", "1", "0", "0", "0", "0"], tiers_raw

    with tempfile.TemporaryDirectory(prefix="kokomi-t8-pwa-", dir="/tmp") as tmp:
        root = Path(tmp).resolve()
        compile_test_scpt = root / "takoma_dict_check.scpt"
        dict_probe = """
if false then
  tell application "Google Chrome"
    set w to window 1
    set curIdx to active tab index of w
    set wIdx to index of w
    set u to URL of tab 1 of w
    set active tab index of w to 1
    if minimized of w then set minimized of w to false
    set index of w to 1
    activate
  end tell
  tell application "Safari"
    set w to window 1
    set curIdx to index of current tab of w
    set wIdx to index of w
    set u to URL of tab 1 of w
    set current tab of w to current tab of w
    if miniaturized of w then set miniaturized of w to false
    set index of w to 1
    activate
  end tell
end if
"""
        subprocess.run(["osacompile", "-o", str(compile_test_scpt), "-e", dict_probe], timeout=10, check=True)

        # 2) Hermetic PWA prioritization tests via KOKOMI_TEST_TAKOMA_APP_DIRS
        home = root / "home"
        lib = home / "lib"
        pwa_dir = root / "pwa_apps"
        home.mkdir()
        lib.mkdir()
        pwa_dir.mkdir()

        nai_png = lib / "pwa_test.png"
        meta = PngImagePlugin.PngInfo()
        meta.add_text("Software", "NovelAI")
        meta.add_text("Description", "1girl, takoma pwa priority")
        picture().save(nai_png, format="PNG", pnginfo=meta)

        # Admin PWA must be excluded strictly by URL
        admin_app = pwa_dir / "Takoma NAI · Admin.app"
        _compile_sleeping_binary(admin_app / "Contents" / "MacOS" / "app_mode_loader")
        (admin_app / "Contents" / "Info.plist").write_bytes(plistlib.dumps({
            "CFBundleName": "Takoma NAI · Admin",
            "CFBundleDisplayName": "Takoma NAI · Admin",
            "CFBundleIdentifier": "com.google.Chrome.app.testadmin",
            "CFBundleExecutable": "app_mode_loader",
            "CrAppModeShortcutURL": "https://takoma-nai-admin.pages.dev/",
        }, fmt=plistlib.FMT_XML))

        readback, mutator = _compile_pasteboard_helpers(root)
        board = "com.kokomi.t8.pwa." + uuid.uuid4().hex
        opener_state = root / "opener_state.json"
        opener_log = root / "opener_log.jsonl"
        opener_script = root / "takoma_opener.py"
        _write_takoma_opener_script(opener_script, opener_state, opener_log, mutator)
        opener_state.write_text(json.dumps({"mode": "focused", "browser": "Google Chrome"}), encoding="utf-8")

        env = {
            "KOKOMI_TEST_PASTEBOARD": board,
            "KOKOMI_TEST_TAKOMA_OPENER": str(opener_script),
            "KOKOMI_TEST_TAKOMA_APP_DIRS": str(pwa_dir),
            "KOKOMI_TEST_TCC_PROTECTED_ROOT": str(lib / "protected_qq"),
            "KOKOMI_DESKTOP_BACKGROUND": "1",
            "KOKOMI_VERIFY_ACCESSIBILITY_SETTINGS": "1",
        }
        running_loader = None
        try:
            with backend(binary, home, root / "state", env=env, args=("--dev",)) as (_, url, runtime):
                # Add a real NovelAI-EXIF JPEG fixture (distinct pixels) to verify metadata preservation on clipboard copy / Takoma import
                from PIL import ImageDraw
                jpg_path = lib / "nai_exif.jpg"
                jpg_im = picture()
                ImageDraw.Draw(jpg_im).rectangle((10, 10, 180, 180), fill=(220, 40, 90))
                jpg_exif = jpg_im.getexif()
                exif_ifd = jpg_exif.get_ifd(0x8769)
                exif_comment = json.dumps({"prompt": "1girl, golden hair, jpeg_takoma_marker", "steps": 28, "seed": 7777})
                exif_ifd[0x9286] = b"ASCII\x00\x00\x00" + exif_comment.encode("utf-8")
                jpg_exif[0x0131] = "NovelAI"
                jpg_exif[0x010E] = "1girl, golden hair, jpeg_takoma_marker"
                jpg_im.save(jpg_path, format="JPEG", quality=92, exif=jpg_exif.tobytes())

                # Add a synthetic TCC-protected QQ container image (distinct pixels)
                prot_root = lib / "protected_qq"
                prot_ori = prot_root / "Ori"
                prot_ori.mkdir(parents=True)
                prot_png = prot_ori / "protected_nai.png"
                prot_im = picture()
                ImageDraw.Draw(prot_im).rectangle((200, 10, 420, 180), fill=(40, 180, 220))
                prot_meta = PngImagePlugin.PngInfo()
                prot_meta.add_text("Software", "NovelAI")
                prot_meta.add_text("Description", "1girl, blue ribbon, tcc_staged_marker")
                prot_meta.add_text("Comment", json.dumps({"prompt": "1girl, blue ribbon, tcc_staged_marker", "steps": 28, "seed": 8888}))
                prot_im.save(prot_png, format="PNG", pnginfo=prot_meta)
                prot_bytes = prot_png.read_bytes()

                records = scan(url, lib)
                rec_id = records["pwa_test.png"]["id"]
                jpg_rec = records["nai_exif.jpg"]
                assert jpg_rec["source"] == "novelai", jpg_rec
                jpg_id = jpg_rec["id"]
                prot_id = records["protected_nai.png"]["id"]

                # Case A: Admin-only PWA ignored -> browser tab focus
                imp_admin = request(url, "/api/takoma_import", {"id": rec_id}, timeout=10)
                assert imp_admin.get("focus_status") == "focused" and imp_admin.get("browser") == "Google Chrome", imp_admin

                # Case B: Installed Chromium XML-plist Takoma PWA prioritized
                opener_log.write_text("", encoding="utf-8")
                chrome_pwa = pwa_dir / "Image Generation - Takoma.app"
                loader_bin = chrome_pwa / "Contents" / "MacOS" / "app_mode_loader"
                _compile_sleeping_binary(loader_bin)
                (chrome_pwa / "Contents" / "Info.plist").write_bytes(plistlib.dumps({
                    "CFBundleName": "Image Generation - Takoma",
                    "CFBundleDisplayName": "Image Generation - Takoma",
                    "CFBundleIdentifier": "com.google.Chrome.beta.app.testtakoma",
                    "CFBundleExecutable": "app_mode_loader",
                    "CrAppModeShortcutURL": "https://staging.takoma.app/image/",
                }, fmt=plistlib.FMT_XML))

                imp_pwa = request(url, "/api/takoma_import", {"id": rec_id}, timeout=10)
                assert imp_pwa.get("ok") and imp_pwa.get("opened") is True and imp_pwa.get("focused") is False, imp_pwa
                assert imp_pwa.get("focus_status") == "opened_pwa" and imp_pwa.get("browser") == "Image Generation - Takoma", imp_pwa
                assert imp_pwa.get("clipboard_intact") is True and "⌘V" in (imp_pwa.get("hint") or ""), imp_pwa
                logs = [json.loads(ln) for ln in opener_log.read_text(encoding="utf-8").splitlines() if ln.strip()]
                assert logs and logs[-1]["action"] == "open_app" and Path(logs[-1]["bundle"]).resolve() == chrome_pwa.resolve(), logs

                # Case C: Running PWA prioritized + auto-paste outcomes (pasted / denied / focus_lost / overwrite)
                safari_pwa = pwa_dir / "Takoma Safari.app"
                _compile_sleeping_binary(safari_pwa / "Contents" / "MacOS" / "WebApp")
                (safari_pwa / "Contents" / "Info.plist").write_bytes(plistlib.dumps({
                    "CFBundleName": "Takoma Safari",
                    "CFBundleDisplayName": "Takoma Safari",
                    "CFBundleIdentifier": "com.apple.Safari.WebApp.testtakoma",
                    "CFBundleExecutable": "WebApp",
                    "Manifest": {"start_url": "https://takoma.app/image/"},
                }, fmt=plistlib.FMT_BINARY))

                running_loader = subprocess.Popen([str(loader_bin)], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
                time.sleep(0.15)
                assert running_loader.poll() is None

                opener_log.write_text("", encoding="utf-8")
                opener_state.write_text(json.dumps({"mode": "focused", "browser": "Google Chrome", "paste_mode": "pasted", "log_paste": True}), encoding="utf-8")
                imp_run = request(url, "/api/takoma_import", {"id": rec_id}, timeout=10)
                assert imp_run.get("ok") and imp_run.get("focused") is True and imp_run.get("opened") is False, imp_run
                assert imp_run.get("pasted") is True and imp_run.get("accessibility_granted") is True, imp_run
                assert imp_run.get("focus_status") == "focused_pwa" and imp_run.get("browser") == "Image Generation - Takoma", imp_run
                assert imp_run.get("clipboard_intact") is True, imp_run
                logs_run = [json.loads(ln) for ln in opener_log.read_text(encoding="utf-8").splitlines() if ln.strip()]
                assert len(logs_run) == 2 and logs_run[0]["action"] == "focus_app" and Path(logs_run[0]["bundle"]).resolve() == chrome_pwa.resolve(), logs_run
                assert logs_run[1]["action"] == "paste" and logs_run[1]["target_kind"] == "pwa" and Path(logs_run[1]["target_match"]).resolve() == chrome_pwa.resolve(), logs_run

                for pmode, want_trusted, want_intact in [("focus_lost", True, True), ("page_not_ready", True, True), ("overwrite", True, False), ("denied", False, True)]:
                    opener_state.write_text(json.dumps({"mode": "focused", "browser": "Google Chrome", "paste_mode": pmode}), encoding="utf-8")
                    res_p = request(url, "/api/takoma_import", {"id": rec_id}, timeout=10)
                    assert res_p.get("ok") is True and res_p.get("pasted") is False, (pmode, res_p)
                    assert res_p.get("accessibility_granted") is want_trusted, (pmode, res_p)
                    assert res_p.get("clipboard_intact") is want_intact, (pmode, res_p)

                # Verify JPEG with EXIF metadata preserves AI prompt in BOTH pasteboard PNG and fileURL during /api/takoma_import,
                # and in pasteboard PNG during /api/copy_image while keeping original .jpg fileURL.
                opener_state.write_text(json.dumps({"mode": "focused", "browser": "Google Chrome", "paste_mode": "pasted"}), encoding="utf-8")
                imp_jpg = request(url, "/api/takoma_import", {"id": jpg_id}, timeout=10)
                assert imp_jpg.get("ok") is True and imp_jpg.get("pasted") is True and imp_jpg.get("clipboard_intact") is True, imp_jpg
                pb_jpg_imp = root / "pb_jpg_imp.png"
                pb_jpg_imp_info = json.loads(subprocess.check_output([str(readback), board, str(pb_jpg_imp)], timeout=5))
                assert pb_jpg_imp_info["path"].endswith("_with_meta.png"), pb_jpg_imp_info
                re_imp_png = drop(url, pb_jpg_imp)
                re_imp_file = drop(url, Path(pb_jpg_imp_info["path"]))
                assert re_imp_png.get("source") == "novelai" and "jpeg_takoma_marker" in (re_imp_png.get("prompt") or ""), re_imp_png
                assert re_imp_file.get("source") == "novelai" and "jpeg_takoma_marker" in (re_imp_file.get("prompt") or ""), re_imp_file

                cp_jpg = request(url, "/api/copy_image", {"id": jpg_id}, timeout=10)
                assert cp_jpg.get("ok") is True and cp_jpg.get("with_bitmap") is True, cp_jpg
                pb_jpg_cp = root / "pb_jpg_cp.png"
                pb_jpg_cp_info = json.loads(subprocess.check_output([str(readback), board, str(pb_jpg_cp)], timeout=5))
                assert Path(pb_jpg_cp_info["path"]).resolve() == jpg_path.resolve(), pb_jpg_cp_info
                re_cp_png = drop(url, pb_jpg_cp)
                assert re_cp_png.get("source") == "novelai" and "jpeg_takoma_marker" in (re_cp_png.get("prompt") or ""), re_cp_png

                # Verify TCC-protected container PNG stages cleanly into drop_cache/copy while unprotected PNG keeps original path
                imp_unprot = request(url, "/api/takoma_import", {"id": rec_id}, timeout=10)
                assert imp_unprot.get("ok") and imp_unprot.get("clipboard_intact") is True, imp_unprot
                pb_unprot_info = json.loads(subprocess.check_output([str(readback), board, str(root / "pb_unprot.png")], timeout=5))
                assert Path(pb_unprot_info["path"]).resolve() == nai_png.resolve(), pb_unprot_info

                imp_prot = request(url, "/api/takoma_import", {"id": prot_id}, timeout=10)
                assert imp_prot.get("ok") and imp_prot.get("clipboard_intact") is True, imp_prot
                pb_prot_info = json.loads(subprocess.check_output([str(readback), board, str(root / "pb_prot.png")], timeout=5))
                staged_imp_path = Path(pb_prot_info["path"]).resolve()
                assert (Path(runtime) / "drop_cache" / "copy").resolve() in staged_imp_path.parents, staged_imp_path
                assert prot_root.resolve() not in staged_imp_path.parents, staged_imp_path
                try:
                    prot_ori.chmod(0o000)
                    assert staged_imp_path.read_bytes() == prot_bytes
                    re_prot = drop(url, staged_imp_path)
                    assert re_prot.get("source") == "novelai" and "tcc_staged_marker" in (re_prot.get("prompt") or ""), re_prot
                finally:
                    prot_ori.chmod(0o755)

                cp_prot = request(url, "/api/copy_image", {"id": prot_id}, timeout=10)
                assert cp_prot.get("ok") is True and cp_prot.get("with_bitmap") is True, cp_prot
                pb_prot_cp_info = json.loads(subprocess.check_output([str(readback), board, str(root / "pb_prot_cp.png")], timeout=5))
                staged_cp_path = Path(pb_prot_cp_info["path"]).resolve()
                assert (Path(runtime) / "drop_cache" / "copy").resolve() in staged_cp_path.parents, staged_cp_path
                assert staged_cp_path.read_bytes() == prot_bytes

                # Verify real compiled Kokomi.DesktopBridge accessibility-status + /api/open_accessibility_settings
                bridge_bin = Path(binary).parent / "Kokomi.DesktopBridge"
                if bridge_bin.is_file():
                    ax_out = json.loads(subprocess.check_output([str(bridge_bin), "accessibility-status"], text=True, timeout=5))
                    assert isinstance(ax_out.get("trusted"), bool), ax_out
                ax_res = request(url, "/api/open_accessibility_settings", {}, timeout=10)
                assert ax_res.get("ok") is True, ax_res
                ax_written = (Path(runtime) / "verify-accessibility-settings.txt").read_text(encoding="utf-8-sig").strip()
                assert ax_written == "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility", ax_written

                opener_state.write_text(json.dumps({"mode": "focused", "browser": "Google Chrome"}), encoding="utf-8")

                running_loader.terminate()
                running_loader.wait(timeout=5)
                running_loader = None

                # Case D: Remove Chrome PWA -> Safari bplist WebApp discovered and launched
                shutil.rmtree(chrome_pwa)
                opener_log.write_text("", encoding="utf-8")
                foc_saf = request(url, "/api/takoma_focus", {}, timeout=10)
                assert foc_saf.get("ok") and foc_saf.get("opened") is True and foc_saf.get("focus_status") == "opened_pwa", foc_saf
                assert foc_saf.get("browser") == "Takoma Safari", foc_saf

                # Case E: PWA open failure falls back cleanly to browser tab focus
                opener_state.write_text(json.dumps({"mode": "focused", "browser": "Google Chrome", "fail_app": True}), encoding="utf-8")
                imp_fb = request(url, "/api/takoma_import", {"id": rec_id}, timeout=10)
                assert imp_fb.get("ok") and imp_fb.get("focused") is True and imp_fb.get("focus_status") == "focused", imp_fb
                assert imp_fb.get("browser") == "Google Chrome" and imp_fb.get("clipboard_intact") is True, imp_fb

                _assert_zero_error_logs(runtime)
        finally:
            if running_loader is not None and running_loader.poll() is None:
                running_loader.terminate()
                try:
                    running_loader.wait(timeout=3)
                except subprocess.TimeoutExpired:
                    running_loader.kill()
            subprocess.run([str(readback), board, "--release"], timeout=5, check=False)
    print("PASS Takoma AppleScript &tab& regression, osacompile, and PWA priority (Chromium XML + Safari bplist + Admin exclusion)")


def test_finder_and_viewer_contracts(binary):
    """Slice 3: Finder reveal, folder open, Preview/Pixea external viewer v2.0 contract parity without Windows Store wizard."""
    was_running = _capture_running_viewers()
    with tempfile.TemporaryDirectory(prefix="kokomi-t8-viewer-", dir="/tmp") as tmp:
        root = Path(tmp).resolve()
        home = root / "home"
        home.mkdir()
        lib = home / "finder_lib"
        lib.mkdir()
        img_path = lib / "viewer_fixture.png"
        picture().save(img_path)

        try:
            with backend(binary, home, root / "state", env={"KOKOMI_DESKTOP_BACKGROUND": "1"}) as (_, url, runtime):
                records = scan(url, lib)
                rec_id = records["viewer_fixture.png"]["id"]

                # 1) /api/reveal & /api/open_folder v2.0 JSON contracts
                rev_ok = request(url, "/api/reveal", {"id": rec_id}, timeout=12)
                assert rev_ok.get("ok") is True and "front" in rev_ok, rev_ok
                rev_bad = request(url, "/api/reveal", {"id": -1})
                assert rev_bad.get("error") and not rev_bad.get("ok"), rev_bad

                open_ok = request(url, "/api/open_folder", {"dir": str(lib)}, timeout=12)
                assert open_ok.get("ok") is True and "front" in open_ok, open_ok
                open_bad = request(url, "/api/open_folder", {"dir": str(root / "missing_dir")})
                assert open_bad.get("error") and not open_bad.get("ok"), open_bad

                # 2) /api/tiefsee_detect (?quick=1) & /api/tiefsee_env & /api/tiefsee_store
                det_full = request(url, "/api/tiefsee_detect", timeout=10)
                assert det_full.get("ok") is True and det_full.get("platform") == "macos", det_full
                assert any(Path(c["path"]).name == "Preview.app" for c in det_full["candidates"]), det_full

                det_quick = request(url, "/api/tiefsee_detect?quick=1", timeout=10)
                assert det_quick.get("ok") is True and det_quick.get("quick") is True, det_quick
                assert any(Path(c["path"]).name == "Preview.app" for c in det_quick["candidates"]), det_quick

                env_res = request(url, "/api/tiefsee_env")
                assert env_res.get("ok") is True and env_res.get("platform") == "macos", env_res
                assert env_res.get("store_supported") is False and env_res.get("needs_install_wizard") is False, env_res

                store_res = request(url, "/api/tiefsee_store", {})
                assert store_res.get("ok") is True and store_res.get("supported") is False and store_res.get("opened") is False, store_res
                assert store_res.get("platform") == "macos" and not store_res.get("error"), store_res

                # 3) ask_install: True on macOS MUST NOT trigger need_tiefsee wizard; falls back to Preview.app
                open_single = request(url, "/api/open_tiefsee", {"id": rec_id, "use_tiefsee": True, "ask_install": True}, timeout=12)
                assert open_single.get("ok") is True and not open_single.get("need_tiefsee"), open_single

                open_filtered = request(url, "/api/open_filtered_tiefsee", {
                    "ids": [rec_id], "selected_id": rec_id, "use_tiefsee": True, "ask_install": True,
                }, timeout=15)
                assert open_filtered.get("ok") is True and not open_filtered.get("need_tiefsee"), open_filtered
                assert Path(open_filtered["viewer_app"]).name == "Preview.app", open_filtered

                _assert_zero_error_logs(runtime)
        finally:
            _close_fixture_windows(
                was_running,
                [str(root), root.name, "finder_lib"],
                ["viewer_fixture.png", "000001_viewer_fixture.png"],
            )
    print("PASS Slice 3: Finder reveal, folder open, Preview/Pixea external viewer v2.0 parity (no Windows Store wizard)")


def _assert_zero_resources(base_home):
    res_dir = Path(base_home) / ".qq-chat-exporter" / "resources"
    if not res_dir.exists():
        return
    files = [p for p in res_dir.rglob("*") if p.is_file()]
    total_bytes = sum(p.stat().st_size for p in files)
    assert len(files) == 0 and total_bytes == 0, f"Expected 0 files / 0 B in {res_dir}, got {len(files)} files / {total_bytes} B"


def test_dual_account_qce_non_regression_and_v148_retry(binary):
    """Slice 4: v1.48 same-range retry (5s/15s), QceHasAccount online fallback, /api/qce/qr compatibility, and dual-account QCE non-regression."""
    real_home = Path.home()
    _assert_zero_resources(real_home)

    # Part A: QceHasAccount online-fallback when napcat.online is omitted + v1.48 same-range retry (5s/15s) + permanent result=-2 no-retry + QR fallback
    with tempfile.TemporaryDirectory(prefix="kokomi-t8-qce-a-", dir="/tmp") as tmp, qce_mod.mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, install = qce_mod.fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        mock.groups_by_uin = {
            "910001": [
                {"groupCode": "910088", "groupName": "SharedGroup88"},
                {"groupCode": "910089", "groupName": "ArchivedGroup89"},
            ],
        }
        omit_online = {"value": True}
        explicit_online = {"value": False}

        def custom_get(path, _headers):
            if path == "/api/system/info":
                napcat = {"selfInfo": {"uin": mock.self_uin, "nick": "SyntheticAcct"}}
                if not omit_online["value"]:
                    napcat["online"] = explicit_online["value"]
                return (200, {"success": True, "data": {"name": "QQChatExporter V6", "version": "6.2.8", "napcat": napcat}})
            return None

        mock.on_get = custom_get
        transient_windows = []

        def poll_retry(task):
            peer = task["export"]["peer"]["peerUid"]
            opts = task["export"]["options"]
            assert opts.get("prettyFormat") is False, f"HEAD prettyFormat=false invariant broken: {opts}"
            assert opts.get("skipDownloadResourceTypes") == ["image", "video", "audio", "file"], opts
            if peer == "910089":
                return {"success": True, "data": {"status": "failed", "error": "获取消息失败: 原生消息查询失败 result=-2"}}
            if peer == "910088":
                flt = task["export"]["filter"]
                win = (flt.get("startTime", 0), flt["endTime"])
                if task["polls"] == 1:
                    transient_windows.append(win)
                # Fail first 2 export tasks with transient error, succeed on 3rd attempt with exact same range!
                if len(transient_windows) <= 2:
                    return {"success": True, "data": {"status": "failed", "error": "temporary upstream timeout"}}
                return None
            return None

        mock.on_task_poll = poll_retry
        env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
        with qce_mod.qce_backend(binary, home, data, env) as url:
            # 1) BUG-21 invariant: include_friends defaults to False
            st_init = request(url, "/api/qce/status")
            assert st_init.get("include_friends") is False, st_init
            # 2) QceHasAccount fallback when napcat.online is omitted
            assert st_init.get("api_ok") is True and st_init.get("online") is True and st_init.get("uin") == "910001", st_init

            # 3) Explicit napcat.online=False is still respected (and cache/qrcode.png works when QCE is running offline!)
            omit_online["value"] = False
            explicit_online["value"] = False
            cache_qr = install / "cache" / "qrcode.png"
            cache_qr.parent.mkdir(parents=True, exist_ok=True)
            qr_bytes = qce_mod._write_test_qr_png(cache_qr, (20, 40, 80))
            st_off = request(url, "/api/qce/status")
            assert st_off.get("online") is False, st_off
            assert st_off.get("need_qr") is True and st_off.get("qr_mtime", 0) > 0, st_off
            qr_code, qr_hdrs, qr_body = qce_mod._fetch_qr_response(url, st_off["qr_mtime"])
            assert qr_code == 200 and qr_hdrs.get("content-type") == "image/png" and qr_body == qr_bytes, (qr_code, qr_hdrs)

            # Back online via QceHasAccount fallback -> QR clears (404)
            omit_online["value"] = True
            st_back = request(url, "/api/qce/status")
            assert st_back.get("online") is True and st_back.get("need_qr") is False and st_back.get("qr_mtime") == 0, st_back
            qr_gone, _, _ = qce_mod._fetch_qr_response(url)
            assert qr_gone == 404, qr_gone

            # 4) v1.48 same-range retry (5s / 15s) on transient failure + recent-only qce_new_group_days leaves history_complete=False
            assert request(url, "/api/qce/config", {
                "export_dir": str(mock.exports), "groups": ["910088"], "new_group_days": 7, "auto_sync_qce": False,
            })["ok"]
            assert request(url, "/api/qce/update", {})["ok"]
            wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=25)
            job = request(url, "/api/qce/status")["job"]
            assert job["done"] == 1 and job["failed"] == 0, job
            assert len(transient_windows) == 3, f"Expected 3 same-range attempts (initial + 2 retries), got {transient_windows}"
            assert transient_windows[0] == transient_windows[1] == transient_windows[2], f"Retry must keep exact same range: {transient_windows}"
            log_text = (data / "运行日志.log").read_text(encoding="utf-8-sig")
            assert "5 秒后重试（第 1 次）" in log_text and "15 秒后重试（第 2 次）" in log_text, log_text

            # Recent-only qce_new_group_days export MUST leave history_complete == False
            state_a = json.loads((data / "qce_export_state.json").read_text(encoding="utf-8-sig"))
            cp_88 = state_a["accounts"]["910001"]["groups"]["910088"]
            assert cp_88["history_complete"] is False and cp_88["history_complete_verified"] is False, cp_88

            # 5) Permanent NTQQ error result=-2 fails in 1 attempt (not retried 3 times)
            tasks_before = len(mock.tasks)
            assert request(url, "/api/qce/update", {"groups": ["910089"]})["ok"]
            wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=15)
            job_perm = request(url, "/api/qce/status")["job"]
            assert job_perm["failed"] == 1 and len(mock.tasks) - tasks_before == 1, (job_perm, len(mock.tasks) - tasks_before)

            _assert_zero_resources(home)
            _assert_zero_error_logs(data)

    # Part B: Dual synthetic QQ accounts (910001, 910002) with overlapping group 910088:
    # (a) 2004000 short fallback & 2004007 rate limit leave history_complete==False,
    # (b) windowed recleanse_start preserves older TSV lines byte-for-byte,
    # (c) NTQQ null element properties preserve d/f/q attribution across both accounts,
    # (d) multi-group batch triggers strictly 1 final SQLite source sync,
    # (e) >25 MB streaming JSON parses cleanly,
    # (f) resources dir stays 0 files / 0 B.
    with tempfile.TemporaryDirectory(prefix="kokomi-t8-qce-b-", dir="/tmp") as tmp, qce_mod.mock_service() as mock:
        root = Path(tmp).resolve()
        home, data, install = qce_mod.fixture(root)
        mock.exports = home / "exports"
        mock.exports.mkdir()
        pic = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ/nt_qq_t8/nt_data/Pic/2026-06/Ori"
        pic.mkdir(parents=True)

        md5_pre_old = "61000000000000000000000000000001"
        md5_a_d = "61000000000000000000000000000002"
        md5_a_q = "61000000000000000000000000000003"
        md5_a_f = "61000000000000000000000000000004"
        md5_b_d = "61000000000000000000000000000005"
        md5_g2_d = "61000000000000000000000000000006"
        md5_big = "61000000000000000000000000000007"
        for m in (md5_pre_old, md5_a_d, md5_a_q, md5_a_f, md5_b_d, md5_g2_d, md5_big):
            png(pic / f"{m}.png", {"Software": "NovelAI", "Description": f"t8-qce-{m}"})

        now_ts = int(time.time())
        cutoff_ts = now_ts - 3600
        old_line = f"{md5_pre_old}\t910055\t910088\t{cutoff_ts - 7200}\td\t0\tmsg-old-preserve\t0\t\t910001\te0"
        tsv_path = data / "image_sources.tsv"
        tsv_path.write_text(
            "#md5\tqq\tgroup\ttime\tkind(d=直接发送,q=被引用,f=合并转发)\tactor(引用者/转发者)\tmsg_id\tfile_size\tfile_ext\tself_uin\telem_path\n"
            + old_line + "\n",
            encoding="utf-8",
        )

        mock.groups_by_uin = {
            "910001": [
                {"groupCode": "910088", "groupName": "OverlapGroup88"},
                {"groupCode": "910090", "groupName": "BatchGroup90"},
                {"groupCode": "910091", "groupName": "Short2004000Group91"},
                {"groupCode": "910092", "groupName": "Rate2004007Group92"},
            ],
            "910002": [
                {"groupCode": "910088", "groupName": "OverlapGroup88"},
            ],
        }

        bridge_enabled = {"value": True}
        g90_entered = threading.Event()
        g90_release = threading.Event()

        def build_acct_a_msgs():
            t = now_ts - 600
            return [
                {
                    "msgId": "a-boundary", "msgSeq": "99", "msgTime": str(cutoff_ts - 60),
                    "senderUin": "910109", "sendNickName": "BoundaryUser",
                    "elements": [{"textElement": {"content": "before cutoff"}}],
                    "records": [],
                },
                {
                    "msgId": "a-d-1", "msgSeq": "101", "msgTime": str(t),
                    "senderUin": "910110", "sendNickName": "AcctADirect",
                    "elements": [{
                        "picElement": {"md5HexStr": md5_a_d, "fileName": md5_a_d + ".png", "fileSize": "1234"},
                        "fileElement": None, "replyElement": None, "multiForwardMsgElement": None,
                    }],
                    "records": [],
                },
                {
                    "msgId": "a-q-1", "msgSeq": "102", "msgTime": str(t + 10),
                    "senderUin": "910120", "sendNickName": "AcctAReplier",
                    "elements": [{
                        "picElement": None, "fileElement": None,
                        "replyElement": {"replayMsgId": "orig-a-q", "sourceMsgIdInRecords": "rec-a-q", "replayMsgRootSeq": "90"},
                        "multiForwardMsgElement": None,
                    }],
                    "records": [{
                        "msgId": "rec-a-q", "senderUin": "910121", "sendNickName": "AcctAQuotedOrig", "msgTime": str(t - 50),
                        "elements": [{
                            "picElement": {"md5HexStr": md5_a_q, "fileName": md5_a_q + ".png", "fileSize": "1234"},
                            "fileElement": None, "replyElement": None, "multiForwardMsgElement": None,
                        }],
                    }],
                },
                {
                    "msgId": "a-f-1", "msgSeq": "103", "msgTime": str(t + 20),
                    "senderUin": "910130", "sendNickName": "AcctAForwarder",
                    "elements": [{
                        "picElement": None, "fileElement": None, "replyElement": None,
                        "multiForwardMsgElement": {"resId": "res-a-f", "fileName": "fwd.xml"},
                    }],
                    "records": [],
                },
            ]

        def on_rpc(method, params, _calls):
            if not bridge_enabled["value"]:
                return {"result": -1, "errMsg": "bridge disabled for HTTP fallback subtest"}
            if method.endswith("getAioFirstViewLatestMsgs"):
                peer_uid = str((params[0] or {}).get("peerUid", ""))
                if peer_uid == "910088" and mock.self_uin == "910001":
                    return {"result": 0, "msgList": build_acct_a_msgs()}
                if peer_uid == "910088" and mock.self_uin == "910002":
                    return {"result": 0, "msgList": [
                        {
                            "msgId": "b-boundary", "msgSeq": "1", "msgTime": str(now_ts - 31 * qce_mod.DAY),
                            "senderUin": "910209", "sendNickName": "AcctBBoundary",
                            "elements": [{"textElement": {"content": "older than 30d"}}],
                            "records": [],
                        },
                        {
                            "msgId": "b-d-1", "msgSeq": "2", "msgTime": str(now_ts - 300),
                            "senderUin": "910210", "sendNickName": "AcctBDirect",
                            "elements": [{
                                "picElement": {"md5HexStr": md5_b_d, "fileName": md5_b_d + ".png", "fileSize": "1234"},
                                "fileElement": None, "replyElement": None, "multiForwardMsgElement": None,
                            }],
                            "records": [],
                        },
                    ]}
                if peer_uid == "910090":
                    g90_entered.set()
                    g90_release.wait(timeout=15)
                    return {"result": 0, "msgList": [
                        {
                            "msgId": "g90-boundary", "msgSeq": "1", "msgTime": str(cutoff_ts - 60),
                            "senderUin": "910309", "sendNickName": "Batch90Boundary",
                            "elements": [{"textElement": {"content": "before cutoff"}}],
                            "records": [],
                        },
                        {
                            "msgId": "g90-d-1", "msgSeq": "2", "msgTime": str(now_ts - 200),
                            "senderUin": "910310", "sendNickName": "Batch90User",
                            "elements": [{
                                "picElement": {"md5HexStr": md5_g2_d, "fileName": md5_g2_d + ".png", "fileSize": "1234"},
                                "fileElement": None, "replyElement": None, "multiForwardMsgElement": None,
                            }],
                            "records": [],
                        },
                    ]}
            if method.endswith("getMultiMsg"):
                if len(params) >= 3 and params[2] == "a-f-1":
                    return {"result": 0, "msgList": [{
                        "msgId": "inner-a-f-1", "msgTime": str(now_ts - 700),
                        "senderUin": "910131", "sendNickName": "AcctAFwdOrig",
                        "elements": [{
                            "picElement": {"md5HexStr": md5_a_f, "fileName": md5_a_f + ".png", "fileSize": "1234"},
                            "fileElement": None, "replyElement": None, "multiForwardMsgElement": None,
                        }],
                    }]}
            return {"result": 0, "msgList": []}

        def poll_http_fallback(task):
            peer = task["export"]["peer"]["peerUid"]
            flt = task["export"]["filter"]
            span_days = round((flt["endTime"] - flt.get("startTime", 0)) / qce_mod.DAY)
            if peer == "910091":
                # 2004000 on 30d window, succeeds only on short fallback (14d), never proves full history floor on a recent-window run!
                if span_days >= 20:
                    return {"success": True, "data": {"status": "failed", "error": "result=2004000 no any more msg"}}
                return None
            if peer == "910092":
                # 2004007 rate limit on older window -> must leave history_complete == False
                return {"success": True, "data": {"status": "failed", "error": "result=2004007 reach max retry time limit"}}
            return None

        mock.on_task_poll = poll_http_fallback
        with qce_mod.mock_bridge(install) as bridge:
            bridge.on_rpc = on_rpc
            (root / "processes").write_text(f"{bridge.bridge_pid}\n")
            env = {"KOKOMI_QCE_TEST_ROOT": str(root), "KOKOMI_QCE_TEST_PORT": str(mock.server_port)}
            with qce_mod.qce_backend(binary, home, data, env) as url:
                recs = scan(url, pic.parents[2], ai_only=False, dedupe=False)
                assert request(url, "/api/qce/config", {
                    "export_dir": str(mock.exports), "groups": ["910088", "910090"], "new_group_days": 30, "auto_sync_qce": False,
                })["ok"]

                # (b)+(c)+(d) Account A (910001) multi-group windowed recleanse with concurrent polling -> strictly 1 SQLite sync!
                wait_for(lambda: request(url, "/api/qce/status").get("bridge_ready") is True, seconds=10)
                log_path = data / "运行日志.log"
                log_offset = len(log_path.read_text(encoding="utf-8-sig"))
                assert request(url, "/api/qce/update", {
                    "mode": "recleanse", "groups": ["910088", "910090"], "recleanse_start": cutoff_ts,
                })["ok"]
                assert g90_entered.wait(timeout=15), "Group 910090 never entered bridge RPC"
                for _ in range(3):
                    assert "items" in request(url, "/api/query", {"source": "all"})
                    assert request(url, "/api/sync_health")["ok"]
                g90_release.set()
                wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=25)
                job_a = request(url, "/api/qce/status")["job"]
                assert job_a["done"] == 2 and job_a["failed"] == 0, job_a

                log_seg = log_path.read_text(encoding="utf-8-sig")[log_offset:]
                assert log_seg.count("图片来源档案已索引") == 1, f"Expected strictly 1 final SQLite source sync per batch:\n{log_seg}"

                # Verify older row before recleanse_start is preserved byte-identically, and d/f/q attribution is exact!
                tsv_lines = tsv_path.read_text(encoding="utf-8").splitlines()
                assert old_line in tsv_lines, f"Pre-window record was altered or dropped! {tsv_lines}"
                rows_a = [ln.split("\t") for ln in tsv_lines if ln and not ln.startswith("#")]
                by_md5_a = {(cols[0], cols[9] if len(cols) > 9 else ""): cols for cols in rows_a}
                for key in ((md5_a_d, "910001"), (md5_a_q, "910001"), (md5_a_f, "910001")):
                    assert key in by_md5_a, f"Missing {key} in TSV:\n" + "\n".join(tsv_lines) + "\nLOG:\n" + log_seg
                assert by_md5_a[(md5_a_d, "910001")][4] == "d" and by_md5_a[(md5_a_d, "910001")][1] == "910110", by_md5_a
                assert by_md5_a[(md5_a_q, "910001")][4] == "q" and by_md5_a[(md5_a_q, "910001")][1] == "910121" and by_md5_a[(md5_a_q, "910001")][5] == "910120", by_md5_a
                assert by_md5_a[(md5_a_f, "910001")][4] == "f" and by_md5_a[(md5_a_f, "910001")][1] == "910131" and by_md5_a[(md5_a_f, "910001")][5] == "910130", by_md5_a

                # Switch to Account B (910002) with overlapping group 910088 -> completely isolated checkpoints & rows!
                mock.self_uin = "910002"
                bridge.self_uin = "910002"
                assert request(url, "/api/qce/config", {
                    "export_dir": str(mock.exports), "groups": ["910088"], "new_group_days": 30, "auto_sync_qce": False,
                })["ok"]
                assert request(url, "/api/qce/update", {})["ok"]
                wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=25)
                job_b = request(url, "/api/qce/status")["job"]
                assert job_b["done"] == 1 and job_b["failed"] == 0, job_b

                rows_ab = [ln.split("\t") for ln in tsv_path.read_text(encoding="utf-8").splitlines() if ln and not ln.startswith("#")]
                by_md5_ab = {(cols[0], cols[9] if len(cols) > 9 else ""): cols for cols in rows_ab}
                assert (md5_a_d, "910001") in by_md5_ab and (md5_b_d, "910002") in by_md5_ab, by_md5_ab
                state_ab = json.loads((data / "qce_export_state.json").read_text(encoding="utf-8-sig"))
                assert "910088" in state_ab["accounts"]["910001"]["groups"] and "910088" in state_ab["accounts"]["910002"]["groups"], state_ab
                assert state_ab["accounts"]["910002"]["groups"]["910088"]["history_complete"] is False, state_ab

                # (a) 2004000 short fallback & 2004007 rate-limit on Account A leave history_complete == False
                mock.self_uin = "910001"
                bridge.self_uin = "910001"
                bridge_enabled["value"] = False
                assert request(url, "/api/qce/update", {"groups": ["910091"]})["ok"]
                wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=25)
                assert request(url, "/api/qce/update", {"groups": ["910092"]})["ok"]
                wait_for(lambda: not request(url, "/api/qce/status")["job"]["running"], seconds=25)
                state_after_err = json.loads((data / "qce_export_state.json").read_text(encoding="utf-8-sig"))
                assert state_after_err["accounts"]["910001"]["groups"]["910091"]["history_complete"] is False, state_after_err
                assert state_after_err["accounts"]["910001"]["groups"]["910092"]["history_complete"] is False, state_after_err

                # (e) >25 MB streaming JSON export syncs cleanly without falling back to regex
                big_json = mock.exports / "t8_big_over_25mb.json"
                pad = "streaming-payload-" + ("z" * 1024)
                filler_obj = {
                    "id": "pad", "timestamp": now_ts - 500,
                    "sender": {"uin": "910999", "nickname": "Pad"},
                    "content": {"elements": [{"type": "text", "data": {"text": pad}}]},
                }
                filler_bytes = (",\n" + json.dumps(filler_obj)).encode("utf-8")
                with big_json.open("wb") as fh:
                    fh.write(b'{"chatInfo":{"type":"group","peerUid":"910088","name":"OverlapGroup88"},"messages":[')
                    fh.write(json.dumps({
                        "id": "big-img-1", "timestamp": now_ts - 400,
                        "sender": {"uin": "910555", "nickname": "BigSender"},
                        "content": {"elements": [{"type": "image", "data": {"md5": md5_big, "filename": md5_big + ".png"}}]},
                    }).encode("utf-8"))
                    written = 0
                    while written < 26 * 1024 * 1024:
                        fh.write(filler_bytes)
                        written += len(filler_bytes)
                    fh.write(b"]}")
                assert big_json.stat().st_size > 25 * 1024 * 1024
                os.utime(big_json, (time.time() - 10, time.time() - 10))
                sync_big = request(url, "/api/sync_qce_now", {}, timeout=20)
                assert sync_big.get("ok") and sync_big.get("files", 0) >= 1, sync_big
                big_src = request(url, f"/api/image_sources?id={recs[md5_big + '.png']['id']}")
                assert big_src.get("found") and big_src["primary"]["qq"] == "910555" and big_src["primary"]["time"], big_src

                _assert_zero_resources(home)
                _assert_zero_error_logs(data)

    _assert_zero_resources(real_home)
    print("PASS Slice 4: v1.48 same-range retry (5s/15s), QceHasAccount fallback, QR compatibility, and dual-account QCE non-regression")


if __name__ == "__main__":
    binary = Path(sys.argv[1]).resolve()
    only = sys.argv[2] if len(sys.argv) > 2 else ""
    cases = [
        ("autostart", test_launchagent_autostart),
        ("takoma", test_takoma_import_and_focus),
        ("takoma_pwa", test_takoma_applescript_and_pwa_priority),
        ("viewer", test_finder_and_viewer_contracts),
        ("qce", test_dual_account_qce_non_regression_and_v148_retry),
    ]
    for name, fn in cases:
        if not only or only == name:
            fn(binary)
