"""v2.0 T4 (#27) verification suite: Same Image grouping, three-layer metadata precedence,
unified output resolver (Copy/Drag/Download), image stacking, Same Prompt (with collision
disambiguation & SameGroup dedup), and 3-way overlapping cross-library StarScope."""
from io import BytesIO
import gzip
import hashlib
import json
import os
from pathlib import Path
import sqlite3
import struct
import subprocess
import sys
import tempfile
import time
import uuid
from urllib.error import HTTPError
from urllib.parse import quote
from urllib.request import Request, urlopen

from PIL import Image, ImageDraw
from PIL.PngImagePlugin import PngInfo

from host import backend, record_api_access, request, wait_for
from images import scramble_square


def _wait_idle(url, seconds=15):
    def finished():
        st = request(url, "/api/scan_status")
        assert not st.get("scan_error"), st
        if not st.get("scanning") and not st.get("reconciling"):
            return st
        return None
    return wait_for(finished, seconds=seconds)


def _wait_same_ready(url, min_same_ver=1, min_sim_all=0, seconds=20):
    def ready():
        st = request(url, "/api/scan_status")
        assert not st.get("scan_error"), st
        if st.get("scanning") or st.get("reconciling"):
            return None
        if st.get("sim_running") or st.get("same_running"):
            return None
        if st.get("same_version", 0) < min_same_ver:
            return None
        if min_sim_all > 0 and st.get("sim_all_done", 0) < min_sim_all:
            return None
        return st
    return wait_for(ready, seconds=seconds)


def _scan(url, folder, **options):
    assert request(url, "/api/scan", {"folder": str(folder), **options})["ok"]
    _wait_idle(url)
    res = request(url, "/api/query", {"source": "all", "page_size": 200})
    return {it["name"]: it for it in res["items"]}


def _assert_zero_errors(log_path):
    if not log_path.exists():
        return
    txt = log_path.read_text(encoding="utf-8-sig")
    errs = [ln for ln in txt.splitlines() if "[ERROR]" in ln]
    assert not errs, "Unexpected [ERROR] lines in log:\n" + "\n".join(errs[:20])


