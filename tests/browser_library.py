"""Launch the library-state regression in an isolated Chrome profile."""
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile

from host import backend, request, wait_for
from images import picture, scan
from library import make_libraries, png
from qq import FULL_DISK_ACCESS_PANE, qq_discovery_backend, qq_pic, unreadable_qq_directory


def test_qq_privacy(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-qq-browser-") as temp:
        home = Path(temp).resolve()
        qq_pic(home).mkdir(parents=True)
        container = home / "Library/Containers/com.tencent.qq"
        with unreadable_qq_directory(home, container), qq_discovery_backend(binary, home) as (url, data):
            subprocess.run(["node", str(Path(__file__).with_name("library-browser.mjs")),
                            url, str(home), "--qq-privacy"], timeout=45, check=True,
                           env={**os.environ, "HOME": str(home)})
            handoff = data / "verify-qq-settings.txt"
            wait_for(handoff.is_file)
            assert handoff.read_text(encoding="utf-8-sig") == FULL_DISK_ACCESS_PANE
            print("PASS browser Settings click passes the Full Disk Access pane to the macOS opener")


def test(binary):
    if os.environ.get("KOKOMI_SKIP_BROWSER") == "1":
        print("SKIP library-state browser check (no local Chromium executable)")
        return
    with tempfile.TemporaryDirectory(prefix="kokomi-library-browser-") as temp:
        home = Path(temp).resolve()
        a, b, _ = make_libraries(home)
        scroll_lib = home / "滚动库"
        scroll_lib.mkdir()
        plain_bytes = (b / "plain.png").read_bytes()
        for i in range(36):
            (scroll_lib / f"scroll-{i:02d}.png").write_bytes(plain_bytes)
        with backend(binary, home, home / "state") as (_, url, _):
            scan(url, b)
            scan(url, a)
            subprocess.run(["node", str(Path(__file__).with_name("library-browser.mjs")),
                            url, str(home), str(scroll_lib), str(b / "plain.png")], timeout=75, check=True)


def test_multi_account_browser(binary):
    if os.environ.get("KOKOMI_SKIP_BROWSER") == "1":
        print("SKIP multi-account browser check (no local Chromium executable)")
        return
    with tempfile.TemporaryDirectory(prefix="kokomi-multi-browser-") as temp:
        home = Path(temp).resolve()
        qq_base = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ"
        pic_a = qq_base / "nt_qq_acctaaaa111122223333/nt_data/Pic"
        pic_b = qq_base / "nt_qq_bbbb444455556666/nt_data/Pic"
        (pic_a / "2026-08/Ori").mkdir(parents=True)
        (pic_a / "2026-08/Thumb").mkdir(parents=True)
        (pic_b / "2026-09/Ori").mkdir(parents=True)

        shared_md5 = "c3333333333333333333333333333333"
        png(pic_a / "2026-08/Ori/a1111111111111111111111111111111.png", {"Software": "NovelAI", "Description": "alpha"})
        png(pic_a / f"2026-08/Thumb/{shared_md5}_720.png", {})
        png(pic_b / f"2026-09/Ori/{shared_md5}.png", {"Software": "NovelAI", "Description": "shared ori"})
        png(pic_b / "2026-09/Ori/b2222222222222222222222222222222.png", {"Software": "NovelAI", "Description": "beta"})

        single = home / "单文件夹"
        single.mkdir()
        png(single / "single_only.png", {"Software": "NovelAI", "Description": "single folder image"})

        data = home / "state"
        with backend(binary, home, data) as (_, url, _):
            assert scan(url, single)
            # Clear last_folder so first-run guide appears or scan triggers from UI, while keeping single in folder_favs
            subprocess.run(["node", str(Path(__file__).with_name("library-browser.mjs")),
                            url, str(home), "--multi-account", str(single)], timeout=75, check=True)


def test_per_library_filters(binary):
    if os.environ.get("KOKOMI_SKIP_BROWSER") == "1":
        print("SKIP per-library filter retention check (no local Chromium executable)")
        return
    from datetime import datetime, timedelta
    with tempfile.TemporaryDirectory(prefix="kokomi-lib-filters-") as temp:
        home = Path(temp).resolve()
        qq_base = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ"
        now = datetime.now()
        # Use a safe day inside current month or previous month; if day < 12, use now for recent and 12 days ago in prev month?
        # Wait: Ori/Thumb inside a YYYY-MM folder resolves display_time using YYYY-MM + day from file mtime (clamped to month).
        # To ensure 'dateFilter=2' (last 3 days) reliably separates today from >10 days ago regardless of day-of-month,
        # place today's files in current YYYY-MM and old file in a past YYYY-MM folder!
        cur_month = now.strftime("%Y-%m")
        old_month = (now.replace(day=1) - timedelta(days=35)).strftime("%Y-%m")
        pic_a = qq_base / "nt_qq_testacct01/nt_data/Pic"
        pic_b = qq_base / "nt_qq_testacct02/nt_data/Pic"
        (pic_a / cur_month / "Ori").mkdir(parents=True)
        (pic_a / cur_month / "Thumb").mkdir(parents=True)
        (pic_a / old_month / "Ori").mkdir(parents=True)
        (pic_b / cur_month / "Ori").mkdir(parents=True)
        (pic_b / cur_month / "Thumb").mkdir(parents=True)

        a1 = pic_a / cur_month / "Ori/a1111111111111111111111111111111.png"
        a2 = pic_a / cur_month / "Ori/a2222222222222222222222222222222.png"
        a3 = pic_a / old_month / "Ori/a3333333333333333333333333333333.png"
        a4 = pic_a / cur_month / "Thumb/a4444444444444444444444444444444_720.png"
        png(a1, {"Software": "NovelAI", "Description": "alpha one"})
        png(a2, {"Software": "NovelAI", "Description": "alpha two", "Unused": "x" * 200})
        png(a3, {"Software": "NovelAI", "Description": "alpha old", "Unused": "x" * 400})
        png(a4, {"Software": "NovelAI", "Description": "alpha thumb"})

        b1 = pic_b / cur_month / "Ori/b1111111111111111111111111111111.png"
        b2 = pic_b / cur_month / "Thumb/b2222222222222222222222222222222_720.png"
        png(b1, {"Software": "NovelAI", "Description": "beta ori"})
        png(b2, {"Software": "NovelAI", "Description": "beta thumb"})

        now_ts = now.timestamp()
        old_ts = (now - timedelta(days=40)).timestamp()
        for p in (a1, a2, a4, b1, b2):
            os.utime(p, (now_ts, now_ts))
        os.utime(a3, (old_ts, old_ts))

        data = home / "state"
        with backend(binary, home, data) as (_, url, _):
            assert scan(url, pic_b)
            recs_a = scan(url, pic_a)
            assert request(url, "/api/star", {"ids": [
                recs_a["a1111111111111111111111111111111.png"]["id"],
                recs_a["a2222222222222222222222222222222.png"]["id"],
                recs_a["a3333333333333333333333333333333.png"]["id"],
            ]})["ok"]
            subprocess.run(["node", str(Path(__file__).with_name("library-browser.mjs")),
                            url, str(home), "--per-library-filters", str(pic_a.resolve()), str(pic_b.resolve())],
                           timeout=75, check=True)


def test_return_position(binary):
    if os.environ.get("KOKOMI_SKIP_BROWSER") == "1":
        print("SKIP filter-return position check (no local Chromium executable)")
        return
    import hashlib
    from datetime import datetime, timedelta
    from PIL import Image
    from PIL.PngImagePlugin import PngInfo
    with tempfile.TemporaryDirectory(prefix="kokomi-return-pos-") as temp:
        home = Path(temp).resolve()
        qq_base = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ"
        pic = qq_base / "nt_qq_testacct03/nt_data/Pic"
        other_lib = home / "辅助切换库"
        other_lib.mkdir(parents=True)
        png(other_lib / "other.png", {"Software": "NovelAI", "Description": "other"})

        now = datetime.now()
        cur_month = now.strftime("%Y-%m")
        ori_dir = pic / cur_month / "Ori"
        ori_dir.mkdir(parents=True)

        # Create 60 images with varied aspect ratios for masonry + distinct models + QCE sender/group metadata
        qce_dir = home / "qce_exports"
        qce_dir.mkdir()
        msgs_g1 = []
        msgs_g2 = []
        base_pic = picture()
        base_ts = (now - timedelta(hours=30)).timestamp()

        for i in range(60):
            md5 = hashlib.md5(f"retpos-{i}".encode()).hexdigest()
            img_path = ori_dir / f"{md5}.png"
            w, h = (260, 260) if i % 3 == 0 else ((260, 380) if i % 3 == 1 else (360, 240))
            if i in (21, 22):
                # Visually identical content for similarity search test
                im = base_pic.resize((256, 256))
            else:
                im = Image.new("RGB", (w, h), ((i * 37) % 255, (i * 73) % 255, (i * 113) % 255))
            info = PngInfo()
            src_model = "nai-diffusion-4-5-full" if i % 2 == 0 else "nai-diffusion-3"
            meta = {"Software": "NovelAI", "Source": src_model, "Description": f"prompt_{i}", "Comment": json.dumps({"prompt": f"prompt_{i}"})}
            for k, v in meta.items():
                info.add_itxt(k, v)
            im.save(img_path, pnginfo=info)
            ts = base_ts + i * 60  # newest is i=59 (index 0); i=21 is index 38 (row 4 of Page 2 when pageSize=24, cols=3)
            os.utime(img_path, (ts, ts))
            msg_ts = int(ts)
            if i < 40:
                msgs_g1.append({
                    "id": f"m1-{i}", "timestamp": msg_ts,
                    "sender": {"uin": "900000001", "nickname": "SenderA"},
                    "content": {"elements": [{"type": "image", "data": {"md5": md5, "filename": f"{md5}.png"}}]}
                })
            else:
                msgs_g2.append({
                    "id": f"m2-{i}", "timestamp": msg_ts,
                    "sender": {"uin": "900000002", "nickname": "SenderB"},
                    "content": {"elements": [{"type": "image", "data": {"md5": md5, "filename": f"{md5}.png"}}]}
                })

        (qce_dir / "g1.json").write_text(json.dumps({
            "chatInfo": {"type": "group", "peerUid": "800000001", "name": "GroupAlpha"},
            "messages": msgs_g1
        }), encoding="utf-8")
        (qce_dir / "g2.json").write_text(json.dumps({
            "chatInfo": {"type": "group", "peerUid": "800000002", "name": "GroupBeta"},
            "messages": msgs_g2
        }), encoding="utf-8")
        qce_old_ts = (now - timedelta(seconds=15)).timestamp()
        os.utime(qce_dir / "g1.json", (qce_old_ts, qce_old_ts))
        os.utime(qce_dir / "g2.json", (qce_old_ts, qce_old_ts))

        # Stage 25 newer images for live background insertion test
        staged_dir = home / "staged_new"
        staged_dir.mkdir()
        for j in range(25):
            md5 = hashlib.md5(f"staged-{j}".encode()).hexdigest()
            p = staged_dir / f"{md5}.png"
            png(p, {"Software": "NovelAI", "Source": "nai-diffusion-4-5-full", "Description": f"staged_{j}"})
            future_ts = (now + timedelta(minutes=10 + j)).timestamp()
            os.utime(p, (future_ts, future_ts))

        data = home / "state"
        data.mkdir()
        (data / "tiefsee_filter_config.json").write_text(json.dumps({
            "auto_check_update": False, "auto_sync_qce": False, "qce_export_dir": str(qce_dir),
            "page_size": 24, "sim_index": True
        }))
        with backend(binary, home, data) as (_, url, _):
            sync_res = request(url, "/api/sync_qce_now", {})
            assert sync_res.get("files") == 2, sync_res
            assert request(url, "/api/sync_health")["images"] == 60
            scan(url, other_lib)
            scan(url, pic)
            # The fresh v2 default must show the whole drill fixture before Chrome starts.
            visible = request(url, "/api/query", {"source": "meta", "page_size": 60})
            assert visible["total"] == len(visible["items"]) == 60, visible["total"]
            # Wait for similarity hashes so startSimilar returns results
            wait_for(lambda: (st := request(url, "/api/scan_status")) and st.get("sim_total", 0) >= 60 and st.get("sim_done", 0) >= 60, seconds=25)
            target_md5 = hashlib.md5(b"retpos-21").hexdigest()
            subprocess.run(["node", str(Path(__file__).with_name("library-browser.mjs")),
                            url, str(home), "--return-position", str(ori_dir), f"{target_md5}.png", str(staged_dir), str(other_lib.resolve())],
                           timeout=110, check=True)


def test_option_a_ui(binary):
    if os.environ.get("KOKOMI_SKIP_BROWSER") == "1":
        print("SKIP Option A Chrome check (no local Chromium executable)")
        return
    from PIL import Image
    from images import scramble_square, stealth
    with tempfile.TemporaryDirectory(prefix="kokomi-option-a-ui-") as temp:
        home = Path(temp).resolve()
        lib = home / "option_a_lib"
        lib.mkdir()
        sprite = picture()
        alpha = stealth(sprite, True)
        alpha.save(lib / "ai_card.png", compress_level=0)
        sprite.save(lib / "plain_card.png", compress_level=0)
        scramble_square(alpha).save(lib / "tomato_card.png", compress_level=0)
        g1 = Image.new("RGB", (64, 64), (240, 50, 50))
        g2 = Image.new("RGB", (64, 64), (50, 50, 240))
        g1.save(lib / "anim_card.gif", format="GIF", save_all=True, append_images=[g2], duration=100, loop=0)

        data = home / "state"
        data.mkdir()
        (data / "tiefsee_filter_config.json").write_text(json.dumps({
            "auto_check_update": False, "auto_sync_qce": False, "ai_only": True,
            "last_folder": str(lib), "last_recursive": True, "last_stealth": True,
            "fast_alpha_only": True, "dedupe_ori_thumb": True,
        }))
        with backend(binary, home, data) as (_, url, _):
            wait_for(lambda: (st := request(url, "/api/scan_status")) and st.get("folder") and not st["scanning"] and not st.get("reconciling"))
            wait_for(lambda: (st := request(url, "/api/scan_status")).get("anim_total", 0) >= 4 and st.get("anim_done") == st.get("anim_total") and not st.get("anim_running"), seconds=15)
            wait_for(lambda: (st := request(url, "/api/scan_status")).get("tomato_count", 0) >= 1 and not st.get("tomato_running"), seconds=15)
            subprocess.run(["node", str(Path(__file__).with_name("library-browser.mjs")),
                            url, str(home), "--option-a-ui"], timeout=60, check=True)


def test_t4_multi_qq_ui(binary):
    if os.environ.get("KOKOMI_SKIP_BROWSER") == "1":
        print("SKIP Slice 3 custom multi-QQ Chrome UI check (no local Chromium executable)")
        return
    with tempfile.TemporaryDirectory(prefix="kokomi-t4-multi-ui-") as temp:
        home = Path(temp).resolve()
        qq_base = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ"
        acct_a = "nt_qq_ui_aaaa1111"
        acct_b = "nt_qq_ui_bbbb2222"
        acct_c = "nt_qq_ui_cccc3333"
        pic_a = qq_base / acct_a / "nt_data/Pic"
        file_a = qq_base / acct_a / "nt_data/File"
        pic_b = qq_base / acct_b / "nt_data/Pic"
        pic_c = qq_base / acct_c / "nt_data/Pic"

        (pic_a / "2026-08/Ori").mkdir(parents=True)
        (file_a / "Ori/11111111-1111-1111-1111-111111111111").mkdir(parents=True)
        (pic_b / "2026-08/Ori").mkdir(parents=True)
        (pic_c / "2026-08/Ori").mkdir(parents=True)

        png(pic_a / "2026-08/Ori/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.png", {"Software": "NovelAI", "Description": "alpha pic common"})
        png(file_a / "Ori/11111111-1111-1111-1111-111111111111/a_doc.png", {"Software": "NovelAI", "Description": "alpha file common"})
        png(pic_b / "2026-08/Ori/bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb.png", {"Software": "NovelAI", "Description": "bravo pic common"})
        png(pic_c / "2026-08/Ori/cccccccccccccccccccccccccccccccc.png", {"Software": "NovelAI", "Description": "charlie leaked"})

        data = home / "state"
        data.mkdir()
        (data / "tiefsee_filter_config.json").write_text(json.dumps({
            "auto_check_update": False, "auto_sync_qce": False, "ai_only": False,
            "last_folder": str(pic_a), "last_library_kind": "qq_single", "last_recursive": True,
        }))

        with backend(binary, home, data) as (_, url, _):
            wait_for(lambda: (st := request(url, "/api/scan_status")) and st.get("folder") and not st["scanning"])
            subprocess.run(["node", str(Path(__file__).with_name("library-browser.mjs")),
                            url, str(home), "--t4-multi-ui", acct_a, acct_b, acct_c],
                           timeout=75, check=True)


def test_t5_live_appear_during_reconcile(binary):
    if os.environ.get("KOKOMI_SKIP_BROWSER") == "1":
        print("SKIP Slice 4 Chrome live auto-appear check (no local Chromium executable)")
        return
    import time
    with tempfile.TemporaryDirectory(prefix="kokomi-t5-slice4-") as temp:
        home = Path(temp).resolve()
        lib = home / "watched_lib"
        staging = home / "staging"
        lib.mkdir()
        staging.mkdir()

        base_ts = int(time.time()) - 3600
        for i in range(25):
            p = lib / f"seed_{i:02d}.png"
            png(p, {"Software": "NovelAI", "Description": f"seed item {i}"})
            t = base_ts + i * 10
            os.utime(p, (t, t))

        staged1 = staging / "live_page1.png"
        staged2 = staging / "live_page2.png"
        png(staged1, {"Software": "NovelAI", "Description": "live page 1 ai"})
        png(staged2, {"Software": "NovelAI", "Description": "live page 2 ai"})

        data = home / "state"
        data.mkdir()
        (data / "tiefsee_filter_config.json").write_text(json.dumps({
            "auto_check_update": False,
            "auto_sync_qce": False,
            "auto_watch_images": True,
            "ai_only": False,
            "sim_index": False,
            "page_size": 20,
            "last_folder": str(lib),
            "last_recursive": True,
        }))

        # Warm SQLite snapshot cleanly first
        with backend(binary, home, data) as (_, url, _):
            assert len(scan(url, lib, ai_only=False)) == 20
            assert request(url, "/api/query", {"page_size": 100})["total"] == 25

        # Phase A: Page 1 auto-appear while reconcile is actively running (KOKOMI_TEST_RECONCILE_DELAY_MS=2500)
        with backend(binary, home, data, env={"KOKOMI_TEST_RECONCILE_DELAY_MS": "2500"}) as (_, url, _):
            subprocess.run(
                ["node", str(Path(__file__).with_name("library-browser.mjs")),
                 url, str(home), "--t5-slice4-p1", str(staged1), str(lib / "live_page1.png")],
                timeout=60, check=True,
            )

        # Phase B: Page 2 top "新收录 ..." notice bar without disrupting Page 2 while reconcile is active
        (home / "p2").mkdir()
        with backend(binary, home, data, env={"KOKOMI_TEST_RECONCILE_DELAY_MS": "2500"}) as (_, url, _):
            subprocess.run(
                ["node", str(Path(__file__).with_name("library-browser.mjs")),
                 url, str(home / "p2"), "--t5-slice4-p2", str(staged2), str(lib / "live_page2.png")],
                timeout=60, check=True,
            )
            full_log = (data / "运行日志.log").read_text(encoding="utf-8-sig")
            err_lines = [ln for ln in full_log.splitlines() if "[ERROR]" in ln]
            if not (Path(binary).parent / "Kokomi.DesktopBridge").exists():
                err_lines = [ln for ln in err_lines if "Kokomi.DesktopBridge" not in ln]
            assert not err_lines, "\n".join(err_lines)
        print("PASS Slice 4 headless Chrome live Page 1 auto-appear and Page 2 notice bar during active reconcile")


def test_t9_timeline_ui(binary):
    if os.environ.get("KOKOMI_SKIP_BROWSER") == "1":
        print("SKIP Ticket 09 timeline Chrome UI check (no local Chromium executable)")
        return
    from datetime import datetime
    import time
    with tempfile.TemporaryDirectory(prefix="kokomi-t9-ui-") as temp:
        home = Path(temp).resolve()
        qq_base = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ"
        pic = qq_base / "nt_qq_t9ui001/nt_data/Pic"
        (pic / "2026-11/Ori").mkdir(parents=True)

        m_chat = "e1000000000000000000000000000001"
        m_qqmonth = "e1000000000000000000000000000002"
        m_mtime = "e1000000000000000000000000000003"
        m_q0 = "e1000000000000000000000000000004"

        for m in (m_chat, m_qqmonth, m_mtime, m_q0):
            png(pic / "2026-11/Ori" / f"{m}.png", {"Software": "NovelAI", "Description": f"ui-{m}"})

        ts_dec = datetime(2026, 12, 1, 9, 30, 0).timestamp()
        ts_nov15 = datetime(2026, 11, 15, 12, 20, 0).timestamp()
        os.utime(pic / "2026-11/Ori" / f"{m_chat}.png", (ts_dec, ts_dec))
        os.utime(pic / "2026-11/Ori" / f"{m_qqmonth}.png", (ts_dec, ts_dec))
        os.utime(pic / "2026-11/Ori" / f"{m_mtime}.png", (ts_nov15, ts_nov15))
        os.utime(pic / "2026-11/Ori" / f"{m_q0}.png", (ts_dec, ts_dec))

        exports = home / "exports"
        exports.mkdir()
        ts_q_early = int(datetime(2025, 5, 1, 10, 0, 0).timestamp())
        ts_d_late = int(datetime(2026, 11, 10, 12, 34, 0).timestamp())
        ts_reply_later = int(datetime(2026, 12, 5, 15, 0, 0).timestamp())

        e1 = exports / "group_UiOne_910201_20261112_100000.json"
        e1.write_text(json.dumps({
            "chatInfo": {"type": "group", "peerUid": "910201", "name": "UiGroupOne"},
            "messages": [
                {
                    "id": "u-q1", "timestamp": ts_reply_later,
                    "sender": {"uin": "910002", "nickname": "Quoter"},
                    "content": {"elements": [{"type": "reply", "data": {
                        "senderUin": "910001", "senderName": "QuotedUser", "timestamp": ts_q_early,
                        "previewElements": [{"type": "image", "data": {"md5": m_chat, "filename": f"{m_chat}.png"}}],
                    }}]},
                },
                {
                    "id": "u-q0", "timestamp": ts_reply_later,
                    "sender": {"uin": "910002", "nickname": "Quoter"},
                    "content": {"elements": [{"type": "reply", "data": {
                        "senderUin": "910001", "senderName": "ZeroOrigUser", "timestamp": 0,
                        "previewElements": [{"type": "image", "data": {"md5": m_q0, "filename": f"{m_q0}.png"}}],
                    }}]},
                },
            ],
        }), encoding="utf-8")
        e2 = exports / "group_UiTwo_910202_20261112_110000.json"
        e2.write_text(json.dumps({
            "chatInfo": {"type": "group", "peerUid": "910202", "name": "UiGroupTwo"},
            "messages": [{
                "id": "u-d2", "timestamp": ts_d_late,
                "sender": {"uin": "910004", "nickname": "DirectUser"},
                "content": {"elements": [{"type": "image", "data": {"md5": m_chat, "filename": f"{m_chat}.png"}}]},
            }],
        }), encoding="utf-8")
        old_ts = time.time() - 10
        os.utime(e1, (old_ts, old_ts))
        os.utime(e2, (old_ts, old_ts))

        data = home / "state"
        data.mkdir()
        (data / "tiefsee_filter_config.json").write_text(json.dumps({
            "auto_check_update": False, "auto_sync_qce": False, "qce_export_dir": str(exports),
            "ai_only": False, "last_folder": str(pic), "last_library_kind": "qq_single", "last_recursive": True,
        }))

        with backend(binary, home, data) as (_, url, _):
            assert request(url, "/api/sync_qce_now", {}).get("files") == 2
            wait_for(lambda: (st := request(url, "/api/scan_status")) and st.get("folder") and not st["scanning"])
            subprocess.run(
                ["node", str(Path(__file__).with_name("library-browser.mjs")),
                 url, str(home), "--t9-timeline-ui", m_chat, m_qqmonth, m_mtime, m_q0],
                timeout=60, check=True,
            )


    print("PASS Item 17a/18 browser test staged") if False else None


def test_t10_item17_18(binary):
    if os.environ.get("KOKOMI_SKIP_BROWSER") == "1":
        print("SKIP Item 17a/18 browser test (no local Chromium executable)")
        return
    with tempfile.TemporaryDirectory(prefix="kokomi-t10-i1718-") as temp:
        home = Path(temp).resolve()
        qq_base = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ"
        pic_a = qq_base / "nt_qq_i1718a/nt_data/Pic"
        pic_b = qq_base / "nt_qq_i1718b/nt_data/Pic"
        (pic_a / "2026-06/Ori").mkdir(parents=True)
        (pic_b / "2026-06/Ori").mkdir(parents=True)

        m_target = "a1111111111111111111111111111701"
        m_drill = "bbbbbbbbbbbbbbbbbbbbbbbbbbbb1702"
        img_target = pic_a / "2026-06/Ori" / f"{m_target}.png"
        img_drill = pic_a / "2026-06/Ori" / f"{m_drill}.png"
        png(img_target, {})
        png(img_drill, {"Software": "NovelAI", "Description": "drill target prompt"})
        for i in range(30):
            png(pic_a / "2026-06/Ori" / f"cccccccccccccccccccccccccc{i:06d}.png", {"Software": "NovelAI", "Description": f"filler {i}"})

        img_b = pic_b / "2026-06/Ori" / "dddddddddddddddddddddddddddd1703.png"
        png(img_b, {"Software": "NovelAI", "Description": "beta_saved_filter sky"})

        staged_dir = home / "staged"
        staged_dir.mkdir()
        replacement_src = staged_dir / "replacement_nai.png"
        png(replacement_src, {
            "Software": "NovelAI",
            "Source": "nai-diffusion-4-5-full",
            "Description": "blue_sky, solo, master_piece, " + ", ".join(["tag"] * 30),
        })

        exports = home / "exports"
        exports.mkdir()
        qce_staged = staged_dir / "late_sync.json"
        qce_staged.write_text(json.dumps({
            "chatInfo": {"type": "group", "peerUid": "910888", "name": "SyncGroup88"},
            "messages": [
                {
                    "id": "m-17a-1", "timestamp": 1790000000,
                    "sender": {"uin": "910088", "nickname": "SyncSender88"},
                    "content": {"elements": [{"type": "image", "data": {"md5": m_target, "filename": f"{m_target}.png"}}]},
                },
                {
                    "id": "m-17a-2", "timestamp": 1790000010,
                    "sender": {"uin": "910099", "nickname": "DrillSender99"},
                    "content": {"elements": [{"type": "image", "data": {"md5": m_drill, "filename": f"{m_drill}.png"}}]},
                },
            ],
        }), encoding="utf-8")

        data = home / "state"
        data.mkdir()
        (data / "tiefsee_filter_config.json").write_text(json.dumps({
            "auto_check_update": False, "auto_sync_qce": False, "qce_export_dir": str(exports),
            "ai_only": False, "last_folder": str(pic_a), "last_library_kind": "qq_single", "last_recursive": True,
        }), encoding="utf-8")

        with backend(binary, home, data) as (_, url, _):
            import time
            # Sync drill sender initially, keep m_target's sender out until test mutates
            init_drill = exports / "init_drill.json"
            init_drill.write_text(json.dumps({
                "chatInfo": {"type": "group", "peerUid": "910888", "name": "SyncGroup88"},
                "messages": [{
                    "id": "m-init-drill", "timestamp": 1700000010,
                    "sender": {"uin": "910099", "nickname": "DrillSender99"},
                    "content": {"elements": [{"type": "image", "data": {"md5": m_drill, "filename": f"{m_drill}.png"}}]},
                }],
            }), encoding="utf-8")
            old_ts = time.time() - 10
            os.utime(init_drill, (old_ts, old_ts))
            assert request(url, "/api/sync_qce_now", {}).get("files") == 1
            init_drill.unlink()
            wait_for(lambda: (st := request(url, "/api/scan_status")) and st.get("folder") and not st["scanning"])
            subprocess.run(
                ["node", str(Path(__file__).with_name("library-browser.mjs")),
                 url, str(home), "--t10-item17-18", str(pic_a), str(pic_b),
                 str(img_target), str(replacement_src), f"{qce_staged}|{exports}"],
                timeout=90, check=True,
            )


def test_placeholder_ui(binary):
    if os.environ.get("KOKOMI_SKIP_BROWSER") == "1":
        print("SKIP placeholder filter Chrome UI check (no local Chromium executable)")
        return
    with tempfile.TemporaryDirectory(prefix="kokomi-ph-ui-") as temp:
        home = Path(temp).resolve()
        lib = home / "lib"
        data = home / "state"
        lib.mkdir()
        data.mkdir()

        png(lib / "cleaned_model.png", {"Software": "NovelAI", "Source": "Cleaned", "Description": "1girl"})
        png(lib / "emoji_only.png", {"Software": "NovelAI", "Source": "NovelAI Diffusion V5", "Description": "\U0001f47b\U0001f47b"})
        png(lib / "zero_size.png", {"parameters": "girl\nSteps: 20, Size: 0x512, Seed: 7"})
        png(lib / "real_nai.png", {"Software": "NovelAI", "Source": "NovelAI Diffusion V5", "Description": "1girl, blue sky, solo"})
        (data / "tiefsee_filter_config.json").write_text(json.dumps({
            "auto_check_update": False, "auto_sync_qce": False, "ai_only": False,
            "last_folder": str(lib), "last_recursive": True,
        }))
        with backend(binary, home, data) as (_, url, _):
            wait_for(
                lambda: (st := request(url, "/api/scan_status"))
                and st.get("folder")
                and not st["scanning"]
                and not st.get("reconciling")
                and st.get("ph_params_total") == 4
                and st.get("ph_params_done") == 4
                and not st.get("ph_params_running"),
                seconds=15,
            )
            subprocess.run(
                ["node", str(Path(__file__).with_name("library-browser.mjs")), url, str(home), "--placeholder-ui"],
                timeout=60,
                check=True,
            )


if __name__ == "__main__":
    binary = Path(sys.argv[1]).resolve()
    if sys.argv[2:] == ["--qq-privacy"]:
        test_qq_privacy(binary)
    elif sys.argv[2:] == ["--per-library-filters"]:
        test_per_library_filters(binary)
    elif sys.argv[2:] == ["--return-position"]:
        test_return_position(binary)
    elif sys.argv[2:] == ["--option-a-ui"]:
        test_option_a_ui(binary)
    elif sys.argv[2:] == ["--t4-multi-ui"]:
        test_t4_multi_qq_ui(binary)
    elif sys.argv[2:] == ["--t5-slice4"]:
        test_t5_live_appear_during_reconcile(binary)
    elif sys.argv[2:] == ["--t9-timeline-ui"]:
        test_t9_timeline_ui(binary)
    elif sys.argv[2:] == ["--t10-item17-18"]:
        test_t10_item17_18(binary)
    elif sys.argv[2:] == ["--placeholder-ui"]:
        test_placeholder_ui(binary)
    else:
        if os.environ.get("KOKOMI_SKIP_BROWSER") != "1":
            test_qq_privacy(binary)
            test_multi_account_browser(binary)
            test_per_library_filters(binary)
            test_return_position(binary)
            test_option_a_ui(binary)
            test_t4_multi_qq_ui(binary)
            test_t5_live_appear_during_reconcile(binary)
            test_t9_timeline_ui(binary)
            test_t10_item17_18(binary)
            test_placeholder_ui(binary)
        test(binary)
