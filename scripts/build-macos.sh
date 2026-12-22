#!/bin/bash
set -euo pipefail

project_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
output_dir="${1:-$project_dir/dist}"
app_name="Kokomi-AI-Image-Finder.app"
bundle_id="io.github.khkjdfkjhdsfakhds.kokomi-image-finder"

if [[ "$(uname -s)" != Darwin || "$(uname -m)" != arm64 ]]; then
    echo "Build this bundle on Apple Silicon macOS." >&2
    exit 1
fi
for tool in dotnet xcrun node python3 sips iconutil codesign; do
    command -v "$tool" >/dev/null || { echo "Missing build tool $tool." >&2; exit 1; }
done
version="$(tr -d '\r\n' < "$project_dir/version.txt")"
[[ "$version" =~ ^[0-9]+(\.[0-9]+){1,2}$ ]] || { echo "Invalid version.txt." >&2; exit 1; }

mkdir -p "$output_dir"
output_dir="$(cd "$output_dir" && pwd)"
stage="$(mktemp -d "$output_dir/.kokomi-build.XXXXXX")"
destination="$output_dir/$app_name"
cleanup() {
    if [[ -d "$stage/previous.app" && ! -e "$destination" ]]; then
        mv "$stage/previous.app" "$destination"
    fi
    python3 - "$stage" <<'PY'
import shutil
import sys
shutil.rmtree(sys.argv[1])
PY
}
trap cleanup EXIT

app="$stage/$app_name"
backend="$app/Contents/Resources/Backend"
mkdir -p "$backend" "$app/Contents/MacOS"
cd "$project_dir"
python3 scripts/check-web-js.py
dotnet restore Kokomi.Mac.csproj -r osx-arm64 --locked-mode --artifacts-path "$stage/dotnet" -p:SelfContained=true
dotnet_host_flags=()
host_flags=()
if [[ "${KOKOMI_BUILD_HOST_TESTING:-0}" == 1 ]]; then
    dotnet_host_flags=(-p:KokomiHostTesting=1)
    host_flags=(-D KOKOMI_HOST_TESTING)
fi
dotnet publish Kokomi.Mac.csproj --no-restore -c Release -r osx-arm64 --self-contained \
    --artifacts-path "$stage/dotnet" -p:UseSharedCompilation=false -p:DebugType=None -p:DebugSymbols=false \
    ${dotnet_host_flags[@]+"${dotnet_host_flags[@]}"} -o "$backend"
netcore_root="$(dotnet msbuild Kokomi.Mac.csproj -nologo -getProperty:NetCoreRoot)"
python3 scripts/bundle-notices.py "$stage/dotnet/obj/Kokomi.Mac/project.assets.json" "$netcore_root" "$app/Contents/Resources"
xcrun swiftc -parse-as-library -O -target arm64-apple-macos14.0 ${host_flags[@]+"${host_flags[@]}"} \
    platform/macos/{MenuBarHost,HostActivation,HostTestDriver,WebTransfers,GridFileDrag}.swift -o "$app/Contents/MacOS/KokomiMenu"
xcrun swiftc -parse-as-library -O -target arm64-apple-macos14.0 platform/macos/DesktopBridge.swift -o "$backend/Kokomi.DesktopBridge"

iconset="$stage/Kokomi.iconset"
mkdir "$iconset"
sips -s format png assets/app.ico --out "$stage/Artwork.png" >/dev/null
for side in 16 32 128 256 512; do
    sips -z "$side" "$side" "$stage/Artwork.png" --out "$iconset/icon_${side}x${side}.png" >/dev/null
    sips -z "$((side * 2))" "$((side * 2))" "$stage/Artwork.png" --out "$iconset/icon_${side}x${side}@2x.png" >/dev/null
done
iconutil -c icns "$iconset" -o "$app/Contents/Resources/Kokomi.icns"
cp LICENSE "$app/Contents/Resources/LICENSE"

python3 - "$app/Contents/Info.plist" "$version" "$bundle_id" <<'PY'
import pathlib
import plistlib
import sys
path, version, identifier = sys.argv[1:]
pathlib.Path(path).write_bytes(plistlib.dumps({
    "CFBundleExecutable": "KokomiMenu",
    "CFBundleName": "Kokomi AI Image Finder",
    "CFBundleDisplayName": "扣扣米原图检索器",
    "CFBundleIdentifier": identifier,
    "CFBundleInfoDictionaryVersion": "6.0",
    "CFBundleIconFile": "Kokomi.icns",
    "CFBundlePackageType": "APPL",
    "CFBundleShortVersionString": version,
    "CFBundleVersion": version,
    "LSMinimumSystemVersion": "14.0",
    "LSUIElement": False,
    "NSHighResolutionCapable": True,
    "NSAppleEventsUsageDescription": "用于在已打开的浏览器中查找并切换到 Takoma 标签页，避免重复打开新标签。"
}))
PY
codesign_identity="${KOKOMI_CODESIGN_IDENTITY:-}"
if [[ -z "$codesign_identity" && -f "$project_dir/.codex-local/codesign-identity" ]]; then
    codesign_identity="$(awk 'NF && $1 !~ /^#/ { sub(/^[[:space:]]+/, ""); sub(/[[:space:]]+$/, ""); print; exit }' "$project_dir/.codex-local/codesign-identity" | tr -d '\r\n')"
fi
if [[ -z "$codesign_identity" ]]; then
    codesign_identity="-"
fi

while IFS= read -r -d '' binary; do
    codesign --force --sign "$codesign_identity" --timestamp=none "$binary"
done < <(find "$backend" -maxdepth 1 -type f -name '*.dylib' -print0)
if [[ -f "$backend/createdump" ]]; then
    codesign --force --sign "$codesign_identity" --timestamp=none "$backend/createdump"
fi
codesign --force --sign "$codesign_identity" --timestamp=none "$backend/Kokomi.Backend"
codesign --force --sign "$codesign_identity" --timestamp=none "$backend/Kokomi.DesktopBridge"
codesign --force --sign "$codesign_identity" --timestamp=none "$app"
codesign --verify --deep --strict "$app"
if [[ -e "$destination" ]]; then
    existing_id="$(/usr/libexec/PlistBuddy -c 'Print CFBundleIdentifier' "$destination/Contents/Info.plist")"
    [[ "$existing_id" == "$bundle_id" && ! -L "$destination" ]] || {
        echo "The destination exists and belongs to another app." >&2; exit 1;
    }
    mv "$destination" "$stage/previous.app"
fi
mv "$app" "$destination"
sign_mode="ad-hoc"
if [[ "$codesign_identity" != "-" ]]; then
    sign_mode="configured certificate"
fi
echo "Built and verified Apple Silicon app ($sign_mode) at $destination"
