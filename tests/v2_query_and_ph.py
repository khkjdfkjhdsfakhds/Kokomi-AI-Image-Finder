"""v2.0 T5 (#28) verification suite: v2.0 query engine, comma search, sound SQLite
superset pre-filtering, PlaceholderFilter v2.0 (PhDefaultsVer=2, rule-browse,
donor-keyed case-preserving exceptions, quick=1 & <200ms edits, slot reuse, PhHitMemo
invalidation), and golden-corpus differential oracle across all 19 source codes + ai."""
from io import BytesIO
import hashlib
import json
import os
from pathlib import Path
import sqlite3
import sys
import tempfile
import time
from urllib.parse import quote

from PIL import Image, ImageDraw
from PIL.PngImagePlugin import PngInfo

from host import backend, request, wait_for
from images import scramble_square
from volumes import volume


def _wait_idle(url, seconds=15):
    def finished():
        st = request(url, "/api/scan_status")
        assert not st.get("scan_error"), st
        if not st.get("scanning") and not st.get("reconciling"):
            return st
        return None
    return wait_for(finished, seconds=seconds)


def _wait_bg_ready(url, min_same_ver=0, min_sim_all=0, want_tomato_done=False, want_prm_done=False, want_anim_done=False, seconds=25):
    def ready():
        st = request(url, "/api/scan_status")
        assert not st.get("scan_error"), st
        if st.get("scanning") or st.get("reconciling"):
            return None
        if st.get("sim_running") or st.get("same_running"):
            return None
        if min_same_ver > 0 and st.get("same_version", 0) < min_same_ver:
            return None
        if min_sim_all > 0 and st.get("sim_all_done", 0) < min_sim_all:
            return None
        if want_tomato_done and (st.get("tomato_running") or st.get("tomato_done", 0) < st.get("tomato_total", 0)):
            return None
        if want_prm_done and (st.get("ph_params_running") or st.get("ph_params_done", 0) < st.get("ph_params_total", 0)):
            return None
        if want_anim_done and (st.get("anim_running") or st.get("anim_done", 0) < st.get("anim_total", 0)):
            return None
        return st
    return wait_for(ready, seconds=seconds)


def _scan(url, folder, **options):
    res = request(url, "/api/scan", {"folder": str(folder), **options})
    assert res.get("ok"), res
    _wait_idle(url)
    q = request(url, "/api/query", {"source": "all", "page_size": 500})
    return {it["name"]: it for it in q["items"]}


def _assert_zero_errors(log_path):
    if not log_path.exists():
        return
    txt = log_path.read_text(encoding="utf-8-sig")
    errs = [ln for ln in txt.splitlines() if "[ERROR]" in ln]
    assert not errs, "Unexpected [ERROR] lines in log:\n" + "\n".join(errs[:20])


