"""Tests for T2 (#25): Crash-recoverable, volume-verified, TOCTOU-free 24-hour Temporary Trash."""
import hashlib
import json
import os
from pathlib import Path
import shutil
import signal
import sqlite3
import stat
import subprocess
import sys
import tempfile
import time
from urllib.error import HTTPError

from PIL import Image
from PIL.PngImagePlugin import PngInfo

from host import backend, ready, request, start, wait_for
from volumes import volume


def _save_png(path, chunks=None, color=(120, 160, 210), size=(64, 64)):
    path.parent.mkdir(parents=True, exist_ok=True)
    info = PngInfo()
    for k, v in (chunks or {}).items():
        info.add_itxt(k, v)
    Image.new("RGB", size, color).save(path, format="PNG", pnginfo=info if chunks else None)


def _wait_idle(url, timeout=20):
    return wait_for(
        lambda: (st := request(url, "/api/scan_status"))
        and st.get("folder")
        and not st.get("scanning")
        and not st.get("reconciling")
        and st,
        seconds=timeout,
    )


def _scan(url, folder, **extra):
    payload = {"folder": str(folder), "wait": True, **extra}
    res = request(url, "/api/scan", payload, timeout=15)
    assert res.get("ok"), res
    _wait_idle(url)
    return res


def _query_map(url, source="all", **extra):
    res = request(url, "/api/query", {"source": source, "page": 1, "page_size": 200, **extra}, timeout=10)
    return {item["name"]: item for item in res["items"]}, res


def _assert_zero_log_errors(data_dir):
    log_path = data_dir / "运行日志.log"
    if not log_path.exists():
        return
    lines = log_path.read_text(encoding="utf-8", errors="replace").splitlines()
    errors = [ln for ln in lines if "[ERROR]" in ln]
    assert not errors, f"Expected 0 [ERROR] lines in log, found: {errors[:10]}"


def test_plain_ori_not_grouped_and_rep_re_election(binary):
    """Plain local folder named Ori/Thumb is NEVER grouped as QQ Ori/Thumb; deleting Ori promotes Thumb."""
    with tempfile.TemporaryDirectory(prefix="kokomi-t2-plain-ori-", dir="/tmp") as tmp:
        home = Path(tmp).resolve()
        data = home / "state"
        lib = home / "PlainArtLib"
        md5 = hashlib.md5(b"plain-local-ori-thumb-sample").hexdigest()
        ori = lib / "Ori" / f"{md5}.png"
        thumb = lib / "Thumb" / f"{md5}_720.png"
        other = lib / "standalone.png"
        _save_png(ori, {"Software": "NovelAI", "Description": "ori prompt alpha"}, color=(200, 80, 80), size=(128, 128))
        _save_png(thumb, {"Software": "NovelAI", "Description": "thumb prompt beta"}, color=(80, 80, 200), size=(64, 64))
        _save_png(other, {"Software": "NovelAI", "Description": "other prompt gamma"}, color=(80, 200, 80), size=(64, 64))

        with backend(binary, home, data) as (_, url, _):
            _scan(url, lib, dedupe=True)
            st = request(url, "/api/scan_status")
            run_id = st["run_id"]
            assert st["trash_count"] == 0, st
            assert st.get("trash_blocked") is False, st

            items, _ = _query_map(url)
            assert ori.name in items and thumb.name not in items, items.keys()
            ori_rec = items[ori.name]

            # Soft-delete Ori in plain local folder -> MUST NOT capture Thumb!
            del_res = request(url, "/api/delete_images", {"ids": [ori_rec["id"]], "run_id": run_id})
            assert del_res.get("ok"), del_res
            assert del_res["ok_count"] == 1 and del_res["files"] == 1, del_res
            assert ori.exists() and thumb.exists()

            # Verify SQLite trash_item / trash_file captured ONLY Ori with is_group = 0 and valid fsid/dev/ino
            conn = sqlite3.connect(str(data / "tiefsee_filter_cache.sqlite"))
            try:
                ti_rows = conn.execute("SELECT trash_id, display_path, is_group, status FROM trash_item;").fetchall()
                tf_rows = conn.execute(
                    "SELECT path, mount_root, fsid_lo, fsid_hi, st_dev, st_ino, mtime, size, state, is_offline FROM trash_file;"
                ).fetchall()
            finally:
                conn.close()
            assert len(ti_rows) == 1 and ti_rows[0][2] == 0 and ti_rows[0][3] == "active", ti_rows
            assert len(tf_rows) == 1 and tf_rows[0][0] == str(ori) and tf_rows[0][8] == "active", tf_rows
            assert tf_rows[0][1] != "" and tf_rows[0][5] != 0 and tf_rows[0][7] == ori.stat().st_size, tf_rows

            # Thumb MUST remain visible and be re-elected as rep_file_id for the logical image!
            after_del, _ = _query_map(url)
            assert ori.name not in after_del, after_del.keys()
            assert thumb.name in after_del, f"Thumb in plain folder must be promoted & visible: {after_del.keys()}"
            assert other.name in after_del

            # source="trash" shows Ori with upstream + macOS trash metadata
            trash_items, trash_res = _query_map(url, source="trash")
            assert trash_res["total"] == 1 and ori.name in trash_items, trash_res
            t_item = trash_items[ori.name]
            assert "trash" in t_item and t_item["trash"]["status"] == "active", t_item
            assert t_item["trash"]["left_min"] > 0 and t_item["trash"]["at"] and t_item["trash"]["until"], t_item["trash"]

            # /api/scan_status reflects trash_count == 1
            st2 = request(url, "/api/scan_status")
            assert st2["trash_count"] == 1, st2

            # Restore Ori -> Ori becomes representative again and trash_count returns to 0
            rest = request(url, "/api/trash/restore", {"ids": [t_item["id"]], "run_id": run_id})
            assert rest.get("ok") and rest["restored"] == 1 and rest["gone"] == 0, rest
            after_rest, _ = _query_map(url)
            assert ori.name in after_rest and thumb.name not in after_rest, after_rest.keys()
            assert request(url, "/api/scan_status")["trash_count"] == 0

            # Soft-delete Ori again and permanently purge it -> Ori unlinked, Thumb survives & remains indexed!
            ori_id2 = after_rest[ori.name]["id"]
            del2 = request(url, "/api/delete_images", {"ids": [ori_id2], "run_id": run_id})
            assert del2.get("ok") and del2["files"] == 1, del2
            t_items2, _ = _query_map(url, source="trash")
            purge_res = request(url, "/api/trash/purge", {"ids": [t_items2[ori.name]["id"]], "run_id": run_id})
            assert purge_res.get("ok") and purge_res["ok_count"] == 1 and purge_res["files"] == 1, purge_res
            assert not ori.exists(), "Purged Ori file must be removed from disk"
            assert thumb.exists(), "Plain Thumb file must NEVER be deleted"

            after_purge, _ = _query_map(url)
            assert thumb.name in after_purge and ori.name not in after_purge, after_purge.keys()
            assert request(url, "/api/scan_status")["trash_count"] == 0
            _assert_zero_log_errors(data)
    print("PASS T2 Slice 1a: plain Ori folder not grouped, rep_file_id re-election, restore, and purge")


def test_case_sensitive_distinct_paths(binary):
    """Case-sensitive APFS volume: Alpha.png and alpha.png are tracked independently."""
    with tempfile.TemporaryDirectory(prefix="kokomi-t2-case-", dir="/tmp") as tmp:
        scratch = Path(tmp).resolve()
        home = scratch / "home"
        data = home / "state"
        home.mkdir()
        with volume(scratch, "Case-sensitive APFS", size="30m") as mount:
            lib = mount / "Pics"
            upper = lib / "Alpha.png"
            lower = lib / "alpha.png"
            _save_png(upper, {"Software": "NovelAI", "Description": "upper case"}, color=(210, 40, 40))
            _save_png(lower, {"Software": "NovelAI", "Description": "lower case"}, color=(40, 210, 40))

            with backend(binary, home, data) as (_, url, _):
                _scan(url, lib)
                run_id = request(url, "/api/scan_status")["run_id"]
                items, _ = _query_map(url)
                assert {"Alpha.png", "alpha.png"} == set(items.keys()), items.keys()

                del_res = request(url, "/api/delete_images", {"ids": [items["Alpha.png"]["id"]], "run_id": run_id})
                assert del_res.get("ok") and del_res["files"] == 1, del_res

                vis, _ = _query_map(url)
                assert set(vis.keys()) == {"alpha.png"}, vis.keys()

                trash_items, _ = _query_map(url, source="trash")
                assert set(trash_items.keys()) == {"Alpha.png"}, trash_items.keys()

                purge_res = request(url, "/api/trash/purge", {"ids": [trash_items["Alpha.png"]["id"]], "run_id": run_id})
                assert purge_res.get("ok") and purge_res["ok_count"] == 1 and purge_res["files"] == 1, purge_res
                assert not upper.exists() and lower.exists()
                assert set(_query_map(url)[0].keys()) == {"alpha.png"}
                _assert_zero_log_errors(data)
    print("PASS T2 Slice 1b: case-sensitive distinct paths Alpha.png vs alpha.png")


