"""Generate private, deterministic fixtures and test the browser-facing image routes."""
from io import BytesIO
import gzip
import hashlib
import json
import os
from pathlib import Path
import shutil
import struct
import sys
import tempfile
from urllib.parse import quote
from urllib.request import Request, urlopen

from PIL import Image, ImageDraw, ImageOps

from host import backend, record_api_access, request, wait_for


def picture():
    image = Image.new("RGB", (512, 512), (208, 213, 201))
    draw = ImageDraw.Draw(image)
    for i in range(28):
        x, y = (i * 97) % 440, (i * 173) % 430
        color = ((i * 47 + 30) % 256, (i * 91 + 55) % 256, (i * 21 + 117) % 256)
        draw.ellipse((x, y, x + 53 + i % 33, y + 73), fill=color)
    draw.polygon([(5, 4), (90, 200), (230, 40)], fill=(31, 39, 81))
    draw.rectangle((198, 369, 423, 480), fill=(110, 22, 56))
    return image


def stealth(image, alpha):
    image = image.convert("RGBA" if alpha else "RGB")
    pixels = image.load()
    params = {"Software": "NovelAI", "Source": "NovelAI Diffusion V5",
              "Description": "青空, test character", "Comment": json.dumps({"prompt": "青空, test character", "uc": "fog", "seed": 42})}
    payload = gzip.compress(json.dumps(params).encode(), mtime=0)
    message = (b"stealth_pngcomp" if alpha else b"stealth_rgbcomp") + struct.pack(">I", 8 * len(payload)) + payload
    channels = (3,) if alpha else (0, 1, 2)
    for i, bit in enumerate(bit for byte in message for bit in f"{byte:08b}"):
        pixel, channel_index = divmod(i, len(channels))
        x, y = divmod(pixel, image.height)
        pixel_value = list(pixels[x, y])
        channel = channels[channel_index]
        pixel_value[channel] = (pixel_value[channel] & 254) | int(bit)
        pixels[x, y] = tuple(pixel_value)
    return image


