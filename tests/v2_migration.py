"""Tests for T1 (#24): SQLite v2 fail-closed migration, backup/downgrade, file-identity, dir_snapshot decoupling, and telemetry."""
import contextlib
from datetime import datetime
import json
import os
from pathlib import Path
import shutil
import socket
import sqlite3
import sys
import tempfile
import time

from PIL import Image
from PIL.PngImagePlugin import PngInfo

from host import backend, ready, request, start, wait_for


EXPECTED_V2_FILE_COLS = {"st_dev", "st_ino", "row_rev"}
EXPECTED_V2_PAYLOAD_COLS = {"prompt_key", "prompt_key_ver"}
EXPECTED_V2_ANALYSIS_COLS = {
    "prm_gen",
    "prm_gen_ver",
    "tomato_meta_state",
    "tomato_meta_src_mtime",
    "tomato_meta_src_size",
    "tomato_meta_model_ver",
    "tomato_meta_src",
    "tomato_meta_model",
    "tomato_meta_family",
    "tomato_meta_prompt",
    "recheck_algo_ver",
    "recheck_mode",
}
EXPECTED_V2_LIBIMG_COLS = {"prm_gen", "prm_gen_ver", "prompt_key", "has_tomato_meta"}
EXPECTED_V2_TRASH_ITEM_COLS = {
    "trash_id",
    "rec_id",
    "display_path",
    "qq_media_key",
    "account_id",
    "is_group",
    "trashed_at_ms",
    "expires_at_ms",
    "status",
    "last_error",
    "snapshot_json",
}
EXPECTED_V2_TRASH_FILE_COLS = {
    "trash_file_id",
    "trash_id",
    "file_id",
    "path",
    "mount_root",
    "fsid_lo",
    "fsid_hi",
    "st_dev",
    "st_ino",
    "mtime",
    "size",
    "staging_path",
    "state",
    "is_offline",
    "last_error",
}


def _save_png(path, chunks=None, color=(120, 160, 210), size=(64, 64)):
    info = PngInfo()
    for k, v in (chunks or {}).items():
        info.add_itxt(k, v)
    Image.new("RGB", size, color).save(path, format="PNG", pnginfo=info if chunks else None)


def _mtime_ticks(path):
    st = os.lstat(path)
    return 621355968000000000 + st.st_mtime_ns // 100


def _leave_uncheckpointed_wal(db_path, meta_key="wal_probe", meta_value="uncheckpointed_v144_marker"):
    """Commit a WAL transaction without checkpointing so -wal has live uncheckpointed frames on disk."""
    # Hold a read-only connection open while writer commits with wal_autocheckpoint=0,
    # then close writer first, then close read-only connection (ro cannot checkpoint).
    conn_w = sqlite3.connect(str(db_path))
    conn_w.execute("PRAGMA journal_mode = WAL;")
    conn_w.execute("PRAGMA wal_autocheckpoint = 0;")
    conn_r = sqlite3.connect(f"file:{db_path}?mode=ro", uri=True)
    conn_r.execute("BEGIN;")
    conn_r.execute("SELECT COUNT(*) FROM cache_meta;").fetchone()
    conn_w.execute("INSERT OR REPLACE INTO cache_meta(key, value) VALUES (?, ?);", (meta_key, meta_value))
    conn_w.commit()
    conn_w.close()
    conn_r.rollback()
    conn_r.close()
    wal_path = Path(str(db_path) + "-wal")
    assert wal_path.exists() and wal_path.stat().st_size > 0, f"Expected non-empty WAL at {wal_path}"


def _wait_idle(url, timeout=20):
    return wait_for(
        lambda: (st := request(url, "/api/scan_status"))
        and st.get("folder")
        and not st.get("scanning")
        and not st.get("reconciling")
        and st,
        seconds=timeout,
    )