def test_qq_paired_copies_and_overlapping_libraries(binary):
    """QQ Pic/File/dataline paired copies + overlapping qq_all / qq_multi / single-QQ atomic hiding & rep re-election."""
    with tempfile.TemporaryDirectory(prefix="kokomi-t2-qq-", dir="/tmp") as tmp:
        home = Path(tmp).resolve()
        data = home / "state"
        qq_root = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ"
        acct_a = "nt_qq_t2_alpha"
        acct_b = "nt_qq_t2_bravo"

        md5_paired = hashlib.md5(b"t2-qq-paired-pic-file-dataline").hexdigest()
        md5_shared = hashlib.md5(b"t2-qq-shared-across-accounts").hexdigest()
        md5_both = hashlib.md5(b"t2-qq-delete-from-qq-all").hexdigest()

        # Paired copies for Account A across Pic/{Ori,Thumb}, File/{Ori,Thumb}, dataline
        a_pic_ori = qq_root / acct_a / "nt_data/Pic/2026-11/Ori" / f"{md5_paired}.png"
        a_pic_thumb = qq_root / acct_a / "nt_data/Pic/2026-11/Thumb" / f"{md5_paired}_720.png"
        a_file_ori = qq_root / acct_a / "nt_data/File/Ori" / f"{md5_paired}.png"
        a_file_thumb = qq_root / acct_a / "nt_data/File/Thumb" / f"{md5_paired}_720.png"
        a_dataline = qq_root / acct_a / "nt_data/dataline" / f"{md5_paired}.png"
        for p, sz in ((a_pic_ori, (128, 128)), (a_pic_thumb, (64, 64)), (a_file_ori, (120, 120)), (a_file_thumb, (48, 48)), (a_dataline, (96, 96))):
            _save_png(p, {"Software": "NovelAI", "Description": "paired qq image"}, size=sz)

        # Shared image across Account A (Ori, better rep) and Account B (Thumb, surviving fallback)
        a_shared = qq_root / acct_a / "nt_data/Pic/2026-11/Ori" / f"{md5_shared}.png"
        b_shared = qq_root / acct_b / "nt_data/Pic/2026-11/Thumb" / f"{md5_shared}_720.png"
        _save_png(a_shared, {"Software": "NovelAI", "Description": "shared ori from A"}, size=(128, 128))
        _save_png(b_shared, {"Software": "NovelAI", "Description": "shared thumb from B"}, size=(64, 64))

        # Image deleted from qq_all covering both accounts
        a_both = qq_root / acct_a / "nt_data/Pic/2026-11/Ori" / f"{md5_both}.png"
        b_both = qq_root / acct_b / "nt_data/Pic/2026-11/Thumb" / f"{md5_both}_720.png"
        _save_png(a_both, {"Software": "NovelAI", "Description": "both accounts A"}, size=(128, 128))
        _save_png(b_both, {"Software": "NovelAI", "Description": "both accounts B"}, size=(64, 64))

        pic_a = qq_root / acct_a / "nt_data/Pic"
        pic_b = qq_root / acct_b / "nt_data/Pic"
        roots_a = [
            str(qq_root / acct_a / "nt_data/Pic"),
            str(qq_root / acct_a / "nt_data/File"),
            str(qq_root / acct_a / "nt_data/dataline"),
        ]
        roots_b = [str(pic_b)]
        roots_all = roots_a + roots_b

        with backend(binary, home, data) as (_, url, _):
            # Project all three overlapping libraries: qq_all, qq_multi, and single-QQ A
            _scan(url, "qq_all", kind="qq_all", roots=roots_all, account_ids=[acct_a, acct_b], dedupe=True)
            _scan(url, "qq_multi_ab", kind="qq_multi", roots=roots_all, account_ids=[acct_a, acct_b], library_id="qq_multi:ab", dedupe=True)
            _scan(url, pic_a, kind="qq_single", roots=roots_a, account_ids=[acct_a], dedupe=True)

            run_id = request(url, "/api/scan_status")["run_id"]
            items_a, _ = _query_map(url)
            assert {a_pic_ori.name, a_shared.name, a_both.name} == set(items_a.keys()), items_a.keys()

            # 1) Soft-delete md5_paired from single-QQ A -> captures all 5 paired copies across Pic/File/dataline
            del_paired = request(url, "/api/delete_images", {"ids": [items_a[a_pic_ori.name]["id"]], "run_id": run_id})
            assert del_paired.get("ok") and del_paired["files"] == 5, del_paired

            # 2) Soft-delete md5_shared from single-QQ A -> hides in A, promotes Account B's copy in qq_all & qq_multi!
            del_shared = request(url, "/api/delete_images", {"ids": [items_a[a_shared.name]["id"]], "run_id": run_id})
            assert del_shared.get("ok") and del_shared["files"] == 1, del_shared

            # Verify single-QQ A now only sees md5_both
            vis_a, _ = _query_map(url)
            assert set(vis_a.keys()) == {a_both.name}, vis_a.keys()

            # Verify SQLite library_image rows for qq_all AND qq_multi ALREADY re-elected b_shared atomically!
            conn = sqlite3.connect(str(data / "tiefsee_filter_cache.sqlite"))
            try:
                shared_reps = conn.execute(
                    "SELECT library_key, rep_path, accounts_csv FROM library_image WHERE qq_media_key = ?;",
                    (md5_shared,),
                ).fetchall()
                paired_rows = conn.execute(
                    "SELECT library_key FROM library_image WHERE qq_media_key = ?;",
                    (md5_paired,),
                ).fetchall()
            finally:
                conn.close()
            assert not paired_rows, f"md5_paired must be hidden across ALL Libraries atomically: {paired_rows}"
            assert len(shared_reps) == 2, f"qq_all and qq_multi must both keep surviving B copy: {shared_reps}"
            for lib_key, rep_path, accts_csv in shared_reps:
                assert rep_path == str(b_shared), (lib_key, rep_path)
                assert acct_b in accts_csv and acct_a not in accts_csv, (lib_key, accts_csv)

            # Switch to qq_all and soft-delete md5_both -> captures BOTH Account A and Account B copies!
            _scan(url, "qq_all", kind="qq_all", roots=roots_all, account_ids=[acct_a, acct_b], dedupe=True)
            vis_all, _ = _query_map(url)
            assert set(vis_all.keys()) == {b_shared.name, a_both.name}, vis_all.keys()

            del_both = request(url, "/api/delete_images", {"ids": [vis_all[a_both.name]["id"]], "run_id": run_id})
            assert del_both.get("ok") and del_both["files"] == 2, del_both
            assert set(_query_map(url)[0].keys()) == {b_shared.name}

            # Verify single-QQ A also has md5_both hidden atomically
            _scan(url, pic_a, kind="qq_single", roots=roots_a, account_ids=[acct_a], dedupe=True)
            assert _query_map(url)[0] == {}

            # Purge md5_shared (Account A copy only) and md5_paired (all 5 copies)
            trash_map, _ = _query_map(url, source="trash")
            purge_ids = [trash_map[a_pic_ori.name]["id"], trash_map[a_shared.name]["id"]]
            pr = request(url, "/api/trash/purge", {"ids": purge_ids, "run_id": run_id})
            assert pr.get("ok") and pr["ok_count"] == 2 and pr["files"] == 6, pr
            for p in (a_pic_ori, a_pic_thumb, a_file_ori, a_file_thumb, a_dataline, a_shared):
                assert not p.exists(), f"Expected purged file to be gone: {p}"
            assert b_shared.exists(), "Account B surviving copy must NOT be deleted!"

            # Restore md5_both -> visible again across both single-QQ A and qq_all
            trash_left, _ = _query_map(url, source="trash")
            assert list(trash_left.keys()) == [a_both.name], trash_left.keys()
            rr = request(url, "/api/trash/restore", {"ids": [trash_left[a_both.name]["id"]], "run_id": run_id})
            assert rr.get("ok") and rr["restored"] == 1, rr
            assert set(_query_map(url)[0].keys()) == {a_both.name}
            _scan(url, "qq_all", kind="qq_all", roots=roots_all, account_ids=[acct_a, acct_b], dedupe=True)
            assert set(_query_map(url)[0].keys()) == {b_shared.name, a_both.name}
            _assert_zero_log_errors(data)
    print("PASS T2 Slice 1c: QQ Pic/File/dataline paired copies & overlapping qq_all/qq_multi/single-QQ hiding & rep re-election")