def hilbert_xy(n, order):
    x = y = 0
    size = 1
    while size < n:
        rx, ry = (order // 2) & 1, (order ^ (order // 2)) & 1
        if ry == 0:
            if rx == 1:
                x, y = size - 1 - x, size - 1 - y
            x, y = y, x
        x, y = x + size * rx, y + size * ry
        order //= 4
        size *= 2
    return x, y


def scramble_square(image):
    # Independent Hilbert reference for the power-of-two square case of Gilbert.
    n = image.width
    curve = [hilbert_xy(n, i) for i in range(n * n)]
    # The Gilbert square starts in the top-left and ends at the top-right.
    offset = round(len(curve) * (5 ** 0.5 - 1) / 2)
    scrambled = Image.new(image.mode, image.size)
    source, dest = image.load(), scrambled.load()
    for i, point in enumerate(curve):
        dest[curve[(i + offset) % len(curve)]] = source[point]
    return scrambled


def scan(url, folder, **options):
    assert request(url, "/api/scan", {"folder": str(folder), **options})["ok"]
    def finished():
        status = request(url, "/api/scan_status")
        assert not status.get("scan_error"), status
        return not status["scanning"]
    wait_for(finished)
    return {item["name"]: item for item in request(url, "/api/query", {})["items"]}


def drop(url, path, name=None):
    req = Request(url + "/api/inspect_drop?name=" + quote(name or path.name), path.read_bytes(),
                  {"Origin": url, "Content-Type": "application/octet-stream"})
    with urlopen(req, timeout=10) as result:
        response = json.load(result)
    assert response["ok"], response
    record_api_access("/api/inspect_drop")
    return response["item"]


def thumbnail(url, record):
    info = Image.open(BytesIO(request(url, f"/api/thumb?id={record['id']}")))
    assert info.format == "JPEG", (record["name"], info.format)
    return info


def test(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-images-") as tmp:
        home = Path(tmp)
        a, b = home / "图库甲", home / "图库乙"
        a.mkdir()
        b.mkdir()
        sprite = picture()
        sprite.save(a / "original.png")
        sprite.resize((340, 340), Image.Resampling.LANCZOS).save(b / "compressed.jpg", quality=76)
        sprite.transpose(Image.Transpose.ROTATE_90).save(b / "rotated.png")
        ImageOps.mirror(sprite).save(b / "flipped.webp", lossless=True)
        alpha = stealth(sprite, True)
        alpha.save(a / "alpha.png", compress_level=0)
        stealth(sprite, False).save(a / "rgb.jpg", format="PNG", compress_level=0)
        scramble_square(alpha).save(a / "scrambled.png", compress_level=0)
        tall = Image.new("RGBA", (512, 2200), (255, 255, 255, 0))
        ImageDraw.Draw(tall).rectangle((100, 1000, 400, 1200), fill=(210, 30, 150, 255))
        tall.save(a / "tall.png")
        orientation = Image.Exif()
        orientation[274] = 6
        sprite.resize((700, 500)).save(a / "oriented.jpg", exif=orientation)
        sprite.save(a / "image.webp", lossless=True)
        frame1 = Image.new("RGB", (64, 64), (220, 40, 60))
        frame2 = Image.new("RGB", (64, 64), (40, 180, 220))
        frame1.save(a / "anim.gif", format="GIF", save_all=True, append_images=[frame2], duration=100, loop=0)
        frame1.save(a / "disguised_anim.jpg", format="GIF", save_all=True, append_images=[frame2], duration=100, loop=0)
        frame1.save(a / "static.gif", format="GIF")
        frame1.save(a / "anim_webp.webp", format="WEBP", save_all=True, append_images=[frame2], duration=100, loop=0)
        q15_buf = BytesIO()
        scramble_square(sprite).save(q15_buf, format="JPEG", quality=15)
        q15_scrambled = home / "q15_scrambled.jpg"
        q15_scrambled.write_bytes(q15_buf.getvalue())

        qq_multi = home / "QQ多份混淆"
        md5_multi = hashlib.md5(b"tomato-multi-copy-fixture").hexdigest()
        (qq_multi / "2026-11" / "Ori").mkdir(parents=True)
        (qq_multi / "2026-11" / "Thumb").mkdir(parents=True)
        (a / "scrambled.png").link_to(qq_multi / "2026-11" / "Thumb" / f"{md5_multi}_720.png")
        Image.open(a / "scrambled.png").resize((256, 256), Image.Resampling.BILINEAR).save(
            qq_multi / "2026-11" / "Ori" / f"{md5_multi}.png", compress_level=0
        )

        workload, next_library = home / "索引暂停", home / "切换扫描"
        workload.mkdir()
        next_library.mkdir()
        for i in range(240):
            os.link(a / "alpha.png", workload / f"index-{i}.png")
        for i in range(900):
            os.link(a / "alpha.png", next_library / f"scan-{i}.png")
        frozen = {"alpha.png": (a / "alpha.png").read_bytes(),
                  "scrambled.png": (a / "scrambled.png").read_bytes()}

        with backend(binary, home, home / "state") as (_, url, data):
            scan(url, b)
            records = scan(url, a, fast_alpha=False)
            assert {"anim.gif", "static.gif", "disguised_anim.jpg", "anim_webp.webp"} <= set(records), records.keys()
            anim_status = wait_for(lambda: (lambda s: s if s.get("anim_total") and s.get("anim_done") == s.get("anim_total") and not s.get("anim_running") else None)(request(url, "/api/scan_status")), seconds=15)
            assert anim_status["anim_count"] == 3, anim_status
            anim_items = {item["name"]: item for item in request(url, "/api/query", {"source": "anim"})["items"]}
            assert set(anim_items) == {"anim.gif", "disguised_anim.jpg", "anim_webp.webp"}, anim_items
            assert anim_items["anim.gif"]["anim"] == "gif"
            assert anim_items["disguised_anim.jpg"]["anim"] == "gif"
            assert anim_items["anim_webp.webp"]["anim"] == "webp"
            assert "anim" not in records["static.gif"] and "anim" not in records["image.webp"]
            assert (data / "image_anim.tsv").is_file()
            print("PASS .gif scan inclusion, content-based GIF/WebP animation index, and source=anim filter")

            for name in ("original.png", "oriented.jpg", "image.webp", "tall.png"):
                thumb = thumbnail(url, records[name])
                if name == "tall.png":
                    assert thumb.height == thumb.width * 3, thumb.size
                    assert all(abs(v - target) <= 3 for v, target in zip(thumb.getpixel((8, 8)), (19, 21, 44)))
                if name == "oriented.jpg":
                    assert thumb.height > thumb.width, thumb.size
            assert len(list((data / "thumb_cache").rglob("*.jpg"))) >= 4
            print("PASS cached JPEG thumbnails, WebP, EXIF, 3:1 crop and alpha background")

            for name in ("alpha.png", "rgb.jpg"):
                record = records[name]
                assert record["source"] == "novelai", record
                original = request(url, f"/api/prompt_detail?id={record['id']}")
                exported = home / "export.png"
                exported.write_bytes(request(url, f"/api/export_meta_png?id={record['id']}"))
                assert Image.open(exported).text["Software"] == "NovelAI"
                roundtrip = drop(url, exported)
                detail = request(url, f"/api/prompt_detail?id={roundtrip['id']}")
                assert detail["positive"] == original["positive"]
            print("PASS alpha/RGB Stealth PNG, disguised extension and parameter export round-trip")

            original_id = records["original.png"]["id"]
            def similar():
                result = request(url, "/api/query", {"similar_to": original_id, "similar_threshold": 91})
                hits = {item["name"] for item in result["items"]}
                return result if {"compressed.jpg", "rotated.png", "flipped.webp"} <= hits else None
            wait_for(similar, seconds=25)
            print("PASS >90% cross-library similarity for JPEG, rotation and mirror")

            scrambled = records["scrambled.png"]
            wait_for(lambda: request(url, "/api/query", {})["items"] and any(
                item["id"] == scrambled["id"] and item.get("tomato")
                for item in request(url, "/api/query", {})["items"]))
            restored = Image.open(BytesIO(request(url, f"/api/img?id={scrambled['id']}")))
            assert restored.convert("RGBA").tobytes() == alpha.tobytes()
            restored_drop = drop(url, a / "scrambled.png")
            assert restored_drop["source"] == "novelai" and restored_drop["untomato"], restored_drop
            assert request(url, f"/api/prompt_detail?id={restored_drop['id']}")["positive"] == "青空, test character"
            for name, before in frozen.items():
                assert (a / name).read_bytes() == before
            print("PASS background and drag-in Tomato restore, exact pixels, recovered Stealth and unchanged originals")

            # The image is generated before it is handed to the native pasteboard adapter.
            request(url, "/api/copy_tomato", {"id": records["alpha.png"]["id"]})
            generated, = (data / "drop_cache/scrambled").rglob("*.png")
            assert Image.open(generated).tobytes() == Image.open(a / "scrambled.png").tobytes()
            assert drop(url, generated)["untomato"]
            print("PASS generated Tomato PNG matches independent Hilbert reference")

            # Manual drop unscramble: low-quality JPEG skips auto-detect, manual /api/drop_untomato recovers it;
            # applying /api/drop_untomato to an unscrambled image warns with ratio > 1.1.
            manual_drop = drop(url, q15_scrambled)
            assert not manual_drop.get("untomato"), manual_drop
            forced = request(url, "/api/drop_untomato", {"id": manual_drop["id"]})
            assert forced.get("ok") and forced["item"].get("untomato") and forced["ratio"] <= 1.1 and "warn" not in forced, forced
            normal_drop = drop(url, a / "original.png")
            warned = request(url, "/api/drop_untomato", {"id": normal_drop["id"]})
            assert warned.get("ok") and warned["ratio"] > 1.1 and "warn" in warned, warned
            print("PASS manual /api/drop_untomato recovery and non-scrambled warning threshold")

            # Multi-copy QQ Tomato: shrunk Ori copy fails standalone unscramble, sibling Thumb _720 restores 512x512 exact pixels.
            multi_records = scan(url, qq_multi)
            ori_rec = multi_records[f"{md5_multi}.png"]
            wait_for(lambda: any(
                item["id"] == ori_rec["id"] and item.get("tomato")
                for item in request(url, "/api/query", {})["items"]
            ))
            multi_restored = Image.open(BytesIO(request(url, f"/api/img?id={ori_rec['id']}")))
            assert multi_restored.size == (512, 512) and multi_restored.convert("RGBA").tobytes() == alpha.tobytes()
            multi_dims = request(url, f"/api/img_dims?id={ori_rec['id']}")
            assert multi_dims == {"w": 512, "h": 512}, multi_dims
            # Re-scrambling an already-scrambled multi-copy Tomato record uses the full restored 512x512 pixels.
            for stale in (data / "drop_cache/scrambled").rglob("*.png"):
                stale.unlink()
            rescrambled = request(url, "/api/copy_tomato", {"id": ori_rec["id"]})
            assert rescrambled.get("ok") and rescrambled["width"] == 512 and rescrambled["height"] == 512, rescrambled
            re_generated, = (data / "drop_cache/scrambled").rglob("*_混淆.png")
            assert Image.open(re_generated).tobytes() == Image.open(a / "scrambled.png").tobytes()
            print("PASS multi-copy QQ Tomato sibling recovery, dimensions, and copy-scrambled re-scramble")

            scan(url, workload)
            assert request(url, "/api/set_options", {"sim_index": True})["ok"]
            wait_for(lambda: request(url, "/api/scan_status")["sim_running"])
            assert request(url, "/api/scan", {"folder": str(next_library)})["ok"]
            def paused():
                status = request(url, "/api/scan_status")
                return status["scanning"] and not status["sim_running"]
            wait_for(paused)
            wait_for(lambda: not request(url, "/api/scan_status")["scanning"])
            print("PASS background similarity indexing paused while a new library was being scanned")

            # Slice 4A/B/C: background Tomato screener (without paging to item!), <30KB skip vs manual drop, and SimGlobal merge.
            tomato_bg_lib = home / "后台番茄与全局相似"
            tomato_bg_lib.mkdir()
            for idx in range(25):
                older_p = tomato_bg_lib / f"plain_{idx:02d}.png"
                sprite.save(older_p, compress_level=0)
                os.utime(older_p, (1770000000 + idx, 1770000000 + idx))
            bg_scrambled = tomato_bg_lib / "z_hidden_tomato.png"
            scramble_square(alpha).save(bg_scrambled, compress_level=0)
            os.utime(bg_scrambled, (1760000000, 1760000000))  # On page 2 (never queried via page=1)
            small_scrambled = tomato_bg_lib / "tiny_tomato.png"
            scramble_square(alpha).save(small_scrambled, compress_level=9)  # Compressed < 30KB
            os.utime(small_scrambled, (1760000000, 1760000000))
            assert small_scrambled.stat().st_size < 30 * 1024
            same_lib_plain = tomato_bg_lib / "00_same_lib_match.png"
            sprite.save(same_lib_plain)

            assert request(url, "/api/scan", {"folder": str(tomato_bg_lib), "ai_only": True, "wait": True})["ok"]
            wait_for(lambda: not request(url, "/api/scan_status")["scanning"])
            t_st = wait_for(lambda: (lambda s: s if s.get("tomato_total", 0) >= 26 and s.get("tomato_done") == s.get("tomato_total") and not s.get("tomato_running") else None)(request(url, "/api/scan_status")), seconds=25)
            assert t_st["tomato_count"] >= 1, t_st
            tom_items = {it["name"]: it for it in request(url, "/api/query", {"source": "tomato"})["items"]}
            assert "z_hidden_tomato.png" in tom_items and "tiny_tomato.png" not in tom_items, tom_items
            ai_view = {it["name"]: it for it in request(url, "/api/query", {"source": "ai", "page_size": 50})["items"]}
            assert "z_hidden_tomato.png" in ai_view and ai_view["z_hidden_tomato.png"].get("tomato") is True, ai_view
            tiny_drop = drop(url, small_scrambled)
            forced_tiny = request(url, "/api/drop_untomato", {"id": tiny_drop["id"]})
            assert forced_tiny.get("ok") and forced_tiny["item"].get("untomato"), forced_tiny

            sim_target_id = request(url, "/api/query", {"source": "all", "page": 1})["items"][0]["id"]
            same_match_id = {it["name"]: it for it in request(url, "/api/query", {"source": "all", "page_size": 50})["items"]}["00_same_lib_match.png"]["id"]
            def sim_global_resolved():
                res = request(url, "/api/query", {"similar_to": same_match_id, "similar_scope": "all", "similar_threshold": 90})
                by_name = {it["name"]: it for it in res["items"]}
                return by_name if "00_same_lib_match.png" in by_name and "rotated.png" in by_name else None
            sg = wait_for(sim_global_resolved, seconds=25)
            assert sg["00_same_lib_match.png"]["id"] == same_match_id and "lib" not in sg["00_same_lib_match.png"], sg["00_same_lib_match.png"]
            assert sg["rotated.png"].get("lib") == b.name, sg["rotated.png"]

            # Slice 4D: Stealth >=100KB/512px threshold & fast_alpha_only toggle invalidates ONLY .png (0 JPEG re-parse).
            import sqlite3
            stealth_dir = home / "隐写阈值与仅PNG失效"
            stealth_dir.mkdir()
            small_stealth = stealth_dir / "small_compressed_stealth.png"
            alpha.save(small_stealth, compress_level=9)
            assert small_stealth.stat().st_size < 100 * 1024
            rgb_full = stealth_dir / "rgb_full_stealth.png"
            stealth(sprite, False).save(rgb_full, compress_level=0)
            plain_jpg = stealth_dir / "plain_keep.jpg"
            sprite.save(plain_jpg, format="JPEG", quality=90)

            assert request(url, "/api/scan", {"folder": str(stealth_dir), "fast_alpha": True, "wait": True})["ok"]
            wait_for(lambda: not request(url, "/api/scan_status")["scanning"])
            first_q = {it["name"]: it for it in request(url, "/api/query", {"source": "all"})["items"]}
            assert first_q["small_compressed_stealth.png"]["source"] == "none", first_q
            assert first_q["rgb_full_stealth.png"]["source"] == "none", first_q
            sqlite_path = data / "tiefsee_filter_cache.sqlite"
            with sqlite3.connect(f"file:{sqlite_path}?mode=ro", uri=True) as conn:
                ver_jpg_before = conn.execute("SELECT cache_ver FROM file WHERE path = ?", (str(plain_jpg.resolve()),)).fetchone()[0]
                ver_png_before = conn.execute("SELECT cache_ver FROM file WHERE path = ?", (str(rgb_full.resolve()),)).fetchone()[0]
            assert ver_jpg_before == 11 and ver_png_before == 11, (ver_jpg_before, ver_png_before)

            assert request(url, "/api/scan", {"folder": str(stealth_dir), "fast_alpha": False, "wait": True})["ok"]
            wait_for(lambda: not request(url, "/api/scan_status")["scanning"])
            second_q = {it["name"]: it for it in request(url, "/api/query", {"source": "all"})["items"]}
            assert second_q["rgb_full_stealth.png"]["source"] == "novelai", second_q
            assert second_q["small_compressed_stealth.png"]["source"] == "none", second_q
            with sqlite3.connect(f"file:{sqlite_path}?mode=ro", uri=True) as conn:
                ver_jpg_after = conn.execute("SELECT cache_ver FROM file WHERE path = ?", (str(plain_jpg.resolve()),)).fetchone()[0]
                ver_png_after = conn.execute("SELECT cache_ver FROM file WHERE path = ?", (str(rgb_full.resolve()),)).fetchone()[0]
            assert ver_jpg_after == 11 and ver_png_after == 12, (ver_jpg_after, ver_png_after)
            print("PASS Slice 4 Tomato background screener, SimGlobal current-lib merge, and Stealth/PNG-only cache invalidation")


if __name__ == "__main__":
    test(Path(sys.argv[1]).resolve())
