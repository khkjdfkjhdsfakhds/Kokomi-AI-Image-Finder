"""Exercise desktop transfers and links in the isolated signed WebKit app."""
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
import shutil
import subprocess
from pathlib import Path
import sys
import tempfile
from threading import Thread

from PIL import Image

from app import isolated_bundle, packaged, verify_bundle, wait_for_web_ui
from host import request, wait_for
from images import drop, picture, scan, scramble_square, stealth
from library import make_libraries


def select(host, id):
    wait_for(lambda: host.javascript(f"""
        const card = document.querySelector('#grid .card[data-id="{id}"]');
        card?.click();
        return !!card;
    """))


def click(host, selector):
    assert host.javascript(f"""
        const control = document.querySelector({json.dumps(selector)});
        control?.click();
        return !!control;
    """)


def saved(host, path):
    def exported_file_and_confirmation():
        return path.is_file() and host.javascript(f"""
            const text = document.querySelector('#toastWrap').textContent;
            return text.includes('已保存到下载目录') && text.includes({json.dumps(path.name)});
        """)
    try:
        wait_for(exported_file_and_confirmation, seconds=6)
    except AssertionError as error:
        raise AssertionError((sorted(p.name for p in path.parent.iterdir()), host.javascript(
            "return document.querySelector('#toastWrap').textContent;"))) from error


def seed_all_source(host, library):
    # Drag fixtures deliberately contain ordinary pictures as well as metadata-bearing ones.
    folder = str(library.resolve())
    state = json.dumps({"folder": folder, "source": "all"})
    host.javascript(f"localStorage.setItem({json.dumps('tf_library_state:' + folder)}, {json.dumps(state)});")


def workflow(host, library, records, nodes):
    downloads = host.home / "Downloads"
    existing = downloads / "comfy_api.json"
    existing.write_bytes(b"existing file")
    select(host, records["comfy.png"]["id"])
    result = downloads / "comfy_api (1).json"
    workflow_button = '#sideRel button[onclick="exportWorkflow()"]'
    wait_for(lambda: host.javascript(f"return !!document.querySelector({json.dumps(workflow_button)});"))
    click(host, workflow_button)
    saved(host, result)
    assert json.loads(result.read_bytes()) == nodes
    result = downloads / "comfy_api (2).json"
    click(host, workflow_button)
    saved(host, result)
    assert json.loads(result.read_bytes()) == nodes
    assert len(list(downloads.iterdir())) == 3
    assert existing.read_bytes() == b"existing file"
    print("PASS real WKWebView HTTP workflow download, confirmation and existing file intact")


def metadata_png(host, library, records, nodes):
    downloads = host.home / "Downloads"
    existing = downloads / "角色_with_meta.png"
    existing.write_bytes(b"existing image")
    select(host, records["角色.png"]["id"])
    click(host, "#btnExportPng")
    result = downloads / "角色_with_meta (1).png"
    saved(host, result)
    assert "浏览器的下载目录" not in host.javascript("return document.querySelector('#toastWrap').textContent;")
    assert existing.read_bytes() == b"existing image"
    with Image.open(result) as image:
        assert image.format == "PNG" and image.text["Software"] == "NovelAI"
    exported = drop(host.url, result)
    assert request(host.url, f"/api/prompt_detail?id={exported['id']}")["positive"] == "cat, long hair, 青空"
    print("PASS real WKWebView blob export, NovelAI metadata, and existing file intact")


def restored_download(host, library, records, nodes):
    id = records["混淆.png"]["id"]
    wait_for(lambda: any(item["id"] == id and item.get("tomato") for item in
                         request(host.url, "/api/query", {})["items"]))
    select(host, id)
    wait_for(lambda: host.javascript("return !!document.querySelector('#sideTomato a[download]');"))
    click(host, "#sideTomato a[download]")
    result = host.home / "Downloads" / "混淆_已还原.png"
    saved(host, result)
    with Image.open(result) as image:
        assert image.format == "PNG" and image.convert("RGBA").tobytes() == stealth(picture(), True).tobytes()
    print("PASS real WKWebView HTTP restored Tomato PNG with exact recovered pixels")