def _make_same_size_png(dst, prompt_text, target_size=None, color=(120, 160, 210), size=(64, 64)):
    """Write a valid PNG with exact target_size bytes (padded via trailing tEXt chunk if target_size given)."""
    _save_png(dst, {"Software": "NovelAI", "Description": prompt_text}, color=color, size=size)
    if target_size is None:
        return
    # Re-encode with exact-length Description text so raw PNG file size matches target_size exactly
    cur_len = dst.stat().st_size
    delta = target_size - cur_len
    if delta == 0:
        return
    # Adjust Description length (tEXt/iTXt uncompressed payload changes file size 1:1!)
    assert delta > 0 or len(prompt_text) + delta >= 4, (cur_len, target_size)
    adjusted = (prompt_text + ("x" * delta)) if delta > 0 else prompt_text[: len(prompt_text) + delta]
    _save_png(dst, {"Software": "NovelAI", "Description": adjusted}, color=color, size=size)
    # Fine tune in case zlib/CRC or chunk length shifted by +/- a few bytes
    for _ in range(8):
        cur_len = dst.stat().st_size
        if cur_len == target_size:
            return
        d = target_size - cur_len
        adjusted = (adjusted + ("z" * d)) if d > 0 else adjusted[: len(adjusted) + d]
        _save_png(dst, {"Software": "NovelAI", "Description": adjusted}, color=color, size=size)
    assert dst.stat().st_size == target_size, (dst.stat().st_size, target_size)


def test_metadata_only_update_stays_hidden_and_finalizes(binary):
    """Metadata-only update (row_rev/model/prompt change, same st_dev/st_ino/mtime/size) must NOT un-hide or break finalization."""
    with tempfile.TemporaryDirectory(prefix="kokomi-t2-meta-upd-", dir="/tmp") as tmp:
        home = Path(tmp).resolve()
        data = home / "state"
        lib = home / "MetaLib"
        p1 = lib / "trashed.png"
        p2 = lib / "keep.png"
        _save_png(p1, {"Software": "NovelAI", "Description": "original prompt"}, color=(100, 150, 200))
        _save_png(p2, {"Software": "NovelAI", "Description": "keeper prompt"}, color=(200, 150, 100))

        with backend(binary, home, data) as (_, url, _):
            _scan(url, lib)
            run_id = request(url, "/api/scan_status")["run_id"]
            items, _ = _query_map(url)
            del_res = request(url, "/api/delete_images", {"ids": [items[p1.name]["id"]], "run_id": run_id})
            assert del_res.get("ok"), del_res
            assert p1.name not in _query_map(url)[0]

            # Perform metadata-only update on file row (preserving file_id, st_dev, st_ino, mtime, size; bumping row_rev & model)
            conn = sqlite3.connect(str(data / "tiefsee_filter_cache.sqlite"))
            try:
                conn.execute(
                    "UPDATE file SET model = 'nai-v5-rechecked', model_ver = 6, row_rev = row_rev + 3 WHERE path = ?;",
                    (str(p1),),
                )
                conn.execute(
                    "UPDATE file_payload SET prompt = 'updated metadata prompt', prompt_lower = 'updated metadata prompt' "
                    "WHERE file_id = (SELECT file_id FROM file WHERE path = ?);",
                    (str(p1),),
                )
                conn.commit()
            finally:
                conn.close()

            # Force full re-scan / reprojection -> trashed file MUST STAY HIDDEN!
            _scan(url, lib)
            vis, _ = _query_map(url)
            assert p1.name not in vis and p2.name in vis, vis.keys()

            # Now purge -> MUST unlink file and CAS-delete file row cleanly (ignoring row_rev!)
            trash_items, _ = _query_map(url, source="trash")
            pr = request(url, "/api/trash/purge", {"ids": [trash_items[p1.name]["id"]], "run_id": run_id})
            assert pr.get("ok") and pr["ok_count"] == 1 and pr["files"] == 1, pr
            assert not p1.exists() and p2.exists()

            conn = sqlite3.connect(str(data / "tiefsee_filter_cache.sqlite"))
            try:
                rem = conn.execute("SELECT COUNT(*) FROM file WHERE path = ?;", (str(p1),)).fetchone()[0]
            finally:
                conn.close()
            assert rem == 0, f"Expected file row to finalize and delete cleanly even after row_rev bump: {rem}"
            _assert_zero_log_errors(data)
    print("PASS T2 Slice 2a: metadata-only update stays hidden and finalizes cleanly")


def test_replacement_file_different_and_preserved_size_mtime(binary):
    """Replacement files (both different size/mtime AND preserved size+mtime) stay visible & indexed across purge & restart."""
    with tempfile.TemporaryDirectory(prefix="kokomi-t2-replace-", dir="/tmp") as tmp:
        home = Path(tmp).resolve()
        data = home / "state"
        lib = home / "ReplaceLib"
        p_diff = lib / "diff_replace.png"
        p_same = lib / "same_ts_replace.png"
        _save_png(p_diff, {"Software": "NovelAI", "Description": "old diff prompt"}, color=(90, 90, 90), size=(64, 64))
        _save_png(p_same, {"Software": "NovelAI", "Description": "old_same_prompt_0000000000000000"}, color=(120, 120, 120), size=(64, 64))

        with backend(binary, home, data) as (_, url, _):
            _scan(url, lib)
            run_id = request(url, "/api/scan_status")["run_id"]
            items, _ = _query_map(url)

            # Soft-delete both
            del_res = request(
                url,
                "/api/delete_images",
                {"ids": [items[p_diff.name]["id"], items[p_same.name]["id"]], "run_id": run_id},
            )
            assert del_res.get("ok") and del_res["ok_count"] == 2, del_res
            assert _query_map(url)[0] == {}

            # Replace p_diff with different size & mtime
            tmp_diff = home / "new_diff.png"
            _save_png(tmp_diff, {"Software": "NovelAI", "Description": "brand new different size replacement"}, color=(20, 220, 20), size=(96, 96))
            os.replace(tmp_diff, p_diff)
            new_diff_bytes = p_diff.read_bytes()
            new_diff_ino = os.lstat(p_diff).st_ino

            # Replace p_same with brand-new inode having EXACT SAME size AND EXACT SAME nanosecond mtime!
            old_same_stat = os.lstat(p_same)
            tmp_same = home / "new_same.png"
            _make_same_size_png(tmp_same, "NEW_SAME_PROMPT_1111111111111111", target_size=old_same_stat.st_size, color=(120, 120, 120), size=(64, 64))
            os.utime(tmp_same, ns=(old_same_stat.st_atime_ns, old_same_stat.st_mtime_ns))
            os.replace(tmp_same, p_same)
            new_same_stat = os.lstat(p_same)
            assert new_same_stat.st_ino != old_same_stat.st_ino, "Replacement must have a new inode"
            assert new_same_stat.st_size == old_same_stat.st_size, "Preserved size invariant"
            assert new_same_stat.st_mtime_ns == old_same_stat.st_mtime_ns, "Preserved mtime invariant"
            new_same_bytes = p_same.read_bytes()

            # Verify live FSEvents watcher detects BOTH replacements (including preserved size+mtime!) WITHOUT manual rescan!
            wait_for(
                lambda: set(_query_map(url)[0].keys()) == {p_diff.name, p_same.name},
                seconds=12,
            )
            vis, _ = _query_map(url)
            assert set(vis.keys()) == {p_diff.name, p_same.name}, vis.keys()
            assert "NEW_SAME_PROMPT" in vis[p_same.name]["prompt"], vis[p_same.name]
            assert "brand new different size" in vis[p_diff.name]["prompt"], vis[p_diff.name]

            # Purge old Trash entries -> MUST mark terminal mismatch and NEVER delete either replacement!
            pr = request(url, "/api/trash/purge", {"all": True, "run_id": run_id})
            assert pr.get("ok") and pr["ok_count"] == 0 and pr["changed"] == 2 and pr["files"] == 0, pr
            assert p_diff.read_bytes() == new_diff_bytes
            assert p_same.read_bytes() == new_same_bytes

            # Trash view reports paused_mismatch for both
            t_map, _ = _query_map(url, source="trash")
            assert len(t_map) == 2
            for item in t_map.values():
                assert item["trash"]["status"] == "paused_mismatch", item["trash"]

            # Replacements STILL visible and indexed in SQLite
            vis2, _ = _query_map(url)
            assert set(vis2.keys()) == {p_diff.name, p_same.name}

        # Restart backend -> startup recovery MUST preserve replacements visible & indexed!
        with backend(binary, home, data) as (_, url, _):
            _wait_idle(url)
            vis3, _ = _query_map(url)
            assert set(vis3.keys()) == {p_diff.name, p_same.name}, vis3.keys()
            conn = sqlite3.connect(str(data / "tiefsee_filter_cache.sqlite"))
            try:
                rows = dict(conn.execute("SELECT path, st_ino FROM file;").fetchall())
            finally:
                conn.close()
            assert rows.get(str(p_diff)) == new_diff_ino and rows.get(str(p_same)) == new_same_stat.st_ino, rows

            # User explicitly dismisses terminal mismatch records without touching disk
            run_id2 = request(url, "/api/scan_status")["run_id"]
            dism = request(url, "/api/trash/purge", {"all": True, "run_id": run_id2, "dismiss_mismatch": True})
            assert dism.get("ok") and dism["dismissed"] == 2 and dism["files"] == 0, dism
            assert p_diff.read_bytes() == new_diff_bytes and p_same.read_bytes() == new_same_bytes
            assert request(url, "/api/scan_status")["trash_count"] == 0
            _assert_zero_log_errors(data)
    print("PASS T2 Slice 2b: replacement files (different & preserved size+mtime) stay visible & indexed across purge & restart")


