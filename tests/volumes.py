"""Mount writable scratch disk images and always detach them after verification."""
from contextlib import contextmanager
from pathlib import Path
import subprocess


@contextmanager
def volume(scratch, filesystem, size="40m"):
    image = scratch / "fixtures.dmg"
    mount = scratch / "mounted"
    mount.mkdir()
    subprocess.run(["hdiutil", "create", "-quiet", "-size", size, "-fs", filesystem,
                    "-volname", "KOKOMI_TEST", str(image)], check=True, timeout=30)
    subprocess.run(["hdiutil", "attach", "-quiet", "-nobrowse", "-mountpoint", str(mount),
                    str(image)], check=True, timeout=30)
    try:
        yield mount
    finally:
        subprocess.run(["hdiutil", "detach", str(mount), "-quiet"], check=True, timeout=30)
        Path(image).unlink()
        mount.rmdir()
