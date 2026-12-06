"""Verify metadata, query, persistence, watcher and batch operations over HTTP."""
from datetime import datetime
import json
import os
from pathlib import Path
import shutil
import sqlite3
import stat
import sys
import tempfile
import time

from PIL import Image
from PIL.PngImagePlugin import PngInfo

from host import backend, request, wait_for
from images import picture, scan
from volumes import volume


def png(path, chunks):
    info = PngInfo()
    for key, value in chunks.items():
        info.add_itxt(key, value if isinstance(value, str) else json.dumps(value, ensure_ascii=False))
    picture().save(path, pnginfo=info)


def make_libraries(home):
    a, b = home / "测试库甲", home / "测试库乙"
    nested = a / "创作" / "角色"
    nested.mkdir(parents=True)
    b.mkdir()
    positive = "cat, long hair, 青空"
    chars = [{"char_caption": "red coat", "centers": [{"x": 0.1, "y": 0.9}]}]
    comment = {"prompt": positive, "uc": "fog", "steps": 27, "seed": 123,
               "v4_prompt": {"use_coords": True, "caption": {"base_caption": positive, "char_captions": chars}},
               "v4_negative_prompt": {"caption": {"base_caption": "fog", "char_captions": [{"char_caption": "blur"}]}}}
    nai = {"Software": "NovelAI", "Source": "nai-diffusion-4-5-full", "Description": positive, "Comment": comment}
    png(nested / "角色.png", nai)
    long_prompt = " ".join(["cat"] * 520)
    png(a / "long.png", {**nai, "Description": long_prompt, "Comment": {"prompt": long_prompt}})
    png(a / "webui.png", {"parameters": "dog, long hair\nNegative prompt: fog\nSteps: 12, Sampler: Euler, CFG scale: 7, Seed: 42, Model: sd15"})
    nodes = {
        "1": {"class_type": "CheckpointLoaderSimple", "inputs": {"ckpt_name": "dream.safetensors"}},
        "2": {"class_type": "CLIPTextEncode", "inputs": {"text": "cat"}},
        "3": {"class_type": "CLIPTextEncode", "inputs": {"text": "fog"}},
        "4": {"class_type": "KSampler", "inputs": {"model": ["1", 0], "positive": ["2", 0], "negative": ["3", 0], "steps": 20}},
        "5": {"class_type": "SaveImage", "inputs": {"images": ["4", 0]}},
    }
    png(a / "comfy.png", {"prompt": nodes})
    api = {"1": {"class_type": "OpenAIGPTImage1", "inputs": {"prompt": "a vase", "model": "gpt-image-1"}},
           "2": {"class_type": "SaveImage", "inputs": {"images": ["1", 0]}}}
    png(a / "api.png", {"prompt": api})
    png(b / "plain.png", {})
    return a, b, nodes


def query(url, **params):
    return {item["name"]: item for item in request(url, "/api/query", params)["items"]}