def test_path_swap_before_stage_and_symlink_swap(binary):
    """Pre-stage path swap and symlink swap are caught by staged 4-tuple verify & O_NOFOLLOW, rolled back, and NEVER unlinked."""
    with tempfile.TemporaryDirectory(prefix="kokomi-t2-toctou-", dir="/tmp") as tmp:
        home = Path(tmp).resolve()
        data = home / "state"
        lib = home / "SwapLib"
        p_swap = lib / "race_swap.png"
        p_link_race = lib / "race_symlink.png"
        p_link_pre = lib / "pre_symlink.png"
        victim = home / "outside_victim.png"
        donor = home / "swap_donor.png"
        swap_hook_file = home / "swap_hook.txt"

        _save_png(p_swap, {"Software": "NovelAI", "Description": "orig_race_swap_0000000000"}, color=(110, 110, 110))
        _save_png(p_link_race, {"Software": "NovelAI", "Description": "orig race symlink"}, color=(130, 130, 130))
        _save_png(p_link_pre, {"Software": "NovelAI", "Description": "orig pre symlink"}, color=(140, 140, 140))
        _save_png(victim, {"Software": "NovelAI", "Description": "victim must never be deleted"}, color=(250, 10, 10))
        _make_same_size_png(donor, "SWAPPED_IN_RACE_111111111", target_size=p_swap.stat().st_size, color=(110, 110, 110))
        donor_bytes = donor.read_bytes()
        victim_bytes = victim.read_bytes()

        env = {"KOKOMI_TEST_TRASH_SWAP_BEFORE_STAGE": f"@{swap_hook_file}"}
        with backend(binary, home, data, env=env) as (_, url, _):
            _scan(url, lib)
            run_id = request(url, "/api/scan_status")["run_id"]
            items, _ = _query_map(url)
            del_res = request(
                url,
                "/api/delete_images",
                {"ids": [items[p_swap.name]["id"], items[p_link_race.name]["id"], items[p_link_pre.name]["id"]], "run_id": run_id},
            )
            assert del_res.get("ok") and del_res["ok_count"] == 3, del_res
            t_map, _ = _query_map(url, source="trash")

            # 1) Pre-stage path swap (same size + preserved mtime!) right between Step 2 verify and Step 3 renameatx_np
            swap_hook_file.write_text(f"{p_swap}|replace_preserve|{donor}", encoding="utf-8")
            pr1 = request(url, "/api/trash/purge", {"ids": [t_map[p_swap.name]["id"]], "run_id": run_id})
            assert pr1.get("ok") and pr1["ok_count"] == 0 and pr1["changed"] == 1 and pr1["files"] == 0, pr1
            assert p_swap.exists() and p_swap.read_bytes() == donor_bytes, "Swapped replacement must be rolled back & intact!"

            # 2) Pre-stage symlink swap right before renameatx_np
            swap_hook_file.write_text(f"{p_link_race}|symlink|{victim}", encoding="utf-8")
            pr2 = request(url, "/api/trash/purge", {"ids": [t_map[p_link_race.name]["id"]], "run_id": run_id})
            assert pr2.get("ok") and pr2["ok_count"] == 0 and pr2["changed"] == 1 and pr2["files"] == 0, pr2
            assert os.path.islink(p_link_race), "Swapped symlink must be rolled back, not unlinked"
            assert victim.exists() and victim.read_bytes() == victim_bytes, "Symlink target must NEVER be touched"

            # 3) Pre-check symlink swap (already a symlink before Step 2 openat(O_NOFOLLOW))
            p_link_pre.unlink()
            p_link_pre.symlink_to(victim)
            pr3 = request(url, "/api/trash/purge", {"ids": [t_map[p_link_pre.name]["id"]], "run_id": run_id})
            assert pr3.get("ok") and pr3["ok_count"] == 0 and pr3["changed"] == 1 and pr3["files"] == 0, pr3
            assert os.path.islink(p_link_pre)
            assert victim.exists() and victim.read_bytes() == victim_bytes

            # Confirm all 3 are terminal paused_mismatch in SQLite
            conn = sqlite3.connect(str(data / "tiefsee_filter_cache.sqlite"))
            try:
                states = conn.execute("SELECT state FROM trash_file;").fetchall()
            finally:
                conn.close()
            assert [s[0] for s in states] == ["mismatch", "mismatch", "mismatch"], states

            # 4) Soft-deleting a symlink MUST be rejected (never captured into trash_file)
            p_sym_del = lib / "sym_before_delete.png"
            _save_png(p_sym_del, {"Software": "NovelAI", "Description": "will become symlink before soft-delete"})
            _scan(url, lib)
            sym_rec = _query_map(url)[0][p_sym_del.name]
            p_sym_del.unlink()
            p_sym_del.symlink_to(victim)
            del_sym = request(url, "/api/delete_images", {"ids": [sym_rec["id"]], "run_id": run_id})
            assert del_sym.get("error") and not del_sym.get("ok"), del_sym
            assert victim.exists() and victim.read_bytes() == victim_bytes

            # 5) Batch move on trashed item MUST be rejected (HTTP 400/409 + JSON error)
            t_any = next(iter(_query_map(url, source="trash")[0].values()))
            try:
                mv_res = request(
                    url,
                    "/api/batch_export",
                    {"mode": "move", "source": "trash", "ids": [t_any["id"]], "target_dir": str(home / "mv_dst"), "expected_count": 1},
                )
                raise AssertionError(f"Expected 400/409 rejection for trash move, got 200: {mv_res}")
            except HTTPError as err:
                assert err.code in (400, 409), err.code
                mv_res = json.loads(err.read().decode("utf-8"))
                assert mv_res.get("error") and not mv_res.get("ok"), mv_res
            _assert_zero_log_errors(data)
    print("PASS T2 Slice 2c: pre-stage path swap, symlink swap/rejection, and trash move guard")