def browser_links(host, library, records, nodes):
    requests = []
    class Unvisited(BaseHTTPRequestHandler):
        def do_GET(self):
            requests.append(self.path)
            self.send_response(204)
            self.end_headers()

    with ThreadingHTTPServer(("127.0.0.1", 0), Unvisited) as other:
        thread = Thread(target=other.serve_forever)
        thread.start()
        try:
            base = f"http://127.0.0.1:{other.server_port}"
            popup, new_tab, same_window = [base + path for path in (
                "/qce/auth?token=synthetic", "/releases", "/help")]
            host.javascript(f"""
                setTimeout(() => window.open({json.dumps(popup)}, '_blank', 'noopener'), 20);
            """)
            wait_for(lambda: host.control("browser") == [popup], seconds=5)
            for url, target in ((new_tab, "_blank"), (same_window, "_self")):
                host.javascript(f"""
                    const link = document.createElement('a');
                    link.href = {json.dumps(url)};
                    link.target = {json.dumps(target)};
                    document.body.append(link);
                    link.click();
                    link.remove();
                    return true;
                """)
            wait_for(lambda: host.control("browser") == [popup, new_tab, same_window])
            assert host.javascript(f"""
                const frame = document.createElement('iframe');
                frame.srcdoc = '<script>window.open(' + {json.dumps(json.dumps(base + "/unexpected"))}
                    + ', "_blank");<\/script>';
                await new Promise(resolve => {{
                    frame.onload = resolve;
                    document.body.append(frame);
                }});
                frame.remove();
                window.open('file:///should-not-open', '_blank');
                await new Promise(resolve => setTimeout(resolve, 250));
                return true;
            """)
            assert host.control("browser") == [popup, new_tab, same_window]
            assert not requests
            assert host.javascript("return location.href;") == host.url + "/"
            host.control("status", action="openWeb")
            wait_for(lambda: host.control("browser") == [popup, new_tab, same_window, host.url])
            print("PASS async window.open, target=_blank, ordinary link and menu browser handoffs")
        finally:
            other.shutdown()
            thread.join()


def card_gesture(host, id):
    selector = json.dumps(f'#grid .card[data-id="{id}"]')
    point = wait_for(lambda: host.javascript(f"""
        const card = document.querySelector({selector});
        if (!card) return null;
        card.scrollIntoView({{block: 'nearest'}});
        const box = card.querySelector('.thumb-box').getBoundingClientRect();
        return [box.left + box.width / 2, box.top + box.height / 2];
    """))
    host.control("dragGesture", point=point)
    return selector


def dragged_file(host, id):
    selector = card_gesture(host, id)
    host.javascript(f"""
        const card = document.querySelector({selector});
        const dataTransfer = new DataTransfer();
        card.dispatchEvent(new DragEvent('dragstart', {{ bubbles: true, cancelable: true, dataTransfer }}));
        return true;
    """)
    def native_file_url():
        return host.control("draggedFiles")
    paths = wait_for(native_file_url, seconds=5)
    assert len(paths) == 1, paths
    return Path(paths[0]).resolve()


def original_drag(host, library, records, nodes):
    source = library / "隐写.jpg"
    id = records[source.name]["id"]
    payload = dragged_file(host, id)
    assert payload.is_relative_to(host.home) and payload.name == "隐写.png", payload
    assert payload.read_bytes() == source.read_bytes()
    item = drop(host.url, payload)
    assert request(host.url, f"/api/prompt_detail?id={item['id']}")["positive"] == "青空, test character"
    gif_source = library / "假装动图.jpg"
    gif_payload = dragged_file(host, records[gif_source.name]["id"])
    assert gif_payload.is_relative_to(host.home) and gif_payload.name == "假装动图.gif", gif_payload
    assert gif_payload.read_bytes() == gif_source.read_bytes()
    print("PASS native NSDraggingSession file URL, corrected .png/.gif, original bytes and Stealth metadata")