def _rich_scene(seed, w=512, h=512):
    im = Image.new("RGB", (w, h))
    px = im.load()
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
    for k in range(6):
        hval = ((seed + 1) * 2654435761 + k * 40503) & 0xFFFFFFFF
        x0 = hval % (w - w // 4)
        y0 = (hval >> 8) % (h - h // 4)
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


def _nai_png_info(prompt, uc="lowres, blurry", seed=12345, steps=28, width=512, height=512,
                  source="NovelAI Diffusion V4.5 C02D4F98", software="NovelAI",
                  extra_comment=None, extra_chunks=None):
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
        "Software": software,
        "Source": source,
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
    if any(ord(c) > 127 for c in params):
        info.add_itxt("parameters", params)
    else:
        info.add_text("parameters", params)
    image.save(path, format="PNG", pnginfo=info)


def _save_animated_gif(path, seed=99, w=128, h=128):
    f1 = _rich_scene(seed, w, h).convert("P", palette=Image.Palette.ADAPTIVE)
    f2 = _rich_scene(seed + 1, w, h).convert("P", palette=Image.Palette.ADAPTIVE)
    f1.save(path, format="GIF", save_all=True, append_images=[f2], duration=120, loop=0)


def _embed_stealth(image, params_dict, alpha=True):
    import gzip
    import struct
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


def _query_names(url, spec):
    res = request(url, "/api/query", {"page": 1, "page_size": 500, **spec})
    return [it["name"] for it in res["items"]], res


# ---------------------------------------------------------------------------
# Slice 1: v2.0 Comma-Separated SearchTerms & Provably Sound SQLite Pre-Filter
# ---------------------------------------------------------------------------
def test_slice1_comma_search_and_sound_sqlite_prefilter(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-t5-s1-") as tmp:
        home = Path(tmp).resolve()
        data = home / "state"
        lib_a = home / "lib_donors"
        lib_b = home / "lib_main"
        lib_a.mkdir()
        lib_b.mkdir()

        s_twin = _rich_scene(10, 512, 512)
        s_tomato = _rich_scene(11, 512, 512)
        s_1 = _rich_scene(12, 256, 256)
        s_2 = _rich_scene(13, 256, 256)
        s_3 = _rich_scene(14, 256, 256)
        s_4 = _rich_scene(15, 256, 256)
        s_5 = _rich_scene(16, 256, 256)

        # Donor in lib_a
        _save_nai_png(lib_a / "twin_donor.png", s_twin, "emerald eyes, golden_crown, 1boy, moonlight", seed=1010)

        # Main library lib_b
        _save_nai_png(
            lib_b / "multi_space.png", s_1,
            "1girl, silver hair, blue_eyes, long_hair, 樱花, there\u2019s magic",
            uc="lowres, bad_hands", seed=2001,
        )
        _save_nai_png(
            lib_b / "multi_under.png", s_2,
            "girl, silver_hair, red eyes, there's magic, nsfw",
            uc="blurry, extra_fingers", seed=2002,
        )
        _save_nai_png(
            lib_b / "split_trap.png", s_3,
            "silver sword, black hair, 1girl",
            uc="nsfw, bad_anatomy", seed=2003,
        )
        _save_a1111_png(
            lib_b / "unicode_model.png", s_4,
            "forest_shrine, autumn leaves, Caf\u00e9_Latte",
            uc="watermark", model="\u00c9clairXL_v2", seed=2004,
        )
        _save_nai_png(
            lib_b / "trashed_comma.png", s_5,
            "crystal wings, night_sky",
            uc="blurry", seed=2005,
        )
        # Tomato-scrambled PNG with stealth metadata embedded inside unscrambled pixels
        tom_comment = json.dumps({
            "prompt": "crimson cape, starlight_sky, 魔法阵",
            "uc": "bad anatomy",
            "steps": 28, "scale": 5.0, "seed": 2006, "width": 512, "height": 512,
        }, ensure_ascii=False)
        tom_stealth = _embed_stealth(s_tomato, {
            "Software": "NovelAI",
            "Source": "NovelAI Diffusion V4.5 C02D4F98",
            "Description": "crimson cape, starlight_sky, 魔法阵",
            "Comment": tom_comment,
        }, alpha=True)
        scramble_square(tom_stealth).save(lib_b / "tomato_meta.png", format="PNG")

        # Stripped JPEG copy of twin_donor.png
        s_twin.resize((320, 320), Image.Resampling.LANCZOS).save(lib_b / "twin_copy.jpg", format="JPEG", quality=88)

        # Animated GIF (source="none", anim_kind="g") -> MUST survive source="ai" even when HasTwins is true!
        _save_animated_gif(lib_b / "anim_only.gif", seed=77)

        env = {
            "KOKOMI_TEST_SIM_DELAY_MS": "150",
            "KOKOMI_TEST_PRM_DELAY_MS": "150",
            "KOKOMI_TEST_TOMATO_DELAY_MS": "150",
        }
        with backend(binary, home, data, env=env) as (_, url, runtime):
            _scan(url, lib_a)
            items_b = _scan(url, lib_b)

            # Soft-delete trashed_comma.png so we can test v2.0 comma search in source="trash" too
            run_id = request(url, "/api/scan_status")["run_id"]
            del_res = request(url, "/api/delete_images", {"ids": [items_b["trashed_comma.png"]["id"]], "run_id": run_id})
            assert del_res.get("ok"), del_res

            # Wait for SameImage, Tomato metadata backfill, Anim, and PhParams
            _wait_bg_ready(url, min_same_ver=1, want_tomato_done=True, want_prm_done=True, want_anim_done=True, seconds=30)
            wait_for(
                lambda: (
                    (q := request(url, "/api/query", {"source": "tomato", "page_size": 50}))
                    and any(it["name"] == "tomato_meta.png" and it["source"] == "novelai" for it in q["items"])
                ) or None,
                seconds=15,
            )

            # 1) Space no longer splits terms; space == underscore
            names, _ = _query_names(url, {"source": "all", "prompt": "silver hair"})
            assert set(names) == {"multi_space.png", "multi_under.png"}, f"silver hair should NOT match split_trap: {names}"

            # 2) Comma splitting: English ',', Chinese '，', enumeration '、'
            names, _ = _query_names(url, {"source": "all", "prompt": "silver_hair, blue eyes"})
            assert names == ["multi_space.png"], names
            names, _ = _query_names(url, {"source": "all", "prompt": "silver hair，blue_eyes、樱花"})
            assert names == ["multi_space.png"], names

            # 3) Exact tag boundary quotes (ASCII "..." and Chinese “...”)
            names, _ = _query_names(url, {"source": "all", "prompt": '"girl"'})
            assert names == ["multi_under.png"], f'Exact "girl" must not match 1girl: {names}'
            names, _ = _query_names(url, {"source": "all", "prompt": "\u201cgirl\u201d"})
            assert names == ["multi_under.png"], names
            names, _ = _query_names(url, {"source": "all", "prompt": '"silver hair"'})
            assert set(names) == {"multi_space.png", "multi_under.png"}, names

            # 4) Negation: with comma AND space-before-minus without comma, plus negated exact quote
            names, _ = _query_names(url, {"source": "all", "prompt": "silver hair -nsfw"})
            assert names == ["multi_space.png"], names
            names, _ = _query_names(url, {"source": "all", "prompt": "silver hair, -nsfw"})
            assert names == ["multi_space.png"], names
            names, _ = _query_names(url, {"source": "all", "prompt": 'silver hair, -"girl"'})
            assert names == ["multi_space.png"], names

            # 5) Curly-quote / apostrophe equivalence in both directions
            names_straight, _ = _query_names(url, {"source": "all", "prompt": "there's magic"})
            names_curly, _ = _query_names(url, {"source": "all", "prompt": "there\u2019s magic"})
            assert set(names_straight) == {"multi_space.png", "multi_under.png"}, names_straight
            assert set(names_curly) == {"multi_space.png", "multi_under.png"}, names_curly

            # 6) Non-ASCII .NET Unicode case folding in BOTH prompt AND model name + exact model filter
            names, _ = _query_names(url, {"source": "all", "prompt": "\u00e9clairxl"})
            assert names == ["unicode_model.png"], f"Non-ASCII model search failed: {names}"
            names, _ = _query_names(url, {"source": "all", "prompt": "caf\u00e9 latte"})
            assert names == ["unicode_model.png"], f"Non-ASCII prompt space/underscore search failed: {names}"
            names, _ = _query_names(url, {"source": "all", "model": "\u00e9clairxl_v2"})
            assert names == ["unicode_model.png"], f"Non-ASCII exact model filter failed: {names}"

            # 7) Layer 2 Tomato recovered metadata via comma search & exact quote
            names, _ = _query_names(url, {"source": "all", "prompt": "crimson cape, starlight sky, 魔法阵"})
            assert names == ["tomato_meta.png"], names
            names, _ = _query_names(url, {"source": "all", "prompt": '"starlight sky"'})
            assert names == ["tomato_meta.png"], names

            # 8) Layer 3 Twin borrowed metadata via comma search & exact quote
            names, _ = _query_names(url, {"source": "all", "prompt": "emerald eyes, golden crown"})
            assert names == ["twin_copy.jpg"], names
            names, _ = _query_names(url, {"source": "all", "prompt": '"golden_crown"'})
            assert names == ["twin_copy.jpg"], names

            # 9) Negative prompt scope + negative-only search
            names, _ = _query_names(url, {"source": "all", "prompt": "bad hands", "prompt_scope": "neg"})
            assert names == ["multi_space.png"], names
            names, _ = _query_names(url, {"source": "all", "prompt": "-bad_hands", "prompt_scope": "neg"})
            assert "multi_space.png" not in names and "multi_under.png" in names, names

            # 10) Trash comma search
            names, _ = _query_names(url, {"source": "trash", "prompt": "crystal wings"})
            assert names == ["trashed_comma.png"], names
            names, _ = _query_names(url, {"source": "trash", "prompt": "crystal sky"})
            assert names == [], names

            # 11) Soundness check: source="ai" MUST retain anim_only.gif even when twins exist!
            names, _ = _query_names(url, {"source": "ai"})
            assert "anim_only.gif" in names and "twin_copy.jpg" in names and "tomato_meta.png" in names, names

            # 12) Facets for source="trash" and default source="all"
            f_all = request(url, "/api/facets")
            assert f_all["source"] == "all", f_all["source"]
            f_trash = request(url, "/api/facets?source=trash")
            assert f_trash["source"] == "trash" and len(f_trash["models"]) == 1, f_trash

            _assert_zero_errors(runtime / "运行日志.log")
    print("PASS Slice 1: v2.0 comma search, curly quotes, Unicode casing, Tomato/Twin/Trash soundness")


# ---------------------------------------------------------------------------
# Slice 2: PlaceholderFilter v2.0 — PhDefaultsVer=2, Saved/Unsaved ph_rule
#          Browse & Validation, Donor-Keyed Case-Preserving Exceptions & Undo,
#          and starred_only ph_filter Bypass
# ---------------------------------------------------------------------------
def test_slice2_placeholder_v2_defaults_rule_browse_exceptions_and_starred(binary):
    # 2a) PhDefaultsVer = 2 one-time auto-append on legacy ph_rules_ver = 1 custom config (with UTF-8 BOM)
    with tempfile.TemporaryDirectory(prefix="kokomi-t5-s2a-") as tmp:
        home = Path(tmp).resolve()
        data = home / "state"
        lib = home / "lib"
        data.mkdir()
        lib.mkdir()

        _save_nai_png(lib / "empty_nai.png", _rich_scene(21, 256, 256), "", uc="", seed=3101)
        _save_nai_png(lib / "normal_nai.png", _rich_scene(22, 256, 256), "emerald_adhoc, blue sky", uc="lowres", seed=3102)
        _save_a1111_png(lib / "cleaned.png", _rich_scene(23, 256, 256), "1girl, test", model="Cleaned", seed=3103)

        legacy_cfg = {
            "auto_check_update": False,
            "ph_filter": False,
            "ph_rules_ver": 1,
            "ph_rules": [
                {
                    "id": "r-custom-only",
                    "name": "CustomCleaned",
                    "enabled": True,
                    "conditions": [{"field": "model", "op": "eq_any", "value": "Cleaned"}],
                }
            ],
        }
        (data / "tiefsee_filter_config.json").write_bytes(
            b"\xef\xbb\xbf" + json.dumps(legacy_cfg, ensure_ascii=False).encode("utf-8")
        )

        env = {"KOKOMI_TEST_PRM_DELAY_MS": "100"}
        with backend(binary, home, data, env=env) as (_, url, runtime):
            _scan(url, lib)
            _wait_bg_ready(url, want_prm_done=True, seconds=20)
            ph = request(url, "/api/ph_rules")
            assert ph.get("ok"), ph
            rule_ids = [r["id"] for r in ph["rules"]]
            assert "r-custom-only" in rule_ids and "d-empty" in rule_ids, f"PhDefaultsVer=2 must auto-append d-empty once: {rule_ids}"
            d_empty = next(r for r in ph["rules"] if r["id"] == "d-empty")
            assert d_empty["count"] == 1, f"d-empty should match empty_nai.png: {d_empty}"

            # 2b) Saved rule ID, disabled saved rule, unsaved ad-hoc rule JSON, and invalid rule errors
            q_saved_id = request(url, "/api/query", {"ph_rule": "d-empty", "page": 1, "page_size": 50})
            assert q_saved_id["special"]["kind"] == "rule" and q_saved_id["special"]["ok"] is True, q_saved_id
            assert [it["name"] for it in q_saved_id["items"]] == ["empty_nai.png"], q_saved_id

            # Disable CustomCleaned, verify browsing by saved ID AND by object still finds cleaned.png
            disabled_rules = []
            for r in ph["rules"]:
                r2 = dict(r)
                if r2["id"] == "r-custom-only":
                    r2["enabled"] = False
                disabled_rules.append(r2)
            assert request(url, "/api/ph_rules", {"rules": disabled_rules})["ok"]
            q_disabled_id = request(url, "/api/query", {"ph_rule": "r-custom-only", "page": 1, "page_size": 50})
            assert q_disabled_id["special"]["ok"] is True and [it["name"] for it in q_disabled_id["items"]] == ["cleaned.png"], q_disabled_id

            # Unsaved ad-hoc rule JSON + /api/count parity
            adhoc_rule = {
                "name": "UnsavedAdHoc",
                "conditions": [{"field": "positive", "op": "contains_any", "value": "emerald_adhoc"}],
            }
            q_adhoc = request(url, "/api/query", {"ph_rule": adhoc_rule, "page": 1, "page_size": 50})
            assert q_adhoc["special"]["kind"] == "rule" and q_adhoc["special"]["ok"] is True, q_adhoc
            assert [it["name"] for it in q_adhoc["items"]] == ["normal_nai.png"], q_adhoc
            cnt_adhoc = request(url, "/api/count", {"ph_rule": adhoc_rule})
            assert cnt_adhoc["count"] == 1, cnt_adhoc

            # Invalid rule JSON & nonexistent rule ID -> structured validation error
            for bad_rule in (
                {"name": "BadNum", "conditions": [{"field": "steps", "op": "lt", "value": "not_a_number"}]},
                {"name": "NoConds", "conditions": []},
                "nonexistent-rule-id",
            ):
                q_bad = request(url, "/api/query", {"ph_rule": bad_rule, "page": 1, "page_size": 50})
                assert q_bad["total"] == 0 and q_bad["items"] == [], (bad_rule, q_bad)
                assert q_bad["special"]["kind"] == "rule" and q_bad["special"]["ok"] is False, (bad_rule, q_bad)
                assert q_bad["special"]["error"], (bad_rule, q_bad)

            # Delete d-empty explicitly, verify it stays deleted after restart (one-time append!)
            kept_only = [r for r in ph["rules"] if r["id"] != "d-empty"]
            assert request(url, "/api/ph_rules", {"rules": kept_only})["ok"]
            _assert_zero_errors(runtime / "运行日志.log")

        with backend(binary, home, data, env=env) as (_, url2, runtime2):
            _wait_idle(url2)
            ph2 = request(url2, "/api/ph_rules")
            rule_ids2 = [r["id"] for r in ph2["rules"]]
            assert "d-empty" not in rule_ids2 and "r-custom-only" in rule_ids2, f"d-empty must NOT re-append after user deleted it: {rule_ids2}"
            _assert_zero_errors(runtime2 / "运行日志.log")

    # 2c & 2d) Real Case-Sensitive APFS case-preserving exception keys + Twin-backed donor exception/undo + starred_only bypass
    with tempfile.TemporaryDirectory(prefix="kokomi-t5-s2c-") as tmp:
        scratch = Path(tmp).resolve()
        home = scratch / "home"
        data = home / "state"
        home.mkdir()
        data.mkdir()

        with volume(scratch, "Case-sensitive APFS", size="16m") as cs_root:
            cs_lib = cs_root / "cs_placeholders"
            donor_lib = cs_root / "DonorLib"
            copy_lib = cs_root / "CopyLib"
            cs_lib.mkdir()
            donor_lib.mkdir()
            copy_lib.mkdir()

            # Two case-distinct files in the EXACT same directory on Case-sensitive APFS!
            _save_a1111_png(cs_lib / "Alpha.png", _rich_scene(31, 256, 256), "1girl, upper case path", model="Cleaned", seed=4001)
            _save_a1111_png(cs_lib / "alpha.png", _rich_scene(32, 256, 256), "1girl, lower case path", model="Cleaned", seed=4002)
            _save_nai_png(cs_lib / "Normal.png", _rich_scene(33, 256, 256), "1girl, normal image", seed=4003)

            # Twin donor (placeholder) in DonorLib + stripped copy in CopyLib
            s_donor = _rich_scene(34, 512, 512)
            _save_a1111_png(donor_lib / "PhDonor.png", s_donor, "1girl, donor prompt", model="Cleaned", seed=4004)
            s_donor.resize((320, 320), Image.Resampling.LANCZOS).save(copy_lib / "TwinCard.jpg", format="JPEG", quality=88)

            env = {"KOKOMI_TEST_SIM_DELAY_MS": "150", "KOKOMI_TEST_PRM_DELAY_MS": "150"}
            with backend(binary, home, data, env=env) as (_, url, runtime):
                items_cs = _scan(url, cs_lib)
                assert {"Alpha.png", "alpha.png", "Normal.png"} == set(items_cs.keys()), items_cs.keys()
                _wait_bg_ready(url, want_prm_done=True, seconds=20)

                # Turn on ph_filter -> both Alpha.png and alpha.png hidden from source="all"
                assert request(url, "/api/ph_rules", {"filter_on": True})["ok"]
                names_all, _ = _query_names(url, {"source": "all"})
                assert names_all == ["Normal.png"], names_all
                names_filt, _ = _query_names(url, {"source": "filtered"})
                assert set(names_filt) == {"Alpha.png", "alpha.png"}, names_filt

                # Mark ONLY Alpha.png as exception -> alpha.png MUST remain filtered (case-preserving key!)
                upper_id = items_cs["Alpha.png"]["id"]
                lower_id = items_cs["alpha.png"]["id"]
                exc_add = request(url, "/api/ph_exception", {"id": upper_id, "add": True})
                assert exc_add.get("ok") and exc_add["ph"] == "" and exc_add["ph_exc"] == "Cleaned 占位", exc_add

                names_all2, _ = _query_names(url, {"source": "all"})
                assert set(names_all2) == {"Normal.png", "Alpha.png"}, f"Case-distinct alpha.png collided with Alpha.png: {names_all2}"
                names_filt2, _ = _query_names(url, {"source": "filtered"})
                assert names_filt2 == ["alpha.png"], names_filt2

                # Verify persisted key in config preserves exact case (NOT lowercased!)
                cfg_on_disk = json.loads((data / "tiefsee_filter_config.json").read_text(encoding="utf-8-sig"))
                expected_key = "p:" + str(cs_lib / "Alpha.png")
                assert expected_key in cfg_on_disk["ph_exceptions"], (expected_key, cfg_on_disk["ph_exceptions"])
                assert ("p:" + str(cs_lib / "alpha.png")) not in cfg_on_disk["ph_exceptions"], cfg_on_disk["ph_exceptions"]

                # 2d) Starred placeholder bypass: star alpha.png (which IS filtered while ph_filter=True)
                assert request(url, "/api/star", {"ids": [lower_id], "starred": True})["ok"]
                names_still_hidden, _ = _query_names(url, {"source": "all"})
                assert "alpha.png" not in names_still_hidden, names_still_hidden
                for scope in ("current", "all"):
                    names_starred, _ = _query_names(url, {"source": "all", "starred_only": True, "star_scope": scope})
                    assert "alpha.png" in names_starred, f"starred_only (scope={scope}) must bypass ph_filter: {names_starred}"

                # Undo Alpha.png exception
                exc_undo = request(url, "/api/ph_exception", {"id": upper_id, "add": False})
                assert exc_undo.get("ok") and exc_undo["ph"] == "Cleaned 占位" and exc_undo["ph_exc"] == "", exc_undo

                # Twin-backed card donor exception & undo:
                _scan(url, donor_lib)
                _scan(url, copy_lib)
                _wait_bg_ready(url, min_same_ver=1, want_prm_done=True, seconds=25)

                # Initially PhDonor.png is filtered -> TwinCard.jpg has NO twin
                q_no_twin = request(url, "/api/query", {"source": "all", "page_size": 50})["items"]
                twin_card = next(it for it in q_no_twin if it["name"] == "TwinCard.jpg")
                assert twin_card.get("twin") is None, twin_card

                # Mark PhDonor.png as exception -> becomes usable twin!
                _scan(url, donor_lib)
                donor_items_now = request(url, "/api/query", {"source": "filtered", "page_size": 50})["items"]
                donor_id = next(it["id"] for it in donor_items_now if it["name"] == "PhDonor.png")
                assert request(url, "/api/ph_exception", {"id": donor_id, "add": True})["ok"]

                _scan(url, copy_lib)
                wait_for(
                    lambda: (
                        (q := request(url, "/api/query", {"source": "all", "page_size": 50}))
                        and any(it["name"] == "TwinCard.jpg" and it.get("twin") and it["twin"]["name"] == "PhDonor.png" for it in q["items"])
                    ) or None,
                    seconds=15,
                )
                q_with_twin = request(url, "/api/query", {"source": "all", "page_size": 50})["items"]
                twin_card2 = next(it for it in q_with_twin if it["name"] == "TwinCard.jpg")
                assert twin_card2.get("ph_exc") == "Cleaned 占位", f"Twin-backed card should surface donor ph_exc: {twin_card2}"

                # Undo exception directly ON THE TWIN-BACKED CARD TwinCard.jpg -> must remove donor's key!
                undo_via_twin = request(url, "/api/ph_exception", {"id": twin_card2["id"], "add": False})
                assert undo_via_twin.get("ok") and undo_via_twin["ph"] == "Cleaned 占位" and undo_via_twin["ph_exc"] == "", undo_via_twin

                # Immediately TwinCard.jpg loses its twin and donor key is gone from config!
                cfg_after_undo = json.loads((data / "tiefsee_filter_config.json").read_text(encoding="utf-8-sig"))
                donor_key = "p:" + str(donor_lib / "PhDonor.png")
                assert donor_key not in cfg_after_undo["ph_exceptions"], (donor_key, cfg_after_undo["ph_exceptions"])
                q_after_undo = request(url, "/api/query", {"source": "all", "page_size": 50})["items"]
                twin_card3 = next(it for it in q_after_undo if it["name"] == "TwinCard.jpg")
                assert twin_card3.get("twin") is None, f"Twin must be revoked after undo on twin-backed card: {twin_card3}"

                _assert_zero_errors(runtime / "运行日志.log")
    print("PASS Slice 2: PhDefaultsVer=2, saved/unsaved ph_rule browse + validation, Case-sensitive APFS donor exceptions & undo, starred bypass")


# ---------------------------------------------------------------------------
# Slice 3: Non-Blocking /api/ph_rules?quick=1, POST /api/ph_switch, < 200ms
#          Fast Rule Edits (full_reproject_count==0, files_opened==0),
#          64-Slot Reuse, and Deterministic PhHitMemo Invalidation
# ---------------------------------------------------------------------------
def test_slice3_quick_counting_fast_edit_memo_invalidation_and_slot_reuse(binary):
    # 3a) Real >1500-image library exercising default quick=1 threshold, POST /api/ph_switch,
    #     < 200ms foreground rule edit, full_reproject_count==0, and files_opened==0
    with tempfile.TemporaryDirectory(prefix="kokomi-t5-s3a-") as tmp:
        home = Path(tmp).resolve()
        data = home / "state"
        lib = home / "lib_scale"
        lib.mkdir()

        # Generate 1,620 real tiny PNGs (> 1500 upstream quick threshold!) with cached NAI metadata
        tiny_img = Image.new("RGB", (16, 16), (40, 120, 200))
        base_buf = BytesIO()
        _save_nai_png(base_buf, tiny_img, "1girl, blue sky, normal_batch_tag", seed=5000, steps=28)
        normal_bytes = base_buf.getvalue()

        special_buf = BytesIO()
        _save_nai_png(special_buf, tiny_img, "1girl, target_edit_tag, starlight", seed=5001, steps=28)
        special_bytes = special_buf.getvalue()

        i2i_buf = BytesIO()
        _save_nai_png(
            i2i_buf, tiny_img, "1girl, img2img_tag",
            seed=5002, steps=28,
            extra_comment={"strength": 0.65, "noise": 0.1},
            extra_chunks={"Title": "AI generated image", "Software": "NovelAI"},
        )
        i2i_bytes = i2i_buf.getvalue()

        cleaned_buf = BytesIO()
        _save_a1111_png(cleaned_buf, tiny_img, "1girl, cleaned_tag", model="Cleaned", seed=5003, steps=20)
        cleaned_bytes = cleaned_buf.getvalue()

        for idx in range(1620):
            p = lib / f"img_{idx:04d}.png"
            if idx < 10:
                p.write_bytes(cleaned_bytes)
            elif idx < 25:
                p.write_bytes(special_bytes)
            elif idx < 35:
                p.write_bytes(i2i_bytes)
            else:
                p.write_bytes(normal_bytes)

        env = {"KOKOMI_TEST_PRM_DELAY_MS": "50", "KOKOMI_TEST_SIM_DELAY_MS": "60000"}
        with backend(binary, home, data, env=env) as (_, url, runtime):
            assert request(url, "/api/scan", {"folder": str(lib), "stealth": False})["ok"]
            _wait_idle(url, seconds=30)
            _wait_bg_ready(url, want_prm_done=True, seconds=45)

            # Warm up full counts once
            warm_ph = request(url, "/api/ph_rules")
            assert warm_ph.get("ok") and warm_ph.get("counting") is False and warm_ph["matched"] == 10, warm_ph

            # 1) POST /api/ph_switch {"on": true}: must be < 200ms, full_reproject_count==0, files_opened==0
            t0 = time.monotonic()
            sw_on = request(url, "/api/ph_switch", {"on": True})
            sw_ms = (time.monotonic() - t0) * 1000.0
            assert sw_on.get("ok") and sw_on["filter_on"] is True, sw_on
            assert sw_ms < 200.0, f"POST /api/ph_switch took {sw_ms:.1f}ms (limit 200ms)"

            st_sw = request(url, "/api/scan_status")
            assert st_sw["ph_filter"] is True, st_sw
            assert st_sw["stats"]["filtered"] == 10 and st_sw["stats"]["all"] == 1610, st_sw["stats"]
            pht_sw = st_sw.get("ph_telemetry")
            assert pht_sw is not None, f"Missing ph_telemetry in scan_status: {st_sw.keys()}"
            assert pht_sw["last_edit_full_reproject_count"] == 0, pht_sw
            assert pht_sw["last_edit_files_opened"] == 0, pht_sw

            # 2) Single placeholder-rule edit on >1500 rows:
            #    foreground POST /api/ph_rules MUST return < 200ms with counting=True,
            #    full_reproject_count==0, files_opened==0; background recount finishes with files_opened==0!
            new_rules = [
                {
                    "id": "r-target-edit",
                    "name": "TargetEditRule",
                    "enabled": True,
                    "conditions": [{"field": "positive", "op": "contains_any", "value": "target_edit_tag"}],
                },
                {
                    "id": "d-cleaned",
                    "name": "Cleaned 占位",
                    "enabled": True,
                    "conditions": [{"field": "model", "op": "eq_any", "value": "Cleaned"}],
                },
            ]
            t1 = time.monotonic()
            edit_res = request(url, "/api/ph_rules", {"rules": new_rules, "filter_on": True})
            edit_ms = (time.monotonic() - t1) * 1000.0
            assert edit_res.get("ok"), edit_res
            assert edit_ms < 200.0, f"POST /api/ph_rules foreground edit took {edit_ms:.1f}ms (limit 200ms)"
            assert edit_res.get("counting") is True, f"Expected counting=True on >1500 dirty rows, got: {edit_res}"

            # Immediate GET /api/ph_rules?quick=1 must NEVER block (< 200ms)
            t2 = time.monotonic()
            quick_res = request(url, "/api/ph_rules?quick=1")
            quick_ms = (time.monotonic() - t2) * 1000.0
            assert quick_res.get("ok") and quick_ms < 200.0, (quick_ms, quick_res)

            # Wait for background recount to finish
            def recount_done():
                st = request(url, "/api/scan_status")
                pt = st.get("ph_telemetry") or {}
                if pt.get("recount_running"):
                    return None
                qr = request(url, "/api/ph_rules?quick=1")
                if qr.get("counting"):
                    return None
                return (st, qr)

            st_after, qr_after = wait_for(recount_done, seconds=20)
            pt_after = st_after["ph_telemetry"]
            assert pt_after["last_edit_full_reproject_count"] == 0, pt_after
            assert pt_after["last_edit_files_opened"] == 0, pt_after
            assert pt_after["recount_full_reproject_count"] == 0, pt_after
            assert pt_after["recount_files_opened"] == 0, pt_after
            assert qr_after["matched"] == 25, qr_after
            by_id = {r["id"]: r["count"] for r in qr_after["rules"]}
            assert by_id == {"r-target-edit": 15, "d-cleaned": 10}, by_id
            assert st_after["stats"]["filtered"] == 25 and st_after["stats"]["all"] == 1595, st_after["stats"]

            # Warm quick=1 call is now instant with counting=False
            t3 = time.monotonic()
            qr_warm = request(url, "/api/ph_rules?quick=1")
            assert (time.monotonic() - t3) * 1000.0 < 150.0 and qr_warm["counting"] is False and qr_warm["matched"] == 25, qr_warm
            _assert_zero_errors(runtime / "运行日志.log")

    # 3b) 64-slot reuse & deterministic PhHitMemo invalidation across all dependency triggers
    with tempfile.TemporaryDirectory(prefix="kokomi-t5-s3b-") as tmp:
        home = Path(tmp).resolve()
        data = home / "state"
        lib = home / "lib_memo"
        lib.mkdir()

        _save_nai_png(lib / "slot_alpha.png", _rich_scene(41, 256, 256), "1girl, slot_alpha_only", seed=6001, steps=28)
        _save_nai_png(lib / "slot_beta.png", _rich_scene(42, 256, 256), "1girl, slot_beta_only", seed=6002, steps=28)
        _save_nai_png(lib / "mutable_file.png", _rich_scene(43, 256, 256), "1girl, original_file_tag", seed=6003, steps=28)

        # Tomato-scrambled PNG with Model: Cleaned in stealth metadata
        s_tom = _rich_scene(44, 512, 512)
        tom_stealth = _embed_stealth(s_tom, {
            "Software": "NovelAI",
            "Source": "Cleaned",
            "Description": "1girl, tomato_cleaned_tag",
            "Comment": json.dumps({"prompt": "1girl, tomato_cleaned_tag", "uc": "", "steps": 28, "scale": 5, "seed": 6004, "width": 512, "height": 512}),
        }, alpha=True)
        scramble_square(tom_stealth).save(lib / "tomato_cleaned.png", format="PNG")

        env = {"KOKOMI_TEST_PRM_DELAY_MS": "100", "KOKOMI_TEST_TOMATO_DELAY_MS": "100", "KOKOMI_TEST_SIM_DELAY_MS": "60000"}
        with backend(binary, home, data, env=env) as (_, url, runtime):
            _scan(url, lib)
            _wait_bg_ready(url, want_prm_done=True, want_tomato_done=True, seconds=25)
            wait_for(
                lambda: (
                    (q := request(url, "/api/query", {"source": "tomato", "page_size": 50}))
                    and any(it["name"] == "tomato_cleaned.png" and it["model"] == "Cleaned" for it in q["items"])
                ) or None,
                seconds=15,
            )

            # Cycle 70 distinct rules across batches (> 64 slots) to verify slot reuse & zero stale-bit leakage!
            for batch_idx in range(10):
                batch_rules = []
                for k in range(7):
                    n = batch_idx * 7 + k
                    tag = "slot_alpha_only" if n == 0 else ("slot_beta_only" if n == 69 else f"nonexistent_slot_tag_{n}")
                    batch_rules.append({
                        "id": f"r-slot-{n}",
                        "name": f"SlotRule_{n}",
                        "enabled": True,
                        "conditions": [{"field": "positive", "op": "contains_any", "value": tag}],
                    })
                res = request(url, "/api/ph_rules", {"rules": batch_rules, "filter_on": False})
                assert res.get("ok"), res
                full = request(url, "/api/ph_rules")
                counts = {r["id"]: r["count"] for r in full["rules"]}
                for k in range(7):
                    n = batch_idx * 7 + k
                    expected = 1 if n in (0, 69) else 0
                    assert counts[f"r-slot-{n}"] == expected, (batch_idx, n, counts)

            st_slot = request(url, "/api/scan_status")
            pt_slot = st_slot["ph_telemetry"]
            assert pt_slot["slot_reused_count"] > 0 or pt_slot["slot_gen"] > 1, f"Expected slot reuse or slot_gen bump after 70 rules: {pt_slot}"

            # Delete slot_beta rule and re-add slot_alpha rule -> exact hits, zero stale leakage
            readd_rules = [
                {
                    "id": "r-alpha-readd",
                    "name": "AlphaReadd",
                    "enabled": True,
                    "conditions": [{"field": "positive", "op": "contains_any", "value": "slot_alpha_only"}],
                },
                {
                    "id": "r-low-steps",
                    "name": "LowSteps",
                    "enabled": True,
                    "conditions": [{"field": "steps", "op": "lt", "value": "10"}],
                },
                {
                    "id": "r-cleaned",
                    "name": "CleanedTomato",
                    "enabled": True,
                    "conditions": [{"field": "model", "op": "eq_any", "value": "Cleaned"}],
                },
                {
                    "id": "r-mutated",
                    "name": "MutatedFile",
                    "enabled": True,
                    "conditions": [{"field": "positive", "op": "contains_any", "value": "mutated_file_tag"}],
                },
            ]
            assert request(url, "/api/ph_rules", {"rules": readd_rules, "filter_on": False})["ok"]
            ph_now = request(url, "/api/ph_rules")
            by_id = {r["id"]: r["count"] for r in ph_now["rules"]}
            assert by_id == {"r-alpha-readd": 1, "r-low-steps": 0, "r-cleaned": 1, "r-mutated": 0}, by_id

            # Invalidation trigger: PhParams change (new low-steps file arrives via watcher & RunPrmIndexMac indexes params)
            _save_nai_png(lib / "new_low_steps.png", _rich_scene(45, 256, 256), "1girl, fresh_low_steps", seed=6005, steps=4)
            wait_for(
                lambda: (
                    (p := request(url, "/api/ph_rules"))
                    and next((r["count"] for r in p["rules"] if r["id"] == "r-low-steps"), 0) == 1
                ) or None,
                seconds=20,
            )

            # Invalidation trigger: File change on disk (overwrite mutable_file.png with mutated_file_tag + new mtime)
            mut_path = lib / "mutable_file.png"
            _save_nai_png(mut_path, _rich_scene(46, 256, 256), "1girl, mutated_file_tag, updated", seed=6006, steps=28)
            os.utime(mut_path, (time.time() + 10, time.time() + 10))
            wait_for(
                lambda: (
                    (p := request(url, "/api/ph_rules"))
                    and next((r["count"] for r in p["rules"] if r["id"] == "r-mutated"), 0) == 1
                ) or None,
                seconds=20,
            )

            # Invalidation trigger: Tomato overlay change (manually unmark tomato_cleaned.png -> drops Layer 2 Cleaned model)
            q_tom = request(url, "/api/query", {"source": "tomato", "page_size": 50})["items"]
            tom_id = next(it["id"] for it in q_tom if it["name"] == "tomato_cleaned.png")
            assert request(url, "/api/tomato_mark", {"id": tom_id, "tomato": False})["ok"]
            ph_after_tom = request(url, "/api/ph_rules")
            by_id_tom = {r["id"]: r["count"] for r in ph_after_tom["rules"]}
            assert by_id_tom["r-cleaned"] == 0, f"PhHitMemo must invalidate on Tomato overlay removal: {by_id_tom}"

            _assert_zero_errors(runtime / "运行日志.log")
    print("PASS Slice 3: quick=1, POST /api/ph_switch, <200ms edits, 0 full_reproject/files_opened, 64-slot reuse & PhHitMemo invalidation")


# ---------------------------------------------------------------------------
# Slice 4: Golden-Corpus Differential Oracle Test (Spec Testing Decisions #4)
# Independent pure-Python reference evaluator vs macOS SQLite query & facets
# across ALL 19 upstream source codes + macOS legacy 'ai' alias.
# ---------------------------------------------------------------------------
ALL_20_SOURCES = [
    "all", "meta", "novelai", "comfyui", "other_ai", "none", "tomato",
    "anim", "filtered", "trash", "takoma", "nai_i", "nai_e", "nai_m",
    "nai_r", "nai_v", "twin", "dup", "sprompt", "ai",
]

_TAG_DELIMS = set(",，、\r\n()（）[]{}:：|<>\u0001")
_APOS_CHARS = set("'\u2019\u2018\u2032\uFF07")
_QUOTE_CHARS = set('"\u201c\u201d\uFF02')
_SEP_CHARS = set(",，、\r\n")


def _oracle_parse_terms(q):
    q = (q or "").lower()
    terms = []
    i = 0
    n = len(q)

    def add_term(raw, neg, exact):
        out = []
        for ch in raw.strip():
            if ch in _APOS_CHARS:
                out.append("'")
            elif not ch.isspace():
                out.append(ch)
            elif out and out[-1] != " ":
                out.append(" ")
        txt = "".join(out)
        if txt:
            terms.append((txt, neg, exact))

    while i < n:
        if q[i].isspace() or q[i] in _SEP_CHARS:
            i += 1
            continue
        neg = q[i] == "-"
        if neg:
            i += 1
            while i < n and q[i].isspace():
                i += 1
            if i >= n or q[i] in _SEP_CHARS:
                continue
        if q[i] in _QUOTE_CHARS:
            j = i + 1
            while j < n and q[j] not in _QUOTE_CHARS:
                j += 1
            if j < n:
                add_term(q[i + 1:j], neg, True)
                i = j + 1
                continue
            i += 1
        k = i
        while k < n and q[k] not in _SEP_CHARS and q[k] not in _QUOTE_CHARS:
            if q[k].isspace():
                m = k + 1
                while m < n and q[m].isspace():
                    m += 1
                if m < n and q[m] == "-":
                    break
            k += 1
        add_term(q[i:k], neg, False)
        i = k
    return terms


def _oracle_same_char(a, b):
    if a == b:
        return True
    if a in (" ", "_") and b in (" ", "_"):
        return True
    if a in (",", "，") and b in (",", "，"):
        return True
    if a in _APOS_CHARS and b in _APOS_CHARS:
        return True
    return False


def _oracle_is_boundary(s, idx, step):
    while 0 <= idx < len(s) and s[idx] in (" ", "\t"):
        idx += step
    return idx < 0 or idx >= len(s) or s[idx] in _TAG_DELIMS


def _oracle_term_in_text(text, term_txt, exact):
    if not text:
        return False
    L = len(term_txt)
    for start in range(0, len(text) - L + 1):
        if all(_oracle_same_char(text[start + k], term_txt[k]) for k in range(L)):
            if not exact:
                return True
            if _oracle_is_boundary(text, start - 1, -1) and _oracle_is_boundary(text, start + L, 1):
                return True
    return False


def _oracle_term_in_model(model_low, term_txt, exact):
    if not model_low:
        return False
    if exact and len(model_low) != len(term_txt):
        return False
    return _oracle_term_in_text(model_low, term_txt, False)


def _oracle_gen_code(src):
    if src == "takoma":
        return "k"
    if len(src) == 5 and src.startswith("nai_") and src[4] in "iemrv":
        return src[4]
    return ""


def _oracle_effective(rec):
    """Apply Spec §5/§6 three-layer precedence: Layer 2 Tomato already on rec; Layer 3 Twin only when rec['source']=='none'."""
    if rec["source"] == "none" and rec.get("twin_meta") is not None:
        return rec["twin_meta"]
    return rec


def _oracle_filter(records, trash_records, spec, ph_filter):
    norm_src = (spec.get("source") or "all").strip().lower()
    if norm_src == "trash":
        pool = list(trash_records)
    else:
        pool = list(records)

    starred_only = bool(spec.get("starred_only", False))
    ph_on = ph_filter and not starred_only

    # Spec §6: dup evaluated across the Library BEFORE group filtering!
    dup_groups = set()
    if norm_src == "dup":
        seen_g = set()
        for r in pool:
            if ph_filter and r.get("ph_rule"):
                continue
            g = r.get("same_gid")
            if g:
                if g in seen_g:
                    dup_groups.add(g)
                else:
                    seen_g.add(g)

    group_f = spec.get("group") or ""
    if group_f:
        if group_f == "unknown":
            pool = [r for r in pool if not r.get("groups")]
        else:
            pool = [r for r in pool if group_f in r.get("groups", set())]

    gen_code = _oracle_gen_code(norm_src)
    model_f = (spec.get("model") or "").strip()
    family_f = (spec.get("family") or "").strip()
    subdir_f = (spec.get("subdir") or "").strip()
    origin_f = (spec.get("origin") or "all").strip().lower()
    terms = _oracle_parse_terms(spec.get("prompt") or "")
    scope = spec.get("prompt_scope") or "pos"
    model_counts = scope != "neg"

    matched = []
    for r in pool:
        m = _oracle_effective(r)
        if norm_src == "filtered":
            if not r.get("ph_rule"):
                continue
        elif ph_on and norm_src != "trash" and r.get("ph_rule"):
            continue

        if norm_src in ("filtered", "trash"):
            pass
        elif norm_src == "anim":
            if not r.get("is_anim"):
                continue
        elif norm_src == "tomato":
            if not r.get("is_tomato"):
                continue
        elif norm_src == "twin":
            if m is r:
                continue
        elif norm_src == "dup":
            if not r.get("same_gid") or r["same_gid"] not in dup_groups:
                continue
        elif norm_src == "sprompt":
            if not r.get("is_sprompt"):
                continue
        elif norm_src == "ai":
            if m["source"] == "none" and not r.get("is_tomato") and not r.get("is_anim"):
                continue
        elif gen_code:
            if m["source"] != "novelai" or gen_code not in (m.get("gen") or ""):
                continue
        elif norm_src == "meta":
            if m["source"] == "none":
                continue
        elif norm_src != "all":
            if r["source"] != norm_src and m["source"] != norm_src:
                continue

        if origin_f == "ori" and r.get("origin_tag") != "ori":
            continue
        if origin_f == "thumb" and r.get("origin_tag") != "thumb":
            continue
        if origin_f == "other" and r.get("origin_tag"):
            continue

        if subdir_f:
            rel = r.get("subdir") or ""
            if subdir_f == ".":
                if rel != "":
                    continue
            elif rel != subdir_f and not rel.startswith(subdir_f + "/"):
                continue

        if model_f:
            if model_f == "__none__":
                if m["source"] == "none" or m.get("model"):
                    continue
            elif (m.get("model") or "").lower() != model_f.lower():
                continue

        if family_f:
            if family_f == "__none__":
                if m["source"] == "none" or m.get("model"):
                    continue
            elif m.get("family") != family_f:
                continue

        if starred_only and not r.get("starred"):
            continue

        if terms:
            pos_low = (m.get("prompt_pos") or "").lower()
            neg_low = (m.get("prompt_neg") or "").lower()
            if scope == "pos":
                text = pos_low
            elif scope == "neg":
                text = neg_low
            else:
                text = (pos_low + "\u0001" + neg_low) if neg_low else pos_low
            mdl_low = (m.get("model") or "").lower() if model_counts else ""
            if not text and not mdl_low:
                continue
            ok = True
            for term_txt, is_not, is_exact in terms:
                hit = _oracle_term_in_text(text, term_txt, is_exact) or _oracle_term_in_model(mdl_low, term_txt, is_exact)
                if hit == is_not:
                    ok = False
                    break
            if not ok:
                continue

        matched.append(r)

    sort_mode = (spec.get("sort") or "new").lower()
    if norm_src == "trash" and sort_mode in ("", "new", "old"):
        if sort_mode == "old":
            matched.sort(key=lambda r: (r["trash_at"], r["mtime"]))
        else:
            matched.sort(key=lambda r: (-r["trash_at"], -r["mtime"]))
    elif sort_mode == "old":
        matched.sort(key=lambda r: (r["display_time"], -r["id"]))
    elif sort_mode == "size_desc":
        matched.sort(key=lambda r: (-r["size"], -r["display_time"], -r["id"]))
    elif sort_mode == "size_asc":
        matched.sort(key=lambda r: (r["size"], -r["display_time"], -r["id"]))
    else:
        matched.sort(key=lambda r: (-r["display_time"], -r["id"]))

    files_count = len(matched)
    if spec.get("stack") and norm_src != "trash":
        open_stacks = set(spec.get("open_stacks") or [])
        by_g = {}
        for r in matched:
            g = r.get("same_gid")
            if g:
                by_g.setdefault(g, []).append(r)
        for gl in by_g.values():
            if len(gl) > 1:
                gl.sort(key=lambda r: (-r["display_time"], -r["size"], r["id"]))
        stacked = []
        for r in matched:
            g = r.get("same_gid")
            if not g or len(by_g[g]) < 2:
                stacked.append(r)
                continue
            members = by_g[g]
            if r["id"] != members[0]["id"]:
                continue
            if g in open_stacks:
                stacked.extend(members)
            else:
                stacked.append(members[0])
        matched = stacked

    return matched, files_count


def _oracle_facets(records, trash_records, source, ph_filter):
    src_norm = (source or "").strip().lower() or "all"
    starred_total = sum(1 for r in records if r.get("starred"))
    any_subdir_whole = any(bool(r.get("subdir")) for r in records)
    matched, _ = _oracle_filter(records, trash_records, {"source": src_norm}, ph_filter)

    models_cnt = {}
    models_src = {}
    fam_cnt = {}
    unknown_model = 0
    origins = {"ori": 0, "thumb": 0, "other": 0}
    group_cnt = {}
    group_unknown = 0
    direct_dirs = {}
    root_cnt = 0
    dir_total = 0

    for r in matched:
        ot = r.get("origin_tag") or ""
        if ot == "ori":
            origins["ori"] += 1
        elif ot == "thumb":
            origins["thumb"] += 1
        else:
            origins["other"] += 1

        m = _oracle_effective(r)
        if m["source"] != "none":
            mdl = m.get("model") or ""
            fam = m.get("family") or "__none__"
            fk = (m["source"], "__none__" if not mdl else fam)
            fam_cnt[fk] = fam_cnt.get(fk, 0) + 1
            if not mdl:
                unknown_model += 1
            else:
                mk = mdl.lower()
                models_cnt[mk] = (mdl, models_cnt.get(mk, (mdl, 0))[1] + 1)
                models_src.setdefault(mk, {})
                models_src[mk][m["source"]] = models_src[mk].get(m["source"], 0) + 1

        gs = r.get("groups") or set()
        if not gs:
            group_unknown += 1
        else:
            for gid in gs:
                group_cnt[gid] = group_cnt.get(gid, 0) + 1

        rel = r.get("subdir") or ""
        dir_total += 1
        if not rel:
            root_cnt += 1
        else:
            direct_dirs[rel] = direct_dirs.get(rel, 0) + 1

    all_dirs = {}
    for rel, c in direct_dirs.items():
        d = rel
        while d:
            all_dirs[d] = all_dirs.get(d, 0) + c
            d = d.rsplit("/", 1)[0] if "/" in d else ""

    models_list = sorted(
        [
            {
                "model": disp,
                "source": max(models_src[mk].items(), key=lambda kv: kv[1])[0],
                "count": cnt,
            }
            for mk, (disp, cnt) in models_cnt.items()
        ],
        key=lambda x: (-x["count"], x["model"].lower()),
    )
    families_map = {(src, fam): cnt for (src, fam), cnt in fam_cnt.items()}
    return {
        "source": src_norm,
        "starred": starred_total,
        "unknown_model": unknown_model,
        "origins": origins,
        "models": models_list,
        "families": families_map,
        "groups": {gid: cnt for gid, cnt in group_cnt.items()},
        "group_unknown": group_unknown,
        "subdirs_any": bool(all_dirs) or any_subdir_whole,
        "subdirs_root": root_cnt,
        "subdirs_total": dir_total,
        "subdirs_counts": all_dirs,
    }


def _save_comfy_png(path, image, prompt_text, ckpt="flux1-dev.safetensors"):
    workflow_prompt = {
        "1": {"class_type": "CheckpointLoaderSimple", "inputs": {"ckpt_name": ckpt}},
        "2": {"class_type": "CLIPTextEncode", "inputs": {"text": prompt_text, "clip": ["1", 1]}},
        "3": {"class_type": "CLIPTextEncode", "inputs": {"text": "blurry", "clip": ["1", 1]}},
        "4": {
            "class_type": "KSampler",
            "inputs": {
                "model": ["1", 0], "positive": ["2", 0], "negative": ["3", 0],
                "seed": 4242, "steps": 20, "cfg": 7.0, "sampler_name": "euler",
            },
        },
    }
    info = PngInfo()
    info.add_text("prompt", json.dumps(workflow_prompt, ensure_ascii=False))
    image.save(path, format="PNG", pnginfo=info)


def test_slice4_golden_corpus_differential_oracle(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-t5-s4-golden-") as tmp:
        home = Path(tmp).resolve()
        data = home / "state"
        data.mkdir()

        # 3-way overlapping libraries: lib_parent contains lib_main AND lib_extra; plus separate lib_donor
        lib_parent = home / "lib_parent"
        lib_main = lib_parent / "lib_main"
        lib_extra = lib_parent / "lib_extra"
        lib_donor = home / "lib_donor"
        sub_a = lib_main / "sub_a"
        sub_b = lib_main / "sub_b"
        for d in (lib_main, sub_a, sub_b, lib_extra, lib_donor):
            d.mkdir(parents=True)

        # Deterministic distinct scenes
        s_twin_takoma = _rich_scene(101, 512, 512)
        s_twin_comfy = _rich_scene(102, 512, 512)
        s_tom_vs_donor = _rich_scene(103, 512, 512)
        s_dup_groups = _rich_scene(104, 512, 512)
        s_dup_only = _rich_scene(105, 512, 512)
        s_tom_nometa = _rich_scene(106, 512, 512)

        # --- lib_donor ---
        _save_nai_png(
            lib_donor / "donor_twin_takoma.png", s_twin_takoma,
            "starry ocean, silver_hair, twin_borrowed_tag", uc="lowres", seed=7001,
            source="NovelAI Diffusion V4.5 C02D4F98",
            extra_comment={"request_type": "img2img", "strength": 0.6, "noise": 0.1},
            extra_chunks={"Takoma": "1"},
        )
        _save_comfy_png(lib_donor / "donor_twin_comfy.png", s_twin_comfy, "crystal palace, comfy_twin_tag", ckpt="flux1-dev.safetensors")
        # Visually identical donor for tomato_with_meta.png (Layer 2 MUST win over this Layer 3 donor!)
        _save_nai_png(
            lib_donor / "donor_for_tomato.png", s_tom_vs_donor,
            "WRONG_DONOR_PROMPT_MUST_NOT_WIN", uc="lowres", seed=7003,
            source="NovelAI Diffusion V5 0ADF9AB7",
        )
        _save_nai_png(lib_donor / "donor_only_star.png", _rich_scene(107, 256, 256), "foreign_star_only_tag", seed=7004)

        # --- lib_extra ---
        _save_nai_png(lib_extra / "extra_star.png", _rich_scene(108, 256, 256), "extra_lib_star_tag", seed=7005)

        # --- lib_main (Golden Corpus covering ALL 19 source codes + ai) ---
        base_ts = int(time.time()) - 5000
        ts_step = [0]

        def stamp(p):
            ts_step[0] += 60
            t = base_ts + ts_step[0]
            os.utime(p, (t, t))
            return p

        _save_nai_png(lib_main / "nai_txt2img.png", _rich_scene(110, 256, 256), "1girl, silver hair, shared_golden_prompt_alpha", uc="lowres", seed=7101, source="NovelAI Diffusion V4.5 C02D4F98")
        stamp(lib_main / "nai_txt2img.png")

        _save_nai_png(lib_main / "nai_i_img2img.png", _rich_scene(111, 256, 256), "girl, blue_eyes, shared_golden_prompt_alpha", uc="blurry", seed=7102, source="NovelAI Diffusion V4.5 C02D4F98", extra_comment={"request_type": "img2img", "strength": 0.55, "noise": 0.1})
        stamp(lib_main / "nai_i_img2img.png")

        _save_nai_png(sub_a / "nai_e_enhance.png", _rich_scene(112, 256, 256), "silver_hair, there\u2019s starlight, 樱花", uc="bad_hands", seed=7103, source="NovelAI Diffusion V5 0ADF9AB7", extra_comment={"request_type": "img2img", "upscaled_enhance": True, "strength": 0.3})
        stamp(sub_a / "nai_e_enhance.png")

        _save_nai_png(sub_a / "nai_m_infill.png", _rich_scene(113, 256, 256), "crimson sky, mask_edit_tag", uc="lowres", seed=7104, source="NovelAI Diffusion V5 657484A5", extra_comment={"request_type": "infill", "strength": 0.8})
        stamp(sub_a / "nai_m_infill.png")

        _save_nai_png(sub_a / "nai_r_ref.png", _rich_scene(114, 256, 256), "precise_ref_tag, golden_armor", uc="lowres", seed=7105, source="NovelAI Diffusion V4.5 4BDE2A90", extra_comment={"director_reference_strengths": [0.7]})
        stamp(sub_a / "nai_r_ref.png")

        _save_nai_png(sub_b / "nai_v_vibe.png", _rich_scene(115, 256, 256), "vibe_transfer_tag, ocean_breeze", uc="lowres", seed=7106, source="NovelAI Diffusion V4.5 4BDE2A90", extra_comment={"reference_strength_multiple": [0.5]})
        stamp(sub_b / "nai_v_vibe.png")

        _save_nai_png(sub_b / "nai_k_takoma.png", _rich_scene(116, 256, 256), "takoma_origin_tag, moon_festival", uc="lowres", seed=7107, source="NovelAI Diffusion V5 0ADF9AB7", extra_comment={"director_reference_strengths": [0.5]}, extra_chunks={"Takoma": "1"})
        stamp(sub_b / "nai_k_takoma.png")

        _save_comfy_png(lib_main / "comfy_flux.png", _rich_scene(117, 256, 256), "cyberpunk city, neon_rain", ckpt="flux1-dev.safetensors")
        stamp(lib_main / "comfy_flux.png")

        _save_a1111_png(sub_b / "other_a1111.png", _rich_scene(118, 256, 256), "forest_shrine, autumn leaves, there's starlight", uc="watermark", model="\u00c9clairXL_v2", seed=7108)
        stamp(sub_b / "other_a1111.png")

        _rich_scene(119, 256, 256).save(lib_main / "plain_none.jpg", format="JPEG", quality=90)
        stamp(lib_main / "plain_none.jpg")

        _save_animated_gif(lib_main / "anim_gif.gif", seed=120)
        stamp(lib_main / "anim_gif.gif")

        # Tomato with NO metadata
        scramble_square(s_tom_nometa).save(lib_main / "tomato_nometa.png", format="PNG")
        stamp(lib_main / "tomato_nometa.png")

        # Tomato WITH Layer 2 recovered NAI metadata AND visually identical SameGroup donor (donor_for_tomato.png)!
        tom_meta_comment = json.dumps({
            "prompt": "LAYER2_TOMATO_WINS, crimson_moon, 魔法",
            "uc": "lowres",
            "steps": 28, "scale": 5.0, "seed": 7109, "width": 512, "height": 512,
        }, ensure_ascii=False)
        tom_stealth = _embed_stealth(s_tom_vs_donor, {
            "Software": "NovelAI",
            "Source": "NovelAI Diffusion V4.5 C02D4F98",
            "Description": "LAYER2_TOMATO_WINS, crimson_moon, 魔法",
            "Comment": tom_meta_comment,
        }, alpha=True)
        scramble_square(tom_stealth).save(lib_main / "tomato_with_meta.png", format="PNG")
        stamp(lib_main / "tomato_with_meta.png")

        # Stripped copies borrowing lib_donor twins
        s_twin_takoma.resize((320, 320), Image.Resampling.LANCZOS).save(lib_main / "twin_takoma_copy.jpg", format="JPEG", quality=88)
        stamp(lib_main / "twin_takoma_copy.jpg")

        s_twin_comfy.resize((320, 320), Image.Resampling.LANCZOS).save(sub_a / "twin_comfy_copy.jpg", format="JPEG", quality=88)
        stamp(sub_a / "twin_comfy_copy.jpg")

        # Dup pair across TWO DIFFERENT QQ groups (proves 'dup' is evaluated BEFORE group filter!)
        # + sprompt_distinct.png sharing the exact same positive prompt (proves SameGroup dup does not inflate sprompt!)
        md5_grp_a = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
        md5_grp_b = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
        _save_nai_png(lib_main / f"{md5_grp_a}.png", s_dup_groups, "sprompt_common_phrase, duplicate_copy_tag", uc="lowres", seed=8001, source="NovelAI Diffusion V4.5 C02D4F98")
        stamp(lib_main / f"{md5_grp_a}.png")
        s_dup_groups.resize((320, 320), Image.Resampling.LANCZOS).save(lib_main / f"{md5_grp_b}.jpg", format="JPEG", quality=88)
        stamp(lib_main / f"{md5_grp_b}.jpg")

        _save_nai_png(lib_main / "sprompt_distinct.png", _rich_scene(121, 512, 512), "sprompt_common_phrase, duplicate_copy_tag", uc="lowres", seed=8002, source="NovelAI Diffusion V4.5 C02D4F98")
        stamp(lib_main / "sprompt_distinct.png")

        # Dup pair that must NOT appear in sprompt (only 1 distinct visual image!)
        _save_nai_png(lib_main / "dup_only_a.png", s_dup_only, "only_dup_unique_prompt_12345", uc="lowres", seed=8003, source="NovelAI Diffusion V4.5 C02D4F98")
        stamp(lib_main / "dup_only_a.png")
        _save_nai_png(sub_b / "dup_only_b.png", s_dup_only.resize((320, 320), Image.Resampling.LANCZOS), "only_dup_unique_prompt_12345", uc="lowres", seed=8003, source="NovelAI Diffusion V4.5 C02D4F98")
        stamp(sub_b / "dup_only_b.png")

        # Placeholders (normal hidden, starred bypass, exempted)
        _save_a1111_png(lib_main / "ph_cleaned_hidden.png", _rich_scene(122, 256, 256), "1girl, ph_hidden_tag", uc="lowres", model="Cleaned", seed=8101)
        stamp(lib_main / "ph_cleaned_hidden.png")
        _save_a1111_png(lib_main / "ph_cleaned_starred.png", _rich_scene(123, 256, 256), "1girl, ph_starred_tag", uc="lowres", model="Cleaned", seed=8102)
        stamp(lib_main / "ph_cleaned_starred.png")
        _save_a1111_png(lib_main / "ph_cleaned_exc.png", _rich_scene(124, 256, 256), "1girl, ph_exc_tag", uc="lowres", model="Cleaned", seed=8103)
        stamp(lib_main / "ph_cleaned_exc.png")

        # Item to be moved to Trash
        _save_nai_png(lib_main / "trashed_nai.png", _rich_scene(125, 256, 256), "trashed_golden_tag, silver hair", uc="lowres", seed=8104, source="NovelAI Diffusion V4.5 C02D4F98")
        stamp(lib_main / "trashed_nai.png")

        # Seed synthetic QQ group archive (image_sources.tsv & qq_groups.json) for dup pre-group test!
        # Use strictly synthetic group IDs 2000001 and 2000002, synthetic sender QQ 1000001.
        src_tsv = (
            "#md5\tqq\tgroup\ttime\tkind(d=直接发送,q=被引用,f=合并转发)\tactor(引用者/转发者)\tmsg_id\tfile_size\tfile_ext\tself_uin\telem_path\n"
            f"{md5_grp_a}\t1000001\t2000001\t{base_ts + 100}\td\t0\tmsg1\t0\t\t1000001\te0\n"
            f"{md5_grp_b}\t1000001\t2000002\t{base_ts + 120}\td\t0\tmsg2\t0\t\t1000001\te0\n"
        )
        (data / "image_sources.tsv").write_text(src_tsv, encoding="utf-8")
        (data / "qq_groups.json").write_text(
            json.dumps({"2000001": "SynthGroupA", "2000002": "SynthGroupB"}, ensure_ascii=False),
            encoding="utf-8",
        )

        env = {
            "KOKOMI_TEST_SIM_DELAY_MS": "150",
            "KOKOMI_TEST_PRM_DELAY_MS": "150",
            "KOKOMI_TEST_TOMATO_DELAY_MS": "150",
        }
        with backend(binary, home, data, env=env) as (_, url, runtime):
            # Scan all 4 saved libraries (3 overlapping: lib_parent, lib_main, lib_extra + lib_donor)
            # Star each library's item while that library is active!
            items_donor = _scan(url, lib_donor)
            assert request(url, "/api/star", {"ids": [items_donor["donor_only_star.png"]["id"]], "starred": True})["ok"]
            items_extra = _scan(url, lib_extra)
            assert request(url, "/api/star", {"ids": [items_extra["extra_star.png"]["id"]], "starred": True})["ok"]
            _scan(url, lib_parent)
            items_main = _scan(url, lib_main)
            assert request(url, "/api/star", {"ids": [items_main["nai_txt2img.png"]["id"], items_main["ph_cleaned_starred.png"]["id"]], "starred": True})["ok"]

            # Mark ph_cleaned_exc.png as placeholder exception
            assert request(url, "/api/ph_exception", {"id": items_main["ph_cleaned_exc.png"]["id"], "add": True})["ok"]

            # Move trashed_nai.png to Temporary Trash
            run_id = request(url, "/api/scan_status")["run_id"]
            assert request(url, "/api/delete_images", {"ids": [items_main["trashed_nai.png"]["id"]], "run_id": run_id})["ok"]

            # Wait for ALL background pipelines: SimHash, SameImage, Tomato metadata backfill, PhParams, Anim
            _wait_bg_ready(url, min_same_ver=1, want_tomato_done=True, want_prm_done=True, want_anim_done=True, seconds=35)
            wait_for(
                lambda: (
                    (q := request(url, "/api/query", {"source": "tomato", "page_size": 50}))
                    and any(it["name"] == "tomato_with_meta.png" and it["source"] == "novelai" for it in q["items"])
                ) or None,
                seconds=15,
            )
            # Ensure PhParams finishes for tomato_with_meta too
            _wait_bg_ready(url, min_same_ver=1, want_tomato_done=True, want_prm_done=True, want_anim_done=True, seconds=20)

            # Snapshot live IDs, display_times, sizes, and same_gids from unfiltered query (ph_filter=False)
            assert request(url, "/api/ph_switch", {"on": False})["ok"]
            all_live = request(url, "/api/query", {"source": "all", "page_size": 200})["items"]
            live_by_name = {it["name"]: it for it in all_live}
            trash_live = request(url, "/api/query", {"source": "trash", "page_size": 50})["items"]
            assert len(trash_live) == 1 and trash_live[0]["name"] == "trashed_nai.png", trash_live

            # Verify Layer 2 wins over Layer 3 on tomato_with_meta.png explicitly!
            tm_item = live_by_name["tomato_with_meta.png"]
            assert tm_item["source"] == "novelai" and tm_item.get("tomato") is True and tm_item.get("twin") is None, tm_item

            # Build independent pure-Python golden ground-truth table for EVERY file in lib_main!
            # Expected values come strictly from our fixture definitions (never recomputed via API filters).
            dup_grp_gid = live_by_name[f"{md5_grp_a}.png"].get("same_gid")
            dup_only_gid = live_by_name["dup_only_a.png"].get("same_gid")
            assert dup_grp_gid and dup_grp_gid == live_by_name[f"{md5_grp_b}.jpg"].get("same_gid"), (live_by_name[f"{md5_grp_a}.png"], live_by_name[f"{md5_grp_b}.jpg"])
            assert dup_only_gid and dup_only_gid == live_by_name["dup_only_b.png"].get("same_gid")

            donor_takoma_meta = {
                "source": "novelai",
                "model": "NovelAI Diffusion V4.5 C02D4F98",
                "family": "NAI V4.5 Curated",
                "gen": "ki",
                "prompt_pos": "starry ocean, silver_hair, twin_borrowed_tag",
                "prompt_neg": "lowres",
            }
            donor_comfy_meta = {
                "source": "comfyui",
                "model": "flux1-dev",
                "family": "FLUX",
                "gen": "",
                "prompt_pos": "crystal palace, comfy_twin_tag",
                "prompt_neg": "blurry",
            }
            dup_a_meta = {
                "source": "novelai",
                "model": "NovelAI Diffusion V4.5 C02D4F98",
                "family": "NAI V4.5 Curated",
                "gen": "",
                "prompt_pos": "sprompt_common_phrase, duplicate_copy_tag",
                "prompt_neg": "lowres",
            }

            def mk(name, source, model="", family="", gen="", pos="", neg="", subdir="",
                   is_tomato=False, is_anim=False, ph_rule="", starred=False,
                   same_gid=None, twin_meta=None, is_sprompt=False, groups=None):
                it = live_by_name[name]
                return {
                    "id": it["id"],
                    "name": name,
                    "source": source,
                    "model": model,
                    "family": family,
                    "gen": gen,
                    "prompt_pos": pos,
                    "prompt_neg": neg,
                    "subdir": subdir,
                    "origin_tag": it.get("origin_tag") or "",
                    "is_tomato": is_tomato,
                    "is_anim": is_anim,
                    "ph_rule": ph_rule,
                    "starred": starred,
                    "same_gid": same_gid,
                    "twin_meta": twin_meta,
                    "is_sprompt": is_sprompt,
                    "groups": set(groups or ()),
                    "display_time": int(it["display_time"]),
                    "mtime": int(it["mtime"]),
                    "size": int(it["size"]),
                }

            oracle_records = [
                mk("nai_txt2img.png", "novelai", "NovelAI Diffusion V4.5 C02D4F98", "NAI V4.5 Curated", "", "1girl, silver hair, shared_golden_prompt_alpha", "lowres", starred=True),
                mk("nai_i_img2img.png", "novelai", "NovelAI Diffusion V4.5 C02D4F98", "NAI V4.5 Curated", "i", "girl, blue_eyes, shared_golden_prompt_alpha", "blurry"),
                mk("nai_e_enhance.png", "novelai", "NovelAI Diffusion V5 0ADF9AB7", "NAI V5 Full", "e", "silver_hair, there\u2019s starlight, 樱花", "bad_hands", subdir="sub_a"),
                mk("nai_m_infill.png", "novelai", "NovelAI Diffusion V5 657484A5", "NAI V5 Full Inpainting", "m", "crimson sky, mask_edit_tag", "lowres", subdir="sub_a"),
                mk("nai_r_ref.png", "novelai", "NovelAI Diffusion V4.5 4BDE2A90", "NAI V4.5 Full", "r", "precise_ref_tag, golden_armor", "lowres", subdir="sub_a"),
                mk("nai_v_vibe.png", "novelai", "NovelAI Diffusion V4.5 4BDE2A90", "NAI V4.5 Full", "v", "vibe_transfer_tag, ocean_breeze", "lowres", subdir="sub_b"),
                mk("nai_k_takoma.png", "novelai", "NovelAI Diffusion V5 0ADF9AB7", "NAI V5 Full", "kr", "takoma_origin_tag, moon_festival", "lowres", subdir="sub_b"),
                mk("comfy_flux.png", "comfyui", "flux1-dev", "FLUX", "", "cyberpunk city, neon_rain", "blurry"),
                mk("other_a1111.png", "other_ai", "\u00c9clairXL_v2", "其它模型", "", "forest_shrine, autumn leaves, there's starlight", "watermark", subdir="sub_b"),
                mk("plain_none.jpg", "none"),
                mk("anim_gif.gif", "none", is_anim=True),
                mk("tomato_nometa.png", "none", is_tomato=True),
                mk("tomato_with_meta.png", "novelai", "NovelAI Diffusion V4.5 C02D4F98", "NAI V4.5 Curated", "", "LAYER2_TOMATO_WINS, crimson_moon, 魔法", "lowres", is_tomato=True, same_gid=tm_item.get("same_gid")),
                mk("twin_takoma_copy.jpg", "none", same_gid=live_by_name["twin_takoma_copy.jpg"].get("same_gid"), twin_meta=donor_takoma_meta),
                mk("twin_comfy_copy.jpg", "none", subdir="sub_a", same_gid=live_by_name["twin_comfy_copy.jpg"].get("same_gid"), twin_meta=donor_comfy_meta),
                mk(f"{md5_grp_a}.png", "novelai", "NovelAI Diffusion V4.5 C02D4F98", "NAI V4.5 Curated", "", "sprompt_common_phrase, duplicate_copy_tag", "lowres", same_gid=dup_grp_gid, is_sprompt=True, groups={"2000001"}),
                mk(f"{md5_grp_b}.jpg", "none", same_gid=dup_grp_gid, twin_meta=dup_a_meta, is_sprompt=True, groups={"2000002"}),
                mk("sprompt_distinct.png", "novelai", "NovelAI Diffusion V4.5 C02D4F98", "NAI V4.5 Curated", "", "sprompt_common_phrase, duplicate_copy_tag", "lowres", is_sprompt=True),
                mk("dup_only_a.png", "novelai", "NovelAI Diffusion V4.5 C02D4F98", "NAI V4.5 Curated", "", "only_dup_unique_prompt_12345", "lowres", same_gid=dup_only_gid),
                mk("dup_only_b.png", "novelai", "NovelAI Diffusion V4.5 C02D4F98", "NAI V4.5 Curated", "", "only_dup_unique_prompt_12345", "lowres", subdir="sub_b", same_gid=dup_only_gid),
                mk("ph_cleaned_hidden.png", "other_ai", "Cleaned", "其它模型", "", "1girl, ph_hidden_tag", "lowres", ph_rule="Cleaned 占位"),
                mk("ph_cleaned_starred.png", "other_ai", "Cleaned", "其它模型", "", "1girl, ph_starred_tag", "lowres", ph_rule="Cleaned 占位", starred=True),
                mk("ph_cleaned_exc.png", "other_ai", "Cleaned", "其它模型", "", "1girl, ph_exc_tag", "lowres"),
            ]
            assert len(oracle_records) == len(all_live), (len(oracle_records), len(all_live))

            tr0 = trash_live[0]
            oracle_trash = [{
                "id": tr0["id"],
                "name": "trashed_nai.png",
                "source": "novelai",
                "model": "NovelAI Diffusion V4.5 C02D4F98",
                "family": "NAI V4.5 Curated",
                "gen": "",
                "prompt_pos": "trashed_golden_tag, silver hair",
                "prompt_neg": "lowres",
                "subdir": "",
                "origin_tag": "",
                "is_tomato": False,
                "is_anim": False,
                "ph_rule": "",
                "starred": False,
                "same_gid": None,
                "twin_meta": None,
                "is_sprompt": False,
                "groups": set(),
                "display_time": int(tr0["display_time"]),
                "mtime": int(tr0["mtime"]),
                "size": int(tr0["size"]),
                "trash_at": 1,
            }]

            def assert_query_parity(spec, ph_filter, label=""):
                exp_recs, exp_files = _oracle_filter(oracle_records, oracle_trash, spec, ph_filter)
                exp_ids = [r["id"] for r in exp_recs]
                got = request(url, "/api/query", {"page": 1, "page_size": 200, **spec})
                got_ids = [it["id"] for it in got["items"]]
                assert got["total"] == len(exp_ids), f"[{label} ph={ph_filter}] total mismatch: got={got['total']} exp={len(exp_ids)} spec={spec} got_names={[x['name'] for x in got['items']]} exp_names={[r['name'] for r in exp_recs]}"
                assert got.get("files", got["total"]) == exp_files, f"[{label} ph={ph_filter}] files mismatch: got={got.get('files')} exp={exp_files}"
                assert got_ids == exp_ids, f"[{label} ph={ph_filter}] ordered IDs mismatch:\n  got={[x['name'] for x in got['items']]}\n  exp={[r['name'] for r in exp_recs]}\n  spec={spec}"
                return exp_recs

            def assert_facets_parity(src, ph_filter):
                exp = _oracle_facets(oracle_records, oracle_trash, src, ph_filter)
                got = request(url, f"/api/facets?source={quote(src)}")
                assert got["source"] == exp["source"], (src, ph_filter, got["source"], exp["source"])
                assert got["starred"] == exp["starred"], (src, ph_filter, got["starred"], exp["starred"])
                assert got["unknown_model"] == exp["unknown_model"], (src, ph_filter, got["unknown_model"], exp["unknown_model"])
                assert got["origins"] == exp["origins"], (src, ph_filter, got["origins"], exp["origins"])
                assert got["models"] == exp["models"], f"[facets source={src} ph={ph_filter}] models mismatch:\n  got={got['models']}\n  exp={exp['models']}"
                got_fams = {(f["source"], f["family"]): f["count"] for f in got["families"]}
                assert got_fams == exp["families"], f"[facets source={src} ph={ph_filter}] families mismatch:\n  got={got_fams}\n  exp={exp['families']}"
                got_grps = {g["id"]: g["count"] for g in got["groups"]["items"]}
                assert got_grps == exp["groups"], f"[facets source={src} ph={ph_filter}] groups mismatch: got={got_grps} exp={exp['groups']}"
                assert got["groups"]["unknown"] == exp["group_unknown"], (src, ph_filter, got["groups"]["unknown"], exp["group_unknown"])
                sd = got["subdirs"]
                assert sd is not None, (src, ph_filter)
                assert sd["any"] == exp["subdirs_any"], (src, ph_filter, sd["any"], exp["subdirs_any"])
                assert sd["root"] == exp["subdirs_root"], (src, ph_filter, sd["root"], exp["subdirs_root"])
                assert sd["total"] == exp["subdirs_total"], (src, ph_filter, sd["total"], exp["subdirs_total"])
                got_sd_cnts = {it["path"]: it["count"] for it in sd["items"]}
                assert got_sd_cnts == exp["subdirs_counts"], f"[facets source={src} ph={ph_filter}] subdirs mismatch: got={got_sd_cnts} exp={exp['subdirs_counts']}"

            # Differential parity across ALL 20 sources (19 upstream + ai) under BOTH ph_filter=False AND ph_filter=True!
            for ph_on in (False, True):
                assert request(url, "/api/ph_switch", {"on": ph_on})["ok"]
                st = request(url, "/api/scan_status")
                assert st["ph_filter"] is ph_on, st
                stats = st["stats"]

                for src in ALL_20_SOURCES:
                    exp_recs = assert_query_parity({"source": src}, ph_on, label=f"src={src}")
                    assert len(exp_recs) >= 1, f"Golden corpus must have >=1 match for source={src} (ph={ph_on})"
                    assert_facets_parity(src, ph_on)
                    if src in stats:
                        assert stats[src] == len(exp_recs), f"scan_status.stats[{src}] mismatch (ph={ph_on}): stats={stats[src]} query={len(exp_recs)} full={stats}"

                # Combined filter matrix: dup pre-group, comma search, curly quotes, Unicode model, subdirs, sort, stack, starred_only
                combined_specs = [
                    {"source": "dup", "group": "2000001"},
                    {"source": "dup", "group": "2000002"},
                    {"source": "all", "prompt": "silver hair"},
                    {"source": "all", "prompt": "there's starlight"},
                    {"source": "all", "prompt": "there\u2019s starlight"},
                    {"source": "all", "prompt": '"girl"'},
                    {"source": "all", "prompt": "silver_hair, -twin_borrowed_tag"},
                    {"source": "all", "prompt": "LAYER2_TOMATO_WINS"},
                    {"source": "all", "prompt": "WRONG_DONOR_PROMPT_MUST_NOT_WIN"},
                    {"source": "all", "prompt": "twin_borrowed_tag"},
                    {"source": "all", "prompt": "comfy_twin_tag"},
                    {"source": "all", "prompt": "\u00e9clairxl"},
                    {"source": "all", "model": "\u00e9clairxl_v2"},
                    {"source": "none", "model": "flux1-dev"},
                    {"source": "all", "subdir": "sub_a"},
                    {"source": "all", "subdir": "."},
                    {"source": "all", "sort": "old"},
                    {"source": "all", "sort": "size_desc"},
                    {"source": "all", "sort": "size_asc"},
                    {"source": "all", "stack": True},
                    {"source": "all", "stack": True, "open_stacks": [dup_grp_gid]},
                    {"source": "all", "starred_only": True, "star_scope": "current"},
                ]
                for cspec in combined_specs:
                    assert_query_parity(cspec, ph_on, label="combined")

            # Verify 3-way overlapping cross-library stars (lib_parent overlaps lib_main + lib_extra, plus lib_donor)
            scopes = request(url, "/api/star_scopes")
            assert scopes.get("ok"), scopes
            assert scopes["all"] == 4, f"Expected 4 distinct starred images across all libraries: {scopes}"
            assert scopes["current"] == 2, f"Expected 2 starred images in lib_main (including starred placeholder!): {scopes}"
            lib_counts = {Path(l["path"]).resolve(): l["count"] for l in scopes["libs"] if l.get("path")}
            assert lib_counts[lib_main] == 2, lib_counts
            assert lib_counts[lib_extra] == 1, lib_counts
            assert lib_counts[lib_parent] == 3, f"Parent overlapping lib_main(2)+lib_extra(1) must report 3: {lib_counts}"
            assert lib_counts[lib_donor] == 1, lib_counts

            # Query cross-library starred_only with ph_filter=True across all scopes
            q_star_all = request(url, "/api/query", {"source": "all", "starred_only": True, "star_scope": "all", "page_size": 50})
            assert {it["name"] for it in q_star_all["items"]} == {
                "nai_txt2img.png", "ph_cleaned_starred.png", "extra_star.png", "donor_only_star.png"
            }, q_star_all["items"]
            q_star_parent = request(url, "/api/query", {"source": "all", "starred_only": True, "star_scope": str(lib_parent), "page_size": 50})
            assert {it["name"] for it in q_star_parent["items"]} == {
                "nai_txt2img.png", "ph_cleaned_starred.png", "extra_star.png"
            }, q_star_parent["items"]

            _assert_zero_errors(runtime / "运行日志.log")
    print("PASS Slice 4: Golden-corpus differential oracle 100% parity across all 19 upstream source codes + ai, facets, stats, stacking & 3-way overlapping stars")



def test_audit_unicode_model(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-audit-a7-", dir="/tmp") as tmp:
        home = Path(tmp).resolve()
        lib = home / "lib"
        lib.mkdir()
        _save_a1111_png(lib / "kelvin.png", Image.new("RGB", (64, 64), "blue"),
            "quiet ocean", uc="blur", model="\u212aModel")
        with backend(binary, home, home / "state") as (_, url, runtime):
            _scan(url, lib)
        # Keep model metadata independent from the text payload, as in projected legacy rows.
        with sqlite3.connect(home / "state" / "tiefsee_filter_cache.sqlite") as conn:
            conn.execute("UPDATE library_image SET model = ?", ("\u212aModel",))
            conn.execute("UPDATE file SET model = ?", ("\u212aModel",))
            conn.execute("UPDATE file_payload SET prompt = 'quiet ocean', prompt_lower = 'quiet ocean', neg_start = -1")
        with backend(binary, home, home / "state") as (_, url, runtime):
            _wait_idle(url)
            for prompt in ("k", "kmodel"):
                result = request(url, "/api/query", {"source": "all", "prompt": prompt, "prompt_scope": "pos"})
                assert [i["name"] for i in result["items"]] == ["kelvin.png"], (prompt, result)
            _assert_zero_errors(runtime / "运行日志.log")
    print("PASS A7: Kelvin-sign model matches ASCII k and kmodel")


if __name__ == "__main__":
    binary = Path(sys.argv[1]).resolve()
    only = sys.argv[2] if len(sys.argv) > 2 else ""
    if not only or only == "a7":
        test_audit_unicode_model(binary)
    if not only or only == "s1":
        test_slice1_comma_search_and_sound_sqlite_prefilter(binary)
    if not only or only == "s2":
        test_slice2_placeholder_v2_defaults_rule_browse_exceptions_and_starred(binary)
    if not only or only == "s3":
        test_slice3_quick_counting_fast_edit_memo_invalidation_and_slot_reuse(binary)
    if not only or only == "s4":
        test_slice4_golden_corpus_differential_oracle(binary)
