"""Exercise the remaining read/configuration contracts and native cancellation paths."""
from pathlib import Path
import sys
import tempfile

from host import backend, request
from images import picture, scan, thumbnail
from qq import qq_pic


def test(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-contracts-") as temp:
        home = Path(temp)
        pic = qq_pic(home)
        a = pic / "2026-11"
        b = home / "saved"
        a.mkdir(parents=True)
        b.mkdir()
        picture().save(a / "fixture.png")
        env = {"KOKOMI_VERIFY_PICKER_CANCEL": "1", "KOKOMI_DESKTOP_BACKGROUND": "1"}
        with backend(binary, home, home / "state", env=env) as (_, url, runtime):
            record = scan(url, a)["fixture.png"]
            item_id = record["id"]
            assert request(url, "/api/count", {"ids": [item_id]})["count"] == 1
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
            print("PASS thumbnail-cache removal and Tomato manual override")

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
            assert "launcher-user.sh" in request(url, "/api/pick_qce_launcher", {})["error"]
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
    test(Path(sys.argv[1]).resolve())
