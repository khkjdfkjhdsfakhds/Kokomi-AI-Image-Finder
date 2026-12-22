"""v2.0 T6 (#29) verification suite: physically bound, fd-carried batch target manifest,
Find Similar / special-view targeting fix, pre-flight 409 drift/inode rejection,
zero-reopen carried-FD copy (including twin substitution & Tomato) and move (same-volume
staging & cross-volume verified unlink), >64-file chunked mid-batch drift reporting,
collapsed-stack confirmation contract, Trash permission guard, and strict twin boundary."""
import json
import os
from pathlib import Path
import shutil
import sys
import tempfile
import time
from urllib.error import HTTPError
from urllib.request import Request, urlopen

from PIL import Image, ImageDraw
from PIL.PngImagePlugin import PngInfo

from host import backend, request, wait_for
from images import scramble_square


def _request_raw(url, route, body=None, timeout=10):
    """Send HTTP request and return (status_code, parsed_json_or_bytes) without raising on 4xx."""
    payload = None if body is None else json.dumps(body).encode("utf-8")
    req = Request(url + route, payload, {"Content-Type": "application/json"})
    try:
        with urlopen(req, timeout=timeout) as resp:
            data = resp.read()
            if resp.headers.get_content_type() == "application/json":
                return resp.status, json.loads(data)
            return resp.status, data
    except HTTPError as err:
        raw = err.read()
        try:
            parsed = json.loads(raw)
        except Exception:
            parsed = raw.decode("utf-8", "replace")
        return err.code, parsed


def _wait_idle(url, seconds=15):
    def finished():
        st = request(url, "/api/scan_status")
        assert not st.get("scan_error"), st
        if not st.get("scanning") and not st.get("reconciling"):
            return st
        return None
    return wait_for(finished, seconds=seconds)


def _wait_sim_and_same(url, min_sim_all=0, min_same_ver=0, seconds=25):
    def ready():
        st = request(url, "/api/scan_status")
        assert not st.get("scan_error"), st
        if st.get("scanning") or st.get("reconciling"):
            return None
        if st.get("sim_running") or st.get("same_running"):
            return None
        if min_sim_all > 0 and st.get("sim_all_done", 0) < min_sim_all:
            return None
        if min_same_ver > 0 and st.get("same_version", 0) < min_same_ver:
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


def _nai_info(prompt, uc="lowres, blurry", seed=12345, steps=28, width=512, height=512):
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
    info = PngInfo()
    info.add_text("Software", "NovelAI")
    info.add_text("Source", "NovelAI Diffusion V4.5 C02D4F98")
    info.add_text("Description", prompt)
    info.add_text("Comment", json.dumps(comment, ensure_ascii=False))
    return info


def _save_nai_png(path, im, prompt, **kwargs):
    im.save(path, format="PNG", pnginfo=_nai_info(prompt, width=im.width, height=im.height, **kwargs))


def _save_plain_jpg(path, im, quality=92):
    im.convert("RGB").save(path, format="JPEG", quality=quality)


def _save_comfy_png(path, im, prompt_text):
    info = PngInfo()
    info.add_text("prompt", json.dumps({
        "1": {"class_type": "CLIPTextEncode", "inputs": {"text": prompt_text}},
        "2": {"class_type": "CheckpointLoaderSimple", "inputs": {"ckpt_name": "comfy_test_model.safetensors"}},
    }))
    im.save(path, format="PNG", pnginfo=info)


