#!/bin/sh
# Creates the odd units the fixtures were captured with (run as root in a systemd container, see capture.sh).
set -e
cd /etc/systemd/system
cat > helm-fail.service <<'U'
[Unit]
Description=HELM fixture: fails at once
[Service]
ExecStart=/bin/false
U
cat > helm-web.service <<'U'
[Unit]
Description=HELM fixture: web   server  (nobody)
[Service]
User=nobody
ExecStart=/bin/sleep infinity
[Install]
WantedBy=multi-user.target
U
cat > helm-dyn.service <<'U'
[Unit]
Description=HELM fixture: dynamic user
[Service]
DynamicUser=yes
ExecStart=/bin/sleep infinity
U
cat > helm-disabled.service <<'U'
[Unit]
Description=HELM fixture: installed but disabled
[Service]
ExecStart=/bin/sleep infinity
[Install]
WantedBy=multi-user.target
U
# Vendor location: masking replaces /etc/systemd/system/<unit> with a link to /dev/null.
cat > /usr/lib/systemd/system/helm-masked.service <<'U'
[Unit]
Description=HELM fixture: masked
[Service]
ExecStart=/bin/sleep infinity
U
cat > 'helm-inst@.service' <<'U'
[Unit]
Description=HELM fixture instance %I
[Service]
ExecStart=/bin/sleep infinity
U
cat > helm-oneshot.service <<'U'
[Unit]
Description=Überwachung – HELM fixture oneshot
[Service]
Type=oneshot
RemainAfterExit=yes
ExecStart=/bin/sh -c "echo a ; echo b"
ExecStart=/bin/true
[Install]
WantedBy=multi-user.target
U
systemctl daemon-reload
systemctl mask helm-masked.service
systemctl enable --now helm-web.service helm-oneshot.service
systemctl start helm-dyn.service
systemctl start helm-fail.service || true  # fails on purpose
systemctl start "helm-inst@$(systemd-escape --path /dev/disk/by-uuid/1A2B-3C4D).service"
sleep 1