def test_opened_dirfd_fstatfs_volume_mismatch_and_remount(binary):
    """Opened-dirfd fstatfs detects unmounted direct APFS mount & different f_fsid even on ENOENT, preserving state until remount."""
    with tempfile.TemporaryDirectory(prefix="kokomi-t2-vol-", dir="/tmp") as tmp:
        scratch = Path(tmp).resolve()
        home = scratch / "home"
        data = home / "state"
        home.mkdir()
        acct_dir = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ/nt_qq_voltest"
        nt_data_mnt = acct_dir / "nt_data"
        nt_data_mnt.mkdir(parents=True)

        # Part A: REAL direct APFS disk image mounted directly at nt_data!
        dmg_path = scratch / "qq_direct_apfs.dmg"
        subprocess.run(
            ["hdiutil", "create", "-quiet", "-size", "25m", "-fs", "APFS", "-volname", "T2_DIRECT_NT", str(dmg_path)],
            check=True,
            timeout=30,
        )
        mounted = False
        try:
            subprocess.run(
                ["hdiutil", "attach", "-quiet", "-nobrowse", "-mountpoint", str(nt_data_mnt), str(dmg_path)],
                check=True,
                timeout=30,
            )
            mounted = True
            md5 = hashlib.md5(b"direct-apfs-mount-img").hexdigest()
            img_path = nt_data_mnt / "Pic" / "2026-11" / "Ori" / f"{md5}.png"
            _save_png(img_path, {"Software": "NovelAI", "Description": "direct apfs mount image"})

            fsid_hook = scratch / "fsid_override.txt"
            env = {"KOKOMI_TEST_TRASH_FSID_OVERRIDE": f"@{fsid_hook}"}
            with backend(binary, home, data, env=env) as (_, url, _):
                _scan(url, nt_data_mnt / "Pic")
                run_id = request(url, "/api/scan_status")["run_id"]
                items, _ = _query_map(url)
                del_res = request(url, "/api/delete_images", {"ids": [items[img_path.name]["id"]], "run_id": run_id})
                assert del_res.get("ok") and del_res["files"] == 1, del_res

                # Verify mount_root captured the direct nt_data mountpoint (NOT /System/Volumes/Data)
                conn = sqlite3.connect(str(data / "tiefsee_filter_cache.sqlite"))
                try:
                    cap_mnt, cap_lo, cap_hi, cap_st, cap_off = conn.execute(
                        "SELECT mount_root, fsid_lo, fsid_hi, state, is_offline FROM trash_file;"
                    ).fetchone()
                finally:
                    conn.close()
                assert cap_mnt == str(nt_data_mnt), (cap_mnt, str(nt_data_mnt))
                assert cap_st == "active" and cap_off == 0

                # Detach real APFS volume -> nt_data is now an empty dir on root volume (/System/Volumes/Data), target is ENOENT!
                subprocess.run(["hdiutil", "detach", str(nt_data_mnt), "-quiet"], check=True, timeout=30)
                mounted = False
                assert nt_data_mnt.exists() and not img_path.exists()

                pr_off = request(url, "/api/trash/purge", {"all": True, "run_id": run_id})
                assert pr_off.get("ok") and pr_off["ok_count"] == 0 and pr_off["offline"] == 1 and pr_off["kept"] == 1, pr_off

                # Verify orthogonal is_offline = 1 WITHOUT overwriting state = 'active'
                conn = sqlite3.connect(str(data / "tiefsee_filter_cache.sqlite"))
                try:
                    row_off = conn.execute("SELECT state, is_offline FROM trash_file;").fetchone()
                    ti_st = conn.execute("SELECT status FROM trash_item;").fetchone()[0]
                finally:
                    conn.close()
                assert row_off == ("active", 1) and ti_st == "paused_offline", (row_off, ti_st)

                # Item remains visible in Trash with is_offline=True
                t_map, _ = _query_map(url, source="trash")
                assert img_path.name in t_map and t_map[img_path.name]["trash"]["is_offline"] is True

                # Remount the exact same APFS volume at nt_data -> retry purge -> completes cleanly!
                subprocess.run(
                    ["hdiutil", "attach", "-quiet", "-nobrowse", "-mountpoint", str(nt_data_mnt), str(dmg_path)],
                    check=True,
                    timeout=30,
                )
                mounted = True
                assert img_path.exists()
                pr_on = request(url, "/api/trash/purge", {"all": True, "run_id": run_id})
                assert pr_on.get("ok") and pr_on["ok_count"] == 1 and pr_on["files"] == 1, pr_on
                assert not img_path.exists()
                assert request(url, "/api/scan_status")["trash_count"] == 0

                # Part B: Existing parent dir + ENOENT target + DIFFERENT f_fsid on opened dirfd -> MUST be is_offline=1, NOT vanished!
                local_lib = home / "LocalFsidTest"
                p_enoent = local_lib / "vanished_if_wrong_vol.png"
                _save_png(p_enoent, {"Software": "NovelAI", "Description": "fsid mismatch on enoent"})
                _scan(url, local_lib)
                loc_items, _ = _query_map(url)
                del2 = request(url, "/api/delete_images", {"ids": [loc_items[p_enoent.name]["id"]], "run_id": run_id})
                assert del2.get("ok"), del2

                # Delete file AND simulate a different volume f_fsid mounted at local_lib
                p_enoent.unlink()
                fsid_hook.write_text(f"{local_lib}|/Volumes/OTHER_DISK|777777|88\n", encoding="utf-8")
                pr_diff_vol = request(url, "/api/trash/purge", {"all": True, "run_id": run_id})
                assert pr_diff_vol.get("ok") and pr_diff_vol["ok_count"] == 0 and pr_diff_vol["offline"] == 1, pr_diff_vol
                assert request(url, "/api/scan_status")["trash_count"] == 1

                # Clear override -> same volume f_fsid verified + ENOENT -> finalizes cleanly!
                fsid_hook.unlink()
                pr_verified_enoent = request(url, "/api/trash/purge", {"all": True, "run_id": run_id})
                assert pr_verified_enoent.get("ok") and pr_verified_enoent["ok_count"] == 1, pr_verified_enoent
                assert request(url, "/api/scan_status")["trash_count"] == 0
                _assert_zero_log_errors(data)
        finally:
            if mounted:
                subprocess.run(["hdiutil", "detach", str(nt_data_mnt), "-quiet"], check=False, timeout=30)
            if dmg_path.exists():
                dmg_path.unlink()
    print("PASS T2 Slice 3a: opened-dirfd fstatfs direct APFS unmount/remount & ENOENT volume-mismatch guard")