def restored_drag(host, library, records, nodes):
    source = library / "混淆.png"
    id = records[source.name]["id"]
    wait_for(lambda: any(item["id"] == id and item.get("tomato") for item in
                         request(host.url, "/api/query", {})["items"]))
    payload = dragged_file(host, id)
    assert payload.is_relative_to(host.home) and payload.name == "混淆_已还原.png", payload
    assert payload.read_bytes() != source.read_bytes()
    with Image.open(payload) as image:
        assert image.format == "PNG" and image.convert("RGBA").tobytes() == stealth(picture(), True).tobytes()
    item = drop(host.url, payload)
    assert request(host.url, f"/api/prompt_detail?id={item['id']}")["positive"] == "青空, test character"
    print("PASS native NSDraggingSession restored Tomato PNG with exact pixels and recovered metadata")


def webkit_drop_in(host, library, records, nodes):
    source = host.home / "包外拖入.png"
    shutil.copyfile(library / "混淆.png", source)
    initial = {p: p.read_bytes() for p in [source, *library.rglob("*.png"), *library.glob("*.jpg")]}
    assert host.control("dropFiles", names=[source.name])
    wait_for(lambda: host.javascript("""
        return document.querySelector('#lightbox')?.classList.contains('with-info') &&
            document.querySelector('#sideDetail')?.textContent.includes('青空, test character');
    """))
    assert host.javascript("return selectedItem.untomato;")
    assert set(records) == {item["name"] for item in request(host.url, "/api/query", {})["items"]}
    assert all(p.read_bytes() == contents for p, contents in initial.items())
    print("PASS AppKit drop callbacks into real WKWebView, restored metadata and unchanged library")


def wait_for_settled_library(host, min_anim=1, expect_tomato=True):
    wait_for(lambda: (
        (st := request(host.url, "/api/scan_status"))
        and not st.get("scanning")
        and not st.get("reconciling")
        and st.get("anim_total", 0) >= min_anim
        and st.get("anim_done") == st.get("anim_total")
        and not st.get("anim_running")
        and (not expect_tomato or st.get("tomato_total", 0) > 0)
        and st.get("tomato_done") == st.get("tomato_total")
        and not st.get("tomato_running")
    ), seconds=20)
    host.javascript("if (typeof bgSyncCheck === 'function') await bgSyncCheck(); return true;")


def side_gesture(host):
    point = wait_for(lambda: host.javascript("""
        const img = document.querySelector('#sideImg');
        if (!img || getComputedStyle(img).display === 'none' || !img.complete || !img.naturalWidth) return null;
        const box = img.getBoundingClientRect();
        if (box.width < 10 || box.height < 10) return null;
        return [box.left + box.width / 2, box.top + box.height / 2];
    """))
    host.control("dragGesture", point=point)


def side_dragged_file(host):
    side_gesture(host)
    host.javascript("""
        const img = document.querySelector('#sideImg');
        const dataTransfer = new DataTransfer();
        img.dispatchEvent(new DragEvent('dragstart', { bubbles: true, cancelable: true, dataTransfer }));
        return true;
    """)
    paths = wait_for(lambda: host.control("draggedFiles"), seconds=5)
    assert len(paths) == 1, paths
    return Path(paths[0]).resolve()


