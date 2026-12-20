#!/usr/bin/env bash
# Installs or removes the HELM collector with launchd. Nothing here runs automatically; read it first.
# Untested: no Mac was available when this was written.
#
#   packaging/macos/install.sh session          # "with session": LaunchAgent for this user
#   packaging/macos/install.sh remove-session
#   sudo packaging/macos/install.sh system      # "always on": LaunchDaemon, group "helm" may connect
#   sudo packaging/macos/install.sh remove-system
#
# COLLECTOR=<path> overrides the binary (default: packaging/out/osx-arm64/helm-collector from publish.sh).
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
collector="${COLLECTOR:-$here/../out/osx-arm64/helm-collector}"
label=de.finalfactory.helm.collector

case "${1:-}" in
    session)
        target="$HOME/Library/Application Support/HELM/bin"
        mkdir -p "$target"
        install -m 0755 "$collector" "$target/helm-collector"
        plist="$HOME/Library/LaunchAgents/$label.plist"
        mkdir -p "$(dirname "$plist")"
        sed "s|HELM_COLLECTOR_PATH|$target/helm-collector|" "$here/$label.agent.plist" > "$plist"
        launchctl bootout "gui/$(id -u)/$label" 2>/dev/null || true
        launchctl bootstrap "gui/$(id -u)" "$plist"
        echo "Loaded $plist. Set 'Run mode: with session' in HELM's settings."
        ;;
    remove-session)
        launchctl bootout "gui/$(id -u)/$label" 2>/dev/null || true
        rm -f "$HOME/Library/LaunchAgents/$label.plist" "$HOME/Library/Application Support/HELM/bin/helm-collector"
        echo "Removed. History and settings in ~/Library/Application Support/HELM are kept."
        ;;
    system)
        [[ $EUID -eq 0 ]] || { echo "Run as root (sudo)." >&2; exit 1; }
        if ! dscl . -read /Groups/helm >/dev/null 2>&1; then
            dseditgroup -o create -r "HELM collector users" helm
        fi
        install -d -m 0755 /usr/local/lib/helm
        install -m 0755 -o root -g wheel "$collector" /usr/local/lib/helm/helm-collector
        install -m 0644 -o root -g wheel "$here/$label.daemon.plist" "/Library/LaunchDaemons/$label.plist"
        launchctl bootout "system/$label" 2>/dev/null || true
        launchctl bootstrap system "/Library/LaunchDaemons/$label.plist"
        echo "Add users who may see the collector: sudo dseditgroup -o edit -a <user> -t user helm"
        echo "Set 'Run mode: always on' in HELM's settings."
        ;;
    remove-system)
        [[ $EUID -eq 0 ]] || { echo "Run as root (sudo)." >&2; exit 1; }
        launchctl bootout "system/$label" 2>/dev/null || true
        rm -f "/Library/LaunchDaemons/$label.plist" /usr/local/lib/helm/helm-collector
        echo "Removed. /Library/Application Support/HELM (history, settings) and the helm group are kept."
        ;;
    *)
        sed -n '2,11p' "$0"
        exit 2
        ;;
esac
