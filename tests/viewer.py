"""Verify native viewer discovery and launches, inode order, and real FAT fallback."""
from io import BytesIO
import os
from pathlib import Path
import shutil
import sys
import tempfile

from PIL import Image

from host import backend, request, wait_for
from images import picture, scan
from library import query
from volumes import volume


def queue(url, **body):
    return request(url, "/api/open_filtered_tiefsee", body)


def test(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-viewer-") as temp:
        home = Path(temp)
        a = home / "阅览"
        a.mkdir()
        private_root = a / ".tiefsee_filter_view"
        private_root.mkdir()
        existing = private_root / "keep.txt"
        existing.write_text("existing user file fixture")
        image = picture()
        for i, name in enumerate(("中文.png", "choose.png", "last.png")):
            path = a / name
            image.save(path)
            os.utime(path, (1700000100 + i, 1700000100 + i))

        with backend(binary, home, home / "data", env={"KOKOMI_DESKTOP_BACKGROUND": "1"}) as (process, url, data):
            found = request(url, "/api/tiefsee_detect")
            assert found.get("ok"), found
            previews = [Path(x["path"]) for x in found["candidates"] if Path(x["path"]).name == "Preview.app"]
            preview, = previews
            assert not found["current_ok"] and preview.is_dir()
            pixea = next((Path(x["path"]) for x in found["candidates"] if Path(x["path"]).name == "Pixea.app"), None)
            if Path("/Applications/Pixea.app").is_dir():
                assert pixea is not None, found
            preview_icon = Image.open(BytesIO(request(url, "/api/tiefsee_icon")))
            assert preview_icon.format == "PNG" and preview_icon.size == (64, 64)
            print("PASS Launch Services viewer discovery and fallback 64×64 Preview icon")

            items = scan(url, a)
            item = items["choose.png"]
            single = request(url, "/api/open_tiefsee", {"id": item["id"], "use_tiefsee": True})
            assert single.get("ok") and not single["used_tiefsee"], single
            first = queue(url, sort="old", selected_id=item["id"])
            assert first.get("ok") and first["linked"] == 3 and first["copied"] == 0, first
            assert first["opened_name"] == "choose.png" and first["viewer_app"] == str(preview), first
            first_dir = Path(first["queue_dir"])
            for position, item_name in enumerate(query(url, sort="old"), start=1):
                source = a / item_name
                linked = first_dir / f"{position:06d}_{item_name}"
                assert os.path.samestat(source.stat(), linked.stat()), (source, linked)

            chosen = pixea or preview
            assert request(url, "/api/tiefsee_set", {"path": str(chosen)})["ok"]
            bound = Image.open(BytesIO(request(url, "/api/tiefsee_icon")))
            assert bound.format == "PNG" and bound.size == (64, 64) and bound.convert("RGBA").getbbox()
            single_bound = request(url, "/api/open_tiefsee", {"id": item["id"], "use_tiefsee": True})
            assert single_bound.get("ok") and single_bound["used_tiefsee"], single_bound
            second = queue(url, sort="old", ids=[items["last.png"]["id"], item["id"]], selected_id=item["id"])
            assert second.get("ok") and second["linked"] == 2 and second["viewer_app"] == str(chosen), second
            assert [p.name for p in sorted(Path(second["queue_dir"]).glob("*"))] == ["000001_choose.png", "000002_last.png"]
            wait_for(lambda: not first_dir.exists())
            assert existing.read_text() == "existing user file fixture"
            print(f"PASS Preview and bound {chosen.stem} opens, checked order, matched APFS inodes and old queue removal")

            with volume(home, "MS-DOS FAT32", size="96m") as disk:
                folder = disk / "fat-fixtures"
                folder.mkdir()
                for i in range(301):
                    shutil.copyfile(a / "中文.png", folder / f"entry-{i:03d}.png")
                (folder / "._entry-000.png").write_bytes(bytes.fromhex("0005160700020000"))
                scan(url, folder)
                assert request(url, "/api/query", {})["total"] == 301
                limited = queue(url, sort="old")
                assert "300" in limited.get("error", "") and "301" in limited["error"], limited
                assert not list((folder / ".tiefsee_filter_view").rglob("*.png"))
                checked = query(url, page_size=1000)["entry-300.png"]
                fallback = queue(url, ids=[checked["id"]])
                assert fallback.get("ok") and fallback["linked"] == 0 and fallback["copied"] == 1, fallback
                copy, = Path(fallback["queue_dir"]).glob("[0-9]*.png")
                assert not os.path.samestat(copy.stat(), (folder / checked["name"]).stat())
                assert copy.read_bytes() == (folder / checked["name"]).read_bytes()
                print("PASS FAT32 hardlink rejection, byte-identical bounded copy and rejected 301-file queue")
                assert request(url, "/api/shutdown", {})["ok"]
                assert process.wait(timeout=12) == 0
                assert not Path(fallback["queue_dir"]).exists()
                assert not Path(second["queue_dir"]).exists()
                assert existing.is_file() and len(list(a.glob("*.png"))) == 3
            print("PASS shutdown removes only owned queue files on both volumes")


if __name__ == "__main__":
    test(Path(sys.argv[1]).resolve())