# ---------------------------------------------------------------------------
# Slice 1: Current-view target resolution (Find Similar, Same Image, Same Prompt,
#          ph_rule saved & unsaved, cross-library starred_only, explicit ids),
#          manifest preview disclosure, & Trash view permission guard
# ---------------------------------------------------------------------------
def test_slice1_current_view_targeting_and_trash_guard(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-t6-s1-", dir="/tmp") as tmp:
        home = Path(tmp).resolve()
        data = home / "state"
        lib_a = home / "lib_a"
        lib_b = home / "lib_b"
        lib_a.mkdir()
        lib_b.mkdir()

        scene_sim = _rich_scene(11, 512, 512)
        scene_other = _rich_scene(22, 512, 512)
        scene_prompt = _rich_scene(33, 512, 512)
        scene_trash = _rich_scene(44, 512, 512)

        # lib_b: foreign similar/same copy + foreign starred copy
        _save_nai_png(lib_b / "b_sim_same.png", scene_sim, "silver hair, starlight sky, lantern", seed=101, steps=28)
        _save_nai_png(lib_b / "b_starred_only.png", _rich_scene(55, 512, 512), "moonlit ocean, quiet harbor", seed=202, steps=28)

        # lib_a:
        # - a_sim_target.jpg: stripped copy of scene_sim (matches b_sim_same.png in Find Similar & Same Image)
        # - a_same_prompt.png: different scene, same positive prompt as b_sim_same.png
        # - a_comfy_noise.png: ComfyUI image matching stale main-grid filter source=comfyui
        # - a_ph_empty.png: NAI image with EMPTY prompt (matches saved d-empty & unsaved steps==4 rule)
        # - a_for_trash.png: will be soft-deleted into Trash
        _save_plain_jpg(lib_a / "a_sim_target.jpg", scene_sim.resize((384, 384), Image.Resampling.LANCZOS), quality=94)
        _save_nai_png(lib_a / "a_same_prompt.png", scene_prompt, "silver hair, starlight sky, lantern", seed=303, steps=24)
        _save_comfy_png(lib_a / "a_comfy_noise.png", scene_other, "unrelated_prior_filter_tag")
        _save_nai_png(lib_a / "a_ph_empty.png", _rich_scene(66, 512, 512), "", uc="", seed=404, steps=4)
        _save_nai_png(lib_a / "a_for_trash.png", scene_trash, "autumn leaves, warm breeze", seed=505, steps=28)

        env = {"KOKOMI_TEST_SKIP_VIEWER_LAUNCH": "1"}
        with backend(binary, home, data, env=env) as (_, url, runtime):
            # Disable ph_filter initially so a_ph_empty.png is visible when needed
            assert request(url, "/api/ph_switch", {"on": False})["ok"]
            items_b = _scan(url, lib_b)
            assert request(url, "/api/star", {"ids": [items_b["b_starred_only.png"]["id"]], "starred": True})["ok"]

            items_a = _scan(url, lib_a)
            assert request(url, "/api/star", {"ids": [items_a["a_comfy_noise.png"]["id"]], "starred": True})["ok"]

            # Wait for SimIndex + SameView across both libraries
            _wait_sim_and_same(url, min_sim_all=7, min_same_ver=1)

            # Soft-delete a_for_trash.png into Trash
            run_id = request(url, "/api/scan_status")["run_id"]
            assert request(url, "/api/delete_images", {"ids": [items_a["a_for_trash.png"]["id"]], "run_id": run_id})["ok"]

            # 1) Find Similar targeting fix: even with stale main-grid filters (source=comfyui, prompt=unrelated_prior_filter_tag),
            #    /api/count, /api/batch_export (copy), and /api/open_filtered_tiefsee MUST resolve strictly Find Similar hits!
            sim_target_id = items_a["a_sim_target.jpg"]["id"]
            sim_query = {
                "similar_to": sim_target_id,
                "similar_scope": "all",
                "similar_threshold": 85,
                # Stale prior main-grid filters that MUST be ignored in Find Similar view:
                "source": "comfyui",
                "prompt": "unrelated_prior_filter_tag",
            }
            q_sim = request(url, "/api/query", {**sim_query, "page_size": 50})
            sim_names = [it["name"] for it in q_sim["items"]]
            assert sim_names == ["a_sim_target.jpg", "b_sim_same.png"], sim_names

            cnt_sim = request(url, "/api/count", {**sim_query, "action": "copy"})
            assert cnt_sim["count"] == 2, cnt_sim
            assert cnt_sim["foreign_count"] == 1, cnt_sim
            assert cnt_sim.get("manifest_id", "").startswith("bm_"), cnt_sim
            assert isinstance(cnt_sim.get("library_scopes"), list) and len(cnt_sim["library_scopes"]) == 2, cnt_sim

            # Batch copy from Find Similar using manifest_id (NO checkboxes!)
            sim_copy_dir = home / "out_sim_copy"
            sim_copy_dir.mkdir()
            cp_sim = request(url, "/api/batch_export", {
                **sim_query,
                "mode": "copy",
                "target_dir": str(sim_copy_dir),
                "manifest_id": cnt_sim["manifest_id"],
            })
            assert cp_sim.get("ok") and cp_sim["ok_count"] == 2, cp_sim
            assert len(list(sim_copy_dir.iterdir())) == 2
            assert not any("a_comfy_noise" in p.name for p in sim_copy_dir.iterdir()), list(sim_copy_dir.iterdir())

            # Action-kind binding guard: a copy-bound manifest MUST be rejected by viewer/move with 409!
            st_ak, body_ak = _request_raw(url, "/api/open_filtered_tiefsee", {**sim_query, "manifest_id": cnt_sim["manifest_id"]})
            assert st_ak == 409 and body_ak.get("reason") == "action_kind_mismatch", (st_ak, body_ak)

            # External viewer queue from Find Similar (NO checkboxes!)
            cnt_sim_vq = request(url, "/api/count", {**sim_query, "action": "viewer"})
            assert cnt_sim_vq["count"] == 2 and cnt_sim_vq["manifest_id"], cnt_sim_vq
            vq_sim = request(url, "/api/open_filtered_tiefsee", {**sim_query, "manifest_id": cnt_sim_vq["manifest_id"]})
            assert vq_sim.get("ok") and vq_sim["total"] == 2, vq_sim
            vq_files = sorted(p.name for p in Path(vq_sim["queue_dir"]).iterdir())
            assert len(vq_files) == 2 and "a_sim_target" in vq_files[0] and "b_sim_same" in vq_files[1], vq_files

            # 2) Same Image view targeting (NO checkboxes, stale prior filter ignored)
            same_query = {"same_image_to": sim_target_id, "source": "comfyui", "prompt": "unrelated_prior_filter_tag"}
            cnt_same = request(url, "/api/count", {**same_query, "action": "copy"})
            assert cnt_same["count"] == 2 and cnt_same["foreign_count"] == 1 and cnt_same["manifest_id"], cnt_same
            same_copy_dir = home / "out_same_copy"
            same_copy_dir.mkdir()
            cp_same = request(url, "/api/batch_export", {
                **same_query, "mode": "copy", "target_dir": str(same_copy_dir), "manifest_id": cnt_same["manifest_id"],
            })
            assert cp_same.get("ok") and cp_same["ok_count"] == 2, cp_same

            # 3) Same Prompt view targeting (NO checkboxes)
            sp_id = items_a["a_same_prompt.png"]["id"]
            sp_query = {"same_prompt_to": sp_id, "source": "comfyui", "prompt": "unrelated_prior_filter_tag"}
            cnt_sp = request(url, "/api/count", {**sp_query, "action": "viewer"})
            assert cnt_sp["count"] == 2 and cnt_sp["manifest_id"], cnt_sp
            vq_sp = request(url, "/api/open_filtered_tiefsee", {**sp_query, "manifest_id": cnt_sp["manifest_id"]})
            assert vq_sp.get("ok") and vq_sp["total"] == 2, vq_sp

            # 4) Placeholder rule view targeting: BOTH saved rule ("d-empty") AND unsaved ad-hoc rule (steps <= 4)
            cnt_saved_ph = request(url, "/api/count", {"ph_rule": "d-empty", "source": "comfyui"})
            assert cnt_saved_ph["count"] == 1 and cnt_saved_ph["manifest_id"], cnt_saved_ph
            ph_unsaved = {
                "name": "low steps",
                "conditions": [
                    {"field": "source", "op": "eq", "value": "novelai"},
                    {"field": "steps", "op": "lt", "value": "5"},
                ],
            }
            cnt_unsaved_ph = request(url, "/api/count", {"ph_rule": ph_unsaved, "source": "comfyui"})
            assert cnt_unsaved_ph["count"] == 1 and cnt_unsaved_ph["manifest_id"], cnt_unsaved_ph
            ph_copy_dir = home / "out_ph_copy"
            ph_copy_dir.mkdir()
            cp_ph = request(url, "/api/batch_export", {
                "ph_rule": ph_unsaved, "mode": "copy", "target_dir": str(ph_copy_dir), "manifest_id": cnt_unsaved_ph["manifest_id"],
            })
            assert cp_ph.get("ok") and cp_ph["ok_count"] == 1, cp_ph
            assert [p.name for p in ph_copy_dir.iterdir()] == ["a_ph_empty.png"]

            # 5) Cross-library starred_only (star_scope="all") discloses foreign_count=1 and resolves both libraries
            star_query = {"starred_only": True, "star_scope": "all", "source": "all"}
            cnt_star = request(url, "/api/count", {**star_query, "action": "copy"})
            assert cnt_star["count"] == 2 and cnt_star["foreign_count"] == 1, cnt_star
            star_copy_dir = home / "out_star_copy"
            star_copy_dir.mkdir()
            cp_star = request(url, "/api/batch_export", {
                **star_query, "mode": "copy", "target_dir": str(star_copy_dir), "manifest_id": cnt_star["manifest_id"],
            })
            assert cp_star.get("ok") and cp_star["ok_count"] == 2, cp_star
            assert {p.name for p in star_copy_dir.iterdir()} == {"a_comfy_noise.png", "b_starred_only.png"}

            # 6) Explicit checkboxes act ONLY on checked items (never appending items from prior view filters!)
            only_id = items_a["a_comfy_noise.png"]["id"]
            chk_query = {"ids": [only_id], "similar_to": sim_target_id, "source": "novelai", "prompt": "silver hair"}
            cnt_chk = request(url, "/api/count", chk_query)
            assert cnt_chk["count"] == 1 and cnt_chk["foreign_count"] == 0, cnt_chk
            chk_copy_dir = home / "out_chk_copy"
            chk_copy_dir.mkdir()
            cp_chk = request(url, "/api/batch_export", {
                **chk_query, "mode": "copy", "target_dir": str(chk_copy_dir), "manifest_id": cnt_chk["manifest_id"],
            })
            assert cp_chk.get("ok") and cp_chk["ok_count"] == 1, cp_chk
            assert [p.name for p in chk_copy_dir.iterdir()] == ["a_comfy_noise.png"]

            # 7) Trash view permission guard: rejects batch move, batch copy-to-folder, and viewer queue with 400/409!
            trash_items = request(url, "/api/query", {"source": "trash", "page_size": 50})["items"]
            assert len(trash_items) == 1, trash_items
            trash_id = trash_items[0]["id"]
            trash_out = home / "out_trash_forbidden"
            trash_out.mkdir()

            st_mv, body_mv = _request_raw(url, "/api/batch_export", {
                "mode": "move", "source": "trash", "target_dir": str(trash_out),
            })
            assert st_mv in (400, 409) and body_mv.get("error") and not body_mv.get("ok"), (st_mv, body_mv)

            st_cp, body_cp = _request_raw(url, "/api/batch_export", {
                "mode": "copy", "source": "trash", "ids": [trash_id], "target_dir": str(trash_out),
            })
            assert st_cp in (400, 409) and body_cp.get("error") and not body_cp.get("ok"), (st_cp, body_cp)

            st_vq, body_vq = _request_raw(url, "/api/open_filtered_tiefsee", {
                "source": "trash", "ids": [trash_id],
            })
            assert st_vq in (400, 409) and body_vq.get("error") and not body_vq.get("ok"), (st_vq, body_vq)

            st_del, body_del = _request_raw(url, "/api/delete_images", {
                "source": "trash", "ids": [trash_id], "run_id": run_id,
            })
            assert st_del in (400, 409) and body_del.get("error") and not body_del.get("ok"), (st_del, body_del)

            assert list(trash_out.iterdir()) == []
            # Restore still works in Trash view
            assert request(url, "/api/trash/restore", {"ids": [trash_id], "run_id": run_id})["ok"]

            _assert_zero_errors(runtime / "运行日志.log")
    print("PASS Slice 1: current-view targeting (Find Similar/Same Image/Same Prompt/ph_rule/StarScope/ids) & Trash guard")


# ---------------------------------------------------------------------------
# Slice 2: Pre-flight 409 Conflict rejection (0 mutations) on:
#   (a) same-count drifted membership (disk delete+add AND star-attribute swap),
#   (b) same-size + same-mtime replaced-inode,
#   (c) in-place rewrite before pre-flight & symlink replacement,
#   (d) legacy expected_count drift without manifest_id
# ---------------------------------------------------------------------------
def test_slice2_preflight_409_drift_and_inode_rejection(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-t6-s2-", dir="/tmp") as tmp:
        home = Path(tmp).resolve()
        data = home / "state"
        lib = home / "lib"
        out_dir = home / "out"
        lib.mkdir()
        out_dir.mkdir()

        p_a = lib / "alpha.png"
        p_b = lib / "beta.png"
        p_c = lib / "gamma.png"
        _save_nai_png(p_a, _rich_scene(101, 256, 256), "alpha prompt, crystal lake")
        _save_nai_png(p_b, _rich_scene(102, 256, 256), "beta prompt, mountain ridge")
        _save_nai_png(p_c, _rich_scene(103, 256, 256), "gamma prompt, forest mist")

        env = {"KOKOMI_TEST_SKIP_VIEWER_LAUNCH": "1"}
        with backend(binary, home, data, env=env) as (_, url, runtime):
            items = _scan(url, lib)
            run_id = request(url, "/api/scan_status")["run_id"]

            # 2a) Same-count drifted membership via star swap while ALL files stay untouched on disk!
            assert request(url, "/api/star", {"ids": [items["alpha.png"]["id"], items["beta.png"]["id"]], "starred": True})["ok"]
            cnt_star = request(url, "/api/count", {"starred_only": True, "star_scope": "current", "source": "all"})
            assert cnt_star["count"] == 2 and cnt_star["manifest_id"], cnt_star

            # Unstar alpha, star gamma -> STILL count=2, and alpha/beta files are 100% untouched on disk!
            assert request(url, "/api/star", {"ids": [items["alpha.png"]["id"]], "starred": False})["ok"]
            assert request(url, "/api/star", {"ids": [items["gamma.png"]["id"]], "starred": True})["ok"]

            for route, payload in [
                ("/api/batch_export", {"mode": "copy", "target_dir": str(out_dir), "manifest_id": cnt_star["manifest_id"]}),
                ("/api/batch_export", {"mode": "move", "target_dir": str(out_dir), "manifest_id": cnt_star["manifest_id"]}),
                ("/api/open_filtered_tiefsee", {"manifest_id": cnt_star["manifest_id"]}),
                ("/api/delete_images", {"manifest_id": cnt_star["manifest_id"], "run_id": run_id}),
            ]:
                st, body = _request_raw(url, route, payload)
                assert st == 409, (route, payload, st, body)
                assert list(out_dir.iterdir()) == [], list(out_dir.iterdir())
            assert p_a.exists() and p_b.exists() and p_c.exists()
            assert request(url, "/api/query", {"source": "trash"})["total"] == 0

            # 2b) Same-count drifted membership via disk removal + addition (count still 3!)
            cnt_all = request(url, "/api/count", {"source": "all"})
            assert cnt_all["count"] == 3, cnt_all
            p_c.unlink()
            p_d = lib / "delta.png"
            _save_nai_png(p_d, _rich_scene(104, 256, 256), "delta prompt, desert dusk")
            items2 = _scan(url, lib)
            assert len(items2) == 3

            for mode in ("copy", "move"):
                st, body = _request_raw(url, "/api/batch_export", {
                    "mode": mode, "target_dir": str(out_dir), "manifest_id": cnt_all["manifest_id"],
                })
                assert st == 409, (mode, st, body)
                assert list(out_dir.iterdir()) == []
            assert p_a.exists() and p_b.exists() and p_d.exists()

            # 2c) Same-size + same-mtime replaced-inode (exact byte length AND exact st_mtime_ns preserved!)
            cnt_inode = request(url, "/api/count", {"ids": [items2["alpha.png"]["id"], items2["beta.png"]["id"]]})
            assert cnt_inode["count"] == 2, cnt_inode

            orig_stat = p_a.stat()
            orig_bytes = p_a.read_bytes()
            # Flip trailing bytes keeping EXACT same size, write to new inode via unlink+create, restore exact mtime!
            flipped = orig_bytes[:-8] + bytes((b ^ 0xFF) for b in orig_bytes[-8:])
            assert len(flipped) == len(orig_bytes)
            p_a.unlink()
            p_a.write_bytes(flipped)
            os.utime(p_a, ns=(orig_stat.st_atime_ns, orig_stat.st_mtime_ns))
            new_stat = p_a.stat()
            assert new_stat.st_size == orig_stat.st_size
            assert new_stat.st_mtime_ns == orig_stat.st_mtime_ns
            assert new_stat.st_ino != orig_stat.st_ino, "Expected new inode after unlink+recreate"

            for route, payload in [
                ("/api/batch_export", {"mode": "copy", "target_dir": str(out_dir), "manifest_id": cnt_inode["manifest_id"]}),
                ("/api/batch_export", {"mode": "move", "target_dir": str(out_dir), "manifest_id": cnt_inode["manifest_id"]}),
                ("/api/open_filtered_tiefsee", {"manifest_id": cnt_inode["manifest_id"]}),
                ("/api/delete_images", {"manifest_id": cnt_inode["manifest_id"], "run_id": run_id}),
            ]:
                st, body = _request_raw(url, route, payload)
                assert st == 409, (route, st, body)
                assert list(out_dir.iterdir()) == []
            assert p_a.read_bytes() == flipped and p_b.exists()
            assert request(url, "/api/query", {"source": "trash"})["total"] == 0

            # 2d) In-place rewrite (same inode!) & symlink replacement before pre-flight -> 409 Conflict!
            items3 = _scan(url, lib)
            cnt_inplace = request(url, "/api/count", {"ids": [items3["beta.png"]["id"]]})
            with open(p_b, "r+b") as f:
                f.seek(0, os.SEEK_END)
                f.write(b"INPLACE_APPEND")
            st_ip, body_ip = _request_raw(url, "/api/batch_export", {
                "mode": "copy", "target_dir": str(out_dir), "manifest_id": cnt_inplace["manifest_id"],
            })
            assert st_ip == 409 and list(out_dir.iterdir()) == [], (st_ip, body_ip)

            cnt_sym = request(url, "/api/count", {"ids": [items3["delta.png"]["id"]]})
            victim = home / "outside_victim.png"
            victim.write_bytes(b"SECRET_VICTIM")
            p_d.unlink()
            p_d.symlink_to(victim)
            st_sym, body_sym = _request_raw(url, "/api/batch_export", {
                "mode": "move", "target_dir": str(out_dir), "manifest_id": cnt_sym["manifest_id"],
            })
            assert st_sym == 409 and list(out_dir.iterdir()) == [], (st_sym, body_sym)
            assert victim.exists() and victim.read_bytes() == b"SECRET_VICTIM"

            # 2e) Legacy expected_count without manifest_id -> 409 Conflict with count_changed=True and 0 mutations!
            st_leg, body_leg = _request_raw(url, "/api/batch_export", {
                "mode": "copy", "source": "all", "target_dir": str(out_dir), "expected_count": 99,
            })
            assert st_leg == 409 and body_leg.get("count_changed") is True and list(out_dir.iterdir()) == [], (st_leg, body_leg)

            _assert_zero_errors(runtime / "运行日志.log")
    print("PASS Slice 2: pre-flight 409 on same-count drift, preserved-mtime replaced-inode, in-place rewrite, symlink, & legacy expected_count")


# ---------------------------------------------------------------------------
# Slice 3: Zero-reopen carried-FD copy (direct src_fd, twin-substituted twin_fd,
#          Tomato restored metadata-preserving PNG) & post-read in-place rewrite
# ---------------------------------------------------------------------------
def test_slice3_carried_fd_copy_twin_tomato_and_inplace_rewrite(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-t6-s3-", dir="/tmp") as tmp:
        home = Path(tmp).resolve()
        data = home / "state"
        lib_a = home / "lib_a"
        lib_b = home / "lib_b"
        lib_a.mkdir()
        lib_b.mkdir()

        scene_direct = _rich_scene(201, 256, 256)
        scene_twin = _rich_scene(202, 512, 512)
        scene_tomato = _rich_scene(203, 512, 512)
        scene_inplace = _rich_scene(204, 256, 256)
        scene_evil = _rich_scene(205, 256, 256)

        direct_src = lib_a / "direct_orig.png"
        _save_nai_png(direct_src, scene_direct, "original direct prompt, sapphire tower")
        direct_orig_bytes = direct_src.read_bytes()

        donor_twin = lib_b / "donor_meta.png"
        _save_nai_png(donor_twin, scene_twin, "celestial archive, golden astrolabe", seed=777, steps=28)
        donor_orig_bytes = donor_twin.read_bytes()

        stripped_copy = lib_a / "stripped_copy.jpg"
        _save_plain_jpg(stripped_copy, scene_twin.resize((384, 384), Image.Resampling.LANCZOS), quality=94)

        tomato_src = lib_a / "tomato_scrambled.png"
        scrambled_im = scramble_square(scene_tomato)
        _save_nai_png(tomato_src, scrambled_im, "tomato embedded prompt, crimson petals", seed=888, steps=28)

        inplace_src = lib_a / "inplace_target.png"
        _save_nai_png(inplace_src, scene_inplace, "inplace check prompt, azure coast")

        replacement_file = home / "evil_replacement.png"
        _save_nai_png(replacement_file, scene_evil, "EVIL_SWAPPED_REPLACEMENT")
        evil_bytes = replacement_file.read_bytes()

        after_preflight_hook = home / "hook_after_preflight.json"
        after_read_hook = home / "hook_after_read.json"

        env = {
            "KOKOMI_TEST_SKIP_VIEWER_LAUNCH": "1",
            "KOKOMI_TEST_BATCH_AFTER_PREFLIGHT_HOOK": str(after_preflight_hook),
            "KOKOMI_TEST_BATCH_AFTER_READ_HOOK": str(after_read_hook),
        }
        with backend(binary, home, data, env=env) as (_, url, runtime):
            assert request(url, "/api/ph_switch", {"on": False})["ok"]
            _scan(url, lib_b)
            items_a = _scan(url, lib_a)
            _wait_sim_and_same(url, min_sim_all=5, min_same_ver=1)

            # Confirm tomato_scrambled.png is marked as Tomato
            tom_id = items_a["tomato_scrambled.png"]["id"]
            assert request(url, "/api/tomato_mark", {"id": tom_id, "tomato": True})["ok"]

            # 3a) Post-preflight path swap on direct copy (src_fd carried without reopen!)
            cnt_dir = request(url, "/api/count", {"ids": [items_a["direct_orig.png"]["id"]], "action": "copy"})
            assert cnt_dir["count"] == 1 and cnt_dir["manifest_id"], cnt_dir
            out_3a = home / "out_3a"
            out_3a.mkdir()
            after_preflight_hook.write_text(json.dumps({
                "op": "swap_file",
                "target_path": str(direct_src),
                "replacement_path": str(replacement_file),
                "once": True,
            }), encoding="utf-8")
            res_3a = request(url, "/api/batch_export", {
                "mode": "copy", "target_dir": str(out_3a), "manifest_id": cnt_dir["manifest_id"],
            })
            assert res_3a.get("ok") and res_3a["ok_count"] == 1, res_3a
            assert not after_preflight_hook.exists(), "Expected after_preflight hook to have fired once"
            copied_3a = out_3a / "direct_orig.png"
            assert copied_3a.exists()
            assert copied_3a.read_bytes() == direct_orig_bytes, "Carried src_fd MUST copy original verified bytes, NEVER swapped replacement!"
            assert direct_src.read_bytes() == evil_bytes, "Replacement file at original path must remain untouched"

            # 3b) Post-preflight path swap on twin-substituted copy (twin_fd carried without reopen!)
            stripped_id = items_a["stripped_copy.jpg"]["id"]
            cnt_twin = request(url, "/api/count", {"ids": [stripped_id], "action": "copy"})
            assert cnt_twin["count"] == 1 and cnt_twin["manifest_id"], cnt_twin
            out_3b = home / "out_3b"
            out_3b.mkdir()
            after_preflight_hook.write_text(json.dumps({
                "op": "swap_file",
                "target_path": str(donor_twin),
                "replacement_path": str(replacement_file),
                "once": True,
            }), encoding="utf-8")
            res_3b = request(url, "/api/batch_export", {
                "mode": "copy", "target_dir": str(out_3b), "manifest_id": cnt_twin["manifest_id"],
            })
            assert res_3b.get("ok") and res_3b["ok_count"] == 1, res_3b
            assert not after_preflight_hook.exists(), "Expected twin swap hook to have fired once"
            assert len(res_3b.get("succeeded", [])) == 1 and res_3b["succeeded"][0].get("twin_used") is True, res_3b
            copied_files_3b = list(out_3b.iterdir())
            assert len(copied_files_3b) == 1, copied_files_3b
            copied_3b = copied_files_3b[0]
            assert copied_3b.suffix.lower() == ".png", copied_3b
            assert copied_3b.read_bytes() == donor_orig_bytes, "Carried twin_fd MUST copy original verified twin bytes, NEVER swapped replacement!"
            with Image.open(copied_3b) as im_3b:
                assert "celestial archive, golden astrolabe" in im_3b.info.get("Description", ""), im_3b.info
            assert donor_twin.read_bytes() == evil_bytes, "Swapped replacement at twin path must remain untouched"

            # 3c) Tomato restored copy via carried read_fd (metadata-preserving restored PNG!)
            cnt_tom = request(url, "/api/count", {"ids": [tom_id], "action": "copy"})
            assert cnt_tom["count"] == 1 and cnt_tom["manifest_id"], cnt_tom
            out_3c = home / "out_3c"
            out_3c.mkdir()
            res_3c = request(url, "/api/batch_export", {
                "mode": "copy", "target_dir": str(out_3c), "manifest_id": cnt_tom["manifest_id"],
            })
            assert res_3c.get("ok") and res_3c["ok_count"] == 1, res_3c
            copied_3c_list = list(out_3c.iterdir())
            assert len(copied_3c_list) == 1, copied_3c_list
            copied_3c = copied_3c_list[0]
            assert copied_3c.suffix.lower() == ".png", copied_3c
            with Image.open(copied_3c) as im_3c:
                assert "tomato embedded prompt, crimson petals" in im_3c.info.get("Description", ""), im_3c.info
                # Verify pixels match unscrambled scene_tomato (not scrambled_im!)
                assert list(im_3c.convert("RGB").getdata())[:200] == list(scene_tomato.getdata())[:200]

            # 3d) In-place content rewrite during copy read -> post-read fstat(read_fd) catches it,
            #     discards temp file, leaves out_3d empty, and reports skipped_drifted!
            cnt_ip = request(url, "/api/count", {"ids": [items_a["inplace_target.png"]["id"]], "action": "copy"})
            assert cnt_ip["count"] == 1 and cnt_ip["manifest_id"], cnt_ip
            out_3d = home / "out_3d"
            out_3d.mkdir()
            after_read_hook.write_text(json.dumps({
                "op": "rewrite_in_place",
                "target_path": str(inplace_src),
                "append_hex": "5245575249544544",
                "bump_mtime": True,
                "once": True,
            }), encoding="utf-8")
            res_3d = request(url, "/api/batch_export", {
                "mode": "copy", "target_dir": str(out_3d), "manifest_id": cnt_ip["manifest_id"],
            })
            assert res_3d.get("ok") is True, res_3d
            assert not after_read_hook.exists(), "Expected after_read hook to have fired once"
            assert res_3d["ok_count"] == 0, res_3d
            assert len(res_3d.get("skipped_drifted", [])) == 1, res_3d
            assert list(out_3d.iterdir()) == [], f"Expected 0 files (no leaked temp or corrupt copy): {list(out_3d.iterdir())}"

            _assert_zero_errors(runtime / "运行日志.log")
    print("PASS Slice 3: carried-FD copy (direct src_fd, twin_fd, Tomato restored PNG) & post-read in-place rewrite detection")


# ---------------------------------------------------------------------------
# Slice 4: Fd-bound Move (same-volume 0700 staging + rollback, cross-volume
#          verified stream + staged unlink), strict twin boundary on Move &
#          Delete (remote twin NEVER touched), & foreign Move scope disclosure
# ---------------------------------------------------------------------------
def test_slice4_fd_move_staging_cross_volume_and_strict_twin_boundary(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-t6-s4-", dir="/tmp") as tmp:
        home = Path(tmp).resolve()
        data = home / "state"
        lib_a = home / "lib_a"
        lib_b = home / "lib_b"
        lib_a.mkdir()
        lib_b.mkdir()

        scene_twin = _rich_scene(301, 512, 512)
        scene_swap = _rich_scene(302, 256, 256)
        scene_sym = _rich_scene(303, 256, 256)
        scene_xvol = _rich_scene(304, 256, 256)
        scene_xvol_rw = _rich_scene(305, 256, 256)
        scene_xvol_sw = _rich_scene(306, 256, 256)
        scene_foreign = _rich_scene(307, 512, 512)

        # Remote twin in lib_b (MUST NEVER be moved or deleted when lib_a copies are moved/deleted!)
        remote_twin = lib_b / "remote_twin.png"
        _save_nai_png(remote_twin, scene_twin, "untouchable remote twin prompt, emerald citadel", seed=901, steps=28)
        twin_orig_stat = remote_twin.stat()
        twin_orig_bytes = remote_twin.read_bytes()

        # Foreign image in lib_b similar to lib_a/anchor_for_foreign.jpg
        foreign_target = lib_b / "foreign_move_me.png"
        _save_nai_png(foreign_target, scene_foreign, "foreign move prompt, northern aurora", seed=902, steps=28)
        foreign_orig_bytes = foreign_target.read_bytes()

        # lib_a fixtures
        stripped_move = lib_a / "stripped_move.jpg"
        _save_plain_jpg(stripped_move, scene_twin.resize((384, 384), Image.Resampling.LANCZOS), quality=94)
        stripped_move_bytes = stripped_move.read_bytes()

        stripped_del = lib_a / "stripped_del.jpg"
        _save_plain_jpg(stripped_del, scene_twin.resize((320, 320), Image.Resampling.LANCZOS), quality=93)

        anchor_foreign = lib_a / "anchor_for_foreign.jpg"
        _save_plain_jpg(anchor_foreign, scene_foreign.resize((384, 384), Image.Resampling.LANCZOS), quality=94)

        move_swap = lib_a / "move_swap.png"
        _save_nai_png(move_swap, scene_swap, "swap before stage test")
        move_sym = lib_a / "move_sym.png"
        _save_nai_png(move_sym, scene_sym, "symlink swap before stage test")

        replacement_file = home / "evil_rep.png"
        _save_nai_png(replacement_file, _rich_scene(308, 256, 256), "EVIL_MOVE_REPLACEMENT")
        evil_bytes = replacement_file.read_bytes()

        outside_victim = home / "outside_victim_move.png"
        outside_victim.write_bytes(b"DO_NOT_MOVE_VICTIM")

        after_preflight_hook = home / "hook_s4_preflight.json"
        after_read_hook = home / "hook_s4_read.json"

        env = {
            "KOKOMI_TEST_SKIP_VIEWER_LAUNCH": "1",
            "KOKOMI_TEST_BATCH_AFTER_PREFLIGHT_HOOK": str(after_preflight_hook),
            "KOKOMI_TEST_BATCH_AFTER_READ_HOOK": str(after_read_hook),
        }
        with backend(binary, home, data, env=env) as (_, url, runtime):
            assert request(url, "/api/ph_switch", {"on": False})["ok"]
            _scan(url, lib_b)
            items_a = _scan(url, lib_a)
            _wait_sim_and_same(url, min_sim_all=7, min_same_ver=1)
            run_id = request(url, "/api/scan_status")["run_id"]

            # 4a) Same-volume Move post-preflight path swap -> staged 4-tuple check rolls back replacement!
            cnt_sw = request(url, "/api/count", {"ids": [items_a["move_swap.png"]["id"]], "action": "move"})
            out_4a = home / "out_4a"
            out_4a.mkdir()
            after_preflight_hook.write_text(json.dumps({
                "op": "swap_file", "target_path": str(move_swap), "replacement_path": str(replacement_file), "once": True,
            }), encoding="utf-8")
            res_4a = request(url, "/api/batch_export", {
                "mode": "move", "target_dir": str(out_4a), "manifest_id": cnt_sw["manifest_id"],
            })
            assert res_4a.get("ok") is True and res_4a["ok_count"] == 0, res_4a
            assert len(res_4a.get("skipped_drifted", [])) == 1, res_4a
            assert list(out_4a.iterdir()) == [], list(out_4a.iterdir())
            assert move_swap.exists() and move_swap.read_bytes() == evil_bytes, "Replacement MUST be rolled back untouched!"
            assert not any(p.name.startswith(".kokomi-purge-stage-") for p in lib_a.iterdir())

            # 4b) Same-volume Move post-preflight symlink swap -> ELOOP rolls back symlink, victim untouched!
            cnt_sym = request(url, "/api/count", {"ids": [items_a["move_sym.png"]["id"]], "action": "move"})
            out_4b = home / "out_4b"
            out_4b.mkdir()
            after_preflight_hook.write_text(json.dumps({
                "op": "swap_symlink", "target_path": str(move_sym), "link_target": str(outside_victim), "once": True,
            }), encoding="utf-8")
            res_4b = request(url, "/api/batch_export", {
                "mode": "move", "target_dir": str(out_4b), "manifest_id": cnt_sym["manifest_id"],
            })
            assert res_4b.get("ok") is True and res_4b["ok_count"] == 0, res_4b
            assert len(res_4b.get("skipped_drifted", [])) == 1, res_4b
            assert list(out_4b.iterdir()) == [], list(out_4b.iterdir())
            assert move_sym.is_symlink() and outside_victim.exists() and outside_victim.read_bytes() == b"DO_NOT_MOVE_VICTIM"

            # 4d) Strict Twin Boundary Proof: Move & Delete on stripped copies NEVER touch remote_twin.png in lib_b!
            cnt_tm = request(url, "/api/count", {"ids": [items_a["stripped_move.jpg"]["id"]], "action": "move"})
            out_twin_mv = home / "out_twin_mv"
            out_twin_mv.mkdir()
            res_tm = request(url, "/api/batch_export", {
                "mode": "move", "target_dir": str(out_twin_mv), "manifest_id": cnt_tm["manifest_id"],
            })
            assert res_tm.get("ok") is True and res_tm["ok_count"] == 1, res_tm
            assert not stripped_move.exists()
            moved_jpg = out_twin_mv / "stripped_move.jpg"
            assert moved_jpg.exists() and moved_jpg.read_bytes() == stripped_move_bytes
            # Verify remote_twin in lib_b is 100% untouched!
            st_after_mv = remote_twin.stat()
            assert (st_after_mv.st_dev, st_after_mv.st_ino, st_after_mv.st_mtime_ns, st_after_mv.st_size) == (
                twin_orig_stat.st_dev, twin_orig_stat.st_ino, twin_orig_stat.st_mtime_ns, twin_orig_stat.st_size
            )
            assert remote_twin.read_bytes() == twin_orig_bytes

            # Batch Delete via manifest_id on stripped_del.jpg -> remote_twin.png stays un-trashed & untouched!
            cnt_td = request(url, "/api/count", {"ids": [items_a["stripped_del.jpg"]["id"]], "action": "delete"})
            assert cnt_td["count"] == 1 and cnt_td["physical_count"] == 1, cnt_td
            res_td = request(url, "/api/delete_images", {"manifest_id": cnt_td["manifest_id"], "run_id": run_id})
            assert res_td.get("ok") is True and res_td["ok_count"] == 1 and res_td["files"] == 1, res_td
            st_after_del = remote_twin.stat()
            assert (st_after_del.st_dev, st_after_del.st_ino, st_after_del.st_mtime_ns, st_after_del.st_size) == (
                twin_orig_stat.st_dev, twin_orig_stat.st_ino, twin_orig_stat.st_mtime_ns, twin_orig_stat.st_size
            )
            assert request(url, "/api/query", {"source": "trash"})["total"] == 1

            # Foreign Move scope disclosure: moving foreign_move_me.png via similar_to
            q_for = request(url, "/api/query", {"similar_to": items_a["anchor_for_foreign.jpg"]["id"], "similar_scope": "all"})
            for_item = next(it for it in q_for["items"] if it["name"] == "foreign_move_me.png")
            out_for = home / "out_foreign"
            out_for.mkdir()
            # Without manifest_id and without confirm_foreign_scope -> 409 disclosing foreign_count & library_scopes!
            st_f409, body_f409 = _request_raw(url, "/api/batch_export", {
                "mode": "move", "ids": [for_item["id"]], "target_dir": str(out_for),
            })
            assert st_f409 == 409 and body_f409.get("foreign_scope_confirmation_required") is True, (st_f409, body_f409)
            assert body_f409.get("foreign_count") == 1 and foreign_target.exists() and list(out_for.iterdir()) == []

            # With disclosed manifest_id from /api/count -> succeeds cleanly and updates lib_b SQLite projection!
            cnt_for = request(url, "/api/count", {"ids": [for_item["id"]], "action": "move"})
            assert cnt_for["foreign_count"] == 1 and len(cnt_for["library_scopes"]) == 1, cnt_for
            res_for = request(url, "/api/batch_export", {
                "mode": "move", "target_dir": str(out_for), "manifest_id": cnt_for["manifest_id"],
            })
            assert res_for.get("ok") is True and res_for["ok_count"] == 1, res_for
            assert not foreign_target.exists() and (out_for / "foreign_move_me.png").read_bytes() == foreign_orig_bytes
            # Switch back to lib_b and confirm foreign_move_me.png is gone while remote_twin.png is still visible!
            items_b_after = _scan(url, lib_b)
            assert "remote_twin.png" in items_b_after and "foreign_move_me.png" not in items_b_after, items_b_after.keys()

            _assert_zero_errors(runtime / "运行日志.log")

        # 4c) Cross-volume Move path (KOKOMI_TEST_BATCH_FORCE_CROSS_VOLUME=1)
        lib_x = home / "lib_xvol"
        lib_x.mkdir()
        p_xok = lib_x / "xvol_ok.png"
        p_xrw = lib_x / "xvol_rewrite.png"
        p_xsw = lib_x / "xvol_swap.png"
        _save_nai_png(p_xok, scene_xvol, "cross volume clean move")
        _save_nai_png(p_xrw, scene_xvol_rw, "cross volume rewrite during read")
        _save_nai_png(p_xsw, scene_xvol_sw, "cross volume swap after preflight")
        xok_bytes = p_xok.read_bytes()
        xok_mtime_ns = p_xok.stat().st_mtime_ns
        env_x = {**env, "KOKOMI_TEST_BATCH_FORCE_CROSS_VOLUME": "1"}
        with backend(binary, home, home / "state_xvol", env=env_x) as (_, urlx, runtime_x):
            items_x = _scan(urlx, lib_x)
            out_x = home / "out_xvol"
            out_x.mkdir()

            # Clean cross-volume move
            cnt_xok = request(urlx, "/api/count", {"ids": [items_x["xvol_ok.png"]["id"]], "action": "move"})
            res_xok = request(urlx, "/api/batch_export", {
                "mode": "move", "target_dir": str(out_x), "manifest_id": cnt_xok["manifest_id"],
            })
            assert res_xok.get("ok") is True and res_xok["ok_count"] == 1 and res_xok["can_undo"] is True, res_xok
            assert not p_xok.exists()
            dst_xok = out_x / "xvol_ok.png"
            assert dst_xok.exists() and dst_xok.read_bytes() == xok_bytes
            assert abs(dst_xok.stat().st_mtime_ns - xok_mtime_ns) < 1_000_000

            # In-place rewrite during cross-volume move read -> temp discarded, source untouched, skipped_drifted!
            out_xrw = home / "out_xvol_rw"
            out_xrw.mkdir()
            cnt_xrw = request(urlx, "/api/count", {"ids": [items_x["xvol_rewrite.png"]["id"]], "action": "move"})
            after_read_hook.write_text(json.dumps({
                "op": "rewrite_in_place", "target_path": str(p_xrw), "append_hex": "deadbeef", "bump_mtime": True, "once": True,
            }), encoding="utf-8")
            res_xrw = request(urlx, "/api/batch_export", {
                "mode": "move", "target_dir": str(out_xrw), "manifest_id": cnt_xrw["manifest_id"],
            })
            assert res_xrw.get("ok") is True and res_xrw["ok_count"] == 0 and len(res_xrw.get("skipped_drifted", [])) == 1, res_xrw
            assert p_xrw.exists() and list(out_xrw.iterdir()) == []

            # Post-preflight path swap during cross-volume move -> source staged unlink catches swap, rolls back, cleans dest!
            out_xsw = home / "out_xvol_sw"
            out_xsw.mkdir()
            cnt_xsw = request(urlx, "/api/count", {"ids": [items_x["xvol_swap.png"]["id"]], "action": "move"})
            after_preflight_hook.write_text(json.dumps({
                "op": "swap_file", "target_path": str(p_xsw), "replacement_path": str(replacement_file), "once": True,
            }), encoding="utf-8")
            res_xsw = request(urlx, "/api/batch_export", {
                "mode": "move", "target_dir": str(out_xsw), "manifest_id": cnt_xsw["manifest_id"],
            })
            assert res_xsw.get("ok") is True and res_xsw["ok_count"] == 0 and len(res_xsw.get("skipped_drifted", [])) == 1, res_xsw
            assert p_xsw.exists() and p_xsw.read_bytes() == evil_bytes
            assert list(out_xsw.iterdir()) == []

            _assert_zero_errors(runtime_x / "运行日志.log")
    print("PASS Slice 4: fd-bound Move (same-volume staging, cross-volume verified unlink), strict twin boundary, & foreign scope guard")


# ---------------------------------------------------------------------------
# Slice 5: Large batch (>64 files, 70 files) bounded verified-FD chunked
#          execution & mid-batch drift structured reporting (Copy & Move)
# ---------------------------------------------------------------------------
def test_slice5_large_batch_chunked_execution_and_mid_batch_drift(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-t6-s5-", dir="/tmp") as tmp:
        home = Path(tmp).resolve()
        data = home / "state"
        lib_cp = home / "lib_70_copy"
        lib_mv = home / "lib_70_move"
        lib_cp.mkdir()
        lib_mv.mkdir()

        # Generate 70 tiny distinct PNG files quickly (> 64 direct carry threshold!)
        base_img = Image.new("RGB", (32, 32), (40, 120, 200))
        expected_cp_bytes = {}
        expected_mv_bytes = {}
        for i in range(70):
            name = f"item_{i:03d}.png"
            im = base_img.copy()
            im.putpixel((i % 32, (i * 3) % 32), ((i * 17) % 256, (i * 41) % 256, (i * 73) % 256))
            info = _nai_info(f"chunk item {i:03d}, starlight meadow", seed=1000 + i, steps=28, width=32, height=32)
            p1 = lib_cp / name
            p2 = lib_mv / name
            im.save(p1, format="PNG", pnginfo=info)
            im.save(p2, format="PNG", pnginfo=info)
            # Explicit ordered mtimes so sort=old puts item_000..item_069 in deterministic order!
            ts = 1700100000 + i * 10
            os.utime(p1, (ts, ts))
            os.utime(p2, (ts, ts))
            expected_cp_bytes[name] = p1.read_bytes()
            expected_mv_bytes[name] = p2.read_bytes()

        replacement = home / "chunk_replacement.png"
        base_img.save(replacement, format="PNG", pnginfo=_nai_info("DRIFTED_CHUNK_REPLACEMENT", width=32, height=32))
        rep_bytes = replacement.read_bytes()

        before_chunk_hook = home / "hook_before_chunk.json"
        env = {
            "KOKOMI_TEST_SKIP_VIEWER_LAUNCH": "1",
            "KOKOMI_TEST_BATCH_BEFORE_CHUNK_HOOK": str(before_chunk_hook),
        }
        with backend(binary, home, data, env=env) as (_, url, runtime):
            assert request(url, "/api/ph_switch", {"on": False})["ok"]

            # 5a) 70-file Copy: chunk 0 succeeds; right before chunk 1 opens, item_040.png is replaced!
            _scan(url, lib_cp)
            cnt_cp = request(url, "/api/count", {"source": "all", "sort": "old", "action": "copy"})
            assert cnt_cp["count"] == 70 and cnt_cp["manifest_id"], cnt_cp

            target_40_cp = lib_cp / "item_040.png"
            before_chunk_hook.write_text(json.dumps({
                "chunk_index": 1,
                "op": "swap_file",
                "target_path": str(target_40_cp),
                "replacement_path": str(replacement),
                "once": True,
            }), encoding="utf-8")

            out_cp = home / "out_70_copy"
            out_cp.mkdir()
            res_cp = request(url, "/api/batch_export", {
                "mode": "copy", "target_dir": str(out_cp), "manifest_id": cnt_cp["manifest_id"],
            }, timeout=30)
            assert res_cp.get("ok") is True, res_cp
            assert not before_chunk_hook.exists(), "Expected chunk_index=1 hook to have fired"
            assert res_cp["ok_count"] == 69 and res_cp["drifted_count"] == 1 and res_cp["fail_count"] == 0, res_cp
            assert len(res_cp["succeeded"]) == 69 and len(res_cp["skipped_drifted"]) == 1 and len(res_cp["failed"]) == 0
            assert Path(res_cp["skipped_drifted"][0]["path"]).name == "item_040.png", res_cp["skipped_drifted"]
            assert not (out_cp / "item_040.png").exists(), "Drifted chunk item MUST NOT be copied!"
            assert target_40_cp.read_bytes() == rep_bytes
            assert len(list(out_cp.iterdir())) == 69
            for i in range(70):
                if i == 40:
                    continue
                nm = f"item_{i:03d}.png"
                assert (out_cp / nm).read_bytes() == expected_cp_bytes[nm], nm

            # 5b) 70-file Move: chunk 0 succeeds; right before chunk 1 opens, item_040.png is replaced!
            _scan(url, lib_mv)
            cnt_mv = request(url, "/api/count", {"source": "all", "sort": "old", "action": "move"})
            assert cnt_mv["count"] == 70 and cnt_mv["manifest_id"], cnt_mv

            target_40_mv = lib_mv / "item_040.png"
            before_chunk_hook.write_text(json.dumps({
                "chunk_index": 1,
                "op": "swap_file",
                "target_path": str(target_40_mv),
                "replacement_path": str(replacement),
                "once": True,
            }), encoding="utf-8")

            out_mv = home / "out_70_move"
            out_mv.mkdir()
            res_mv = request(url, "/api/batch_export", {
                "mode": "move", "target_dir": str(out_mv), "manifest_id": cnt_mv["manifest_id"],
            }, timeout=30)
            assert res_mv.get("ok") is True, res_mv
            assert not before_chunk_hook.exists(), "Expected chunk_index=1 move hook to have fired"
            assert res_mv["ok_count"] == 69 and res_mv["drifted_count"] == 1 and res_mv["fail_count"] == 0, res_mv
            assert len(res_mv["succeeded"]) == 69 and len(res_mv["skipped_drifted"]) == 1 and len(res_mv["failed"]) == 0
            assert Path(res_mv["skipped_drifted"][0]["path"]).name == "item_040.png", res_mv["skipped_drifted"]
            assert not (out_mv / "item_040.png").exists(), "Drifted chunk item MUST NOT be moved!"
            assert target_40_mv.exists() and target_40_mv.read_bytes() == rep_bytes, "Replacement must remain untouched at original path!"
            assert len(list(out_mv.iterdir())) == 69
            for i in range(70):
                if i == 40:
                    continue
                nm = f"item_{i:03d}.png"
                assert not (lib_mv / nm).exists() and (out_mv / nm).read_bytes() == expected_mv_bytes[nm], nm

            _assert_zero_errors(runtime / "运行日志.log")
    print("PASS Slice 5: >64-file (70) chunked verified-FD Copy & Move with mid-batch drift structured outcomes")


# ---------------------------------------------------------------------------
# Slice 6: Collapsed stacks contract (Copy same_one & Viewer stack dedup vs
#          Move/Delete requiring explicit expansion or explicit confirmation)
# ---------------------------------------------------------------------------
def test_slice6_collapsed_stacks_contract(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-t6-s6-", dir="/tmp") as tmp:
        home = Path(tmp).resolve()
        data = home / "state"
        lib = home / "lib_stack"
        lib.mkdir()

        scene_a = _rich_scene(401, 512, 512)
        scene_b = _rich_scene(402, 512, 512)

        p_orig = lib / "a_orig_meta.png"
        p_mid = lib / "a_mid_copy.jpg"
        p_top = lib / "a_top_newest.jpg"
        p_solo = lib / "b_solo.png"
        _save_nai_png(p_orig, scene_a, "stacked scene prompt, glass greenhouse", seed=41, steps=28)
        _save_plain_jpg(p_mid, scene_a.resize((384, 384), Image.Resampling.LANCZOS), quality=93)
        _save_plain_jpg(p_top, scene_a.resize((448, 448), Image.Resampling.LANCZOS), quality=95)
        _save_nai_png(p_solo, scene_b, "solo scene prompt, midnight lighthouse", seed=42, steps=28)

        os.utime(p_orig, (1700200100, 1700200100))
        os.utime(p_mid, (1700200200, 1700200200))
        os.utime(p_top, (1700200300, 1700200300))
        os.utime(p_solo, (1700200400, 1700200400))

        env = {"KOKOMI_TEST_SKIP_VIEWER_LAUNCH": "1"}
        with backend(binary, home, data, env=env) as (_, url, runtime):
            assert request(url, "/api/ph_switch", {"on": False})["ok"]
            items = _scan(url, lib)
            _wait_sim_and_same(url, min_sim_all=4, min_same_ver=1)
            run_id = request(url, "/api/scan_status")["run_id"]

            # Inspect stacked query to obtain stack_key
            q_stack = request(url, "/api/query", {"source": "all", "stack": True, "page_size": 50})
            assert q_stack["total"] == 2 and q_stack["files"] == 4, q_stack
            top_item = next(it for it in q_stack["items"] if it["name"] == "a_top_newest.jpg")
            stack_key = top_item["stack"]["key"]
            assert top_item["stack"]["n"] == 3 and top_item["stack"]["open"] is False

            # /api/count with stack=True discloses visible_count=2, collapsed_stack_count=1, hidden_stack_member_count=2, physical_count=4
            cnt_st = request(url, "/api/count", {"source": "all", "stack": True})
            assert cnt_st["count"] == 4 and cnt_st["count_one"] == 2 and cnt_st["physical_count"] == 4, cnt_st
            assert cnt_st["visible_count"] == 2 and cnt_st["collapsed_stack_count"] == 1 and cnt_st["hidden_stack_member_count"] == 2, cnt_st
            assert cnt_st["stack_confirmation_required"] is True, cnt_st

            # Viewer queue with stack=True honors collapsed stack (2 files); with open_stacks=[stack_key] opens all 4!
            vq_col = request(url, "/api/open_filtered_tiefsee", {"source": "all", "stack": True})
            assert vq_col.get("ok") and vq_col["total"] == 2, vq_col
            vq_exp = request(url, "/api/open_filtered_tiefsee", {"source": "all", "stack": True, "open_stacks": [stack_key]})
            assert vq_exp.get("ok") and vq_exp["total"] == 4, vq_exp

            # Copy with same_one=True deduplicates transparently to 2 files!
            out_cp = home / "out_stack_cp"
            out_cp.mkdir()
            cp_res = request(url, "/api/batch_export", {
                "source": "all", "stack": True, "mode": "copy", "same_one": True,
                "target_dir": str(out_cp), "manifest_id": cnt_st["manifest_id"],
            })
            assert cp_res.get("ok") is True and cp_res["ok_count"] == 2, cp_res
            assert {p.name for p in out_cp.iterdir()} == {"a_orig_meta.png", "b_solo.png"}

            # Move with collapsed stack (unexpanded) WITHOUT confirm_stack_members -> MUST reject 409 (0 files moved)!
            out_mv = home / "out_stack_mv"
            out_mv.mkdir()
            st_mv, body_mv = _request_raw(url, "/api/batch_export", {
                "source": "all", "stack": True, "mode": "move",
                "target_dir": str(out_mv), "manifest_id": cnt_st["manifest_id"],
            })
            assert st_mv == 409 and body_mv.get("stack_confirmation_required") is True, (st_mv, body_mv)
            assert body_mv.get("hidden_stack_member_count") == 2 and body_mv.get("physical_count") == 4, body_mv
            assert list(out_mv.iterdir()) == [] and p_orig.exists() and p_mid.exists() and p_top.exists() and p_solo.exists()

            # Delete checked top card of collapsed stack WITHOUT confirm_stack_members -> MUST reject 409 (0 trashed)!
            cnt_top_del = request(url, "/api/count", {"source": "all", "stack": True, "ids": [top_item["id"]], "action": "delete"})
            assert cnt_top_del["count"] == 1 and cnt_top_del["collapsed_stack_count"] == 1 and cnt_top_del["hidden_stack_member_count"] == 2, cnt_top_del
            st_del, body_del = _request_raw(url, "/api/delete_images", {
                "source": "all", "stack": True, "ids": [top_item["id"]],
                "manifest_id": cnt_top_del["manifest_id"], "run_id": run_id,
            })
            assert st_del == 409 and body_del.get("stack_confirmation_required") is True, (st_del, body_del)
            assert request(url, "/api/query", {"source": "trash"})["total"] == 0

            # With explicit confirm_stack_members=True AND matching expected_physical_count=1:
            # deletes ONLY checked a_top_newest.jpg (NEVER silently deleting hidden a_mid_copy.jpg / a_orig_meta.png!)
            del_ok = request(url, "/api/delete_images", {
                "source": "all", "stack": True, "ids": [top_item["id"]],
                "manifest_id": cnt_top_del["manifest_id"], "run_id": run_id,
                "confirm_stack_members": True, "expected_physical_count": 1,
            })
            assert del_ok.get("ok") is True and del_ok["ok_count"] == 1 and del_ok["files"] == 1, del_ok
            # Hidden members remain visible and un-trashed!
            rem_vis = {it["name"] for it in request(url, "/api/query", {"source": "all", "page_size": 50})["items"]}
            assert rem_vis == {"a_orig_meta.png", "a_mid_copy.jpg", "b_solo.png"}, rem_vis

            # Restore a_top_newest.jpg and test expanded stack (open_stacks=[stack_key]) -> Move succeeds cleanly!
            trash_id = request(url, "/api/query", {"source": "trash"})["items"][0]["id"]
            assert request(url, "/api/trash/restore", {"ids": [trash_id], "run_id": run_id})["ok"]
            _wait_sim_and_same(url, min_sim_all=4, min_same_ver=1)

            cnt_exp = request(url, "/api/count", {"source": "all", "stack": True, "open_stacks": [stack_key], "action": "move"})
            assert cnt_exp["count"] == 4 and cnt_exp["collapsed_stack_count"] == 0 and cnt_exp["stack_confirmation_required"] is False, cnt_exp
            mv_ok = request(url, "/api/batch_export", {
                "source": "all", "stack": True, "open_stacks": [stack_key], "mode": "move",
                "target_dir": str(out_mv), "manifest_id": cnt_exp["manifest_id"],
            })
            assert mv_ok.get("ok") is True and mv_ok["ok_count"] == 4, mv_ok
            assert {p.name for p in out_mv.iterdir()} == {"a_orig_meta.png", "a_mid_copy.jpg", "a_top_newest.jpg", "b_solo.png"}

            _assert_zero_errors(runtime / "运行日志.log")
    print("PASS Slice 6: collapsed stacks contract (Copy/Viewer dedup vs Move/Delete explicit expansion or confirmation)")



def test_audit_destination_preflight(binary):
    for mode in ("copy", "move"):
        with tempfile.TemporaryDirectory(prefix="kokomi-audit-a9-", dir="/tmp") as tmp:
            home = Path(tmp).resolve()
            lib = home / "lib"
            lib.mkdir()
            src = lib / "a.png"
            _save_nai_png(src, Image.new("RGB", (32, 32), "blue"), "audit source")
            with backend(binary, home, home / "state") as (_, url, runtime):
                item = _scan(url, lib)["a.png"]
                manifest = request(url, "/api/count", {"ids": [item["id"]], "action": mode})
                old = src.stat()
                replacement = home / "replacement"
                replacement.write_bytes(src.read_bytes())
                os.utime(replacement, ns=(old.st_atime_ns, old.st_mtime_ns))
                os.replace(replacement, src)
                dest = home / "must_not_exist"
                status, result = _request_raw(url, "/api/batch_export", {
                    "mode": mode, "manifest_id": manifest["manifest_id"], "target_dir": str(dest)})
                assert status == 409, (status, result)
                assert not dest.exists(), (mode, "preflight created destination")
                _assert_zero_errors(runtime / "运行日志.log")
    print("PASS A9: drifted Copy/Move creates no destination")


def test_audit_viewer_carried_fd(binary):
    for count in (1, 70):
        with tempfile.TemporaryDirectory(prefix="kokomi-audit-a5-", dir="/tmp") as tmp:
            home = Path(tmp).resolve()
            lib = home / "lib"
            lib.mkdir()
            for i in range(count):
                _save_nai_png(lib / f"a{i:03d}.png", Image.new("RGB", (32, 32), "blue"), "viewer source")
            src = lib / "a000.png"
            original = src.read_bytes()
            inode = src.stat().st_ino
            other = home / "b.png"
            other.write_bytes(original.replace(b"viewer source", b"viewer evil!!"))
            assert other.stat().st_size == len(original)
            hook = home / "hook.json"
            env = {"KOKOMI_TEST_BATCH_AFTER_PREFLIGHT_HOOK": str(hook), "KOKOMI_TEST_SKIP_VIEWER_LAUNCH": "1"}
            with backend(binary, home, home / "state", env=env) as (_, url, runtime):
                _scan(url, lib)
                manifest = request(url, "/api/count", {"source": "all", "action": "viewer"})
                hook.write_text(json.dumps({"op": "swap_file", "target_path": str(src),
                    "replacement_path": str(other), "preserve_stat": True, "once": True,
                    **({"chunk_index": 2} if count > 64 else {})}))
                result = request(url, "/api/open_filtered_tiefsee", {"manifest_id": manifest["manifest_id"]})
                assert not hook.exists(), "Viewer must run final-preflight hook"
                assert result.get("ok"), result
                candidates = list(Path(result["queue_dir"]).glob("*a000*"))
                assert candidates, (count, result, [p.name for p in Path(result["queue_dir"]).iterdir()])
                queued = candidates[0]
                assert queued.read_bytes() == original, "Viewer queued replacement B"
                assert queued.stat().st_ino == inode or result["copied"] > 0
                assert src.read_bytes() == other.read_bytes()
                _assert_zero_errors(runtime / "运行日志.log")
    print("PASS A5: direct and bounded-chunk viewer queues preserve A across same-stat path swap")


def test_audit_move_failed_rollback(binary):
    for cross_volume in (False, True):
        with tempfile.TemporaryDirectory(prefix="kokomi-audit-a1-", dir="/tmp") as tmp:
            home = Path(tmp).resolve()
            lib = home / "lib"
            lib.mkdir()
            src = lib / "a.png"
            _save_nai_png(src, Image.new("RGB", (32, 32), "blue"), "rollback source")
            original = src.read_bytes()
            hook = home / "stage_hook.json"
            env = {"KOKOMI_TEST_BATCH_AFTER_STAGE_HOOK": str(hook)}
            if cross_volume:
                env["KOKOMI_TEST_BATCH_FORCE_CROSS_VOLUME"] = "1"
            with backend(binary, home, home / "state", env=env) as (_, url, runtime):
                item = _scan(url, lib)["a.png"]
                manifest = request(url, "/api/count", {"ids": [item["id"]], "action": "move"})
                hook.write_text(json.dumps({"op": "occupy_original_touch_stage", "target_path": str(src),
                    "bytes_hex": b"untouched B".hex(), "once": True}))
                result = request(url, "/api/batch_export", {"manifest_id": manifest["manifest_id"],
                    "mode": "move", "target_dir": str(home / "out")})
                assert not hook.exists(), "Stage hook must execute"
                assert not result["skipped_drifted"] and len(result["failed"]) == 1, result
                failed = result["failed"][0]
                assert "rollback_failed" in failed["reason"], failed
                recovery = Path(failed["recovery_path"])
                assert str(recovery) in failed["reason"]
                assert recovery.read_bytes() == original
                assert src.read_bytes() == b"untouched B"
                _assert_zero_errors(runtime / "运行日志.log")
    print("PASS A1: failed rollback preserves staged A and original B with recovery path")


if __name__ == "__main__":
    binary = Path(sys.argv[1]).resolve()
    only = sys.argv[2] if len(sys.argv) > 2 else ""
    if not only or only == "a9":
        test_audit_destination_preflight(binary)
    if not only or only == "a5":
        test_audit_viewer_carried_fd(binary)
    if not only or only == "a1":
        test_audit_move_failed_rollback(binary)
    if not only or only == "1":
        test_slice1_current_view_targeting_and_trash_guard(binary)
    if not only or only == "2":
        test_slice2_preflight_409_drift_and_inode_rejection(binary)
    if not only or only == "3":
        test_slice3_carried_fd_copy_twin_tomato_and_inplace_rewrite(binary)
    if not only or only == "4":
        test_slice4_fd_move_staging_cross_volume_and_strict_twin_boundary(binary)
    if not only or only == "5":
        test_slice5_large_batch_chunked_execution_and_mid_batch_drift(binary)
    if not only or only == "6":
        test_slice6_collapsed_stacks_contract(binary)