def _create_v144_db_schema_and_rows(db_path, pic_dir, hist_ori, hist_thumb, p_ori, p_thumb, p_comfy, p_none, md5_nai, md5_comfy, md5_none):
    """Build an exact v1.44 SQLite database fixture (self-contained, no v1.44 binary required)."""
    conn = sqlite3.connect(str(db_path))
    try:
        conn.executescript("""
            PRAGMA journal_mode = WAL;
            PRAGMA foreign_keys = ON;
            CREATE TABLE cache_meta (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            ) WITHOUT ROWID;

            CREATE TABLE file (
                file_id INTEGER PRIMARY KEY AUTOINCREMENT,
                path TEXT UNIQUE NOT NULL,
                dir_path TEXT NOT NULL,
                root_kind TEXT NOT NULL DEFAULT '',
                account_id TEXT NOT NULL DEFAULT '',
                mtime INTEGER NOT NULL,
                size INTEGER NOT NULL,
                cache_ver INTEGER NOT NULL,
                model_ver INTEGER NOT NULL,
                source TEXT NOT NULL,
                model TEXT NOT NULL,
                family TEXT NOT NULL DEFAULT '',
                display_hint INTEGER NOT NULL DEFAULT 0,
                origin_tag TEXT NOT NULL DEFAULT '',
                qq_media_key TEXT NOT NULL DEFAULT '',
                content_md5 TEXT NOT NULL DEFAULT '',
                sender_qq TEXT NOT NULL DEFAULT '',
                chat_time INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX idx_file_dir_cover ON file(dir_path, path, mtime, size, cache_ver, model_ver, source);
            CREATE INDEX idx_file_qq_media_key ON file(qq_media_key) WHERE qq_media_key != '';
            CREATE INDEX idx_file_content_md5 ON file(content_md5) WHERE content_md5 != '';
            CREATE INDEX idx_file_source ON file(source);

            CREATE TABLE file_payload (
                file_id INTEGER PRIMARY KEY REFERENCES file(file_id) ON DELETE CASCADE,
                prompt TEXT NOT NULL DEFAULT '',
                prompt_lower TEXT NOT NULL DEFAULT '',
                neg_start INTEGER NOT NULL DEFAULT -1
            );

            CREATE TABLE file_analysis (
                file_id INTEGER PRIMARY KEY REFERENCES file(file_id) ON DELETE CASCADE,
                mtime INTEGER NOT NULL,
                size INTEGER NOT NULL,
                anim_kind TEXT NOT NULL DEFAULT '',
                tomato_state INTEGER NOT NULL DEFAULT -1,
                tomato_dir INTEGER NOT NULL DEFAULT 0,
                tomato_src_path TEXT NOT NULL DEFAULT '',
                sim_state INTEGER NOT NULL DEFAULT -1,
                sim_p INTEGER NOT NULL DEFAULT 0,
                sim_d INTEGER NOT NULL DEFAULT 0,
                prm_state INTEGER NOT NULL DEFAULT -1,
                prm_w INTEGER NOT NULL DEFAULT -1,
                prm_h INTEGER NOT NULL DEFAULT -1,
                prm_aw INTEGER NOT NULL DEFAULT -1,
                prm_ah INTEGER NOT NULL DEFAULT -1,
                prm_steps REAL,
                prm_cfg REAL,
                prm_seed TEXT NOT NULL DEFAULT '',
                prm_sampler TEXT NOT NULL DEFAULT '',
                prm_software TEXT NOT NULL DEFAULT ''
            );

            CREATE TABLE library_image (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                library_key TEXT NOT NULL,
                logical_key TEXT NOT NULL,
                rep_file_id INTEGER NOT NULL,
                rep_path TEXT NOT NULL,
                rep_mtime INTEGER NOT NULL,
                rep_size INTEGER NOT NULL,
                display_time INTEGER NOT NULL,
                rep_chat_time INTEGER NOT NULL,
                source TEXT NOT NULL,
                model TEXT NOT NULL,
                family TEXT NOT NULL,
                origin_tag TEXT NOT NULL,
                sender_qq TEXT NOT NULL,
                qq_media_key TEXT NOT NULL,
                content_md5 TEXT NOT NULL,
                is_tomato INTEGER NOT NULL DEFAULT 0,
                anim_kind TEXT NOT NULL DEFAULT '',
                accounts_csv TEXT NOT NULL DEFAULT '',
                proj_gen INTEGER NOT NULL DEFAULT 0,
                ph_rule TEXT NOT NULL DEFAULT '',
                ph_exc_rule TEXT NOT NULL DEFAULT '',
                ph_ver INTEGER NOT NULL DEFAULT 0,
                UNIQUE(library_key, logical_key)
            );
            CREATE INDEX idx_libimg_key_dt ON library_image(library_key, display_time DESC, id DESC);
            CREATE INDEX idx_libimg_key_size ON library_image(library_key, rep_size DESC, display_time DESC, id DESC);
            CREATE INDEX idx_libimg_key_rep ON library_image(library_key, rep_file_id);
            CREATE INDEX idx_libimg_key_src ON library_image(library_key, source, is_tomato, anim_kind);
            CREATE INDEX idx_libimg_key_qqmk ON library_image(library_key, qq_media_key) WHERE qq_media_key != '';
            CREATE INDEX idx_libimg_key_cmd5 ON library_image(library_key, content_md5) WHERE content_md5 != '';
            CREATE INDEX idx_libimg_key_ph ON library_image(library_key, ph_rule, source);
            CREATE INDEX idx_libimg_key_phver ON library_image(library_key, ph_ver) WHERE source != 'none';

            CREATE TABLE library_image_member (
                library_image_id INTEGER NOT NULL REFERENCES library_image(id) ON DELETE CASCADE,
                file_id INTEGER NOT NULL REFERENCES file(file_id) ON DELETE CASCADE,
                account_id TEXT NOT NULL DEFAULT '',
                PRIMARY KEY(library_image_id, file_id)
            );
            CREATE INDEX idx_libmember_file ON library_image_member(file_id);
            CREATE INDEX idx_libmember_acct ON library_image_member(account_id, library_image_id);

            CREATE TABLE qq_map_file (
                file_path TEXT PRIMARY KEY,
                mtime INTEGER NOT NULL,
                size INTEGER NOT NULL,
                entry_count INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE qq_map_entry (
                file_path TEXT NOT NULL REFERENCES qq_map_file(file_path) ON DELETE CASCADE,
                map_key TEXT NOT NULL,
                qq TEXT NOT NULL,
                PRIMARY KEY (map_key, file_path)
            );

            CREATE TABLE source_archive_file (
                file_path TEXT PRIMARY KEY,
                mtime INTEGER NOT NULL,
                size INTEGER NOT NULL
            );
            CREATE TABLE source_sighting (
                sighting_key INTEGER PRIMARY KEY,
                md5 TEXT NOT NULL,
                qq INTEGER NOT NULL,
                grp INTEGER NOT NULL,
                time INTEGER NOT NULL,
                kind TEXT NOT NULL,
                actor INTEGER NOT NULL,
                msg_id TEXT NOT NULL DEFAULT '',
                file_size INTEGER NOT NULL DEFAULT 0,
                file_ext TEXT NOT NULL DEFAULT '',
                self_uin INTEGER NOT NULL DEFAULT 0,
                elem_path TEXT NOT NULL DEFAULT ''
            );
            CREATE INDEX idx_source_sighting_md5 ON source_sighting(md5);
            CREATE INDEX idx_source_sighting_grp ON source_sighting(grp);
            CREATE INDEX idx_source_sighting_qq_kind ON source_sighting(qq, kind, md5);

            CREATE TABLE dir_snapshot (
                dir_path TEXT PRIMARY KEY,
                dir_mtime INTEGER NOT NULL,
                target_cache_ver INTEGER NOT NULL,
                model_ver INTEGER NOT NULL,
                file_count INTEGER NOT NULL,
                has_subdirs INTEGER NOT NULL DEFAULT 0
            );
        """)

        # Compute exact macOS library_key format matching SqliteLibrary.cs ComputeLibraryKeyMac:
        # "v3|lib=qq_single:nt_qq_v144|rec=1|dedupe=1"
        norm_pic = str(pic_dir.resolve())
        lib_key = "v3|lib=qq_single:nt_qq_v144|rec=1|dedupe=1"
        t_ori, s_ori = _mtime_ticks(p_ori), p_ori.stat().st_size
        t_th, s_th = _mtime_ticks(p_thumb), p_thumb.stat().st_size
        t_cf, s_cf = _mtime_ticks(p_comfy), p_comfy.stat().st_size
        t_no, s_no = _mtime_ticks(p_none), p_none.stat().st_size

        files = [
            (101, str(p_ori), str(hist_ori), "pic", "", t_ori, s_ori, 11, 3, "novelai", "NovelAI Diffusion V5", "NAI V5", 0, "ori", md5_nai, "", "", 0),
            (102, str(p_thumb), str(hist_thumb), "pic", "", t_th, s_th, 11, 3, "none", "", "", 0, "thumb", md5_nai, "", "", 0),
            (103, str(p_comfy), str(hist_ori), "pic", "", t_cf, s_cf, 11, 3, "comfyui", "comfy_checkpoint", "comfy_checkpoint", 0, "ori", md5_comfy, "", "", 0),
            (104, str(p_none), str(hist_ori), "pic", "", t_no, s_no, 11, 3, "none", "", "", 0, "ori", md5_none, "", "", 0),
        ]
        conn.executemany(
            """INSERT INTO file(file_id, path, dir_path, root_kind, account_id, mtime, size, cache_ver, model_ver,
                                source, model, family, display_hint, origin_tag, qq_media_key, content_md5, sender_qq, chat_time)
               VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?);""",
            files,
        )
        conn.executemany(
            "INSERT INTO file_payload(file_id, prompt, prompt_lower, neg_start) VALUES (?, ?, ?, ?);",
            [
                (101, "1girl, silver hair, blue sky", "1girl, silver hair, blue sky", -1),
                (102, "", "", -1),
                (103, "landscape, mountain lake", "landscape, mountain lake", -1),
                (104, "", "", -1),
            ],
        )
        conn.execute(
            """INSERT INTO file_analysis(file_id, mtime, size, anim_kind, tomato_state, sim_state,
                                         prm_state, prm_w, prm_h, prm_aw, prm_ah, prm_steps, prm_cfg, prm_seed, prm_sampler, prm_software)
               VALUES (?, ?, ?, '-', 0, -1, 1, 512, 512, 512, 512, 28.0, 5.0, '12345', 'k_euler', 'NovelAI');""",
            (101, t_ori, s_ori),
        )
        conn.executemany(
            """INSERT INTO library_image(id, library_key, logical_key, rep_file_id, rep_path, rep_mtime, rep_size,
                                         display_time, rep_chat_time, source, model, family, origin_tag,
                                         sender_qq, qq_media_key, content_md5, is_tomato, anim_kind, accounts_csv, proj_gen,
                                         ph_rule, ph_exc_rule, ph_ver)
               VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?);""",
            [
                (501, lib_key, f"m:{md5_nai}", 101, str(p_ori), t_ori, s_ori, t_ori, 0, "novelai", "NovelAI Diffusion V5", "NAI V5", "ori", "", md5_nai, "", 0, "", "", 1, "", "", 0),
                (502, lib_key, f"m:{md5_comfy}", 103, str(p_comfy), t_cf, s_cf, t_cf, 0, "comfyui", "comfy_checkpoint", "comfy_checkpoint", "ori", "", md5_comfy, "", 0, "", "", 1, "", "", 0),
                (503, lib_key, f"m:{md5_none}", 104, str(p_none), t_no, s_no, t_no, 0, "none", "", "", "ori", "", md5_none, "", 0, "", "", 1, "", "", 0),
            ],
        )
        conn.executemany(
            "INSERT INTO library_image_member(library_image_id, file_id, account_id) VALUES (?, ?, '');",
            [(501, 101), (501, 102), (502, 103), (503, 104)],
        )
        conn.executemany(
            "INSERT INTO dir_snapshot(dir_path, dir_mtime, target_cache_ver, model_ver, file_count, has_subdirs) VALUES (?, ?, 11, 3, ?, 0);",
            [
                (str(hist_ori), _mtime_ticks(hist_ori), 3),
                (str(hist_thumb), _mtime_ticks(hist_thumb), 1),
            ],
        )
        conn.executemany(
            "INSERT INTO cache_meta(key, value) VALUES (?, ?);",
            [
                ("schema_version", "2"),
                ("t4_id_hygiene_v1", "1"),
                ("t9_timeline_align_v1", "1"),
                ("jsonl_migrated", "1"),
                ("tsv_hydrated", "1"),
                ("proj_file_ver", "1"),
                ("proj_gen", "1"),
                (f"root_scanned:{norm_pic}", "1"),
                (f"proj_roots:{lib_key}", norm_pic),
                (f"proj_sources_sig:{lib_key}", "0|0|0|0|0"),
                (f"proj_file_ver:{lib_key}", "1"),
                (f"proj_deduped:{lib_key}", "1"),
            ],
        )
        conn.commit()
    finally:
        conn.close()


