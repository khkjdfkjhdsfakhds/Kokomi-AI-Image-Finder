"""Verify metadata, query, persistence, watcher and batch operations over HTTP."""
from datetime import datetime
import json
import os
from pathlib import Path
import shutil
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


if __name__ == "__main__":
    test(Path(sys.argv[1]).resolve())
