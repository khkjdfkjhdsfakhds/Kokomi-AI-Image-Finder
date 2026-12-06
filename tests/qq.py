"""Verify QQ and QCE against synthetic account trees, chat exports and log identifiers."""
from contextlib import contextmanager
from datetime import datetime
import json
import os
from pathlib import Path
import stat
import sys
import tempfile
import time

from host import backend, request, wait_for
from images import scan
from library import png, query


MD5 = "cefb06378b9742d5983bff957d0713b7"
OTHER = "a20720b827984aed9877a1db75a38fc2"
TEXT = "bbd7160255d24b2895bb2035a8a4693a"
CSV = "ddd796fbe67b43429b54aace144e9a9c"
USER = "fixture-macos-user"
ACCOUNT = "912340018"
FIRST = "912345001"
SECOND = "912345002"
GROUPS = ("912340101", "912340102", "912340103", "912340104", "912340105")
NAMES = ("隐私群甲", "隐私群乙", "隐私群丙", "隐私群丁", "隐私群戊")
FULL_DISK_ACCESS_PANE = "x-apple.systempreferences:com.apple.preference.security?Privacy_AllFiles"


def qq_pic(root):
    return root / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ/nt_qq_fixturehash/nt_data/Pic"


@contextmanager
def unreadable_qq_directory(home, directory):
    if home.resolve() not in directory.resolve().parents:
        raise AssertionError("Refusing to change permissions outside the QQ fixture")
    mode = stat.S_IMODE(directory.stat().st_mode)
    directory.chmod(0)
    try:
        try:
            list(directory.iterdir())
        except PermissionError:
            pass
        else:
            raise AssertionError("The chmod 000 fixture is readable by the test user")
        yield
    finally:
        directory.chmod(mode)


@contextmanager
def qq_discovery_backend(binary, home):
    data = home / "state"
    data.mkdir()
    exports = home / "exports"
    exports.mkdir()
    (data / "tiefsee_filter_config.json").write_text(json.dumps({
        "auto_check_update": False, "auto_sync_qce": False, "qce_export_dir": str(exports),
    }))
    env = {"KOKOMI_VERIFY_QQ_SETTINGS": "1"}
    with backend(binary, home, data, env=env, args=("--dev",)) as (_, url, _):
        config = request(url, "/api/config")
        assert config["data_dir"] == str(data.resolve()), config
        assert config["qce_export_dir"] == str(exports), config
        yield url, data


