#!/usr/bin/env bash
# Publishes HELM (the app, "helm") and its collector ("helm-collector") as Native AOT binaries into one folder,
# packaging/out/<runtime>. Native AOT compiles for the OS it runs on:
#   Linux:  linux-x64 (default) or linux-arm64; needs clang and zlib (apt install clang zlib1g-dev).
#   macOS:  osx-arm64 (default on a Mac); needs the Xcode command line tools. There is no way to build it elsewhere.
# Windows builds: packaging/publish.ps1.
#
#   packaging/publish.sh                 # this OS's default runtime
#   packaging/publish.sh linux-arm64     # another runtime of the same OS
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
case "$(uname -s)" in
    Linux) default=linux-x64 ;;
    Darwin) default=osx-arm64 ;;
    *) echo "Unsupported OS $(uname -s); use packaging/publish.ps1 on Windows." >&2; exit 2 ;;
esac
runtime="${1:-$default}"
configuration="${CONFIGURATION:-Release}"
output="${OUTPUT:-$root/packaging/out/$runtime}"
# ARTIFACTS=<dir> keeps intermediate files out of the project folders (parallel builds, CI).
# VERSION=<semver> embeds the release version into the published binaries.
extra=()
[[ -n "${ARTIFACTS:-}" ]] && extra+=(--artifacts-path "$ARTIFACTS")
[[ -n "${VERSION:-}" ]] && extra+=("-p:Version=$VERSION")

if [[ "$runtime" != "${default%-*}"-* ]]; then
    echo "Native AOT cannot cross-compile to $runtime from $(uname -s)." >&2
    exit 2
fi

export DOTNET_CLI_UI_LANGUAGE=en
for project in src/Helm.App/Helm.App.csproj src/Helm.Collector/Helm.Collector.csproj; do
    echo "Publishing $project for $runtime ..."
    dotnet publish "$root/$project" -r "$runtime" -c "$configuration" -o "$output" --nologo ${extra[@]+"${extra[@]}"}
done

rm -f "$output"/*.pdb "$output"/*.dbg
echo "Published to $output"
ls -la "$output"
