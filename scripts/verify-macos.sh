#!/bin/bash
set -euo pipefail

project_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$project_dir"
export KOKOMI_CODESIGN_IDENTITY="${KOKOMI_CODESIGN_IDENTITY:--}"
python3 -c 'import PIL' || { echo "Install Pillow in the Python environment used for verification." >&2; exit 1; }

scratch="$(mktemp -d "${TMPDIR:-/tmp}/kokomi-verification.XXXXXX")"
qce_pid=""
cleanup() {
    # Let the independent QCE runner close its own fixtures before deleting scratch.
    if [[ -n "$qce_pid" ]]; then
        wait "$qce_pid" || true
        cat "$scratch/qce.log"
    fi
    python3 - "$scratch" <<'PY'
import shutil
import sys
shutil.rmtree(sys.argv[1])
PY
}
trap cleanup EXIT
mkdir -p "$scratch/runtime"
chmod 700 "$scratch" "$scratch/runtime"
export TMPDIR="$scratch/runtime"
export KOKOMI_API_EVIDENCE="$scratch/http-routes.txt"

if [[ "${KOKOMI_SKIP_BROWSER:-0}" == "1" && "${KOKOMI_ALLOW_SKIP_BROWSER:-0}" != "1" ]]; then
    echo "ERROR: KOKOMI_SKIP_BROWSER=1 requires explicit KOKOMI_ALLOW_SKIP_BROWSER=1." >&2
    exit 1
fi
if [[ "${KOKOMI_SKIP_KEYBOARD:-0}" == "1" && "${KOKOMI_ALLOW_SKIP_KEYBOARD:-0}" != "1" ]]; then
    echo "ERROR: KOKOMI_SKIP_KEYBOARD=1 requires explicit KOKOMI_ALLOW_SKIP_KEYBOARD=1." >&2
    exit 1
fi
if [[ -n "${KOKOMI_CHROME:-}" ]]; then
    if [[ ! -x "$KOKOMI_CHROME" ]]; then echo "KOKOMI_CHROME must point to an executable." >&2; exit 1; fi
else
    for browser in "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome" \
        "/Applications/Google Chrome Beta.app/Contents/MacOS/Google Chrome Beta" \
        "/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge"; do
        if [[ -x "$browser" ]]; then export KOKOMI_CHROME="$browser"; break; fi
    done
fi
if [[ -z "${KOKOMI_CHROME:-}" ]]; then
    if [[ "${KOKOMI_ALLOW_SKIP_BROWSER:-0}" == "1" ]]; then
        export KOKOMI_SKIP_BROWSER=1
        echo "SKIP Chrome/Edge UI automation (KOKOMI_ALLOW_SKIP_BROWSER=1; no Chromium executable found)."
    else
        echo "ERROR: No Chromium executable found (set KOKOMI_CHROME or pass KOKOMI_ALLOW_SKIP_BROWSER=1 to skip browser checks)." >&2
        exit 1
    fi
fi

KOKOMI_BUILD_HOST_TESTING=1 ./scripts/build-macos.sh "$scratch/output"
app="$scratch/output/Kokomi-AI-Image-Finder.app"
backend="$app/Contents/Resources/Backend/Kokomi.Backend"
test_count=0

# The backend QCE suite uses private data directories and loopback servers.
# Keep its evidence and output separate while the other suites run.
echo "Running tests/qce.py (isolated background suite)"
KOKOMI_API_EVIDENCE="$scratch/qce-routes.txt" /usr/bin/time -p python3 -u tests/qce.py "$backend" >"$scratch/qce.log" 2>&1 &
qce_pid=$!

run() {
    local test="$1"
    shift
    echo "Running tests/$test.py"
    /usr/bin/time -p python3 -u "tests/$test.py" "$@"
    test_count=$((test_count + 1))
}
for test in host images library browser_library desktop viewer qq update contracts; do
    run "$test" "$backend"