def test(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-library-") as tmp:
        home = Path(tmp)
        a, b, nodes = make_libraries(home)
        (a / "循环链接").symlink_to(a, target_is_directory=True)
        (a / "图库外.png").symlink_to(b / "plain.png")
        with backend(binary, home, home / "state") as (_, url, data):
            records = scan(url, a)
            assert len(records) == 5 and "图库外.png" not in records
            assert request(url, "/api/scan_status")["unmatched_ai_count"] == 0
            assert request(url, "/api/qce/status")["unmatched_ai_count"] == 0
            record = records["角色.png"]
            assert set(query(url, subdir="创作")) == {"角色.png"}, request(url, "/api/facets")
            assert {x["path"] for x in request(url, "/api/facets")["subdirs"]["items"]} >= {"创作", "创作/角色"}
            assert set(query(url, prompt='cat "long hair" 青空 -dog')) == {"角色.png"}
            assert set(query(url, prompt='fog', prompt_scope="neg")) == {"角色.png", "webui.png", "comfy.png"}
            assert not query(url, prompt='fog', prompt_scope="pos")
            assert set(query(url, prompt='fog', prompt_scope="all")) == {"角色.png", "webui.png", "comfy.png"}
            assert set(query(url, family=record["family"])) == {"角色.png", "long.png"}

            details = {name: request(url, f"/api/prompt_detail?id={item['id']}") for name, item in records.items()}
            assert record["source"] == "novelai", record
            assert details["角色.png"]["characters"] == [{"prompt": "red coat", "negative": "blur", "position": "A5"}]
            assert details["long.png"]["tok"]["tokenizer"] == "T5"
            assert details["long.png"]["tok"]["total"] == 520 > details["long.png"]["tok"]["limit"] == 512
            assert records["comfy.png"]["source"] == "comfyui" and records["comfy.png"]["model"] == "dream"
            assert details["comfy.png"]["tok"]["tokenizer"] == "CLIP"
            assert details["comfy.png"]["tok"]["positive"] == details["comfy.png"]["tok"]["negative"] == 1
            workflow = request(url, f"/api/comfy_workflow?id={records['comfy.png']['id']}")
            assert (json.loads(workflow) if isinstance(workflow, bytes) else workflow) == nodes
            assert records["webui.png"]["source"] == "other_ai" and details["webui.png"]["negative"] == "fog"
            assert records["api.png"]["model"] == "API: gpt-image-1", records["api.png"]
            print("PASS metadata, CJK subfolders, AND/exclusion/exact queries, scope, workflow, CLIP/T5 counts and limit")

            assert request(url, "/api/star", {"ids": [record["id"]]})["ok"]
            time.sleep(0.02)
            assert request(url, "/api/star", {"ids": [records["api.png"]["id"]]})["ok"]
            assert list(query(url, sort="star_new", starred_only=True)) == ["api.png", "角色.png"]

            added = a / "新图.png"
            shutil.copyfile(b / "plain.png", added)
            wait_for(lambda: added.name in query(url))
            renamed = a / "已改名.png"
            added.rename(renamed)
            wait_for(lambda: renamed.name in query(url) and added.name not in query(url))
            renamed.unlink()
            wait_for(lambda: renamed.name not in query(url))
            for i in range(32):
                (a / f"burst-{i}.png").write_bytes((b / "plain.png").read_bytes())
            wait_for(lambda: len([name for name in query(url) if name.startswith("burst-")]) == 32)
            old_dir = a / "旧目录"
            old_dir.mkdir()
            shutil.copyfile(b / "plain.png", old_dir / "目录内.png")
            wait_for(lambda: "目录内.png" in query(url, subdir=old_dir.name))
            new_dir = a / "新目录"
            old_dir.rename(new_dir)
            wait_for(lambda: "目录内.png" in query(url, subdir=new_dir.name))
            shutil.rmtree(new_dir)
            wait_for(lambda: "目录内.png" not in query(url))
            md5 = "81104d3dfd96490e93d5b75a394344ec"
            ori, thumb = a / "Ori" / (md5 + ".png"), a / "Thumb" / (md5 + "_720.png")
            ori.parent.mkdir()
            thumb.parent.mkdir()
            shutil.copyfile(Path(record["path"]), ori)
            shutil.copyfile(b / "plain.png", thumb)
            wait_for(lambda: ori.name in query(url) and thumb.name not in query(url))
            ori.unlink()
            wait_for(lambda: thumb.name in query(url) and ori.name not in query(url))
            print("PASS real FileSystemWatcher add, rename, delete, directory events, 32-file burst and alternate promotion")

            target = a / "导出"
            target.mkdir()
            existing = target / record["name"]
            existing.write_bytes(b"keep me")
            args = {"target_dir": str(target), "ids": [record["id"]], "expected_count": 1}
            assert request(url, "/api/batch_export", {**args, "mode": "copy"})["ok_count"] == 1
            assert existing.read_bytes() == b"keep me"
            copied = target / "角色_1.png"
            assert copied.read_bytes() == Path(record["path"]).read_bytes()
            copied.unlink()
            assert request(url, "/api/batch_export", {**args, "mode": "move"})["can_undo"]
            assert not Path(record["path"]).exists()
            moved = query(url, subdir="导出")["角色_1.png"]
            assert moved["starred"] and moved["id"] == record["id"]
            blocked = Path(record["path"])
            blocked.write_bytes(b"new file at old path")
            conflict = request(url, "/api/undo_move", {})
            assert conflict["restored"] == 0 and conflict["conflict"] == 1
            assert blocked.read_bytes() == b"new file at old path" and copied.is_file()
            blocked.unlink()
            assert request(url, "/api/undo_move", {})["restored"] == 1
            assert query(url, subdir="创作")["角色.png"]["starred"]
            assert Path(record["path"]).exists() and not copied.exists()
            print("PASS conflict-safe copy, starred move within library and undo")

            assert "error" in request(url, "/api/library_delete", {"path": str(a)})
            scan(url, b)
            assert {f["path"] for f in request(url, "/api/config")["folder_favs"]} == {str(a.resolve()), str(b.resolve())}
            preview = request(url, "/api/library_delete_preview", {"path": str(a)})
            assert preview["index"] > 4 and preview["stars"] == 2, preview
            removed = request(url, "/api/library_delete", {"path": str(a)})
            assert removed["ok"] and removed["index"] == preview["index"] and removed["stars_kept"] == 2, removed
            assert Path(record["path"]).is_file()
            scan(url, a)
            assert query(url)["角色.png"]["starred"]
            print("PASS library switch, delete preview, index removal and preserved original/star")

            c = home / "格式与尺寸"
            c.mkdir()
            orientation = Image.Exif()
            orientation[274] = 6
            picture().resize((700, 500)).save(c / "exif_rot.jpg", exif=orientation)
            g1 = Image.new("RGB", (48, 48), (10, 120, 200))
            g2 = Image.new("RGB", (48, 48), (200, 120, 10))
            g1.save(c / "动图假装.jpg", format="GIF", save_all=True, append_images=[g2], duration=100, loop=0)
            c_records = scan(url, c)
            assert request(url, f"/api/img_dims?id={c_records['exif_rot.jpg']['id']}") == {"w": 500, "h": 700}
            assert request(url, f"/api/img_dims?id={c_records['动图假装.jpg']['id']}") == {"w": 48, "h": 48}
            assert "error" in request(url, "/api/img_dims?id=-1")
            c_target = home / "导出格式"
            c_target.mkdir()
            gif_rec = c_records["动图假装.jpg"]
            assert request(url, "/api/batch_export", {
                "mode": "copy", "target_dir": str(c_target), "ids": [gif_rec["id"]], "expected_count": 1
            })["ok_count"] == 1
            assert (c_target / "动图假装.gif").read_bytes() == (c / "动图假装.jpg").read_bytes()
            assert not (c_target / "动图假装.jpg").exists()
            assert request(url, "/api/batch_export", {
                "mode": "move", "target_dir": str(c_target), "ids": [gif_rec["id"]], "expected_count": 1
            })["can_undo"]
            assert (c_target / "动图假装.jpg").is_file()
            assert request(url, "/api/undo_move", {})["restored"] == 1
            assert (c / "动图假装.jpg").is_file()
            print("PASS /api/img_dims EXIF orientation swap and copy-export true extension restoration")

            with volume(home, "Case-sensitive APFS") as mount:
                library = mount / "Case"
                library.mkdir()
                shutil.copyfile(b / "plain.png", library / "Sample.PNG")
                shutil.copyfile(b / "plain.png", library / "sample.png")
                names = scan(url, library)
                assert names.keys() == {"Sample.PNG", "sample.png"}
                assert request(url, "/api/star", {"ids": [names["Sample.PNG"]["id"]]})["ok"]
                assert list(query(url, starred_only=True)) == ["Sample.PNG"]
                (library / "Sample.PNG").unlink()
                wait_for(lambda: set(query(url)) == {"sample.png"})
                scan(url, b)
            print("PASS case-distinct cache records, stars and watch delete on mounted case-sensitive APFS")

            timeline_lib = home / "时间线测试库"
            (timeline_lib / "2024-08" / "Ori").mkdir(parents=True)
            (timeline_lib / "2024-08" / "normal.png").unlink(missing_ok=True)
            normal_img = timeline_lib / "2024-08" / "normal.png"
            qq_like_img = timeline_lib / "2024-08" / "Ori" / "qq_like.png"
            png(normal_img, {"Software": "NovelAI", "Description": "normal"})
            png(qq_like_img, {"Software": "NovelAI", "Description": "qq-like"})
            sep_ts = datetime(2026, 9, 12, 12, 0, 0).timestamp()
            os.utime(normal_img, (sep_ts, sep_ts))
            os.utime(qq_like_img, (sep_ts, sep_ts))
            (data / "qq_map.json").write_text(json.dumps({"qq_like": "912345001"}), encoding="utf-8")
            t_recs = scan(url, timeline_lib)
            assert t_recs["normal.png"]["date"].startswith("2026-09-12"), t_recs["normal.png"]
            assert t_recs["qq_like.png"]["date"].startswith("2024-08-12"), t_recs["qq_like.png"]
            assert set(query(url, date_from="2024-08-01", date_to="2024-08-31")) == {"qq_like.png"}
            assert set(query(url, date_from="2026-09-01", date_to="2026-09-30")) == {"normal.png"}

            # Unreadable newly added file must not cause repeated qq_map.json reloads across 9s.
            log_path = data / "运行日志.log"
            offset = len(log_path.read_text(encoding="utf-8"))
            blocked_file = timeline_lib / "blocked.png"
            png(blocked_file, {"Software": "NovelAI", "Description": "blocked"})
            mode = stat.S_IMODE(blocked_file.stat().st_mode)
            blocked_file.chmod(0)
            try:
                time.sleep(9)
            finally:
                blocked_file.chmod(mode)
            new_log = log_path.read_text(encoding="utf-8")[offset:]
            assert "[ERROR]" not in new_log, new_log
            assert new_log.count("QQ 映射表已载入") <= 1, new_log
            print("PASS non-QQ vs QQ-folder timeline distinction and unreadable file watcher guard")


def _ticks_from_ns(ns):
    return 621355968000000000 + ns // 100


def test_sqlite_cache_and_instant_startup(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-sqlite-") as tmp:
        home = Path(tmp).resolve()
        lib = home / "迁移库"
        other_lib = home / "备用库"
        lib.mkdir()
        other_lib.mkdir()
        data = home / "state"
        data.mkdir()

        plain_path = lib / "plain_keep.png"
        ai_path = lib / "edited_ai.png"
        kept_ai_path = lib / "kept_ai.png"
        comfy_path = lib / "deleted_comfy.png"
        other_path = other_lib / "other.png"

        ai_payload = {"Software": "NovelAI", "Source": "NovelAI Diffusion V5 0ADF9AB7", "Description": "updated prompt after offline edit"}
        png(ai_path, ai_payload)
        ai_bytes = ai_path.read_bytes()
        # Craft plain_keep.png with exact same byte length as an AI-bearing PNG, then swap bytes keeping mtime+size.
        png(plain_path, {"Unused": "x" * 16})
        ai_swap_tmp = home / "swap.png"
        png(ai_swap_tmp, {"Software": "NovelAI", "Description": "must_not_reparse"})
        swap_bytes = ai_swap_tmp.read_bytes()
        pad_len = len(swap_bytes) - len(plain_path.read_bytes())
        if pad_len > 0:
            png(plain_path, {"Unused": "x" * (16 + pad_len)})
        else:
            plain_bytes_cur = plain_path.read_bytes()
            png(ai_swap_tmp, {"Software": "NovelAI", "Description": "must_not_reparse", "Unused": "x" * max(0, len(plain_bytes_cur) - len(swap_bytes))})
            swap_bytes = ai_swap_tmp.read_bytes()
        # Ensure exact byte-for-byte length equality by adjusting Unused length.
        diff = len(swap_bytes) - len(plain_path.read_bytes())
        if diff != 0:
            # PNG compresses IDAT identically; adjust text chunk length iteratively.
            for extra in range(1, 200):
                png(plain_path, {"Unused": "x" * extra})
                cand = len(plain_path.read_bytes())
                if cand >= len(swap_bytes):
                    break
            diff2 = cand - len(swap_bytes)
            if diff2 > 0:
                png(ai_swap_tmp, {"Software": "NovelAI", "Description": "must_not_reparse", "Unused": "y" * diff2})
                # Re-sync if zlib/CRC caused slight delta
                for extra2 in range(diff2, diff2 + 64):
                    png(ai_swap_tmp, {"Software": "NovelAI", "Description": "must_not_reparse", "Unused": "y" * extra2})
                    if len(ai_swap_tmp.read_bytes()) == cand:
                        swap_bytes = ai_swap_tmp.read_bytes()
                        break
        assert len(plain_path.read_bytes()) == len(swap_bytes), (len(plain_path.read_bytes()), len(swap_bytes))

        png(kept_ai_path, {"Software": "NovelAI", "Source": "NovelAI Diffusion V5 0ADF9AB7", "Description": "kept starlight"})
        png(comfy_path, {"Software": "NovelAI", "Description": "will delete offline"})
        png(other_path, {"Software": "NovelAI", "Description": "other library card"})

        fixed_ns = 1770000000_000_000_000
        for p in (plain_path, ai_path, kept_ai_path, comfy_path, other_path):
            os.utime(p, ns=(fixed_ns, fixed_ns))
        fixed_ticks = _ticks_from_ns(fixed_ns)

        # Swap plain_keep.png content to AI bytes while keeping identical mtime + size.
        plain_path.write_bytes(swap_bytes)
        os.utime(plain_path, ns=(fixed_ns, fixed_ns))

        # Write JSONL cache with UTF-8 BOM, inline BOM line, duplicate path, omitted-src "none", and full mv/v fields.
        jsonl = data / "tiefsee_filter_cache.jsonl"
        rows = [
            json.dumps({"p": str(plain_path), "t": fixed_ticks, "s": len(swap_bytes), "v": 12}, ensure_ascii=False),
            json.dumps({"p": str(ai_path), "t": fixed_ticks, "s": len(ai_bytes), "v": 10, "mv": 2, "src": "novelai", "mdl": "old-model", "pr": "old stale prompt", "qq": ""}, ensure_ascii=False),
            "\ufeff" + json.dumps({"p": str(ai_path), "t": fixed_ticks, "s": len(ai_bytes), "v": 12, "mv": 3, "src": "novelai", "mdl": "NovelAI Diffusion V5 0ADF9AB7", "pr": "new migrated prompt", "qq": "912345001"}, ensure_ascii=False),
            json.dumps({"p": str(kept_ai_path), "t": fixed_ticks, "s": kept_ai_path.stat().st_size, "v": 12, "mv": 3, "src": "novelai", "mdl": "NovelAI Diffusion V5 0ADF9AB7", "pr": "kept starlight", "qq": ""}, ensure_ascii=False),
            json.dumps({"p": str(comfy_path), "t": fixed_ticks, "s": comfy_path.stat().st_size, "v": 12, "mv": 3, "src": "comfyui", "mdl": "dream", "pr": "blue sky\n[UC] fog", "qq": ""}, ensure_ascii=False),
        ]
        jsonl_bytes = ("\ufeff" + "\n".join(rows) + "\n").encode("utf-8")
        jsonl.write_bytes(jsonl_bytes)

        (data / "tiefsee_filter_config.json").write_text(json.dumps({
            "auto_check_update": False, "auto_sync_qce": False, "ai_only": True,
            "last_folder": str(lib), "last_recursive": True, "last_stealth": True,
            "fast_alpha_only": True, "dedupe_ori_thumb": True,
        }))

        # 1) Cold start triggers non-destructive JSONL -> SQLite migration.
        with backend(binary, home, data) as (_, url, _):
            wait_for(lambda: (st := request(url, "/api/scan_status")) and st.get("folder") and not st["scanning"] and not st.get("reconciling"))
            items = query(url)
            assert set(items) == {"edited_ai.png", "kept_ai.png", "deleted_comfy.png"}, items
            assert items["edited_ai.png"]["family"] == "NAI V5 Full", items["edited_ai.png"]
            assert items["edited_ai.png"]["sender_qq"] == "912345001", items["edited_ai.png"]
            assert items["edited_ai.png"]["prompt"] == "new migrated prompt", items["edited_ai.png"]
            assert request(url, f"/api/prompt_detail?id={items['edited_ai.png']['id']}")["raw"] == "new migrated prompt"
            assert "plain_keep.png" not in items, "migrated 'none' file must not be re-parsed when mtime/size match"

        sqlite_path = data / "tiefsee_filter_cache.sqlite"
        assert sqlite_path.is_file(), "tiefsee_filter_cache.sqlite must be created"
        assert jsonl.read_bytes() == jsonl_bytes, "tiefsee_filter_cache.jsonl must remain intact"
        with sqlite3.connect(f"file:{sqlite_path}?mode=ro", uri=True) as conn:
            db_rows = {row[0]: row[1:] for row in conn.execute(
                "SELECT path, mtime, size, cache_ver, model_ver, source, model, prompt, sender_qq FROM cache_entries"
            )}
        assert len(db_rows) == 4, db_rows
        assert db_rows[str(plain_path)][4] == "none"
        assert db_rows[str(ai_path)] == (fixed_ticks, len(ai_bytes), 12, 3, "novelai", "NovelAI Diffusion V5 0ADF9AB7", "new migrated prompt", "912345001")
        assert db_rows[str(comfy_path)][4:7] == ("comfyui", "dream", "blue sky\n[UC] fog")
        print("PASS non-destructive BOM-tolerant JSONL -> SQLite migration preserving all cache fields and 'none' rows")

        # 2) Offline edits + delayed background reconciliation: instant SQLite snapshot serves /api/query BEFORE reconcile finishes!
        comfy_path.unlink()
        png(ai_path, {"Software": "NovelAI", "Source": "NovelAI Diffusion V5 0ADF9AB7", "Description": "freshly edited prompt"})
        os.utime(ai_path, ns=(fixed_ns + 5_000_000_000, fixed_ns + 5_000_000_000))
        added_ai = lib / "added_offline.png"
        added_none = lib / "added_none.png"
        png(added_ai, {"Software": "NovelAI", "Description": "offline added ai"})
        png(added_none, {})

        with backend(binary, home, data, env={"KOKOMI_TEST_RECONCILE_DELAY_MS": "1200"}) as (_, url, _):
            st0 = wait_for(lambda: (st if (st := request(url, "/api/scan_status")).get("folder") and not st["scanning"] else None))
            assert st0.get("reconciling") is True, st0
            ver0 = st0["version"]
            snap = query(url)
            assert set(snap) == {"edited_ai.png", "kept_ai.png", "deleted_comfy.png"}, snap
            assert snap["edited_ai.png"]["prompt"] == "new migrated prompt", snap["edited_ai.png"]
            assert request(url, f"/api/prompt_detail?id={snap['edited_ai.png']['id']}")["raw"] == "new migrated prompt"
            print("PASS instant SQLite snapshot served interactive AI grid before slow directory reconciliation completed")

            st1 = wait_for(lambda: (st if not (st := request(url, "/api/scan_status")).get("reconciling") else None))
            assert st1["version"] > ver0, (ver0, st1)
            reconciled = query(url)
            assert set(reconciled) == {"kept_ai.png", "edited_ai.png", "added_offline.png"}, reconciled
            assert reconciled["edited_ai.png"]["prompt"] == "freshly edited prompt", reconciled["edited_ai.png"]
            assert request(url, f"/api/prompt_detail?id={reconciled['edited_ai.png']['id']}")["positive"] == "freshly edited prompt"

            # Library switch to new library, modify first library while away, switch back -> instant snapshot + reconcile.
            scan(url, other_lib)
            added_ai.unlink()
            assert request(url, "/api/scan", {"folder": str(lib)})["ok"]
            sw0 = wait_for(lambda: (st if not (st := request(url, "/api/scan_status"))["scanning"] else None))
            assert sw0.get("reconciling") is True, sw0
            assert "added_offline.png" in query(url)
            wait_for(lambda: not request(url, "/api/scan_status").get("reconciling"))
            assert "added_offline.png" not in query(url)
            print("PASS background reconciliation updated added/modified/deleted files on startup and library switch")

        with sqlite3.connect(f"file:{sqlite_path}?mode=ro", uri=True) as conn:
            after_rows = {row[0]: row[1] for row in conn.execute("SELECT path, source FROM cache_entries")}
        assert str(comfy_path) not in after_rows
        assert str(added_ai) not in after_rows
        assert after_rows.get(str(added_none)) == "none"
        assert after_rows.get(str(plain_path)) == "none"
        log_text = (data / "运行日志.log").read_text(encoding="utf-8-sig")
        assert "[ERROR]" not in log_text, log_text
        print("PASS SQLite pruned deleted entries, retained 'none' entries on disk, and produced 0 ERROR log lines")

        # 3) Deleting SQLite after migration must NOT resurrect retired legacy JSONL entries.
        for suffix in ("", "-wal", "-shm"):
            (data / ("tiefsee_filter_cache.sqlite" + suffix)).unlink(missing_ok=True)
        fresh_after_reset = lib / "fresh_after_reset.png"
        png(fresh_after_reset, {"Software": "NovelAI", "Description": "brand new after reset"})
        with backend(binary, home, data, env={"KOKOMI_TEST_RECONCILE_DELAY_MS": "1200"}) as (_, url, _):
            st_reset = wait_for(lambda: (st if (st := request(url, "/api/scan_status")).get("folder") and not st["scanning"] else None))
            assert "deleted_comfy.png" not in query(url), "deleted legacy JSONL row must not resurrect into snapshot"
            wait_for(lambda: not request(url, "/api/scan_status").get("reconciling"))
            after_reset = query(url)
            assert set(after_reset) == {"kept_ai.png", "edited_ai.png", "plain_keep.png", "fresh_after_reset.png"}, after_reset
            assert after_reset["edited_ai.png"]["prompt"] == "freshly edited prompt", after_reset["edited_ai.png"]
            assert after_reset["plain_keep.png"]["prompt"] == "must_not_reparse", after_reset["plain_keep.png"]
        assert jsonl.read_bytes() == jsonl_bytes, "retired legacy JSONL must remain intact on disk"
        with sqlite3.connect(f"file:{sqlite_path}?mode=ro", uri=True) as conn:
            reset_rows = {row[0]: row[1] for row in conn.execute("SELECT path, source FROM cache_entries")}
        assert str(comfy_path) not in reset_rows, reset_rows
        assert reset_rows.get(str(plain_path)) == "novelai", reset_rows
        print("PASS retired legacy JSONL does not resurrect when SQLite cache is deleted and rebuilt")


def test_library_delete_rollback(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-lib-del-rollback-") as tmp:
        home = Path(tmp).resolve()
        a, b, _ = make_libraries(home)
        data = home / "state"
        sqlite_path = data / "tiefsee_filter_cache.sqlite"
        with backend(binary, home, data) as (_, url, _):
            records = scan(url, a)
            from images import thumbnail
            thumbnail(url, records["角色.png"])
            scan(url, b)
            thumbs_before = list((data / "thumb_cache").rglob("*.jpg"))
            assert len(thumbs_before) >= 1

            with sqlite3.connect(str(sqlite_path), timeout=5) as conn:
                conn.execute(
                    "CREATE TRIGGER fail_delete_cache BEFORE DELETE ON cache_entries "
                    "BEGIN SELECT RAISE(ABORT, 'simulated delete failure'); END;"
                )
                conn.commit()
            try:
                failed = request(url, "/api/library_delete", {"path": str(a)})
                assert "error" in failed, failed
                favs = {f["path"] for f in request(url, "/api/config")["folder_favs"]}
                assert str(a.resolve()) in favs, favs
                assert all(p.is_file() for p in thumbs_before)
                with sqlite3.connect(f"file:{sqlite_path}?mode=ro", uri=True) as conn:
                    rows_a = conn.execute(
                        "SELECT count(*) FROM cache_entries WHERE path LIKE ?",
                        (str(a.resolve()) + "/%",),
                    ).fetchone()[0]
                    root_marker = conn.execute(
                        "SELECT count(*) FROM cache_meta WHERE key = ?",
                        ("root_scanned:" + str(a.resolve()),),
                    ).fetchone()[0]
                assert rows_a > 0 and root_marker == 1, (rows_a, root_marker)
            finally:
                with sqlite3.connect(str(sqlite_path), timeout=5) as conn:
                    conn.execute("DROP TRIGGER IF EXISTS fail_delete_cache;")
                    conn.commit()

            removed = request(url, "/api/library_delete", {"path": str(a)})
            assert removed.get("ok"), removed
            favs_after = {f["path"] for f in request(url, "/api/config")["folder_favs"]}
            assert str(a.resolve()) not in favs_after, favs_after
            with sqlite3.connect(f"file:{sqlite_path}?mode=ro", uri=True) as conn:
                rows_after = conn.execute(
                    "SELECT count(*) FROM cache_entries WHERE path LIKE ?",
                    (str(a.resolve()) + "/%",),
                ).fetchone()[0]
                root_marker_after = conn.execute(
                    "SELECT count(*) FROM cache_meta WHERE key = ?",
                    ("root_scanned:" + str(a.resolve()),),
                ).fetchone()[0]
            assert rows_after == 0 and root_marker_after == 0, (rows_after, root_marker_after)
            assert not any(p.is_file() for p in thumbs_before)
        print("PASS SQLite delete failure rollback preserves folder_favs, rows, root_scanned, and thumbnails")


def test_reconcile_vanished_and_denied_files(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-reconcile-guard-") as tmp:
        home = Path(tmp).resolve()
        lib = home / "瞬删与权限库"
        lib.mkdir()
        data = home / "state"
        data.mkdir()

        kept_ai = lib / "kept_ai.png"
        vanished_cached = lib / "vanished_cached.png"
        denied_cached = lib / "denied_cached.png"
        denied_cached_modified = lib / "denied_cached_modified.png"
        png(kept_ai, {"Software": "NovelAI", "Description": "kept safe"})
        png(vanished_cached, {"Software": "NovelAI", "Description": "cached then vanished"})
        png(denied_cached, {"Software": "NovelAI", "Description": "cached then denied"})
        png(denied_cached_modified, {"Software": "NovelAI", "Description": "cached modified then denied"})

        (data / "tiefsee_filter_config.json").write_text(json.dumps({
            "auto_check_update": False, "auto_sync_qce": False, "ai_only": False,
            "last_folder": str(lib), "last_recursive": True, "last_stealth": True,
            "fast_alpha_only": True, "dedupe_ori_thumb": True,
        }))

        with backend(binary, home, data) as (_, url, _):
            wait_for(lambda: (st := request(url, "/api/scan_status")) and st.get("folder") and not st["scanning"] and not st.get("reconciling"))
            assert set(query(url)) == {"kept_ai.png", "vanished_cached.png", "denied_cached.png", "denied_cached_modified.png"}

        sqlite_path = data / "tiefsee_filter_cache.sqlite"
        with sqlite3.connect(str(sqlite_path), timeout=5) as conn:
            conn.execute(
                "UPDATE cache_entries SET cache_ver = 1, model_ver = 1 WHERE path IN (?, ?)",
                (str(vanished_cached), str(denied_cached)),
            )
            conn.commit()
        old_ns = denied_cached_modified.stat().st_mtime_ns
        os.utime(denied_cached_modified, ns=(old_ns + 2_000_000_000, old_ns + 2_000_000_000))

        vanished_uncached = lib / "vanished_uncached.png"
        denied_uncached = lib / "denied_uncached.png"
        png(vanished_uncached, {"Software": "NovelAI", "Description": "uncached then vanished"})
        png(denied_uncached, {"Software": "NovelAI", "Description": "uncached then denied"})
        denied_uncached_size = denied_uncached.stat().st_size

        log_path = data / "运行日志.log"
        log_offset = len(log_path.read_text(encoding="utf-8-sig"))
        denied_modes = {}
        try:
            with backend(binary, home, data, env={
                "KOKOMI_TEST_RECONCILE_DELAY_MS": "200",
                "KOKOMI_TEST_RECONCILE_PAUSE_BEFORE_PARSE_MS": "2000",
            }) as (_, url, _):
                wait_for(lambda: "测试钩子：对账枚举完成，解析前暂停" in log_path.read_text(encoding="utf-8-sig")[log_offset:])
                vanished_cached.unlink()
                vanished_uncached.unlink()
                for p in (denied_cached, denied_cached_modified, denied_uncached):
                    denied_modes[p] = stat.S_IMODE(p.stat().st_mode)
                    p.chmod(0)

                wait_for(lambda: not request(url, "/api/scan_status").get("reconciling"), seconds=15)
                items_list = request(url, "/api/query", {})["items"]
                names = [item["name"] for item in items_list]
                assert "vanished_cached.png" not in names, names
                assert "vanished_uncached.png" not in names, names
                assert names.count("kept_ai.png") == 1, names
                assert names.count("denied_cached.png") == 1, names
                assert names.count("denied_cached_modified.png") == 1, names
                assert names.count("denied_uncached.png") == 1, names
                by_name = {item["name"]: item for item in items_list}
                assert by_name["denied_cached.png"]["prompt"] == "cached then denied", by_name["denied_cached.png"]
                assert by_name["denied_cached_modified.png"]["prompt"] == "cached modified then denied", by_name["denied_cached_modified.png"]
                assert by_name["denied_uncached.png"]["size"] == denied_uncached_size, by_name["denied_uncached.png"]
        finally:
            for p, mode in denied_modes.items():
                if p.exists():
                    p.chmod(mode)

        new_log = log_path.read_text(encoding="utf-8-sig")[log_offset:]
        assert "[ERROR]" not in new_log, new_log
        with sqlite3.connect(f"file:{sqlite_path}?mode=ro", uri=True) as conn:
            db_rows = {row[0]: row[1:] for row in conn.execute("SELECT path, source, prompt FROM cache_entries")}
        assert str(vanished_cached) not in db_rows, db_rows
        assert str(vanished_uncached) not in db_rows, db_rows
        assert db_rows.get(str(denied_cached)) == ("novelai", "cached then denied"), db_rows
        assert db_rows.get(str(denied_cached_modified)) == ("novelai", "cached modified then denied"), db_rows
        assert str(denied_uncached) not in db_rows, db_rows

        with backend(binary, home, data) as (_, url, _):
            wait_for(lambda: (st := request(url, "/api/scan_status")) and st.get("folder") and not st["scanning"] and not st.get("reconciling"))
            recovered = query(url)
            assert recovered.get("denied_uncached.png", {}).get("source") == "novelai", recovered
        print("PASS background reconcile vanished-file cleanup and chmod 000 cache protection with 0 ERROR logs")


def test_bom_png_chunks(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-bom-png-") as tmp:
        home = Path(tmp).resolve()
        lib = home / "bom_pngs"
        lib.mkdir()
        nodes = {
            "1": {"class_type": "CheckpointLoaderSimple", "inputs": {"ckpt_name": "dream.safetensors"}},
            "2": {"class_type": "CLIPTextEncode", "inputs": {"text": "cat"}},
            "3": {"class_type": "CLIPTextEncode", "inputs": {"text": "fog"}},
            "4": {"class_type": "KSampler", "inputs": {"model": ["1", 0], "positive": ["2", 0], "negative": ["3", 0], "steps": 20}},
            "5": {"class_type": "SaveImage", "inputs": {"images": ["4", 0]}},
        }
        png(lib / "bom_nai.png", {
            "Software": "NovelAI",
            "Source": "NovelAI Diffusion V5 0ADF9AB7",
            "Description": "bom starlight",
            "Comment": "\ufeff" + json.dumps({"prompt": "bom starlight", "uc": "bom haze", "steps": 28, "seed": 777}),
        })
        png(lib / "bom_comfy.png", {"prompt": "\ufeff" + json.dumps(nodes)})
        with backend(binary, home, home / "state") as (_, url, _):
            records = scan(url, lib)
            assert set(records) == {"bom_nai.png", "bom_comfy.png"}, records
            assert set(query(url, prompt="fog", prompt_scope="neg")) == {"bom_comfy.png"}
            nai_detail = request(url, f"/api/prompt_detail?id={records['bom_nai.png']['id']}")
            comfy_detail = request(url, f"/api/prompt_detail?id={records['bom_comfy.png']['id']}")
            assert records["bom_nai.png"]["source"] == "novelai"
            assert nai_detail["positive"] == "bom starlight" and nai_detail["negative"] == "bom haze", nai_detail
            bom_params = dict(nai_detail["params"])
            assert bom_params.get("步数") == "28" and bom_params.get("种子") == "777", nai_detail
            assert records["bom_comfy.png"]["source"] == "comfyui" and records["bom_comfy.png"]["model"] == "dream", records["bom_comfy.png"]
            assert comfy_detail["positive"] == "cat" and comfy_detail["negative"] == "fog", comfy_detail
        print("PASS UTF-8 BOM-prefixed PNG metadata chunks for NovelAI and ComfyUI")


if __name__ == "__main__":
    binary = Path(sys.argv[1]).resolve()
    test(binary)
    test_bom_png_chunks(binary)
    test_sqlite_cache_and_instant_startup(binary)
    test_library_delete_rollback(binary)
    test_reconcile_vanished_and_denied_files(binary)