def side_drag(host, library, records, nodes):
    source = library / "隐写.jpg"
    select(host, records[source.name]["id"])
    payload = side_dragged_file(host)
    assert payload.is_relative_to(host.home) and payload.name == "隐写.png", payload
    assert payload.read_bytes() == source.read_bytes()
    item = drop(host.url, payload)
    assert request(host.url, f"/api/prompt_detail?id={item['id']}")["positive"] == "青空, test character"

    tomato_source = library / "混淆.png"
    tomato_id = records[tomato_source.name]["id"]
    wait_for(lambda: any(item["id"] == tomato_id and item.get("tomato") for item in
                         request(host.url, "/api/query", {})["items"]))
    # Wait for UI version poll or re-select so #sideImg reflects restored tomato state
    host.javascript("if (typeof bgSyncCheck === 'function') await bgSyncCheck(); return true;")
    wait_for(lambda: host.javascript(f"""
        const card = document.querySelector('#grid .card[data-id="{tomato_id}"]');
        if (!card) return false;
        card.click();
        return !!selectedItem && selectedItem.id === {tomato_id} && !!selectedItem.tomato;
    """))
    tomato_payload = side_dragged_file(host)
    assert tomato_payload.is_relative_to(host.home) and tomato_payload.name == "混淆_已还原.png", tomato_payload
    assert tomato_payload.read_bytes() != tomato_source.read_bytes()
    with Image.open(tomato_payload) as image:
        assert image.format == "PNG" and image.convert("RGBA").tobytes() == stealth(picture(), True).tobytes()
    tomato_item = drop(host.url, tomato_payload)
    assert request(host.url, f"/api/prompt_detail?id={tomato_item['id']}")["positive"] == "青空, test character"
    print("PASS right-panel #sideImg native drag for Stealth PNG and restored Tomato PNG")


def side_drag_cancel_and_cleanup(host, library, records, nodes):
    other_lib = host.home / "切换拖拽库"
    other_lib.mkdir(exist_ok=True)
    picture().save(other_lib / "other.png")
    seed_all_source(host, other_lib)

    stealth_id = records["隐写.jpg"]["id"]
    tomato_id = records["混淆.png"]["id"]
    wait_for(lambda: any(item["id"] == tomato_id and item.get("tomato") for item in
                         request(host.url, "/api/query", {})["items"]))
    host.javascript("if (typeof bgSyncCheck === 'function') await bgSyncCheck(); return true;")
    wait_for(lambda: host.javascript(f"""
        const card = document.querySelector('#grid .card[data-id="{stealth_id}"]');
        if (!card) return false;
        card.click();
        return !!selectedItem && selectedItem.id === {stealth_id};
    """))

    # 1. Mid-prep cancellation on selection change
    host.control("dragDelay", ms=450)
    try:
        side_gesture(host)
        host.javascript("""
            const img = document.querySelector('#sideImg');
            const dataTransfer = new DataTransfer();
            img.dispatchEvent(new DragEvent('dragstart', { bubbles: true, cancelable: true, dataTransfer }));
            return true;
        """)
        wait_for(lambda: host.control("dragStatus")["preparing"])
        select(host, tomato_id)
        wait_for(lambda: not host.control("dragStatus")["preparing"])
        host.javascript("await new Promise(r => setTimeout(r, 550)); return true;")
        assert not host.control("draggedFiles")
        assert not list((host.data / "drag-cache").glob("*"))

        # 2. Mid-prep cancellation on library switch
        wait_for(lambda: host.javascript("return !!document.querySelector('#sideImg') && document.querySelector('#sideImg').complete && document.querySelector('#sideImg').naturalWidth > 0;"))
        side_gesture(host)
        host.javascript("""
            const img = document.querySelector('#sideImg');
            const dataTransfer = new DataTransfer();
            img.dispatchEvent(new DragEvent('dragstart', { bubbles: true, cancelable: true, dataTransfer }));
            return true;
        """)
        wait_for(lambda: host.control("dragStatus")["preparing"])
        host.javascript(f"""
            document.querySelector('#folderInput').value = {json.dumps(str(other_lib))};
            startScan();
            return true;
        """)
        wait_for(lambda: not host.control("dragStatus")["preparing"])
        wait_for(lambda: host.javascript("return !isScanning && currentItems.length === 1 && currentItems[0].name === 'other.png';"))
        wait_for_settled_library(host, min_anim=1, expect_tomato=False)
        host.javascript("await new Promise(r => setTimeout(r, 550)); return true;")
        assert not host.control("draggedFiles")
        assert not list((host.data / "drag-cache").glob("*"))
    finally:
        host.control("dragDelay", ms=0)

    # 3. After library switch + bounded grace cleanup, a fresh drag succeeds and cleans up after grace
    host.control("dragGrace", seconds=0.8)
    try:
        other_id = host.javascript("return currentItems[0].id;")
        select(host, other_id)
        payload = side_dragged_file(host)
        assert payload.name == "other.png" and payload.read_bytes() == (other_lib / "other.png").read_bytes()
        wait_for(lambda: not list((host.data / "drag-cache").glob("*")), seconds=5)
    finally:
        host.control("dragGrace", seconds=120.0)
    print("PASS mid-prep drag cancel on selection/library switch and bounded drag-cache grace cleanup")


