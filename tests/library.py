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
from images import picture, scan, stealth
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
                assert list(query(url, starred_only=True, star_scope="current")) == ["Sample.PNG"]
                (library / "Sample.PNG").unlink()
                wait_for(lambda: set(query(url)) == {"sample.png"})
                scan(url, b)
            print("PASS case-distinct cache records, stars and watch delete on mounted case-sensitive APFS")

            timeline_lib = home / "时间线测试库"
            (timeline_lib / "nt_data" / "Pic" / "2024-08" / "Ori").mkdir(parents=True)
            (timeline_lib / "2024-08").mkdir(parents=True)
            (timeline_lib / "2024-08" / "normal.png").unlink(missing_ok=True)
            normal_img = timeline_lib / "2024-08" / "normal.png"
            qq_like_img = timeline_lib / "nt_data" / "Pic" / "2024-08" / "Ori" / "qq_like.png"
            png(normal_img, {"Software": "NovelAI", "Description": "normal"})
            png(qq_like_img, {"Software": "NovelAI", "Description": "qq-like"})
            sep_ts = datetime(2026, 9, 12, 12, 0, 0).timestamp()
            os.utime(normal_img, (sep_ts, sep_ts))
            os.utime(qq_like_img, (sep_ts, sep_ts))
            (data / "qq_map.json").write_text(json.dumps({"qq_like": "912345001"}), encoding="utf-8")
            t_recs = scan(url, timeline_lib)
            assert t_recs["normal.png"]["date"].startswith("2026-09-12"), t_recs["normal.png"]
            assert t_recs["normal.png"]["time_source"] == "mtime", t_recs["normal.png"]
            assert t_recs["qq_like.png"]["date"] == "2024-08-31 23:59", t_recs["qq_like.png"]
            assert t_recs["qq_like.png"]["time_source"] == "qq_month", t_recs["qq_like.png"]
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
            "\ufeff" + json.dumps({"p": str(ai_path), "t": fixed_ticks, "s": len(ai_bytes), "v": 12, "mv": 5, "src": "novelai", "mdl": "NovelAI Diffusion V5 0ADF9AB7", "pr": "new migrated prompt", "qq": "912345001"}, ensure_ascii=False),
            json.dumps({"p": str(kept_ai_path), "t": fixed_ticks, "s": kept_ai_path.stat().st_size, "v": 12, "mv": 5, "src": "novelai", "mdl": "NovelAI Diffusion V5 0ADF9AB7", "pr": "kept starlight", "qq": ""}, ensure_ascii=False),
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
            items = query(url, source="ai")
            assert set(items) == {"edited_ai.png", "kept_ai.png", "deleted_comfy.png"}, items
            assert items["edited_ai.png"]["family"] == "NAI V5 Full", items["edited_ai.png"]
            assert items["edited_ai.png"]["sender_qq"] == "912345001", items["edited_ai.png"]
            assert items["edited_ai.png"]["prompt"] == "new migrated prompt", items["edited_ai.png"]
            assert request(url, f"/api/prompt_detail?id={items['edited_ai.png']['id']}")["raw"] == "new migrated prompt"
            all_items = query(url, source="all")
            assert "plain_keep.png" not in items and all_items.get("plain_keep.png", {}).get("source") == "none", "migrated 'none' file must not be re-parsed when mtime/size match"

        sqlite_path = data / "tiefsee_filter_cache.sqlite"
        assert sqlite_path.is_file(), "tiefsee_filter_cache.sqlite must be created"
        assert jsonl.read_bytes() == jsonl_bytes, "tiefsee_filter_cache.jsonl must remain intact"
        with sqlite3.connect(f"file:{sqlite_path}?mode=ro", uri=True) as conn:
            db_rows = {row[0]: row[1:] for row in conn.execute(
                "SELECT f.path, f.mtime, f.size, f.cache_ver, f.model_ver, f.source, f.model, COALESCE(fp.prompt, ''), f.sender_qq "
                "FROM file f LEFT JOIN file_payload fp ON fp.file_id = f.file_id"
            )}
        assert len(db_rows) == 4, db_rows
        assert db_rows[str(plain_path)][4] == "none"
        assert db_rows[str(ai_path)] == (fixed_ticks, len(ai_bytes), 12, 5, "novelai", "NovelAI Diffusion V5 0ADF9AB7", "new migrated prompt", "912345001")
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
            snap = query(url, source="ai")
            assert set(snap) == {"edited_ai.png", "kept_ai.png", "deleted_comfy.png"}, snap
            assert snap["edited_ai.png"]["prompt"] == "new migrated prompt", snap["edited_ai.png"]
            assert request(url, f"/api/prompt_detail?id={snap['edited_ai.png']['id']}")["raw"] == "new migrated prompt"
            print("PASS instant SQLite snapshot served interactive AI grid before slow directory reconciliation completed")

            st1 = wait_for(lambda: (st if not (st := request(url, "/api/scan_status")).get("reconciling") else None))
            assert st1["version"] > ver0, (ver0, st1)
            reconciled = query(url, source="ai")
            assert set(reconciled) == {"kept_ai.png", "edited_ai.png", "added_offline.png"}, reconciled
            assert reconciled["edited_ai.png"]["prompt"] == "freshly edited prompt", reconciled["edited_ai.png"]
            assert request(url, f"/api/prompt_detail?id={reconciled['edited_ai.png']['id']}")["positive"] == "freshly edited prompt"

            # Library switch to new library, modify first library while away, switch back -> instant snapshot + reconcile.
            scan(url, other_lib)
            added_ai.unlink()
            assert request(url, "/api/scan", {"folder": str(lib)})["ok"]
            sw0 = wait_for(lambda: (st if not (st := request(url, "/api/scan_status"))["scanning"] else None))
            assert sw0.get("reconciling") is True, sw0
            assert "added_offline.png" in query(url, source="ai")
            wait_for(lambda: not request(url, "/api/scan_status").get("reconciling"))
            assert "added_offline.png" not in query(url, source="ai")
            print("PASS background reconciliation updated added/modified/deleted files on startup and library switch")

        with sqlite3.connect(f"file:{sqlite_path}?mode=ro", uri=True) as conn:
            after_rows = {row[0]: row[1] for row in conn.execute("SELECT path, source FROM file")}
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
            assert "deleted_comfy.png" not in query(url, source="ai"), "deleted legacy JSONL row must not resurrect into snapshot"
            wait_for(lambda: not request(url, "/api/scan_status").get("reconciling"))
            after_reset = query(url, source="ai")
            assert set(after_reset) == {"kept_ai.png", "edited_ai.png", "plain_keep.png", "fresh_after_reset.png"}, after_reset
            assert after_reset["edited_ai.png"]["prompt"] == "freshly edited prompt", after_reset["edited_ai.png"]
            assert after_reset["plain_keep.png"]["prompt"] == "must_not_reparse", after_reset["plain_keep.png"]
        assert jsonl.read_bytes() == jsonl_bytes, "retired legacy JSONL must remain intact on disk"
        with sqlite3.connect(f"file:{sqlite_path}?mode=ro", uri=True) as conn:
            reset_rows = {row[0]: row[1] for row in conn.execute("SELECT path, source FROM file")}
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
                    "CREATE TRIGGER fail_delete_cache BEFORE DELETE ON file "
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
                        "SELECT count(*) FROM file WHERE path LIKE ?",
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
                    "SELECT count(*) FROM file WHERE path LIKE ?",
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
                "UPDATE file SET cache_ver = 1, model_ver = 1 WHERE path IN (?, ?)",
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
            db_rows = {row[0]: row[1:] for row in conn.execute(
                "SELECT f.path, f.source, COALESCE(fp.prompt, '') FROM file f LEFT JOIN file_payload fp ON fp.file_id = f.file_id"
            )}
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


def test_transient_records_respect_all_filters(binary):
    import hashlib
    with tempfile.TemporaryDirectory(prefix="kokomi-transient-filters-") as tmp:
        home = Path(tmp).resolve()
        qq_base = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ"
        acct_a = "nt_qq_trans_alpha"
        acct_b = "nt_qq_trans_bravo"
        pic_a = qq_base / acct_a / "nt_data/Pic/2024-06/Ori"
        pic_b = qq_base / acct_b / "nt_data/Pic/2026-06/Ori"
        pic_a.mkdir(parents=True)
        pic_b.mkdir(parents=True)

        md5_a = hashlib.md5(b"transient-alpha-qq").hexdigest()
        md5_b = hashlib.md5(b"cached-bravo-qq").hexdigest()
        cached_b = pic_b / f"{md5_b}.png"
        png(cached_b, {
            "Software": "NovelAI", "Source": "NovelAI Diffusion V5 0ADF9AB7",
            "Description": "1girl, cat, sky", "Comment": {"prompt": "1girl, cat, sky", "uc": "fog"},
        })
        os.utime(cached_b, (1781000000, 1781000000))  # 2026-06

        data = home / "state"
        data.mkdir()
        (data / "image_sources.tsv").write_text(
            "#md5\tqq\tgroup\ttime\tkind\tactor\tmsg_id\n"
            f"{md5_a}\t911111111\t7000001\t1718409600\td\t0\tmsg-a\n"
            f"{md5_b}\t922222222\t7000002\t1781000000\td\t0\tmsg-b\n",
            encoding="utf-8",
        )
        (data / "tiefsee_filter_config.json").write_text(json.dumps({
            "auto_check_update": False, "auto_sync_qce": False, "ai_only": False, "sim_index": False,
            "fav_qqs": [{"qq": "922222222", "note": "BravoFav"}],
        }), encoding="utf-8")

        # Seed qq_multi across acct_a + acct_b first so it saves into folder_favs & last_library
        with backend(binary, home, data) as (_, url, _):
            add_multi = request(url, "/api/folder_favs/add", {
                "kind": "qq_multi", "name": "TransientFilterMulti", "account_ids": [acct_a, acct_b],
            })
            assert add_multi.get("ok"), add_multi
            m_fav = add_multi["added"]
            assert request(url, "/api/scan", {
                "folder": m_fav["path"], "kind": "qq_multi", "library_id": m_fav["library_id"],
                "account_ids": [acct_a, acct_b], "recursive": True, "ai_only": False, "wait": True,
            }).get("ok")
            wait_for(lambda: (st := request(url, "/api/scan_status")) and not st["scanning"])
            star_id = query(url, source="all")[cached_b.name]["id"]
            assert request(url, "/api/star", {"ids": [star_id], "starred": True})["ok"]

        # Create uncached transient file in acct_a and chmod 0 during reconcile parse pause
        trans_a = pic_a / f"{md5_a}.png"
        png(trans_a, {})
        os.utime(trans_a, (1718409600, 1718409600))  # 2024-06-15
        trans_mode = stat.S_IMODE(trans_a.stat().st_mode)
        log_path = data / "运行日志.log"
        log_off = len(log_path.read_text(encoding="utf-8-sig"))

        try:
            with backend(binary, home, data, env={
                "KOKOMI_TEST_RECONCILE_DELAY_MS": "200",
                "KOKOMI_TEST_RECONCILE_PAUSE_BEFORE_PARSE_MS": "2000",
            }) as (_, url, _):
                wait_for(lambda: "测试钩子：对账枚举完成，解析前暂停" in log_path.read_text(encoding="utf-8-sig")[log_off:])
                trans_a.chmod(0)
                wait_for(lambda: not request(url, "/api/scan_status").get("reconciling"), seconds=15)

                all_items = query(url, source="all")
                assert {trans_a.name, cached_b.name} == set(all_items), all_items
                trans_id = all_items[trans_a.name]["id"]

                # Active filters MUST exclude the transient record when it does not match!
                assert trans_a.name not in query(url, source="all", account=acct_b)
                assert trans_a.name not in query(url, source="all", qq="922222222")
                assert trans_a.name not in query(url, source="all", group="7000002")
                assert trans_a.name not in query(url, source="all", fav_only=True)
                assert trans_a.name not in query(url, source="all", starred_only=True)
                assert trans_a.name not in query(url, source="all", date_from="2026-01-01")
                assert trans_a.name not in query(url, source="all", family="NAI V5 Full")
                assert trans_a.name not in query(url, source="all", model="NovelAI Diffusion V5")
                assert trans_a.name not in query(url, source="all", prompt="cat", prompt_scope="pos")

                # Filters that DO match transient record must include it (plus keep_ids)!
                assert set(query(url, source="all", account=acct_a)) == {trans_a.name}
                assert set(query(url, source="all", qq="911111111")) == {trans_a.name}
                assert set(query(url, source="all", group="7000001")) == {trans_a.name}
                assert set(query(url, source="all", date_from="2024-06-14", date_to="2024-06-16")) == {trans_a.name}
                assert set(query(url, source="all", starred_only=True, keep_ids=[trans_id])) == {cached_b.name, trans_a.name}
        finally:
            if trans_a.exists():
                trans_a.chmod(trans_mode)

        # Also verify subdir filter for transient file in a normal folder library
        sub_home = home / "folder_sub_trans"
        (sub_home / "sub_keep").mkdir(parents=True)
        (sub_home / "sub_other").mkdir(parents=True)
        sub_cached = sub_home / "sub_other" / "cached.png"
        png(sub_cached, {"Software": "NovelAI", "Description": "cached sub"})
        sub_data = home / "state_sub"
        with backend(binary, home, sub_data) as (_, url, _):
            scan(url, sub_home, ai_only=False)
        sub_trans = sub_home / "sub_keep" / "denied_sub.png"
        png(sub_trans, {})
        sub_mode = stat.S_IMODE(sub_trans.stat().st_mode)
        sub_log = sub_data / "运行日志.log"
        sub_off = len(sub_log.read_text(encoding="utf-8-sig"))
        try:
            with backend(binary, home, sub_data, env={
                "KOKOMI_TEST_RECONCILE_DELAY_MS": "200",
                "KOKOMI_TEST_RECONCILE_PAUSE_BEFORE_PARSE_MS": "2000",
            }) as (_, url, _):
                wait_for(lambda: "测试钩子：对账枚举完成，解析前暂停" in sub_log.read_text(encoding="utf-8-sig")[sub_off:])
                sub_trans.chmod(0)
                wait_for(lambda: not request(url, "/api/scan_status").get("reconciling"), seconds=15)
                assert set(query(url, source="all", subdir="sub_other")) == {sub_cached.name}
                assert set(query(url, source="all", subdir="sub_keep")) == {sub_trans.name}
        finally:
            if sub_trans.exists():
                sub_trans.chmod(sub_mode)
        print("PASS transient unreadable records honor all FilterSpec predicates (account/qq/group/fav/star/date/family/model/prompt/subdir)")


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


