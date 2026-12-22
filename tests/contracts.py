"""Exercise the remaining read/configuration contracts and native cancellation paths."""
import contextlib
import json
import os
from pathlib import Path
import socket
import subprocess
import sys
import tempfile
import uuid
from urllib.error import HTTPError
from urllib.request import Request, urlopen

from host import backend, request
from images import picture, scan, thumbnail
from qq import qq_pic


def _raw_http(url, raw_request):
    host_port = url.split("://", 1)[1]
    host, port = host_port.split(":", 1)
    with socket.create_connection((host, int(port)), timeout=3) as sock:
        sock.sendall(raw_request)
        sock.shutdown(socket.SHUT_WR)
        chunks = []
        while True:
            buf = sock.recv(4096)
            if not buf:
                break
            chunks.append(buf)
    raw_resp = b"".join(chunks)
    status_line = raw_resp.split(b"\r\n", 1)[0].decode("ascii", "replace")
    return int(status_line.split()[1])


def test_verification_route_recording(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-route-evidence-") as temp:
        home = Path(temp)
        data = home / "state"
        data.mkdir()
        evidence = home / "evidence.txt"
        with backend(binary, home, data, env={"KOKOMI_API_EVIDENCE": str(evidence)}) as (_, url, _):
            host_port = url.split("://", 1)[1]
            # 1) 403 unauthorized (Host mismatch, cross-site header, non-JSON POST)
            status_403_host = _raw_http(
                url,
                b"GET /api/config HTTP/1.1\r\nHost: evil.example:1234\r\nConnection: close\r\n\r\n",
            )
            assert status_403_host == 403, status_403_host
            status_403_post = _raw_http(
                url,
                f"POST /api/set_options HTTP/1.1\r\nHost: {host_port}\r\nContent-Type: text/plain\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{{}}".encode("ascii"),
            )
            assert status_403_post == 403, status_403_post

            # 2) 400 incomplete / invalid Content-Length
            status_400_trunc = _raw_http(
                url,
                f"POST /api/set_options HTTP/1.1\r\nHost: {host_port}\r\nContent-Type: application/json\r\nContent-Length: 64\r\nConnection: close\r\n\r\n{{\"a\":".encode("ascii"),
            )
            assert status_400_trunc == 400, status_400_trunc
            status_400_len = _raw_http(
                url,
                f"POST /api/set_options HTTP/1.1\r\nHost: {host_port}\r\nContent-Type: application/json\r\nContent-Length: -1\r\nConnection: close\r\n\r\n".encode("ascii"),
            )
            assert status_400_len == 400, status_400_len
            status_400_json = _raw_http(
                url,
                f"POST /api/set_options HTTP/1.1\r\nHost: {host_port}\r\nContent-Type: application/json\r\nContent-Length: 9\r\nConnection: close\r\n\r\n{{bad_json".encode("ascii"),
            )
            assert status_400_json == 400, status_400_json

            # 3) 404 unknown route and missing resource
            for missing_route in ("/api/unknown_route_404", "/api/thumb?id=-1"):
                try:
                    urlopen(Request(url + missing_route), timeout=3)
                    raise AssertionError(f"Expected 404 for {missing_route}")
                except HTTPError as err:
                    assert err.code == 404, (missing_route, err.code)

            before_valid = evidence.read_text(encoding="utf-8").splitlines()
            assert before_valid == ["GET /api/health 200"], before_valid

            # 4) Valid 200 GET and POST ARE recorded with method, path, and status.
            assert request(url, "/api/config")["platform"] == "macos"
            assert request(url, "/api/set_options", {"page_size": 90})["ok"]

            after_valid = evidence.read_text(encoding="utf-8").splitlines()
            assert "GET /api/config 200" in after_valid, after_valid
            assert "POST /api/set_options 200" in after_valid, after_valid
            assert not any("/api/unknown_route_404" in line or "/api/thumb" in line for line in after_valid), after_valid

            # 5) JSON 200 responses with non-empty "error", ok == false, or empty /api/inspect_drop MUST NOT record route evidence!
            empty_drop = Request(url + "/api/inspect_drop", b"", {"Content-Type": "application/octet-stream", "Origin": url})
            with urlopen(empty_drop, timeout=3) as resp:
                assert json.loads(resp.read()).get("error")
            missing_scan = request(url, "/api/scan", {"folder": "/nonexistent_kokomi_folder_19"})
            assert missing_scan.get("error")
            assert request(url, "/api/open_tiefsee", {"id": -1}).get("error")
            after_err = evidence.read_text(encoding="utf-8").splitlines()
            assert after_err == after_valid, f"Error JSON or empty drop falsely recorded into KOKOMI_API_EVIDENCE: {after_err}"
        print("PASS verification route coverage excludes 403/400/404/error-JSON/empty-drop and records valid 200 GET/POST")


def test_bom_json_contracts(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-bom-contracts-") as temp:
        home = Path(temp)
        data = home / "state"
        data.mkdir()
        (data / "tiefsee_filter_config.json").write_bytes(
            b"\xef\xbb\xbf" + json.dumps({"auto_check_update": False, "page_size": 76, "grid_cols": 4}).encode("utf-8")
        )
        with backend(binary, home, data) as (_, url, _):
            cfg = request(url, "/api/config")
            assert cfg["page_size"] == 76 and cfg["grid_cols"] == 4, cfg
            bom_payload = b"\xef\xbb\xbf" + json.dumps({"page_size": 88, "grid_cols": 6}).encode("utf-8")
            req = Request(url + "/api/set_options", bom_payload, {"Content-Type": "application/json"})
            with urlopen(req, timeout=3) as resp:
                assert json.loads(resp.read())["ok"]
            updated = request(url, "/api/config")
            assert updated["page_size"] == 88 and updated["grid_cols"] == 6, updated
        print("PASS UTF-8 BOM-prefixed config file and HTTP POST JSON body contracts")


def test(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-contracts-") as temp:
        home = Path(temp)
        pic = qq_pic(home)
        a = pic / "2026-11"
        b = home / "saved"
        a.mkdir(parents=True)
        b.mkdir()
        picture().save(a / "fixture.png")
        launch_agents = home / "LaunchAgents"
        launch_agents.mkdir()
        fake_app = home / "Kokomi-Contract.app"
        (fake_app / "Contents/MacOS").mkdir(parents=True)
        (fake_app / "Contents/Info.plist").write_text(
            '<?xml version="1.0" encoding="UTF-8"?>\n'
            '<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">\n'
            '<plist version="1.0"><dict><key>CFBundleIdentifier</key><string>io.github.khkjdfkjhdsfakhds.kokomi-contract</string></dict></plist>\n',
            encoding="utf-8",
        )
        fake_menu = fake_app / "Contents/MacOS/KokomiMenu"
        fake_menu.write_text("#!/bin/sh\nexit 0\n", encoding="utf-8")
        fake_menu.chmod(0o755)
        takoma_opener = home / "takoma-opener.sh"
        takoma_opener.write_text(
            '#!/bin/sh\n'
            'if [ "$1" = "focus" ]; then\n'
            '  printf \'{"focused":true,"browser":"Google Chrome","status":"focused"}\'\n'
            'else\n'
            '  printf \'{"opened":true}\'\n'
            'fi\n',
            encoding="utf-8",
        )
        takoma_opener.chmod(0o755)
        pb_name = f"kokomi-contracts-{os.getpid()}-{uuid.uuid4().hex[:8]}"
        la_label = f"io.github.khkjdfkjhdsfakhds.kokomi-contracts-{os.getpid()}-{uuid.uuid4().hex[:8]}"
        env = {
            "KOKOMI_VERIFY_PICKER_CANCEL": "1",
            "KOKOMI_VERIFY_ACCESSIBILITY_SETTINGS": "1",
            "KOKOMI_DESKTOP_BACKGROUND": "1",
            "KOKOMI_TEST_LAUNCHAGENTS_DIR": str(launch_agents),
            "KOKOMI_TEST_LAUNCHAGENT_LABEL": la_label,
            "KOKOMI_TEST_APP_BUNDLE_PATH": str(fake_app),
            "KOKOMI_TEST_TAKOMA_OPENER": str(takoma_opener),
            "KOKOMI_TEST_PASTEBOARD": pb_name,
        }
        with contextlib.ExitStack() as stack:
            stack.callback(
                lambda: subprocess.run(
                    ["swift", "-e", "import AppKit; NSPasteboard(name: .init(CommandLine.arguments[1])).releaseGlobally()", pb_name],
                    stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, check=False, timeout=15,
                )
            )
            _, url, runtime = stack.enter_context(backend(binary, home, home / "state", env=env, args=("--lan-loopback", "--lan-port=0")))
            record = scan(url, a)["fixture.png"]
            item_id = record["id"]
            assert request(url, "/api/count", {"ids": [item_id]})["count"] == 1
            assert request(url, "/api/star_scopes")["ok"]
            assert request(url, "/api/ph_rules?quick=1")["ok"]
            assert request(url, "/api/ph_switch", {"on": True})["ok"]
            assert request(url, "/api/ph_switch", {"on": False})["ok"]
            assert request(url, "/api/drag_info?id=" + str(item_id))["ok"]
            assert request(url, "/api/img_dims?id=" + str(item_id)) == {"w": 512, "h": 512}
            assert not request(url, "/api/move_undo_info")["available"]
            months = request(url, "/api/month_folders")
            assert months["months"][0]["name"] == "2026-11", months
            saved = request(url, "/api/folder_favs/add", {"path": str(b)})
            assert saved["ok"], saved
            items = [{"path": str(b), "name": "合成书签"}, *[i for i in saved["folder_favs"] if Path(i["path"]).resolve() != b.resolve()]]
            modified = request(url, "/api/folder_favs", {"folder_favs": items})
            assert any(item["name"] == "合成书签" for item in modified["folder_favs"]), modified
            print("PASS remaining count, month, bookmark and undo-info contracts")

            thumbnail(url, record)
            assert list((runtime / "thumb_cache").rglob("*.jpg"))
            assert request(url, "/api/thumb_cache")
            assert request(url, "/api/thumb_cache_clear", {})["ok"]
            assert not list((runtime / "thumb_cache").rglob("*.jpg"))
            assert request(url, "/api/tomato_mark", {"id": item_id, "tomato": True})["ok"]
            assert item_id in request(url, "/api/tomato_flags", {"ids": [item_id]})["ids"]
            assert request(url, "/api/tomato_mark", {"id": item_id, "tomato": False})["ok"]
            assert not request(url, "/api/tomato_flags", {"ids": [item_id]})["ids"]

            # Exercise Temporary Trash HTTP contracts (/api/delete_images, /api/trash/restore, /api/trash/purge)
            trash_copy = a / "trash_contract.png"
            picture().save(trash_copy)
            trash_rec = scan(url, a)["trash_contract.png"]
            run_id = request(url, "/api/scan_status")["run_id"]
            assert request(url, "/api/delete_images", {"ids": [trash_rec["id"]], "run_id": run_id})["ok"]
            trash_items = request(url, "/api/query", {"source": "trash", "page": 1, "page_size": 50})["items"]
            assert len(trash_items) == 1, trash_items
            assert request(url, "/api/trash/restore", {"ids": [trash_items[0]["id"]], "run_id": run_id})["ok"]
            restored_rec = scan(url, a)["trash_contract.png"]
            assert request(url, "/api/delete_images", {"ids": [restored_rec["id"]], "run_id": run_id})["ok"]
            trash_items2 = request(url, "/api/query", {"source": "trash", "page": 1, "page_size": 50})["items"]
            assert request(url, "/api/trash/purge", {"ids": [trash_items2[0]["id"]], "run_id": run_id})["ok"]
            assert not trash_copy.exists()
            print("PASS thumbnail-cache removal, Tomato manual override, and Temporary Trash contracts")

            # Exercise macOS LaunchAgent AutoStart, Takoma focus/import, and viewer env/store contracts
            as_init = request(url, "/api/autostart")
            assert as_init.get("ok") is True and as_init.get("enabled") is False and as_init.get("plist_exists") is False, as_init
            as_on = request(url, "/api/autostart", {"enabled": True})
            assert as_on.get("ok") is True and as_on.get("enabled") is True and as_on.get("plist_exists") is True and as_on.get("target_valid") is True, as_on
            as_off = request(url, "/api/autostart", {"enabled": False})
            assert as_off.get("ok") is True and as_off.get("enabled") is False and as_off.get("plist_exists") is False, as_off

            td_quick = request(url, "/api/tiefsee_detect?quick=1")
            assert td_quick.get("ok") is True and td_quick.get("platform") == "macos" and td_quick.get("quick") is True, td_quick
            te = request(url, "/api/tiefsee_env")
            assert te.get("ok") is True and te.get("platform") == "macos" and te.get("store_supported") is False and te.get("needs_install_wizard") is False, te
            ts = request(url, "/api/tiefsee_store", {})
            assert ts.get("ok") is True and ts.get("platform") == "macos" and ts.get("supported") is False and ts.get("opened") is False, ts

            tf = request(url, "/api/takoma_focus", {})
            assert tf.get("ok") is True and tf.get("focused") is True and tf.get("browser") == "Google Chrome", tf
            ti = request(url, "/api/takoma_import", {"id": item_id})
            assert ti.get("ok") is True and ti.get("copied") is True and ti.get("focused") is True and ti.get("clipboard_intact") is True and "⌘V" in ti.get("hint", ""), ti
            ax = request(url, "/api/open_accessibility_settings", {})
            assert "测试模式未启用" in (ax.get("error") or ""), ax
            print("PASS LaunchAgent autostart, Takoma focus/import, accessibility route, and macOS viewer env/store contracts")

            # Exercise loopback LAN & mobile info/switch management contracts (with --lan-loopback --lan-port=0)
            m_info = request(url, "/api/m/info")
            assert m_info.get("app") == "pc" and isinstance(m_info.get("libraries"), list), m_info
            m_sw = request(url, "/api/m/switch", {"path": str(b)})
            assert m_sw.get("ok") is True, m_sw
            m_sw_back = request(url, "/api/m/switch", {"path": str(a)})
            assert m_sw_back.get("ok") is True, m_sw_back
            lan_st = request(url, "/api/lan/status")
            assert lan_st.get("enabled") is False and lan_st.get("listening") is False, lan_st
            lan_wait = request(url, "/api/lan/ask_wait?seq=-1")
            assert lan_wait.get("ask_seq") == 0, lan_wait
            lan_on = request(url, "/api/lan/config", {"enabled": True})
            assert lan_on.get("enabled") is True and lan_on.get("listening") is True and len(lan_on.get("code", "")) == 6, lan_on
            lan_pair = request(url, "/api/lan/pairing", {})
            assert len(lan_pair.get("code", "")) == 6, lan_pair
            lan_rem = request(url, "/api/lan/remove", {"all": True})
            assert lan_rem.get("devices") == [], lan_rem
            lan_off = request(url, "/api/lan/config", {"enabled": False})
            assert lan_off.get("enabled") is False and lan_off.get("listening") is False, lan_off
            print("PASS loopback LAN management and mobile info/switch contracts")

            exports = home / "exports"
            exports.mkdir()
            assert request(url, "/api/qce/config", {"export_dir": str(exports)})["ok"]
            found = request(url, "/api/qce/find")
            assert found["ok"] and found["candidates"] == [] and found["current"] == "", found
            detected = request(url, "/api/qce/detect", {})
            assert not detected["exists"] and detected["edition"] == "unknown", detected
            groups = request(url, "/api/qce/groups")
            assert not groups["api_up"] and groups["groups"] == [], groups
            assert request(url, "/api/sync_health")["ok"]
            assert request(url, "/api/qce/open_dir", {})["ok"]
            assert request(url, "/api/open_qce", {})["need_setup"]
            windows_only = "/api/pick_qce_launcher"
            assert "launcher-user.sh" in request(url, windows_only, {})["error"]
            success_evidence = os.environ.get("KOKOMI_API_EVIDENCE")
            if success_evidence:
                Path(success_evidence + ".platform-rejections").write_text(windows_only + "\n", encoding="utf-8")
            for action in ("start", "stop"):
                response = request(url, f"/api/qce/{action}", {"close_qq": True})
                assert "自动开关 QCE" in response["error"], response
            for route in ("/api/pick_qce_dir", "/api/qce/pick_dir", "/api/qce/pick_export_dir", "/api/qq_pick_root"):
                assert request(url, route, {"initial_dir": str(a)}, timeout=10)["path"] == "", route
            assert request(url, "/api/import_qq_export", {}, timeout=10)["cancelled"]
            log = (runtime / "运行日志.log").read_text()
            assert log.count("NSOpenPanel 已显示并取消") == 5, log
            print("PASS remaining QCE status, Finder access, Mac guidance, and five actual native picker cancellations")


if __name__ == "__main__":
    binary = Path(sys.argv[1]).resolve()
    test_verification_route_recording(binary)
    test_bom_json_contracts(binary)
    test(binary)