done
for test in v2_migration v2_trash v2_metadata v2_same_and_stars v2_query_and_ph v2_batch_manifest v2_adapters_qce v2_ui; do
    run "$test" "$backend"
done
run app "$app"
if [[ "${KOKOMI_ALLOW_SKIP_KEYBOARD:-0}" != "1" ]]; then
    echo "Running tests/app.py --keyboard"
    /usr/bin/time -p python3 -u tests/app.py "$app" --keyboard
    test_count=$((test_count + 1))
else
    echo "SKIP keyboard responder check (KOKOMI_ALLOW_SKIP_KEYBOARD=1)"
fi
echo "Running tests/app-desktop.py signed WebKit integration"
/usr/bin/time -p python3 -u tests/app-desktop.py "$app"
test_count=$((test_count + 1))
qce_status=0
wait "$qce_pid" || qce_status=$?
qce_pid=""
cat "$scratch/qce.log"
if [[ "$qce_status" != "0" ]]; then exit "$qce_status"; fi
cat "$scratch/qce-routes.txt" >> "$KOKOMI_API_EVIDENCE"
test_count=$((test_count + 1))
echo "Running tests/qce.py browser integration"
/usr/bin/time -p python3 -u tests/qce.py "$backend" browser
test_count=$((test_count + 1))
echo "Running tests/qce.py signed WebKit integration"
/usr/bin/time -p python3 -u tests/qce.py "$app" signed
test_count=$((test_count + 1))

echo "Building production bundle (KOKOMI_BUILD_HOST_TESTING=0) for --release verification"
KOKOMI_BUILD_HOST_TESTING=0 ./scripts/build-macos.sh "$scratch/release-output"
release_app="$scratch/release-output/Kokomi-AI-Image-Finder.app"
echo "Running tests/app.py --release"
/usr/bin/time -p python3 -u tests/app.py "$release_app" --release
test_count=$((test_count + 1))
run v2_lan_mobile "$backend" --app "$app" --release-app "$release_app"

python3 - "$scratch" <<'PY'
from pathlib import Path
import re
import subprocess
import sys

scratch = Path(sys.argv[1])
source = Path("src/HttpServer.cs").read_text(encoding="utf-8-sig")
expected = set(re.findall(r'"/api/[\w/-]+"', source))
expected = {route.strip('"') for route in expected}
platform_rejections = set((scratch / "http-routes.txt.platform-rejections").read_text(encoding="utf-8").splitlines())
assert platform_rejections == {"/api/pick_qce_launcher"} and platform_rejections <= expected
observed = set()
for raw_line in (scratch / "http-routes.txt").read_text(encoding="utf-8").splitlines():
    parts = raw_line.strip().split()
    assert len(parts) == 3, f"Unexpected route evidence entry: {raw_line!r}"
    method, route, status_text = parts
    status = int(status_text)
    assert method in ("GET", "POST"), f"Unexpected HTTP method in evidence: {raw_line!r}"
    assert 200 <= status < 400, f"Non-success HTTP status recorded in evidence: {raw_line!r}"
    observed.add(route)
missing = sorted(expected - observed - platform_rejections)
assert not missing, f"HTTP contracts without an observed 2xx/3xx response: {missing}"
print(f"PASS {len(expected)}/{len(expected)} HTTP routes exercised ({len(expected & observed)} successes, "
      f"{len(platform_rejections)} expected platform rejection)")
commands = subprocess.check_output(["ps", "-axww", "-o", "command="], text=True)
for command in commands.splitlines():
    if (str(scratch) in command or str(scratch.resolve()) in command) and re.search(
        r"Kokomi(?:Menu|\.Backend|\.DesktopBridge)(?:\s|$)", command
    ):
        raise SystemExit(f"Orphan test process: {command}")
print("PASS zero orphaned Kokomi host, backend and native bridge processes")
PY

echo "PASS $test_count verification suites"
