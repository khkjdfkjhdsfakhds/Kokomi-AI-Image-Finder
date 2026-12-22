"""T7 (#30): Hardened LAN mobile access, virtual Library switch, snapshot delete binding, and HostActivation IPC."""
import argparse
import concurrent.futures
import hashlib
import hmac
import json
import os
from pathlib import Path
import socket
import subprocess
import tempfile
import threading
import time
from urllib.error import HTTPError
from urllib.request import Request, urlopen

from PIL import Image, PngImagePlugin

from host import backend, request, wait_for
from images import picture, scan


def raw_http(host, port, raw_req, timeout=8):
    with socket.create_connection((host, int(port)), timeout=timeout) as sock:
        sock.settimeout(timeout)
        sock.sendall(raw_req)
        sock.shutdown(socket.SHUT_WR)
        chunks = []
        while True:
            buf = sock.recv(65536)
            if not buf:
                break
            chunks.append(buf)
    raw = b"".join(chunks)
    assert raw, "Empty HTTP response"
    head, _, body = raw.partition(b"\r\n\r\n")
    lines = head.decode("iso-8859-1", "replace").split("\r\n")
    status = int(lines[0].split()[1])
    headers = {}
    set_cookies = []
    for line in lines[1:]:
        if ":" not in line:
            continue
        k, v = line.split(":", 1)
        kl = k.strip().lower()
        vl = v.strip()
        if kl == "set-cookie":
            set_cookies.append(vl)
        headers[kl] = vl
    headers["set-cookie-list"] = set_cookies
    return status, headers, body


def lan_http(port, method, path, body=None, headers=None, host_header=None, cookie=None, timeout=8):
    hdrs = {}
    if headers:
        hdrs.update(headers)
    if host_header is None:
        host_header = f"127.0.0.1:{port}"
    if cookie and not any(k.lower() == "cookie" for k in hdrs):
        hdrs["Cookie"] = f"kk_lan={cookie}" if "=" not in cookie else cookie
    payload = b""
    if body is not None:
        if isinstance(body, (bytes, bytearray)):
            payload = bytes(body)
        elif isinstance(body, str):
            payload = body.encode("utf-8")
        else:
            payload = json.dumps(body).encode("utf-8")
            if not any(k.lower() == "content-type" for k in hdrs):
                hdrs["Content-Type"] = "application/json"
    lines = [f"{method} {path} HTTP/1.1", f"Host: {host_header}", "Connection: close"]
    if payload or method == "POST":
        lines.append(f"Content-Length: {len(payload)}")
    for k, v in hdrs.items():
        lines.append(f"{k}: {v}")
    raw = ("\r\n".join(lines) + "\r\n\r\n").encode("utf-8") + payload
    return raw_http("127.0.0.1", port, raw, timeout=timeout)


def extract_lan_cookie(headers):
    for sc in headers.get("set-cookie-list", []):
        if sc.startswith("kk_lan="):
            return sc.split(";", 1)[0].split("=", 1)[1], sc
    return None, ""


def pair_device_via_code(loopback_url, lan_port, ua="Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) Safari/604.1", want_token=False, extra_headers=None):
    st = request(loopback_url, "/api/lan/status")
    if not st["code"]:
        st = request(loopback_url, "/api/lan/pairing", {})
    code = st["code"]
    assert len(code) == 6 and code.isdigit(), st
    hdrs = {"User-Agent": ua}
    if extra_headers:
        hdrs.update(extra_headers)
    status, resp_hdrs, body = lan_http(lan_port, "POST", "/api/lan/pair", {"code": code, "want_token": want_token}, headers=hdrs)
    assert status == 200, (status, body)
    data = json.loads(body)
    assert data.get("ok") is True, data
    tok, raw_sc = extract_lan_cookie(resp_hdrs)
    assert tok and len(tok) >= 20, resp_hdrs
    assert "HttpOnly" in raw_sc and "SameSite=Lax" in raw_sc, raw_sc
    if want_token:
        assert data.get("token") == tok, data
    else:
        assert "token" not in data, data
    return tok, data


def save_ai_png(path, prompt="masterpiece, silver hair, red eyes", seed=12345, color=(80, 120, 200)):
    img = Image.new("RGB", (64, 64), color)
    meta = PngImagePlugin.PngInfo()
    meta.add_text("Software", "NovelAI")
    meta.add_text("Comment", json.dumps({
        "prompt": prompt,
        "uc": "lowres, bad anatomy",
        "steps": 28,
        "scale": 5.0,
        "seed": seed,
        "sampler": "k_euler_ancestral",
    }))
    path.parent.mkdir(parents=True, exist_ok=True)
    img.save(path, format="PNG", pnginfo=meta)


def replace_file_same_size_and_mtime(path, marker_byte=None):
    """Replace path with a brand-new inode having IDENTICAL byte size and IDENTICAL mtime_ns."""
    st_old = os.stat(path)
    orig = path.read_bytes()
    assert len(orig) > 16
    # Flip a byte inside the PNG IEND or padding area (preserving exact length!)
    new_bytes = bytearray(orig)
    idx = len(new_bytes) - 1
    new_bytes[idx] = (new_bytes[idx] ^ 0xFF) if marker_byte is None else marker_byte
    tmp = path.with_name(path.name + ".replace_tmp")
    tmp.write_bytes(bytes(new_bytes))
    os.utime(tmp, ns=(st_old.st_atime_ns, st_old.st_mtime_ns))
    os.replace(tmp, path)
    st_new = os.stat(path)
    assert st_new.st_ino != st_old.st_ino, (st_old.st_ino, st_new.st_ino)
    assert st_new.st_size == st_old.st_size, (st_old.st_size, st_new.st_size)
    assert st_new.st_mtime_ns == st_old.st_mtime_ns, (st_old.st_mtime_ns, st_new.st_mtime_ns)
    return st_old, st_new


def assert_zero_error_logs(data_dir):
    log_path = Path(data_dir) / "运行日志.log"
    if not log_path.exists():
        return
    errors = [line for line in log_path.read_text(encoding="utf-8", errors="replace").splitlines() if "[ERROR]" in line]
    assert not errors, "Unexpected [ERROR] lines in 运行日志.log:\n" + "\n".join(errors)