def bridge_boundary(host, library, records, nodes):
    id = records["隐写.jpg"]["id"]
    card_gesture(host, id)
    assert host.javascript(f"""
        const bridge = window.webkit.messageHandlers.kokomiGridDrag;
        for (const payload of [
            {{id: {id}}},
            {{id: {id}, dragSeq: 0, source: 'side', pageVersion: 0}},
            {{id: {id}, dragSeq: 1, source: 'other', pageVersion: 0}},
            {{id: {id}, dragSeq: 1, source: 'side', pageVersion: -1}},
            '/fixture/forbidden.png', '{id}', -1, 1.5, true
        ])
            bridge.postMessage(payload);
        const frame = document.createElement('iframe');
        frame.srcdoc = '<script>window.webkit.messageHandlers.kokomiGridDrag.postMessage({id});<\/script>';
        await new Promise(resolve => {{
            frame.onload = resolve;
            document.body.append(frame);
        }});
        const hasBridge = !!frame.contentWindow.webkit?.messageHandlers?.kokomiGridDrag;
        frame.remove();
        await new Promise(resolve => setTimeout(resolve, 350));
        return hasBridge;
    """)
    assert not host.control("draggedFiles")
    assert not list((host.data / "drag-cache").glob("*"))

    # Stale pageVersion guard: first establish a higher pageVersion, then send an older pageVersion.
    pv = host.javascript("return lastDataVersion || 1;")
    if pv > 0:
        shutil.copyfile(library / "隐写.jpg", library / "版本新图.jpg")
        wait_for(lambda: host.javascript("""
            if (typeof bgSyncCheck === 'function') bgSyncCheck();
            return currentItems.some(x => x.name === '版本新图.jpg');
        """))
        select(host, id)
        side_gesture(host)
        host.javascript(f"""
            const bridge = window.webkit.messageHandlers.kokomiGridDrag;
            const cancel = window.webkit.messageHandlers.kokomiGridDragCancel;
            cancel.postMessage({{ dragSeq: ++nativeDragSeq, pageVersion: lastDataVersion, reason: 'version-bump' }});
            bridge.postMessage({{ id: {id}, dragSeq: ++nativeDragSeq, source: 'side', pageVersion: {pv - 1} }});
            await new Promise(resolve => setTimeout(resolve, 350));
            return true;
        """)
        assert not host.control("draggedFiles")
        assert not list((host.data / "drag-cache").glob("*"))

    # Idle library switch MUST reset latestPageVersion even when no drag was active.
    pv_reset_lib = host.home / "页版本重置图库"
    pv_reset_lib.mkdir(exist_ok=True)
    picture().save(pv_reset_lib / "pv_other.png")
    seed_all_source(host, pv_reset_lib)
    select(host, id)
    side_gesture(host)
    host.javascript(f"""
        const bridge = window.webkit.messageHandlers.kokomiGridDrag;
        const cancel = window.webkit.messageHandlers.kokomiGridDragCancel;
        cancel.postMessage({{ dragSeq: ++nativeDragSeq, pageVersion: 999999, reason: 'test-high-pv' }});
        bridge.postMessage({{ id: {id}, dragSeq: ++nativeDragSeq, source: 'side', pageVersion: 1 }});
        await new Promise(resolve => setTimeout(resolve, 350));
        return true;
    """)
    assert not host.control("draggedFiles"), "Stale pageVersion 1 must be rejected while latestPageVersion=999999"

    host.javascript(f"""
        document.querySelector('#folderInput').value = {json.dumps(str(pv_reset_lib))};
        startScan();
        return true;
    """)
    wait_for(lambda: host.javascript("return !isScanning && currentItems.length === 1 && currentItems[0].name === 'pv_other.png';"))
    wait_for_settled_library(host, min_anim=1, expect_tomato=False)
    other_id = host.javascript("return currentItems[0].id;")
    select(host, other_id)
    side_gesture(host)
    host.javascript(f"""
        window.webkit.messageHandlers.kokomiGridDrag.postMessage({{
            id: {other_id}, dragSeq: ++nativeDragSeq, source: 'side', pageVersion: 1
        }});
        return true;
    """)
    wait_for(lambda: len(host.control("draggedFiles")) == 1, seconds=5)
    assert Path(host.control("draggedFiles")[0]).name == "pv_other.png"
    print("PASS native drag rejects paths, non-integer IDs, stale pageVersion, child-frame requests, and resets pageVersion on idle library switch")


