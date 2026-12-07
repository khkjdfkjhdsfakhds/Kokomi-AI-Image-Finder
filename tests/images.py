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
import zlib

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


def test_simglobal_multicopy_hashmtime_and_2500_candidate_attribution(binary):
    import hashlib
    from PIL.PngImagePlugin import PngInfo
    with tempfile.TemporaryDirectory(prefix="kokomi-simglobal-fix-") as tmp:
        home = Path(tmp).resolve()
        other_qq = home / "qq_other_lib"
        ori_dir = other_qq / "2026-10" / "Ori"
        thumb_dir = other_qq / "2026-10" / "Thumb"
        ori_dir.mkdir(parents=True)
        thumb_dir.mkdir(parents=True)

        md5_pair = hashlib.md5(b"simglobal-multicopy-pair").hexdigest()
        tiny_img = Image.new("RGB", (64, 64), (30, 120, 210))
        # Large Ori copy vs smaller Thumb copy with distinct mtimes & sizes
        ori_path = ori_dir / f"{md5_pair}.png"
        thumb_path = thumb_dir / f"{md5_pair}_720.jpg"
        info = PngInfo()
        info.add_itxt("Software", "NovelAI")
        info.add_itxt("Description", "ori pair")
        tiny_img.save(ori_path, format="PNG", compress_level=0, pnginfo=info)
        tiny_img.save(thumb_path, format="JPEG", quality=70)
        assert thumb_path.stat().st_size < ori_path.stat().st_size
        os.utime(ori_path, (1770001000, 1770001000))
        os.utime(thumb_path, (1770000500, 1770000500))

        # Second scenario dirs: >2500 raw candidates (600 stale + 1940 live foreign + current-lib match after index 2500)
        cur_lib = home / "cur_sim_lib"
        cur_lib.mkdir()
        bulk_lib = home / "bulk_sim_lib"
        bulk_lib.mkdir()

        seed_png = cur_lib / "query_target.png"
        # Use textured image (not uniform solid) so pHash/dHash distance is well-defined
        tex = Image.new("RGB", (64, 64))
        for y in range(64):
            for x in range(64):
                tex.putpixel((x, y), ((x * 7 + y * 3) % 256, (y * 11) % 256, ((x ^ y) * 5) % 256))
        tex.save(seed_png, format="PNG", compress_level=1)
        os.utime(seed_png, (1770002000, 1770002000))

        seed_bytes = seed_png.read_bytes()
        match_cur = cur_lib / "z_match_in_cur.png"
        match_cur.write_bytes(seed_bytes)
        os.utime(match_cur, (1760000000, 1760000000))  # Older than bulk_lib -> sorted past index 2500

        stale_seed = bulk_lib / "stale_0000.png"
        stale_seed.write_bytes(seed_bytes)
        os.utime(stale_seed, (1780000000, 1780000000))
        stale_paths = [stale_seed]
        for i in range(1, 600):
            p = bulk_lib / f"stale_{i:04d}.png"
            os.link(stale_seed, p)
            stale_paths.append(p)
        live_seed = bulk_lib / "live_0000.png"
        live_seed.write_bytes(seed_bytes)
        os.utime(live_seed, (1775000000, 1775000000))
        for i in range(1, 1940):
            p = bulk_lib / f"live_{i:04d}.png"
            os.link(live_seed, p)

        data = home / "state"
        data.mkdir()
        (data / "tiefsee_filter_config.json").write_text(json.dumps({
            "auto_check_update": False, "auto_sync_qce": False, "ai_only": False, "sim_index": False,
        }), encoding="utf-8")

        log_path = data / "运行日志.log"

        # 1) First run: index other_qq + bulk_lib + cur_lib, then enable sim_index and finish hashing
        with backend(binary, home, data) as (_, url, _):
            scan(url, other_qq, ai_only=False)
            assert request(url, "/api/query", {"source": "all"})["total"] == 1
            scan(url, bulk_lib, ai_only=False)
            assert request(url, "/api/query", {"source": "all"})["total"] == 2540
            cur_recs = scan(url, cur_lib, ai_only=False)
            assert len(cur_recs) == 2

            assert request(url, "/api/set_options", {"sim_index": True})["ok"]
            wait_for(lambda: (
                (st := request(url, "/api/scan_status"))
                and st.get("sim_all_total", 0) >= 2543
                and st.get("sim_all_done") == st.get("sim_all_total")
                and not st.get("sim_running")
            ), seconds=40)

        # 2) Restart backend: multi-copy Ori/Thumb in other_qq MUST already be joined in file_analysis (no re-hash!)
        log_offset = len(log_path.read_text(encoding="utf-8-sig"))
        with backend(binary, home, data) as (_, url, _):
            wait_for(lambda: (st := request(url, "/api/scan_status")) and not st["scanning"] and not st.get("reconciling"), seconds=15)
            st2 = wait_for(lambda: (
                (st := request(url, "/api/scan_status"))
                and st.get("sim_all_total", 0) >= 2543
                and st.get("sim_all_done") == st.get("sim_all_total")
                and not st.get("sim_running")
                and st
            ), seconds=20)
            assert st2["sim_all_done"] == st2["sim_all_total"], st2
            second_log = log_path.read_text(encoding="utf-8-sig")[log_offset:]
            assert "接着在后台算其它图库里的" not in second_log, second_log

            # 3) Delete 600 newest bulk_lib files -> match_cur sits past index 2500 in raw, yet within first 2000 live hits!
            for p in stale_paths:
                p.unlink()
            cur_recs2 = query = {it["name"]: it for it in request(url, "/api/query", {"source": "all"})["items"]}
            target_id = cur_recs2["query_target.png"]["id"]
            match_id = cur_recs2["z_match_in_cur.png"]["id"]
            sim_res = request(url, "/api/query", {
                "similar_to": target_id, "similar_scope": "all", "similar_threshold": 90, "page_size": 500,
            })
            assert sim_res["total"] == 1942, sim_res["total"]
            # Find z_match_in_cur.png on the last page (page 4 of 500)
            last_page = (sim_res["total"] + 499) // 500
            last_res = request(url, "/api/query", {
                "similar_to": target_id, "similar_scope": "all", "similar_threshold": 90, "page": last_page, "page_size": 500,
            })
            by_name = {it["name"]: it for it in last_res["items"]}
            assert "z_match_in_cur.png" in by_name, (last_page, len(last_res["items"]), list(by_name)[:5])
            hit = by_name["z_match_in_cur.png"]
            assert hit["id"] == match_id and "lib" not in hit, f"Expected current-lib record id={match_id} without foreign lib, got {hit}"
        print("PASS SimGlobal multi-copy HashMtime/HashSize persistence and >2500 candidate current-library attribution")


