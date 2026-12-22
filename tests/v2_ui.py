"""Exercise the v2 desktop UI against an isolated macOS backend."""
from pathlib import Path
import subprocess
import sys
import tempfile

from host import backend, request
from images import scan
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


if __name__ == "__main__":
    binary = Path(sys.argv[1]).resolve()
    test(binary)
    test_slice3_authenticated_mobile_routes_and_virtual_library_switch(binary)