def test_slice1_default_off_loopback_and_embedded_mobile(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-t7-s1-") as temp:
        home = Path(temp)
        data = home / "state"
        data.mkdir()
        assert not (home / "web").exists()
        with backend(binary, home, data, args=("--lan-loopback", "--lan-port=0")) as (_, url, runtime):
            st0 = request(url, "/api/lan/status")
            assert st0["enabled"] is False and st0["listening"] is False, st0
            assert st0["code"] == "" and st0["urls"] == [], st0

            with urlopen(Request(url + "/m"), timeout=3) as resp:
                assert resp.status == 200
                mobile_html = resp.read().decode("utf-8", errors="replace")
            assert "/api/m/info" in mobile_html and "资源缺失" not in mobile_html

            st1 = request(url, "/api/lan/config", {"enabled": True})
            assert st1["enabled"] is True and st1["listening"] is True, st1
            lan_port = st1["port"]
            assert isinstance(lan_port, int) and 1024 <= lan_port <= 65535, st1
            assert len(st1["code"]) == 6 and st1["code"].isdigit(), st1
            assert st1["urls"] == [f"http://127.0.0.1:{lan_port}/"], st1
            assert len(st1["pair_urls"]) == 1 and f"http://127.0.0.1:{lan_port}/pair?k=" in st1["pair_urls"][0], st1

            status, _, body = lan_http(lan_port, "GET", "/api/lan/hello")
            assert status == 200, (status, body)
            hello = json.loads(body)
            assert hello["app"] == "kokomi" and hello["pc_id"], hello

            st2 = request(url, "/api/lan/config", {"enabled": False})
            assert st2["enabled"] is False and st2["listening"] is False, st2
            try:
                lan_http(lan_port, "GET", "/api/lan/hello", timeout=1)
                raise AssertionError("LAN listener should be closed after disabling")
            except OSError:
                pass
            assert_zero_error_logs(runtime)
    print("PASS Slice 1: default-off LAN, --lan-loopback opt-in toggle, embedded /m")


def test_slice2_atomic_pairing_security_matrix_hmac_and_android(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-t7-s2-") as temp:
        home = Path(temp)
        data = home / "state"
        data.mkdir()
        with backend(binary, home, data, args=("--lan-loopback", "--lan-port=0")) as (_, url, runtime):
            st = request(url, "/api/lan/config", {"enabled": True})
            lan_port = st["port"]
            code1 = st["code"]

            # 1) Concurrent 6-digit code race (10 threads): STRICTLY 1 succeeds!
            barrier1 = threading.Barrier(10)

            def try_code(_):
                barrier1.wait()
                s, h, b = lan_http(lan_port, "POST", "/api/lan/pair", {"code": code1})
                return s, json.loads(b), extract_lan_cookie(h)[0]

            with concurrent.futures.ThreadPoolExecutor(max_workers=10) as ex:
                results = list(ex.map(try_code, range(10)))
            winners = [r for r in results if r[1].get("ok") is True]
            assert len(winners) == 1, f"Expected strictly 1 winner in 6-digit race, got {len(winners)}: {results}"
            assert winners[0][2] is not None

            # 2) Concurrent QR ?k= race (10 threads): STRICTLY 1 succeeds!
            st_qr = request(url, "/api/lan/pairing", {})
            qr_url = st_qr["pair_urls"][0]
            qr_path = "/" + qr_url.split("/", 3)[3]
            barrier2 = threading.Barrier(10)

            def try_qr(_):
                barrier2.wait()
                s, h, _ = lan_http(lan_port, "GET", qr_path)
                tok, sc = extract_lan_cookie(h)
                return s, h.get("location", ""), tok, sc

            with concurrent.futures.ThreadPoolExecutor(max_workers=10) as ex:
                qr_results = list(ex.map(try_qr, range(10)))
            qr_winners = [r for r in qr_results if r[0] == 302 and r[2] is not None]
            assert len(qr_winners) == 1, f"Expected strictly 1 winner in QR race, got {len(qr_winners)}: {qr_results}"
            assert "HttpOnly" in qr_winners[0][3] and "SameSite=Lax" in qr_winners[0][3]

            # 3) Android App v2.0 flow: want_token: true, NO Origin, NO Sec-Fetch-Site
            request(url, "/api/lan/pairing", {})
            android_ua = "KokomiViewer/2.0 (Android 14; Pixel 9)"
            token, pair_data = pair_device_via_code(url, lan_port, ua=android_ua, want_token=True)
            assert pair_data["pc_id"] and pair_data["name"], pair_data

            # 4) HMAC /api/lan/hello proof verification (never leaks token or hash)
            tok_hash = hashlib.sha256(token.encode("utf-8")).hexdigest()
            dev_key = hashlib.sha256(("id:" + tok_hash).encode("utf-8")).hexdigest()
            nonce = "0123456789abcdef0123456789abcdef"
            s, _, b = lan_http(lan_port, "GET", f"/api/lan/hello?nonce={nonce}&dev={dev_key}")
            assert s == 200, (s, b)
            hello = json.loads(b)
            expected_proof = hmac.new(tok_hash.encode("utf-8"), ("kokomi-hello:" + nonce).encode("utf-8"), hashlib.sha256).hexdigest()
            assert hello.get("proof") == expected_proof, hello
            raw_hello = b.decode("utf-8", "replace")
            assert token not in raw_hello and tok_hash not in raw_hello, "hello must never leak token or hash!"

            # Wrong dev key omits proof
            s_bad, _, b_bad = lan_http(lan_port, "GET", f"/api/lan/hello?nonce={nonce}&dev={'0' * 64}")
            assert s_bad == 200 and "proof" not in json.loads(b_bad)

            # 5) Negative header / Host / Origin / Sec-Fetch-Site / Content-Type matrix
            for bad_host in (f"localhost:{lan_port}", f"evil.example:{lan_port}", f"127.0.0.1.evil:{lan_port}", "127.0.0.1:1", "999.999.999.999:" + str(lan_port)):
                s, _, _ = lan_http(lan_port, "GET", "/api/lan/hello", host_header=bad_host)
                assert s == 403, (bad_host, s)
            s, _, _ = lan_http(lan_port, "GET", "/api/m/info", headers={"Origin": "http://evil.example"}, cookie=token)
            assert s == 403, s
            s, _, _ = lan_http(lan_port, "GET", "/api/m/info", headers={"Sec-Fetch-Site": "cross-site"}, cookie=token)
            assert s == 403, s
            # GET /pair allows Sec-Fetch-Site: cross-site (scanning QR from camera/external app)
            s, _, _ = lan_http(lan_port, "GET", "/pair", headers={"Sec-Fetch-Site": "cross-site"})
            assert s == 200, s
            # Non-JSON POST rejected with 403
            s, _, _ = lan_http(lan_port, "POST", "/api/query", body=b"{}", headers={"Content-Type": "text/plain"}, cookie=token)
            assert s == 403, s
            s, _, _ = lan_http(lan_port, "POST", "/api/query", body=b"a=1", headers={"Content-Type": "application/x-www-form-urlencoded"}, cookie=token)
            assert s == 403, s
            # PUT method rejected with 403
            s, _, _ = lan_http(lan_port, "PUT", "/api/m/info", cookie=token)
            assert s == 403, s

            # Unauthenticated routes behavior
            s, h, _ = lan_http(lan_port, "GET", "/")
            assert s == 302 and h.get("location") == "/pair", (s, h)
            s, h, _ = lan_http(lan_port, "GET", "/m")
            assert s == 302 and h.get("location") == "/pair", (s, h)
            s, _, _ = lan_http(lan_port, "GET", "/favicon.ico")
            assert s == 200, s
            for prot_method, prot_path, prot_body in (
                ("GET", "/api/m/info", None),
                ("POST", "/api/query", {}),
                ("POST", "/api/delete_images", {"ids": [1], "run_id": "x"}),
            ):
                s, _, b = lan_http(lan_port, prot_method, prot_path, body=prot_body)
                assert s == 401 and json.loads(b).get("need_pair") is True, (prot_path, s, b)

            # 6) Strictly loopback-only routes ALWAYS return 403 on LAN port (both unauthed AND authed!)
            loopback_only_routes = [
                ("POST", "/api/shutdown", {}),
                ("GET", "/api/autostart", None),
                ("POST", "/api/autostart", {"enabled": True}),
                ("POST", "/api/lan/config", {"enabled": False}),
                ("POST", "/api/lan/pairing", {}),
                ("POST", "/api/lan/remove", {"all": True}),
                ("GET", "/api/lan/status", None),
                ("GET", "/api/lan/ask_wait?seq=0", None),
                ("GET", "/api/qce/status", None),
                ("POST", "/api/qce/config", {}),
                ("POST", "/api/library_delete", {"path": "/tmp"}),
                ("POST", "/api/move_images", {}),
                ("POST", "/api/copy_images", {}),
                ("POST", "/api/batch_export", {"mode": "copy", "target_dir": "/tmp"}),
                ("POST", "/api/reveal", {"id": 1}),
                ("POST", "/api/open_folder", {"dir": "/tmp"}),
                ("POST", "/api/takoma_focus", {}),
                ("POST", "/api/takoma_import", {"id": 1}),
                ("POST", "/api/inspect_drop", {}),
                ("POST", "/api/ph_rules", {"rules": []}),
                ("GET", "/api/update_status", None),
                ("POST", "/api/update_check", {}),
                ("POST", "/api/folder_favs", {"folder_favs": []}),
                ("POST", "/api/folder_favs/add", {"path": "/tmp"}),
                ("POST", "/api/open_tiefsee", {"id": 1}),
                ("POST", "/api/open_filtered_tiefsee", {}),
                ("GET", "/api/config", None),
                ("POST", "/api/scan", {"folder": "/tmp"}),
                ("POST", "/api/set_options", {"page_size": 50}),
            ]
            for m, p, bd in loopback_only_routes:
                s_unauth, _, _ = lan_http(lan_port, m, p, body=bd)
                assert s_unauth == 403, f"Unauthed {m} {p} expected 403, got {s_unauth}"
                s_auth, _, _ = lan_http(lan_port, m, p, body=bd, cookie=token)
                assert s_auth == 403, f"Authed {m} {p} expected 403, got {s_auth}"

            # Backend is STILL alive and LAN is STILL enabled after /api/shutdown and /api/lan/config 403s!
            assert request(url, "/api/lan/status")["enabled"] is True

            # Loopback admin port rejects forged Host/Origin EVEN WITH valid kk_lan cookie
            lb_port = int(url.rsplit(":", 1)[1])
            s_lb, _, _ = raw_http(
                "127.0.0.1", lb_port,
                f"GET /api/lan/status HTTP/1.1\r\nHost: evil.example:{lb_port}\r\nCookie: kk_lan={token}\r\nConnection: close\r\n\r\n".encode("ascii"),
            )
            assert s_lb == 403, s_lb

            # 7) Per-IP 5-fail lockout on /api/lan/pair
            for i in range(5):
                s, _, b = lan_http(lan_port, "POST", "/api/lan/pair", {"code": "000000"})
                assert s == 200 and json.loads(b).get("error"), (i, b)
            # Even with the REAL code now, this IP is locked for 1 minute!
            real_code = request(url, "/api/lan/status")["code"]
            s, _, b = lan_http(lan_port, "POST", "/api/lan/pair", {"code": real_code})
            assert s == 200 and "1 分钟" in json.loads(b).get("error", ""), b

            assert_zero_error_logs(runtime)
    print("PASS Slice 2: atomic pairing races, negative 401/403 matrix, HMAC hello, Android want_token, lockout")


def test_slice3_authenticated_mobile_routes_and_virtual_library_switch(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-t7-s3-") as temp:
        home = Path(temp)
        data = home / "state"
        data.mkdir()

        # Create 4 libraries: local folder, qq_single (acct1), qq_multi (acct1+acct2), qq_all (acct1+acct2)
        local_dir = home / "local_art"
        acct1_pic = home / "qq_root" / "100001" / "nt_data" / "Pic" / "2026-11" / "Ori"
        acct2_pic = home / "qq_root" / "200002" / "nt_data" / "Pic" / "2026-11" / "Ori"
        acct1_root = home / "qq_root" / "100001" / "nt_data" / "Pic"
        acct2_root = home / "qq_root" / "200002" / "nt_data" / "Pic"

        save_ai_png(local_dir / "local_one.png", prompt="local forest, sunlit", seed=11, color=(40, 160, 80))
        save_ai_png(local_dir / "local_trash.png", prompt="local trash target", seed=12, color=(160, 40, 80))
        save_ai_png(acct1_pic / "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.png", prompt="acct1 girl, blue eyes", seed=21, color=(50, 90, 210))
        save_ai_png(acct2_pic / "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb.png", prompt="acct2 cat, night sky", seed=31, color=(210, 90, 50))

        with backend(binary, home, data, args=("--lan-loopback", "--lan-port=0")) as (_, url, runtime):
            # Register all 4 saved libraries
            r_local = request(url, "/api/folder_favs/add", {"path": str(local_dir), "name": "本地图库"})
            assert r_local.get("ok"), r_local
            r_q1 = request(url, "/api/folder_favs/add", {"path": str(acct1_root), "name": "单号QQ"})
            assert r_q1.get("ok"), r_q1
            r_multi = request(url, "/api/folder_favs/add", {
                "kind": "qq_multi",
                "name": "双号组合",
                "account_ids": ["100001", "200002"],
                "roots": [str(acct1_root), str(acct2_root)],
            })
            assert r_multi.get("ok"), r_multi
            r_all = request(url, "/api/folder_favs/add", {
                "kind": "qq_all",
                "name": "全部 QQ 账号",
                "account_ids": ["100001", "200002"],
                "roots": [str(acct1_root), str(acct2_root)],
            })
            assert r_all.get("ok"), r_all

            # Initial scan of local_dir
            scan(url, local_dir)

            st = request(url, "/api/lan/config", {"enabled": True})
            lan_port = st["port"]
            tok, _ = pair_device_via_code(url, lan_port, want_token=True)

            # 1) GET / and GET /m serve embedded mobile HTML
            for p in ("/", "/m"):
                s, _, b = lan_http(lan_port, "GET", p, cookie=tok)
                assert s == 200 and b"/api/m/info" in b, (p, s)

            # 2) GET /api/m/info emits stable id and unique routable path for all 4 libraries
            s, _, b = lan_http(lan_port, "GET", "/api/m/info", cookie=tok)
            assert s == 200, (s, b)
            info = json.loads(b)
            libs = info["libraries"]
            assert len(libs) == 4, libs
            paths = [l["path"] for l in libs]
            ids = [l["id"] for l in libs]
            assert len(set(paths)) == 4 and all(paths), f"Non-unique routable paths: {libs}"
            assert len(set(ids)) == 4 and all(ids), f"Non-unique ids: {libs}"
            by_kind = {l["kind"]: l for l in libs}
            assert {"folder", "qq_single", "qq_multi", "qq_all"} <= set(by_kind.keys()), by_kind

            # 3) Exercise all authenticated LanGetPaths + LanPostPaths on local_dir
            s, _, b = lan_http(lan_port, "POST", "/api/query", {"source": "all", "page": 1, "page_size": 20}, cookie=tok)
            assert s == 200, (s, b)
            qres = json.loads(b)
            assert qres["total"] == 2, qres
            items = {it["name"]: it for it in qres["items"]}
            one_id = items["local_one.png"]["id"]
            trash_id = items["local_trash.png"]["id"]
            run_id = qres["run_id"]

            for gp in (
                "/api/facets",
                f"/api/thumb?id={one_id}",
                f"/api/img?id={one_id}",
                f"/api/prompt_detail?id={one_id}",
                f"/api/image_sources?id={one_id}",
                f"/api/img_dims?id={one_id}",
                "/api/scan_status",
                "/api/star_scopes",
                "/favicon.ico",
            ):
                sg, _, bg = lan_http(lan_port, "GET", gp, cookie=tok)
                assert sg == 200 and len(bg) > 0, (gp, sg, bg[:200])

            # Star, tomato_flags, tomato_mark, ph_switch, ph_exception
            s, _, b = lan_http(lan_port, "POST", "/api/star", {"ids": [one_id], "starred": True}, cookie=tok)
            assert s == 200 and json.loads(b).get("ok") is True, (s, b)
            s, _, b = lan_http(lan_port, "POST", "/api/tomato_flags", {"ids": [one_id]}, cookie=tok)
            assert s == 200 and json.loads(b).get("ok") is True, (s, b)
            s, _, b = lan_http(lan_port, "POST", "/api/tomato_mark", {"id": one_id, "tomato": False}, cookie=tok)
            assert s == 200 and json.loads(b).get("ok") is True, (s, b)
            s, _, b = lan_http(lan_port, "POST", "/api/ph_switch", {"on": True}, cookie=tok)
            assert s == 200 and json.loads(b).get("ok") is True, (s, b)
            s, _, b = lan_http(lan_port, "POST", "/api/ph_exception", {"id": one_id, "add": True}, cookie=tok)
            assert s == 200 and json.loads(b).get("ok") is True, (s, b)
            s, _, b = lan_http(lan_port, "POST", "/api/ph_switch", {"on": False}, cookie=tok)
            assert s == 200 and json.loads(b).get("ok") is True, (s, b)

            # Mobile soft-delete -> restore -> soft-delete -> purge
            s, _, b = lan_http(lan_port, "POST", "/api/delete_images", {"ids": [trash_id], "run_id": run_id}, cookie=tok)
            assert s == 200 and json.loads(b).get("ok") is True, (s, b)
            s, _, b = lan_http(lan_port, "POST", "/api/query", {"source": "trash", "page": 1, "page_size": 20}, cookie=tok)
            assert s == 200 and len(json.loads(b)["items"]) == 1, b
            t_item_id = json.loads(b)["items"][0]["id"]

            s, _, b = lan_http(lan_port, "POST", "/api/trash/restore", {"ids": [t_item_id], "run_id": run_id}, cookie=tok)
            assert s == 200 and json.loads(b).get("ok") is True, (s, b)
            assert (local_dir / "local_trash.png").exists()

            # Re-query to bind fresh snapshot, delete, then purge
            s, _, b = lan_http(lan_port, "POST", "/api/query", {"source": "all", "page": 1, "page_size": 20}, cookie=tok)
            q2 = json.loads(b)
            trash_id2 = {it["name"]: it["id"] for it in q2["items"]}["local_trash.png"]
            s, _, b = lan_http(lan_port, "POST", "/api/delete_images", {"ids": [trash_id2], "run_id": q2["run_id"]}, cookie=tok)
            assert s == 200 and json.loads(b).get("ok") is True, (s, b)
            s, _, b = lan_http(lan_port, "POST", "/api/query", {"source": "trash", "page": 1, "page_size": 20}, cookie=tok)
            t_item_id2 = json.loads(b)["items"][0]["id"]
            s, _, b = lan_http(lan_port, "POST", "/api/trash/purge", {"ids": [t_item_id2], "run_id": q2["run_id"]}, cookie=tok)
            assert s == 200 and json.loads(b).get("ok") is True, (s, b)
            assert not (local_dir / "local_trash.png").exists()

            # 4) Virtual Library switch via POST /api/m/switch using { path: l.path }!
            def wait_scan_done_and_query():
                wait_for(lambda: not json.loads(lan_http(lan_port, "GET", "/api/scan_status", cookie=tok)[2])["scanning"])
                return json.loads(lan_http(lan_port, "POST", "/api/query", {"source": "all", "page": 1, "page_size": 50}, cookie=tok)[2])

            for kind, expected_names in (
                ("qq_all", {"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.png", "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb.png"}),
                ("qq_multi", {"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.png", "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb.png"}),
                ("qq_single", {"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.png"}),
                ("folder", {"local_one.png"}),
            ):
                target_lib = by_kind[kind]
                sw_s, _, sw_b = lan_http(lan_port, "POST", "/api/m/switch", {"path": target_lib["path"]}, cookie=tok)
                assert sw_s == 200 and json.loads(sw_b).get("ok") is True, (kind, sw_s, sw_b)
                q_after = wait_scan_done_and_query()
                got_names = {it["name"] for it in q_after["items"]}
                assert got_names == expected_names, (kind, got_names, expected_names)
                info_after = json.loads(lan_http(lan_port, "GET", "/api/m/info", cookie=tok)[2])
                assert info_after["library"]["id"] == target_lib["id"], (kind, info_after["library"], target_lib)

            # Reject unsaved arbitrary folder path
            unsaved = home / "unsaved_secret"
            unsaved.mkdir()
            sw_bad_s, _, sw_bad_b = lan_http(lan_port, "POST", "/api/m/switch", {"path": str(unsaved)}, cookie=tok)
            assert sw_bad_s == 200 and json.loads(sw_bad_b).get("error"), (sw_bad_s, sw_bad_b)

            assert_zero_error_logs(runtime)
    print("PASS Slice 3: authenticated LanGetPaths/LanPostPaths & virtual Library switch (qq_all/qq_multi/qq_single/folder)")


def test_slice4_mobile_delete_snapshot_binding_and_run_id_rotation(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-t7-s4-") as temp:
        home = Path(temp)
        data = home / "state"
        data.mkdir()
        lib = home / "snap_lib"
        save_ai_png(lib / "img1.png", prompt="snap one", seed=101, color=(10, 20, 30))
        save_ai_png(lib / "img2.png", prompt="snap two", seed=102, color=(40, 50, 60))
        save_ai_png(lib / "img3.png", prompt="snap three", seed=103, color=(70, 80, 90))
        save_ai_png(lib / "img4.png", prompt="snap four", seed=104, color=(100, 110, 120))

        with backend(binary, home, data, args=("--lan-loopback", "--lan-port=0")) as (_, url, runtime):
            scan(url, lib)
            st = request(url, "/api/lan/config", {"enabled": True})
            lan_port = st["port"]
            tok, _ = pair_device_via_code(url, lan_port, want_token=True)

            # 1) Unbound rec_id (never queried by this device) -> 409 Conflict
            lb_items = {it["name"]: it["id"] for it in request(url, "/api/query", {"source": "all", "page": 1, "page_size": 20})["items"]}
            cur_run = request(url, "/api/scan_status")["run_id"]
            s_unb, _, b_unb = lan_http(lan_port, "POST", "/api/delete_images", {"ids": [lb_items["img1.png"]], "run_id": cur_run}, cookie=tok)
            assert s_unb == 409 and json.loads(b_unb).get("conflict") is True, (s_unb, b_unb)
            assert (lib / "img1.png").exists()

            # 2) Direct disk replacement (PRESERVED size & mtime, NEW inode) after /api/query -> 409 Conflict!
            s, _, b = lan_http(lan_port, "POST", "/api/query", {"source": "all", "page": 1, "page_size": 20}, cookie=tok)
            assert s == 200
            q1 = json.loads(b)
            r1 = q1["run_id"]
            id1 = {it["name"]: it["id"] for it in q1["items"]}["img1.png"]

            replace_file_same_size_and_mtime(lib / "img1.png")
            s_del1, _, b_del1 = lan_http(lan_port, "POST", "/api/delete_images", {"ids": [id1], "run_id": r1}, cookie=tok)
            assert s_del1 == 409 and json.loads(b_del1).get("conflict") is True, (s_del1, b_del1)
            assert (lib / "img1.png").exists()
            assert request(url, "/api/scan_status")["trash_count"] == 0
            # RunId rotated!
            r_after_direct = json.loads(lan_http(lan_port, "GET", "/api/m/info", cookie=tok)[2])["run_id"]
            assert r_after_direct != r1, (r1, r_after_direct)

            # 3) Ambiguous second-query overwrite under same rec_id!
            s, _, b = lan_http(lan_port, "POST", "/api/query", {"source": "all", "page": 1, "page_size": 20}, cookie=tok)
            q2 = json.loads(b)
            r2 = q2["run_id"]
            id2 = {it["name"]: it["id"] for it in q2["items"]}["img2.png"]

            # Replace img2.png on disk (same size & mtime, new inode)
            replace_file_same_size_and_mtime(lib / "img2.png")

            # Second query while r2 was active -> detects replacement, marks old binding ambiguous, ROTATES r2 -> r3!
            s, _, b = lan_http(lan_port, "POST", "/api/query", {"source": "all", "page": 1, "page_size": 20}, cookie=tok)
            assert s == 200
            q3 = json.loads(b)
            r3 = q3["run_id"]
            assert r3 != r2, f"Expected active run_id to rotate on ambiguous second query: r2={r2}, r3={r3}"
            assert json.loads(lan_http(lan_port, "GET", "/api/m/info", cookie=tok)[2])["run_id"] == r3
            assert json.loads(lan_http(lan_port, "GET", "/api/scan_status", cookie=tok)[2])["run_id"] == r3

            # Older confirmation carrying stale r2 MUST fail closed with 409 Conflict!
            s_stale, _, b_stale = lan_http(lan_port, "POST", "/api/delete_images", {"ids": [id2], "run_id": r2}, cookie=tok)
            assert s_stale == 409 and json.loads(b_stale).get("conflict") is True, (s_stale, b_stale)
            assert (lib / "img2.png").exists()
            assert request(url, "/api/scan_status")["trash_count"] == 0

            # Prompt detail ambiguity also rotates run_id and does NOT auto-rebind without fresh /api/query!
            id3 = {it["name"]: it["id"] for it in q3["items"]}["img3.png"]
            replace_file_same_size_and_mtime(lib / "img3.png")
            s_pd, _, _ = lan_http(lan_port, "GET", f"/api/prompt_detail?id={id3}", cookie=tok)
            assert s_pd == 200
            r4 = json.loads(lan_http(lan_port, "GET", "/api/m/info", cookie=tok)[2])["run_id"]
            assert r4 != r3, (r3, r4)
            # Stale r3 fails 409, AND r4 BEFORE fresh query also fails 409 (not yet bound under r4)!
            assert lan_http(lan_port, "POST", "/api/delete_images", {"ids": [id3], "run_id": r3}, cookie=tok)[0] == 409
            assert lan_http(lan_port, "POST", "/api/delete_images", {"ids": [id3], "run_id": r4}, cookie=tok)[0] == 409

            # After refreshing with /api/query under r4, delete with r4 succeeds cleanly!
            q4 = json.loads(lan_http(lan_port, "POST", "/api/query", {"source": "all", "page": 1, "page_size": 20}, cookie=tok)[2])
            assert q4["run_id"] == r4
            s_ok, _, b_ok = lan_http(lan_port, "POST", "/api/delete_images", {"ids": [id3], "run_id": r4}, cookie=tok)
            assert s_ok == 200 and json.loads(b_ok).get("ok") is True, (s_ok, b_ok)
            assert_zero_error_logs(runtime)

    # 4) Capacity bound eviction rotates run_id as a whole (never evicts individual rec_ids under an active run_id)
    with tempfile.TemporaryDirectory(prefix="kokomi-t7-s4cap-") as temp:
        home = Path(temp)
        data = home / "state"
        data.mkdir()
        lib = home / "cap_lib"
        save_ai_png(lib / "cap_0.png", prompt="batch_one alpha", seed=200)
        save_ai_png(lib / "cap_1.png", prompt="batch_one beta", seed=201)
        save_ai_png(lib / "cap_2.png", prompt="batch_two gamma", seed=202)
        save_ai_png(lib / "cap_3.png", prompt="batch_two delta", seed=203)

        with backend(
            binary, home, data,
            env={"KOKOMI_TEST_LAN_SNAPSHOT_MAX_ENTRIES": "2"},
            args=("--lan-loopback", "--lan-port=0"),
        ) as (_, url, runtime):
            scan(url, lib)
            st = request(url, "/api/lan/config", {"enabled": True})
            lan_port = st["port"]
            tok, _ = pair_device_via_code(url, lan_port, want_token=True)

            p1 = json.loads(lan_http(lan_port, "POST", "/api/query", {"source": "all", "prompt": "batch_one", "page": 1, "page_size": 20}, cookie=tok)[2])
            assert len(p1["items"]) == 2, p1
            r_p1 = p1["run_id"]
            id_p1 = p1["items"][0]["id"]

            # Query 2 serves 2 DIFFERENT items -> 2 + 2 > 2 capacity -> rotates run_id FIRST and retires entire r_p1 map!
            p2 = json.loads(lan_http(lan_port, "POST", "/api/query", {"source": "all", "prompt": "batch_two", "page": 1, "page_size": 20}, cookie=tok)[2])
            assert len(p2["items"]) == 2, p2
            r_p2 = p2["run_id"]
            assert r_p2 != r_p1, f"Expected capacity eviction to rotate run_id: {r_p1} vs {r_p2}"

            # Deleting batch_one item with retired r_p1 OR with r_p2 (not bound under r_p2!) MUST fail 409!
            assert lan_http(lan_port, "POST", "/api/delete_images", {"ids": [id_p1], "run_id": r_p1}, cookie=tok)[0] == 409
            assert lan_http(lan_port, "POST", "/api/delete_images", {"ids": [id_p1], "run_id": r_p2}, cookie=tok)[0] == 409
            # Deleting batch_two item with fresh r_p2 succeeds!
            id_p2 = p2["items"][0]["id"]
            s_p2, _, b_p2 = lan_http(lan_port, "POST", "/api/delete_images", {"ids": [id_p2], "run_id": r_p2}, cookie=tok)
            assert s_p2 == 200 and json.loads(b_p2).get("ok") is True, (s_p2, b_p2)
            assert_zero_error_logs(runtime)
    print("PASS Slice 4: mobile delete physical snapshot binding, direct/ambiguous 409, and whole-run_id capacity rotation")


def test_slice5_pre_commit_revocation_races(binary, after_auth=False):
    with tempfile.TemporaryDirectory(prefix="kokomi-t7-s5-") as temp:
        home = Path(temp)
        data = home / "state"
        data.mkdir()
        lib_a = home / "lib_a"
        lib_b = home / "lib_b"
        save_ai_png(lib_a / "a1.png", prompt="rev test a1", seed=301)
        save_ai_png(lib_a / "a2.png", prompt="rev test a2", seed=302)
        save_ai_png(lib_b / "b1.png", prompt="rev test b1", seed=303)
        hook_base = home / "lan_commit_hook"
        entered = Path(str(hook_base) + ".entered")
        release = Path(str(hook_base) + ".release")

        env = {
            ("KOKOMI_TEST_LAN_AFTER_AUTH_FILE" if after_auth else "KOKOMI_TEST_LAN_BEFORE_COMMIT_FILE"): str(hook_base),
            "KOKOMI_TEST_LAN_BEFORE_COMMIT_MS": "8000",
        }
        with backend(binary, home, data, env=env, args=("--lan-loopback", "--lan-port=0")) as (_, url, runtime):
            request(url, "/api/folder_favs/add", {"path": str(lib_a), "name": "LibA"})
            request(url, "/api/folder_favs/add", {"path": str(lib_b), "name": "LibB"})
            scan(url, lib_a)
            st = request(url, "/api/lan/config", {"enabled": True})
            lan_port = st["port"]

            def run_inflight_revocation(mut_path, mut_body, revoke_action, tok):
                for f in (entered, release):
                    if f.exists():
                        f.unlink()
                holder = {}

                def worker():
                    holder["res"] = lan_http(lan_port, "POST", mut_path, mut_body, cookie=tok, timeout=12)

                th = threading.Thread(target=worker)
                th.start()
                wait_for(lambda: entered.exists(), seconds=6)
                revoke_action()
                persisted = {}
                for name in ("image_stars.json", "tiefsee_filter_config.json"):
                    p = runtime / name
                    persisted[p] = (p.read_bytes(), p.stat().st_mtime_ns) if p.exists() else None
                release.write_text("go")
                th.join(timeout=10)
                assert not th.is_alive(), f"In-flight mutation thread hung: {mut_path}"
                status, _, body = holder["res"]
                data_obj = json.loads(body)
                for p, before in persisted.items():
                    after = (p.read_bytes(), p.stat().st_mtime_ns) if p.exists() else None
                    assert after == before, (mut_path, p.name, "write after removal")
                assert status == 401 and data_obj.get("revoked") is True and data_obj.get("need_pair") is True, (mut_path, status, data_obj)

            # Case 1: In-flight /api/star + concurrent device removal
            tok1, _ = pair_device_via_code(url, lan_port, want_token=True)
            q1 = json.loads(lan_http(lan_port, "POST", "/api/query", {"source": "all", "page": 1, "page_size": 20}, cookie=tok1)[2])
            a1_id = {it["name"]: it["id"] for it in q1["items"]}["a1.png"]
            dev1_id = request(url, "/api/lan/status")["devices"][0]["id"]
            run_inflight_revocation(
                "/api/star", {"ids": [a1_id], "starred": True},
                lambda: request(url, "/api/lan/remove", {"id": dev1_id}),
                tok1,
            )
            assert request(url, "/api/star_scopes")["current"] == 0, "Star must NOT commit after pre-commit revocation!"

            # Case 2: In-flight /api/delete_images + concurrent LAN disable
            tok2, _ = pair_device_via_code(url, lan_port, want_token=True)
            q2 = json.loads(lan_http(lan_port, "POST", "/api/query", {"source": "all", "page": 1, "page_size": 20}, cookie=tok2)[2])
            a1_id = {it["name"]: it["id"] for it in q2["items"]}["a1.png"]
            run_inflight_revocation(
                "/api/delete_images", {"ids": [a1_id], "run_id": q2["run_id"]},
                lambda: request(url, "/api/lan/config", {"enabled": False}),
                tok2,
            )
            assert request(url, "/api/scan_status")["trash_count"] == 0, "Soft-delete must NOT commit after LAN disable!"
            assert (lib_a / "a1.png").exists()

            # Re-enable LAN for remaining mutation checks
            st_re = request(url, "/api/lan/config", {"enabled": True})
            lan_port = st_re["port"]

            # Case 3: In-flight /api/m/switch + concurrent device removal
            tok3, _ = pair_device_via_code(url, lan_port, want_token=True)
            run_inflight_revocation(
                "/api/m/switch", {"path": str(lib_b)},
                lambda: request(url, "/api/lan/remove", {"all": True}),
                tok3,
            )
            assert Path(request(url, "/api/scan_status")["folder"]).resolve() == lib_a.resolve()

            # Case 4: In-flight /api/ph_switch, /api/ph_exception, /api/tomato_mark
            for path_m, body_m, verify_fn in (
                ("/api/ph_switch", {"on": True}, lambda: request(url, "/api/scan_status")["ph_filter"] is False),
                ("/api/ph_exception", {"id": a1_id, "add": True}, lambda: request(url, "/api/ph_rules")["exceptions"] == 0),
                ("/api/tomato_mark", {"id": a1_id, "tomato": True}, lambda: a1_id not in request(url, "/api/tomato_flags", {"ids": [a1_id]})["ids"]),
            ):
                tok_m, _ = pair_device_via_code(url, lan_port, want_token=True)
                run_inflight_revocation(
                    path_m, body_m,
                    lambda: request(url, "/api/lan/remove", {"all": True}),
                    tok_m,
                )
                assert verify_fn(), f"Side effect leaked after pre-commit revocation on {path_m}!"

            # Case 5: In-flight /api/trash/restore and /api/trash/purge
            run_id_now = request(url, "/api/scan_status")["run_id"]
            assert request(url, "/api/delete_images", {"ids": [a1_id], "run_id": run_id_now})["ok"]
            trash_rec_id = request(url, "/api/query", {"source": "trash", "page": 1, "page_size": 20})["items"][0]["id"]

            tok_r, _ = pair_device_via_code(url, lan_port, want_token=True)
            run_inflight_revocation(
                "/api/trash/restore", {"ids": [trash_rec_id], "run_id": run_id_now},
                lambda: request(url, "/api/lan/remove", {"all": True}),
                tok_r,
            )
            assert request(url, "/api/scan_status")["trash_count"] == 1, "Restore must NOT commit after revocation!"

            tok_p, _ = pair_device_via_code(url, lan_port, want_token=True)
            run_inflight_revocation(
                "/api/trash/purge", {"ids": [trash_rec_id], "run_id": run_id_now},
                lambda: request(url, "/api/lan/remove", {"all": True}),
                tok_p,
            )
            assert request(url, "/api/scan_status")["trash_count"] == 1 and (lib_a / "a1.png").exists(), "Purge must NOT commit or unlink after revocation!"

            assert_zero_error_logs(runtime)
    print("PASS Slice 5: deterministic pre-commit revocation blocks all 8 LAN mutations with zero side effects")


def test_slice6_headless_pair_ask_rate_limit_and_wait(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-t7-s6-") as temp:
        home = Path(temp)
        data = home / "state"
        data.mkdir()
        browser_log = home / "pair-ask-browser.log"
        env = {"KOKOMI_TEST_PAIR_ASK_BROWSER_LOG": str(browser_log)}
        with backend(binary, home, data, env=env, args=("--lan-loopback", "--lan-port=0")) as (_, url, runtime):
            st = request(url, "/api/lan/config", {"enabled": True})
            lan_port = st["port"]
            real_code = st["code"]

            # Initial ask_wait?seq=-1 returns immediately with ask_seq=0
            w0 = request(url, "/api/lan/ask_wait?seq=-1")
            assert w0["ask_seq"] == 0 and w0["unconsumed"] is False, w0

            # Start concurrent long-poll waiting for seq != 0
            wait_res = {}

            def wait_worker():
                wait_res["data"] = request(url, "/api/lan/ask_wait?seq=0", timeout=10)

            wt = threading.Thread(target=wait_worker)
            wt.start()
            time.sleep(0.15)

            # POST /api/lan/pair_ask (unauthenticated): NEVER leaks pairing code!
            s, _, b = lan_http(lan_port, "POST", "/api/lan/pair_ask", {}, headers={"User-Agent": "KokomiViewer/2.0 (Android 14; TestPhone)"})
            assert s == 200, (s, b)
            ask_resp = json.loads(b)
            assert ask_resp.get("ok") is True and ask_resp.get("code_left", 0) > 0, ask_resp
            assert "code" not in ask_resp and real_code not in b.decode("utf-8", "replace"), f"pair_ask leaked pairing code: {ask_resp}"

            wt.join(timeout=5)
            assert not wt.is_alive()
            assert wait_res["data"]["ask_seq"] == 1 and wait_res["data"]["unconsumed"] is True, wait_res["data"]
            assert "TestPhone" in wait_res["data"]["ask_name"], wait_res["data"]

            # Headless fallback opened /?lan=ask via test seam
            wait_for(lambda: browser_log.exists() and "/?lan=ask" in browser_log.read_text(), seconds=5)
            assert url + "/?lan=ask" in browser_log.read_text()

            # Immediate second pair_ask from same IP is rate-limited (3s cooldown) and does NOT increment ask_seq
            s2, _, b2 = lan_http(lan_port, "POST", "/api/lan/pair_ask", {}, headers={"User-Agent": "KokomiViewer/2.0 (Android 14; TestPhone)"})
            assert s2 == 200 and json.loads(b2).get("throttled") is True, b2
            assert request(url, "/api/lan/status")["ask"]["ask_seq"] == 1

            # Pairing completes -> clears unconsumed, marks paired=True, increments pair_seq
            before_pair_seq = request(url, "/api/lan/status")["pair_seq"]
            pair_device_via_code(url, lan_port, ua="KokomiViewer/2.0 (Android 14; TestPhone)", want_token=True)
            st_after = request(url, "/api/lan/status")
            assert st_after["pair_seq"] == before_pair_seq + 1, st_after
            assert st_after["ask"]["unconsumed"] is False and st_after["ask"]["paired"] is True, st_after

            assert_zero_error_logs(runtime)
    print("PASS Slice 6a: headless pair_ask non-leak, rate limit, ask_wait persistence, and browser fallback")


def test_slice6_packaged_host_activation_and_release_mobile(host_test_app, release_app):
    from app import isolated_bundle, packaged, verify_bundle

    # Part A: HostActivation CFMessagePort wake across ALL 3 states (cold / closed / open)
    if host_test_app is not None:
        plist = verify_bundle(host_test_app)
        with tempfile.TemporaryDirectory(prefix="kokomi-app-", dir="/tmp") as temp:
            home = Path(temp).resolve()
            os.chmod(home, 0o700)
            app_copy = isolated_bundle(host_test_app, home, plist)
            data = home / "state"
            data.mkdir()
            (data / "tiefsee_filter_config.json").write_text(json.dumps({
                "auto_check_update": False,
                "auto_sync_qce": False,
                "lan_enabled": True,
            }), encoding="utf-8")

            from app import SignedHost
            host = SignedHost(app_copy, home, data, plist["CFBundleExecutable"])
            try:
                args = ["--dev", f"--data-dir={data}", "--port=0", "--host-test", "--no-browser", "--lan-loopback", "--lan-port=0"]
                launcher = subprocess.Popen(
                    ["/usr/bin/open", "-n", "-g", "-W",
                     "--env", f"HOME={home}",
                     "--env", "KOKOMI_DESKTOP_BACKGROUND=1",
                     "--env", "KOKOMI_TEST_LAN_ASK_COOLDOWN_MS=0",
                     str(app_copy), "--args", *args],
                    stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True,
                )
                host.launchers.append((launcher, data))
                host.ready()

                st_lan = request(host.url, "/api/lan/status")
                assert st_lan["listening"] is True, st_lan
                lan_port = st_lan["port"]

                # State (c): Menu-bar-only COLD WebView (no window yet!)
                s0 = host.control("state")
                assert s0["hasWindow"] is False and s0["visible"] is False and s0["pairAskCount"] == 0, s0

                p1, _, b1 = lan_http(lan_port, "POST", "/api/lan/pair_ask", {}, headers={"User-Agent": "KokomiViewer/2.0 (Android 14; ColdWake)"})
                assert p1 == 200 and json.loads(b1).get("ok") is True and "code" not in json.loads(b1), b1

                wait_for(lambda: host.control("state")["visible"] and host.control("state")["pairAskCount"] == 1, seconds=10)
                s1 = host.control("state")
                assert s1["hasWindow"] is True and s1["hasWebView"] is True, s1
                def shown(sequence):
                    return host.javascript(rf"""
                        return typeof pairAsk !== 'undefined' && pairAsk?.seq === {sequence}
                            && document.querySelector('#pairAskModal').style.display === 'flex'
                            && /^\d{{3}} \d{{3}}$/.test(document.querySelector('#pairAskBody .pa-code')?.textContent);
                    """)

                wait_for(lambda: shown(1), seconds=10)
                # Backend retains unconsumed ask sequence so cold-spawned WebView can read code immediately
                st_ask = request(host.url, "/api/lan/status")
                assert st_ask["ask"]["ask_seq"] == 1 and st_ask["ask"]["unconsumed"] is True and len(st_ask["code"]) == 6, st_ask
                # Pair phone -> unconsumed clears & pair_seq increments (driving auto-close)
                pair_device_via_code(host.url, lan_port, ua="KokomiViewer/2.0 (Android 14; ColdWake)", want_token=True)
                st_paired = request(host.url, "/api/lan/status")
                assert st_paired["ask"]["unconsumed"] is False and st_paired["ask"]["paired"] is True, st_paired
                wait_for(lambda: host.javascript(
                    "return document.querySelector('#pairAskModal').style.display === 'none';"
                ), seconds=8)

                # State (b): Closed-to-menu-bar (window != nil, visible == false)
                host.control("close")
                wait_for(lambda: not host.control("state")["visible"], seconds=5)
                assert host.control("state")["hasWindow"] is True

                p2, _, b2 = lan_http(lan_port, "POST", "/api/lan/pair_ask", {}, headers={"User-Agent": "KokomiViewer/2.0 (Android 14; ClosedWake)"})
                assert p2 == 200 and json.loads(b2).get("ok") is True, b2
                wait_for(lambda: host.control("state")["visible"] and host.control("state")["pairAskCount"] == 2, seconds=10)
                wait_for(lambda: shown(2), seconds=5)

                # State (a): Already open / backgrounded (visible == true)
                p3, _, b3 = lan_http(lan_port, "POST", "/api/lan/pair_ask", {}, headers={"User-Agent": "KokomiViewer/2.0 (Android 14; OpenWake)"})
                assert p3 == 200 and json.loads(b3).get("ok") is True, b3
                wait_for(lambda: host.control("state")["visible"] and host.control("state")["pairAskCount"] == 3, seconds=10)
                wait_for(lambda: shown(3), seconds=5)

                assert_zero_error_logs(data)
            finally:
                host.clean_up()
        print("PASS Slice 6b: HostActivation CFMessagePort wakes KokomiMenu across cold / closed / open states")

    # Part B: Production --release (KOKOMI_BUILD_HOST_TESTING=0) embedded /m with zero disk fallback
    if release_app is not None:
        verify_bundle(release_app)
        release_backend = release_app / "Contents/Resources/Backend/Kokomi.Backend"
        with tempfile.TemporaryDirectory(prefix="kokomi-t7-rel-") as temp:
            home = Path(temp)
            data = home / "state"
            data.mkdir()
            assert not (home / "web").exists()
            assert not (release_backend.parent / "web").exists()
            with backend(release_backend, home, data, args=("--lan-loopback", "--lan-port=0")) as (_, url, runtime):
                with urlopen(Request(url + "/m"), timeout=3) as resp:
                    assert resp.status == 200
                    lb_m = resp.read().decode("utf-8", errors="replace")
                assert "/api/m/info" in lb_m and "资源缺失" not in lb_m

                st = request(url, "/api/lan/config", {"enabled": True})
                lan_port = st["port"]
                tok, _ = pair_device_via_code(url, lan_port, want_token=True)
                for p in ("/", "/m"):
                    s, _, b = lan_http(lan_port, "GET", p, cookie=tok)
                    txt = b.decode("utf-8", "replace")
                    assert s == 200 and "/api/m/info" in txt and "资源缺失" not in txt, (p, s)
                assert_zero_error_logs(runtime)
        print("PASS Slice 6c: production --release bundle serves embedded web/mobile.html with zero disk fallback")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("backend", nargs="?", type=Path)
    parser.add_argument("--app", type=Path, help="host-test bundle for native foreground activation")
    parser.add_argument("--release-app", type=Path, help="production bundle with embedded mobile HTML")
    args = parser.parse_args()
    if not (args.backend or args.app or args.release_app):
        parser.error("provide a backend or at least one app bundle")

    if args.backend is not None:
        binary = args.backend.resolve(strict=True)
        test_slice1_default_off_loopback_and_embedded_mobile(binary)
        test_slice2_atomic_pairing_security_matrix_hmac_and_android(binary)
        test_slice3_authenticated_mobile_routes_and_virtual_library_switch(binary)
        test_slice4_mobile_delete_snapshot_binding_and_run_id_rotation(binary)
        test_slice5_pre_commit_revocation_races(binary)
        test_slice5_pre_commit_revocation_races(binary, after_auth=True)
        test_slice6_headless_pair_ask_rate_limit_and_wait(binary)

    if args.app is not None or args.release_app is not None:
        test_slice6_packaged_host_activation_and_release_mobile(
            args.app.resolve(strict=True) if args.app else None,
            args.release_app.resolve(strict=True) if args.release_app else None,
        )


if __name__ == "__main__":
    main()