def _make_png_chunk(ctype: bytes, payload: bytes) -> bytes:
    return struct.pack(">I", len(payload)) + ctype + payload + struct.pack(">I", zlib.crc32(ctype + payload) & 0xFFFFFFFF)


def test_disguised_multi_idat_png_metadata(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-png-seq-") as tmp:
        home = Path(tmp)
        lib = home / "png_seq_lib"
        lib.mkdir()

        # (a) Valid 512x512 RGB PNG disguised as .jpg with 128 x ~32KB IDAT chunks and trailing NovelAI tEXt + zTXt
        row = b"\x00" + bytes((i * 73) & 0xFF for i in range(512 * 3))
        comp_512 = zlib.compress(row * 512, level=0)
        pad_blocks = b"\x00\x00\x00\xff\xff" * 685000  # ~3.425 MB valid RFC1951 empty stored deflate blocks
        zstream_a = comp_512[:2] + pad_blocks + comp_512[2:]
        chunk_sz = len(zstream_a) // 128 + 1
        idats_a = [_make_png_chunk(b"IDAT", zstream_a[i:i + chunk_sz]) for i in range(0, len(zstream_a), chunk_sz)]
        assert len(idats_a) == 128, len(idats_a)
        ihdr_a = struct.pack(">IIBBBBB", 512, 512, 8, 2, 0, 0, 0)
        comment_json = json.dumps({"prompt": "1girl, moonlit garden", "uc": "blurry", "seed": 7}).encode("utf-8")
        ztxt_payload = b"Comment\x00\x00" + zlib.compress(comment_json)
        multi_png = (
            b"\x89PNG\r\n\x1a\n"
            + _make_png_chunk(b"IHDR", ihdr_a)
            + b"".join(idats_a)
            + _make_png_chunk(b"tEXt", b"Software\x00NovelAI")
            + _make_png_chunk(b"zTXt", ztxt_payload)
            + _make_png_chunk(b"IEND", b"")
        )
        assert len(multi_png) > 4 * 1024 * 1024
        (lib / "multi_idat_disguised.jpg").write_bytes(multi_png)

        # (b) Valid PNG with a single >2.5 MB IDAT chunk followed by trailing ComfyUI tEXt chunk (exercises >2 MB seek fallback)
        row_b = b"\x00" + bytes((i * 29) & 0xFF for i in range(128 * 3))
        comp_128 = zlib.compress(row_b * 128, level=0)
        zstream_b = comp_128[:2] + (b"\x00\x00\x00\xff\xff" * 520000) + comp_128[2:]
        assert len(zstream_b) > int(2.5 * 1024 * 1024)
        ihdr_b = struct.pack(">IIBBBBB", 128, 128, 8, 2, 0, 0, 0)
        comfy_prompt = json.dumps({
            "1": {"class_type": "KSampler", "inputs": {"model": ["2", 0]}},
            "2": {"class_type": "CheckpointLoaderSimple", "inputs": {"ckpt_name": "huge_seek_model.safetensors"}},
        }).encode("utf-8")
        huge_png = (
            b"\x89PNG\r\n\x1a\n"
            + _make_png_chunk(b"IHDR", ihdr_b)
            + _make_png_chunk(b"IDAT", zstream_b)
            + _make_png_chunk(b"tEXt", b"prompt\x00" + comfy_prompt)
            + _make_png_chunk(b"IEND", b"")
        )
        (lib / "huge_single_idat.png").write_bytes(huge_png)

        # (c) Truncated mid-chunk PNG must not crash scan or emit [ERROR]
        ihdr_c = struct.pack(">IIBBBBB", 64, 64, 8, 2, 0, 0, 0)
        (lib / "truncated_corrupt.png").write_bytes(
            b"\x89PNG\r\n\x1a\n" + _make_png_chunk(b"IHDR", ihdr_c) + struct.pack(">I", 65536) + b"IDAT\x78\x9c\x01"
        )

        with backend(binary, home, home / "state") as (_, url, data):
            records = scan(url, lib, ai_only=False, fast_alpha=False)
            assert {"multi_idat_disguised.jpg", "huge_single_idat.png"} <= set(records), records.keys()

            disguised = records["multi_idat_disguised.jpg"]
            assert disguised["source"] == "novelai", disguised
            detail_a = request(url, f"/api/prompt_detail?id={disguised['id']}")
            assert "moonlit garden" in detail_a["positive"], detail_a
            assert "blurry" in detail_a["negative"], detail_a
            dims_a = request(url, f"/api/img_dims?id={disguised['id']}")
            assert dims_a == {"w": 512, "h": 512}, dims_a
            thumb_a = thumbnail(url, disguised)
            assert thumb_a.size[0] > 0 and thumb_a.size[1] > 0

            huge = records["huge_single_idat.png"]
            assert huge["source"] == "comfyui", huge
            assert "huge_seek_model" in huge["model"], huge

            log_txt = (data / "运行日志.log").read_text(encoding="utf-8-sig")
            assert "[ERROR]" not in log_txt, log_txt
        print("PASS disguised 128-IDAT PNG sequential metadata, >2.5MB single-IDAT seek fallback, and truncated PNG safety")


if __name__ == "__main__":
    binary = Path(sys.argv[1]).resolve()
    if sys.argv[2:] == ["--fix-sim"]:
        test_simglobal_multicopy_hashmtime_and_2500_candidate_attribution(binary)
    elif sys.argv[2:] == ["--png-seq"]:
        test_disguised_multi_idat_png_metadata(binary)
    else:
        test(binary)
        test_simglobal_multicopy_hashmtime_and_2500_candidate_attribution(binary)
        test_disguised_multi_idat_png_metadata(binary)
