"""Exercise the v2 desktop UI against an isolated macOS backend."""
from pathlib import Path
import subprocess
import sys
import tempfile

from host import backend, request, wait_for
from images import scan, scramble_square
from v2_query_and_ph import _embed_stealth, _rich_scene, _wait_bg_ready
from v2_lan_mobile import save_ai_png, test_slice3_authenticated_mobile_routes_and_virtual_library_switch


def test(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-v2-ui-") as temp:
        home = Path(temp).resolve()
        libraries = [home / name for name in ("all", "ai", "novelai", "fresh")]
        for i, folder in enumerate(libraries):
            folder.mkdir()
            save_ai_png(folder / "fixture.png", prompt="blue hair", seed=i + 1)
        (home / "export").mkdir()
        save_ai_png(libraries[-1] / "prompt.png", prompt="blue hair", seed=7, color=(240, 30, 50))
        with backend(binary, home, home / "state", args=("--lan-loopback", "--lan-port=0")) as (_, url, _):
            for folder in reversed(libraries):
                records = scan(url, folder)
                assert request(url, "/api/folder_favs/add", {"path": str(folder)}).get("ok")
                if folder == libraries[1]:
                    request(url, "/api/star", {"ids": [records["fixture.png"]["id"]], "starred": True})
            subprocess.run(
                ["node", str(Path(__file__).with_suffix(".mjs")), url, str(home)],
                timeout=150, check=True,
            )


def test_audit_recovered_tomato_models(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-audit-a8-", dir="/tmp") as temp:
        home = Path(temp).resolve()
        lib = home / "lib"
        lib.mkdir()
        hidden = _embed_stealth(_rich_scene(511), {
            "Software": "NovelAI", "Source": "NovelAI Diffusion V4.5 C02D4F98",
            "Description": "recovered model fixture", "Comment": '{"prompt":"recovered model fixture", "steps":28}',
        })
        scramble_square(hidden).save(lib / "recovered.png", format="PNG")
        with backend(binary, home, home / "state") as (_, url, runtime):
            scan(url, lib)
            _wait_bg_ready(url, want_tomato_done=True, seconds=30)
            wait_for(lambda: any(i["name"] == "recovered.png" and i["source"] == "novelai"
                for i in request(url, "/api/query", {"source": "tomato"})["items"]), seconds=20)
            subprocess.run(["node", str(Path(__file__).with_suffix(".mjs")), url, str(home), "--tomato"],
                timeout=60, check=True)
            log = runtime / "运行日志.log"
            assert "[ERROR]" not in log.read_text(encoding="utf-8-sig")


if __name__ == "__main__":
    binary = Path(sys.argv[1]).resolve()
    test_audit_recovered_tomato_models(binary)
    test(binary)
    test_slice3_authenticated_mobile_routes_and_virtual_library_switch(binary)
