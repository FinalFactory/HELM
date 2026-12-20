#!/usr/bin/env bash
# Packages a published linux-x64 directory (from packaging/publish.sh) into a standalone x86_64 AppImage.
#
#   packaging/publish.sh linux-x64
#   packaging/linux/build-appimage.sh
#
# Environment overrides:
#   INPUT         Published linux-x64 directory (default: packaging/out/linux-x64)
#   OUTPUT        Output AppImage path (default: packaging/out/HELM-x86_64.AppImage)
#   APPIMAGETOOL  Path to an existing appimagetool binary (otherwise downloaded from AppImage/appimagetool)
set -euo pipefail

root="$(cd "$(dirname "$0")/../.." && pwd)"
input="${INPUT:-$root/packaging/out/linux-x64}"
output="${OUTPUT:-$root/packaging/out/HELM-x86_64.AppImage}"
icon_src="$root/src/Helm.App/Assets/helm.png"

if [[ ! -f "$input/helm" || ! -f "$input/helm-collector" ]]; then
    echo "Expected published binaries in $input; run packaging/publish.sh linux-x64 first." >&2
    exit 2
fi

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

appdir="$work/HELM.AppDir"
mkdir -p "$appdir/usr/lib/helm" \
         "$appdir/usr/bin" \
         "$appdir/usr/share/applications" \
         "$appdir/usr/share/icons/hicolor/256x256/apps" \
         "$appdir/usr/share/icons/hicolor/512x512/apps"

cp -r "$input/." "$appdir/usr/lib/helm/"
chmod 0755 "$appdir/usr/lib/helm/helm" "$appdir/usr/lib/helm/helm-collector"
find "$appdir/usr/lib/helm" -maxdepth 1 -type f ! -name 'helm' ! -name 'helm-collector' -exec chmod 0644 {} +
[[ -d "$appdir/usr/lib/helm/Assets" ]] && find "$appdir/usr/lib/helm/Assets" -type f -exec chmod 0644 {} +

ln -s ../lib/helm/helm "$appdir/usr/bin/helm"
ln -s ../lib/helm/helm-collector "$appdir/usr/bin/helm-collector"

cat > "$appdir/AppRun" <<'EOF'
#!/bin/sh
set -eu
HERE="$(dirname "$(readlink -f "$0")")"
export LD_LIBRARY_PATH="$HERE/usr/lib/helm${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"
if [ "${1:-}" = "helm-collector" ]; then
    shift
    exec "$HERE/usr/lib/helm/helm-collector" "$@"
fi
exec "$HERE/usr/lib/helm/helm" "$@"
EOF
chmod 0755 "$appdir/AppRun"

cat > "$appdir/helm.desktop" <<'EOF'
[Desktop Entry]
Type=Application
Name=HELM
GenericName=System Monitor
Comment=Cross-platform system monitor
Exec=helm
Icon=helm
Terminal=false
Categories=System;Monitor;
StartupWMClass=helm
EOF
cp "$appdir/helm.desktop" "$appdir/usr/share/applications/helm.desktop"
if command -v desktop-file-validate >/dev/null 2>&1; then
    desktop-file-validate "$appdir/helm.desktop"
fi

resize_icon() {
    local size="$1" dest="$2"
    if command -v magick >/dev/null 2>&1; then
        magick "$icon_src" -resize "${size}x${size}" "$dest"
    elif command -v convert >/dev/null 2>&1; then
        convert "$icon_src" -resize "${size}x${size}" "$dest"
    elif command -v python3 >/dev/null 2>&1 && python3 -c "import PIL" >/dev/null 2>&1; then
        python3 -c "from PIL import Image; Image.open('$icon_src').resize(($size, $size), Image.Resampling.LANCZOS).save('$dest')"
    else
        cp "$icon_src" "$dest"
    fi
}

resize_icon 256 "$appdir/helm.png"
ln -s helm.png "$appdir/.DirIcon"
cp "$appdir/helm.png" "$appdir/usr/share/icons/hicolor/256x256/apps/helm.png"
resize_icon 512 "$appdir/usr/share/icons/hicolor/512x512/apps/helm.png"

tool="${APPIMAGETOOL:-}"
if [[ -z "$tool" ]]; then
    tool="$work/appimagetool"
    curl -fsSL -o "$tool" \
        "https://github.com/AppImage/appimagetool/releases/download/continuous/appimagetool-x86_64.AppImage"
    chmod +x "$tool"
fi

mkdir -p "$(dirname "$output")"
ARCH=x86_64 "$tool" --appimage-extract-and-run --no-appstream "$appdir" "$output"
chmod 0755 "$output"
echo "Built AppImage: $output"
ls -lh "$output"
