"""Verify AppKit pasteboard representations, picker cancellation and browser image data."""
import errno
from pathlib import Path
import json
import os
import shutil
import subprocess
import sys
import tempfile
import time
import uuid

from PIL import Image

from host import backend, request, wait_for
from images import drop, picture, scan, scramble_square, stealth


def _rmtree_with_retry(path):
    for attempt in range(25):
        try:
            shutil.rmtree(path)
            return
        except OSError as exc:
            # Launch Services (/api/reveal, /api/open_folder) can make Finder write .DS_Store asynchronously during teardown.
            if exc.errno not in (errno.ENOTEMPTY, errno.EEXIST, errno.EBUSY) or attempt == 24:
                raise
            time.sleep(0.1)


def test(binary):
    home = Path(tempfile.mkdtemp(prefix="kokomi-desktop-"))
    try:
        library = home / "图库"
        library.mkdir()
        image = picture()
        original = library / "图像 #42.webp"
        image.save(original, lossless=True)
        alpha = stealth(image, True)
        disguised = library / "隐写.jpg"
        alpha.save(disguised, format="PNG", compress_level=0)
        disguised_gif = library / "假装动图.jpg"
        g1 = Image.new("RGB", (64, 64), (240, 50, 50))
        g2 = Image.new("RGB", (64, 64), (50, 50, 240))
        g1.save(disguised_gif, format="GIF", save_all=True, append_images=[g2], duration=100, loop=0)
        scrambled = home / "scrambled.png"
        scramble_square(alpha).save(scrambled, compress_level=0)
        board = "com.kokomi.verify." + uuid.uuid4().hex
        readback = home / "read-pasteboard"
        swift = Path(__file__).with_name("PasteboardRead.swift")
        subprocess.run(["swiftc", "-O", str(swift), "-o", str(readback)], timeout=45, check=True)
        environment = {"KOKOMI_PASTEBOARD_NAME": board, "KOKOMI_VERIFY_PICKER_CANCEL": "1",
                       "KOKOMI_DESKTOP_BACKGROUND": "1"}
        try:
            with backend(binary, home, home / "state", env=environment) as (_, url, data):
                records = scan(url, library)
                pure = records[original.name]
                copied = request(url, "/api/copy_image", {"id": pure["id"]})
                assert copied.get("ok") and copied["with_bitmap"], copied
                png = home / "read.png"
                info = json.loads(subprocess.check_output([str(readback), board, str(png)], timeout=5))
                assert Path(info["path"]).resolve() == original.resolve(), info
                assert {"public.file-url", "public.png"} <= set(info["types"].split(",")), info
                assert Image.open(png).convert("RGB").tobytes() == image.tobytes()
                print("PASS real AppKit file URL + public.png in the same pasteboard item, read by a separate process")

                tomato = request(url, "/api/copy_tomato", {"id": records[disguised.name]["id"]})
                assert tomato.get("ok") and tomato["width"] == 512 and tomato["height"] == 512, tomato
                info = json.loads(subprocess.check_output([str(readback), board, str(png)], timeout=5))
                assert Image.open(info["path"]).tobytes() == Image.open(scrambled).tobytes()
                assert png.read_bytes() == Path(info["path"]).read_bytes()
                restored = drop(url, png)
                assert restored["untomato"] and restored["source"] == "novelai", restored
                print("PASS Tomato file URL and PNG bytes on pasteboard, with recovered Stealth metadata")

                # A second synthetic file goes through the browser's upload endpoint without changing the library.
                normal_drop = drop(url, original)
                assert normal_drop["drop"] and normal_drop["source"] == "none"
                assert request(url, "/api/query", {})["total"] == 3
                drag = request(url, f"/api/drag_info?id={records[disguised.name]['id']}")
                assert drag["name"] == "隐写.png" and drag["mime"] == "image/png", drag
                assert request(url, f"/api/img?id={records[disguised.name]['id']}&dl=1") == disguised.read_bytes()
                gif_rec = records[disguised_gif.name]
                gif_drag = request(url, f"/api/drag_info?id={gif_rec['id']}")
                assert gif_drag["name"] == "假装动图.gif" and gif_drag["mime"] == "image/gif", gif_drag
                assert request(url, f"/api/img?id={gif_rec['id']}&dl=1") == disguised_gif.read_bytes()
                copied_gif = request(url, "/api/copy_image", {"id": gif_rec["id"]})
                assert copied_gif.get("ok") and copied_gif["with_bitmap"], copied_gif
                info = json.loads(subprocess.check_output([str(readback), board, str(png)], timeout=5))
                assert Path(info["path"]).name == "假装动图.gif", info
                assert Path(info["path"]).read_bytes() == disguised_gif.read_bytes()
                print("PASS drag-in isolation, corrected PNG/GIF drag-out, and clipboard copy extension restoration")
                if os.environ.get("KOKOMI_SKIP_BROWSER") != "1":
                    subprocess.run(["node", str(Path(__file__).with_name("drag-browser.mjs")), url,
                                    str(home), str(scrambled), str(original), str(disguised)], check=True, timeout=70)
                else:
                    print("SKIP browser drag gestures (verified raw HTTP upload and download bytes)")

                scrambled_copy = library / "还原源.png"
                shutil.copyfile(scrambled, scrambled_copy)
                records = scan(url, library)
                rid = records[scrambled_copy.name]["id"]
                wait_for(lambda: rid in request(url, "/api/tomato_flags", {"ids": [rid]})["ids"])
                assert request(url, "/api/copy_image", {"id": rid}).get("ok")
                info = json.loads(subprocess.check_output([str(readback), board, str(png)], timeout=5))
                assert Path(info["path"]).name == "还原源_已还原.png"
                assert Image.open(png).tobytes() == alpha.tobytes()
                assert Image.open(info["path"]).tobytes() == alpha.tobytes()
                print("PASS copying a scrambled library image returns its restored file and bitmap")

                assert request(url, "/api/copy_tomato", {"id": rid}).get("ok")
                info = json.loads(subprocess.check_output([str(readback), board, str(png)], timeout=5))
                assert Path(info["path"]).name.endswith("_混淆.png")
                assert Image.open(info["path"]).tobytes() == Image.open(scrambled).tobytes()
                print("PASS copy_tomato on an already-scrambled library image re-scrambles from restored pixels")

                for route in ("/api/pick_folder", "/api/pick_export_dir", "/api/pick_qqmap", "/api/pick_tiefsee"):
                    response = request(url, route, {"initial_dir": str(library), "no_save": True})
                    assert response.get("path") == "", (route, response)
                log = (data / "运行日志.log").read_text()
                assert log.count("NSOpenPanel 已显示并取消") == 4, log
                print("PASS native folder, export folder, JSON and .app panels opened and cancelled")
                pure = records[original.name]
                assert request(url, "/api/reveal", {"id": pure["id"]}).get("ok")
                assert request(url, "/api/open_folder", {"dir": str(library)}).get("ok")
                assert request(url, "/api/open_tiefsee", {"id": pure["id"], "use_tiefsee": False}).get("ok")
                print("PASS macOS Reveal, Open Folder and default image Open accepted by Launch Services")
        finally:
            subprocess.run([str(readback), board, "--release"], timeout=5, check=True)
    finally:
        _rmtree_with_retry(home)


if __name__ == "__main__":
    test(Path(sys.argv[1]).resolve())