def test_discovery(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-qq-discovery-") as temp:
        home = Path(temp).resolve()
        container = home / "Library/Containers/com.tencent.qq"
        with qq_discovery_backend(binary, home) as (url, data):
            absent = request(url, "/api/qq_detect")
            assert absent["ok"] and not absent["roots"], absent

            pic = qq_pic(home)
            (pic / "2026-11").mkdir(parents=True)
            with unreadable_qq_directory(home, container):
                blocked = request(url, "/api/qq_detect")
                assert blocked["ok"] and not blocked["roots"] and blocked.get("permission_denied") is True, blocked
            assert absent["permission_denied"] is False, absent

            tencent = home / "Documents/Tencent Files"
            (tencent / ACCOUNT / "nt_qq/nt_data/Pic/2026-12").mkdir(parents=True)
            regular = request(url, "/api/qq_detect")
            assert regular["ok"] and regular["permission_denied"] is False, regular
            by_root = {item["root"]: item["accounts"] for item in regular["roots"]}
            assert set(by_root) == {str(pic.parents[2]), str(tencent)}, regular
            assert by_root[str(pic.parents[2])][0]["latest_month"] == "2026-11", regular
            assert by_root[str(tencent)][0]["qq"] == ACCOUNT, regular

            with unreadable_qq_directory(home, pic):
                mixed = request(url, "/api/qq_detect")
                assert mixed["ok"] and mixed["permission_denied"] is True, mixed
                assert [item["root"] for item in mixed["roots"]] == [str(tencent)], mixed
            handoff = request(url, "/api/qq_open_full_disk_access", {})
            assert handoff["ok"], handoff
            assert (data / "verify-qq-settings.txt").read_text(encoding="utf-8-sig") == FULL_DISK_ACCESS_PANE

            qce_linked_root = home / "Library/Application Support/QQ"
            qce_linked_root.mkdir(parents=True)
            (qce_linked_root / pic.parents[1].name).symlink_to(pic.parents[1])
            deduped = request(url, "/api/qq_detect")
            deduped_roots = [item["root"] for item in deduped["roots"]]
            assert str(pic.parents[2]) in deduped_roots, deduped
            assert str(qce_linked_root) not in deduped_roots, deduped

            synced = home / "SyncedContainer"
            synced_pic = synced / "Data/Library/Application Support/QQ/nt_qq_synced/nt_data/Pic"
            (synced_pic / "2026-12").mkdir(parents=True)
            for candidate in (synced / "Data", synced):
                assert request(url, "/api/folder_favs/add", {"path": str(candidate)}).get("ok")
                detected = request(url, "/api/qq_detect")
                assert str(synced_pic.parents[2]) in {item["root"] for item in detected["roots"]}, (candidate, detected)
                assert request(url, "/api/folder_favs", {"folder_favs": []}).get("ok")

            empty_dir = home / "empty_library"
            empty_dir.mkdir()
            assert request(url, "/api/scan", {"folder": str(empty_dir), "recursive": True}).get("ok")
            empty_status = wait_for(lambda: (st if not (st := request(url, "/api/scan_status"))["scanning"] else None))
            assert empty_status["total"] == 0 and not empty_status["scan_error"], empty_status

            blocked_dir = home / "blocked_library"
            blocked_dir.mkdir()
            with unreadable_qq_directory(home, blocked_dir):
                assert request(url, "/api/scan", {"folder": str(blocked_dir), "recursive": True}).get("ok")
                blocked_status = wait_for(lambda: (st if not (st := request(url, "/api/scan_status"))["scanning"] else None))
            assert blocked_status["total"] == 0, blocked_status
            assert "无权访问" in blocked_status["scan_error"] and "完全磁盘访问权限" in blocked_status["scan_error"], blocked_status
            assert "toExclusive" not in blocked_status["scan_error"], blocked_status
        print("PASS empty-folder and permission-denied scan handling without crash")
        print("PASS missing, readable, chmod 000 macOS QQ container, and mixed discovery")
        print("PASS Full Disk Access handoff through the isolated HTTP API")


def make_chat(folder, group, group_name, qq, nick, image, time, indent=None):
    filename = folder / f"group_{group_name}_{group}_20261112_123456.json"
    text = {"chatInfo": {"type": "group", "peerUid": group, "name": group_name}, "messages": [
        {"id": "fixture-" + group, "timestamp": time, "sender": {"uin": qq, "nickname": nick},
         "content": {"elements": [{"type": "image", "data": {"md5": image, "filename": image + ".png"}}]}}]}
    filename.write_text(json.dumps(text, ensure_ascii=False, indent=indent))
    return filename


def image_sources(url, record):
    return request(url, "/api/image_sources?id=" + str(record["id"]))


def test(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-qq-") as temp:
        home = Path(temp)
        pic = qq_pic(home)
        tencent = home / "Documents/Tencent Files"
        legacy = tencent / ACCOUNT / "nt_qq/nt_data/Pic/2026-10/Ori"
        legacy.mkdir(parents=True)
        ori, thumb = pic / "2026-11/Ori", pic / "2026-11/Thumb"
        ori.mkdir(parents=True)
        thumb.mkdir()
        (pic / "2026-12").mkdir()
        name = MD5 + ".png"
        png(ori / name, {"Software": "NovelAI", "Description": "cloud, 鱼"})
        png(thumb / (MD5 + "_720.png"), {})
        for md5 in (OTHER, TEXT, CSV):
            png(ori / (md5 + ".png"), {})
        png(legacy / "legacy.png", {})
        exports = home / "exports"
        exports.mkdir()
        data = home / "Users" / USER / "data"

        with backend(binary, home, data) as (_, url, runtime):
            detected = request(url, "/api/qq_detect")
            by_root = {Path(item["root"]).resolve(): item["accounts"] for item in detected["roots"]}
            assert pic.parents[2].resolve() in by_root and tencent.resolve() in by_root, detected
            account, = by_root[pic.parents[2].resolve()]
            assert Path(account["pic"]).resolve() == pic.resolve()
            assert account["month_count"] == 2 and account["latest_month"] == "2026-12"
            assert by_root[tencent.resolve()][0]["qq"] == ACCOUNT
            print("PASS NTQQ sandbox account and synced Tencent Files account discovery")

            assert "legacy.png" in scan(url, legacy)
            records = scan(url, pic / "2026-11")
            assert len(records) == 4 and records[name]["source"] == "novelai", records
            assert request(url, "/api/scan_status")["qq_library"]
            assert request(url, "/api/config")["folder_favs"][0]["kind"] == "qq_single"
            months = request(url, "/api/qq_months", {"pic": str(pic)})
            assert next(m for m in months["months"] if m["name"] == "2026-11")["indexed"] == 5, months
            print("PASS metadata-first Ori/Thumb deduplication and month cache counts")

            configured = request(url, "/api/qce/config", {"export_dir": str(exports), "auto_sync_qce": True})
            assert configured.get("ok"), configured
            spool = exports / ".qce_spool_export_1796400000000_deadbeef.jsonl"
            spool.write_text(json.dumps({
                "id": "fixture-spool", "timestamp": 1770000000, "sender": {"uin": "912399999", "nickname": "临时缓冲"},
                "content": {"elements": [{"type": "image", "data": {"md5": "f1111111111111111111111111111111", "filename": "f1111111111111111111111111111111.png"}}]}
            }, ensure_ascii=False) + "\n")
            res_txt = exports / "resources/files/shared_note.txt"
            res_txt.parent.mkdir(parents=True)
            res_txt.write_text("2026-11-12 12:34:56 Note(912399999)\n[CQ:image,file=f2222222222222222222222222222222.png]\n")
            for ignored_path in (spool, res_txt):
                os.utime(ignored_path, (1770000000, 1770000000))
            make_chat(exports, GROUPS[0], NAMES[0], FIRST, "先发者", MD5, 1770000000)
            make_chat(exports, GROUPS[1], NAMES[1], SECOND, "再发者", MD5, 1770000040, indent=2)
            first = wait_for(lambda: (result if len((result := image_sources(url, records[name])).get("groups", [])) == 2 else None))
            assert first["primary"]["qq"] == FIRST and first["primary"]["name"] == "先发者", first
            assert {g["name"] for g in first["groups"]} == {NAMES[0], NAMES[1]}, first
            def filtered_record_is_ready():
                return set(query(url, group=GROUPS[0], qq=FIRST)) == {name}

            wait_for(filtered_record_is_ready)
            assert request(url, "/api/save_favs", {"fav_qqs": [{"qq": FIRST, "note": "常用"}]})["ok"]
            assert request(url, "/api/config")["fav_qqs"][0]["qq"] == FIRST
            print("PASS background JSON sync, earliest sender, group/sender filtering, cross-group appearances and favorite")

            html = exports / f"group_{NAMES[2]}_{GROUPS[2]}_20261112_123456.html"
            html.write_text(f'<div data-qq="{SECOND}" data-nick="HTML昵称" data-time="2026-11-12 12:34:56"><img src="{OTHER}.png"></div>')
            txt = exports / f"group_{NAMES[3]}_{GROUPS[3]}_20261112_123456.txt"
            txt.write_text(f"2026-11-12 12:34:56 文本昵称({SECOND})\n[CQ:image,file={TEXT}.png]\n")
            csv = exports / f"group_{NAMES[4]}_{GROUPS[4]}_20261112_123456.csv"
            csv.write_text(f'time,sender_qq,nickname,content\n2026-11-12 12:35:42,{SECOND},"CSV,昵称",{CSV}.png\n')
            for path in (html, txt, csv):
                os.utime(path, (1770000000, 1770000000))
            imported = request(url, "/api/import_qq_export", {"paths": [str(html), str(txt), str(csv)]})
            assert imported.get("ok") and imported["files"] == 3, imported
            assert request(url, "/api/sync_qce_now", {}).get("ok")
            for md5, group, nick in zip((OTHER, TEXT, CSV), NAMES[2:], ("HTML昵称", "文本昵称", "CSV,昵称")):
                sources = image_sources(url, records[md5 + ".png"])
                assert sources["found"] and sources["primary"]["qq"] == SECOND and sources["primary"]["group"] == group, sources
                assert sources["primary"]["time"], sources
            assert request(url, "/api/sync_qce_now", {})["files"] == 0
            synced_paths = json.loads((runtime / "qce_synced_files.json").read_text(encoding="utf-8-sig"))
            assert not any(".qce_spool_export_" in k or "shared_note.txt" in k for k in synced_paths), synced_paths
            sources_tsv = (runtime / "image_sources.tsv").read_text(encoding="utf-8")
            assert "f1111111111111111111111111111111" not in sources_tsv and "f2222222222222222222222222222222" not in sources_tsv
            print("PASS hidden QCE spool files and resources attachments ignored during sync")
            print("PASS manual HTML, TXT and CSV source import with group and time, repeated sync is idempotent")

            assert Path(request(url, "/api/config")["qce_export_dir"]).resolve() == exports.resolve()
            new_ai = "c3333333333333333333333333333333"
            future_json = exports / f"group_{NAMES[0]}_{GROUPS[0]}_20261113_000001.json"
            future_json.write_text(json.dumps({
                "chatInfo": {"type": "group", "peerUid": GROUPS[0], "name": NAMES[0]},
                "messages": [{
                    "id": "fixture-future-ai", "timestamp": 1770000100,
                    "sender": {"uin": FIRST, "nickname": "先发者"},
                    "content": {"elements": [{"type": "image", "data": {"md5": new_ai, "filename": new_ai + ".png"}}]}
                }]
            }, ensure_ascii=False))
            os.utime(future_json, (1770000100, 1770000100))
            assert request(url, "/api/sync_qce_now", {}).get("ok")

            ai_records = scan(url, pic / "2026-11", ai_only=True)
            assert set(query(url, source="ai")) == {name}, ai_records
            assert set(ai_records) == {name, OTHER + ".png", TEXT + ".png", CSV + ".png"}, ai_records
            ai_status = request(url, "/api/scan_status")
            assert ai_status["ai_only"] is True and ai_status["stats"]["none"] == 3 and ai_status["stats"]["ai"] == 1 and ai_status["stats"]["all"] == 4, ai_status
            assert set(query(url, group=GROUPS[0], qq=FIRST)) == {name}
            assert image_sources(url, query(url, source="ai")[name])["found"]

            plain_drop = ori / "d4444444444444444444444444444444.png"
            ai_drop = ori / (new_ai + ".png")
            png(plain_drop, {})
            png(ai_drop, {"Software": "NovelAI", "Description": "starlight"})
            wait_for(lambda: ai_drop.name in query(url, source="ai") and plain_drop.name in query(url, source="all"))
            assert plain_drop.name not in query(url, source="ai"), query(url, source="ai")
            ai_dropped_rec = query(url, source="ai")[ai_drop.name]
            assert ai_dropped_rec["sender_qq"] == FIRST, ai_dropped_rec
            assert image_sources(url, ai_dropped_rec)["primary"]["qq"] == FIRST

            # Switching ai_only off/all via /api/set_options exposes plain_drop immediately with zero rescan.
            pre_ver = request(url, "/api/scan_status")["version"]
            assert request(url, "/api/set_options", {"ai_only": False})["ok"]
            assert request(url, "/api/config")["ai_only"] is False
            restored_records = query(url, source="all")
            assert plain_drop.name in restored_records and (OTHER + ".png") in restored_records, restored_records
            assert request(url, "/api/scan_status")["version"] == pre_ver

            bom_dir = home / "bom_qq_map_test"
            (bom_dir / "Ori").mkdir(parents=True)
            (bom_dir / "Thumb").mkdir(parents=True)
            bom_md5 = "e5555555555555555555555555555555"
            bom_merge_md5 = "f7777777777777777777777777777777"
            png(bom_dir / (bom_md5 + ".png"), {"Software": "NovelAI", "Description": "moon"})
            png(bom_dir / "bom_plain.png", {})
            png(bom_dir / "Ori" / (bom_merge_md5 + ".png"), {"Software": "NovelAI", "Description": "ori without sender"})
            png(bom_dir / "Thumb" / (bom_merge_md5 + "_720.png"), {})
            (bom_dir / "qq_map.json").write_text(json.dumps({
                bom_md5: FIRST,
                bom_merge_md5 + "_720": SECOND,
            }), encoding="utf-8-sig")
            scan(url, bom_dir, ai_only=True)
            bom_recs = query(url, source="ai")
            assert set(bom_recs) == {bom_md5 + ".png", bom_merge_md5 + ".png"}, bom_recs
            assert bom_recs[bom_md5 + ".png"]["sender_qq"] == FIRST, bom_recs
            assert bom_recs[bom_merge_md5 + ".png"]["sender_qq"] == SECOND, f"Option A dedupe must merge sender_qq from non-AI Thumb copy: {bom_recs}"
            assert scan(url, pic / "2026-11", ai_only=False)
            print("PASS Option A ai_only library loading, watcher filtering, cross-copy sender_qq dedupe, and BOM qq_map")

            log = (runtime / "运行日志.log").read_text()
            for secret in (USER, ACCOUNT, FIRST, SECOND, *GROUPS, *NAMES):
                assert secret not in log, secret
            assert "/Users/[user]" in log and "[已打码]" in log
            print("PASS redacted QQ IDs, group IDs/names and macOS username")


def test_timeline_and_watcher_guard(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-qq-timeline-") as temp:
        home = Path(temp).resolve()
        pic = qq_pic(home)
        md5_aug = "11111111111111111111111111111111"
        md5_corrupt = "22222222222222222222222222222222"
        md5_feb = "33333333333333333333333333333333"
        md5_jun = "44444444444444444444444444444444"
        md5_chat = "55555555555555555555555555555555"
        md5_sep = "66666666666666666666666666666666"

        for m in ("2024-08", "2025-02", "2026-06", "2026-09"):
            (pic / m / "Ori").mkdir(parents=True)

        files_and_times = [
            (pic / "2024-08/Ori" / f"{md5_aug}.png", datetime(2026, 9, 12, 10, 0, 0).timestamp()),
            (pic / "2024-08/Ori" / f"{md5_corrupt}.png", datetime(2024, 8, 10, 8, 0, 0).timestamp()),
            (pic / "2025-02/Ori" / f"{md5_feb}.png", datetime(2026, 3, 31, 14, 15, 0).timestamp()),
            (pic / "2026-06/Ori" / f"{md5_jun}.png", datetime(2026, 9, 12, 14, 30, 0).timestamp()),
            (pic / "2026-06/Ori" / f"{md5_chat}.png", datetime(2026, 9, 12, 16, 0, 0).timestamp()),
            (pic / "2026-09/Ori" / f"{md5_sep}.png", datetime(2026, 9, 12, 18, 0, 0).timestamp()),
        ]
        for path, ts in files_and_times:
            png(path, {"Software": "NovelAI", "Description": "timeline test"})
            os.utime(path, (ts, ts))

        data = home / "state"
        data.mkdir()
        exports = home / "exports"
        exports.mkdir()
        chat_jun_ts = int(datetime(2026, 6, 3, 12, 0, 0).timestamp())
        (data / "image_sources.tsv").write_text("\n".join([
            "#md5\tqq\tgroup\ttime\tkind\tactor\tmsg_id",
            f"{md5_corrupt}\t{FIRST}\t{GROUPS[0]}\t0\td\t0\tmsg-corrupt-0",
            f"{md5_corrupt}\t{FIRST}\t{GROUPS[0]}\t100\td\t0\tmsg-corrupt-100",
            f"{md5_chat}\t{FIRST}\t{GROUPS[0]}\t{chat_jun_ts}\td\t0\tmsg-chat-jun",
        ]) + "\n", encoding="utf-8")
        (data / "qq_map.json").write_text(json.dumps({md5_jun: FIRST}), encoding="utf-8")

        with backend(binary, home, data) as (_, url, runtime):
            recs = scan(url, pic)
            assert len(recs) == 6, recs

            assert recs[f"{md5_aug}.png"]["date"] == "2024-08-31 23:59" and recs[f"{md5_aug}.png"]["time_source"] == "qq_month", recs[f"{md5_aug}.png"]
            assert recs[f"{md5_corrupt}.png"]["date"].startswith("2024-08-10") and recs[f"{md5_corrupt}.png"]["time_source"] == "mtime", recs[f"{md5_corrupt}.png"]
            assert recs[f"{md5_feb}.png"]["date"] == "2025-02-28 23:59" and recs[f"{md5_feb}.png"]["time_source"] == "qq_month", recs[f"{md5_feb}.png"]
            assert recs[f"{md5_jun}.png"]["date"] == "2026-06-30 23:59" and recs[f"{md5_jun}.png"]["time_source"] == "qq_month", recs[f"{md5_jun}.png"]
            assert recs[f"{md5_chat}.png"]["date"].startswith("2026-06-03") and recs[f"{md5_chat}.png"]["time_source"] == "chat", recs[f"{md5_chat}.png"]
            assert recs[f"{md5_sep}.png"]["date"].startswith("2026-09-12") and recs[f"{md5_sep}.png"]["time_source"] == "mtime", recs[f"{md5_sep}.png"]

            assert set(query(url, date_from="2026-09-01", date_to="2026-09-30")) == {f"{md5_sep}.png"}
            assert set(query(url, date_from="2026-06-01", date_to="2026-06-30")) == {f"{md5_jun}.png", f"{md5_chat}.png"}
            assert set(query(url, date_from="2024-08-01", date_to="2024-08-31")) == {f"{md5_aug}.png", f"{md5_corrupt}.png"}
            assert set(query(url, date_from="1970-01-01", date_to="1970-01-02")) == set()

            expected_new = [
                f"{md5_sep}.png", f"{md5_jun}.png", f"{md5_chat}.png",
                f"{md5_feb}.png", f"{md5_aug}.png", f"{md5_corrupt}.png",
            ]
            actual_new = [it["name"] for it in request(url, "/api/query", {"sort": "new"})["items"]]
            assert actual_new == expected_new, (actual_new, expected_new)
            actual_old = [it["name"] for it in request(url, "/api/query", {"sort": "old"})["items"]]
            assert actual_old == list(reversed(expected_new)), actual_old
            jump = request(url, "/api/query", {"sort": "new", "jump_date": "2024-08-31"})
            assert jump["jump_id"] == recs[f"{md5_aug}.png"]["id"], jump

            # Second scan must still hit cache via raw file_mtime (zero re-parses).
            recs2 = scan(url, pic)
            assert len(recs2) == 6
            log_text = (runtime / "运行日志.log").read_text(encoding="utf-8")
            scan_lines = [ln for ln in log_text.splitlines() if "扫描完成 " in ln]
            assert len(scan_lines) >= 2 and "缓存命中 6，新解析 0" in scan_lines[-1], scan_lines[-1]

            # Importing a valid earlier chat sighting updates display_time/date dynamically.
            assert request(url, "/api/qce/config", {"export_dir": str(exports), "auto_sync_qce": False}).get("ok")
            chat_aug_ts = int(datetime(2024, 8, 5, 9, 30, 0).timestamp())
            make_chat(exports, GROUPS[0], NAMES[0], SECOND, "八月发图", md5_aug, chat_aug_ts)
            os.utime(exports / f"group_{NAMES[0]}_{GROUPS[0]}_20261112_123456.json", (chat_aug_ts, chat_aug_ts))
            assert request(url, "/api/sync_qce_now", {}).get("ok")
            assert query(url)[f"{md5_aug}.png"]["date"].startswith("2024-08-05"), query(url)[f"{md5_aug}.png"]
            print("PASS timeline resolution (chat_time -> QQ YYYY-MM -> mtime), corrupt epoch filtering, and cache hits")

            # Permission-denied watcher guard: child dir chmod 000 + reconcile trigger, then watched root chmod 000.
            log_path = runtime / "运行日志.log"
            offset1 = len(log_path.read_text(encoding="utf-8"))
            with unreadable_qq_directory(home, pic / "2025-02"):
                trigger = pic / "trigger_reconcile"
                trigger.mkdir()
                trigger.rmdir()
                time.sleep(10)
            slice1 = log_path.read_text(encoding="utf-8")[offset1:]
            assert "[ERROR]" not in slice1, slice1
            assert slice1.count("QQ 映射表已载入") == 0, slice1
            assert slice1.count("枚举目录无权限") <= 1, slice1
            assert slice1.count("监控目录无权限") == 1, slice1
            status1 = request(url, "/api/scan_status")
            assert "无权访问" in status1["scan_error"] and "完全磁盘访问权限" in status1["scan_error"], status1
            assert len(query(url)) == 6, query(url)

            scan(url, pic)
            offset2 = len(log_path.read_text(encoding="utf-8"))
            with unreadable_qq_directory(home, pic):
                time.sleep(10)
                status2 = request(url, "/api/scan_status")
            slice2 = log_path.read_text(encoding="utf-8")[offset2:]
            assert "[ERROR]" not in slice2, slice2
            assert slice2.count("QQ 映射表已载入") == 0, slice2
            assert slice2.count("枚举目录无权限") <= 1, slice2
            assert slice2.count("监控目录无权限") == 1, slice2
            assert "无权访问" in status2["scan_error"] and "完全磁盘访问权限" in status2["scan_error"], status2
            assert len(query(url)) == 6, query(url)
            print("PASS ImageWatcher permission-denied guard without 4s log/qq_map spam or record loss")

        # Cross-feature seam (#18 + #20 + #21): cold restart loads SQLite snapshot with resolved
        # display_time and exact unmatched_ai_count BEFORE reconcile completes, without re-parsing.
        with backend(binary, home, data, env={"KOKOMI_TEST_RECONCILE_DELAY_MS": "900"}) as (_, url, runtime):
            snap_st = wait_for(lambda: (st if (st := request(url, "/api/scan_status")).get("folder") and not st["scanning"] else None))
            assert snap_st.get("reconciling") is True, snap_st
            assert snap_st["unmatched_ai_count"] == 2, snap_st
            assert request(url, "/api/qce/status")["unmatched_ai_count"] == 2
            snap_recs = query(url)
            assert snap_recs[f"{md5_aug}.png"]["date"].startswith("2024-08-05"), snap_recs[f"{md5_aug}.png"]
            assert snap_recs[f"{md5_corrupt}.png"]["date"].startswith("2024-08-10") and snap_recs[f"{md5_corrupt}.png"]["time_source"] == "mtime", snap_recs[f"{md5_corrupt}.png"]
            assert snap_recs[f"{md5_feb}.png"]["date"] == "2025-02-28 23:59" and snap_recs[f"{md5_feb}.png"]["time_source"] == "qq_month", snap_recs[f"{md5_feb}.png"]
            assert snap_recs[f"{md5_jun}.png"]["date"] == "2026-06-30 23:59" and snap_recs[f"{md5_jun}.png"]["time_source"] == "qq_month", snap_recs[f"{md5_jun}.png"]
            assert snap_recs[f"{md5_chat}.png"]["date"].startswith("2026-06-03") and snap_recs[f"{md5_chat}.png"]["time_source"] == "chat", snap_recs[f"{md5_chat}.png"]
            assert snap_recs[f"{md5_sep}.png"]["date"].startswith("2026-09-12") and snap_recs[f"{md5_sep}.png"]["time_source"] == "mtime", snap_recs[f"{md5_sep}.png"]

            done_st = wait_for(lambda: (st if not (st := request(url, "/api/scan_status")).get("reconciling") else None))
            assert done_st["unmatched_ai_count"] == 2, done_st
            log_after = (runtime / "运行日志.log").read_text(encoding="utf-8")
            reconcile_lines = [ln for ln in log_after.splitlines() if "后台对账完成 " in ln]
            assert reconcile_lines and "缓存命中 6，新解析 0" in reconcile_lines[-1], reconcile_lines
            assert "[ERROR]" not in log_after, log_after

            # Live ImageWatcher add/delete updates unmatched_ai_count and resolves YYYY-MM display_time.
            live_added = pic / "2026-06" / "Ori" / "77777777777777777777777777777777.png"
            png(live_added, {"Software": "NovelAI", "Description": "live watch unmatched"})
            sep_ts = datetime(2026, 9, 12, 12, 0, 0).timestamp()
            os.utime(live_added, (sep_ts, sep_ts))
            wait_for(lambda: live_added.name in query(url))
            assert query(url)[live_added.name]["date"] == "2026-06-30 23:59" and query(url)[live_added.name]["time_source"] == "qq_month"
            assert request(url, "/api/scan_status")["unmatched_ai_count"] == 3
            assert request(url, "/api/qce/status")["unmatched_ai_count"] == 3
            live_added.unlink()
            wait_for(lambda: live_added.name not in query(url))
            assert request(url, "/api/scan_status")["unmatched_ai_count"] == 2
            print("PASS SQLite snapshot + display_time + unmatched_ai_count + ImageWatcher cross-feature seam")


def test_multi_account_unified_library(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-qq-multi-") as temp:
        home = Path(temp).resolve()
        qq_base = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ"
        acct_a = "nt_qq_aaaa111122223333"
        acct_b = "nt_qq_bbbb444455556666"
        pic_a = qq_base / acct_a / "nt_data/Pic"
        pic_b = qq_base / acct_b / "nt_data/Pic"

        (pic_a / "2026-08/Ori").mkdir(parents=True)
        (pic_a / "2026-08/Thumb").mkdir(parents=True)
        (pic_b / "2026-09/Ori").mkdir(parents=True)
        (pic_b / "2026-09/Thumb").mkdir(parents=True)

        unique_a_md5 = "a1111111111111111111111111111111"
        unique_b_md5 = "b2222222222222222222222222222222"
        shared_md5 = "c3333333333333333333333333333333"
        plain_a_md5 = "d4444444444444444444444444444444"

        unique_a = pic_a / "2026-08/Ori" / f"{unique_a_md5}.png"
        unique_b = pic_b / "2026-09/Ori" / f"{unique_b_md5}.png"
        shared_thumb_a = pic_a / "2026-08/Thumb" / f"{shared_md5}_720.png"
        shared_ori_b = pic_b / "2026-09/Ori" / f"{shared_md5}.png"
        plain_a = pic_a / "2026-08/Ori" / f"{plain_a_md5}.png"

        png(unique_a, {"Software": "NovelAI", "Description": "account a unique"})
        png(unique_b, {"Software": "NovelAI", "Description": "account b unique"})
        png(shared_thumb_a, {})  # Stripped Thumb on Account A
        png(shared_ori_b, {"Software": "NovelAI", "Description": "shared cross-account prompt"})
        png(plain_a, {})

        # Force unique_b's mtime to 2026-10 so 2026-09 QQ YYYY-MM resolution is exercised (unique_a has chat_time 2026-09-05).
        oct_ts = datetime(2026, 10, 15, 11, 20, 0).timestamp()
        os.utime(unique_b, (oct_ts, oct_ts))

        data = home / "Users" / USER / "state"
        data.mkdir(parents=True)
        # Pre-seed friendly saved library labels for the two container hashes + SourceArchive.
        (data / "tiefsee_filter_config.json").write_text(json.dumps({
            "auto_check_update": False,
            "auto_sync_qce": False,
            "ai_only": True,
            "folder_favs": [
                {"path": str(pic_a), "name": f"QQ {ACCOUNT} · 全部月份", "kind": "qq", "qq": acct_a},
                {"path": str(pic_b), "name": f"QQ {FIRST} · 全部月份", "kind": "qq", "qq": acct_b},
            ],
        }, ensure_ascii=False))
        chat_ts = int(datetime(2026, 9, 5, 14, 0, 0).timestamp())
        (data / "image_sources.tsv").write_text("\n".join([
            "#md5\tqq\tgroup\ttime\tkind\tactor\tmsg_id",
            f"{unique_a_md5}\t{FIRST}\t{GROUPS[0]}\t{chat_ts}\td\t0\tmsg-ua",
            f"{shared_md5}\t{SECOND}\t{GROUPS[1]}\t{chat_ts}\td\t0\tmsg-sh",
        ]) + "\n", encoding="utf-8")
        (data / "qq_groups.json").write_text(json.dumps({
            "version": 1,
            "groups": {GROUPS[0]: {"name": NAMES[0], "last": chat_ts}, GROUPS[1]: {"name": NAMES[1], "last": chat_ts}},
        }, ensure_ascii=False))
        (data / "qq_people.json").write_text(json.dumps({
            "version": 1,
            "people": {
                FIRST: {"nick": "甲发图", "cards": {}, "first": chat_ts, "last": chat_ts},
                SECOND: {"nick": "乙发图", "cards": {}, "first": chat_ts, "last": chat_ts},
            },
        }, ensure_ascii=False))

        with backend(binary, home, data) as (_, url, runtime):
            detected = request(url, "/api/qq_detect")
            assert detected["ok"], detected
            unified = detected.get("unified")
            assert unified and unified.get("kind") == "qq_all" and unified.get("name") == "全部 QQ 账号", detected
            assert {Path(r).resolve() for r in unified.get("roots", [])} == {pic_a.resolve(), pic_b.resolve()}, unified

            # Scan unified multi-root library in ai_only=True mode.
            scan_res = request(url, "/api/scan", {
                "folder": "全部 QQ 账号",
                "kind": "qq_all",
                "roots": [str(pic_a), str(pic_b)],
                "recursive": True,
                "ai_only": True,
                "dedupe": True,
            })
            assert scan_res.get("ok"), scan_res
            wait_for(lambda: not request(url, "/api/scan_status")["scanning"])

            st = request(url, "/api/scan_status")
            assert st["qq_library"] is True, st
            assert st["library_kind"] == "qq_all", st
            assert st["folder"] == "全部 QQ 账号", st
            assert {Path(r).resolve() for r in st.get("roots", [])} == {pic_a.resolve(), pic_b.resolve()}, st
            assert st["unmatched_ai_count"] == 1, st  # unique_b_md5 only
            assert st["stats"]["none"] == 1 and st["stats"]["ai"] == 3 and st["stats"]["all"] == 4, st

            all_items = query(url, source="ai")
            assert set(all_items) == {unique_a.name, unique_b.name, shared_ori_b.name}, all_items
            assert plain_a.name in query(url, source="all"), query(url, source="all")
            shared_item = all_items[shared_ori_b.name]
            assert shared_item["source"] == "novelai" and shared_item["origin_tag"] == "ori", shared_item
            assert "shared cross-account prompt" in shared_item["prompt"], shared_item
            assert shared_item["sender_qq"] == SECOND and shared_item["group_name"] == NAMES[1], shared_item
            assert set(shared_item.get("accounts", [])) == {acct_a, acct_b}, shared_item
            assert all_items[unique_a.name]["date"].startswith("2026-09-05"), all_items[unique_a.name]
            assert all_items[unique_b.name]["date"] == "2026-09-30 23:59" and all_items[unique_b.name]["time_source"] == "qq_month", all_items[unique_b.name]

            facets = request(url, "/api/facets")
            acct_facets = {x["id"]: x for x in facets.get("accounts", {}).get("items", [])}
            assert set(acct_facets) == {acct_a, acct_b}, facets
            assert acct_facets[acct_a]["count"] == 3 and acct_facets[acct_b]["count"] == 2, acct_facets
            assert f"QQ {ACCOUNT}" in acct_facets[acct_a]["label"], acct_facets[acct_a]
            assert f"QQ {FIRST}" in acct_facets[acct_b]["label"], acct_facets[acct_b]

            only_a = query(url, source="ai", account=acct_a)
            assert set(only_a) == {unique_a.name, shared_ori_b.name}, only_a
            only_a_all = query(url, source="all", account=acct_a)
            assert set(only_a_all) == {unique_a.name, shared_ori_b.name, plain_a.name}, only_a_all
            only_b = query(url, source="ai", account=acct_b)
            assert set(only_b) == {unique_b.name, shared_ori_b.name}, only_b

            cfg = request(url, "/api/config")
            assert cfg["last_folder"] == "全部 QQ 账号", cfg
            assert {Path(r).resolve() for r in cfg.get("last_roots", [])} == {pic_a.resolve(), pic_b.resolve()}, cfg
            qq_all_favs = [f for f in cfg["folder_favs"] if f.get("kind") == "qq_all"]
            assert len(qq_all_favs) == 1 and qq_all_favs[0]["name"] == "全部 QQ 账号", cfg["folder_favs"]
            print("PASS unified multi-account scan, cross-account Ori/Thumb dedupe, accounts facet & filtering")

        # Warm SQLite snapshot cold restart with delayed reconcile: both accounts load immediately,
        # reconcile does not delete sibling account rows, and live ImageWatcher watches both roots.
        with backend(binary, home, data, env={"KOKOMI_TEST_RECONCILE_DELAY_MS": "900"}) as (_, url, runtime):
            snap_st = wait_for(lambda: (s if (s := request(url, "/api/scan_status")).get("folder") and not s["scanning"] else None))
            assert snap_st.get("reconciling") is True, snap_st
            assert snap_st["library_kind"] == "qq_all" and snap_st["unmatched_ai_count"] == 1, snap_st
            snap_items = query(url, source="ai")
            assert set(snap_items) == {unique_a.name, unique_b.name, shared_ori_b.name}, snap_items
            assert set(query(url, source="ai", account=acct_a)) == {unique_a.name, shared_ori_b.name}
            assert set(query(url, source="ai", account=acct_b)) == {unique_b.name, shared_ori_b.name}

            done_st = wait_for(lambda: (s if not (s := request(url, "/api/scan_status")).get("reconciling") else None))
            assert done_st["unmatched_ai_count"] == 1, done_st
            after_reconcile = query(url, source="ai")
            assert set(after_reconcile) == {unique_a.name, unique_b.name, shared_ori_b.name}, after_reconcile

            # Simultaneous live ImageWatcher drops into BOTH accounts + cross-account stripped Thumb dedupe.
            live_a_md5 = "e5555555555555555555555555555555"
            live_b_md5 = "f6666666666666666666666666666666"
            live_a = pic_a / "2026-08/Ori" / f"{live_a_md5}.png"
            live_b = pic_b / "2026-09/Ori" / f"{live_b_md5}.png"
            live_b_dup_thumb_on_a = pic_a / "2026-08/Thumb" / f"{live_b_md5}_720.png"
            png(live_a, {"Software": "NovelAI", "Description": "live watch a"})
            png(live_b, {"Software": "NovelAI", "Description": "live watch b"})
            wait_for(lambda: {live_a.name, live_b.name} <= set(query(url, source="ai")))
            png(live_b_dup_thumb_on_a, {})  # Stripped Thumb arriving on Acct A for Acct B's Ori
            wait_for(lambda: acct_a in query(url, source="ai")[live_b.name].get("accounts", []))
            assert len(query(url, source="ai")) == 5, query(url, source="ai")
            assert request(url, "/api/scan_status")["unmatched_ai_count"] == 3
            assert live_a.name in query(url, source="ai", account=acct_a) and live_a.name not in query(url, source="ai", account=acct_b)
            assert live_b.name in query(url, source="ai", account=acct_b) and live_b.name in query(url, source="ai", account=acct_a)
            print("PASS warm SQLite multi-account snapshot + dual-root simultaneous ImageWatcher")

            # Deleting single-account fav while unified library is open must keep shared entries.
            preview_a = request(url, "/api/library_delete_preview", {"path": str(pic_a)})
            assert preview_a["ok"] and preview_a["index"] == 0 and preview_a["shared"] >= 1, preview_a

            # Permission-denied isolation: chmod 000 Acct B does NOT break watching Acct A or wipe Acct B records.
            live_a2_md5 = "12121212121212121212121212121212"
            live_a2 = pic_a / "2026-08/Ori" / f"{live_a2_md5}.png"
            with unreadable_qq_directory(home, pic_b):
                png(live_a2, {"Software": "NovelAI", "Description": "live watch a while b denied"})
                wait_for(lambda: live_a2.name in query(url, source="ai"))
                cur_after_deny = query(url, source="ai")
                assert {unique_a.name, unique_b.name, shared_ori_b.name, live_a.name, live_b.name, live_a2.name} == set(cur_after_deny), cur_after_deny

            log_text = (runtime / "运行日志.log").read_text(encoding="utf-8")
            assert "[ERROR]" not in log_text, log_text
            for secret in (USER, ACCOUNT, FIRST, SECOND, *GROUPS, *NAMES, acct_a, acct_b):
                assert secret not in log_text, secret
            print("PASS per-root permission-denied ImageWatcher isolation and log redaction")


def test_dedupe_off_distinct_ids_and_cross_account_move(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-qq-dedupe-off-") as temp:
        home = Path(temp).resolve()
        qq_base = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ"
        acct_a = "nt_qq_aaaa111122223333"
        acct_b = "nt_qq_bbbb444455556666"
        pic_a = qq_base / acct_a / "nt_data/Pic"
        pic_b = qq_base / acct_b / "nt_data/Pic"
        (pic_a / "2026-08/Ori").mkdir(parents=True)
        (pic_b / "2026-09/Ori").mkdir(parents=True)
        (pic_b / "2026-09/Thumb").mkdir(parents=True)

        shared_md5 = "c3333333333333333333333333333333"
        move_md5 = "d4444444444444444444444444444444"
        file_a = pic_a / "2026-08/Ori" / f"{shared_md5}.png"
        file_b = pic_b / "2026-09/Ori" / f"{shared_md5}.png"
        move_src = pic_a / "2026-08/Ori" / f"{move_md5}.png"

        png(file_a, {"Software": "NovelAI", "Description": "account-a-copy", "Unused": "A" * 10})
        png(move_src, {"Software": "NovelAI", "Description": "cross-account-move"})

        data = home / "state"
        data.mkdir()
        (data / "tiefsee_filter_config.json").write_text(json.dumps({
            "auto_check_update": False, "auto_sync_qce": False,
            "folder_favs": [
                {"path": str(pic_a), "name": f"QQ {ACCOUNT} · 全部月份", "kind": "qq", "qq": acct_a},
                {"path": str(pic_b), "name": f"QQ {FIRST} · 全部月份", "kind": "qq", "qq": acct_b},
            ],
        }, ensure_ascii=False))

        # 1) Cache file_a with dedupe=False, then add same-MD5 file_b offline, restart to run snapshot + reconcile.
        with backend(binary, home, data) as (_, url, _):
            assert request(url, "/api/scan", {
                "folder": "全部 QQ 账号", "kind": "qq_all",
                "roots": [str(pic_a), str(pic_b)], "recursive": True, "ai_only": False, "dedupe": False,
            })["ok"]
            wait_for(lambda: not request(url, "/api/scan_status")["scanning"])
            assert len(request(url, "/api/query", {})["items"]) == 2

        png(file_b, {"Software": "NovelAI", "Description": "account-b-copy", "Unused": "B" * 40})
        bytes_a = file_a.read_bytes()
        bytes_b = file_b.read_bytes()
        assert bytes_a != bytes_b

        with backend(binary, home, data, env={"KOKOMI_TEST_RECONCILE_DELAY_MS": "300"}) as (_, url, _):
            wait_for(lambda: (st := request(url, "/api/scan_status")).get("folder") and not st["scanning"] and not st.get("reconciling"))
            items = request(url, "/api/query", {})["items"]
            shared_items = [it for it in items if it["name"] == f"{shared_md5}.png"]
            assert len(shared_items) == 2, items
            id_a, id_b = shared_items[0]["id"], shared_items[1]["id"]
            assert id_a != id_b, f"dedupe=false must assign distinct IDs to same-MD5 copies: {shared_items}"
            rec_a = next(it for it in shared_items if it["account"] == acct_a)
            rec_b = next(it for it in shared_items if it["account"] == acct_b)
            assert request(url, f"/api/img?id={rec_a['id']}") == bytes_a
            assert request(url, f"/api/img?id={rec_b['id']}") == bytes_b
            print("PASS dedupe=false overlapping-MD5 distinct record IDs and /api/img bytes")

            # 2) Cross-account move updates account & account_labels in 全部 QQ 账号 immediately.
            move_rec = next(it for it in items if it["name"] == f"{move_md5}.png")
            assert move_rec["account"] == acct_a, move_rec
            assert request(url, "/api/batch_export", {
                "mode": "move", "target_dir": str(pic_b / "2026-09/Ori"),
                "ids": [move_rec["id"]], "expected_count": 1,
            })["ok"]
            assert f"{move_md5}.png" in query(url, account=acct_b)
            assert f"{move_md5}.png" not in query(url, account=acct_a)
            moved_item = query(url, account=acct_b)[f"{move_md5}.png"]
            assert moved_item["account"] == acct_b and moved_item["accounts"] == [acct_b], moved_item
            assert request(url, "/api/undo_move", {})["restored"] == 1
            wait_for(lambda: f"{move_md5}.png" in query(url, account=acct_a))
            assert f"{move_md5}.png" not in query(url, account=acct_b)
            print("PASS cross-account move updates account filter, account_labels, and undo")


def test_nested_chmod_000_no_purge(binary):
    import sqlite3
    with tempfile.TemporaryDirectory(prefix="kokomi-qq-nested-perm-") as temp:
        home = Path(temp).resolve()
        pic = qq_pic(home)
        feb_ori = pic / "2025-02/Ori"
        sep_ori = pic / "2026-09/Ori"
        feb_ori.mkdir(parents=True)
        sep_ori.mkdir(parents=True)

        md5_feb = "33333333333333333333333333333333"
        md5_sep = "66666666666666666666666666666666"
        feb_img = feb_ori / f"{md5_feb}.png"
        sep_img = sep_ori / f"{md5_sep}.png"
        png(feb_img, {"Software": "NovelAI", "Description": "feb preserved"})
        png(sep_img, {"Software": "NovelAI", "Description": "sep readable"})

        data = home / "state"
        data.mkdir()
        sqlite_path = data / "tiefsee_filter_cache.sqlite"

        with backend(binary, home, data) as (_, url, _):
            assert len(scan(url, pic)) == 2

            # A) Nested parent chmod 0400 (missing +x, Directory.Exists(parent) == False!) while a file event
            #    in 2025-02/Ori is pending, then wait across multiple 4s BackgroundTick cycles -> must NEVER delete feb_img!
            mode_2025 = stat.S_IMODE((pic / "2025-02").stat().st_mode)
            png(feb_img, {"Software": "NovelAI", "Description": "feb updated before lock"})
            time.sleep(0.4)
            (pic / "2025-02").chmod(0o400)
            try:
                time.sleep(7)
                assert feb_img.name in query(url), "nested chmod 0400 must not delete cached record during watcher flush"
            finally:
                (pic / "2025-02").chmod(mode_2025)

            with unreadable_qq_directory(home, pic / "2025-02"):
                trigger = pic / "trigger_reconcile"
                trigger.mkdir()
                trigger.rmdir()
                time.sleep(7)
                assert feb_img.name in query(url), "nested chmod 000 must not delete cached record during watcher reconcile"

        with sqlite3.connect(f"file:{sqlite_path}?mode=ro", uri=True) as conn:
            paths = {row[0] for row in conn.execute("SELECT path FROM file")}
        assert str(feb_img) in paths, paths

        # B) Partial enumeration failure during ReconcileRootsMac:
        #    1) multi-root non-recursive where one root is chmod 000 and another has files (rootFiles/totalFiles > 0),
        #    2) recursive where nested 2025-02/Ori is chmod 000 and 2026-09/Ori has files.
        #    Neither may purge unread rows from SQLite!
        with backend(binary, home, data) as (_, url, _):
            assert request(url, "/api/scan", {
                "folder": "全部 QQ 账号", "kind": "qq_all",
                "roots": [str(feb_ori), str(sep_ori)], "recursive": False, "ai_only": False, "dedupe": False,
            })["ok"]
            wait_for(lambda: not request(url, "/api/scan_status")["scanning"])
            assert {feb_img.name, sep_img.name} <= set(query(url))

        with unreadable_qq_directory(home, feb_ori):
            with backend(binary, home, data) as (_, url, _):
                wait_for(lambda: (st := request(url, "/api/scan_status")).get("folder") and not st["scanning"] and not st.get("reconciling"))
                assert feb_img.name in query(url), "non-recursive partial chmod 000 root must not purge cached rows"

        with sqlite3.connect(f"file:{sqlite_path}?mode=ro", uri=True) as conn:
            paths = {row[0] for row in conn.execute("SELECT path FROM file")}
        assert str(feb_img) in paths, paths

        with backend(binary, home, data) as (_, url, _):
            assert len(scan(url, pic)) == 2
        with unreadable_qq_directory(home, feb_ori):
            with backend(binary, home, data) as (_, url, _):
                wait_for(lambda: (st := request(url, "/api/scan_status")).get("folder") and not st["scanning"] and not st.get("reconciling"))
                assert feb_img.name in query(url), "recursive reconcile must preserve rows of unreadable leaf directory"

        with sqlite3.connect(f"file:{sqlite_path}?mode=ro", uri=True) as conn:
            paths = {row[0] for row in conn.execute("SELECT path FROM file")}
        assert str(feb_img) in paths, paths
        print("PASS nested chmod 000 watcher and partial-reconcile SQLite preservation")


def test_file_dataline_identifiers_and_uuid_guard(binary):
    import hashlib
    import sqlite3
    with tempfile.TemporaryDirectory(prefix="kokomi-qq-t4-s1-") as temp:
        home = Path(temp).resolve()
        # 1) Ordinary non-QQ folder with YYYY-MM/Ori/foo.png and UUID stem must NOT get origin_tag='ori', month fallback, or fake qq_media_key.
        ordinary = home / "my_folder"
        ordinary_ori = ordinary / "2026-01" / "Ori"
        ordinary_ori.mkdir(parents=True)
        ordinary_foo = ordinary_ori / "foo.png"
        ordinary_uuid = ordinary_ori / "550e8400-e29b-41d4-a716-446655440000.png"
        png(ordinary_foo, {"Software": "NovelAI", "Description": "ordinary folder ori"})
        png(ordinary_uuid, {"Software": "NovelAI", "Description": "ordinary uuid"})
        sep_ts = datetime(2026, 9, 12, 12, 0, 0).timestamp()
        os.utime(ordinary_foo, (sep_ts, sep_ts))
        os.utime(ordinary_uuid, (sep_ts, sep_ts))

        # 2) Real QQ structure: Pic (continuous + braced 32-hex), File (UUID dir + UUID stem Ori/Thumb), dataline (+ .thumb).
        qq_acct = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ/nt_qq_t4slice1"
        nt_data = qq_acct / "nt_data"
        pic_dir = nt_data / "Pic"
        file_dir = nt_data / "File"
        dataline_dir = nt_data / "dataline"
        (pic_dir / "2026-06/Ori").mkdir(parents=True)
        (pic_dir / "2026-06/Thumb").mkdir(parents=True)
        (file_dir / "Ori/550e8400-e29b-41d4-a716-446655440000").mkdir(parents=True)
        (file_dir / "Ori/770e8400-e29b-41d4-a716-446655440000").mkdir(parents=True)
        (file_dir / "Thumb").mkdir(parents=True)
        (dataline_dir / ".thumb").mkdir(parents=True)

        pic_md5 = "12121212121212121212121212121212"
        braced_md5 = "34343434343434343434343434343434"
        pic_ori = pic_dir / "2026-06/Ori" / f"{pic_md5}.png"
        pic_braced = pic_dir / "2026-06/Thumb" / f"{{{braced_md5}}}_720.png"
        png(pic_ori, {"Software": "NovelAI", "Description": "pic ori"})
        png(pic_braced, {"Software": "NovelAI", "Description": "pic braced"})

        file_550e = file_dir / "Ori/550e8400-e29b-41d4-a716-446655440000/image.png"
        file_770e = file_dir / "Ori/770e8400-e29b-41d4-a716-446655440000/image.png"
        file_uuid_ori = file_dir / "Ori/880e8400-e29b-41d4-a716-446655440000.png"
        file_uuid_thumb = file_dir / "Thumb/880e8400-e29b-41d4-a716-446655440000.jpg"
        png(file_550e, {"Software": "NovelAI", "Description": "file 550e unique"})
        png(file_770e, {"Software": "NovelAI", "Description": "file 770e other", "Unused": "diff" * 8})
        png(file_uuid_ori, {"Software": "NovelAI", "Description": "file uuid ori"})
        from PIL import Image as PilImage
        PilImage.new("RGB", (128, 128), (12, 120, 210)).save(file_uuid_thumb, format="JPEG")

        dl_photo = dataline_dir / "dl_photo.jpg"
        dl_thumb = dataline_dir / ".thumb/dl_thumb.jpg"
        PilImage.new("RGB", (256, 256), (90, 180, 70)).save(dl_photo, format="JPEG", quality=92)
        PilImage.new("RGB", (64, 64), (90, 180, 70)).save(dl_thumb, format="JPEG", quality=75)

        md5_550e = hashlib.md5(file_550e.read_bytes()).hexdigest()
        md5_770e = hashlib.md5(file_770e.read_bytes()).hexdigest()
        md5_880e = hashlib.md5(file_uuid_ori.read_bytes()).hexdigest()
        md5_dl = hashlib.md5(dl_photo.read_bytes()).hexdigest()
        md5_dl_thumb = hashlib.md5(dl_thumb.read_bytes()).hexdigest()

        data = home / "state"
        data.mkdir()
        exports = home / "exports"
        exports.mkdir()
        # Pre-seed legacy path-based star on file_770e before startup
        (data / "image_stars.json").write_text(json.dumps({
            "version": 1,
            "stars": {"path:" + str(file_770e): 1770000000000},
        }), encoding="utf-8")
        (data / "tiefsee_filter_config.json").write_text(json.dumps({
            "auto_check_update": False, "auto_sync_qce": False, "qce_export_dir": str(exports),
        }), encoding="utf-8")

        with backend(binary, home, data) as (_, url, runtime):
            ord_recs = scan(url, ordinary, ai_only=False)
            assert ord_recs["foo.png"]["origin_tag"] == "", ord_recs["foo.png"]
            assert ord_recs["foo.png"]["date"].startswith("2026-09-12"), ord_recs["foo.png"]
            assert request(url, "/api/facets")["origins"]["ori"] == 0

            # Scan Pic + File + dataline together (explicit roots for Slice 1 before Slice 2 resolver)
            assert request(url, "/api/scan", {
                "folder": str(pic_dir), "kind": "qq_single",
                "roots": [str(pic_dir), str(file_dir), str(dataline_dir)],
                "recursive": True, "ai_only": False, "dedupe": True, "wait": True,
            })["ok"]
            wait_for(lambda: not request(url, "/api/scan_status")["scanning"])
            items = request(url, "/api/query", {"source": "all"})["items"]
            assert len(items) == 8, f"Expected all 8 distinct QQ files (no UUID dedupe merge!): {items}"
            by_path = {it["path"]: it for it in items}
            assert by_path[str(pic_ori)]["origin_tag"] == "ori"
            assert by_path[str(pic_braced)]["origin_tag"] == "thumb"
            assert by_path[str(file_550e)]["origin_tag"] == "ori"
            assert by_path[str(file_uuid_ori)]["origin_tag"] == "ori"
            assert by_path[str(file_uuid_thumb)]["origin_tag"] == "thumb"
            assert by_path[str(dl_photo)]["origin_tag"] == ""
            assert by_path[str(dl_thumb)]["origin_tag"] == "thumb"
            assert by_path[str(file_770e)]["starred"] is True

            # Star file_550e and dl_photo before QCE sync
            assert request(url, "/api/star", {"ids": [by_path[str(file_550e)]["id"], by_path[str(dl_photo)]["id"]]})["ok"]

            # Sync QCE export with valid file sightings and invalid/mismatched ones
            chat_ts = int(datetime(2026, 7, 15, 10, 30, 0).timestamp())
            export_file = exports / f"group_filetest_{GROUPS[0]}_20260715_103000.json"
            export_file.write_text(json.dumps({
                "chatInfo": {"type": "group", "peerUid": GROUPS[0], "name": NAMES[0]},
                "messages": [
                    {
                        "id": "msg-file-valid", "timestamp": chat_ts,
                        "sender": {"uin": FIRST, "nickname": "文件发送者"},
                        "content": {"elements": [{"type": "file", "data": {
                            "filename": "image.png", "md5": md5_550e, "fileSize": file_550e.stat().st_size,
                        }}]},
                    },
                    {
                        "id": "msg-dl-valid", "timestamp": chat_ts + 10,
                        "sender": {"uin": SECOND, "nickname": "数据线发送者"},
                        "content": {"elements": [{"type": "file", "data": {
                            "filename": "dl_photo.jpg", "md5": md5_dl, "fileSize": dl_photo.stat().st_size,
                        }}]},
                    },
                    {
                        "id": "msg-file-no-md5", "timestamp": chat_ts + 20,
                        "sender": {"uin": SECOND, "nickname": "无MD5"},
                        "content": {"elements": [{"type": "file", "data": {
                            "filename": "image.png", "fileSize": 123,
                        }}]},
                    },
                    {
                        "id": "msg-file-zip", "timestamp": chat_ts + 30,
                        "sender": {"uin": SECOND, "nickname": "压缩包"},
                        "content": {"elements": [{"type": "file", "data": {
                            "filename": "archive.zip", "md5": md5_770e, "fileSize": file_770e.stat().st_size,
                        }}]},
                    },
                    {
                        "id": "msg-ext-mismatch", "timestamp": chat_ts + 40,
                        "sender": {"uin": SECOND, "nickname": "扩展名不匹配"},
                        "content": {"elements": [{"type": "file", "data": {
                            "filename": "dl_thumb.png", "md5": md5_dl_thumb, "fileSize": dl_thumb.stat().st_size,
                        }}]},
                    },
                    {
                        "id": "msg-size-mismatch", "timestamp": chat_ts + 50,
                        "sender": {"uin": SECOND, "nickname": "大小不匹配"},
                        "content": {"elements": [{"type": "file", "data": {
                            "filename": "880e8400-e29b-41d4-a716-446655440000.png", "md5": md5_880e, "fileSize": 999999,
                        }}]},
                    },
                ],
            }, ensure_ascii=False), encoding="utf-8")
            os.utime(export_file, (chat_ts, chat_ts))
            sync_res = request(url, "/api/sync_qce_now", {})
            assert sync_res.get("ok") and sync_res.get("files") == 1, sync_res

            after_items = request(url, "/api/query", {"source": "all"})["items"]
            after_by_path = {it["path"]: it for it in after_items}
            # Valid content_md5 matches
            rec_550e = after_by_path[str(file_550e)]
            assert rec_550e["sender_qq"] == FIRST and rec_550e["group_name"] == NAMES[0], rec_550e
            assert rec_550e["date"].startswith("2026-07-15"), rec_550e
            assert request(url, f"/api/image_sources?id={rec_550e['id']}")["found"] is True
            rec_dl = after_by_path[str(dl_photo)]
            assert rec_dl["sender_qq"] == SECOND and rec_dl["group_name"] == NAMES[0], rec_dl

            # Non-matching / missing-MD5 / non-image / ext-mismatch / size-mismatch stay unmatched
            assert after_by_path[str(file_770e)]["sender_qq"] == "", after_by_path[str(file_770e)]
            assert after_by_path[str(dl_thumb)]["sender_qq"] == "", after_by_path[str(dl_thumb)]
            assert after_by_path[str(file_uuid_ori)]["sender_qq"] == "", after_by_path[str(file_uuid_ori)]

            # Stars preserved across content_md5 computation and QCE sync
            assert rec_550e["starred"] is True
            assert rec_dl["starred"] is True
            assert after_by_path[str(file_770e)]["starred"] is True

        sqlite_path = data / "tiefsee_filter_cache.sqlite"
        with sqlite3.connect(f"file:{sqlite_path}?mode=ro", uri=True) as conn:
            rows = {row[0]: row[1:] for row in conn.execute("SELECT path, root_kind, qq_media_key, content_md5 FROM file")}
        assert rows[str(ordinary_foo)] == ("folder", "", ""), rows[str(ordinary_foo)]
        assert rows[str(ordinary_uuid)] == ("folder", "", ""), rows[str(ordinary_uuid)]
        assert rows[str(pic_ori)] == ("pic", pic_md5, ""), rows[str(pic_ori)]
        assert rows[str(pic_braced)] == ("pic", braced_md5, ""), rows[str(pic_braced)]
        assert rows[str(file_550e)] == ("file", "", md5_550e), rows[str(file_550e)]
        assert rows[str(file_uuid_ori)] == ("file", "", md5_880e), rows[str(file_uuid_ori)]
        assert rows[str(dl_photo)] == ("dataline", "", md5_dl), rows[str(dl_photo)]
        print("PASS Slice 1 identifier separation, UUID guard, non-QQ folder guard, content_md5 QCE file match, and star preservation")


def test_whitelist_pic_file_dataline_and_watcher(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-qq-t4-s2-") as tmp:
        home = Path(tmp).resolve()
        qq_base = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ"
        acct_id = "nt_qq_t4slice2"
        nt_data = qq_base / acct_id / "nt_data"
        pic_dir = nt_data / "Pic"
        file_dir = nt_data / "File"
        dl_dir = nt_data / "dataline"

        (pic_dir / "2026-06/Ori").mkdir(parents=True)
        (file_dir / "Ori/110e8400-e29b-41d4-a716-446655440000").mkdir(parents=True)
        (file_dir / "Thumb").mkdir(parents=True)
        (file_dir / "ThumbTemp").mkdir(parents=True)
        (nt_data / "nt_db").mkdir(parents=True)
        (nt_data / "Emoji").mkdir(parents=True)

        pic_md5 = "1234567890abcdef1234567890abcdef"
        pic_img = pic_dir / "2026-06/Ori" / f"{pic_md5}.png"
        file_ori = file_dir / "Ori/110e8400-e29b-41d4-a716-446655440000/allowed_file.png"
        file_thumb = file_dir / "Thumb/allowed_thumb.jpg"
        file_thumbtemp = file_dir / "ThumbTemp/junk_thumbtemp.png"
        file_outside = file_dir / "outside_direct.png"
        file_nonimg = file_dir / "Ori/readme.txt"
        nt_db_junk = nt_data / "nt_db/db_junk.png"
        emoji_junk = nt_data / "Emoji/emoji_junk.png"

        png(pic_img, {"Software": "NovelAI", "Description": "pic s2"})
        png(file_ori, {"Software": "NovelAI", "Description": "file ori s2"})
        png(file_thumb, {})
        png(file_thumbtemp, {"Software": "NovelAI", "Description": "skip thumbtemp"})
        png(file_outside, {"Software": "NovelAI", "Description": "skip direct file"})
        file_nonimg.write_text("not an image", encoding="utf-8")
        png(nt_db_junk, {"Software": "NovelAI", "Description": "skip nt_db"})
        png(emoji_junk, {"Software": "NovelAI", "Description": "skip emoji"})

        data = home / "state"
        data.mkdir()
        (data / "tiefsee_filter_config.json").write_text(json.dumps({
            "auto_check_update": False, "auto_sync_qce": False, "ai_only": False,
        }))

        with backend(binary, home, data) as (_, url, _):
            detect = request(url, "/api/qq_detect")
            assert detect["ok"] and len(detect["all_accounts"]) == 1, detect
            assert "unified" not in detect, f"1 account with Pic+File must not trigger unified qq_all: {detect}"
            acct = detect["all_accounts"][0]
            assert acct["qq"] == acct_id, acct
            assert set(acct.get("roots", [])) == {str(pic_dir), str(file_dir)}, acct

            # Scan the account root / qq_single roots
            res = request(url, "/api/scan", {
                "folder": str(pic_dir), "kind": "qq_single",
                "recursive": True, "ai_only": False, "wait": True,
            })
            assert res.get("ok"), res
            wait_for(lambda: (st := request(url, "/api/scan_status")) and not st["scanning"])
            status = request(url, "/api/scan_status")
            assert set(status.get("roots", [])) == {str(pic_dir), str(file_dir)}, status

            items = request(url, "/api/query", {"source": "all"})["items"]
            by_path = {it["path"]: it for it in items}
            assert set(by_path) == {str(pic_img), str(file_ori), str(file_thumb)}, by_path
            assert by_path[str(file_ori)]["account"] == acct_id, by_path[str(file_ori)]
            assert by_path[str(file_thumb)]["account"] == acct_id, by_path[str(file_thumb)]

            # Drop whitelisted and junk files under existing File root while ImageWatcher is active
            live_file_ok = file_dir / "Ori/220e8400-e29b-41d4-a716-446655440000/live_file_ok.png"
            live_file_ok.parent.mkdir(parents=True)
            live_thumbtemp = file_dir / "ThumbTemp/live_thumbtemp.png"
            live_outside = file_dir / "outside_live.png"
            png(live_thumbtemp, {"Software": "NovelAI", "Description": "live skip thumbtemp"})
            png(live_outside, {"Software": "NovelAI", "Description": "live skip direct"})
            png(live_file_ok, {"Software": "NovelAI", "Description": "live file ok"})
            wait_for(lambda: any(it["path"] == str(live_file_ok) for it in request(url, "/api/query", {"source": "all"})["items"]), seconds=15)

            # Create nt_data/dataline live under the already-tracked account
            (dl_dir / ".thumb").mkdir(parents=True)
            (dl_dir / ".tmp").mkdir(parents=True)
            (dl_dir / "temp").mkdir(parents=True)
            dl_ok = dl_dir / "live_dl.png"
            dl_thumb = dl_dir / ".thumb/live_dl_thumb.jpg"
            dl_tmp_junk = dl_dir / ".tmp/junk_tmp.png"
            dl_temp_junk = dl_dir / "temp/junk_temp.jpg"
            png(dl_tmp_junk, {"Software": "NovelAI", "Description": "skip .tmp"})
            png(dl_temp_junk, {"Software": "NovelAI", "Description": "skip temp"})
            png(dl_ok, {"Software": "NovelAI", "Description": "live dataline ok"})
            png(dl_thumb, {})

            wait_for(
                lambda: {str(dl_ok), str(dl_thumb)} <= {
                    it["path"] for it in request(url, "/api/query", {"source": "all"})["items"]
                },
                seconds=18,
            )
            after_paths = {it["path"]: it for it in request(url, "/api/query", {"source": "all"})["items"]}
            assert set(after_paths) == {
                str(pic_img), str(file_ori), str(file_thumb), str(live_file_ok), str(dl_ok), str(dl_thumb),
            }, after_paths
            assert after_paths[str(dl_ok)]["account"] == acct_id, after_paths[str(dl_ok)]
            assert after_paths[str(dl_thumb)]["origin_tag"] == "thumb", after_paths[str(dl_thumb)]

        # Re-open cold to confirm Scanner and ImageWatcher share the exact same dataline/File whitelist rules
        with backend(binary, home, data) as (_, url, _):
            assert request(url, "/api/scan", {
                "folder": str(pic_dir), "kind": "qq_single",
                "recursive": True, "ai_only": False, "wait": True,
            }).get("ok")
            wait_for(lambda: (st := request(url, "/api/scan_status")) and not st["scanning"])
            cold_paths = {it["path"] for it in request(url, "/api/query", {"source": "all"})["items"]}
            assert cold_paths == {
                str(pic_img), str(file_ori), str(file_thumb), str(live_file_ok), str(dl_ok), str(dl_thumb),
            }, cold_paths
        print("PASS Slice 2 unified whitelist root resolver for Pic+File+dataline and live ImageWatcher discovery")


def test_library_identity_dynamic_all_and_offline_roots(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-qq-t4-s3-") as tmp:
        home = Path(tmp).resolve()
        qq_base = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ"
        acct_a = "nt_qq_acctalpha"
        acct_b = "nt_qq_acctbravo"
        acct_c = "nt_qq_acctcharlie"

        pic_a = qq_base / acct_a / "nt_data/Pic"
        file_a = qq_base / acct_a / "nt_data/File"
        dl_a = qq_base / acct_a / "nt_data/dataline"
        pic_b = qq_base / acct_b / "nt_data/Pic"
        pic_c = qq_base / acct_c / "nt_data/Pic"

        (pic_a / "2026-06/Ori").mkdir(parents=True)
        (file_a / "Ori/11111111-1111-1111-1111-111111111111").mkdir(parents=True)
        dl_a.mkdir(parents=True)
        (pic_b / "2026-06/Ori").mkdir(parents=True)

        img_a1 = pic_a / "2026-06/Ori/11111111111111111111111111111111.png"
        img_a_file = file_a / "Ori/11111111-1111-1111-1111-111111111111/a_file.png"
        img_a_dl = dl_a / "a_dl.png"
        img_b1 = pic_b / "2026-06/Ori/22222222222222222222222222222222.png"
        png(img_a1, {"Software": "NovelAI", "Description": "alpha pic"})
        png(img_a_file, {"Software": "NovelAI", "Description": "alpha file"})
        png(img_a_dl, {"Software": "NovelAI", "Description": "alpha dl"})
        png(img_b1, {"Software": "NovelAI", "Description": "bravo pic"})

        data = home / "state"
        data.mkdir()
        # 1) Legacy fav migration ("kind": "qq", no library_id) -> kind="qq_single" + deterministic library_id
        (data / "tiefsee_filter_config.json").write_text(json.dumps({
            "auto_check_update": False, "auto_sync_qce": False, "ai_only": False,
            "folder_favs": [
                {"path": str(pic_a), "name": "Alpha Legacy", "kind": "qq", "qq": acct_a, "roots": []},
            ],
        }))

        with backend(binary, home, data) as (_, url, _):
            cfg = request(url, "/api/config")
            fav_a = cfg["folder_favs"][0]
            assert fav_a["kind"] == "qq_single", fav_a
            assert fav_a.get("library_id"), f"Migrated legacy fav must have deterministic library_id: {fav_a}"
            assert fav_a.get("account_ids") == [acct_a], fav_a

            # 2) Opening single account with 3 sub-roots (Pic + File + dataline) stays kind == "qq_single"
            r_single = request(url, "/api/scan", {
                "folder": str(pic_a), "kind": "qq_single",
                "library_id": fav_a["library_id"],
                "recursive": True, "ai_only": False, "wait": True,
            })
            assert r_single.get("ok") and r_single.get("library_kind") == "qq_single", r_single
            assert r_single.get("library_id") == fav_a["library_id"], r_single
            st_single = request(url, "/api/scan_status")
            assert st_single.get("library_kind") == "qq_single" and len(st_single.get("roots", [])) == 3, st_single
            assert request(url, "/api/config")["last_library_kind"] == "qq_single"

            # 3) Open dynamic qq_all with A + B (saves qq_all fav with library_id)
            r_all = request(url, "/api/scan", {
                "folder": "全部 QQ 账号", "kind": "qq_all",
                "recursive": True, "ai_only": False, "wait": True,
            })
            assert r_all.get("ok") and r_all.get("library_kind") == "qq_all" and r_all.get("library_id"), r_all
            wait_for(lambda: (st := request(url, "/api/scan_status")) and not st["scanning"])
            all_lib_id = r_all["library_id"]
            assert len(request(url, "/api/query", {"source": "all"})["items"]) == 4
            # Switch active library back to single A so restart below stays on A and UI/API open of qq_all runs fresh
            assert request(url, "/api/scan", {
                "folder": str(pic_a), "kind": "qq_single",
                "library_id": fav_a["library_id"],
                "recursive": True, "ai_only": False, "wait": True,
            }).get("ok")
            wait_for(lambda: (st := request(url, "/api/scan_status")) and not st["scanning"])

        # 4) Offline restart with NEW Account C added on disk -> dynamic qq_all serves cached snapshot immediately & reconciles C!
        (pic_c / "2026-07/Ori").mkdir(parents=True)
        img_c1 = pic_c / "2026-07/Ori/33333333333333333333333333333333.png"
        png(img_c1, {"Software": "NovelAI", "Description": "charlie pic"})
        with backend(binary, home, data, env={"KOKOMI_TEST_RECONCILE_PAUSE_BEFORE_PARSE_MS": "1200"}) as (_, url, _):
            wait_for(lambda: (st := request(url, "/api/scan_status")) and not st["scanning"] and not st.get("reconciling"), seconds=15)
            # Re-open qq_all dynamically without passing roots
            r_all2 = request(url, "/api/scan", {
                "folder": "全部 QQ 账号", "kind": "qq_all", "library_id": all_lib_id,
                "recursive": True, "ai_only": False,
            })
            assert r_all2.get("ok") and r_all2.get("library_id") == all_lib_id, r_all2
            assert {str(pic_a), str(file_a), str(dl_a), str(pic_b), str(pic_c)} <= set(r_all2.get("roots", [])), r_all2
            # Cached snapshot MUST become immediately queryable (scanning=False) while C is still paused in background reconcile
            st_snap = wait_for(
                lambda: (st := request(url, "/api/scan_status"))
                and st.get("folder") == "全部 QQ 账号"
                and st.get("scanning") is False
                and st.get("reconciling") is True
                and st,
                seconds=5,
            )
            assert st_snap["reconciling"] is True, st_snap
            snap_items = {it["path"] for it in request(url, "/api/query", {"source": "all"})["items"]}
            assert snap_items == {str(img_a1), str(img_a_file), str(img_a_dl), str(img_b1)}, (
                f"Expected immediate 4 cached items before Account C reconciles, got {snap_items}"
            )
            wait_for(lambda: {str(img_a1), str(img_a_file), str(img_a_dl), str(img_b1), str(img_c1)} == {
                it["path"] for it in request(url, "/api/query", {"source": "all"})["items"]
            }, seconds=15)

        # 5) Temporary offline / permission-denied Account B preserves cached Bravo entries in qq_all
        with unreadable_qq_directory(home, pic_b):
            with backend(binary, home, data) as (_, url, _):
                wait_for(lambda: (st := request(url, "/api/scan_status")) and st.get("folder") and not st["scanning"] and not st.get("reconciling"), seconds=15)
                items_off = {it["path"] for it in request(url, "/api/query", {"source": "all"})["items"]}
                assert str(img_b1) in items_off, f"Offline/chmod-000 Account B must not be pruned from qq_all: {items_off}"
                assert {str(img_a1), str(img_c1)} <= items_off, items_off

        # 6) Custom qq_multi subset [acct_a, acct_c] excludes acct_b completely
        with backend(binary, home, data) as (_, url, _):
            add_multi = request(url, "/api/folder_favs/add", {
                "kind": "qq_multi", "name": "AC 双号合集", "account_ids": [acct_a, acct_c],
            })
            assert add_multi.get("ok") and add_multi.get("added"), add_multi
            multi_fav = add_multi["added"]
            assert multi_fav["kind"] == "qq_multi" and multi_fav["library_id"], multi_fav
            assert set(multi_fav.get("account_ids", [])) == {acct_a, acct_c}, multi_fav
            assert request(url, "/api/scan", {
                "folder": multi_fav["path"], "kind": "qq_multi",
                "library_id": multi_fav["library_id"], "account_ids": [acct_a, acct_c],
                "recursive": True, "ai_only": False, "wait": True,
            }).get("ok")
            wait_for(lambda: (st := request(url, "/api/scan_status")) and not st["scanning"])
            multi_paths = {it["path"] for it in request(url, "/api/query", {"source": "all"})["items"]}
            assert multi_paths == {str(img_a1), str(img_a_file), str(img_a_dl), str(img_c1)}, multi_paths
            assert str(img_b1) not in multi_paths, multi_paths
            multi_facets = {x["id"] for x in request(url, "/api/facets")["accounts"]["items"]}
            assert multi_facets == {acct_a, acct_c}, multi_facets
        print("PASS Slice 3 explicit library_id, qq->qq_single migration, 3-root qq_single, dynamic qq_all, partial snapshot, offline preservation, and qq_multi subset")


def test_qq_library_kind_flag_for_non_ntqq_paths(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-qq-kind-") as tmp:
        home = Path(tmp).resolve()
        sync_a = home / "synced_qq_one"
        sync_b = home / "synced_qq_two"
        sync_a.mkdir()
        sync_b.mkdir()
        png(sync_a / "plain_one.png", {"Software": "NovelAI", "Description": "sync one"})
        png(sync_b / "plain_two.png", {"Software": "NovelAI", "Description": "sync two"})

        data = home / "state"
        data.mkdir()
        (data / "tiefsee_filter_config.json").write_text(json.dumps({
            "auto_check_update": False, "auto_sync_qce": False, "ai_only": False, "sim_index": False,
        }), encoding="utf-8")

        with backend(binary, home, data) as (_, url, _):
            r_single = request(url, "/api/scan", {
                "folder": str(sync_a), "kind": "qq_single", "recursive": True, "ai_only": False, "wait": True,
            })
            assert r_single.get("ok"), r_single
            wait_for(lambda: (st := request(url, "/api/scan_status")) and not st["scanning"])
            st_single = request(url, "/api/scan_status")
            assert st_single["qq_library"] is True, st_single

            add_multi = request(url, "/api/folder_favs/add", {
                "kind": "qq_multi", "name": "自选同步QQ", "roots": [str(sync_a), str(sync_b)],
            })
            assert add_multi.get("ok"), add_multi
            m_fav = add_multi["added"]
            r_multi = request(url, "/api/scan", {
                "folder": m_fav["path"], "kind": "qq_multi", "library_id": m_fav["library_id"],
                "roots": [str(sync_a), str(sync_b)], "recursive": True, "ai_only": False, "wait": True,
            })
            assert r_multi.get("ok"), r_multi
            wait_for(lambda: (st := request(url, "/api/scan_status")) and not st["scanning"])
            st_multi = request(url, "/api/scan_status")
            assert st_multi["qq_library"] is True, st_multi
        print("PASS qq_single and qq_multi report qq_library=True even for non-nt_data synced paths")


def test_watcher_zero_disk_storm_and_io_guard(binary):
    import hashlib
    import sqlite3
    with tempfile.TemporaryDirectory(prefix="kokomi-qq-t5-s2-") as temp:
        home = Path(temp).resolve()
        pic = qq_pic(home)
        ori = pic / "2026-10/Ori"
        ori.mkdir(parents=True)

        md5_init = hashlib.md5(b"t5-init").hexdigest()
        md5_1 = hashlib.md5(b"t5-map-data").hexdigest()
        md5_2 = hashlib.md5(b"t5-map-root").hexdigest()
        md5_3 = hashlib.md5(b"t5-map-custom").hexdigest()
        md5_num = hashlib.md5(b"t5-map-number").hexdigest()
        md5_src1 = hashlib.md5(b"t5-src-1").hexdigest()
        md5_src2 = hashlib.md5(b"t5-src-2").hexdigest()
        md5_plain = hashlib.md5(b"t5-plain").hexdigest()
        md5_rec1 = hashlib.md5(b"t5-recover-1").hexdigest()
        md5_rec2 = hashlib.md5(b"t5-recover-2").hexdigest()

        png(ori / f"{md5_init}.png", {"Software": "NovelAI", "Description": "init card"})

        data = home / "state"
        data.mkdir()
        custom_map = home / "custom_qq_map.json"

        # >3 MB DataDir/qq_map.json with string + integer Number values
        filler_entries = {hashlib.md5(f"fill-map-{i}".encode()).hexdigest(): "900000001" for i in range(75000)}
        filler_entries[md5_1] = "911111111"
        filler_entries[md5_2] = "911111111"
        filler_entries[md5_3] = "911111111"
        data_map_path = data / "qq_map.json"
        # Include raw JSON integer value for md5_num (JsonTokenType.Number)
        raw_json = json.dumps(filler_entries)
        assert len(raw_json.encode("utf-8")) > 3 * 1024 * 1024
        raw_json = raw_json[:-1] + f', "{md5_num}": 912345001}}'
        data_map_path.write_text(raw_json, encoding="utf-8")

        # Library-root qq_map.json overrides DataDir
        (pic / "qq_map.json").write_text(json.dumps({
            md5_2: "922222222",
            md5_3: "922222222",
        }), encoding="utf-8")

        # Custom config.qq_map_path overrides both
        custom_map.write_text(json.dumps({
            md5_3: "933333333",
        }), encoding="utf-8")

        # >3 MB image_sources.tsv (md5_src2 appended later before chmod 000 to force unindexed read failure)
        tsv_lines = ["#md5\tqq\tgroup\ttime\tkind\tactor\tmsg_id"]
        for i in range(55000):
            fm = hashlib.md5(f"fill-src-{i}".encode()).hexdigest()
            tsv_lines.append(f"{fm}\t900000001\t{GROUPS[0]}\t1770000000\td\t0\tm-{i}")
        tsv_lines.append(f"{md5_src1}\t{FIRST}\t{GROUPS[0]}\t1770000100\td\t0\tsrc-1")
        src_tsv_path = data / "image_sources.tsv"
        src_tsv_path.write_text("\n".join(tsv_lines) + "\n", encoding="utf-8")
        assert src_tsv_path.stat().st_size > 3 * 1024 * 1024

        # Large image_hashes.tsv and image_anim.tsv to confirm watcher doesn't reload them
        (data / "image_hashes.tsv").write_text(
            "\n".join(f"m:{hashlib.md5(f'h-{i}'.encode()).hexdigest()}\t0000000000000001\t0000000000000002" for i in range(5000)) + "\n",
            encoding="utf-8",
        )
        (data / "image_anim.tsv").write_text(
            "\n".join(f"/tmp/fake/{i}.png|1|1\t-" for i in range(5000)) + "\n",
            encoding="utf-8",
        )

        (data / "tiefsee_filter_config.json").write_text(json.dumps({
            "auto_check_update": False, "auto_sync_qce": False, "ai_only": False,
            "qq_map_path": str(custom_map), "sim_index": True,
        }), encoding="utf-8")

        log_path = data / "运行日志.log"
        with backend(binary, home, data) as (_, url, _):
            assert len(scan(url, pic, ai_only=False)) == 1
            wait_for(lambda: (st := request(url, "/api/scan_status")) and st.get("sim_total", 0) >= 1 and st.get("sim_done", 0) >= 1 and not st.get("sim_running"), seconds=25)

            # Warm first lookup so SQLite qq_map_entry / source_sighting index is guaranteed populated
            png(ori / f"{md5_1}.png", {"Software": "NovelAI", "Description": "warm map"})
            wait_for(lambda: f"{md5_1}.png" in query(url), seconds=15)
            assert query(url)[f"{md5_1}.png"]["sender_qq"] == "911111111"

            # Now feed consecutive AI and non-AI images and assert zero full-file reloads / zero blocking GC
            offset = len(log_path.read_text(encoding="utf-8-sig"))
            for md5, is_ai in [(md5_2, True), (md5_3, True), (md5_num, True), (md5_plain, False), (md5_src1, True)]:
                p = ori / f"{md5}.png"
                png(p, {"Software": "NovelAI", "Description": f"live-{md5}"} if is_ai else {})
                wait_for(lambda fn=p.name: fn in query(url), seconds=15)

            recs = query(url)
            assert recs[f"{md5_2}.png"]["sender_qq"] == "922222222", recs[f"{md5_2}.png"]
            assert recs[f"{md5_3}.png"]["sender_qq"] == "933333333", recs[f"{md5_3}.png"]
            assert recs[f"{md5_num}.png"]["sender_qq"] == "912345001", recs[f"{md5_num}.png"]
            assert recs[f"{md5_src1}.png"]["sender_qq"] == FIRST, recs[f"{md5_src1}.png"]
            assert request(url, f"/api/image_sources?id={recs[f'{md5_src1}.png']['id']}")["found"] is True

            # Wait briefly to make sure no delayed 8s SimIndex full reload or Compaction GC triggers
            time.sleep(2.5)
            batch_log = log_path.read_text(encoding="utf-8-sig")[offset:]
            assert "QQ 映射表已载入" not in batch_log, batch_log
            assert "图片来源档案已按需载入" not in batch_log, batch_log
            assert "相似图索引：开始" not in batch_log, batch_log
            assert "相似图索引：当前图库算完了" not in batch_log, batch_log
            assert "扫描后回收内存" not in batch_log, batch_log

            # Verify SQLite qq_map_entry index table exists
            sqlite_path = data / "tiefsee_filter_cache.sqlite"
            with sqlite3.connect(f"file:{sqlite_path}?mode=ro", uri=True) as conn:
                tables = {r[0] for r in conn.execute("SELECT name FROM sqlite_master WHERE type='table'")}
                assert "qq_map_entry" in tables and "qq_map_file" in tables, tables

            # IO-Error guard A: image_sources.tsv updated & chmod 000 -> miss -> chmod 644 -> instant recovery without poisoned negative cache!
            with src_tsv_path.open("a", encoding="utf-8") as f:
                f.write(f"{md5_src2}\t{SECOND}\t{GROUPS[0]}\t1770000200\td\t0\tsrc-2\n")
            src_mode = stat.S_IMODE(src_tsv_path.stat().st_mode)
            src_tsv_path.chmod(0)
            try:
                p_src2 = ori / f"{md5_src2}.png"
                png(p_src2, {"Software": "NovelAI", "Description": "src io guard"})
                wait_for(lambda: p_src2.name in query(url), seconds=15)
                src2_rec = query(url)[p_src2.name]
                assert src2_rec["sender_qq"] == "", src2_rec
                miss_res = request(url, f"/api/image_sources?id={src2_rec['id']}")
                assert miss_res["found"] is False, miss_res
            finally:
                src_tsv_path.chmod(src_mode)
            # Without touching image_sources.tsv or restarting, /api/image_sources must immediately succeed!
            recov_src = request(url, f"/api/image_sources?id={src2_rec['id']}")
            assert recov_src["found"] is True and recov_src["primary"]["qq"] == SECOND, recov_src

            # IO-Error guard B: custom qq_map.json updated & chmod 000 -> miss -> chmod 644 -> instant recovery!
            custom_map.write_text(json.dumps({
                md5_3: "933333333",
                md5_rec1: "944444444",
                md5_rec2: "955555555",
            }), encoding="utf-8")
            map_mode = stat.S_IMODE(custom_map.stat().st_mode)
            custom_map.chmod(0)
            try:
                p_rec1 = ori / f"{md5_rec1}.png"
                png(p_rec1, {"Software": "NovelAI", "Description": "qqmap io guard 1"})
                wait_for(lambda: p_rec1.name in query(url), seconds=15)
                assert query(url)[p_rec1.name]["sender_qq"] == "", query(url)[p_rec1.name]
            finally:
                custom_map.chmod(map_mode)
            p_rec2 = ori / f"{md5_rec2}.png"
            png(p_rec2, {"Software": "NovelAI", "Description": "qqmap io guard 2"})
            wait_for(lambda: p_rec2.name in query(url), seconds=15)
            assert query(url)[p_rec2.name]["sender_qq"] == "955555555", query(url)[p_rec2.name]
            assert scan(url, pic, ai_only=False)[p_rec1.name]["sender_qq"] == "944444444"

            full_log = log_path.read_text(encoding="utf-8-sig")
            assert "[ERROR]" not in full_log, full_log
        print("PASS Slice 2 zero disk storm (>3MB indexed qq_map/sources, Number value, priority, incremental anim/sim, chmod 000 recovery)")


def test_fsevents_dir_delete_vs_temp_noise(binary):
    import hashlib
    import shutil
    with tempfile.TemporaryDirectory(prefix="kokomi-qq-t5-s3-") as temp:
        home = Path(temp).resolve()
        nt_data = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ/nt_qq_t5s3/nt_data"
        pic = nt_data / "Pic"
        dline = nt_data / "dataline"
        (pic / "2026-06/Ori").mkdir(parents=True)
        (pic / "2026-07/Ori").mkdir(parents=True)
        (pic / "2026-07/Thumb").mkdir(parents=True)
        (dline / ".thumb").mkdir(parents=True)

        m_jun1 = hashlib.md5(b"s3-jun-1").hexdigest()
        m_jun2 = hashlib.md5(b"s3-jun-2").hexdigest()
        m_jul1 = hashlib.md5(b"s3-jul-1").hexdigest()
        m_jul2 = hashlib.md5(b"s3-jul-2").hexdigest()
        m_dl = hashlib.md5(b"s3-dl-thumb").hexdigest()

        png(pic / "2026-06/Ori" / f"{m_jun1}.png", {"Software": "NovelAI", "Description": "jun 1"})
        png(pic / "2026-06/Ori" / f"{m_jun2}.png", {"Software": "NovelAI", "Description": "jun 2"})
        png(pic / "2026-07/Ori" / f"{m_jul1}.png", {"Software": "NovelAI", "Description": "jul 1"})
        png(pic / "2026-07/Thumb" / f"{m_jul2}_720.png", {"Software": "NovelAI", "Description": "jul 2"})
        png(dline / ".thumb" / f"{m_dl}.png", {"Software": "NovelAI", "Description": "dl thumb"})

        data = home / "state"
        data.mkdir()
        (data / "tiefsee_filter_config.json").write_text(json.dumps({
            "auto_check_update": False, "auto_sync_qce": False, "ai_only": False, "sim_index": False,
        }), encoding="utf-8")

        log_path = data / "运行日志.log"
        with backend(binary, home, data) as (_, url, _):
            r_scan = request(url, "/api/scan", {
                "folder": str(pic), "kind": "qq_single", "recursive": True, "ai_only": False, "wait": True,
            })
            assert r_scan.get("ok"), r_scan
            wait_for(lambda: (st := request(url, "/api/scan_status")) and not st["scanning"], seconds=15)
            recs = query(url)
            assert len(recs) == 5, recs

            # 1) Temp/system single-file noise deletions -> 0 directory scans and 0 overflow warnings!
            off_noise = len(log_path.read_text(encoding="utf-8-sig"))
            for np in (
                pic / "2026-06/Ori/.DS_Store",
                pic / "2026-06/Ori/download.tmp",
                pic / "2026-06/Ori/file.crdownload",
                pic / "2026-06/Ori/file.part",
                pic / "2026-06/Ori/.edit.swp",
                pic / "2026-06/Ori/._appledouble.png",
            ):
                np.write_bytes(b"noise")
            time.sleep(0.3)
            for np in (
                pic / "2026-06/Ori/.DS_Store",
                pic / "2026-06/Ori/download.tmp",
                pic / "2026-06/Ori/file.crdownload",
                pic / "2026-06/Ori/file.part",
                pic / "2026-06/Ori/.edit.swp",
                pic / "2026-06/Ori/._appledouble.png",
            ):
                np.unlink()
            time.sleep(5)
            noise_log = log_path.read_text(encoding="utf-8-sig")[off_noise:]
            assert "溢出" not in noise_log, noise_log
            assert "新图监控核对目录完成" not in noise_log, noise_log
            assert "局部对账完成" not in noise_log, noise_log
            assert "[ERROR]" not in noise_log, noise_log

            # 2) Delete populated 2026-06/Ori -> targeted local subtree reconcile ONLY (sibling 2026-07 NOT scanned!)
            off_del = len(log_path.read_text(encoding="utf-8-sig"))
            shutil.rmtree(pic / "2026-06/Ori")
            wait_for(lambda: {f"{m_jul1}.png", f"{m_jul2}_720.png", f"{m_dl}.png"} == set(query(url)), seconds=15)
            del_log = log_path.read_text(encoding="utf-8-sig")[off_del:]
            assert "新图监控核对目录完成" not in del_log, del_log
            assert "溢出" not in del_log, del_log
            assert "局部对账完成" in del_log and "2026-06/Ori" in del_log, del_log

            # 3) Rename populated 2026-07 -> 2026-08 -> targeted subtree reconcile without full-root scan!
            off_ren = len(log_path.read_text(encoding="utf-8-sig"))
            (pic / "2026-07").rename(pic / "2026-08")
            wait_for(lambda: (
                (it := query(url).get(f"{m_jul1}.png")) and "2026-08" in it["path"]
                and (it2 := query(url).get(f"{m_jul2}_720.png")) and "2026-08" in it2["path"]
            ), seconds=15)
            ren_log = log_path.read_text(encoding="utf-8-sig")[off_ren:]
            assert "新图监控核对目录完成" not in ren_log, ren_log
            assert "溢出" not in ren_log, ren_log
            assert "局部对账完成" in ren_log, ren_log

            # 4) Delete dataline/.thumb -> targeted subtree cleanup, 2026-08 siblings preserved!
            off_dl = len(log_path.read_text(encoding="utf-8-sig"))
            shutil.rmtree(dline / ".thumb")
            wait_for(lambda: {f"{m_jul1}.png", f"{m_jul2}_720.png"} == set(query(url)), seconds=15)
            dl_log = log_path.read_text(encoding="utf-8-sig")[off_dl:]
            assert "新图监控核对目录完成" not in dl_log, dl_log
            assert "局部对账完成" in dl_log and ".thumb" in dl_log, dl_log
            assert "[ERROR]" not in log_path.read_text(encoding="utf-8-sig")
        print("PASS Slice 3 FSEvents temp noise filter (0 scans/overflows) and targeted subtree reconcile on Ori/YYYY-MM/.thumb delete/rename")


if __name__ == "__main__":
    binary = Path(sys.argv[1]).resolve()
    if sys.argv[2:] == ["--t4-slice1"]:
        test_file_dataline_identifiers_and_uuid_guard(binary)
    elif sys.argv[2:] == ["--t4-slice2"]:
        test_whitelist_pic_file_dataline_and_watcher(binary)
    elif sys.argv[2:] == ["--t4-slice3"]:
        test_library_identity_dynamic_all_and_offline_roots(binary)
    elif sys.argv[2:] == ["--t5-slice2"]:
        test_watcher_zero_disk_storm_and_io_guard(binary)
    elif sys.argv[2:] == ["--t5-slice3"]:
        test_fsevents_dir_delete_vs_temp_noise(binary)
    elif sys.argv[2:] == ["--fix-qq-kind"]:
        test_qq_library_kind_flag_for_non_ntqq_paths(binary)
    else:
        test_discovery(binary)
        if sys.argv[2:] != ["--discovery-only"]:
            test(binary)
            test_timeline_and_watcher_guard(binary)
            test_multi_account_unified_library(binary)
            test_dedupe_off_distinct_ids_and_cross_account_move(binary)
            test_nested_chmod_000_no_purge(binary)
            test_file_dataline_identifiers_and_uuid_guard(binary)
            test_whitelist_pic_file_dataline_and_watcher(binary)
            test_library_identity_dynamic_all_and_offline_roots(binary)
            test_watcher_zero_disk_storm_and_io_guard(binary)
            test_fsevents_dir_delete_vs_temp_noise(binary)
            test_qq_library_kind_flag_for_non_ntqq_paths(binary)
