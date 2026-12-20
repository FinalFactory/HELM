#!/bin/sh
# Captures systemctl output from a systemd-booted Ubuntu 24.04 container (systemd 255) with the odd units of
# setup-units.sh (failing, masked, disabled, DynamicUser, escaped template instance, oneshot, non-ASCII description).
# From Git Bash:
#   MSYS_NO_PATHCONV=1 docker run -d --name helm-systemd --privileged --cgroupns=host \
#     -v /sys/fs/cgroup:/sys/fs/cgroup:rw jrei/systemd-ubuntu:24.04
#   docker cp setup-units.sh helm-systemd:/tmp/ && docker exec helm-systemd sh /tmp/setup-units.sh
#   docker cp capture.sh helm-systemd:/tmp/ && docker exec helm-systemd sh /tmp/capture.sh > (see below)
# Writes list-units.txt, list-unit-files.txt and show.txt to the current directory (copy them out with docker cp).
set -e
systemctl --type=service --all --no-legend --plain --no-pager -- list-units > list-units.txt
systemctl --type=service --no-legend --no-pager -- list-unit-files > list-unit-files.txt
{
  awk '{ n = ($1 == "●" || $1 == "*") ? $2 : $1; if (n ~ /\.service$/) print n }' list-units.txt
  awk '$1 ~ /\.service$/ && $1 !~ /@\./ && $2 != "alias" { print $1 }' list-unit-files.txt
} | LC_ALL=C sort -u > names.txt
xargs -d '\n' systemctl --no-pager \
  --property=Id,Description,LoadState,MainPID,ActiveState,SubState,UnitFileState,User,DynamicUser,ExecStart \
  -- show < names.txt > show.txt
rm names.txt
