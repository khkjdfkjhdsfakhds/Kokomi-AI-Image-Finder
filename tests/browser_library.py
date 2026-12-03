"""Launch the library-state regression in an isolated Chrome profile."""
from pathlib import Path
import subprocess
import sys
import tempfile

from host import backend
from images import scan
from library import make_libraries


def test(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-library-browser-") as temp:
        home = Path(temp)
        a, b, _ = make_libraries(home)
        with backend(binary, home, home / "state") as (_, url, _):
            scan(url, b)
            scan(url, a)
            subprocess.run(["node", str(Path(__file__).with_name("library-browser.mjs")),
                            url, str(home)], timeout=75, check=True)


if __name__ == "__main__":
    test(Path(sys.argv[1]).resolve())