@contextlib.contextmanager
def _legacy_v144_backend(binary, home, data):
    """Run the unmodified v1.44 baseline binary and wake its blocking AcceptTcpClient on shutdown (macOS 27/.NET 10)."""
    proc = start(binary, home, data)
    try:
        url, health = ready(data)
        assert health["pid"] == proc.pid, health
        yield proc, url, data
    finally:
        if proc.poll() is None:
            proc.terminate()
            try:
                port = json.loads((data / "instance.json").read_text(encoding="utf-8-sig"))["port"]
                time.sleep(0.15)
                if proc.poll() is None:
                    with socket.create_connection(("127.0.0.1", int(port)), timeout=1):
                        pass
            except OSError:
                pass
        stdout, stderr = proc.communicate(timeout=12)
        assert proc.returncode == 0, (proc.returncode, stdout, stderr)


def _seed_v144_workspace(home, state, v144_binary=None):
    """Create a realistic v1.44 QQ fixture + DB with projections, members, prm_state=1, dir_snapshot, stars, and uncheckpointed WAL."""
    cur_ym = datetime.now().strftime("%Y-%m")
    hist_ym = "2024-05" if cur_ym == "2025-05" else "2025-05"
    pic = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ/nt_qq_v144/nt_data/Pic"
    hist_ori = pic / hist_ym / "Ori"
    hist_thumb = pic / hist_ym / "Thumb"
    hist_ori.mkdir(parents=True)
    hist_thumb.mkdir(parents=True)

    md5_nai = "aaaa1111bbbb2222cccc3333dddd4401"
    md5_comfy = "aaaa1111bbbb2222cccc3333dddd4402"
    md5_none = "aaaa1111bbbb2222cccc3333dddd4403"

    p_ori = hist_ori / f"{md5_nai}.png"
    p_thumb = hist_thumb / f"{md5_nai}_720.png"
    p_comfy = hist_ori / f"{md5_comfy}.png"
    p_none = hist_ori / f"{md5_none}.png"

    _save_png(
        p_ori,
        {
            "Software": "NovelAI",
            "Source": "NovelAI Diffusion V5",
            "Description": "1girl, silver hair, blue sky",
            "Comment": json.dumps({"prompt": "1girl, silver hair, blue sky", "steps": 28, "scale": 5, "seed": 12345, "sampler": "k_euler"}),
        },
        color=(100, 140, 220),
    )
    _save_png(p_thumb, None, color=(100, 140, 220))
    _save_png(
        p_comfy,
        {
            "prompt": json.dumps(
                {
                    "1": {"class_type": "CheckpointLoaderSimple", "inputs": {"ckpt_name": "comfy_checkpoint.safetensors"}},
                    "2": {"class_type": "CLIPTextEncode", "inputs": {"text": "landscape, mountain lake", "clip": ["1", 1]}},
                    "3": {"class_type": "KSampler", "inputs": {"model": ["1", 0], "positive": ["2", 0], "steps": 20, "cfg": 7, "seed": 99}},
                }
            )
        },
        color=(80, 180, 110),
    )
    _save_png(p_none, None, color=(190, 120, 90))

    old_ts = time.time() - 72 * 3600
    for f in (p_ori, p_thumb, p_comfy, p_none):
        os.utime(f, (old_ts, old_ts))
    for d in (hist_ori, hist_thumb):
        os.utime(d, (old_ts, old_ts))

    state.mkdir(parents=True, exist_ok=True)
    db_path = state / "tiefsee_filter_cache.sqlite"
    if v144_binary is not None:
        (state / "tiefsee_filter_config.json").write_text(
            json.dumps(
                {
                    "auto_check_update": False,
                    "auto_sync_qce": False,
                    "ai_only": False,
                    "sim_index": False,
                    "auto_watch_images": False,
                    "fast_alpha_only": True,
                    "dedupe_ori_thumb": True,
                }
            ),
            encoding="utf-8",
        )
        with _legacy_v144_backend(v144_binary, home, state) as (_, url, _):
            res = request(
                url,
                "/api/scan",
                {
                    "folder": str(pic),
                    "kind": "qq_single",
                    "recursive": True,
                    "ai_only": False,
                    "fast_alpha": True,
                    "dedupe": True,
                    "wait": True,
                },
            )
            assert res.get("ok"), res
            _wait_idle(url)
            q = request(url, "/api/query", {"source": "all", "page": 1, "page_size": 50})
            by_name = {it["name"]: it for it in q["items"]}
            assert p_ori.name in by_name and p_comfy.name in by_name and p_none.name in by_name, by_name
            assert request(url, "/api/star", {"ids": [by_name[p_ori.name]["id"]], "starred": True})["ok"]
            # Trigger placeholder rules evaluation so v1.44 populates file_analysis.prm_state = 1
            request(url, "/api/ph_rules")
            wait_for(
                lambda: (st := request(url, "/api/scan_status")) and st.get("ph_params_done", 0) >= 1,
                seconds=20,
            )
    else:
        (state / "tiefsee_filter_config.json").write_text(
            json.dumps(
                {
                    "auto_check_update": False,
                    "auto_sync_qce": False,
                    "ai_only": False,
                    "sim_index": False,
                    "auto_watch_images": False,
                    "fast_alpha_only": True,
                    "dedupe_ori_thumb": True,
                    "last_folder": str(pic),
                    "last_library_id": "qq_single:nt_qq_v144",
                    "last_library_kind": "qq_single",
                    "last_roots": [str(pic)],
                    "last_recursive": True,
                    "last_stealth": True,
                }
            ),
            encoding="utf-8",
        )
        (state / "image_stars.json").write_text(
            json.dumps({"stars": {md5_nai: int(time.time() * 1000)}}),
            encoding="utf-8",
        )
        _create_v144_db_schema_and_rows(db_path, pic, hist_ori, hist_thumb, p_ori, p_thumb, p_comfy, p_none, md5_nai, md5_comfy, md5_none)

    # Confirm pre-upgrade fixture has genuine v1.44 shape before adding uncheckpointed WAL frames.
    conn = sqlite3.connect(str(db_path))
    try:
        meta = dict(conn.execute("SELECT key, value FROM cache_meta;").fetchall())
        assert meta.get("schema_version") == "2", meta
        assert "schema_ext_ver" not in meta, meta
        file_cols = {r[1] for r in conn.execute("PRAGMA table_info(file);").fetchall()}
        assert "st_dev" not in file_cols and "st_ino" not in file_cols and "row_rev" not in file_cols, file_cols
        prm_ok = conn.execute("SELECT COUNT(*) FROM file_analysis WHERE prm_state = 1;").fetchone()[0]
        assert prm_ok >= 1, "Expected v1.44 fixture to contain prm_state = 1"
        snaps = conn.execute("SELECT COUNT(*) FROM dir_snapshot;").fetchone()[0]
        assert snaps >= 2, f"Expected v1.44 dir_snapshot rows, got {snaps}"
        members = conn.execute("SELECT COUNT(*) FROM library_image_member;").fetchone()[0]
        assert members == 4, f"Expected 4 library_image_member rows, got {members}"
        pre_lib_rows = sorted(
            conn.execute("SELECT id, logical_key, rep_file_id, rep_path, source FROM library_image ORDER BY id;").fetchall()
        )
    finally:
        conn.close()

    _leave_uncheckpointed_wal(db_path)
    return {
        "pic": pic,
        "hist_ori": hist_ori,
        "hist_thumb": hist_thumb,
        "p_ori": p_ori,
        "p_thumb": p_thumb,
        "p_comfy": p_comfy,
        "p_none": p_none,
        "md5_nai": md5_nai,
        "db_path": db_path,
        "pre_lib_rows": pre_lib_rows,
    }