def test_partial_purge_restore_report(binary):
    """Partial-purge restore restores surviving active (including is_offline=1) siblings and explicitly reports purged/missing ones."""
    with tempfile.TemporaryDirectory(prefix="kokomi-t2-partial-rest-", dir="/tmp") as tmp:
        home = Path(tmp).resolve()
        data = home / "state"
        qq_root = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ"
        acct = "nt_qq_partial"
        md5 = hashlib.md5(b"partial-purge-restore-sample").hexdigest()
        p_ori = qq_root / acct / "nt_data/Pic/2026-11/Ori" / f"{md5}.png"
        p_thumb = qq_root / acct / "nt_data/Pic/2026-11/Thumb" / f"{md5}_720.png"
        p_file = qq_root / acct / "nt_data/File/Ori" / f"{md5}.png"
        for p, sz in ((p_ori, (128, 128)), (p_thumb, (64, 64)), (p_file, (96, 96))):
            _save_png(p, {"Software": "NovelAI", "Description": "partial restore test"}, size=sz)

        p_off = qq_root / acct / "nt_data/Pic/2026-11/Ori" / "offline_active_restore.png"
        _save_png(p_off, {"Software": "NovelAI", "Description": "offline active restore"})

        roots = [str(qq_root / acct / "nt_data/Pic"), str(qq_root / acct / "nt_data/File")]
        fsid_hook = home / "fsid_partial.txt"
        env = {"KOKOMI_TEST_TRASH_FSID_OVERRIDE": f"@{fsid_hook}"}
        with backend(binary, home, data, env=env) as (_, url, _):
            _scan(url, qq_root / acct / "nt_data/Pic", kind="qq_single", roots=roots, account_ids=[acct], dedupe=True)
            run_id = request(url, "/api/scan_status")["run_id"]
            items, _ = _query_map(url)
            del_res = request(
                url,
                "/api/delete_images",
                {"ids": [items[p_ori.name]["id"], items[p_off.name]["id"]], "run_id": run_id},
            )
            assert del_res.get("ok") and del_res["files"] == 4, del_res

            # Trigger a REAL partial purge on the 3-sibling QQ item:
            # Make p_thumb's dir and p_file's dir offline so ONLY p_ori purges for real via /api/trash/purge!
            fsid_hook.write_text(
                f"{p_thumb.parent}|/Volumes/OFF_THUMB|11111|22\n{p_file.parent}|/Volumes/OFF_FILE|11112|22\n",
                encoding="utf-8",
            )
            t_map0, _ = _query_map(url, source="trash")
            pr_part = request(url, "/api/trash/purge", {"ids": [t_map0[p_ori.name]["id"]], "run_id": run_id})
            assert pr_part.get("ok") and pr_part["files"] == 1 and pr_part["offline"] == 1, pr_part
            assert not p_ori.exists() and p_thumb.exists() and p_file.exists()

            # Bring both dirs back online, then physically delete p_file on verified volume before restore
            fsid_hook.unlink()
            p_file.unlink()

            # Restore the 3-sibling item -> p_thumb restored, p_ori reported already_purged, p_file reported missing!
            t_map, _ = _query_map(url, source="trash")
            rest = request(url, "/api/trash/restore", {"ids": [t_map[p_ori.name]["id"]], "run_id": run_id})
            assert rest.get("ok") and rest["restored"] == 1 and rest["partial_restored"] is True, rest
            assert str(p_ori) in rest["already_purged_files"], rest
            assert str(p_file) in rest["missing_files"], rest
            assert rest["restored_files"] == 1, rest

            vis, _ = _query_map(url)
            assert p_thumb.name in vis, vis.keys()

            # Restore surviving active item while its volume is offline (is_offline=1) -> MUST still transition back to visible!
            fsid_hook.write_text(f"{p_off.parent}|/Volumes/OFFLINE_DISK|12345|67\n", encoding="utf-8")
            pr_off = request(url, "/api/trash/purge", {"ids": [t_map[p_off.name]["id"]], "run_id": run_id})
            assert pr_off.get("ok") and pr_off["offline"] == 1, pr_off

            t_map2, _ = _query_map(url, source="trash")
            rest_off = request(url, "/api/trash/restore", {"ids": [t_map2[p_off.name]["id"]], "run_id": run_id})
            assert rest_off.get("ok") and rest_off["restored"] == 1, rest_off
            assert str(p_off) in rest_off["offline_restored_files"], rest_off
            assert p_off.name in _query_map(url)[0]
            assert request(url, "/api/scan_status")["trash_count"] == 0
            _assert_zero_log_errors(data)
    print("PASS T2 Slice 3b: partial-purge restore report & offline active sibling restore")


def _trigger_crash_purge(binary, home, data, lib, img_path, crash_stage, extra_env=None):
    """Scan, soft-delete img_path, then trigger /api/trash/purge expecting SIGKILL at crash_stage."""
    env = {"KOKOMI_TEST_TRASH_CRASH_STAGE": crash_stage, **(extra_env or {})}
    proc = start(binary, home, data, env=env)
    try:
        url, _ = ready(data)
        _scan(url, lib)
        run_id = request(url, "/api/scan_status")["run_id"]
        items, _ = _query_map(url)
        del_res = request(url, "/api/delete_images", {"ids": [items[img_path.name]["id"]], "run_id": run_id})
        assert del_res.get("ok"), del_res
        try:
            request(url, "/api/trash/purge", {"all": True, "run_id": run_id}, timeout=5)
            raise AssertionError(f"Expected process to SIGKILL at {crash_stage}")
        except Exception:
            pass
        rc = proc.wait(timeout=10)
        assert rc == -signal.SIGKILL, f"Expected SIGKILL (-9) at {crash_stage}, got rc={rc}"
    finally:
        if proc.poll() is None:
            proc.kill()
            proc.wait(timeout=5)