def drag_session_and_mtime_conflict(host, library, records, nodes):
    import urllib.error
    from urllib.request import urlopen

    target_it = next(x for x in request(host.url, "/api/query", {"source": "all"})["items"] if x["name"] == "隐写.jpg")
    id = target_it["id"]
    real_mtime = str(target_it["mtime"])
    bad_mtime = str(int(real_mtime) - 999)

    # 1) Direct HTTP /api/img?expected_mtime check: matching succeeds (200), mismatched returns 409 Conflict
    with urlopen(f"{host.url}/api/img?id={id}&dl=1&expected_mtime={real_mtime}", timeout=5) as resp:
        assert resp.status == 200
    try:
        urlopen(f"{host.url}/api/img?id={id}&dl=1&expected_mtime={bad_mtime}", timeout=5)
        raise AssertionError("Expected HTTP 409 on mismatched expected_mtime")
    except urllib.error.HTTPError as err:
        assert err.code == 409, f"Expected 409 Conflict, got {err.code}"
        body = json.loads(err.read().decode("utf-8"))
        assert body.get("conflict") is True, body

    # 2) Stale JS mtime sent via postNativeDrag aborts cleanly on 409 without staging drag file
    select(host, id)
    side_gesture(host)
    host.javascript(f"""
        const origMtime = selectedItem.mtime;
        selectedItem.mtime = {json.dumps(bad_mtime)};
        postNativeDrag(selectedItem, 'side');
        selectedItem.mtime = origMtime;
        await new Promise(r => setTimeout(r, 400));
        return true;
    """)
    assert not host.control("draggedFiles"), "Stale expected_mtime must fail with 409 and never stage drag file"
    assert not list((host.data / "drag-cache").glob("*"))

    # 3) Bump latestPageVersion/lastCancelledSeq, verify rejection, then Cmd+R reload resets session
    assert host.javascript("return typeof nativeDragPageSession === 'string' && nativeDragPageSession.length > 0;")
    host.javascript(f"""
        window.webkit.messageHandlers.kokomiGridDragCancel.postMessage({{
            dragSeq: 500, pageVersion: 999999, pageSession: nativeDragPageSession, reason: 'test-bump'
        }});
        window.webkit.messageHandlers.kokomiGridDrag.postMessage({{
            id: {id}, dragSeq: 1, source: 'side', pageVersion: 1, pageSession: nativeDragPageSession, expectedMtime: {json.dumps(real_mtime)}
        }});
        await new Promise(r => setTimeout(r, 350));
        return true;
    """)
    assert not host.control("draggedFiles"), "Same-session low seq/pv must still be blocked"

    prev_session = host.javascript("return nativeDragPageSession;")
    assert host.control("key", key="r")
    wait_for(lambda: host.javascript(f"return typeof nativeDragPageSession === 'string' && nativeDragPageSession !== {json.dumps(prev_session)};"))
    wait_for_web_ui(host)
    wait_for(lambda: host.javascript("return currentItems.some(x => x.id === " + str(id) + ");"))
    select(host, id)
    side_gesture(host)
    host.javascript(f"""
        window.webkit.messageHandlers.kokomiGridDrag.postMessage({{
            id: {id}, dragSeq: 1, source: 'side', pageVersion: 1, pageSession: nativeDragPageSession, expectedMtime: {json.dumps(real_mtime)}
        }});
        return true;
    """)
    wait_for(lambda: len(host.control("draggedFiles")) == 1, seconds=5)
    print("PASS Item 17b expected_mtime HTTP 409 guard and pageSession/Cmd+R reload drag state reset")