def test_busy_checkpoint_fail_closed(binary, v144_binary=None):
    with tempfile.TemporaryDirectory(prefix="kokomi-t1-busy-") as tmp:
        home = Path(tmp).resolve()
        state = home / "state"
        fx = _seed_v144_workspace(home, state, v144_binary=v144_binary)
        db_path = fx["db_path"]
        bak_path = state / "tiefsee_filter_cache.sqlite.pre-v2.bak"

        # Hold a conflicting WAL read transaction so PRAGMA wal_checkpoint(TRUNCATE) MUST return busy != 0.
        blocker = sqlite3.connect(str(db_path))
        try:
            blocker.execute("BEGIN;")
            blocker.execute("SELECT COUNT(*) FROM file;").fetchone()
            # Write one extra WAL frame via a second connection while blocker holds an older WAL read mark,
            # guaranteeing TRUNCATE cannot complete even if PASSIVE partially checkpoints.
            writer = sqlite3.connect(str(db_path))
            try:
                writer.execute("PRAGMA wal_autocheckpoint = 0;")
                writer.execute("INSERT OR REPLACE INTO cache_meta(key, value) VALUES ('wal_busy_frame', '1');")
                writer.commit()
            finally:
                writer.close()

            proc = start(binary, home, state)
            stdout, stderr = proc.communicate(timeout=20)
            assert proc.returncode != 0, f"Expected fail-closed non-zero exit when WAL checkpoint is busy; got rc={proc.returncode}, stdout={stdout!r}, stderr={stderr!r}"
            assert stderr.strip(), "Expected actionable error message on stderr when migration fails closed"
        finally:
            blocker.rollback()
            blocker.close()

        assert not bak_path.exists(), f"Must not create .pre-v2.bak when WAL checkpoint is busy: {bak_path}"
        conn = sqlite3.connect(str(db_path))
        try:
            meta = dict(conn.execute("SELECT key, value FROM cache_meta;").fetchall())
            assert "schema_ext_ver" not in meta, f"Must not stamp schema_ext_ver on busy fail-closed: {meta}"
            file_cols = {r[1] for r in conn.execute("PRAGMA table_info(file);").fetchall()}
            assert not (EXPECTED_V2_FILE_COLS & file_cols), f"Must not alter file schema on busy fail-closed: {file_cols}"
            tables = {r[0] for r in conn.execute("SELECT name FROM sqlite_master WHERE type='table';").fetchall()}
            assert "trash_item" not in tables and "trash_file" not in tables, tables
        finally:
            conn.close()
    print("PASS T1 busy WAL checkpoint fails closed without stamping schema_ext_ver, altering schema, or writing backup")


def test_backup_failure_fail_closed(binary, v144_binary=None):
    with tempfile.TemporaryDirectory(prefix="kokomi-t1-bakfail-") as tmp:
        home = Path(tmp).resolve()
        state = home / "state"
        fx = _seed_v144_workspace(home, state, v144_binary=v144_binary)
        db_path = fx["db_path"]
        bak_path = state / "tiefsee_filter_cache.sqlite.pre-v2.bak"

        # Place a non-empty directory collision at .pre-v2.bak so POSIX rename fails closed with EISDIR/ENOTEMPTY.
        bak_path.mkdir()
        (bak_path / "blocker").write_text("do-not-overwrite", encoding="utf-8")

        proc = start(binary, home, state)
        stdout, stderr = proc.communicate(timeout=20)
        assert proc.returncode != 0, f"Expected fail-closed non-zero exit when backup fails; got rc={proc.returncode}, stdout={stdout!r}, stderr={stderr!r}"
        assert stderr.strip(), "Expected actionable error message on stderr when backup fails closed"
        assert bak_path.is_dir() and (bak_path / "blocker").exists(), "Collision directory must remain intact"
        assert not list(state.glob("*.pre-v2.bak.tmp*")), "Temp backup files must be cleaned up on failure"

        conn = sqlite3.connect(str(db_path))
        try:
            assert conn.execute("PRAGMA integrity_check;").fetchone()[0] == "ok"
            meta = dict(conn.execute("SELECT key, value FROM cache_meta;").fetchall())
            assert "schema_ext_ver" not in meta, f"Must not stamp schema_ext_ver on backup failure: {meta}"
            file_cols = {r[1] for r in conn.execute("PRAGMA table_info(file);").fetchall()}
            assert not (EXPECTED_V2_FILE_COLS & file_cols), f"Original DB schema must be untouched: {file_cols}"
            tables = {r[0] for r in conn.execute("SELECT name FROM sqlite_master WHERE type='table';").fetchall()}
            assert "trash_item" not in tables and "trash_file" not in tables, tables
            rows = sorted(
                conn.execute("SELECT id, logical_key, rep_file_id, rep_path, source FROM library_image ORDER BY id;").fetchall()
            )
            assert rows == fx["pre_lib_rows"], (rows, fx["pre_lib_rows"])
        finally:
            conn.close()
    print("PASS T1 backup failure fails closed leaving original v1.44 DB completely untouched")