def test_crash_recovery_purging_and_staged(binary):
    """Startup crash recovery in purging (pre-stage), staged (pre-unlink), staged (post-unlink), and offline remount."""
    # Case A1: crash right after durable state='purging' commit -> clean recovery unlinks & finalizes
    with tempfile.TemporaryDirectory(prefix="kokomi-t2-crash-a1-", dir="/tmp") as tmp:
        home = Path(tmp).resolve()
        data = home / "state"
        lib = home / "Lib"
        img = lib / "crash_purging_clean.png"
        _save_png(img, {"Software": "NovelAI", "Description": "purging clean recovery"})
        _trigger_crash_purge(binary, home, data, lib, img, "after_purging_commit")

        conn = sqlite3.connect(str(data / "tiefsee_filter_cache.sqlite"))
        try:
            st_row = conn.execute("SELECT state, staging_path FROM trash_file;").fetchone()
        finally:
            conn.close()
        assert st_row[0] == "purging" and st_row[1] != "", st_row
        assert img.exists(), "Pre-stage crash must leave original file on disk before recovery"

        with backend(binary, home, data) as (_, url, _):
            _wait_idle(url)
            assert not img.exists(), "Startup recovery must finish purging untouched file"
            assert request(url, "/api/scan_status")["trash_count"] == 0
            assert _query_map(url)[0] == {}
            _assert_zero_log_errors(data)

    # Case A2: crash after durable state='purging' commit + replacement (preserved size+mtime!) written BEFORE restart
    with tempfile.TemporaryDirectory(prefix="kokomi-t2-crash-a2-", dir="/tmp") as tmp:
        home = Path(tmp).resolve()
        data = home / "state"
        lib = home / "Lib"
        img = lib / "crash_purging_replaced.png"
        _save_png(img, {"Software": "NovelAI", "Description": "old_purging_000000000000"})
        _trigger_crash_purge(binary, home, data, lib, img, "after_purging_commit")

        orig_st = os.lstat(img)
        rep_tmp = home / "rep.png"
        _make_same_size_png(rep_tmp, "NEW_PURGING_111111111111", target_size=orig_st.st_size)
        os.utime(rep_tmp, ns=(orig_st.st_atime_ns, orig_st.st_mtime_ns))
        os.replace(rep_tmp, img)
        rep_bytes = img.read_bytes()

        with backend(binary, home, data) as (_, url, _):
            _wait_idle(url)
            assert img.exists() and img.read_bytes() == rep_bytes, "Recovery in purging MUST NOT delete replacement!"
            conn = sqlite3.connect(str(data / "tiefsee_filter_cache.sqlite"))
            try:
                tf_st = conn.execute("SELECT state FROM trash_file;").fetchone()[0]
                ti_st = conn.execute("SELECT status FROM trash_item;").fetchone()[0]
            finally:
                conn.close()
            assert tf_st == "mismatch" and ti_st == "paused_mismatch", (tf_st, ti_st)
            vis, _ = _query_map(url)
            assert img.name in vis and "NEW_PURGING_" in vis[img.name]["prompt"], vis
            _assert_zero_log_errors(data)

    # Case A3: crash after durable state='purging' + offline on restart -> preserves state='purging', is_offline=1 -> remount finishes!
    with tempfile.TemporaryDirectory(prefix="kokomi-t2-crash-a3-", dir="/tmp") as tmp:
        home = Path(tmp).resolve()
        data = home / "state"
        lib = home / "Lib"
        img = lib / "crash_purging_offline.png"
        _save_png(img, {"Software": "NovelAI", "Description": "purging offline recovery"})
        _trigger_crash_purge(binary, home, data, lib, img, "after_purging_commit")

        fsid_hook = home / "fsid_a3.txt"
        fsid_hook.write_text(f"{lib}|/Volumes/OFFLINE_A3|44444|55\n", encoding="utf-8")
        with backend(binary, home, data, env={"KOKOMI_TEST_TRASH_FSID_OVERRIDE": f"@{fsid_hook}"}) as (_, url, _):
            _wait_idle(url)
            assert img.exists()
            conn = sqlite3.connect(str(data / "tiefsee_filter_cache.sqlite"))
            try:
                row = conn.execute("SELECT state, is_offline FROM trash_file;").fetchone()
            finally:
                conn.close()
            assert row == ("purging", 1), f"Offline recovery must preserve state='purging': {row}"

        fsid_hook.unlink()
        with backend(binary, home, data) as (_, url, _):
            _wait_idle(url)
            assert not img.exists()
            assert request(url, "/api/scan_status")["trash_count"] == 0
            _assert_zero_log_errors(data)

    # Case B: crash right after durable state='staged' (post-rename pre-unlink) + verify 0700 stage dir + replacement at original path!
    with tempfile.TemporaryDirectory(prefix="kokomi-t2-crash-b-", dir="/tmp") as tmp:
        home = Path(tmp).resolve()
        data = home / "state"
        lib = home / "Lib"
        img = lib / "crash_staged_pre_unlink.png"
        _save_png(img, {"Software": "NovelAI", "Description": "old_staged_pre_000000000"})
        orig_st = os.lstat(img)
        _trigger_crash_purge(binary, home, data, lib, img, "after_staged_commit")

        conn = sqlite3.connect(str(data / "tiefsee_filter_cache.sqlite"))
        try:
            st_state, stage_path_str = conn.execute("SELECT state, staging_path FROM trash_file;").fetchone()
        finally:
            conn.close()
        stage_path = Path(stage_path_str)
        assert st_state == "staged" and stage_path.exists() and not img.exists(), (st_state, stage_path)
        assert stat.S_IMODE(os.lstat(stage_path.parent).st_mode) == 0o700, "Private staging dir must be owner-only 0700"

        # Verify offline restart preserves state='staged' & is_offline=1 without deleting staged file
        fsid_hook = home / "fsid_b.txt"
        fsid_hook.write_text(f"{lib}|/Volumes/OFFLINE_B|55555|66\n", encoding="utf-8")
        with backend(binary, home, data, env={"KOKOMI_TEST_TRASH_FSID_OVERRIDE": f"@{fsid_hook}"}) as (_, url, _):
            _wait_idle(url)
            assert stage_path.exists()
            conn = sqlite3.connect(str(data / "tiefsee_filter_cache.sqlite"))
            try:
                row = conn.execute("SELECT state, is_offline FROM trash_file;").fetchone()
            finally:
                conn.close()
            assert row == ("staged", 1), f"Offline recovery must preserve state='staged': {row}"
        fsid_hook.unlink()

        # Write brand-new replacement at original path with preserved size+mtime BEFORE online restart!
        rep_tmp = home / "rep_b.png"
        _make_same_size_png(rep_tmp, "NEW_STAGED_PRE_111111111", target_size=orig_st.st_size)
        os.utime(rep_tmp, ns=(orig_st.st_atime_ns, orig_st.st_mtime_ns))
        os.replace(rep_tmp, img)
        rep_bytes = img.read_bytes()

        with backend(binary, home, data) as (_, url, _):
            _wait_idle(url)
            assert not stage_path.exists(), "Staged file must be unlinked on startup recovery"
            assert img.exists() and img.read_bytes() == rep_bytes, "Replacement at original path must NEVER be touched"
            assert request(url, "/api/scan_status")["trash_count"] == 0
            vis, _ = _query_map(url)
            assert img.name in vis and "NEW_STAGED_PRE_" in vis[img.name]["prompt"], vis
            _assert_zero_log_errors(data)

    # Case C: crash right after unlinkat (post-unlink pre-finalize) + replacement ALREADY indexed with new st_ino!
    with tempfile.TemporaryDirectory(prefix="kokomi-t2-crash-c-", dir="/tmp") as tmp:
        home = Path(tmp).resolve()
        data = home / "state"
        lib = home / "Lib"
        img = lib / "crash_staged_post_unlink.png"
        _save_png(img, {"Software": "NovelAI", "Description": "old_staged_post_00000000"})
        orig_st = os.lstat(img)
        _trigger_crash_purge(binary, home, data, lib, img, "after_unlink_before_finalize")

        conn = sqlite3.connect(str(data / "tiefsee_filter_cache.sqlite"))
        try:
            st_state, stage_path_str = conn.execute("SELECT state, staging_path FROM trash_file;").fetchone()
        finally:
            conn.close()
        assert st_state == "staged" and not Path(stage_path_str).exists() and not img.exists()

        # Write replacement at original path (preserved size+mtime!) AND simulate it already being indexed in file table with new st_ino
        rep_tmp = home / "rep_c.png"
        _make_same_size_png(rep_tmp, "NEW_STAGED_POST_11111111", target_size=orig_st.st_size)
        os.utime(rep_tmp, ns=(orig_st.st_atime_ns, orig_st.st_mtime_ns))
        os.replace(rep_tmp, img)
        rep_st = os.lstat(img)
        rep_bytes = img.read_bytes()
        conn = sqlite3.connect(str(data / "tiefsee_filter_cache.sqlite"))
        try:
            conn.execute("UPDATE file SET st_dev = ?, st_ino = ? WHERE path = ?;", (rep_st.st_dev, rep_st.st_ino, str(img)))
            conn.execute(
                "UPDATE file_payload SET prompt = 'NEW_STAGED_POST_11111111', prompt_lower = 'new_staged_post_11111111' "
                "WHERE file_id = (SELECT file_id FROM file WHERE path = ?);",
                (str(img),),
            )
            conn.commit()
        finally:
            conn.close()

        with backend(binary, home, data) as (_, url, _):
            _wait_idle(url)
            assert img.exists() and img.read_bytes() == rep_bytes
            assert request(url, "/api/scan_status")["trash_count"] == 0
            conn = sqlite3.connect(str(data / "tiefsee_filter_cache.sqlite"))
            try:
                f_ino = conn.execute("SELECT st_ino FROM file WHERE path = ?;", (str(img),)).fetchone()[0]
            finally:
                conn.close()
            assert f_ino == rep_st.st_ino, "Physical-identity CAS must preserve already-indexed replacement file row!"
            vis, _ = _query_map(url)
            assert img.name in vis and "NEW_STAGED_POST_" in vis[img.name]["prompt"], vis
            _assert_zero_log_errors(data)
    print("PASS T2 Slice 3c: crash recovery across purging (clean/replaced/offline) & staged (pre-unlink/post-unlink/offline)")


def test_auto_purge_trash_seconds_2(binary):
    """--trash-seconds=2 triggers automatic background expiry purge."""
    with tempfile.TemporaryDirectory(prefix="kokomi-t2-autopurge-", dir="/tmp") as tmp:
        home = Path(tmp).resolve()
        data = home / "state"
        lib = home / "AutoPurgeLib"
        img = lib / "expire_me.png"
        _save_png(img, {"Software": "NovelAI", "Description": "auto purge me"})

        with backend(binary, home, data, args=("--trash-seconds=2",)) as (_, url, _):
            _scan(url, lib)
            run_id = request(url, "/api/scan_status")["run_id"]
            items, _ = _query_map(url)
            del_res = request(url, "/api/delete_images", {"ids": [items[img.name]["id"]], "run_id": run_id})
            assert del_res.get("ok"), del_res
            assert img.exists() and request(url, "/api/scan_status")["trash_count"] == 1

            # Wait for background TrashPurgeLoopMac to expire and unlink after ~2s
            wait_for(
                lambda: not img.exists() and request(url, "/api/scan_status")["trash_count"] == 0,
                seconds=12,
            )
            assert _query_map(url)[0] == {}
            _assert_zero_log_errors(data)
    print("PASS T2 Slice 3d: --trash-seconds=2 automatic background expiry purge")


