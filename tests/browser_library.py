"""Launch the library-state regression in an isolated Chrome profile."""
import os
from pathlib import Path
import subprocess
import sys
import tempfile

from host import backend, wait_for
from images import scan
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


if __name__ == "__main__":
    binary = Path(sys.argv[1]).resolve()
    if sys.argv[2:] == ["--qq-privacy"]:
        test_qq_privacy(binary)
    else:
        if os.environ.get("KOKOMI_SKIP_BROWSER") != "1":
            test_qq_privacy(binary)
            test_multi_account_browser(binary)
        test(binary)