def test_clean_upgrade_and_downgrade_restore(binary, v144_binary=None):
    mode = "real-v1.44-binary" if v144_binary is not None else "self-contained-v1.44"
    with tempfile.TemporaryDirectory(prefix="kokomi-t1-upgrade-") as tmp:
        home = Path(tmp).resolve()
        state = home / "state"
        fx = _seed_v144_workspace(home, state, v144_binary=v144_binary)
        db_path = fx["db_path"]
        bak_path = state / "tiefsee_filter_cache.sqlite.pre-v2.bak"
        log_path = state / "运行日志.log"
        base_log_len = len(log_path.read_text(encoding="utf-8-sig").splitlines()) if log_path.exists() else 0

        with backend(binary, home, state) as (_, url, _):
            st = _wait_idle(url)
            assert st["total"] == 4 and st["stats"]["all"] == 3, st
            q_all = request(url, "/api/query", {"source": "all", "page": 1, "page_size": 50})
            assert q_all["total"] == 3, q_all
            q_star = request(url, "/api/query", {"source": "all", "starred_only": True, "page": 1, "page_size": 50})
            assert q_star["total"] == 1 and q_star["items"][0]["name"] == fx["p_ori"].name, q_star

            new_lines = log_path.read_text(encoding="utf-8-sig").splitlines()[base_log_len:]
            assert not any("[ERROR]" in line for line in new_lines), new_lines
            assert not any("no such column" in line for line in new_lines), new_lines

        # Verify upgraded DB schema, preserved IDs/members/prm_state/dir_snapshot, and WAL-consistent backup.
        assert bak_path.exists() and bak_path.is_file() and bak_path.stat().st_size > 0, bak_path
        conn = sqlite3.connect(str(db_path))
        try:
            assert conn.execute("PRAGMA integrity_check;").fetchone()[0] == "ok"
            meta = dict(conn.execute("SELECT key, value FROM cache_meta;").fetchall())
            assert meta.get("schema_version") == "2", meta
            assert meta.get("schema_ext_ver") == "2", meta
            assert meta.get("wal_probe") == "uncheckpointed_v144_marker", meta

            file_cols = {r[1] for r in conn.execute("PRAGMA table_info(file);").fetchall()}
            payload_cols = {r[1] for r in conn.execute("PRAGMA table_info(file_payload);").fetchall()}
            analysis_cols = {r[1] for r in conn.execute("PRAGMA table_info(file_analysis);").fetchall()}
            libimg_cols = {r[1] for r in conn.execute("PRAGMA table_info(library_image);").fetchall()}
            trash_item_cols = {r[1] for r in conn.execute("PRAGMA table_info(trash_item);").fetchall()}
            trash_file_cols = {r[1] for r in conn.execute("PRAGMA table_info(trash_file);").fetchall()}

            assert EXPECTED_V2_FILE_COLS.issubset(file_cols), file_cols
            assert EXPECTED_V2_PAYLOAD_COLS.issubset(payload_cols), payload_cols
            assert EXPECTED_V2_ANALYSIS_COLS.issubset(analysis_cols), analysis_cols
            assert EXPECTED_V2_LIBIMG_COLS.issubset(libimg_cols), libimg_cols
            assert EXPECTED_V2_TRASH_ITEM_COLS.issubset(trash_item_cols), trash_item_cols
            assert EXPECTED_V2_TRASH_FILE_COLS.issubset(trash_file_cols), trash_file_cols

            indexes = {r[0] for r in conn.execute("SELECT name FROM sqlite_master WHERE type='index';").fetchall()}
            for idx in ("idx_file_dev_ino", "idx_libimg_key_prompt_key", "idx_trash_file_identity", "idx_trash_file_trash_state"):
                assert idx in indexes, f"Missing expected v2 index {idx}: {sorted(indexes)}"

            post_lib_rows = sorted(
                conn.execute("SELECT id, logical_key, rep_file_id, rep_path, source FROM library_image ORDER BY id;").fetchall()
            )
            assert post_lib_rows == fx["pre_lib_rows"], (post_lib_rows, fx["pre_lib_rows"])
            assert conn.execute("SELECT COUNT(*) FROM library_image_member;").fetchone()[0] == 4
            assert conn.execute("SELECT COUNT(*) FROM file_analysis WHERE prm_state = 1;").fetchone()[0] >= 1

            # Insert a synthetic Trash entry into the upgraded DB to prove downgrade isolation keeps it intact aside.
            conn.execute(
                """INSERT INTO trash_item(rec_id, display_path, qq_media_key, account_id, is_group, trashed_at_ms, expires_at_ms, status, snapshot_json)
                   VALUES (501, ?, ?, '', 0, 1000, 86401000, 'active', '{}');""",
                (str(fx["p_ori"]), fx["md5_nai"]),
            )
            conn.commit()
        finally:
            conn.close()

        # Verify pre-v2 backup is WAL-consistent (contains the uncheckpointed WAL probe!) and strictly pre-v2.
        bak_conn = sqlite3.connect(f"file:{bak_path}?mode=ro&immutable=1", uri=True)
        try:
            assert bak_conn.execute("PRAGMA integrity_check;").fetchone()[0] == "ok"
            bak_meta = dict(bak_conn.execute("SELECT key, value FROM cache_meta;").fetchall())
            assert bak_meta.get("wal_probe") == "uncheckpointed_v144_marker", bak_meta
            assert "schema_ext_ver" not in bak_meta, bak_meta
            bak_tables = {r[0] for r in bak_conn.execute("SELECT name FROM sqlite_master WHERE type='table';").fetchall()}
            assert "trash_item" not in bak_tables and "trash_file" not in bak_tables, bak_tables
            bak_lib_rows = sorted(
                bak_conn.execute("SELECT id, logical_key, rep_file_id, rep_path, source FROM library_image ORDER BY id;").fetchall()
            )
            assert bak_lib_rows == fx["pre_lib_rows"], (bak_lib_rows, fx["pre_lib_rows"])
        finally:
            bak_conn.close()

        # Verify supported downgrade procedure: move v2 DB (+ -wal/-shm) aside and restore .pre-v2.bak.
        aside_dir = state / "v2-preserved"
        aside_dir.mkdir()
        for suffix in ("", "-wal", "-shm"):
            src = Path(str(db_path) + suffix)
            if src.exists():
                shutil.move(str(src), str(aside_dir / src.name))
        shutil.copy2(str(bak_path), str(db_path))

        restored_conn = sqlite3.connect(str(db_path))
        try:
            assert restored_conn.execute("PRAGMA integrity_check;").fetchone()[0] == "ok"
            rmeta = dict(restored_conn.execute("SELECT key, value FROM cache_meta;").fetchall())
            assert "schema_ext_ver" not in rmeta and rmeta.get("wal_probe") == "uncheckpointed_v144_marker", rmeta
            rtables = {r[0] for r in restored_conn.execute("SELECT name FROM sqlite_master WHERE type='table';").fetchall()}
            assert "trash_item" not in rtables and "trash_file" not in rtables, rtables
            rrows = sorted(
                restored_conn.execute("SELECT id, logical_key, rep_file_id, rep_path, source FROM library_image ORDER BY id;").fetchall()
            )
            assert rrows == fx["pre_lib_rows"], (rrows, fx["pre_lib_rows"])
        finally:
            restored_conn.close()

        # Verify moved-aside v2 DB still holds its v2 schema & trash row intact and isolated.
        aside_conn = sqlite3.connect(f"file:{aside_dir / db_path.name}?mode=ro&immutable=1", uri=True)
        try:
            assert aside_conn.execute("SELECT COUNT(*) FROM trash_item;").fetchone()[0] == 1
        finally:
            aside_conn.close()

        # If real v1.44 binary was provided, also verify it cleanly opens the restored pre-v2 DB!
        if v144_binary is not None:
            with _legacy_v144_backend(v144_binary, home, state) as (_, url_down, _):
                st_down = _wait_idle(url_down)
                assert st_down["total"] == 4 and st_down["stats"]["all"] == 3, st_down
                q_down = request(url_down, "/api/query", {"source": "all", "starred_only": True})
                assert q_down["total"] == 1 and q_down["items"][0]["name"] == fx["p_ori"].name, q_down
    print(f"PASS T1 clean v1.44->v2.0 upgrade, zero [ERROR] logs, and isolated .pre-v2.bak downgrade restore ({mode})")


