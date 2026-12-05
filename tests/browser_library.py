"""Launch the library-state regression in an isolated Chrome profile."""
import os
from pathlib import Path
import subprocess
import sys
import tempfile

from host import backend, wait_for
from images import scan
from library import make_libraries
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
        home = Path(temp)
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


if __name__ == "__main__":
    binary = Path(sys.argv[1]).resolve()
    if sys.argv[2:] == ["--qq-privacy"]:
        test_qq_privacy(binary)
    else:
        if os.environ.get("KOKOMI_SKIP_BROWSER") != "1":
            test_qq_privacy(binary)
        test(binary)