def _rich_scene(seed, w=512, h=512):
    """Build a visually distinctive high-contrast scene per seed for reliable SimHash/SameCompare."""
    im = Image.new("RGB", (w, h))
    px = im.load()
    # Deterministic per-seed directional color gradient
    r_phase = (seed * 53 + 17) % 180
    g_phase = (seed * 97 + 41) % 180
    b_phase = (seed * 131 + 73) % 180
    flip_x = (seed & 1) != 0
    flip_y = (seed & 2) != 0
    for y in range(h):
        ny = (h - 1 - y) / max(1, h - 1) if flip_y else y / max(1, h - 1)
        for x in range(w):
            nx = (w - 1 - x) / max(1, w - 1) if flip_x else x / max(1, w - 1)
            r = int((r_phase + nx * 160 + ny * 60) % 256)
            g = int((g_phase + ny * 170 + (1 - nx) * 50) % 256)
            b = int((b_phase + (nx + ny) * 90) % 256)
            px[x, y] = (r, g, b)
    draw = ImageDraw.Draw(im)
    # Distinct geometric landmarks per seed so pHash/dHash/SameCompare separate different seeds strongly
    for k in range(6):
        hval = ((seed + 1) * 2654435761 + k * 40503) & 0xFFFFFFFF
        x0 = (hval % (w - w // 4))
        y0 = ((hval >> 8) % (h - h // 4))
        bw = w // 6 + ((hval >> 16) % (w // 4))
        bh = h // 6 + ((hval >> 20) % (h // 4))
        col = ((hval >> 4) & 255, (hval >> 12) & 255, (hval >> 24) & 255)
        if (k + seed) % 3 == 0:
            draw.rectangle((x0, y0, min(w - 1, x0 + bw), min(h - 1, y0 + bh)), fill=col, outline=(255, 255, 255), width=3)
        elif (k + seed) % 3 == 1:
            draw.ellipse((x0, y0, min(w - 1, x0 + bw), min(h - 1, y0 + bh)), fill=col, outline=(10, 10, 10), width=3)
        else:
            draw.polygon(
                [(x0, y0), (min(w - 1, x0 + bw), y0 + bh // 2), (x0 + bw // 3, min(h - 1, y0 + bh))],
                fill=col,
                outline=(240, 240, 20),
            )
    return im


def _nai_png_info(prompt, uc="lowres, blurry", seed=12345, steps=28, width=512, height=512, extra_comment=None, extra_chunks=None):
    comment = {
        "prompt": prompt,
        "uc": uc,
        "steps": steps,
        "scale": 5.5,
        "seed": seed,
        "width": width,
        "height": height,
        "sampler": "k_euler_ancestral",
    }
    if extra_comment:
        comment.update(extra_comment)
    chunks = {
        "Software": "NovelAI",
        "Source": "NovelAI Diffusion V4.5 C02D4F98",
        "Description": prompt,
        "Comment": json.dumps(comment, ensure_ascii=False),
    }
    if extra_chunks:
        chunks.update(extra_chunks)
    info = PngInfo()
    for k, v in chunks.items():
        if v is None:
            continue
        if any(ord(c) > 127 for c in v):
            info.add_itxt(k, v)
        else:
            info.add_text(k, v)
    return info


def _save_nai_png(path, image, prompt, **kwargs):
    w, h = image.size
    info = _nai_png_info(prompt, width=w, height=h, **kwargs)
    image.save(path, format="PNG", pnginfo=info)


def _save_a1111_png(path, image, prompt, uc="bad hands", model="animagineXL_v31", seed=99999, steps=24):
    w, h = image.size
    params = (
        f"{prompt}\n"
        f"Negative prompt: {uc}\n"
        f"Steps: {steps}, Sampler: Euler a, CFG scale: 7, Seed: {seed}, Size: {w}x{h}, Model: {model}"
    )
    info = PngInfo()
    info.add_text("parameters", params)
    image.save(path, format="PNG", pnginfo=info)


# ---------------------------------------------------------------------------
# Slice 1: Same Image Grouping Across Libraries, DataDir Persistence,
#          Immutable SameView, & Live Trash / Placeholder Donor Revalidation
# ---------------------------------------------------------------------------
def test_slice1_same_image_grouping_and_revalidation(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-v2-same-s1-") as tmp:
        home = Path(tmp).resolve()
        data = home / "state"
        lib_a = home / "lib_a_originals"
        lib_b = home / "lib_b_copies"
        lib_a.mkdir()
        lib_b.mkdir()

        scene1 = _rich_scene(1, 512, 512)
        scene2 = _rich_scene(2, 512, 512)
        scene3 = _rich_scene(3, 512, 512)

        # libA: original AI PNG + placeholder-rule donor PNG
        _save_nai_png(lib_a / "orig_scene1.png", scene1, "silver hair, moonlit shrine, glowing lantern", seed=1001)
        _save_nai_png(lib_a / "ph_donor_scene3.png", scene3, "placeholder test prompt", seed=3003, steps=4)

        # libB: resized/JPEG-recompressed stripped copies of scene1 & scene3 + distinct scene2
        scene1.resize((320, 320), Image.Resampling.LANCZOS).save(lib_b / "copy_scene1_small.jpg", format="JPEG", quality=88)
        scene3.resize((320, 320), Image.Resampling.LANCZOS).save(lib_b / "copy_scene3_small.jpg", format="JPEG", quality=88)
        scene2.save(lib_b / "distinct_scene2.png", format="PNG")

        env = {"KOKOMI_TEST_SIM_DELAY_MS": "150", "KOKOMI_TEST_PRM_DELAY_MS": "150"}
        with backend(binary, home, data, env=env) as (_, url, runtime):
            items_a = _scan(url, lib_a)
            assert "orig_scene1.png" in items_a and "ph_donor_scene3.png" in items_a, items_a.keys()
            items_b = _scan(url, lib_b)
            assert "copy_scene1_small.jpg" in items_b, items_b.keys()

            # Wait for SimHash + SameImage background indexing to finish
            st = _wait_same_ready(url, min_same_ver=1, min_sim_all=5, seconds=25)
            assert st.get("same_version", 0) >= 1, st
            assert (runtime / "image_same.tsv").exists(), "image_same.tsv must be stored in DataDir"
            assert not (binary.parent / "image_same.tsv").exists(), "image_same.tsv must NOT be written next to binary"

            # Verify grouping & twin borrowing on libB
            q = request(url, "/api/query", {"source": "all", "page_size": 50})
            by_name = {it["name"]: it for it in q["items"]}
            c1 = by_name["copy_scene1_small.jpg"]
            c2 = by_name["distinct_scene2.png"]
            assert c1.get("same_n") == 2, c1
            assert c1.get("same_gid"), c1
            assert c1.get("twin") and c1["twin"]["name"] == "orig_scene1.png", c1
            assert c1["twin"]["source"] == "novelai", c1["twin"]
            assert c1["twin"].get("lib") == lib_a.name, c1["twin"]
            assert c2.get("same_n") is None and c2.get("twin") is None, c2

            # Verify live Placeholder exclusion of candidate twin:
            # Enable a placeholder rule matching prompt "placeholder test prompt"
            ph_resp = request(url, "/api/ph_rules", {
                "filter_on": True,
                "rules": [{
                    "id": "r-test-ph",
                    "name": "测试占位图",
                    "enabled": True,
                    "conditions": [{"field": "positive", "op": "contains_any", "value": "placeholder test prompt"}],
                }],
            })
            assert ph_resp.get("ok"), ph_resp
            # Immediately query libB: copy_scene3_small.jpg must NOT borrow ph_donor_scene3.png!
            q_after_ph = request(url, "/api/query", {"source": "all", "page_size": 50})
            by_name_ph = {it["name"]: it for it in q_after_ph["items"]}
            assert by_name_ph["copy_scene3_small.jpg"].get("twin") is None, by_name_ph["copy_scene3_small.jpg"]
            assert by_name_ph["copy_scene1_small.jpg"].get("twin") is not None, by_name_ph["copy_scene1_small.jpg"]

            # Verify live Temporary Trash exclusion of candidate twin:
            # Switch to libA, soft-delete orig_scene1.png into Trash, switch back to libB
            items_a2 = _scan(url, lib_a)
            orig_id = items_a2["orig_scene1.png"]["id"]
            run_id = request(url, "/api/scan_status")["run_id"]
            del_res = request(url, "/api/delete_images", {"ids": [orig_id], "run_id": run_id})
            assert del_res.get("ok"), del_res

            _scan(url, lib_b)
            # Immediately after trashing orig_scene1.png, copy_scene1_small.jpg must NOT borrow it
            q_trashed = request(url, "/api/query", {"source": "all", "page_size": 50})
            by_name_tr = {it["name"]: it for it in q_trashed["items"]}
            assert by_name_tr["copy_scene1_small.jpg"].get("twin") is None, by_name_tr["copy_scene1_small.jpg"]
            q_twin_empty = request(url, "/api/query", {"source": "twin", "page_size": 50})
            assert q_twin_empty["total"] == 0, q_twin_empty

            # Restore orig_scene1.png from Trash -> twin borrowing resumes!
            trash_q = request(url, "/api/query", {"source": "trash", "page_size": 50})
            assert len(trash_q["items"]) == 1, trash_q
            rest_res = request(url, "/api/trash/restore", {"ids": [trash_q["items"][0]["id"]], "run_id": run_id})
            assert rest_res.get("ok"), rest_res

            # Wait for SameView refresh after restore
            wait_for(
                lambda: (
                    (r := request(url, "/api/query", {"source": "twin", "page_size": 50}))
                    and r["total"] == 1
                    and r["items"][0]["name"] == "copy_scene1_small.jpg"
                ) or None,
                seconds=10,
            )
            _assert_zero_errors(runtime / "运行日志.log")

        # Verify UTF-8 BOM-prefixed image_same.tsv is tolerated cleanly across restart
        same_tsv = data / "image_same.tsv"
        raw_tsv = same_tsv.read_bytes()
        assert not raw_tsv.startswith(b"\xef\xbb\xbf")
        same_tsv.write_bytes(b"\xef\xbb\xbf" + raw_tsv)
        with backend(binary, home, data, env=env) as (_, url, runtime):
            _scan(url, lib_b)
            _wait_same_ready(url, min_same_ver=1, seconds=20)
            q_bom = request(url, "/api/query", {"source": "twin", "page_size": 50})
            assert q_bom["total"] == 1 and q_bom["items"][0]["name"] == "copy_scene1_small.jpg", q_bom
            _assert_zero_errors(runtime / "运行日志.log")
    print("PASS Slice 1: Same Image grouping, DataDir persistence, BOM-tolerant TSV, immutable SameView, Trash & Placeholder twin revalidation")


def _embed_stealth(image, params_dict, alpha=True):
    im = image.convert("RGBA" if alpha else "RGB")
    px = im.load()
    payload = gzip.compress(json.dumps(params_dict, ensure_ascii=False).encode("utf-8"), mtime=0)
    header = b"stealth_pngcomp" if alpha else b"stealth_rgbcomp"
    msg = header + struct.pack(">I", 8 * len(payload)) + payload
    channels = (3,) if alpha else (0, 1, 2)
    bit_idx = 0
    for byte in msg:
        for shift in range(7, -1, -1):
            bit = (byte >> shift) & 1
            pixel_idx, ch_idx = divmod(bit_idx, len(channels))
            x, y = divmod(pixel_idx, im.height)
            val = list(px[x, y])
            ch = channels[ch_idx]
            val[ch] = (val[ch] & 0xFE) | bit
            px[x, y] = tuple(val)
            bit_idx += 1
    return im


def _drop_bytes(url, raw_bytes, name="dropped.png"):
    req = Request(
        url + "/api/inspect_drop?name=" + quote(name),
        raw_bytes,
        {"Origin": url, "Content-Type": "application/octet-stream"},
    )
    with urlopen(req, timeout=10) as res:
        payload = json.load(res)
    assert payload.get("ok"), payload
    record_api_access("/api/inspect_drop")
    return payload["item"]


def _fetch_bytes(url, path):
    req = Request(url + path, headers={"Origin": url})
    with urlopen(req, timeout=10) as res:
        return res.status, dict(res.headers), res.read()


def _ensure_desktop_bridge(binary):
    bridge = binary.parent / "Kokomi.DesktopBridge"
    if bridge.exists():
        return bridge
    repo_root = Path(__file__).resolve().parent.parent
    swift_src = repo_root / "platform" / "macos" / "DesktopBridge.swift"
    subprocess.run(["swiftc", "-O", "-parse-as-library", str(swift_src), "-o", str(bridge)], timeout=60, check=True)
    return bridge


def _wait_tomato_meta(url, name, expected_source="novelai", seconds=20):
    def done():
        q = request(url, "/api/query", {"source": "all", "page_size": 200})
        for it in q["items"]:
            if it["name"] == name and it.get("tomato") and it.get("source") == expected_source:
                return it
        return None
    return wait_for(done, seconds=seconds)


def _wait_tomato_flag(url, name, seconds=20):
    def done():
        q = request(url, "/api/query", {"source": "all", "page_size": 200})
        for it in q["items"]:
            if it["name"] == name and it.get("tomato"):
                return it
        return None
    return wait_for(done, seconds=seconds)


def _wait_prm_ready(url, seconds=15):
    def done():
        st = request(url, "/api/scan_status")
        if st.get("ph_params_running"):
            return None
        if st.get("ph_params_total", 0) > 0 and st.get("ph_params_done", 0) >= st.get("ph_params_total", 0):
            return st
        if st.get("gen_version", 0) > 0:
            return st
        return None
    return wait_for(done, seconds=seconds)


def _images_match_rgb(img_bytes, expected_img):
    got = Image.open(BytesIO(img_bytes)).convert("RGB")
    exp = expected_img.convert("RGB")
    if got.size != exp.size:
        return False
    return got.tobytes() == exp.tobytes()


# ---------------------------------------------------------------------------
# Slice 2: Three-Layer Metadata Precedence (Layer 1 Raw > Layer 2 Tomato > Layer 3 Twin)
# ---------------------------------------------------------------------------
def test_slice2_three_layer_metadata_precedence(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-v2-same-s2-") as tmp:
        home = Path(tmp).resolve()
        data = home / "state"
        lib_a = home / "lib_a_donors"
        lib_b = home / "lib_b_targets"
        lib_a.mkdir()
        lib_b.mkdir()

        # Scene 10: Layer 1 raw NovelAI img2img PNG in libA + stripped JPEG copy in libB (Layer 3)
        scene10 = _rich_scene(10, 512, 512)
        _save_nai_png(
            lib_a / "raw_nai_i2i.png",
            scene10,
            "emerald forest, golden sunbeam, ancient ruins",
            seed=10101,
            extra_comment={"request_type": "Img2ImgRequest", "strength": 0.6},
        )
        scene10.resize((320, 320), Image.Resampling.LANCZOS).save(
            lib_b / "stripped_copy.jpg", format="JPEG", quality=88
        )

        # Scene 11: Layer 2 Tomato with recovered NAI Stealth meta in libB
        #           PLUS visually identical scrambled donor with A1111 tEXt chunk in libA!
        #           Layer 2 MUST win over Layer 3 donor!
        scene11 = _rich_scene(11, 512, 512)
        nai_stealth = _embed_stealth(scene11, {
            "Software": "NovelAI",
            "Source": "NovelAI Diffusion V5",
            "Description": "tomato cherry blossom moon, serene pond",
            "Comment": json.dumps({
                "prompt": "tomato cherry blossom moon, serene pond",
                "uc": "fog, ugly",
                "steps": 28,
                "scale": 5.5,
                "seed": 11111,
            }),
        }, alpha=True)
        scrambled11 = scramble_square(nai_stealth)
        scrambled11.save(lib_b / "tomato_nai.png", format="PNG", compress_level=0)
        assert (lib_b / "tomato_nai.png").stat().st_size >= 30 * 1024

        # Donor with exact same scrambled pixels AND same seed on disk, carrying A1111 tEXt metadata (Layer 1 other_ai)
        _save_a1111_png(
            lib_a / "scrambled_donor_a1111.png",
            scrambled11.convert("RGB"),
            "donor prompt must never win over tomato",
            model="donorModelWrong_v1",
            seed=11111,
        )

        env = {"KOKOMI_TEST_SIM_DELAY_MS": "150", "KOKOMI_TEST_PRM_DELAY_MS": "150"}
        with backend(binary, home, data, env=env) as (_, url, runtime):
            _scan(url, lib_a)
            _scan(url, lib_b)

            # Wait for Tomato Layer 2 metadata recovery, PrmIndex, and SameImage grouping
            tom_item = _wait_tomato_meta(url, "tomato_nai.png", expected_source="novelai", seconds=25)
            assert tom_item["model"] == "NovelAI Diffusion V5", tom_item
            _wait_prm_ready(url, seconds=15)
            _wait_same_ready(url, min_same_ver=1, min_sim_all=4, seconds=25)

            # Wait until SameView reflects both SameGroups (same_n == 2 for both targets)
            def both_grouped():
                q = request(url, "/api/query", {"source": "all", "page_size": 50})
                m = {it["name"]: it for it in q["items"]}
                if m["stripped_copy.jpg"].get("same_n") == 2 and m["tomato_nai.png"].get("same_n") == 2:
                    return m
                return None
            by_name = wait_for(both_grouped, seconds=15)

            # Layer 2 check: tomato_nai.png is novelai/meta/tomato, NOT none/twin/other_ai!
            t_it = by_name["tomato_nai.png"]
            assert t_it["source"] == "novelai", t_it
            assert t_it.get("tomato") is True, t_it
            assert t_it.get("twin") is None, f"Layer 2 Tomato must NOT borrow Layer 3 twin: {t_it}"
            assert t_it["same_n"] == 2, t_it

            # Layer 3 check: stripped_copy.jpg borrows raw_nai_i2i.png
            s_it = by_name["stripped_copy.jpg"]
            assert s_it["source"] == "none", s_it
            assert s_it.get("twin") and s_it["twin"]["name"] == "raw_nai_i2i.png", s_it
            assert s_it["twin"]["source"] == "novelai", s_it
            assert "i" in (s_it.get("gen") or ""), f"Expected nai img2img gen flag from twin: {s_it}"

            def names_for(payload):
                return {it["name"] for it in request(url, "/api/query", {"page_size": 50, **payload})["items"]}

            # Filter precedence assertions
            assert names_for({"source": "none"}) == {"stripped_copy.jpg"}
            assert names_for({"source": "twin"}) == {"stripped_copy.jpg"}
            assert names_for({"source": "tomato"}) == {"tomato_nai.png"}
            assert names_for({"source": "meta"}) == {"tomato_nai.png", "stripped_copy.jpg"}
            assert names_for({"source": "novelai"}) == {"tomato_nai.png", "stripped_copy.jpg"}
            assert names_for({"source": "other_ai"}) == set(), "Layer 2 Tomato must not match Layer 3 A1111 donor!"
            assert names_for({"source": "nai_i"}) == {"stripped_copy.jpg"}
            assert names_for({"source": "all", "prompt": "emerald forest"}) == {"stripped_copy.jpg"}
            assert names_for({"source": "all", "prompt": "tomato cherry blossom"}) == {"tomato_nai.png"}
            assert names_for({"source": "all", "prompt": "donor prompt must never"}) == set()
            assert names_for({"source": "all", "model": "NovelAI Diffusion V4.5 C02D4F98"}) == {"stripped_copy.jpg"}
            assert names_for({"source": "all", "model": "NovelAI Diffusion V5"}) == {"tomato_nai.png"}

            # Facets & stats check
            facets_twin = request(url, "/api/facets?source=twin")
            assert any(m["model"] == "NovelAI Diffusion V4.5 C02D4F98" and m["count"] == 1 for m in facets_twin["models"]), facets_twin
            st = request(url, "/api/scan_status")
            assert st["stats"]["borrowed"] == 1 and st["stats"]["twin"] == 1, st["stats"]
            assert st["stats"]["meta"] == 2 and st["stats"]["novelai"] == 2, st["stats"]
            assert st["stats"]["none"] == 1 and st["stats"]["tomato"] == 1, st["stats"]

            # /api/prompt_detail check
            det_tom = request(url, f"/api/prompt_detail?id={t_it['id']}")
            assert "tomato cherry blossom moon" in det_tom.get("raw", ""), det_tom
            assert det_tom.get("borrowed") is None, det_tom

            det_strip = request(url, f"/api/prompt_detail?id={s_it['id']}")
            assert "emerald forest" in det_strip.get("raw", ""), det_strip
            assert det_strip.get("borrowed") and det_strip["borrowed"]["name"] == "raw_nai_i2i.png", det_strip

            _assert_zero_errors(runtime / "运行日志.log")
    print("PASS Slice 2: Three-layer metadata precedence (Layer 1 > Layer 2 Tomato > Layer 3 Twin)")


# ---------------------------------------------------------------------------
# Slice 3: Single Unified Output Resolver (Copy Image, Native Drag par=1, Download)
# ---------------------------------------------------------------------------
def test_slice3_unified_output_resolver(binary):
    # Static guard: verify native macOS GridFileDrag.swift requests &par=1 on /api/img
    repo_root = Path(__file__).resolve().parent.parent
    drag_swift = (repo_root / "platform" / "macos" / "GridFileDrag.swift").read_text(encoding="utf-8")
    assert '/api/img?id=\\(request.id)&dl=1&par=1' in drag_swift, "GridFileDrag.swift must pass &par=1"

    _ensure_desktop_bridge(binary)

    with tempfile.TemporaryDirectory(prefix="kokomi-v2-same-s3-") as tmp:
        home = Path(tmp).resolve()
        data = home / "state"
        lib_a = home / "lib_a_donors"
        lib_b = home / "lib_b_exports"
        lib_a.mkdir()
        lib_b.mkdir()

        # Compile isolated NSPasteboard reader
        readback = home / "read-pasteboard"
        swift_reader = Path(__file__).with_name("PasteboardRead.swift")
        subprocess.run(["swiftc", "-O", str(swift_reader), "-o", str(readback)], timeout=60, check=True)
        board = "com.kokomi.verify.t4." + uuid.uuid4().hex

        # Case 1: Stripped copy (libB) with Layer 1 NAI PNG donor (libA)
        scene20 = _rich_scene(20, 512, 512)
        donor20_path = lib_a / "donor20_nai.png"
        _save_nai_png(donor20_path, scene20, "azure crystal tower, twilight sky", seed=20202)
        copy20_path = lib_b / "copy20_stripped.jpg"
        scene20.resize((320, 320), Image.Resampling.LANCZOS).save(copy20_path, format="JPEG", quality=88)
        # Ensure copy20 and donor20 have distinct mtimes to verify expected_mtime check order!
        os.utime(donor20_path, (1700000100, 1700000100))
        os.utime(copy20_path, (1700000500, 1700000500))

        # Case 2 & 3: Layer 2 Tomato NAI Stealth PNG (libA) + stripped JPEG copy of scrambled image (libB)
        #   - Exporting Case 2 directly -> restored PNG with re-parsed NAI meta
        #   - Exporting Case 3 (stripped copy whose twin IS Layer 2 Tomato) -> swaps to Tomato, restores, preserves meta!
        scene21 = _rich_scene(21, 512, 512)
        nai_stealth21 = _embed_stealth(scene21, {
            "Software": "NovelAI",
            "Source": "NovelAI Diffusion V5",
            "Description": "starlight observatory, floating clockwork",
            "Comment": json.dumps({
                "prompt": "starlight observatory, floating clockwork",
                "uc": "blurry",
                "steps": 28,
                "scale": 5.5,
                "seed": 21212,
            }),
        }, alpha=True)
        scrambled21 = scramble_square(nai_stealth21)
        scrambled21.save(lib_a / "tomato21_nai.png", format="PNG", compress_level=0)
        # Lossy JPEG copy of scrambled21 -> strips Stealth alpha (source="none"), still matches SameCompare with tomato21_nai.png!
        scrambled21.convert("RGB").save(
            lib_b / "copy21_of_tomato.jpg", format="JPEG", quality=85
        )

        # Case 4: Guard IsTomatoRecord(rec) && !IsTomatoRecord(t)
        #   - tomato22_nometa.png in libB: scrambled Tomato PNG WITHOUT any AI metadata (Layer 1 & 2 = none, tomato=True)
        #   - donor22_scrambled_not_tomato.png in libA: exact same scrambled pixels WITH A1111 tEXt chunk (source=other_ai, tomato=False)
        #   - Export MUST keep rec so Tomato restoration emits UNSCRAMBLED scene22 instead of scrambled donor!
        scene22 = _rich_scene(22, 512, 512)
        scrambled22 = scramble_square(scene22)
        scrambled22.save(lib_b / "tomato22_nometa.png", format="PNG", compress_level=0)
        _save_a1111_png(
            lib_a / "donor22_scrambled_not_tomato.png",
            scrambled22,
            "scrambled donor guard test prompt",
            model="guardModel",
            seed=22222,
        )

        env = {
            "KOKOMI_TEST_SIM_DELAY_MS": "150",
            "KOKOMI_TEST_PRM_DELAY_MS": "150",
            "KOKOMI_PASTEBOARD_NAME": board,
            "KOKOMI_DESKTOP_BACKGROUND": "1",
        }
        with backend(binary, home, data, env=env) as (_, url, runtime):
            items_a = _scan(url, lib_a)
            tom21_a = _wait_tomato_meta(url, "tomato21_nai.png", expected_source="novelai", seconds=25)
            assert tom21_a["source"] == "novelai", tom21_a
            # Ensure donor22 is explicitly NOT marked as Tomato so Case 4 tests IsTomatoRecord(rec) && !IsTomatoRecord(t)
            assert request(url, "/api/tomato_mark", {"id": items_a["donor22_scrambled_not_tomato.png"]["id"], "tomato": False})["ok"]

            items_b = _scan(url, lib_b)
            _wait_tomato_flag(url, "tomato22_nometa.png", seconds=25)
            # Ensure copy21_of_tomato.jpg is NOT marked as Tomato so Case 3 deterministically tests !IsTomatoRecord(rec) && IsTomatoRecord(t)
            assert request(url, "/api/tomato_mark", {"id": items_b["copy21_of_tomato.jpg"]["id"], "tomato": False})["ok"]
            _wait_same_ready(url, min_same_ver=1, min_sim_all=6, seconds=25)

            def all_twins_ready():
                q = request(url, "/api/query", {"source": "all", "page_size": 50})
                m = {it["name"]: it for it in q["items"]}
                if (m["copy20_stripped.jpg"].get("twin")
                        and m["copy21_of_tomato.jpg"].get("twin")
                        and m["tomato22_nometa.png"].get("twin")):
                    return m
                return None
            by_b = wait_for(all_twins_ready, seconds=15)

            def copy_and_read_pasteboard(rec_id, tag):
                resp = request(url, "/api/copy_image", {"id": rec_id})
                assert resp.get("ok") and resp.get("with_bitmap"), resp
                out_png = home / f"pb_{tag}.png"
                info = json.loads(subprocess.check_output([str(readback), board, str(out_png)], timeout=10))
                assert {"public.file-url", "public.png"} <= set(info["types"].split(",")), info
                return Path(info["path"]), out_png.read_bytes()

            # --- Case 1: Stripped copy -> Donor PNG via Copy, Drag (par=1 + expected_mtime), Download ---
            c20 = by_b["copy20_stripped.jpg"]
            c20_mtime = c20["file_mtime"]
            d20_mtime = items_a["donor20_nai.png"]["file_mtime"]
            assert c20_mtime != d20_mtime

            # 1a) Copy Image
            pb_file1, pb_png1 = copy_and_read_pasteboard(c20["id"], "c20")
            assert pb_file1.resolve() == donor20_path.resolve(), pb_file1
            parsed_pb1 = _drop_bytes(url, pb_png1, "pb_c20.png")
            assert parsed_pb1["source"] == "novelai" and "azure crystal tower" in parsed_pb1["prompt"], parsed_pb1

            # 1b) Native Drag (/api/img?dl=1&par=1&expected_mtime=<copy_mtime>)
            status, headers, drag_bytes1 = _fetch_bytes(
                url, f"/api/img?id={c20['id']}&dl=1&par=1&expected_mtime={c20_mtime}"
            )
            assert status == 200 and headers.get("Content-Type") == "image/png", headers
            parsed_drag1 = _drop_bytes(url, drag_bytes1, "drag_c20.png")
            assert parsed_drag1["source"] == "novelai" and "azure crystal tower" in parsed_drag1["prompt"], parsed_drag1

            # 1c) expected_mtime MUST be checked against copy20 BEFORE twin swap -> passing donor20's mtime must 409!
            try:
                _fetch_bytes(url, f"/api/img?id={c20['id']}&dl=1&par=1&expected_mtime={d20_mtime}")
                raise AssertionError("Expected 409 Conflict when expected_mtime mismatches original card")
            except HTTPError as exc:
                assert exc.code == 409, exc.code

            # 1d) Download metadata PNG + drag_info
            st_dl1, _, dl_bytes1 = _fetch_bytes(url, f"/api/export_meta_png?id={c20['id']}")
            assert st_dl1 == 200
            parsed_dl1 = _drop_bytes(url, dl_bytes1, "dl_c20.png")
            assert parsed_dl1["source"] == "novelai" and "azure crystal tower" in parsed_dl1["prompt"], parsed_dl1
            di1 = request(url, f"/api/drag_info?id={c20['id']}")
            assert di1.get("ok") and di1["mime"] == "image/png" and di1["name"].endswith(".png"), di1

            # --- Case 3: Stripped copy whose twin IS Layer 2 Tomato -> swaps to Tomato, restores + preserves NAI meta ---
            c21 = by_b["copy21_of_tomato.jpg"]
            pb_file3, pb_png3 = copy_and_read_pasteboard(c21["id"], "c21")
            assert _images_match_rgb(pb_png3, scene21), "Copied PNG from Tomato twin must be UNSCRAMBLED!"
            assert _images_match_rgb(pb_file3.read_bytes(), scene21), "Copied fileURL from Tomato twin must be UNSCRAMBLED!"
            parsed_pb3 = _drop_bytes(url, pb_png3, "pb_c21.png")
            assert parsed_pb3["source"] == "novelai" and "starlight observatory" in parsed_pb3["prompt"], parsed_pb3

            _, _, drag_bytes3 = _fetch_bytes(
                url, f"/api/img?id={c21['id']}&dl=1&par=1&expected_mtime={c21['file_mtime']}"
            )
            assert _images_match_rgb(drag_bytes3, scene21), "Dragged PNG from Tomato twin must be UNSCRAMBLED!"
            parsed_drag3 = _drop_bytes(url, drag_bytes3, "drag_c21.png")
            assert parsed_drag3["source"] == "novelai" and "starlight observatory" in parsed_drag3["prompt"], parsed_drag3

            _, _, dl_bytes3 = _fetch_bytes(url, f"/api/export_meta_png?id={c21['id']}")
            assert _images_match_rgb(dl_bytes3, scene21), "Exported meta PNG from Tomato twin must be UNSCRAMBLED!"
            parsed_dl3 = _drop_bytes(url, dl_bytes3, "dl_c21.png")
            assert parsed_dl3["source"] == "novelai" and "starlight observatory" in parsed_dl3["prompt"], parsed_dl3

            # --- Case 4: Guard IsTomatoRecord(rec) && !IsTomatoRecord(t) -> MUST keep rec and emit UNSCRAMBLED! ---
            t22 = by_b["tomato22_nometa.png"]
            assert t22.get("tomato") is True and t22.get("twin") and t22["twin"]["name"] == "donor22_scrambled_not_tomato.png", t22
            pb_file4, pb_png4 = copy_and_read_pasteboard(t22["id"], "t22")
            assert _images_match_rgb(pb_png4, scene22), "Copy of Tomato with non-Tomato twin MUST emit UNSCRAMBLED pixels!"
            assert _images_match_rgb(pb_file4.read_bytes(), scene22)

            _, _, drag_bytes4 = _fetch_bytes(
                url, f"/api/img?id={t22['id']}&dl=1&par=1&expected_mtime={t22['file_mtime']}"
            )
            assert _images_match_rgb(drag_bytes4, scene22), "Drag (par=1) of Tomato with non-Tomato twin MUST emit UNSCRAMBLED pixels!"

            # Download meta PNG combines restored pixels from rec with donor's A1111 metadata chunks!
            _, _, dl_bytes4 = _fetch_bytes(url, f"/api/export_meta_png?id={t22['id']}")
            assert _images_match_rgb(dl_bytes4, scene22), "Export meta PNG of Tomato with non-Tomato twin must emit UNSCRAMBLED pixels!"
            parsed_dl4 = _drop_bytes(url, dl_bytes4, "dl_t22.png")
            assert parsed_dl4["source"] == "other_ai" and "scrambled donor guard test prompt" in parsed_dl4["prompt"], parsed_dl4

            # --- Case 2: Direct export of Layer 2 Tomato (switch back to libA) ---
            items_a2 = _scan(url, lib_a)
            t21 = items_a2["tomato21_nai.png"]
            pb_file2, pb_png2 = copy_and_read_pasteboard(t21["id"], "t21")
            assert _images_match_rgb(pb_png2, scene21)
            parsed_pb2 = _drop_bytes(url, pb_png2, "pb_t21.png")
            assert parsed_pb2["source"] == "novelai" and "starlight observatory" in parsed_pb2["prompt"], parsed_pb2
            _, _, drag_bytes2 = _fetch_bytes(url, f"/api/img?id={t21['id']}&dl=1&par=1&expected_mtime={t21['file_mtime']}")
            assert _images_match_rgb(drag_bytes2, scene21)
            parsed_drag2 = _drop_bytes(url, drag_bytes2, "drag_t21.png")
            assert parsed_drag2["source"] == "novelai" and "starlight observatory" in parsed_drag2["prompt"], parsed_drag2

            _assert_zero_errors(runtime / "运行日志.log")
    print("PASS Slice 3: Unified output resolver verified across Copy Image, Native Drag (par=1 + expected_mtime), and Download")


# ---------------------------------------------------------------------------
# Slice 4: Image Stacking (StackRecords), open_stacks, jump_id, Starred Propagation,
#          same_image_to Cross-Library Expansion, & OnePerSame
# ---------------------------------------------------------------------------
def test_slice4_stacking_and_same_image_expansion(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-v2-same-s4-") as tmp:
        home = Path(tmp).resolve()
        data = home / "state"
        lib_main = home / "lib_main"
        lib_extra = home / "lib_extra"
        export_dir = home / "export_one"
        lib_main.mkdir()
        lib_extra.mkdir()

        scene_a = _rich_scene(30, 512, 512)
        scene_b = _rich_scene(31, 512, 512)

        # 3 copies of scene_a in lib_main with distinct timestamps (oldest has AI meta, middle starred, newest stripped)
        p_old = lib_main / "a_oldest_meta.png"
        p_mid = lib_main / "a_middle_starred.jpg"
        p_new = lib_main / "a_newest_top.jpg"
        p_b = lib_main / "b_solo.png"
        p_ext = lib_extra / "a_foreign_copy.jpg"

        _save_nai_png(p_old, scene_a, "crimson dragon over snowy mountain", seed=30301)
        scene_a.resize((384, 384), Image.Resampling.LANCZOS).save(p_mid, format="JPEG", quality=90)
        scene_a.resize((320, 320), Image.Resampling.LANCZOS).save(p_new, format="JPEG", quality=88)
        _save_nai_png(p_b, scene_b, "peaceful harbor at dawn", seed=31301)
        scene_a.resize((300, 300), Image.Resampling.LANCZOS).save(p_ext, format="JPEG", quality=88)

        os.utime(p_old, (1700001000, 1700001000))
        os.utime(p_mid, (1700002000, 1700002000))
        os.utime(p_new, (1700003000, 1700003000))
        os.utime(p_b, (1700002500, 1700002500))
        os.utime(p_ext, (1700001500, 1700001500))

        env = {"KOKOMI_TEST_SIM_DELAY_MS": "150", "KOKOMI_TEST_PRM_DELAY_MS": "150"}
        with backend(binary, home, data, env=env) as (_, url, runtime):
            _scan(url, lib_extra)
            items = _scan(url, lib_main)
            _wait_same_ready(url, min_same_ver=1, min_sim_all=5, seconds=25)

            # Star ONLY the hidden middle copy
            mid_id = items["a_middle_starred.jpg"]["id"]
            old_id = items["a_oldest_meta.png"]["id"]
            new_id = items["a_newest_top.jpg"]["id"]
            assert request(url, "/api/star", {"ids": [mid_id], "starred": True})["ok"]

            # Wait for all 4 copies of scene_a to group together
            wait_for(
                lambda: (
                    (q := request(url, "/api/query", {"source": "all", "page_size": 50}))
                    and next((x for x in q["items"] if x["id"] == new_id), {}).get("same_n") == 4
                ) or None,
                seconds=15,
            )

            # Unstacked query
            q_flat = request(url, "/api/query", {"source": "all", "stack": False, "page_size": 50})
            assert q_flat["total"] == 4 and q_flat["files"] == 4, q_flat

            # Stacked query: collapses 3 scene_a copies into newest top card + 1 solo card = 2 cards
            q_stack = request(url, "/api/query", {"source": "all", "stack": True, "page_size": 50})
            assert q_stack["total"] == 2 and q_stack["files"] == 4, q_stack
            by_name = {it["name"]: it for it in q_stack["items"]}
            assert set(by_name.keys()) == {"a_newest_top.jpg", "b_solo.png"}, by_name.keys()
            top = by_name["a_newest_top.jpg"]
            stk = top.get("stack")
            assert stk and stk["n"] == 3 and stk["open"] is False and stk["index"] == 0, stk
            assert stk["starred"] == 1 and top["starred"] is True, f"Collapsed stack must propagate star: {top}"
            assert set(stk["ids"]) == {new_id, mid_id, old_id}, stk
            stack_key = stk["key"]

            # jump_id targeting hidden oldest copy must redirect to stack top (newest copy)
            q_jump = request(url, "/api/query", {"source": "all", "stack": True, "jump_id": old_id, "page_size": 50})
            assert q_jump.get("jump_id") == new_id, q_jump

            # open_stacks expands the stack in-place
            q_open = request(url, "/api/query", {"source": "all", "stack": True, "open_stacks": [stack_key], "page_size": 50})
            assert q_open["total"] == 4 and q_open["files"] == 4, q_open
            open_a = [it for it in q_open["items"] if it["name"].startswith("a_")]
            assert [it["name"] for it in open_a] == ["a_newest_top.jpg", "a_middle_starred.jpg", "a_oldest_meta.png"]
            assert [it["stack"]["index"] for it in open_a] == [0, 1, 2]
            assert all(it["stack"]["open"] is True for it in open_a)

            # same_image_to expands ALL copies across BOTH libraries!
            q_same = request(url, "/api/query", {"same_image_to": new_id, "page_size": 50})
            assert q_same["special"]["kind"] == "same" and q_same["special"]["ok"] is True, q_same["special"]
            assert q_same["total"] == 4, q_same
            same_by_name = {it["name"]: it for it in q_same["items"]}
            assert set(same_by_name.keys()) == {
                "a_newest_top.jpg", "a_middle_starred.jpg", "a_oldest_meta.png", "a_foreign_copy.jpg"
            }
            assert same_by_name["a_newest_top.jpg"].get("is_target") is True
            assert same_by_name["a_foreign_copy.jpg"].get("lib") == lib_extra.name, same_by_name["a_foreign_copy.jpg"]

            # dup filter shows all 3 duplicates in current library (and not b_solo)
            q_dup = request(url, "/api/query", {"source": "dup", "page_size": 50})
            assert {it["name"] for it in q_dup["items"]} == {
                "a_newest_top.jpg", "a_middle_starred.jpg", "a_oldest_meta.png"
            }

            # POST /api/count returns both count (4) and count_one (2)
            cnt = request(url, "/api/count", {"source": "all"})
            assert cnt["count"] == 4 and cnt["count_one"] == 2, cnt

            # POST /api/batch_export with same_one=True exports 2 files and selects AI-metadata copy for scene_a
            exp_res = request(url, "/api/batch_export", {
                "source": "all", "mode": "copy", "same_one": True,
                "target_dir": str(export_dir), "expected_count": 2,
            })
            assert exp_res.get("ok") and exp_res["ok_count"] == 2, exp_res
            exported_names = {p.name for p in export_dir.iterdir()}
            assert exported_names == {"a_oldest_meta.png", "b_solo.png"}, exported_names

            _assert_zero_errors(runtime / "运行日志.log")
    print("PASS Slice 4: Image stacking, open_stacks, jump_id, star propagation, same_image_to, & OnePerSame")


# ---------------------------------------------------------------------------
# Slice 5: Same Prompt (SQLite prompt_key, same_prompt_to with prm,
#          SameGroup duplicate exclusion, & 64-bit hash collision disambiguation)
# ---------------------------------------------------------------------------
def test_slice5_same_prompt_and_collision_safety(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-v2-same-s5-") as tmp:
        home = Path(tmp).resolve()
        data = home / "state"
        lib = home / "lib_prompts"
        lib.mkdir()

        scene1 = _rich_scene(40, 512, 512)
        scene2 = _rich_scene(41, 384, 384)
        scene3 = _rich_scene(42, 448, 448)

        _save_nai_png(lib / "sp_scene1_a.png", scene1, "crimson lantern, snowy rooftop, starry night", uc="blurry", seed=11111, steps=28)
        # Visually identical resized PNG copy of scene1 with SAME prompt -> joins SameGroup, MUST NOT inflate PromptN!
        _save_nai_png(
            lib / "sp_scene1_dup_meta.png",
            scene1.resize((320, 320), Image.Resampling.LANCZOS),
            "crimson lantern, snowy rooftop, starry night",
            uc="blurry",
            seed=11111,
            steps=28,
        )
        # Different scene2, same normalized positive prompt (extra spaces/caps, different uc/seed/steps/dims)
        _save_nai_png(lib / "sp_scene2_same_prompt.png", scene2, "  Crimson Lantern,   Snowy Rooftop, Starry Night ", uc="bad hands", seed=22222, steps=32)
        # Different scene3, completely different prompt (will be forced to share 64-bit prompt_key in phase 2!)
        _save_nai_png(lib / "sp_scene3_collider.png", scene3, "golden desert dunes, camel caravan, sunset", uc="fog", seed=33333, steps=20)

        env = {"KOKOMI_TEST_SIM_DELAY_MS": "150", "KOKOMI_TEST_PRM_DELAY_MS": "150"}
        with backend(binary, home, data, env=env) as (_, url, runtime):
            _scan(url, lib)
            _wait_prm_ready(url, seconds=15)
            _wait_same_ready(url, min_same_ver=1, min_sim_all=4, seconds=25)

            # Verify SQLite persistence of prompt_key & prompt_key_ver
            db_path = runtime / "tiefsee_filter_cache.sqlite"
            con = sqlite3.connect(str(db_path))
            try:
                rows = con.execute("""
                    SELECT f.path, fp.prompt_key, fp.prompt_key_ver, li.prompt_key
                    FROM file f
                    JOIN file_payload fp ON fp.file_id = f.file_id
                    JOIN library_image li ON li.rep_file_id = f.file_id
                """).fetchall()
            finally:
                con.close()
            by_fname = {Path(r[0]).name: (r[1], r[2], r[3]) for r in rows}
            assert len(by_fname) == 4, by_fname
            pk1, ver1, lpk1 = by_fname["sp_scene1_a.png"]
            pk2, ver2, lpk2 = by_fname["sp_scene2_same_prompt.png"]
            pk3, ver3, lpk3 = by_fname["sp_scene3_collider.png"]
            assert pk1 not in (0, 1) and ver1 == 1 and pk1 == lpk1, by_fname
            assert pk2 == pk1 and ver2 == 1 and pk2 == lpk2, by_fname
            assert pk3 not in (0, 1, pk1) and ver3 == 1 and pk3 == lpk3, by_fname

            # Wait until SameGroup + SamePrompt counts are live
            def prompts_ready():
                q = request(url, "/api/query", {"source": "all", "page_size": 50})
                m = {it["name"]: it for it in q["items"]}
                if m["sp_scene1_a.png"].get("same_n") == 2 and m["sp_scene1_a.png"].get("same_prompt_n") == 1:
                    return m
                return None
            by_name = wait_for(prompts_ready, seconds=15)

            # SameGroup duplicate MUST NOT inflate same_prompt_n! (2 distinct scenes -> same_prompt_n == 1)
            assert by_name["sp_scene1_a.png"]["same_prompt_n"] == 1, by_name["sp_scene1_a.png"]
            assert by_name["sp_scene2_same_prompt.png"]["same_prompt_n"] == 1, by_name["sp_scene2_same_prompt.png"]
            assert by_name["sp_scene3_collider.png"].get("same_prompt_n") is None, by_name["sp_scene3_collider.png"]

            # Query source="sprompt"
            q_sp_src = request(url, "/api/query", {"source": "sprompt", "page_size": 50})
            assert "sp_scene3_collider.png" not in {it["name"] for it in q_sp_src["items"]}
            assert {"sp_scene1_a.png", "sp_scene2_same_prompt.png"} <= {it["name"] for it in q_sp_src["items"]}

            # Query same_prompt_to=<sp_scene1_a.id>: excludes SameGroup dup & includes seed/steps/size!
            sp1_id = by_name["sp_scene1_a.png"]["id"]
            q_sp = request(url, "/api/query", {"same_prompt_to": sp1_id, "page_size": 50})
            assert q_sp["special"]["kind"] == "prompt" and q_sp["special"]["ok"] is True, q_sp["special"]
            assert q_sp["total"] == 2, f"SameGroup dup must be excluded from same_prompt_to: {q_sp['items']}"
            sp_map = {it["name"]: it for it in q_sp["items"]}
            assert set(sp_map.keys()) == {"sp_scene1_a.png", "sp_scene2_same_prompt.png"}, sp_map.keys()
            assert sp_map["sp_scene1_a.png"].get("is_target") is True
            prm1 = sp_map["sp_scene1_a.png"].get("prm")
            prm2 = sp_map["sp_scene2_same_prompt.png"].get("prm")
            assert prm1 and prm1.get("seed") == "11111" and prm1.get("steps") == 28 and prm1.get("size") == "512×512", prm1
            assert prm2 and prm2.get("seed") == "22222" and prm2.get("steps") == 32 and prm2.get("size") == "384×384", prm2

            # /api/prompt_detail exposes same_prompt count (1 other distinct scene using the same prompt)
            det1 = request(url, f"/api/prompt_detail?id={sp1_id}")
            assert det1.get("same_prompt") == 1, det1
            _assert_zero_errors(runtime / "运行日志.log")

        # Phase 2: Inject an artificial 64-bit prompt_key hash collision on sp_scene3_collider.png!
        con = sqlite3.connect(str(data / "tiefsee_filter_cache.sqlite"))
        try:
            con.execute(
                "UPDATE file_payload SET prompt_key = ? WHERE file_id = (SELECT file_id FROM file WHERE path = ?)",
                (pk1, str(lib / "sp_scene3_collider.png")),
            )
            con.execute(
                "UPDATE library_image SET prompt_key = ? WHERE rep_path = ?",
                (pk1, str(lib / "sp_scene3_collider.png")),
            )
            con.commit()
        finally:
            con.close()

        # Restart backend and verify exact normalized prompt text disambiguates the collision!
        with backend(binary, home, data, env=env) as (_, url, runtime):
            _scan(url, lib)
            _wait_same_ready(url, min_same_ver=1, seconds=20)
            q_col = request(url, "/api/query", {"source": "all", "page_size": 50})
            col_by_name = {it["name"]: it for it in q_col["items"]}
            assert col_by_name["sp_scene1_a.png"].get("same_prompt_n") == 1, col_by_name["sp_scene1_a.png"]
            assert col_by_name["sp_scene2_same_prompt.png"].get("same_prompt_n") == 1, col_by_name["sp_scene2_same_prompt.png"]
            assert col_by_name["sp_scene3_collider.png"].get("same_prompt_n") is None, (
                f"64-bit prompt_key collision must be disambiguated by exact normalized text: {col_by_name['sp_scene3_collider.png']}"
            )
            q_sp2 = request(url, "/api/query", {"same_prompt_to": col_by_name["sp_scene1_a.png"]["id"], "page_size": 50})
            assert {it["name"] for it in q_sp2["items"]} == {"sp_scene1_a.png", "sp_scene2_same_prompt.png"}, q_sp2["items"]
            _assert_zero_errors(runtime / "运行日志.log")
    print("PASS Slice 5: Same Prompt SQLite prompt_key, same_prompt_to prm, SameGroup dedup, & 64-bit collision disambiguation")


# ---------------------------------------------------------------------------
# Slice 6: Cross-Library StarScope across 3-Way Overlapping Libraries
#          (qq_all, qq_multi, qq_single, & local_folder)
# ---------------------------------------------------------------------------
def test_slice6_cross_library_star_scope_overlapping(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-v2-same-s6-") as tmp:
        home = Path(tmp).resolve()
        data = home / "state"

        # Synthetic 3-account NTQQ root + 1 local folder
        qq_root = home / "Tencent Files"
        accts = {}
        for uin in ("10001", "10002", "10003"):
            ori = qq_root / uin / "nt_qq" / "nt_data" / "Pic" / "2026-12" / "Ori"
            thumb = qq_root / uin / "nt_qq" / "nt_data" / "Pic" / "2026-12" / "Thumb"
            ori.mkdir(parents=True)
            thumb.mkdir(parents=True)
            accts[uin] = (qq_root / uin / "nt_qq" / "nt_data" / "Pic", ori, thumb)

        local_lib = home / "local_gallery"
        local_lib.mkdir()

        md5_a1 = "a" * 32
        md5_a1_unstar = "b" * 32
        md5_a2 = "c" * 32
        md5_a3 = "d" * 32

        # Account 10001: Ori + Thumb sharing md5_a1 (must dedupe to 1 logical starred item, Ori elected!) + 1 unstarred
        _save_nai_png(accts["10001"][1] / f"{md5_a1}.png", _rich_scene(50, 256, 256), "acct1 ori starred prompt", seed=5001)
        _rich_scene(50, 128, 128).save(accts["10001"][2] / f"{md5_a1}_720.jpg", format="JPEG", quality=85)
        _save_nai_png(accts["10001"][1] / f"{md5_a1_unstar}.png", _rich_scene(51, 256, 256), "acct1 unstarred prompt", seed=5002)

        # Account 10002: 1 starred image
        _save_nai_png(accts["10002"][1] / f"{md5_a2}.png", _rich_scene(52, 256, 256), "acct2 starred prompt", seed=5003)

        # Account 10003: 1 starred image
        _save_nai_png(accts["10003"][1] / f"{md5_a3}.png", _rich_scene(53, 256, 256), "acct3 starred prompt", seed=5004)

        # Local folder: 1 starred image
        _save_nai_png(local_lib / "local_star.png", _rich_scene(54, 256, 256), "local gallery starred prompt", seed=5005)

        env = {"KOKOMI_TEST_SIM_DELAY_MS": "150", "KOKOMI_TEST_PRM_DELAY_MS": "150"}
        with backend(binary, home, data, env=env) as (_, url, runtime):
            # Register & scan all 4 overlapping libraries: qq_all (3 accts), qq_multi (10001+10002), qq_single (10001), local_lib
            r_all = [str(accts[u][0]) for u in ("10001", "10002", "10003")]
            r_multi = [str(accts[u][0]) for u in ("10001", "10002")]
            r_single = str(accts["10001"][0])

            assert request(url, "/api/folder_favs/add", {
                "library_id": "lib-qq-all", "kind": "qq_all", "name": "全部QQ账号",
                "path": str(qq_root), "roots": r_all, "account_ids": ["10001", "10002", "10003"],
            })["ok"]
            assert request(url, "/api/folder_favs/add", {
                "library_id": "lib-qq-multi", "kind": "qq_multi", "name": "前两个QQ号",
                "path": str(qq_root), "roots": r_multi, "account_ids": ["10001", "10002"],
            })["ok"]
            assert request(url, "/api/folder_favs/add", {
                "library_id": "lib-qq-10001", "kind": "qq_single", "name": "QQ号10001",
                "path": r_single, "roots": [r_single], "account_ids": ["10001"],
            })["ok"]
            assert request(url, "/api/folder_favs/add", {
                "library_id": "lib-local", "kind": "folder", "name": "本地画册",
                "path": str(local_lib), "roots": [str(local_lib)],
            })["ok"]

            # Scan qq_all first -> indexes all 3 QQ accounts and stars 1 image per account
            items_qq = _scan(url, qq_root, kind="qq_all", library_id="lib-qq-all", roots=r_all, account_ids=["10001", "10002", "10003"])
            assert f"{md5_a1}.png" in items_qq and f"{md5_a2}.png" in items_qq and f"{md5_a3}.png" in items_qq, items_qq.keys()
            assert request(url, "/api/star", {
                "ids": [items_qq[f"{md5_a1}.png"]["id"], items_qq[f"{md5_a2}.png"]["id"], items_qq[f"{md5_a3}.png"]["id"]],
                "starred": True,
            })["ok"]

            # Switch active library to local_lib and star local_star.png
            items_loc = _scan(url, local_lib, kind="folder", library_id="lib-local", roots=[str(local_lib)])
            loc_id = items_loc["local_star.png"]["id"]
            assert request(url, "/api/star", {"ids": [loc_id], "starred": True})["ok"]

            # Verify GET /api/star_scopes across all 4 overlapping libraries!
            scopes = request(url, "/api/star_scopes")
            assert scopes.get("ok") is True, scopes
            assert scopes["all"] == 4, f"Overlapping libs must NOT double-count starred items: {scopes}"
            assert scopes["current"] == 1, scopes
            by_lib_id = {x["library_id"]: x for x in scopes["libs"]}
            assert by_lib_id["lib-qq-all"]["count"] == 3 and by_lib_id["lib-qq-all"]["current"] is False, by_lib_id
            assert by_lib_id["lib-qq-multi"]["count"] == 2 and by_lib_id["lib-qq-multi"]["current"] is False, by_lib_id
            assert by_lib_id["lib-qq-10001"]["count"] == 1 and by_lib_id["lib-qq-10001"]["current"] is False, by_lib_id
            assert by_lib_id["lib-local"]["count"] == 1 and by_lib_id["lib-local"]["current"] is True, by_lib_id

            # star_scope="current": only local_star.png, NO foreign lib label
            q_cur = request(url, "/api/query", {"starred_only": True, "star_scope": "current", "page_size": 50})
            assert q_cur["total"] == 1 and q_cur["items"][0]["name"] == "local_star.png"
            assert q_cur["items"][0].get("lib") is None, q_cur["items"][0]

            # star_scope="all": 4 items (local has no lib label; 3 QQ items carry foreign lib labels)
            q_all = request(url, "/api/query", {"starred_only": True, "star_scope": "all", "page_size": 50})
            assert q_all["total"] == 4, q_all
            all_by_name = {it["name"]: it for it in q_all["items"]}
            assert set(all_by_name.keys()) == {"local_star.png", f"{md5_a1}.png", f"{md5_a2}.png", f"{md5_a3}.png"}
            assert all_by_name["local_star.png"].get("lib") is None
            assert all_by_name[f"{md5_a1}.png"].get("lib"), all_by_name[f"{md5_a1}.png"]
            assert all_by_name[f"{md5_a2}.png"].get("lib"), all_by_name[f"{md5_a2}.png"]
            assert all_by_name[f"{md5_a3}.png"].get("lib"), all_by_name[f"{md5_a3}.png"]

            # star_scope="lib-qq-multi": exactly 2 items (10001 + 10002), both carrying lib="前两个QQ号"
            q_multi = request(url, "/api/query", {"starred_only": True, "star_scope": "lib-qq-multi", "page_size": 50})
            assert {it["name"] for it in q_multi["items"]} == {f"{md5_a1}.png", f"{md5_a2}.png"}, q_multi["items"]
            assert all(it.get("lib") == "前两个QQ号" for it in q_multi["items"]), q_multi["items"]

            # star_scope="lib-qq-10001": exactly 1 item (Ori elected over Thumb!)
            q_single = request(url, "/api/query", {"starred_only": True, "star_scope": "lib-qq-10001", "page_size": 50})
            assert len(q_single["items"]) == 1 and q_single["items"][0]["name"] == f"{md5_a1}.png", q_single["items"]
            assert q_single["items"][0]["origin_tag"] == "ori", q_single["items"][0]

            # Unstar a foreign item via POST /api/star using its foreign ID!
            a2_foreign_id = all_by_name[f"{md5_a2}.png"]["id"]
            unstar_res = request(url, "/api/star", {"ids": [a2_foreign_id], "starred": False})
            assert unstar_res.get("ok") is True and unstar_res.get("changed") == 1, unstar_res

            # Counts drop cleanly across overlapping libraries!
            scopes2 = request(url, "/api/star_scopes")
            assert scopes2["all"] == 3 and scopes2["current"] == 1, scopes2
            by_lib_id2 = {x["library_id"]: x for x in scopes2["libs"]}
            assert by_lib_id2["lib-qq-all"]["count"] == 2
            assert by_lib_id2["lib-qq-multi"]["count"] == 1
            assert by_lib_id2["lib-qq-10001"]["count"] == 1
            assert by_lib_id2["lib-local"]["count"] == 1

            # keep_ids keeps the just-unstarred foreign item visible until refresh, while omitting keep_ids hides it
            q_after = request(url, "/api/query", {"starred_only": True, "star_scope": "all", "page_size": 50})
            assert q_after["total"] == 3 and f"{md5_a2}.png" not in {it["name"] for it in q_after["items"]}
            q_keep = request(url, "/api/query", {"starred_only": True, "star_scope": "all", "keep_ids": [a2_foreign_id], "page_size": 50})
            assert q_keep["total"] == 4 and f"{md5_a2}.png" in {it["name"] for it in q_keep["items"]}

            _assert_zero_errors(runtime / "运行日志.log")
    print("PASS Slice 6: Cross-library StarScope across 3-way overlapping Libraries & foreign unstar")


if __name__ == "__main__":
    binary = Path(sys.argv[1]).resolve()
    test_slice1_same_image_grouping_and_revalidation(binary)
    test_slice2_three_layer_metadata_precedence(binary)
    test_slice3_unified_output_resolver(binary)
    test_slice4_stacking_and_same_image_expansion(binary)
    test_slice5_same_prompt_and_collision_safety(binary)
    test_slice6_cross_library_star_scope_overlapping(binary)
    print("ALL T4 (#27) SLICES PASSED!")