def test_fresh_db_no_backup_and_schema_ext_ver_2(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-t1-fresh-") as tmp:
        home = Path(tmp).resolve()
        state = home / "state"
        with backend(binary, home, state) as (_, url, _):
            assert request(url, "/api/health")["pid"] > 0
        db_path = state / "tiefsee_filter_cache.sqlite"
        bak_path = state / "tiefsee_filter_cache.sqlite.pre-v2.bak"
        assert db_path.exists(), db_path
        assert not bak_path.exists(), "Brand-new empty DB must NOT create .pre-v2.bak"
        conn = sqlite3.connect(str(db_path))
        try:
            meta = dict(conn.execute("SELECT key, value FROM cache_meta;").fetchall())
            assert meta.get("schema_version") == "2" and meta.get("schema_ext_ver") == "2", meta
            tables = {r[0] for r in conn.execute("SELECT name FROM sqlite_master WHERE type='table';").fetchall()}
            assert {"trash_item", "trash_file"}.issubset(tables), tables
        finally:
            conn.close()
    print("PASS T1 brand-new empty DB initializes full v2 schema with schema_ext_ver=2 and no .pre-v2.bak")


def _save_png_exact_size(path, chunks, target_size=None, color=(120, 160, 210), size=(64, 64)):
    """Save a PNG with metadata chunks; if target_size is given, pad a harmless PNG comment chunk to hit exact byte length."""
    base_chunks = dict(chunks or {})
    if target_size is None:
        _save_png(path, base_chunks, color=color, size=size)
        return path.stat().st_size
    # First measure overhead with a 0-length pad chunk so we know exact remaining bytes needed.
    base_chunks["Pad"] = ""
    _save_png(path, base_chunks, color=color, size=size)
    base_len = path.stat().st_size
    diff = target_size - base_len
    assert diff >= 0, f"Cannot pad PNG from {base_len} down to {target_size}"
    base_chunks["Pad"] = "x" * diff
    _save_png(path, base_chunks, color=color, size=size)
    assert path.stat().st_size == target_size, (path.stat().st_size, target_size)
    return target_size


def test_posix_file_identity_and_monotonic_row_rev(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-t1-identity-") as tmp:
        home = Path(tmp).resolve()
        lib = home / "lib"
        state = home / "state"
        lib.mkdir()
        state.mkdir()

        p_a = lib / "a.png"
        p_b = lib / "b.png"
        _save_png_exact_size(
            p_a,
            {"Software": "NovelAI", "Source": "NovelAI Diffusion V5", "Description": "alpha_prompt_1111", "Pad": "x" * 200},
            color=(90, 130, 200),
        )
        size_a = p_a.stat().st_size
        _save_png_exact_size(
            p_b,
            {"Software": "NovelAI", "Source": "NovelAI Diffusion V5", "Description": "watch_orig_1111", "Pad": "x" * 200},
            color=(140, 110, 180),
        )
        size_b = p_b.stat().st_size

        (state / "tiefsee_filter_config.json").write_text(
            json.dumps(
                {
                    "auto_check_update": False,
                    "auto_sync_qce": False,
                    "ai_only": False,
                    "sim_index": False,
                    "auto_watch_images": False,
                    "fast_alpha_only": True,
                }
            ),
            encoding="utf-8",
        )
        db_path = state / "tiefsee_filter_cache.sqlite"

        # 1) Initial scan populates exact POSIX st_dev/st_ino and row_rev = 1.
        with backend(binary, home, state) as (_, url, _):
            res = request(url, "/api/scan", {"folder": str(lib), "recursive": True, "ai_only": False, "wait": True})
            assert res.get("ok"), res
            _wait_idle(url)

        st_a1 = os.lstat(p_a)
        st_b1 = os.lstat(p_b)
        conn = sqlite3.connect(str(db_path))
        try:
            row_a1 = conn.execute("SELECT st_dev, st_ino, row_rev, model_ver FROM file WHERE path = ?;", (str(p_a),)).fetchone()
            row_b1 = conn.execute("SELECT st_dev, st_ino, row_rev, model_ver FROM file WHERE path = ?;", (str(p_b),)).fetchone()
        finally:
            conn.close()
        assert row_a1 is not None and row_a1[0] > 0 and row_a1[0] == st_a1.st_dev and row_a1[1] == st_a1.st_ino and row_a1[2] == 1, (row_a1, st_a1)
        assert row_b1 is not None and row_b1[0] > 0 and row_b1[0] == st_b1.st_dev and row_b1[1] == st_b1.st_ino and row_b1[2] == 1, (row_b1, st_b1)

        # 2) Replace a.png at the EXACT same path with a NEW inode while preserving EXACT size AND mtime!
        tmp_a = home / "replace_a.tmp"
        _save_png_exact_size(
            tmp_a,
            {"Software": "NovelAI", "Source": "NovelAI Diffusion V5", "Description": "bravo_prompt_2222"},
            target_size=size_a,
            color=(90, 130, 200),
        )
        os.utime(tmp_a, ns=(st_a1.st_atime_ns, st_a1.st_mtime_ns))
        os.replace(tmp_a, p_a)
        st_a2 = os.lstat(p_a)
        assert st_a2.st_ino != st_a1.st_ino, "Replacement file must have a new inode"
        assert st_a2.st_size == st_a1.st_size and _mtime_ticks(p_a) == _mtime_ticks(p_a) and st_a2.st_mtime_ns == st_a1.st_mtime_ns

        with backend(binary, home, state) as (_, url, _):
            _wait_idle(url)
            q = request(url, "/api/query", {"source": "all"})
            rec_a = next(it for it in q["items"] if it["name"] == "a.png")
            det_a = request(url, f"/api/prompt_detail?id={rec_a['id']}")
            assert "bravo_prompt_2222" in det_a.get("positive", ""), det_a

        conn = sqlite3.connect(str(db_path))
        try:
            row_a2 = conn.execute("SELECT st_dev, st_ino, row_rev FROM file WHERE path = ?;", (str(p_a),)).fetchone()
        finally:
            conn.close()
        assert row_a2[0] == st_a2.st_dev and row_a2[1] == st_a2.st_ino and row_a2[2] > row_a1[2], (row_a2, row_a1, st_a2)

        # 3) Live watcher same-path replacement with preserved size AND mtime also updates st_ino and increments row_rev.
        cfg = json.loads((state / "tiefsee_filter_config.json").read_text(encoding="utf-8-sig"))
        cfg["auto_watch_images"] = True
        (state / "tiefsee_filter_config.json").write_text(json.dumps(cfg), encoding="utf-8")

        with backend(binary, home, state) as (_, url, _):
            _wait_idle(url)
            tmp_b = home / "replace_b.tmp"
            _save_png_exact_size(
                tmp_b,
                {"Software": "NovelAI", "Source": "NovelAI Diffusion V5", "Description": "watch_swap_2222"},
                target_size=size_b,
                color=(140, 110, 180),
            )
            os.utime(tmp_b, ns=(st_b1.st_atime_ns, st_b1.st_mtime_ns))
            os.replace(tmp_b, p_b)
            st_b2 = os.lstat(p_b)
            assert st_b2.st_ino != st_b1.st_ino and st_b2.st_size == st_b1.st_size and st_b2.st_mtime_ns == st_b1.st_mtime_ns

            def watcher_updated():
                c = sqlite3.connect(str(db_path))
                try:
                    r = c.execute("SELECT st_dev, st_ino, row_rev FROM file WHERE path = ?;", (str(p_b),)).fetchone()
                    return r if r and r[1] == st_b2.st_ino and r[2] > row_b1[2] else None
                finally:
                    c.close()

            row_b2 = wait_for(watcher_updated, seconds=15)
            assert row_b2[0] == st_b2.st_dev and row_b2[1] == st_b2.st_ino and row_b2[2] > row_b1[2], (row_b2, row_b1, st_b2)
            q = request(url, "/api/query", {"source": "all"})
            rec_b = next(it for it in q["items"] if it["name"] == "b.png")
            det_b = request(url, f"/api/prompt_detail?id={rec_b['id']}")
            assert "watch_swap_2222" in det_b.get("positive", ""), det_b

        # 4) Metadata-only refresh (lower model_ver without touching file on disk) keeps (st_dev, st_ino) stable and increments row_rev.
        conn = sqlite3.connect(str(db_path))
        try:
            conn.execute("UPDATE file SET model_ver = 1 WHERE path = ?;", (str(p_a),))
            conn.commit()
            before_meta = conn.execute("SELECT st_dev, st_ino, row_rev FROM file WHERE path = ?;", (str(p_a),)).fetchone()
        finally:
            conn.close()

        cfg["auto_watch_images"] = False
        (state / "tiefsee_filter_config.json").write_text(json.dumps(cfg), encoding="utf-8")
        with backend(binary, home, state) as (_, url, _):
            _wait_idle(url)

        conn = sqlite3.connect(str(db_path))
        try:
            after_meta = conn.execute("SELECT st_dev, st_ino, row_rev, model_ver FROM file WHERE path = ?;", (str(p_a),)).fetchone()
        finally:
            conn.close()
        assert after_meta[0] == before_meta[0] and after_meta[1] == before_meta[1], (after_meta, before_meta)
        assert after_meta[2] > before_meta[2], f"Expected monotonic row_rev increment on metadata-only refresh: {before_meta} -> {after_meta}"
        assert after_meta[3] >= 3, after_meta
    print("PASS T1 POSIX st_dev/st_ino capture, preserved-mtime/size replacement detection (reconcile + watcher), and monotonic row_rev")


def test_dir_snapshot_decoupling_stale_ai_and_telemetry(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-t1-snap-stale-") as tmp:
        home = Path(tmp).resolve()
        cur_ym = datetime.now().strftime("%Y-%m")
        hist_ym = "2024-05" if cur_ym == "2025-05" else "2025-05"
        pic = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ/nt_qq_stale/nt_data/Pic"
        hist_ori = pic / hist_ym / "Ori"
        hist_ori.mkdir(parents=True)

        p_nai1 = hist_ori / "bbbb1111bbbb2222cccc3333dddd0001.png"
        p_nai2 = hist_ori / "bbbb1111bbbb2222cccc3333dddd0002.png"
        p_comfy = hist_ori / "bbbb1111bbbb2222cccc3333dddd0003.png"
        p_other = hist_ori / "bbbb1111bbbb2222cccc3333dddd0004.png"
        p_nones = [hist_ori / f"bbbb1111bbbb2222cccc3333dddd001{i}.png" for i in range(4)]

        _save_png(p_nai1, {"Software": "NovelAI", "Source": "NovelAI Diffusion V5", "Description": "nai stale one"}, color=(70, 120, 200))
        _save_png(p_nai2, {"Software": "NovelAI", "Source": "NovelAI Diffusion V5", "Description": "nai stale two"}, color=(80, 130, 210))
        _save_png(
            p_comfy,
            {
                "prompt": json.dumps(
                    {
                        "1": {"class_type": "CheckpointLoaderSimple", "inputs": {"ckpt_name": "fresh_comfy.safetensors"}},
                        "2": {"class_type": "CLIPTextEncode", "inputs": {"text": "comfy fresh", "clip": ["1", 1]}},
                        "3": {"class_type": "KSampler", "inputs": {"model": ["1", 0], "positive": ["2", 0], "steps": 20, "cfg": 7, "seed": 1}},
                    }
                )
            },
            color=(60, 170, 100),
        )
        _save_png(
            p_other,
            {"parameters": "other ai stale prompt\nNegative prompt: bad\nSteps: 20, Sampler: Euler, CFG scale: 7, Seed: 42, Size: 64x64, Model: custom_sdxl"},
            color=(170, 90, 150),
        )
        for idx, pn in enumerate(p_nones):
            _save_png(pn, None, color=(100 + idx * 10, 100, 100))

        old_ts = time.time() - 72 * 3600
        for f in (p_nai1, p_nai2, p_comfy, p_other, *p_nones):
            os.utime(f, (old_ts, old_ts))
        os.utime(hist_ori, (old_ts, old_ts))

        state = home / "state"
        state.mkdir()
        (state / "tiefsee_filter_config.json").write_text(
            json.dumps(
                {
                    "auto_check_update": False,
                    "auto_sync_qce": False,
                    "ai_only": False,
                    "sim_index": False,
                    "auto_watch_images": False,
                    "fast_alpha_only": True,
                }
            ),
            encoding="utf-8",
        )
        db_path = state / "tiefsee_filter_cache.sqlite"
        log_path = state / "运行日志.log"

        # 1) Initial scan populates dir_snapshot (8 files)
        with backend(binary, home, state) as (_, url, _):
            res = request(
                url,
                "/api/scan",
                {"folder": str(pic), "kind": "qq_single", "recursive": True, "ai_only": False, "fast_alpha": True, "wait": True},
            )
            assert res.get("ok"), res
            st_init = _wait_idle(url)
            assert st_init["total"] == 8, st_init

        # 2) Warm restart of unchanged dirs: files_opened == 0, none_files_opened == 0, full_reproject_count == 0, skipped_dirs == 1
        log_off = len(log_path.read_text(encoding="utf-8-sig"))
        with backend(binary, home, state) as (_, url, _):
            st_warm = _wait_idle(url)
            tel_warm = st_warm.get("reconcile_telemetry")
            assert isinstance(tel_warm, dict), f"Missing reconcile_telemetry in /api/scan_status: {st_warm}"
            for key in ("first_queryable_ms", "stat_count", "files_opened", "none_files_opened", "full_reproject_count", "reconcile_ms"):
                assert key in tel_warm, f"Missing telemetry field {key}: {tel_warm}"
            assert tel_warm["first_queryable_ms"] >= 0 and tel_warm["reconcile_ms"] >= 0, tel_warm
            assert tel_warm["files_opened"] == 0, tel_warm
            assert tel_warm["none_files_opened"] == 0, tel_warm
            assert tel_warm["full_reproject_count"] == 0, tel_warm
            assert tel_warm.get("skipped_dirs", 0) == 1, tel_warm
            assert tel_warm["stat_count"] < 8, f"Expected dir_snapshot skip to avoid per-file stat sweep: {tel_warm}"

        warm_chunk = log_path.read_text(encoding="utf-8-sig")[log_off:]
        warm_lines = [ln for ln in warm_chunk.splitlines() if "后台对账完成 " in ln]
        assert warm_lines, warm_chunk
        for token in ("first_queryable_ms=", "stat_count=", "files_opened=0", "none_files_opened=0", "full_reproject_count=0", "reconcile_ms=", "skippedDirs=1"):
            assert token in warm_lines[-1], (token, warm_lines[-1])

        # 3) Simulate model_ver bump on unchanged dir_snapshot dir:
        #    dir_snapshot.model_ver = 1, 2 NovelAI + 1 Other-AI at model_ver = 1 (stale),
        #    1 ComfyUI at model_ver = 3 (fresh), 4 none rows (3 at cache_ver=11, 1 at rechecked cache_ver=21).
        conn = sqlite3.connect(str(db_path))
        try:
            conn.execute("UPDATE dir_snapshot SET model_ver = 1 WHERE dir_path = ?;", (str(hist_ori),))
            conn.execute("UPDATE file SET model_ver = 1 WHERE path IN (?, ?, ?);", (str(p_nai1), str(p_nai2), str(p_other)))
            conn.execute("UPDATE file SET cache_ver = 21, model_ver = 1 WHERE path = ?;", (str(p_nones[0]),))
            conn.execute("UPDATE file SET cache_ver = 11, model_ver = 1 WHERE path IN (?, ?, ?);", (str(p_nones[1]), str(p_nones[2]), str(p_nones[3])))
            conn.commit()
            before_rows = {
                r[0]: r[1:]
                for r in conn.execute("SELECT path, st_dev, st_ino, row_rev, model_ver, source FROM file;").fetchall()
            }
        finally:
            conn.close()

        log_off = len(log_path.read_text(encoding="utf-8-sig"))
        with backend(binary, home, state) as (_, url, _):
            st_upg = _wait_idle(url)
            tel_upg = st_upg.get("reconcile_telemetry")
            assert isinstance(tel_upg, dict), st_upg
            assert tel_upg.get("skipped_dirs", 0) == 1, f"Unchanged dir must still hit dir_snapshot on model_ver bump: {tel_upg}"
            assert tel_upg["none_files_opened"] == 0, f"Must never open none files during upgrade reconcile: {tel_upg}"
            assert tel_upg["files_opened"] == 3, f"Must open ONLY the 3 stale AI files (2 NAI + 1 Other): {tel_upg}"
            assert tel_upg["full_reproject_count"] == 0, f"Expected targeted logical-key reprojection without full rebuild: {tel_upg}"

        upg_chunk = log_path.read_text(encoding="utf-8-sig")[log_off:]
        assert "[ERROR]" not in upg_chunk, upg_chunk
        upg_lines = [ln for ln in upg_chunk.splitlines() if "后台对账完成 " in ln]
        assert upg_lines and "files_opened=3" in upg_lines[-1] and "none_files_opened=0" in upg_lines[-1] and "full_reproject_count=0" in upg_lines[-1], upg_lines

        conn = sqlite3.connect(str(db_path))
        try:
            after_rows = {
                r[0]: r[1:]
                for r in conn.execute("SELECT path, st_dev, st_ino, row_rev, model_ver, source FROM file;").fetchall()
            }
            snap_cnt = conn.execute("SELECT COUNT(*) FROM dir_snapshot WHERE dir_path = ?;", (str(hist_ori),)).fetchone()[0]
        finally:
            conn.close()

        assert snap_cnt == 1, "dir_snapshot must be preserved after in-place stale AI refresh"
        for sp in (str(p_nai1), str(p_nai2), str(p_other)):
            assert after_rows[sp][0] == before_rows[sp][0] and after_rows[sp][1] == before_rows[sp][1], (sp, before_rows[sp], after_rows[sp])
            assert after_rows[sp][2] > before_rows[sp][2], f"Expected row_rev increment on stale AI refresh for {sp}"
            assert after_rows[sp][3] >= 3, (sp, after_rows[sp])
        for untouched in (str(p_comfy), *(str(pn) for pn in p_nones)):
            assert after_rows[untouched][2] == before_rows[untouched][2], f"Fresh ComfyUI and none rows must not be re-parsed: {untouched}"

        # 4) Subsequent warm restart confirms dir_snapshot still hits with 0 files opened and 0 full reprojects.
        with backend(binary, home, state) as (_, url, _):
            st_warm2 = _wait_idle(url)
            tel_warm2 = st_warm2["reconcile_telemetry"]
            assert tel_warm2.get("skipped_dirs", 0) == 1 and tel_warm2["files_opened"] == 0 and tel_warm2["none_files_opened"] == 0 and tel_warm2["full_reproject_count"] == 0, tel_warm2

    print("PASS T1 dir_snapshot decoupling, targeted stale-AI selection (none_files_opened=0, full_reproject_count=0), and phase-separated telemetry")


def main():
    args = sys.argv[1:]
    binary = Path(args[0]).resolve()
    v144_binary = None
    if "--v144-binary" in args:
        idx = args.index("--v144-binary")
        v144_binary = Path(args[idx + 1]).resolve()

    test_fresh_db_no_backup_and_schema_ext_ver_2(binary)
    test_busy_checkpoint_fail_closed(binary, v144_binary=v144_binary)
    test_backup_failure_fail_closed(binary, v144_binary=v144_binary)
    test_clean_upgrade_and_downgrade_restore(binary, v144_binary=v144_binary)
    test_posix_file_identity_and_monotonic_row_rev(binary)
    test_dir_snapshot_decoupling_stale_ai_and_telemetry(binary)


if __name__ == "__main__":
    main()