def browser_drag(host, library, records, nodes):
    folder = host.home / "浏览器图库"
    folder.mkdir()
    plain = folder / "plain.png"
    picture().save(plain)
    disguised = Path(shutil.copyfile(library / "隐写.jpg", folder / "隐写.jpg"))
    dropped = Path(shutil.copyfile(library / "混淆.png", host.home / "scrambled.png"))
    scan(host.url, folder, fast_alpha=False)
    subprocess.run(["node", str(Path(__file__).with_name("drag-browser.mjs")), host.url,
                    str(host.home), str(dropped), str(plain), str(disguised)],
                   env={**os.environ, "HOME": str(host.home)}, check=True, timeout=65)


def test(app, case):
    plist = verify_bundle(app)
    with tempfile.TemporaryDirectory(prefix="kokomi-app-", dir="/tmp") as tmp:
        home = Path(tmp).resolve()
        app = isolated_bundle(app, home, plist)
        library, _, nodes = make_libraries(home)
        alpha = stealth(picture(), True)
        alpha.save(library / "隐写.jpg", format="PNG", compress_level=0)
        g1 = Image.new("RGB", (64, 64), (240, 50, 50))
        g2 = Image.new("RGB", (64, 64), (50, 50, 240))
        g1.save(library / "假装动图.jpg", format="GIF", save_all=True, append_images=[g2], duration=100, loop=0)
        scramble_square(alpha).save(library / "混淆.png", compress_level=0)
        (home / "Downloads").mkdir()
        with packaged(app, home, home / "state", plist) as (host, launcher):
            wait_for_web_ui(host)
            seed_all_source(host, library)
            records = scan(host.url, library, fast_alpha=False)
            wait_for_settled_library(host, min_anim=1, expect_tomato=True)
            host.javascript("location.reload();")
            wait_for_web_ui(host)
            case(host, library, records, nodes)
            host.control("status", action="quit")
            host.exited(launcher)
            print("PASS clean signed host/backend exit")


if __name__ == "__main__":
    cases = {case.__name__: case for case in (
        workflow, metadata_png, restored_download, browser_links, original_drag, restored_drag,
        side_drag, side_drag_cancel_and_cleanup, webkit_drop_in, bridge_boundary,
        drag_session_and_mtime_conflict, browser_drag)}
    default_cases = [name for name in cases if name != "browser_drag"]
    for name in sys.argv[2:] or default_cases:
        test(Path(sys.argv[1]).resolve(), cases[name])