def test_corrupt_trash_tables_blocked_lockout(binary):
    """Corrupt or missing trash tables set _trashBlocked=true, surface warning, and lock out deletes & purges cleanly."""
    # Subcase A: missing/dropped trash_file table on existing schema_ext_ver=2 DB
    with tempfile.TemporaryDirectory(prefix="kokomi-t2-corrupt-a-", dir="/tmp") as tmp:
        home = Path(tmp).resolve()
        data = home / "state"
        lib = home / "Lib"
        img = lib / "protected_a.png"
        _save_png(img, {"Software": "NovelAI", "Description": "protected a"})

        with backend(binary, home, data) as (_, url, _):
            _scan(url, lib)

        conn = sqlite3.connect(str(data / "tiefsee_filter_cache.sqlite"))
        try:
            conn.execute("DROP TABLE trash_file;")
            conn.commit()
        finally:
            conn.close()

        with backend(binary, home, data) as (_, url, _):
            _wait_idle(url)
            st = request(url, "/api/scan_status")
            assert st.get("trash_blocked") is True, st
            assert any("回收站" in w for w in st.get("data_warnings", [])), st.get("data_warnings")

            # Normal browsing still works safely!
            vis, _ = _query_map(url)
            assert img.name in vis, vis.keys()

            # Soft-delete and purge are BOTH locked out!
            run_id = st["run_id"]
            del_res = request(url, "/api/delete_images", {"ids": [vis[img.name]["id"]], "run_id": run_id})
            assert del_res.get("error") and del_res.get("trash_blocked") is True, del_res
            purge_res = request(url, "/api/trash/purge", {"all": True, "run_id": run_id})
            assert purge_res.get("error") and purge_res.get("trash_blocked") is True, purge_res
            assert img.exists()

    # Subcase B: corrupt trash_item row (invalid status + corrupt snapshot_json) on an existing trash record
    with tempfile.TemporaryDirectory(prefix="kokomi-t2-corrupt-b-", dir="/tmp") as tmp:
        home = Path(tmp).resolve()
        data = home / "state"
        lib = home / "Lib"
        img = lib / "protected_b.png"
        _save_png(img, {"Software": "NovelAI", "Description": "protected b"})

        with backend(binary, home, data) as (_, url, _):
            _scan(url, lib)
            run_id = request(url, "/api/scan_status")["run_id"]
            items, _ = _query_map(url)
            assert request(url, "/api/delete_images", {"ids": [items[img.name]["id"]], "run_id": run_id})["ok"]

        conn = sqlite3.connect(str(data / "tiefsee_filter_cache.sqlite"))
        try:
            conn.execute("UPDATE trash_item SET status = 'CORRUPTED_GARBAGE', snapshot_json = '{not-json';")
            conn.commit()
        finally:
            conn.close()

        with backend(binary, home, data, args=("--trash-seconds=1",)) as (_, url, _):
            _wait_idle(url)
            time.sleep(2.2)  # Verify auto-purge does NOT run while _trashBlocked=true!
            st = request(url, "/api/scan_status")
            assert st.get("trash_blocked") is True, st
            assert any("回收站" in w for w in st.get("data_warnings", [])), st.get("data_warnings")
            assert img.exists(), "Corrupt trash lockout must NEVER delete disk files!"
            run_id = st["run_id"]
            assert request(url, "/api/trash/purge", {"all": True, "run_id": run_id}).get("trash_blocked") is True
            assert img.exists()
    print("PASS T2 Slice 3e: corrupt/unreadable trash tables set _trashBlocked=true and lock out deletes & purges")


def test_bom_legacy_trash_json_one_time_import(binary):
    """Optional one-time read-only import of BOM-prefixed legacy image_trash.json into SQLite."""
    with tempfile.TemporaryDirectory(prefix="kokomi-t2-legacy-json-", dir="/tmp") as tmp:
        home = Path(tmp).resolve()
        data = home / "state"
        data.mkdir()
        lib = home / "LegacyLib"
        img = lib / "legacy_trashed.png"
        keep = lib / "legacy_keep.png"
        _save_png(img, {"Software": "NovelAI", "Description": "legacy trashed"})
        _save_png(keep, {"Software": "NovelAI", "Description": "legacy keep"})

        st = os.lstat(img)
        legacy_payload = {
            "version": 1,
            "items": [
                {
                    "path": str(img),
                    "at": int(time.time() * 1000) - 60000,
                    "group": False,
                    "md5": "",
                    "files": [{"p": str(img), "t": 621355968000000000 + st.st_mtime_ns // 100, "s": st.st_size}],
                }
            ],
        }
        (data / "image_trash.json").write_bytes(b"\xef\xbb\xbf" + json.dumps(legacy_payload).encode("utf-8"))

        with backend(binary, home, data) as (_, url, _):
            _scan(url, lib)
            status = request(url, "/api/scan_status")
            assert status["trash_count"] == 1 and not status["trash_blocked"], status
            vis, _ = _query_map(url)
            assert img.name not in vis and keep.name in vis, vis.keys()
            t_map, _ = _query_map(url, source="trash")
            assert img.name in t_map, t_map.keys()

            # Restore and confirm legacy JSON is NOT re-imported on restart (one-time only!)
            run_id = status["run_id"]
            assert request(url, "/api/trash/restore", {"all": True, "run_id": run_id})["ok"]
            assert img.name in _query_map(url)[0]

        with backend(binary, home, data) as (_, url, _):
            _wait_idle(url)
            assert request(url, "/api/scan_status")["trash_count"] == 0
            assert img.name in _query_map(url)[0]
            _assert_zero_log_errors(data)
    print("PASS T2 Slice 3f: BOM-prefixed legacy image_trash.json one-time read-only import")



def test_audit_inaccessible_staging(binary):
    for phase in ("purging", "staged"):
        for denied in ("file", "directory"):
            with tempfile.TemporaryDirectory(prefix="kokomi-audit-a3-", dir="/tmp") as tmp:
                home = Path(tmp).resolve()
                data, lib = home / "state", home / "lib"
                img = lib / "denied.png"
                _save_png(img, {"Software": "NovelAI", "Description": "staging permissions"})
                original = img.read_bytes()
                _trigger_crash_purge(binary, home, data, lib, img, "after_staged_commit")
                db = data / "tiefsee_filter_cache.sqlite"
                with sqlite3.connect(db) as conn:
                    staging = Path(conn.execute("SELECT staging_path FROM trash_file").fetchone()[0])
                    conn.execute("UPDATE trash_file SET state = ?", (phase,))
                protected = staging if denied == "file" else staging.parent
                mode = protected.stat().st_mode & 0o777
                protected.chmod(0)
                try:
                    with backend(binary, home, data) as (_, url, _):
                        _wait_idle(url)
                        with sqlite3.connect(db) as conn:
                            row = conn.execute("SELECT state, staging_path, last_error FROM trash_file").fetchone()
                        assert row and row[0] == phase and row[1] == str(staging) and row[2], row
                        assert not img.exists()
                finally:
                    protected.chmod(mode)
                assert staging.read_bytes() == original
                with backend(binary, home, data) as (_, url, _):
                    _wait_idle(url)
                    assert request(url, "/api/scan_status")["trash_count"] == 0
                    assert not staging.exists()
                    _assert_zero_log_errors(data)
    print("PASS A3: inaccessible purging/staged entries preserve recovery state and retry cleanly")


def test_audit_durable_phase_sync(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-audit-a4-", dir="/tmp") as tmp:
        home = Path(tmp).resolve()
        img = home / "lib" / "durable.png"
        _save_png(img, {"Software": "NovelAI", "Description": "durable transitions"})
        trace = home / "sync.jsonl"
        with backend(binary, home, home / "state", env={"KOKOMI_TEST_TRASH_SYNC_TRACE": str(trace)}) as (_, url, runtime):
            _scan(url, img.parent)
            item = _query_map(url)[0][img.name]
            run_id = request(url, "/api/scan_status")["run_id"]
            assert request(url, "/api/delete_images", {"ids": [item["id"]], "run_id": run_id})["ok"]
            assert request(url, "/api/trash/purge", {"all": True, "run_id": run_id})["ok"]
            rows = [json.loads(line) for line in trace.read_text().splitlines()]
            assert [(r["phase"], r["sync"]) for r in rows] == [("purging", 2), ("normal", 1), ("staged", 2), ("normal", 1)], rows
            _assert_zero_log_errors(runtime)
    print("PASS A4: both durable transitions use FULL and restore NORMAL on same connection")


if __name__ == "__main__":
    binary = Path(sys.argv[1]).resolve()
    if len(sys.argv) > 2:
        {"a3": test_audit_inaccessible_staging, "a4": test_audit_durable_phase_sync}[sys.argv[2]](binary)
        sys.exit(0)
    test_audit_inaccessible_staging(binary)
    test_audit_durable_phase_sync(binary)
    test_plain_ori_not_grouped_and_rep_re_election(binary)
    test_case_sensitive_distinct_paths(binary)
    test_qq_paired_copies_and_overlapping_libraries(binary)
    test_metadata_only_update_stays_hidden_and_finalizes(binary)
    test_replacement_file_different_and_preserved_size_mtime(binary)
    test_path_swap_before_stage_and_symlink_swap(binary)
    test_opened_dirfd_fstatfs_volume_mismatch_and_remount(binary)
    test_partial_purge_restore_report(binary)
    test_crash_recovery_purging_and_staged(binary)
    test_auto_purge_trash_seconds_2(binary)
    test_corrupt_trash_tables_blocked_lockout(binary)
    test_bom_legacy_trash_json_one_time_import(binary)
    print("ALL T2 TEMPORARY TRASH TESTS PASSED")
