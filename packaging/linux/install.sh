#!/usr/bin/env bash
# Installs or removes the HELM collector as a systemd service. Nothing here runs automatically; read it first.
#
#   packaging/linux/install.sh session            # "with session": systemd user service, no root needed
#   packaging/linux/install.sh remove-session
#   sudo packaging/linux/install.sh system        # "always on": system service, group "helm" may connect
#   sudo packaging/linux/install.sh remove-system
#
# COLLECTOR=<path> overrides the binary (default: packaging/out/linux-x64/helm-collector from publish.sh).
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
collector="${COLLECTOR:-$here/../out/linux-x64/helm-collector}"

case "${1:-}" in
    session)
        install -D -m 0755 "$collector" "$HOME/.local/lib/helm/helm-collector"
        install -D -m 0644 "$here/helm-collector.user.service" "$HOME/.config/systemd/user/helm-collector.service"
        systemctl --user daemon-reload
        systemctl --user enable --now helm-collector.service
        systemctl --user --no-pager status helm-collector.service || true
        echo "Set 'Run mode: with session' in HELM's settings."
        ;;
    remove-session)
        systemctl --user disable --now helm-collector.service || true
        rm -f "$HOME/.config/systemd/user/helm-collector.service" "$HOME/.local/lib/helm/helm-collector"
        systemctl --user daemon-reload
        echo "Removed. History and settings in ~/.local/state/helm and ~/.config/helm are kept."
        ;;
    system)
        [[ $EUID -eq 0 ]] || { echo "Run as root (sudo)." >&2; exit 1; }
        getent group helm >/dev/null || groupadd --system helm
        install -D -m 0755 -o root -g root "$collector" /opt/helm/helm-collector
        install -D -m 0644 "$here/helm-collector.service" /etc/systemd/system/helm-collector.service
        systemctl daemon-reload
        systemctl enable --now helm-collector.service
        systemctl --no-pager status helm-collector.service || true
        echo "Add users who may see the collector to the group: sudo usermod -aG helm <user> (then log in again)."
        echo "Set 'Run mode: always on' in HELM's settings."
        ;;
    remove-system)
        [[ $EUID -eq 0 ]] || { echo "Run as root (sudo)." >&2; exit 1; }
        systemctl disable --now helm-collector.service || true
        rm -f /etc/systemd/system/helm-collector.service /opt/helm/helm-collector
        systemctl daemon-reload
        echo "Removed. /var/lib/helm (history), /etc/helm (settings) and the helm group are kept."
        ;;
    *)
        sed -n '2,10p' "$0"
        exit 2
        ;;
esac
