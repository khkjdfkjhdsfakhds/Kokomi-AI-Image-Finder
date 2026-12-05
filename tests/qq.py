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
            assert request(url, "/api/config")["folder_favs"][0]["kind"] == "qq"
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
            assert set(ai_records) == {name}, ai_records
            ai_status = request(url, "/api/scan_status")
            assert ai_status["ai_only"] is True and ai_status["stats"]["none"] == 0 and ai_status["stats"]["all"] == 1, ai_status
            assert set(query(url, group=GROUPS[0], qq=FIRST)) == {name}
            assert image_sources(url, ai_records[name])["found"]

            plain_drop = ori / "d4444444444444444444444444444444.png"
            ai_drop = ori / (new_ai + ".png")
            png(plain_drop, {})
            png(ai_drop, {"Software": "NovelAI", "Description": "starlight"})
            wait_for(lambda: ai_drop.name in query(url))
            assert plain_drop.name not in query(url), query(url)
            ai_dropped_rec = query(url)[ai_drop.name]
            assert ai_dropped_rec["sender_qq"] == FIRST, ai_dropped_rec
            assert image_sources(url, ai_dropped_rec)["primary"]["qq"] == FIRST

            restored_records = scan(url, pic / "2026-11", ai_only=False)
            if plain_drop.name not in restored_records:
                wait_for(lambda: plain_drop.name in query(url))
                restored_records = query(url)
            assert plain_drop.name in restored_records and (OTHER + ".png") in restored_records, restored_records
            assert request(url, "/api/config")["ai_only"] is False

            bom_dir = home / "bom_qq_map_test"
            bom_dir.mkdir()
            bom_md5 = "e5555555555555555555555555555555"
            png(bom_dir / (bom_md5 + ".png"), {"Software": "NovelAI", "Description": "moon"})
            png(bom_dir / "bom_plain.png", {})
            (bom_dir / "qq_map.json").write_text(json.dumps({bom_md5: FIRST}), encoding="utf-8-sig")
            bom_recs = scan(url, bom_dir, ai_only=True)
            assert set(bom_recs) == {bom_md5 + ".png"}, bom_recs
            assert bom_recs[bom_md5 + ".png"]["sender_qq"] == FIRST, bom_recs
            assert scan(url, pic / "2026-11", ai_only=False)
            print("PASS ai_only library loading, watcher filtering, BOM qq_map streaming, and on-demand source archive matching")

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
            (pic / "2024-08/Ori" / f"{md5_corrupt}.png", datetime(2026, 9, 12, 8, 0, 0).timestamp()),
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

            assert recs[f"{md5_aug}.png"]["date"].startswith("2024-08-12"), recs[f"{md5_aug}.png"]
            assert recs[f"{md5_corrupt}.png"]["date"].startswith("2024-08-12"), recs[f"{md5_corrupt}.png"]
            assert recs[f"{md5_feb}.png"]["date"].startswith("2025-02-28"), recs[f"{md5_feb}.png"]
            assert recs[f"{md5_jun}.png"]["date"].startswith("2026-06-12"), recs[f"{md5_jun}.png"]
            assert recs[f"{md5_chat}.png"]["date"].startswith("2026-06-03"), recs[f"{md5_chat}.png"]
            assert recs[f"{md5_sep}.png"]["date"].startswith("2026-09-12"), recs[f"{md5_sep}.png"]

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
            jump = request(url, "/api/query", {"sort": "new", "jump_date": "2024-08-12"})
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
            assert snap_recs[f"{md5_corrupt}.png"]["date"].startswith("2024-08-12"), snap_recs[f"{md5_corrupt}.png"]
            assert snap_recs[f"{md5_feb}.png"]["date"].startswith("2025-02-28"), snap_recs[f"{md5_feb}.png"]
            assert snap_recs[f"{md5_jun}.png"]["date"].startswith("2026-06-12"), snap_recs[f"{md5_jun}.png"]
            assert snap_recs[f"{md5_chat}.png"]["date"].startswith("2026-06-03"), snap_recs[f"{md5_chat}.png"]
            assert snap_recs[f"{md5_sep}.png"]["date"].startswith("2026-09-12"), snap_recs[f"{md5_sep}.png"]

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
            assert query(url)[live_added.name]["date"].startswith("2026-06-12")
            assert request(url, "/api/scan_status")["unmatched_ai_count"] == 3
            assert request(url, "/api/qce/status")["unmatched_ai_count"] == 3
            live_added.unlink()
            wait_for(lambda: live_added.name not in query(url))
            assert request(url, "/api/scan_status")["unmatched_ai_count"] == 2
            print("PASS SQLite snapshot + display_time + unmatched_ai_count + ImageWatcher cross-feature seam")


if __name__ == "__main__":
    binary = Path(sys.argv[1]).resolve()
    test_discovery(binary)
    if sys.argv[2:] != ["--discovery-only"]:
        test(binary)
        test_timeline_and_watcher_guard(binary)