def test_sqlite_v2_migration_and_stable_logical_ids(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-sqlite-v2-") as tmp:
        home = Path(tmp).resolve()
        lib = home / "迁移与稳态库"
        ori_dir = lib / "nt_data" / "Pic" / "2026-11" / "Ori"
        thumb_dir = lib / "nt_data" / "Pic" / "2026-11" / "Thumb"
        ori_dir.mkdir(parents=True)
        thumb_dir.mkdir(parents=True)
        data = home / "state"
        data.mkdir()

        md5_promo = "11112222333344445555666677778888"
        md5_up = "9999aaaabbbbccccddddeeeeffff0000"
        ori_promo = ori_dir / f"{md5_promo}.png"
        thumb_promo = thumb_dir / f"{md5_promo}_720.png"
        thumb_up = thumb_dir / f"{md5_up}.png"
        ori_up = ori_dir / f"{md5_up}.png"
        anim_path = lib / "anim_disguised.jpg"
        plain_other = lib / "plain_other.png"

        long_prompt = " ".join(["starlight"] * 400)
        png(ori_promo, {"Software": "NovelAI", "Source": "nai-diffusion-4-5-full", "Description": long_prompt, "Comment": {"prompt": long_prompt}})
        png(thumb_promo, {})
        png(thumb_up, {})
        png(plain_other, {})
        g1 = Image.new("RGB", (48, 48), (10, 120, 200))
        g2 = Image.new("RGB", (48, 48), (200, 120, 10))
        g1.save(anim_path, format="GIF", save_all=True, append_images=[g2], duration=100, loop=0)

        fixed_ns = 1770000000_000_000_000
        for p in (ori_promo, thumb_promo, thumb_up, anim_path, plain_other):
            os.utime(p, ns=(fixed_ns, fixed_ns))
        fixed_ticks = _ticks_from_ns(fixed_ns)

        # Pre-seed v1 SQLite cache_entries + TSVs.
        sqlite_path = data / "tiefsee_filter_cache.sqlite"
        with sqlite3.connect(str(sqlite_path)) as conn:
            conn.executescript("""
                CREATE TABLE cache_meta (key TEXT PRIMARY KEY, value TEXT NOT NULL) WITHOUT ROWID;
                CREATE TABLE cache_entries (
                    path TEXT PRIMARY KEY, mtime INTEGER NOT NULL, size INTEGER NOT NULL,
                    cache_ver INTEGER NOT NULL, model_ver INTEGER NOT NULL,
                    source TEXT NOT NULL, model TEXT NOT NULL, prompt TEXT NOT NULL,
                    sender_qq TEXT NOT NULL, md5 TEXT NOT NULL
                ) WITHOUT ROWID;
            """)
            conn.execute("INSERT INTO cache_meta(key, value) VALUES ('jsonl_migrated', '1')")
            conn.execute("INSERT INTO cache_meta(key, value) VALUES (?, '1')", ("root_scanned:" + str(lib),))
            for p, src, mdl, pr, qq, m in [
                (ori_promo, "novelai", "nai-diffusion-4-5-full", long_prompt, "", md5_promo),
                (thumb_promo, "none", "", "", "912345001", md5_promo),
                (thumb_up, "none", "", "", "912345002", md5_up),
                (anim_path, "none", "", "", "", ""),
                (plain_other, "none", "", "", "", ""),
            ]:
                conn.execute(
                    "INSERT INTO cache_entries(path, mtime, size, cache_ver, model_ver, source, model, prompt, sender_qq, md5) VALUES (?, ?, ?, 12, 5, ?, ?, ?, ?, ?)",
                    (str(p), fixed_ticks, p.stat().st_size, src, mdl, pr, qq, m),
                )
            conn.commit()

        (data / "image_anim.tsv").write_text(f"{anim_path}|{fixed_ticks}|{anim_path.stat().st_size}\tg\n", encoding="utf-8")
        (data / "tomato_checked.tsv").write_text(f"{plain_other}|{fixed_ticks}|{plain_other.stat().st_size}\t0\t2\n", encoding="utf-8")
        (data / "image_hashes.tsv").write_text(f"p:{plain_other}|{fixed_ticks}|{plain_other.stat().st_size}\t0000000000000001\t0000000000000002\n", encoding="utf-8")

        (data / "tiefsee_filter_config.json").write_text(json.dumps({
            "auto_check_update": False, "auto_sync_qce": False, "ai_only": True,
            "last_folder": str(lib), "last_recursive": True, "last_stealth": True,
            "fast_alpha_only": True, "dedupe_ori_thumb": True,
        }))

        with backend(binary, home, data) as (_, url, _):
            wait_for(lambda: (st := request(url, "/api/scan_status")) and st.get("folder") and not st["scanning"] and not st.get("reconciling"))
            with sqlite3.connect(f"file:{sqlite_path}?mode=ro", uri=True) as conn:
                schema_ver = conn.execute("SELECT value FROM cache_meta WHERE key = 'schema_version'").fetchone()
                assert schema_ver and schema_ver[0] == "2", schema_ver
                legacy_tbl = conn.execute("SELECT name FROM sqlite_master WHERE type='table' AND name='cache_entries'").fetchone()
                assert legacy_tbl is None, "v1 cache_entries must be dropped after migration"
                file_rows = {row[0]: row[1:] for row in conn.execute("SELECT path, source, qq_media_key FROM file")}
                assert len(file_rows) == 5, file_rows
                payload_row = conn.execute(
                    "SELECT fp.prompt FROM file_payload fp JOIN file f ON f.file_id = fp.file_id WHERE f.path = ?",
                    (str(ori_promo),),
                ).fetchone()
                assert payload_row and payload_row[0] == long_prompt
                anim_row = conn.execute(
                    "SELECT fa.anim_kind FROM file_analysis fa JOIN file f ON f.file_id = fa.file_id WHERE f.path = ?",
                    (str(anim_path),),
                ).fetchone()
                assert anim_row and anim_row[0] == "g", anim_row
                tomato_row = conn.execute(
                    "SELECT fa.tomato_state, fa.sim_state FROM file_analysis fa JOIN file f ON f.file_id = fa.file_id WHERE f.path = ?",
                    (str(plain_other),),
                ).fetchone()
                assert tomato_row == (0, 1), tomato_row

            all_items = query(url, source="all")
            assert set(all_items) == {ori_promo.name, thumb_up.name, anim_path.name, plain_other.name}, all_items
            promo_item = all_items[ori_promo.name]
            up_item = all_items[thumb_up.name]
            promo_id = promo_item["id"]
            up_id = up_item["id"]
            assert promo_id > 0 and up_id > 0 and promo_id != up_id
            assert promo_item["sender_qq"] == "912345001", f"Ori must merge sender_qq from Thumb sibling: {promo_item}"
            assert promo_item["prompt_len"] == len(long_prompt) and len(promo_item["prompt"]) <= 245
            assert request(url, f"/api/prompt_detail?id={promo_id}")["raw"] == long_prompt
            assert request(url, "/api/star", {"ids": [promo_id, up_id], "starred": True})["ok"]

            # 1) Ori deleted -> Thumb promoted with SAME stable positive id!
            ori_promo.unlink()
            wait_for(lambda: (it := query(url, source="all").get(thumb_promo.name)) and it["origin_tag"] == "thumb")
            promoted = query(url, source="all")[thumb_promo.name]
            assert promoted["id"] == promo_id, (promoted, promo_id)
            assert promoted["starred"] is True
            assert promoted["sender_qq"] == "912345001"
            assert request(url, "/api/query", {"source": "all", "jump_id": promo_id})["jump_id"] == promo_id
            assert [x["id"] for x in request(url, "/api/query", {"source": "all", "only_ids": [promo_id]})["items"]] == [promo_id]
            assert request(url, f"/api/img?id={promo_id}") == thumb_promo.read_bytes()
            assert request(url, f"/api/drag_info?id={promo_id}")["id"] == promo_id

            # 2) Thumb upgraded by arriving Ori -> SAME stable positive id!
            png(ori_up, {"Software": "NovelAI", "Source": "nai-diffusion-4-5-full", "Description": "upgraded ori prompt"})
            wait_for(lambda: (it := query(url, source="all").get(ori_up.name)) and it["origin_tag"] == "ori")
            upgraded = query(url, source="all")[ori_up.name]
            assert upgraded["id"] == up_id, (upgraded, up_id)
            assert upgraded["starred"] is True
            assert upgraded["sender_qq"] == "912345002"
            assert request(url, f"/api/prompt_detail?id={up_id}")["positive"] == "upgraded ori prompt"
            assert request(url, "/api/query", {"source": "all", "jump_id": up_id})["jump_id"] == up_id
            assert [x["id"] for x in request(url, "/api/query", {"source": "all", "only_ids": [up_id]})["items"]] == [up_id]
            assert request(url, f"/api/img?id={up_id}") == ori_up.read_bytes()

        # 3) Cold restart preserves the exact same stable ids from SQLite!
        with backend(binary, home, data) as (_, url, _):
            wait_for(lambda: (st := request(url, "/api/scan_status")) and st.get("folder") and not st["scanning"] and not st.get("reconciling"))
            restarted = query(url, source="all")
            assert restarted[thumb_promo.name]["id"] == promo_id, restarted[thumb_promo.name]
            assert restarted[ori_up.name]["id"] == up_id, restarted[ori_up.name]
        print("PASS v1->v2 lossless SQLite migration, lazy file_payload, and stable IDs across Ori<->Thumb transitions and restart")


def test_sqlite_v2_query_and_facets_slice2(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-v2-slice2-") as tmp:
        home = Path(tmp).resolve()
        lib = home / "v2_query_lib"
        lib.mkdir()
        data = home / "state"

        # Create 24 images with identical mtime + 1 older image so page_size=20 crosses a real page boundary.
        same_ns = 1771000000_000_000_000
        a_path = lib / "t_a.png"
        b_path = lib / "t_b.png"
        c_path = lib / "t_c.png"
        d_path = lib / "t_d.png"
        png(a_path, {"Software": "NovelAI", "Source": "NovelAI Diffusion V5 0ADF9AB7", "Description": "1girl, short_hair, sky", "Comment": {"prompt": "1girl, short_hair, sky", "uc": "red_eyes"}})
        png(b_path, {"Software": "NovelAI", "Source": "NovelAI Diffusion V5 0ADF9AB7", "Description": "girl, long hair, ocean", "Comment": {"prompt": "girl, long hair, ocean", "uc": "blur"}})
        png(c_path, {"Software": "NovelAI", "Source": "NovelAI Diffusion V4 Full", "Description": "solo, sky", "Comment": {"prompt": "solo, sky", "uc": "red_eyes"}})
        png(d_path, {})
        same_paths = [a_path, b_path, c_path, d_path]
        plain_bytes = d_path.read_bytes()
        for idx in range(20):
            sp = lib / f"t_extra_{idx:02d}.png"
            sp.write_bytes(plain_bytes)
            same_paths.append(sp)
        for p in same_paths:
            os.utime(p, ns=(same_ns, same_ns))

        # Older item on a distinct UTC/local day for jump_date verification.
        e_path = lib / "t_e_older.png"
        png(e_path, {"Software": "NovelAI", "Source": "NovelAI Diffusion V5 0ADF9AB7", "Description": "portrait, flower", "Comment": {"prompt": "portrait, flower", "uc": "noise"}})
        older_ns = 1768000000_000_000_000
        os.utime(e_path, ns=(older_ns, older_ns))

        with backend(binary, home, data) as (_, url, _):
            recs = scan(url, lib)
            assert len(recs) == 25, len(recs)

            # 1) Exact tag matching vs SQL instr pre-screen + scope total accuracy.
            q_girl = request(url, "/api/query", {"source": "all", "prompt": '"girl"'})
            assert q_girl["total"] == 1 and [x["name"] for x in q_girl["items"]] == ["t_b.png"], q_girl

            q_long = request(url, "/api/query", {"source": "all", "prompt": '"long_hair"'})
            assert q_long["total"] == 1 and [x["name"] for x in q_long["items"]] == ["t_b.png"], q_long

            q_exc_girl = request(url, "/api/query", {"source": "all", "prompt": 'sky -"girl"'})
            assert q_exc_girl["total"] == 2 and {x["name"] for x in q_exc_girl["items"]} == {"t_a.png", "t_c.png"}, q_exc_girl

            q_neg_pos = request(url, "/api/query", {"source": "all", "prompt": "red_eyes", "prompt_scope": "pos"})
            assert q_neg_pos["total"] == 0 and q_neg_pos["items"] == [], q_neg_pos

            q_neg_only = request(url, "/api/query", {"source": "all", "prompt": "red_eyes", "prompt_scope": "neg"})
            assert q_neg_only["total"] == 2 and {x["name"] for x in q_neg_only["items"]} == {"t_a.png", "t_c.png"}, q_neg_only

            q_all_scope = request(url, "/api/query", {"source": "all", "prompt": "red_eyes", "prompt_scope": "all"})
            assert q_all_scope["total"] == 2 and {x["name"] for x in q_all_scope["items"]} == {"t_a.png", "t_c.png"}, q_all_scope

            # 2) Deterministic id DESC tie-break across real 2-page pagination for identical display_time.
            for sort_mode in ("new", "old"):
                p1 = request(url, "/api/query", {"source": "all", "sort": sort_mode, "page": 1, "page_size": 20})
                p2 = request(url, "/api/query", {"source": "all", "sort": sort_mode, "page": 2, "page_size": 20})
                assert p1["pages"] == 2 and len(p1["items"]) == 20 and len(p2["items"]) == 5, (sort_mode, p1["pages"], len(p1["items"]), len(p2["items"]))
                all_paged = p1["items"] + p2["items"]
                assert len({x["id"] for x in all_paged}) == 25, all_paged
                same_day = [x for x in all_paged if x["name"] != "t_e_older.png"]
                assert [x["id"] for x in same_day] == sorted([x["id"] for x in same_day], reverse=True), (sort_mode, same_day)

            # 3) only_ids, starred_only + keep_ids, jump_id, jump_date.
            star_id = recs["t_a.png"]["id"]
            keep_id = recs["t_c.png"]["id"]
            assert request(url, "/api/star", {"ids": [star_id], "starred": True})["ok"]
            st_q = request(url, "/api/query", {"source": "all", "starred_only": True, "keep_ids": [keep_id]})
            assert {x["name"] for x in st_q["items"]} == {"t_a.png", "t_c.png"}, st_q

            only_q = request(url, "/api/query", {"source": "all", "only_ids": [recs["t_e_older.png"]["id"], keep_id]})
            assert only_q["total"] == 2 and {x["id"] for x in only_q["items"]} == {recs["t_e_older.png"]["id"], keep_id}, only_q

            older_date = recs["t_e_older.png"]["date"][:10]
            jd = request(url, "/api/query", {"source": "all", "sort": "new", "page_size": 20, "jump_date": older_date})
            assert jd["page"] == 2 and jd.get("jump_id") == recs["t_e_older.png"]["id"], jd

            ji = request(url, "/api/query", {"source": "all", "sort": "new", "page_size": 20, "jump_id": recs["t_e_older.png"]["id"]})
            assert ji["page"] == 2 and ji.get("jump_id") == recs["t_e_older.png"]["id"], ji

            # 4) Facets consistency with non-AI present.
            facets = request(url, "/api/facets")
            assert facets["starred"] == 1, facets
            assert facets["origins"]["other"] == 25, facets
            fam_counts = {f["family"]: f["count"] for f in facets["families"]}
            assert fam_counts.get("NAI V5 Full") == 3 and fam_counts.get("NAI V4（其它）") == 1, facets
        print("PASS Slice 2 SQLite authoritative paging, exact text verification, tie-breaks, jump/keep/only_ids, and facets")


def test_virtual_multi_delete_and_lock_safety(binary):
    from PIL import Image
    with tempfile.TemporaryDirectory(prefix="kokomi-t4-delete-") as tmp:
        home = Path(tmp).resolve()
        qq_base = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ"
        acct_a = "nt_qq_del_alpha"
        acct_b = "nt_qq_del_bravo"
        pic_a = qq_base / acct_a / "nt_data/Pic"
        pic_b = qq_base / acct_b / "nt_data/Pic"
        (pic_a / "2026-06/Ori").mkdir(parents=True)
        (pic_b / "2026-06/Ori").mkdir(parents=True)

        img_a = pic_a / "2026-06/Ori/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.png"
        img_b = pic_b / "2026-06/Ori/bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb.png"
        png(img_a, {"Software": "NovelAI", "Description": "delete alpha"})
        png(img_b, {"Software": "NovelAI", "Description": "delete bravo"})

        data = home / "state"
        data.mkdir()
        (data / "tiefsee_filter_config.json").write_text(json.dumps({
            "auto_check_update": False, "auto_sync_qce": False, "ai_only": False,
        }))

        with backend(binary, home, data) as (_, url, _):
            # Build single A, custom multi AB, and qq_all
            r_a = request(url, "/api/scan", {"folder": str(pic_a), "kind": "qq_single", "recursive": True, "ai_only": False, "wait": True})
            assert r_a.get("ok"), r_a
            add_multi = request(url, "/api/folder_favs/add", {"kind": "qq_multi", "name": "AB 虚拟合集", "account_ids": [acct_a, acct_b]})
            assert add_multi.get("ok"), add_multi
            multi_fav = add_multi["added"]
            assert request(url, "/api/scan", {
                "folder": multi_fav["path"], "kind": "qq_multi", "library_id": multi_fav["library_id"],
                "account_ids": [acct_a, acct_b], "recursive": True, "ai_only": False, "wait": True,
            }).get("ok")
            wait_for(lambda: (st := request(url, "/api/scan_status")) and not st["scanning"])
            # Warm thumbnail of img_a
            first_id = request(url, "/api/query", {"source": "all"})["items"][0]["id"]
            assert len(request(url, f"/api/thumb?id={first_id}")) > 0

            r_all = request(url, "/api/scan", {"folder": "全部 QQ 账号", "kind": "qq_all", "recursive": True, "ai_only": False, "wait": True})
            assert r_all.get("ok"), r_all
            wait_for(lambda: (st := request(url, "/api/scan_status")) and not st["scanning"])

            # Active qq_all cannot be deleted
            assert "error" in request(url, "/api/library_delete", {"path": "全部 QQ 账号", "library_id": r_all["library_id"]})

            # Switch to qq_single A, then delete qq_multi and qq_all
            assert request(url, "/api/scan", {"folder": str(pic_a), "kind": "qq_single", "library_id": r_a["library_id"], "recursive": True, "ai_only": False, "wait": True}).get("ok")
            wait_for(lambda: (st := request(url, "/api/scan_status")) and not st["scanning"])

            prev_multi = request(url, "/api/library_delete_preview", {"path": multi_fav["path"], "library_id": multi_fav["library_id"]})
            assert prev_multi.get("ok") and prev_multi["thumbs"] == 0 and prev_multi["stars"] == 0, prev_multi
            del_multi = request(url, "/api/library_delete", {"path": multi_fav["path"], "library_id": multi_fav["library_id"]})
            assert del_multi.get("ok") and del_multi["thumbs"] == 0, del_multi

            del_all = request(url, "/api/library_delete", {"path": "全部 QQ 账号", "library_id": r_all["library_id"]})
            assert del_all.get("ok") and del_all["thumbs"] == 0, del_all

            # Active qq_single A still intact!
            assert len(request(url, "/api/query", {"source": "all"})["items"]) == 1

            # Concurrent lock/version safety: race switching to a second qq_multi vs deleting it
            from concurrent.futures import ThreadPoolExecutor
            add_multi2 = request(url, "/api/folder_favs/add", {"kind": "qq_multi", "name": "并发删除测试", "account_ids": [acct_a, acct_b]})
            assert add_multi2.get("ok"), add_multi2
            multi2_fav = add_multi2["added"]
            with ThreadPoolExecutor(max_workers=2) as pool:
                f_scan = pool.submit(request, url, "/api/scan", {
                    "folder": multi2_fav["path"], "kind": "qq_multi", "library_id": multi2_fav["library_id"],
                    "account_ids": [acct_a, acct_b], "recursive": True, "ai_only": False,
                })
                f_del = pool.submit(request, url, "/api/library_delete", {
                    "path": multi2_fav["path"], "library_id": multi2_fav["library_id"],
                })
                res_scan, res_del = f_scan.result(timeout=15), f_del.result(timeout=15)
            # Either delete succeeds (blocking or racing scan cleanly) OR scan activates first (blocking delete)
            if res_del.get("ok"):
                assert res_scan.get("ok") or "error" in res_scan, res_scan
            else:
                assert "error" in res_del and res_scan.get("ok"), (res_scan, res_del)
            wait_for(lambda: (st := request(url, "/api/scan_status")) and not st["scanning"] and not st.get("reconciling"), seconds=15)
            assert request(url, "/api/scan", {"folder": str(pic_a), "kind": "qq_single", "library_id": r_a["library_id"], "recursive": True, "ai_only": False, "wait": True}).get("ok")
            wait_for(lambda: (st := request(url, "/api/scan_status")) and not st["scanning"])
            fav_ids = {f.get("library_id") for f in request(url, "/api/config").get("folder_favs", [])}
            if multi2_fav["library_id"] in fav_ids:
                assert request(url, "/api/library_delete", {"path": multi2_fav["path"], "library_id": multi2_fav["library_id"]}).get("ok")

        sqlite_path = data / "tiefsee_filter_cache.sqlite"
        with sqlite3.connect(f"file:{sqlite_path}?mode=ro", uri=True) as conn:
            file_paths = {row[0] for row in conn.execute("SELECT path FROM file")}
            assert file_paths == {str(img_a), str(img_b)}, f"Virtual delete must NOT wipe underlying file rows: {file_paths}"
            lib_keys = {row[0] for row in conn.execute("SELECT DISTINCT library_key FROM library_image")}
            assert not any(multi_fav["library_id"] in k for k in lib_keys), lib_keys
            assert not any(r_all["library_id"] in k for k in lib_keys), lib_keys
            assert any(r_a["library_id"] in k for k in lib_keys), lib_keys
        print("PASS Slice 3 virtual qq_all/qq_multi projection-only delete preserves shared underlying rows and single library")


def test_virtual_fav_does_not_block_single_purge(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-fix-delete-") as tmp:
        home = Path(tmp).resolve()
        qq_base = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ"
        acct_a = "nt_qq_purge_a"
        acct_b = "nt_qq_purge_b"
        pic_a = qq_base / acct_a / "nt_data/Pic"
        pic_b = qq_base / acct_b / "nt_data/Pic"
        (pic_a / "2026-06/Ori").mkdir(parents=True)
        (pic_b / "2026-06/Ori").mkdir(parents=True)
        other_dir = home / "other_unrelated"
        other_dir.mkdir()

        img_a = pic_a / "2026-06/Ori/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.png"
        img_b = pic_b / "2026-06/Ori/bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb.png"
        img_other = other_dir / "other.png"
        png(img_a, {"Software": "NovelAI", "Description": "purge alpha"})
        png(img_b, {"Software": "NovelAI", "Description": "purge bravo"})
        png(img_other, {"Software": "NovelAI", "Description": "purge other"})

        data = home / "state"
        data.mkdir()
        (data / "tiefsee_filter_config.json").write_text(json.dumps({
            "auto_check_update": False, "auto_sync_qce": False, "ai_only": False, "sim_index": False,
        }), encoding="utf-8")
        sqlite_path = data / "tiefsee_filter_cache.sqlite"

        with backend(binary, home, data) as (_, url, _):
            r_a = request(url, "/api/scan", {"folder": str(pic_a), "kind": "qq_single", "recursive": True, "ai_only": False, "wait": True})
            assert r_a.get("ok"), r_a
            wait_for(lambda: not request(url, "/api/scan_status")["scanning"])

            r_b = request(url, "/api/scan", {"folder": str(pic_b), "kind": "qq_single", "recursive": True, "ai_only": False, "wait": True})
            assert r_b.get("ok"), r_b
            wait_for(lambda: not request(url, "/api/scan_status")["scanning"])

            r_all = request(url, "/api/scan", {"folder": "全部 QQ 账号", "kind": "qq_all", "recursive": True, "ai_only": False, "wait": True})
            assert r_all.get("ok"), r_all
            wait_for(lambda: not request(url, "/api/scan_status")["scanning"])

            # 1) Switch to unrelated folder so qq_all is INACTIVE -> deleting qq_single A MUST purge img_a!
            assert request(url, "/api/scan", {"folder": str(other_dir), "recursive": True, "ai_only": False, "wait": True}).get("ok")
            wait_for(lambda: not request(url, "/api/scan_status")["scanning"])

            prev_inactive = request(url, "/api/library_delete_preview", {"path": str(pic_a), "library_id": r_a["library_id"]})
            assert prev_inactive.get("ok") and prev_inactive["shared"] == 0 and prev_inactive["index"] >= 1, prev_inactive
            del_inactive = request(url, "/api/library_delete", {"path": str(pic_a), "library_id": r_a["library_id"]})
            assert del_inactive.get("ok") and del_inactive["index"] >= 1, del_inactive

            with sqlite3.connect(f"file:{sqlite_path}?mode=ro", uri=True) as conn:
                paths_now = {row[0] for row in conn.execute("SELECT path FROM file")}
            assert str(img_a) not in paths_now and {str(img_b), str(img_other)} <= paths_now, paths_now

            # 2) Re-add qq_single A, then make qq_all ACTIVE -> deleting qq_single A MUST keep img_a protected!
            r_a2 = request(url, "/api/scan", {"folder": str(pic_a), "kind": "qq_single", "recursive": True, "ai_only": False, "wait": True})
            assert r_a2.get("ok"), r_a2
            wait_for(lambda: not request(url, "/api/scan_status")["scanning"])
            assert request(url, "/api/scan", {"folder": "全部 QQ 账号", "kind": "qq_all", "library_id": r_all["library_id"], "recursive": True, "ai_only": False, "wait": True}).get("ok")
            wait_for(lambda: not request(url, "/api/scan_status")["scanning"])

            prev_active = request(url, "/api/library_delete_preview", {"path": str(pic_a), "library_id": r_a2["library_id"]})
            assert prev_active.get("ok") and prev_active["shared"] >= 1 and prev_active["index"] == 0, prev_active
            del_active = request(url, "/api/library_delete", {"path": str(pic_a), "library_id": r_a2["library_id"]})
            assert del_active.get("ok") and del_active["index"] == 0, del_active

            with sqlite3.connect(f"file:{sqlite_path}?mode=ro", uri=True) as conn:
                paths_now = {row[0] for row in conn.execute("SELECT path FROM file")}
            assert str(img_a) in paths_now, paths_now

            # 3) Another physical library (e.g. parent folder of pic_a) sharing img_a also protects it when qq_all is inactive!
            r_a3 = request(url, "/api/scan", {"folder": str(pic_a), "kind": "qq_single", "recursive": True, "ai_only": False, "wait": True})
            assert r_a3.get("ok"), r_a3
            wait_for(lambda: not request(url, "/api/scan_status")["scanning"])
            r_parent = request(url, "/api/scan", {"folder": str(pic_a.parent), "kind": "folder", "recursive": True, "ai_only": False, "wait": True})
            assert r_parent.get("ok"), r_parent
            wait_for(lambda: not request(url, "/api/scan_status")["scanning"])
            assert request(url, "/api/scan", {"folder": str(other_dir), "recursive": True, "ai_only": False, "wait": True}).get("ok")
            wait_for(lambda: not request(url, "/api/scan_status")["scanning"])

            prev_shared = request(url, "/api/library_delete_preview", {"path": str(pic_a), "library_id": r_a3["library_id"]})
            assert prev_shared.get("ok") and prev_shared["shared"] >= 1 and prev_shared["index"] == 0, prev_shared
            del_shared = request(url, "/api/library_delete", {"path": str(pic_a), "library_id": r_a3["library_id"]})
            assert del_shared.get("ok") and del_shared["index"] == 0, del_shared

            with sqlite3.connect(f"file:{sqlite_path}?mode=ro", uri=True) as conn:
                paths_now = {row[0] for row in conn.execute("SELECT path FROM file")}
            assert str(img_a) in paths_now, paths_now
        print("PASS inactive qq_all does not block qq_single purge while active qq_all and sibling folder favorite protect shared cache rows")


def test_reconcile_subphase_profiling_and_accuracy(binary):
    import re
    with tempfile.TemporaryDirectory(prefix="kokomi-t5-slice1-") as tmp:
        home = Path(tmp).resolve()
        lib = home / "prof_lib"
        for d in ("sub_a", "sub_b", "sub_c", "sub_d"):
            (lib / d).mkdir(parents=True)
        for i in range(40):
            d = ("sub_a", "sub_b", "sub_c", "sub_d")[i % 4]
            png(lib / d / f"img_{i:02d}.png", {"Software": "NovelAI", "Description": f"seed-{i:02d}"})

        data = home / "state"
        data.mkdir()
        (data / "tiefsee_filter_config.json").write_text(json.dumps({
            "auto_check_update": False, "auto_sync_qce": False, "ai_only": False, "sim_index": False,
        }))
        with backend(binary, home, data) as (_, url, _):
            assert len(scan(url, lib, ai_only=False)) == 40

        # Mutate offline: delete 5, update 5, add 5 in new sub_e
        for i in range(5):
            d = ("sub_a", "sub_b", "sub_c", "sub_d")[i % 4]
            (lib / d / f"img_{i:02d}.png").unlink()
        for i in range(5, 10):
            d = ("sub_a", "sub_b", "sub_c", "sub_d")[i % 4]
            p = lib / d / f"img_{i:02d}.png"
            png(p, {"Software": "NovelAI", "Description": f"updated-{i:02d}"})
            now_t = time.time() + 20
            os.utime(p, (now_t, now_t))
        (lib / "sub_e").mkdir()
        for i in range(5):
            png(lib / "sub_e" / f"new_{i:02d}.png", {"Software": "NovelAI", "Description": f"added-{i:02d}"})

        with backend(binary, home, data) as (_, url, _):
            wait_for(lambda: (st := request(url, "/api/scan_status")).get("folder") and not st["scanning"] and not st.get("reconciling"), seconds=15)
            recs = query(url)
            expected = {f"img_{i:02d}.png" for i in range(5, 40)} | {f"new_{i:02d}.png" for i in range(5)}
            assert set(recs) == expected, (set(recs) - expected, expected - set(recs))
            for i in range(5, 10):
                detail = request(url, f"/api/prompt_detail?id={recs[f'img_{i:02d}.png']['id']}")
                assert detail["positive"] == f"updated-{i:02d}", detail

        log_text = (data / "运行日志.log").read_text(encoding="utf-8-sig")
        assert "[ERROR]" not in log_text, log_text
        reconcile_lines = [ln for ln in log_text.splitlines() if "后台对账完成 " in ln]
        assert reconcile_lines, log_text
        last_line = reconcile_lines[-1]
        for metric in ("totalMs=", "enumDirsMs=", "enumEntriesMs=", "sqliteDiffMs=", "deleteStaleMs=", "parseMs=", "publishMs="):
            assert re.search(metric + r"\d+", last_line), f"Missing {metric} in {last_line}"
        assert "新解析 10，移除 5" in last_line, last_line

        sqlite_path = data / "tiefsee_filter_cache.sqlite"
        with sqlite3.connect(f"file:{sqlite_path}?mode=ro", uri=True) as conn:
            eqp = " | ".join(
                row[3]
                for row in conn.execute(
                    "EXPLAIN QUERY PLAN SELECT dir_path, path, mtime, size, cache_ver, model_ver, source FROM file WHERE dir_path >= ?1 AND dir_path < ?2 ORDER BY dir_path;",
                    (str(lib) + "/", str(lib) + "0"),
                )
            )
            assert "COVERING INDEX idx_file_dir_cover" in eqp, eqp
        print("PASS Slice 1 reconcile sub-phase timing breakdown, covering index plan, and add/update/delete accuracy")


def test_reconcile_10k_benchmark(binary):
    import hashlib
    import re
    with tempfile.TemporaryDirectory(prefix="kokomi-t5-10k-bench-") as tmp:
        home = Path(tmp).resolve()
        pic = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ/nt_qq_bench/nt_data/Pic"
        dirs = []
        for year, months in ((2025, range(1, 13)), (2026, range(1, 9))):
            for m in months:
                for sub in ("Ori", "Thumb"):
                    d = pic / f"{year:04d}-{m:02d}" / sub
                    d.mkdir(parents=True)
                    dirs.append(d)
        assert len(dirs) == 40, len(dirs)

        seed_a = home / "bench_seed_a.png"
        png(seed_a, {"Software": "NovelAI", "Description": "bench-initial"})
        fixed_t = 1770000000
        os.utime(seed_a, (fixed_t, fixed_t))

        all_files = []
        for idx in range(10000):
            md5_hex = hashlib.md5(f"bench-init-{idx}".encode()).hexdigest()
            p = dirs[idx % 40] / f"{md5_hex}.png"
            os.link(seed_a, p)
            all_files.append(p)

        data = home / "state"
        data.mkdir()
        (data / "tiefsee_filter_config.json").write_text(json.dumps({
            "auto_check_update": False, "auto_sync_qce": False, "ai_only": False, "sim_index": False,
        }), encoding="utf-8")
        log_path = data / "运行日志.log"

        # 1) Initial 10k scan
        with backend(binary, home, data) as (_, url, _):
            assert request(url, "/api/scan", {
                "folder": str(pic), "kind": "qq_single", "recursive": True, "ai_only": False, "wait": True,
            }).get("ok")
            wait_for(lambda: (st := request(url, "/api/scan_status")) and not st["scanning"], seconds=45)
            assert request(url, "/api/query", {"source": "all"})["total"] == 10000

        # 2) Steady 0-delta reconcile benchmark
        log_off = len(log_path.read_text(encoding="utf-8-sig"))
        with backend(binary, home, data) as (_, url, _):
            wait_for(lambda: (st := request(url, "/api/scan_status")) and st.get("folder") and not st["scanning"] and not st.get("reconciling"), seconds=30)
            assert request(url, "/api/query", {"source": "all"})["total"] == 10000
        steady_log = log_path.read_text(encoding="utf-8-sig")[log_off:]
        steady_lines = [ln for ln in steady_log.splitlines() if "后台对账完成 " in ln]
        assert steady_lines, steady_log
        steady_line = steady_lines[-1]
        for metric in ("totalMs=", "enumDirsMs=", "enumEntriesMs=", "sqliteDiffMs=", "deleteStaleMs=", "parseMs=", "publishMs="):
            assert re.search(metric + r"\d+", steady_line), f"Missing {metric} in {steady_line}"
        assert "文件 10000" in steady_line and "新解析 0，移除 0" in steady_line, steady_line
        steady_total_ms = int(re.search(r"totalMs=(\d+)", steady_line).group(1))
        assert steady_total_ms < 15000, f"10k steady reconcile too slow: {steady_line}"

        # 3) Delta reconcile: 100 deleted, 100 updated (unlink before write to keep seed inode clean!), 100 added
        del_files = all_files[:100]
        upd_files = all_files[100:200]
        for p in del_files:
            p.unlink()
        upd_seed = home / "bench_seed_upd.png"
        png(upd_seed, {"Software": "NovelAI", "Description": "bench-updated"})
        os.utime(upd_seed, (fixed_t + 30, fixed_t + 30))
        for p in upd_files:
            p.unlink()
            os.link(upd_seed, p)
        add_dir = pic / "2026-09/Ori"
        add_dir.mkdir(parents=True)
        add_seed = home / "bench_seed_add.png"
        png(add_seed, {"Software": "NovelAI", "Description": "bench-added"})
        os.utime(add_seed, (fixed_t + 60, fixed_t + 60))
        add_files = []
        for idx in range(100):
            md5_hex = hashlib.md5(f"bench-add-{idx}".encode()).hexdigest()
            p = add_dir / f"{md5_hex}.png"
            os.link(add_seed, p)
            add_files.append(p)

        log_off2 = len(log_path.read_text(encoding="utf-8-sig"))
        with backend(binary, home, data) as (_, url, _):
            wait_for(lambda: (st := request(url, "/api/scan_status")) and st.get("folder") and not st["scanning"] and not st.get("reconciling"), seconds=30)
            q_all = request(url, "/api/query", {"source": "all"})
            assert q_all["total"] == 10000, q_all["total"]
            q_upd = request(url, "/api/query", {"source": "all", "prompt": '"bench-updated"'})
            assert q_upd["total"] == 100, q_upd["total"]
            q_add = request(url, "/api/query", {"source": "all", "prompt": '"bench-added"'})
            assert q_add["total"] == 100, q_add["total"]
            q_init = request(url, "/api/query", {"source": "all", "prompt": '"bench-initial"'})
            assert q_init["total"] == 9800, q_init["total"]

        full_log = log_path.read_text(encoding="utf-8-sig")
        assert "[ERROR]" not in full_log, full_log
        delta_lines = [ln for ln in full_log[log_off2:].splitlines() if "后台对账完成 " in ln]
        assert delta_lines, full_log[log_off2:]
        delta_line = delta_lines[-1]
        for metric in ("totalMs=", "enumDirsMs=", "enumEntriesMs=", "sqliteDiffMs=", "deleteStaleMs=", "parseMs=", "publishMs="):
            assert re.search(metric + r"\d+", delta_line), f"Missing {metric} in {delta_line}"
        assert "文件 10000" in delta_line and "新解析 200，移除 100" in delta_line, delta_line
        delta_total_ms = int(re.search(r"totalMs=(\d+)", delta_line).group(1))
        assert delta_total_ms < 15000, f"10k delta reconcile too slow: {delta_line}"
        steady_metrics = " ".join(re.findall(r"\w+Ms=\d+", steady_line))
        delta_metrics = " ".join(re.findall(r"\w+Ms=\d+", delta_line))
        print(f"PASS 10k synthetic reconcile benchmark (steady: {steady_metrics}; delta_100d_100u_100a: {delta_metrics}; 0 ERRORs)")


def test_12digit_and_all_appearances_sender_fav_consistency(binary):
    import hashlib
    qq1 = "910000000001"
    qq2 = "920000000002"
    qq3 = "930000000003"
    qq4 = "940000000004"
    qq5 = "950000000005"
    qq6 = "960000000006"
    grp12 = "980000000001"

    md5_main = "f1000000000000000000000000000001"

    with tempfile.TemporaryDirectory(prefix="kokomi-t6-s3-") as tmp:
        home = Path(tmp).resolve()
        pic = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ/nt_qq_t6/nt_data/Pic/2026-06/Ori"
        file_ori = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ/nt_qq_t6/nt_data/File/Ori"
        prefix_dir = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ/nt_qq_t6/nt_data/Pic/2026-06/Thumb"
        pic.mkdir(parents=True)
        file_ori.mkdir(parents=True)
        prefix_dir.mkdir(parents=True)

        png(pic / f"{md5_main}.png", {"Software": "NovelAI", "Description": "s3-main"})
        file_img = file_ori / "shared_doc_photo.png"
        png(file_img, {"Software": "NovelAI", "Description": "s3-file-match"})
        file_cmd5 = hashlib.md5(file_img.read_bytes()).hexdigest().lower()
        file_wrong_sz = file_ori / "shared_doc_photo_mismatch.png"
        # Different file size with same name/ext shouldn't match file_cmd5 unless md5 matches
        png(file_wrong_sz, {"Software": "NovelAI", "Description": "s3-file-wrong-size-padding-" + ("z" * 100)})

        png(prefix_dir / f"{qq5}_direct_prefix.png", {"Software": "NovelAI", "Description": "s3-12d-prefix"})
        png(prefix_dir / "legacy_12d.png", {"Software": "NovelAI", "Description": "s3-12d-legacy"})

        exports = home / "exports"
        exports.mkdir()
        t_base = 1770200000
        exp_file = exports / f"group_G12_{grp12}_20261112_140000.json"
        exp_file.write_text(json.dumps({
            "chatInfo": {"type": "group", "peerUid": grp12, "name": "Group12Digit", "selfUin": qq1},
            "messages": [
                {
                    "id": "m1", "timestamp": t_base + 100,
                    "sender": {"uin": qq1, "nickname": "NickOne"},
                    "content": {"elements": [{"type": "image", "data": {"md5": md5_main, "filename": md5_main + ".png"}}]},
                },
                {
                    "id": "m2", "timestamp": t_base + 200,
                    "sender": {"uin": qq2, "nickname": "NickTwo"},
                    "content": {"elements": [
                        {"type": "image", "data": {"md5": md5_main, "filename": md5_main + ".png"}},
                        {"type": "file", "data": {"filename": "shared_doc_photo.png", "md5": file_cmd5, "fileSize": file_img.stat().st_size}},
                    ]},
                },
                {
                    "id": "m3", "timestamp": t_base + 300,
                    "sender": {"uin": qq3, "nickname": "NickThree"},
                    "content": {"elements": [
                        {"type": "forward", "data": {"messages": [
                            {
                                "id": "m3-in", "timestamp": t_base + 250,
                                "sender": {"uin": qq3, "nickname": "NickThree"},
                                "content": {"elements": [
                                    {"type": "image", "data": {"md5": md5_main, "filename": md5_main + ".png"}},
                                    {"type": "file", "data": {"filename": "shared_doc_photo.png", "md5": file_cmd5, "fileSize": file_img.stat().st_size}},
                                ]},
                            }
                        ]}},
                    ]},
                },
                {
                    "id": "m4", "timestamp": t_base + 400,
                    "sender": {"uin": qq1, "nickname": "NickOne"},
                    "content": {"elements": [
                        {"type": "reply", "data": {
                            "senderUin": qq4, "senderName": "QuoteOnlyFour", "timestamp": t_base + 350,
                            "previewElements": [{"type": "image", "data": {"md5": md5_main, "filename": md5_main + ".png"}}],
                        }},
                    ]},
                },
            ],
        }), encoding="utf-8")
        old_t = time.time() - 10
        os.utime(exp_file, (old_t, old_t))

        data = home / "state"
        data.mkdir()
        (data / "qq_map.json").write_bytes(b"\xef\xbb\xbf" + json.dumps({"legacy_12d": int(qq6)}).encode("utf-8"))
        (data / "tiefsee_filter_config.json").write_text(json.dumps({
            "auto_check_update": False, "auto_sync_qce": False, "ai_only": False, "sim_index": False,
        }), encoding="utf-8")

        with backend(binary, home, data) as (_, url, _):
            assert request(url, "/api/scan", {
                "folder": str(pic.parents[2]), "kind": "qq_single", "recursive": True, "ai_only": False,
            })["ok"]
            wait_for(lambda: (st := request(url, "/api/scan_status")) and not st["scanning"], seconds=15)

            assert request(url, "/api/qce/config", {
                "export_dir": str(exports), "groups": [grp12], "auto_sync_qce": False,
            })["ok"]
            cfg_saved = json.loads((data / "tiefsee_filter_config.json").read_text(encoding="utf-8-sig"))
            assert grp12 in cfg_saved["qce_export_groups"], cfg_saved

            sync_res = request(url, "/api/sync_qce_now", {})
            assert sync_res.get("ok") and sync_res.get("files") == 1, sync_res

            # 12-digit QQ queries: primary QQ1, non-primary direct QQ2, forward QQ3, quote-only QQ4, prefix QQ5, legacy numeric QQ6
            assert set(query(url, qq=qq1)) == {f"{md5_main}.png"}
            assert set(query(url, qq=qq2)) == {f"{md5_main}.png", "shared_doc_photo.png"}
            assert set(query(url, qq=qq3)) == {f"{md5_main}.png", "shared_doc_photo.png"}
            assert set(query(url, qq=qq4)) == set()
            assert set(query(url, qq=qq5)) == {f"{qq5}_direct_prefix.png"}
            assert set(query(url, qq=qq6)) == {"legacy_12d.png"}
            assert set(query(url, qq="NickTwo")) == {f"{md5_main}.png", "shared_doc_photo.png"}
            assert set(query(url, group=grp12)) == {f"{md5_main}.png", "shared_doc_photo.png"}

            # fav_counts consistency across /api/save_favs, /api/config, /api/scan_status, /api/query qq=, and /api/query fav_only
            all_favs = [{"qq": q, "note": ""} for q in (qq1, qq2, qq3, qq4, qq5, qq6)]
            save_res = request(url, "/api/save_favs", {"fav_qqs": all_favs})
            assert save_res["ok"], save_res
            cfg_counts = request(url, "/api/config")["fav_counts"]
            st_counts = request(url, "/api/scan_status")["fav_counts"]
            assert save_res["fav_counts"] == cfg_counts == st_counts, (save_res["fav_counts"], cfg_counts, st_counts)
            expected_counts = {qq1: 1, qq2: 2, qq3: 2, qq4: 0, qq5: 1, qq6: 1}
            for q, exp_cnt in expected_counts.items():
                assert cfg_counts.get(q) == exp_cnt, (q, cfg_counts, exp_cnt)
                assert request(url, "/api/query", {"qq": q, "source": "all"})["total"] == exp_cnt, q

            for q, exp_cnt in expected_counts.items():
                assert request(url, "/api/save_favs", {"fav_qqs": [{"qq": q, "note": ""}]})["fav_counts"][q] == exp_cnt
                fav_res = request(url, "/api/query", {"fav_only": True, "source": "all"})
                assert fav_res["total"] == exp_cnt, (q, fav_res)

        # Cold restart: _srcByMd5 in memory is unpopulated; /api/count and /api/batch_export (ResolveTargetRecordsMac)
        # MUST still match secondary 'd' (qq2) and forward 'f' (qq3) and fav_only cleanly!
        export_dir = home / "cold_export"
        export_dir.mkdir()
        with backend(binary, home, data) as (_, url2, _):
            wait_for(lambda: (st := request(url2, "/api/scan_status")) and not st["scanning"], seconds=15)
            assert request(url2, "/api/save_favs", {"fav_qqs": [{"qq": qq2, "note": ""}]})["ok"]
            cnt_qq2 = request(url2, "/api/count", {"qq": qq2, "source": "all"})["count"]
            cnt_qq3 = request(url2, "/api/count", {"qq": qq3, "source": "all"})["count"]
            cnt_fav = request(url2, "/api/count", {"fav_only": True, "source": "all"})["count"]
            assert cnt_qq2 == 2, f"Cold /api/count qq2 mismatch: {cnt_qq2}"
            assert cnt_qq3 == 2, f"Cold /api/count qq3 mismatch: {cnt_qq3}"
            assert cnt_fav == 2, f"Cold /api/count fav_only mismatch: {cnt_fav}"
            exp_res = request(url2, "/api/batch_export", {"mode": "copy", "target_dir": str(export_dir), "qq": qq3, "source": "all"})
            assert exp_res.get("ok") and exp_res.get("ok_count") == 2, exp_res

        log_text = (data / "运行日志.log").read_text(encoding="utf-8-sig")
        assert grp12 not in log_text, "12-digit group ID leaked into log!"
        for q in (qq1, qq2, qq3, qq4, qq5, qq6):
            assert q not in log_text, f"12-digit QQ {q} leaked into log!"
        print("PASS Slice 3 12-digit QQ/group IDs, all-appearances sender filter ('d'/'f' vs 'q'), fav_counts == fav_only == qq, and log redaction")


def test_timeline_cross_month_and_primary_alignment(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-t9-timeline-") as tmp:
        home = Path(tmp).resolve()
        qq_base = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ"
        pic = qq_base / "nt_qq_t9timeline001/nt_data/Pic"
        (pic / "2026-11/Ori").mkdir(parents=True)
        (pic / "2024-02/Ori").mkdir(parents=True)
        normal_sub = home / "普通目录/2026-11"
        normal_sub.mkdir(parents=True)

        md5_after = "d1000000000000000000000000000001"
        md5_before = "d1000000000000000000000000000002"
        md5_leap = "d1000000000000000000000000000003"
        md5_in_month = "d1000000000000000000000000000004"
        md5_quote_zero = "d1000000000000000000000000000005"
        md5_primary_align = "d1000000000000000000000000000006"

        p_after = pic / "2026-11/Ori" / f"{md5_after}.png"
        p_before = pic / "2026-11/Ori" / f"{md5_before}.png"
        p_leap = pic / "2024-02/Ori" / f"{md5_leap}.png"
        p_in_month = pic / "2026-11/Ori" / f"{md5_in_month}.png"
        p_quote_zero = pic / "2026-11/Ori" / f"{md5_quote_zero}.png"
        p_primary = pic / "2026-11/Ori" / f"{md5_primary_align}.png"
        p_normal = normal_sub / "normal_folder.png"

        for p, desc in (
            (p_after, "after"), (p_before, "before"), (p_leap, "leap"),
            (p_in_month, "in_month"), (p_quote_zero, "quote_zero"), (p_primary, "primary_align"),
            (p_normal, "normal_folder"),
        ):
            png(p, {"Software": "NovelAI", "Description": desc})

        ts_dec = datetime(2026, 12, 1, 9, 30, 0).timestamp()
        ts_oct = datetime(2026, 10, 28, 14, 0, 0).timestamp()
        ts_mar24 = datetime(2024, 3, 2, 10, 0, 0).timestamp()
        ts_nov15 = datetime(2026, 11, 15, 12, 20, 0).timestamp()
        os.utime(p_after, (ts_dec, ts_dec))
        os.utime(p_before, (ts_oct, ts_oct))
        os.utime(p_leap, (ts_mar24, ts_mar24))
        os.utime(p_in_month, (ts_nov15, ts_nov15))
        os.utime(p_quote_zero, (ts_dec, ts_dec))
        os.utime(p_primary, (ts_dec, ts_dec))
        os.utime(p_normal, (ts_dec, ts_dec))

        exports = home / "exports"
        exports.mkdir()
        ts_reply_later = int(datetime(2026, 12, 5, 15, 0, 0).timestamp())
        ts_q_early = int(datetime(2025, 5, 1, 10, 0, 0).timestamp())
        ts_d_late = int(datetime(2026, 11, 10, 12, 34, 0).timestamp())

        # Export 1 (Group 910101): quote-only with missing origTime (0), and 'q' on 2025-05-01 for md5_primary_align
        exp1 = exports / "group_TimelineOne_910101_20261112_100000.json"
        exp1.write_text(json.dumps({
            "chatInfo": {"type": "group", "peerUid": "910101", "name": "TimelineGroup1"},
            "messages": [
                {
                    "id": "m-q0", "timestamp": ts_reply_later,
                    "sender": {"uin": "910002", "nickname": "Replier"},
                    "content": {"elements": [{"type": "reply", "data": {
                        "senderUin": "910001", "senderName": "OrigAuthor", "timestamp": 0,
                        "previewElements": [{"type": "image", "data": {"md5": md5_quote_zero, "filename": f"{md5_quote_zero}.png"}}],
                    }}]},
                },
                {
                    "id": "m-q1", "timestamp": ts_reply_later,
                    "sender": {"uin": "910003", "nickname": "Quoter"},
                    "content": {"elements": [{"type": "reply", "data": {
                        "senderUin": "910001", "senderName": "QuotedSender", "timestamp": ts_q_early,
                        "previewElements": [{"type": "image", "data": {"md5": md5_primary_align, "filename": f"{md5_primary_align}.png"}}],
                    }}]},
                },
            ],
        }), encoding="utf-8")
        old_exp_ts = time.time() - 10
        os.utime(exp1, (old_exp_ts, old_exp_ts))

        data = home / "state"
        data.mkdir()
        (data / "tiefsee_filter_config.json").write_text(json.dumps({
            "auto_check_update": False, "auto_sync_qce": False, "qce_export_dir": str(exports),
        }))

        with backend(binary, home, data) as (_, url, _):
            # Verify non-QQ folder stays mtime
            n_recs = scan(url, normal_sub, ai_only=False, dedupe=False)
            n_it = n_recs["normal_folder.png"]
            assert n_it["date"] == "2026-12-01 09:30", n_it
            assert n_it["time_source"] == "mtime", n_it

            # Sync Export 1, then scan QQ Pic root
            assert request(url, "/api/sync_qce_now", {}).get("files") == 1
            recs = scan(url, pic, ai_only=False, dedupe=False)

            it_after = recs[f"{md5_after}.png"]
            assert it_after["date"] == "2026-11-30 23:59", it_after
            assert it_after["time_source"] == "qq_month", it_after

            it_before = recs[f"{md5_before}.png"]
            assert it_before["date"] == "2026-11-01 00:00", it_before
            assert it_before["time_source"] == "qq_month", it_before

            it_leap = recs[f"{md5_leap}.png"]
            assert it_leap["date"] == "2024-02-29 23:59", it_leap
            assert it_leap["time_source"] == "qq_month", it_leap

            it_in = recs[f"{md5_in_month}.png"]
            assert it_in["date"] == "2026-11-15 12:20", it_in
            assert it_in["time_source"] == "mtime", it_in

            it_q0 = recs[f"{md5_quote_zero}.png"]
            assert it_q0["date"] == "2026-11-30 23:59", it_q0
            assert it_q0["time_source"] == "qq_month", it_q0
            src_q0 = request(url, f"/api/image_sources?id={it_q0['id']}")
            assert src_q0["found"] and src_q0["primary"]["kind"] == "q" and src_q0["primary"]["time"] == "", src_q0

            it_p1 = recs[f"{md5_primary_align}.png"]
            assert it_p1["date"] == "2025-05-01 10:00", it_p1
            assert it_p1["time_source"] == "chat", it_p1

            # Import Group 2 (910102) with later direct send ('d' at 2026-11-10 12:34) -> 'd' wins primary!
            exp2 = exports / "group_TimelineTwo_910102_20261112_110000.json"
            exp2.write_text(json.dumps({
                "chatInfo": {"type": "group", "peerUid": "910102", "name": "TimelineGroup2"},
                "messages": [{
                    "id": "m-d2", "timestamp": ts_d_late,
                    "sender": {"uin": "910004", "nickname": "DirectSender"},
                    "content": {"elements": [{"type": "image", "data": {"md5": md5_primary_align, "filename": f"{md5_primary_align}.png"}}]},
                }],
            }), encoding="utf-8")
            os.utime(exp2, (old_exp_ts, old_exp_ts))
            assert request(url, "/api/sync_qce_now", {}).get("files") == 1

            it_p2 = query(url, source="all")[f"{md5_primary_align}.png"]
            src_p2 = request(url, f"/api/image_sources?id={it_p2['id']}")
            assert src_p2["found"] and src_p2["primary"]["kind"] == "d" and src_p2["primary"]["qq"] == "910004", src_p2
            assert src_p2["primary"]["time"] == "2026-11-10 12:34", src_p2
            assert it_p2["date"] == "2026-11-10 12:34", it_p2
            assert it_p2["time_source"] == "chat", it_p2

        # Warm SQLite reload must preserve identical aligned dates and time_source
        with backend(binary, home, data) as (_, url, _):
            wait_for(lambda: (st := request(url, "/api/scan_status")) and st.get("folder") and not st["scanning"])
            items = query(url, source="all")
            assert items[f"{md5_after}.png"]["date"] == "2026-11-30 23:59" and items[f"{md5_after}.png"]["time_source"] == "qq_month"
            assert items[f"{md5_before}.png"]["date"] == "2026-11-01 00:00" and items[f"{md5_before}.png"]["time_source"] == "qq_month"
            assert items[f"{md5_leap}.png"]["date"] == "2024-02-29 23:59" and items[f"{md5_leap}.png"]["time_source"] == "qq_month"
            assert items[f"{md5_in_month}.png"]["date"] == "2026-11-15 12:20" and items[f"{md5_in_month}.png"]["time_source"] == "mtime"
            assert items[f"{md5_quote_zero}.png"]["date"] == "2026-11-30 23:59" and items[f"{md5_quote_zero}.png"]["time_source"] == "qq_month"
            assert items[f"{md5_primary_align}.png"]["date"] == "2026-11-10 12:34" and items[f"{md5_primary_align}.png"]["time_source"] == "chat"

        # Simulate pre-Ticket-09 SQLite cache missing t9_timeline_align_v1 with stale 2026-11-01 display_hint -> auto-migrates
        stale_ticks = int(datetime(2026, 11, 1, 9, 30, 0).astimezone().timestamp() * 10_000_000) + 621355968000000000
        with sqlite3.connect(data / "tiefsee_filter_cache.sqlite") as conn:
            conn.execute("DELETE FROM cache_meta WHERE key = 't9_timeline_align_v1';")
            conn.execute("UPDATE file SET display_hint = ? WHERE path = ?;", (stale_ticks, str(p_after)))
            conn.execute("UPDATE library_image SET display_time = ? WHERE rep_path = ?;", (stale_ticks, str(p_after)))
            conn.commit()
        with backend(binary, home, data) as (_, url, _):
            wait_for(lambda: (st := request(url, "/api/scan_status")) and st.get("folder") and not st["scanning"])
            upgraded = query(url, source="all")[f"{md5_after}.png"]
            assert upgraded["date"] == "2026-11-30 23:59" and upgraded["time_source"] == "qq_month", upgraded
    print("PASS Slice 1 cross-month QQ folder clamp, leap-year Feb, missing-origTime guard, primary-date alignment, and time_source")


def _write_distinct_png(path, idx, meta=None):
    from PIL import Image, PngImagePlugin
    img = Image.new("RGB", (48, 48), ((idx * 37) % 256, (idx * 73) % 256, (idx * 131) % 256))
    for x in range(48):
        for y in range(48):
            if (x // 6 + y // 6 + idx) % 2 == 0:
                img.putpixel((x, y), (255 - ((idx * 29) % 200), (x * 5 + idx * 17) % 256, (y * 5 + idx * 41) % 256))
    info = PngImagePlugin.PngInfo()
    if meta:
        for k, v in meta.items():
            info.add_text(k, v if isinstance(v, str) else json.dumps(v, ensure_ascii=False))
    img.save(path, format="PNG", pnginfo=info)


def test_similar_source_lock_order_and_concurrency(binary):
    import hashlib
    import threading
    with tempfile.TemporaryDirectory(prefix="kokomi-t10-item1-") as tmp:
        home = Path(tmp)
        lib_a = home / "lib_a"
        lib_b = home / "lib_b"
        data = home / "state"
        lib_a.mkdir()
        lib_b.mkdir()
        data.mkdir()

        a_md5s = []
        for i in range(12):
            p = lib_a / f"a_{i:02d}.png"
            _write_distinct_png(p, i + 1, {"Software": "NovelAI", "Description": f"lock_a_{i}", "Comment": json.dumps({"prompt": f"tag_a_{i}"})})
            a_md5s.append((p, hashlib.md5(p.read_bytes()).hexdigest()))
        b_md5s = []
        for i in range(8):
            p = lib_b / f"b_{i:02d}.png"
            _write_distinct_png(p, i + 30, {"Software": "NovelAI", "Description": f"lock_b_{i}", "Comment": json.dumps({"prompt": f"tag_b_{i}"})})
            b_md5s.append((p, hashlib.md5(p.read_bytes()).hexdigest()))

        src_tsv = data / "image_sources.tsv"
        src_tsv.write_text(
            "#md5\tqq\tgroup\ttime\tkind\tactor\tmsg_id\n"
            + f"{a_md5s[3][1]}\t910001001\t810001001\t1770000100\td\t0\tmsg-a3\n"
            + f"{b_md5s[2][1]}\t910002002\t810001001\t1770000200\td\t0\tmsg-b2\n",
            encoding="utf-8",
        )
        drop_file = home / "drop_plain.png"
        _write_distinct_png(drop_file, 99)

        with backend(binary, home, data) as (_, url, _):
            assert len(scan(url, lib_b)) == 8
            wait_for(lambda: (st := request(url, "/api/scan_status")) and not st["scanning"] and st.get("sim_done", 0) >= 8, seconds=30)
            assert len(scan(url, lib_a)) == 12
            wait_for(lambda: (st := request(url, "/api/scan_status")) and not st["scanning"] and st.get("sim_done", 0) >= 12 and st.get("sim_all_done", 0) >= 20, seconds=30)

        # Restart so _macRecordLru is empty (page_size=1 avoids preloading rest of lib_a) and lib_b entries remain foreign (_fileId == 0)
        with backend(binary, home, data) as (_, url, _):
            wait_for(lambda: (st := request(url, "/api/scan_status")) and st.get("folder") and not st["scanning"], seconds=20)
            first_items = request(url, "/api/query", {"page": 1, "page_size": 1})["items"]
            target_id = first_items[0]["id"]

            # Immediate single check for both QuerySimilarRecordsMac (uncached + foreign) and /api/inspect_drop
            sim_res = request(url, "/api/query", {
                "similar_to": target_id,
                "similar_scope": "global",
                "similar_threshold": 64,
                "page_size": 100,
            })
            assert sim_res.get("total", 0) >= 12, sim_res
            from urllib.request import Request as _Req, urlopen as _urlopen
            _drop_req = _Req(url + "/api/inspect_drop", drop_file.read_bytes(), {"Content-Type": "application/octet-stream", "Origin": url})
            with _urlopen(_drop_req, timeout=5) as _resp:
                drop_res = json.loads(_resp.read())
            assert drop_res.get("ok"), drop_res

            # Concurrent hammer: QuerySimilarRecordsMac vs SqliteRefreshSourceArchiveMac + watch delta
            errors = []
            stop = threading.Event()

            def sim_worker():
                while not stop.is_set():
                    try:
                        res = request(url, "/api/query", {
                            "similar_to": target_id,
                            "similar_scope": "global",
                            "similar_threshold": 64,
                            "page_size": 100,
                        })
                        if not isinstance(res.get("items"), list):
                            errors.append(("bad_items", res))
                            break
                    except Exception as exc:
                        errors.append(("sim", repr(exc)))
                        break

            def src_watch_worker():
                n = 0
                while not stop.is_set() and n < 20:
                    try:
                        fake_md5 = hashlib.md5(f"conc-{n}".encode()).hexdigest()
                        with src_tsv.open("a", encoding="utf-8") as f:
                            f.write(f"{fake_md5}\t910003003\t810001001\t1770000300\td\t0\tmsg-c{n}\n")
                        now = time.time() + 10 + n
                        os.utime(src_tsv, (now, now))
                        p_tmp = lib_a / f"watch_{n}.png"
                        _write_distinct_png(p_tmp, 120 + n)
                        time.sleep(0.05)
                        p_tmp.unlink(missing_ok=True)
                        n += 1
                    except Exception as exc:
                        errors.append(("watch", repr(exc)))
                        break

            t1 = threading.Thread(target=sim_worker)
            t2 = threading.Thread(target=src_watch_worker)
            t1.start()
            t2.start()
            t2.join(timeout=15)
            stop.set()
            t1.join(timeout=10)
            assert not errors, errors

        log_text = (data / "运行日志.log").read_text(encoding="utf-8")
        err_lines = [ln for ln in log_text.splitlines() if "[ERROR]" in ln]
        assert not err_lines, err_lines
    print("PASS Item 1 QuerySimilarRecordsMac lock-order and concurrency safety")


def test_watch_delta_nested_tx_source_and_qqmap_sync(binary):
    import hashlib
    with tempfile.TemporaryDirectory(prefix="kokomi-t10-item2-") as tmp:
        home = Path(tmp)
        lib_a = home / "lib_a"
        data = home / "state"
        lib_a.mkdir()
        data.mkdir()

        seed = lib_a / "seed.png"
        _write_distinct_png(seed, 1)
        seed_md5 = hashlib.md5(seed.read_bytes()).hexdigest()

        src_tsv = data / "image_sources.tsv"
        src_tsv.write_text(
            "#md5\tqq\tgroup\ttime\tkind\tactor\tmsg_id\n"
            f"{seed_md5}\t910000001\t810000001\t1770000000\td\t0\tmsg-seed\n",
            encoding="utf-8",
        )
        qq_map_path = data / "qq_map.json"
        qq_map_path.write_text(json.dumps({seed_md5: "910000001"}), encoding="utf-8")
        (data / "tiefsee_filter_config.json").write_text(json.dumps({"auto_check_update": False, "qq_map_path": str(qq_map_path)}), encoding="utf-8")

        new_src_bytes_holder = lib_a / ".staging_src.tmp"
        _write_distinct_png(new_src_bytes_holder, 2, {"Software": "NovelAI", "Description": "new_src"})
        m_src = hashlib.md5(new_src_bytes_holder.read_bytes()).hexdigest()
        new_src_bytes_holder.unlink()

        new_map_bytes_holder = lib_a / ".staging_map.tmp"
        _write_distinct_png(new_map_bytes_holder, 3, {"Software": "NovelAI", "Description": "new_map"})
        m_map = hashlib.md5(new_map_bytes_holder.read_bytes()).hexdigest()
        new_map_bytes_holder.unlink()

        with backend(binary, home, data) as (_, url, _):
            assert len(scan(url, lib_a)) == 1
            wait_for(lambda: request(url, "/api/sync_health").get("watch_running", True), seconds=10)
            base_watch_ver = request(url, "/api/scan_status")["watch_version"]
            time.sleep(0.25)

            # Mutate image_sources.tsv and qq_map.json mtime RIGHT BEFORE live watch delta arrives
            # (and wait ONLY via /api/scan_status watch_version so /api/query never pre-syncs SQLite!)
            future = time.time() + 10
            src_tsv.write_text(
                "#md5\tqq\tgroup\ttime\tkind\tactor\tmsg_id\n"
                f"{seed_md5}\t910000001\t810000001\t1770000000\td\t0\tmsg-seed\n"
                f"{m_src}\t910004444\t810004444\t1770001111\td\t0\tmsg-new-src\n",
                encoding="utf-8",
            )
            os.utime(src_tsv, (future, future))
            qq_map_path.write_text(json.dumps({seed_md5: "910000001", m_map: "910005555"}), encoding="utf-8")
            os.utime(qq_map_path, (future, future))

            # Immediately drop matching files into watched directory (use md5 names so qq_media_key = md5 too)
            _write_distinct_png(lib_a / f"{m_src}.png", 2, {"Software": "NovelAI", "Description": "new_src"})
            _write_distinct_png(lib_a / f"{m_map}.png", 3, {"Software": "NovelAI", "Description": "new_map"})

            wait_for(lambda: request(url, "/api/scan_status")["watch_version"] > base_watch_ver, seconds=15)
            items = query(url)
            assert f"{m_src}.png" in items and f"{m_map}.png" in items, items
            assert items[f"{m_src}.png"]["sender_qq"] == "910004444", items[f"{m_src}.png"]
            assert items[f"{m_map}.png"]["sender_qq"] == "910005555", items[f"{m_map}.png"]

        with sqlite3.connect(data / "tiefsee_filter_cache.sqlite") as conn:
            file_rows = {Path(r[0]).name: r[1] for r in conn.execute("SELECT path, content_md5 FROM file")}
            lib_rows = {Path(r[0]).name: (r[1], r[2]) for r in conn.execute("SELECT rep_path, sender_qq, qq_media_key FROM library_image")}
            assert f"{m_src}.png" in file_rows and f"{m_map}.png" in file_rows, file_rows
            assert lib_rows.get(f"{m_src}.png") == ("910004444", m_src), lib_rows
            assert lib_rows.get(f"{m_map}.png") == ("910005555", m_map), lib_rows

        log_text = (data / "运行日志.log").read_text(encoding="utf-8")
        err_lines = [ln for ln in log_text.splitlines() if "[ERROR]" in ln]
        assert not err_lines and "within a transaction" not in log_text, err_lines
    print("PASS Item 2 watcher delta with changed image_sources.tsv and qq_map.json mtimes is nesting-safe")


def test_stale_scan_activation_and_lru_race(binary):
    import threading
    with tempfile.TemporaryDirectory(prefix="kokomi-t10-item3-") as tmp:
        home = Path(tmp)
        lib_a = home / "lib_a"
        lib_b = home / "lib_b"
        data = home / "state"
        lib_a.mkdir()
        lib_b.mkdir()
        data.mkdir()

        _write_distinct_png(lib_a / "a_00.png", 1, {"Software": "NovelAI", "Description": "alpha_only"})
        for i in range(5):
            _write_distinct_png(lib_b / f"b_{i:02d}.png", 10 + i, {"Software": "NovelAI", "Description": f"tag_old_v1_{i}"})

        # Part A: Stale scan activation cannot overwrite newly active library B's _currentLibraryKey / _stats
        with backend(binary, home, data, env={"KOKOMI_TEST_SCAN_ACTIVATE_ONCE_MS": "2200"}) as (_, url, _):
            assert request(url, "/api/scan", {"folder": str(lib_a), "recursive": True})["ok"]
            time.sleep(0.9)
            assert request(url, "/api/scan", {"folder": str(lib_b), "recursive": True})["ok"]
            wait_for(lambda: (st := request(url, "/api/scan_status"))
                     and Path(st.get("folder", "")).resolve() == lib_b.resolve() and not st["scanning"] and not st.get("reconciling"),
                     seconds=15)
            # Wait for Scan A to wake up from its 2200ms pre-activation pause and attempt stale activation
            time.sleep(2.0)
            st_after = request(url, "/api/scan_status")
            assert Path(st_after.get("folder", "")).resolve() == lib_b.resolve(), st_after
            assert st_after.get("stats", {}).get("all") == 5, st_after
            assert len(query(url)) == 5, query(url)

        # Part B: Stale QueryRecordsMac must NOT pollute newer _macProjCacheGen LRU entry after watch invalidation
        with backend(binary, home, data, env={"KOKOMI_TEST_QUERY_LRU_ONCE_MS": "1500"}) as (_, url, _):
            wait_for(lambda: (st := request(url, "/api/scan_status"))
                     and Path(st.get("folder", "")).resolve() == lib_b.resolve() and not st["scanning"] and not st.get("reconciling"),
                     seconds=15)
            wait_for(lambda: request(url, "/api/sync_health").get("watch_running", True), seconds=10)
            base_watch_ver = request(url, "/api/scan_status")["watch_version"]

            q_result = {}
            def slow_query():
                q_result["res"] = request(url, "/api/query", {"page": 1, "page_size": 50, "sort": "new"}, timeout=10)

            t_q = threading.Thread(target=slow_query)
            t_q.start()
            time.sleep(0.4)

            # While slow_query holds pre-invalidation snapshot, overwrite b_00.png with ComfyUI metadata and wait for watcher commit
            comfy_nodes = {
                "1": {"class_type": "CheckpointLoaderSimple", "inputs": {"ckpt_name": "fresh_ckpt_v2.safetensors"}},
                "2": {"class_type": "CLIPTextEncode", "inputs": {"text": "tag_new_v2_0"}},
                "3": {"class_type": "SaveImage", "inputs": {"images": ["1", 0]}},
            }
            _write_distinct_png(lib_b / "b_00.png", 99, {"prompt": comfy_nodes})
            wait_for(lambda: request(url, "/api/scan_status")["watch_version"] > base_watch_ver, seconds=15)

            t_q.join(timeout=10)
            assert "res" in q_result and len(q_result["res"]["items"]) == 5, q_result
            b0_item = next(it for it in q_result["res"]["items"] if it["name"] == "b_00.png")
            detail = request(url, f"/api/prompt_detail?id={b0_item['id']}")
            assert detail.get("source") == "comfyui", detail
            assert "tag_new_v2_0" in detail.get("positive", ""), detail
    print("PASS Item 3 stale scan activation guard and stale QueryRecordsMac LRU generation guard")


def _write_minimal_gif(path):
    # Minimal valid 1x1 animated 2-frame GIF89a
    path.write_bytes(
        b"GIF89a\x01\x00\x01\x00\x80\x00\x00\x00\x00\x00\xff\xff\xff"
        b"!\xff\x0bNETSCAPE2.0\x03\x01\x00\x00\x00"
        b"!\xf9\x04\x04\x05\x00\x00\x00,\x00\x00\x00\x00\x01\x00\x01\x00\x00\x02\x02D\x01\x00"
        b"!\xf9\x04\x04\x05\x00\x00\x00,\x00\x00\x00\x00\x01\x00\x01\x00\x00\x02\x02L\x01\x00;"
    )


def _write_large_plain_png(path, seed=1):
    import hashlib
    from PIL import Image
    # 160x160 incompressible RGB noise > 32 KB so tomato queue processes it (threshold is 30 KB)
    raw = b"".join(hashlib.sha256(f"{seed}-{k}".encode()).digest() for k in range(2400))
    img = Image.frombytes("RGB", (160, 160), raw[:160 * 160 * 3])
    img.save(path, format="PNG", compress_level=1)
    assert path.stat().st_size >= 31 * 1024, path.stat().st_size


def test_watcher_incremental_stats_match_and_no_fullscan(binary):
    import hashlib
    with tempfile.TemporaryDirectory(prefix="kokomi-t10-item4-") as tmp:
        home = Path(tmp)
        qq_root = home / "nt_data" / "Pic" / "2026-11"
        ori = qq_root / "Ori"
        thumb = qq_root / "Thumb"
        ori.mkdir(parents=True)
        thumb.mkdir(parents=True)
        data = home / "state"
        data.mkdir()

        # Baseline: 55 images (NovelAI, ComfyUI, plain <30KB, plain >32KB, animated GIF)
        matched_md5s = []
        for i in range(25):
            p = ori / f"base_nai_{i:02d}.png"
            _write_distinct_png(p, i + 1, {"Software": "NovelAI", "Description": f"base_nai_{i}"})
            matched_md5s.append(hashlib.md5(p.read_bytes()).hexdigest())
        for i in range(15):
            _write_distinct_png(ori / f"base_plain_{i:02d}.png", 50 + i)
        for i in range(10):
            _write_distinct_png(ori / f"base_comfy_{i:02d}.png", 80 + i, {
                "prompt": {"1": {"class_type": "CheckpointLoaderSimple", "inputs": {"ckpt_name": "m1.safetensors"}},
                           "2": {"class_type": "SaveImage", "inputs": {"images": ["1", 0]}}}
            })
        for i in range(4):
            _write_large_plain_png(ori / f"base_big_{i:02d}.png", seed=i + 1)
        _write_minimal_gif(ori / "base_anim.gif")

        # Reserve two md5s for watch deltas (already in image_sources.tsv BEFORE scan so source archive doesn't reload!)
        pair_holder = home / "pair_src.tmp"
        _write_distinct_png(pair_holder, 200, {
            "prompt": {"1": {"class_type": "CheckpointLoaderSimple", "inputs": {"ckpt_name": "m2.safetensors"}},
                       "2": {"class_type": "SaveImage", "inputs": {"images": ["1", 0]}}}
        })
        m_pair = hashlib.md5(pair_holder.read_bytes()).hexdigest()
        pair_ori_bytes = pair_holder.read_bytes()
        pair_holder.unlink()

        src_lines = ["#md5\tqq\tgroup\ttime\tkind\tactor\tmsg_id"]
        for i, m in enumerate(matched_md5s[:15]):
            src_lines.append(f"{m}\t910001111\t810001111\t{1770000000 + i}\td\t0\tm-{i}")
        src_lines.append(f"{m_pair}\t910001111\t810001111\t1770005000\td\t0\tm-pair")
        (data / "image_sources.tsv").write_text("\n".join(src_lines) + "\n", encoding="utf-8")
        (data / "tiefsee_filter_config.json").write_text(json.dumps({
            "auto_check_update": False,
            "fav_qqs": [{"qq": "910001111", "note": "u1"}],
        }), encoding="utf-8")

        def wait_all_idle(u):
            wait_for(lambda: (st := request(u, "/api/scan_status"))
                     and not st["scanning"] and not st.get("reconciling")
                     and not st.get("anim_running") and not st.get("tomato_running")
                     and st.get("anim_done", -1) >= st.get("stats", {}).get("all", 0)
                     and st.get("tomato_done", -1) >= st.get("tomato_total", 0), seconds=20)
            return request(u, "/api/scan_status")

        with backend(binary, home, data) as (_, url, _):
            assert len(scan(url, qq_root)) == 55
            st0 = wait_all_idle(url)
            wait_for(lambda: request(url, "/api/sync_health").get("watch_running", True), seconds=10)
            hl0 = request(url, "/api/sync_health")
            assert hl0["watch_stats_full_count"] == 0, hl0
            base_full_count = hl0["stats_full_recalc_count"]

            def wait_watch_step(prev_ver):
                wait_for(lambda: request(url, "/api/scan_status")["watch_version"] > prev_ver, seconds=15)
                return wait_all_idle(url)

            # 1) Watch add: plain Thumb (pair), unmatched NovelAI, animated GIF, and >32KB plain PNG
            v = st0["watch_version"]
            _write_distinct_png(thumb / f"{m_pair}_720.png", 201)
            _write_distinct_png(ori / "watch_nai_unmatched.png", 202, {"Software": "NovelAI", "Description": "watch_unmatched"})
            _write_minimal_gif(ori / "watch_anim.gif")
            _write_large_plain_png(ori / "watch_big.png", seed=77)
            st1 = wait_watch_step(v)

            # 2) Watch upgrade: Ori over Thumb with same m_pair MD5 -> deduped +1, comfyui +1, none -1, qq +1
            v = st1["watch_version"]
            (ori / f"{m_pair}.png").write_bytes(pair_ori_bytes)
            st2 = wait_watch_step(v)
            assert st2["deduped"] == 1, st2

            # 3) Watch delete Thumb copy -> deduped -1 back to 0 (no representative change so watch_version stays)
            delta_before_del = request(url, "/api/sync_health")["stats_delta_recalc_count"]
            (thumb / f"{m_pair}_720.png").unlink()
            wait_for(lambda: request(url, "/api/sync_health")["stats_delta_recalc_count"] > delta_before_del, seconds=15)
            st3 = wait_all_idle(url)
            assert st3["deduped"] == 0, st3

            # 4) Watch delete unmatched NovelAI
            v = st3["watch_version"]
            (ori / "watch_nai_unmatched.png").unlink()
            st_live = wait_watch_step(v)
            hl_live = request(url, "/api/sync_health")

            assert hl_live["watch_stats_full_count"] == 0, (
                f"Expected zero full-table watch stats recalcs, got {hl_live}"
            )
            assert hl_live["stats_delta_recalc_count"] >= 4, hl_live
            # Note: watch_anim.gif (AnimIndex) and watch_big.png (TomatoScan) trigger their own background refreshes once each (+2), while SqliteApplyWatcherChangesMac never runs a full stats recalc
            assert hl_live["stats_full_recalc_count"] <= base_full_count + 2, (base_full_count, hl_live)

        # Ground-truth fresh full scan rebuild in separate data_dir must match every stat counter identically
        ref_data = home / "state_ref"
        ref_data.mkdir()
        shutil.copyfile(data / "image_sources.tsv", ref_data / "image_sources.tsv")
        (ref_data / "tiefsee_filter_config.json").write_text((data / "tiefsee_filter_config.json").read_text(encoding="utf-8"), encoding="utf-8")
        with backend(binary, home, ref_data) as (_, ref_url, _):
            scan(ref_url, qq_root)
            st_ref = wait_all_idle(ref_url)

        for k in ("stats", "deduped", "unmatched_ai_count", "fav_counts",
                  "anim_total", "anim_done", "anim_count", "tomato_total", "tomato_done", "tomato_count"):
            assert st_live[k] == st_ref[k], f"Mismatch on {k}: live={st_live[k]} vs ref={st_ref[k]}"
    print("PASS Item 4 watcher O(|affectedLogicalKeys|) incremental stats match full rebuild without full-table recalc")


def test_transient_vanish_recheck_and_jsonl_mtime_no_resurrection(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-t10-item5-") as tmp:
        home = Path(tmp)
        lib = home / "lib"
        data = home / "state"
        lib.mkdir()
        data.mkdir()

        keep_p = lib / "keep.png"
        trans_p = lib / "transient.png"
        _write_distinct_png(keep_p, 1, {"Software": "NovelAI", "Description": "keep_item"})
        _write_distinct_png(trans_p, 2, {"Software": "NovelAI", "Description": "transient_item"})
        retired_ghost_path = home / "already_retired_ghost.png"

        # Pre-seed legacy JSONL cache with a retired row and verify sha256 prevents mtime-only resurrection
        jsonl_path = data / "tiefsee_filter_cache.jsonl"
        ghost_row = json.dumps({
            "p": str(retired_ghost_path),
            "t": 170000000000000000,
            "s": 1234,
            "v": 5,
            "mv": 5,
            "src": "novelai",
            "mdl": "ghost_model",
            "pr": "retired_ghost_prompt",
            "qq": "",
        }, ensure_ascii=False)
        jsonl_path.write_text(ghost_row + "\n", encoding="utf-8")
        jsonl_bytes_orig = jsonl_path.read_bytes()
        (data / "tiefsee_filter_cache.json").write_text("{}", encoding="utf-8") if False else None
        (data / "tiefsee_filter_config.json").write_text(json.dumps({
            "auto_check_update": False,
            "auto_watch_images": False,
        }), encoding="utf-8")

        with backend(binary, home, data) as (_, url, _):
            assert set(scan(url, lib)) == {"keep.png", "transient.png"}
            wait_for(lambda: not request(url, "/api/scan_status").get("reconciling"), seconds=10)

        assert jsonl_path.read_bytes() == jsonl_bytes_orig, "JSONL must stay byte-identical on disk"

        # Part A: Bump JSONL mtime only (same bytes) and delete SQLite DB -> must NOT resurrect retired ghost row
        future = time.time() + 120
        os.utime(jsonl_path, (future, future))
        for ext in ("", "-wal", "-shm"):
            p_db = data / f"tiefsee_filter_cache.sqlite{ext}"
            if p_db.exists():
                p_db.unlink()

        with backend(binary, home, data) as (_, url, _):
            wait_for(lambda: (st := request(url, "/api/scan_status")) and st.get("folder") and not st["scanning"] and not st.get("reconciling"), seconds=15)

        assert jsonl_path.read_bytes() == jsonl_bytes_orig
        with sqlite3.connect(data / "tiefsee_filter_cache.sqlite") as conn:
            resurrected = conn.execute("SELECT COUNT(*) FROM file WHERE path = ?;", (str(retired_ghost_path),)).fetchone()[0]
            assert resurrected == 0, f"Retired JSONL row resurrected after mtime touch! count={resurrected}"

        # Part B: Transiently missing file during parse that returns before cleanup MUST NOT be deleted from SQLite
        old_ns = trans_p.stat().st_mtime_ns
        os.utime(trans_p, ns=(old_ns + 2_000_000_000, old_ns + 2_000_000_000))
        log_path = data / "运行日志.log"
        log_off = len(log_path.read_text(encoding="utf-8-sig"))
        trans_tmp = home / "transient.tmp"
        with backend(binary, home, data, env={
            "KOKOMI_TEST_RECONCILE_DELAY_MS": "200",
            "KOKOMI_TEST_RECONCILE_PAUSE_BEFORE_PARSE_MS": "1500",
            "KOKOMI_TEST_RECONCILE_PAUSE_BEFORE_VANISH_MS": "1500",
        }) as (_, url, _):
            wait_for(lambda: "测试钩子：对账枚举完成，解析前暂停" in log_path.read_text(encoding="utf-8-sig")[log_off:], seconds=15)
            trans_p.rename(trans_tmp)
            wait_for(lambda: "测试钩子：清理消失文件前暂停" in log_path.read_text(encoding="utf-8-sig")[log_off:], seconds=15)
            trans_tmp.rename(trans_p)
            wait_for(lambda: (st := request(url, "/api/scan_status")) and st.get("folder") and not st["scanning"] and not st.get("reconciling"), seconds=15)
            items = query(url)
            assert "transient.png" in items and "keep.png" in items, items
        with sqlite3.connect(data / "tiefsee_filter_cache.sqlite") as conn:
            kept = conn.execute("SELECT COUNT(*) FROM file WHERE path = ?;", (str(trans_p.resolve()),)).fetchone()[0]
            assert kept == 1, f"Transiently missing existing file was falsely purged from SQLite!"
    print("PASS Item 5 transient missing file re-check and JSONL sha256 no-resurrection")


def test_qq_multi_protects_single_delete(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-t10-item16-") as tmp:
        home = Path(tmp).resolve()
        qq_base = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ"
        acct_a = "nt_qq_m16_a"
        acct_b = "nt_qq_m16_b"
        pic_a = qq_base / acct_a / "nt_data/Pic"
        pic_b = qq_base / acct_b / "nt_data/Pic"
        (pic_a / "2026-06/Ori").mkdir(parents=True)
        (pic_b / "2026-06/Ori").mkdir(parents=True)
        third_dir = home / "third_unrelated"
        third_dir.mkdir()

        img_a = pic_a / "2026-06/Ori/aaaaaaaaaaaaaaaaaaaaaaaaaaaa1601.png"
        img_b = pic_b / "2026-06/Ori/bbbbbbbbbbbbbbbbbbbbbbbbbbbb1602.png"
        img_third = third_dir / "third.png"
        png(img_a, {"Software": "NovelAI", "Description": "m16 alpha"})
        png(img_b, {"Software": "NovelAI", "Description": "m16 bravo"})
        png(img_third, {"Software": "NovelAI", "Description": "m16 third"})

        data = home / "state"
        data.mkdir()
        (data / "tiefsee_filter_config.json").write_text(json.dumps({
            "auto_check_update": False, "auto_sync_qce": False, "ai_only": False, "sim_index": False,
        }), encoding="utf-8")
        sqlite_path = data / "tiefsee_filter_cache.sqlite"

        with backend(binary, home, data) as (_, url, _):
            r_a = request(url, "/api/scan", {"folder": str(pic_a), "kind": "qq_single", "recursive": True, "ai_only": False, "wait": True})
            assert r_a.get("ok"), r_a
            wait_for(lambda: not request(url, "/api/scan_status")["scanning"])

            add_multi = request(url, "/api/folder_favs/add", {"kind": "qq_multi", "name": "SavedMulti16", "account_ids": [acct_a, acct_b]})
            assert add_multi.get("ok"), add_multi
            m_fav = add_multi["added"]
            r_m = request(url, "/api/scan", {
                "folder": m_fav["path"], "kind": "qq_multi", "library_id": m_fav["library_id"],
                "account_ids": [acct_a, acct_b], "recursive": True, "ai_only": False, "wait": True,
            })
            assert r_m.get("ok"), r_m
            wait_for(lambda: not request(url, "/api/scan_status")["scanning"])

            # Warm thumbnail of img_a before switching away
            items_m = request(url, "/api/query", {"source": "all"})["items"]
            a_item = next(x for x in items_m if x["path"] == str(img_a))
            thumb_a = request(url, f"/api/thumb?id={a_item['id']}")
            assert isinstance(thumb_a, (bytes, bytearray)) and len(thumb_a) > 64

            # Switch active library to third_dir (so neither qq_single A nor qq_multi is currently active)
            assert request(url, "/api/scan", {"folder": str(third_dir), "recursive": True, "ai_only": False, "wait": True}).get("ok")
            wait_for(lambda: not request(url, "/api/scan_status")["scanning"])

            prev = request(url, "/api/library_delete_preview", {"path": str(pic_a), "library_id": r_a["library_id"]})
            assert prev.get("ok") and prev["shared"] >= 1 and prev["index"] == 0, f"16 preview failed to protect saved qq_multi: {prev}"
            deleted = request(url, "/api/library_delete", {"path": str(pic_a), "library_id": r_a["library_id"]})
            assert deleted.get("ok") and deleted["index"] == 0, f"16 delete purged rows still needed by saved qq_multi: {deleted}"

            with sqlite3.connect(f"file:{sqlite_path}?mode=ro", uri=True) as conn:
                paths_now = {row[0] for row in conn.execute("SELECT path FROM file")}
            assert str(img_a) in paths_now, f"16 img_a missing from file table after deleting qq_single A: {paths_now}"
            thumbs_now = list((data / "thumb_cache").rglob("*.jpg"))
            assert len(thumbs_now) >= 1, "16 thumbnail of img_a was deleted despite saved qq_multi!"

            # Re-open saved qq_multi -> both img_a and img_b are intact!
            assert request(url, "/api/scan", {
                "folder": m_fav["path"], "kind": "qq_multi", "library_id": m_fav["library_id"],
                "account_ids": [acct_a, acct_b], "recursive": True, "ai_only": False, "wait": True,
            }).get("ok")
            wait_for(lambda: not request(url, "/api/scan_status")["scanning"])
            reopened = query(url, source="all")
            assert {img_a.name, img_b.name} <= set(reopened), reopened
    print("PASS Item 16 saved qq_multi protects shared file cache and thumbnails when qq_single A is deleted")


def test_qq_dir_snapshot_fastpath_and_invalidation(binary):
    import hashlib
    import re
    with tempfile.TemporaryDirectory(prefix="kokomi-qq-dir-snap-") as tmp:
        home = Path(tmp).resolve()
        cur_ym = datetime.now().strftime("%Y-%m")
        hist_ym = "2024-05" if cur_ym == "2025-05" else "2025-05"

        qq_base = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ"
        pic = qq_base / "nt_qq_snap/nt_data/Pic"
        hist_ori = pic / hist_ym / "Ori"
        hist_thumb = pic / hist_ym / "Thumb"
        cur_ori = pic / cur_ym / "Ori"
        cur_thumb = pic / cur_ym / "Thumb"
        for d in (hist_ori, hist_thumb, cur_ori, cur_thumb):
            d.mkdir(parents=True)

        plain_dir = home / "plain_folder"
        plain_dir.mkdir(parents=True)

        md5_h_ori = "11111111111111111111111111111101"
        md5_rgb_stealth = "11111111111111111111111111111102"
        md5_h_ori_add = "11111111111111111111111111111103"
        md5_h_th1 = "22222222222222222222222222222201"
        md5_h_th2 = "22222222222222222222222222222202"
        md5_c_ori = "33333333333333333333333333333301"
        md5_c_th = "44444444444444444444444444444401"

        p_h_ori = hist_ori / f"{md5_h_ori}.png"
        p_rgb_stealth = hist_ori / f"{md5_rgb_stealth}.png"
        p_h_th1 = hist_thumb / f"{md5_h_th1}_720.png"
        p_h_th2 = hist_thumb / f"{md5_h_th2}_720.png"
        p_c_ori = cur_ori / f"{md5_c_ori}.png"
        p_c_th = cur_thumb / f"{md5_c_th}_720.png"
        p_plain = plain_dir / "plain_target.png"

        png(p_h_ori, {"Software": "NovelAI", "Description": "hist-ori-1"})
        stealth(picture(), False).save(p_rgb_stealth, format="PNG", compress_level=0)
        assert p_rgb_stealth.stat().st_size >= 100 * 1024
        png(p_h_th1, {"Software": "NovelAI", "Description": "hist-thumb-1"})
        png(p_h_th2, {"Software": "NovelAI", "Description": "hist-thumb-2"})
        png(p_c_ori, {"Software": "NovelAI", "Description": "cur-ori-1"})
        png(p_c_th, {"Software": "NovelAI", "Description": "cur-thumb-1"})
        picture().save(p_plain, format="PNG")

        old_ts = time.time() - 72 * 3600
        for f in (p_h_ori, p_rgb_stealth, p_h_th1, p_h_th2, p_c_ori, p_c_th, p_plain):
            os.utime(f, (old_ts, old_ts))
        for d in (hist_ori, hist_thumb, cur_ori, cur_thumb, plain_dir):
            os.utime(d, (old_ts, old_ts))

        data = home / "state"
        data.mkdir()
        (data / "tiefsee_filter_config.json").write_text(json.dumps({
            "auto_check_update": False,
            "auto_sync_qce": False,
            "ai_only": False,
            "sim_index": False,
            "auto_watch_images": False,
            "fast_alpha_only": True,
        }), encoding="utf-8")
        log_path = data / "运行日志.log"
        sqlite_path = data / "tiefsee_filter_cache.sqlite"

        def wait_idle(url):
            return wait_for(
                lambda: (st := request(url, "/api/scan_status"))
                and st.get("folder")
                and not st["scanning"]
                and not st.get("reconciling")
                and st,
                seconds=20,
            )

        def last_scan_or_reconcile_line(offset, prefix):
            chunk = log_path.read_text(encoding="utf-8-sig")[offset:]
            lines = [ln for ln in chunk.splitlines() if prefix in ln]
            assert lines, f"Missing {prefix!r} in log chunk:\n{chunk}"
            return lines[-1]

        # Case 1: Initial scan populates dir_snapshot; warm restart hits skippedDirs=2 (hist Ori/Thumb) & never skips cur_ym
        with backend(binary, home, data) as (_, url, _):
            assert request(url, "/api/scan", {
                "folder": str(pic), "kind": "qq_single", "recursive": True,
                "ai_only": False, "fast_alpha": True, "wait": True,
            }).get("ok")
            st1 = wait_idle(url)
            assert st1["total"] == 6 and st1["done"] == 6, st1
            q1 = query(url, source="all")
            assert len(q1) == 6, q1
            assert q1[p_rgb_stealth.name]["source"] == "none", q1[p_rgb_stealth.name]

        with sqlite3.connect(f"file:{sqlite_path}?mode=ro", uri=True) as conn:
            snap_rows = {
                row[0]: row[1:]
                for row in conn.execute("SELECT dir_path, dir_mtime, target_cache_ver, model_ver, file_count, has_subdirs FROM dir_snapshot")
            }
        assert str(hist_ori) in snap_rows and snap_rows[str(hist_ori)][3] == 2 and snap_rows[str(hist_ori)][1] == 11, snap_rows
        assert str(hist_thumb) in snap_rows and snap_rows[str(hist_thumb)][3] == 2 and snap_rows[str(hist_thumb)][1] == 11, snap_rows
        assert str(cur_ori) not in snap_rows and str(cur_thumb) not in snap_rows, snap_rows

        log_off = len(log_path.read_text(encoding="utf-8-sig"))
        with backend(binary, home, data) as (_, url, _):
            st_warm = wait_idle(url)
            assert st_warm["total"] == 6 and st_warm["done"] == 6, st_warm
            assert request(url, "/api/query", {"source": "all"})["total"] == 6
        warm_line = last_scan_or_reconcile_line(log_off, "后台对账完成 ")
        assert "skippedDirs=2" in warm_line, warm_line
        assert "文件 6，缓存命中 6，新解析 0，移除 0" in warm_line, warm_line

        # Case 2: Offline file add (hist_ori) & delete (hist_thumb) invalidates snapshots via dir_mtime + <24h guard
        p_h_ori_add = hist_ori / f"{md5_h_ori_add}.png"
        png(p_h_ori_add, {"Software": "NovelAI", "Description": "hist-ori-added"})
        p_h_th1.unlink()

        log_off = len(log_path.read_text(encoding="utf-8-sig"))
        with backend(binary, home, data) as (_, url, _):
            st2 = wait_idle(url)
            assert st2["total"] == 6 and st2["done"] == 6, st2
            q2 = query(url, source="all")
            assert len(q2) == 6 and p_h_ori_add.name in q2 and p_h_th1.name not in q2, q2
        c2_line = last_scan_or_reconcile_line(log_off, "后台对账完成 ")
        assert "skippedDirs=0" in c2_line and "新解析 1，移除 1" in c2_line, c2_line

        # Immediate second restart (<24h mtime on hist_ori/hist_thumb) must NOT skip yet
        log_off = len(log_path.read_text(encoding="utf-8-sig"))
        with backend(binary, home, data) as (_, url, _):
            wait_idle(url)
        c2_recent_line = last_scan_or_reconcile_line(log_off, "后台对账完成 ")
        assert "skippedDirs=0" in c2_recent_line, c2_recent_line

        # Case 3: Offline whole-dir deletion (hist_thumb) removes its files & dir_snapshot row; also backdate hist_ori for Case 4
        shutil.rmtree(hist_thumb)
        old_ts2 = time.time() - 72 * 3600
        os.utime(hist_ori, (old_ts2, old_ts2))

        log_off = len(log_path.read_text(encoding="utf-8-sig"))
        with backend(binary, home, data) as (_, url, _):
            st3 = wait_idle(url)
            assert st3["total"] == 5 and st3["done"] == 5, st3
            q3 = query(url, source="all")
            assert len(q3) == 5 and p_h_th2.name not in q3, q3
        c3_line = last_scan_or_reconcile_line(log_off, "后台对账完成 ")
        assert "移除 1" in c3_line, c3_line

        with sqlite3.connect(f"file:{sqlite_path}?mode=ro", uri=True) as conn:
            th_files = conn.execute("SELECT COUNT(*) FROM file WHERE dir_path = ?;", (str(hist_thumb),)).fetchone()[0]
            th_snaps = conn.execute("SELECT COUNT(*) FROM dir_snapshot WHERE dir_path = ?;", (str(hist_thumb),)).fetchone()[0]
        assert th_files == 0 and th_snaps == 0, (th_files, th_snaps)

        # Case 4: Warm restart hits skippedDirs=1 (hist_ori); toggling fast_alpha_only=False keeps decoupled dir_snapshot (skippedDirs=1) and targets only the 1 stale PNG via SQLite
        log_off = len(log_path.read_text(encoding="utf-8-sig"))
        with backend(binary, home, data) as (_, url, _):
            wait_idle(url)
            assert query(url, source="all")[p_rgb_stealth.name]["source"] == "none"
            assert request(url, "/api/set_options", {"fast_alpha_only": False})["ok"]
        c4_hit_line = last_scan_or_reconcile_line(log_off, "后台对账完成 ")
        assert "skippedDirs=1" in c4_hit_line, c4_hit_line

        log_off = len(log_path.read_text(encoding="utf-8-sig"))
        with backend(binary, home, data) as (_, url, _):
            wait_idle(url)
            q4 = query(url, source="all")
            assert q4[p_rgb_stealth.name]["source"] == "novelai", q4[p_rgb_stealth.name]
        c4_miss_line = last_scan_or_reconcile_line(log_off, "后台对账完成 ")
        assert "skippedDirs=1" in c4_miss_line and "新解析 1" in c4_miss_line, c4_miss_line

        # Case 5: Warm restart confirms skippedDirs=1 at cache_ver=12; manual /api/scan rescan (isInitialScan=True) bypasses -> skippedDirs=0
        log_off = len(log_path.read_text(encoding="utf-8-sig"))
        with backend(binary, home, data) as (_, url, _):
            wait_idle(url)
            c5_warm_line = last_scan_or_reconcile_line(log_off, "后台对账完成 ")
            assert "skippedDirs=1" in c5_warm_line, c5_warm_line
            log_off_manual = len(log_path.read_text(encoding="utf-8-sig"))
            assert request(url, "/api/scan", {
                "folder": str(pic), "kind": "qq_single", "recursive": True,
                "ai_only": False, "fast_alpha": False, "wait": True,
            }).get("ok")
            wait_idle(url)
            manual_line = last_scan_or_reconcile_line(log_off_manual, "扫描完成 ")
            assert "skippedDirs=0" in manual_line, manual_line

            # Case 6: Normal non-QQ folder NEVER skipped even if dir mtime is >48h old
            assert request(url, "/api/scan", {
                "folder": str(plain_dir), "kind": "folder", "recursive": True,
                "ai_only": False, "fast_alpha": False, "wait": True,
            }).get("ok")
            wait_idle(url)
            assert query(url, source="all")[p_plain.name]["source"] == "none"

        with sqlite3.connect(f"file:{sqlite_path}?mode=ro", uri=True) as conn:
            plain_snaps = conn.execute("SELECT COUNT(*) FROM dir_snapshot WHERE dir_path = ?;", (str(plain_dir),)).fetchone()[0]
        assert plain_snaps == 0, plain_snaps

        # Overwrite plain_target.png in-place and force plain_dir mtime back to exact old_ts
        png(p_plain, {"Software": "NovelAI", "Description": "plain_overwritten_ai"})
        bumped_t = time.time() + 10
        os.utime(p_plain, (bumped_t, bumped_t))
        os.utime(plain_dir, (old_ts, old_ts))

        log_off = len(log_path.read_text(encoding="utf-8-sig"))
        with backend(binary, home, data) as (_, url, _):
            wait_idle(url)
            q6 = query(url, source="all")
            assert q6[p_plain.name]["source"] == "novelai", q6[p_plain.name]
            det6 = request(url, f"/api/prompt_detail?id={q6[p_plain.name]['id']}")
            assert det6["positive"] == "plain_overwritten_ai", det6
        c6_line = last_scan_or_reconcile_line(log_off, "后台对账完成 ")
        assert "skippedDirs=0" in c6_line and "新解析 1" in c6_line, c6_line
        assert "[ERROR]" not in log_path.read_text(encoding="utf-8-sig"), log_path.read_text(encoding="utf-8-sig")

    print("PASS QQ dir_snapshot fastpath, mtime/<24h/rmtree/option invalidation, manual scan bypass, and non-QQ safety")


if __name__ == "__main__":
    binary = Path(sys.argv[1]).resolve()
    only = sys.argv[2:]
    if only == ["--v2-slice1"]:
        test_sqlite_v2_migration_and_stable_logical_ids(binary)
    elif only == ["--v2-slice2"]:
        test_sqlite_v2_query_and_facets_slice2(binary)
    elif only == ["--t4-delete"]:
        test_virtual_multi_delete_and_lock_safety(binary)
    elif only == ["--t5-slice1"]:
        test_reconcile_subphase_profiling_and_accuracy(binary)
    elif only == ["--t6-slice3"]:
        test_12digit_and_all_appearances_sender_fav_consistency(binary)
    elif only == ["--t9-slice1"]:
        test_timeline_cross_month_and_primary_alignment(binary)
    elif only == ["--t10-item1"]:
        test_similar_source_lock_order_and_concurrency(binary)
    elif only == ["--t10-item2"]:
        test_watch_delta_nested_tx_source_and_qqmap_sync(binary)
    elif only == ["--t10-item12"]:
        test_similar_source_lock_order_and_concurrency(binary)
        test_watch_delta_nested_tx_source_and_qqmap_sync(binary)
    elif only == ["--t10-item3"]:
        test_stale_scan_activation_and_lru_race(binary)
    elif only == ["--t10-item4"]:
        test_watcher_incremental_stats_match_and_no_fullscan(binary)
    elif only == ["--t10-item5"]:
        test_transient_vanish_recheck_and_jsonl_mtime_no_resurrection(binary)
    elif only == ["--t10-item16"]:
        test_qq_multi_protects_single_delete(binary)
    elif only == ["--fix-transient"]:
        test_transient_records_respect_all_filters(binary)
    elif only == ["--fix-delete"]:
        test_virtual_fav_does_not_block_single_purge(binary)
    elif only == ["--bench-10k"]:
        test_reconcile_10k_benchmark(binary)
    elif only == ["--qq-dir-snapshot"] or only == ["test_qq_dir_snapshot_fastpath_and_invalidation"]:
        test_qq_dir_snapshot_fastpath_and_invalidation(binary)
    else:
        test(binary)
        test_bom_png_chunks(binary)
        test_sqlite_cache_and_instant_startup(binary)
        test_sqlite_v2_migration_and_stable_logical_ids(binary)
        test_sqlite_v2_query_and_facets_slice2(binary)
        test_library_delete_rollback(binary)
        test_virtual_multi_delete_and_lock_safety(binary)
        test_virtual_fav_does_not_block_single_purge(binary)
        test_reconcile_vanished_and_denied_files(binary)
        test_transient_records_respect_all_filters(binary)
        test_reconcile_subphase_profiling_and_accuracy(binary)
        test_reconcile_10k_benchmark(binary)
        test_qq_dir_snapshot_fastpath_and_invalidation(binary)
        test_12digit_and_all_appearances_sender_fav_consistency(binary)
        test_timeline_cross_month_and_primary_alignment(binary)
        test_similar_source_lock_order_and_concurrency(binary)
        test_watch_delta_nested_tx_source_and_qqmap_sync(binary)
        test_stale_scan_activation_and_lru_race(binary)
        test_watcher_incremental_stats_match_and_no_fullscan(binary)
        test_transient_vanish_recheck_and_jsonl_mtime_no_resurrection(binary)
        test_qq_multi_protects_single_delete(binary)
