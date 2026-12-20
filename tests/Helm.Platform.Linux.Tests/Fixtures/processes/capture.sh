# Captures Fixtures/processes/docker inside mcr.microsoft.com/dotnet/sdk:10.0 (run as root, output mounted at /out).
# Afterwards proc/11/io is deleted: the read was denied (no CAP_SYS_PTRACE), which the fixture models as unreadable.
set -e
out=/out
cp /bin/sleep "/tmp/my (weird) proc"; "/tmp/my (weird) proc" 600 & P1=$!
cp /bin/bash /tmp/a-very-long-process-name; /tmp/a-very-long-process-name -c "sleep 600; true" "two words" & P2=$!
setpriv --reuid=65534 --regid=65534 --clear-groups sleep 600 & P3=$!
bash -c 'sleep 0 & exec sleep 600' & P4=$!
sleep 1
Z=$(for s in /proc/[0-9]*/status; do grep -q '^State:.*Z' $s && basename $(dirname $s); done | head -1)
echo "pids: 1=$(cat /proc/1/comm) P1=$P1 P2=$P2 P3=$P3 P4=$P4 Z=$Z self=$$"
for p in 1 $P1 $P2 $P3 $P4 $Z; do
  mkdir -p $out/proc/$p
  for f in stat statm io status cmdline comm; do cat /proc/$p/$f > $out/proc/$p/$f 2>/dev/null || echo "no $f for $p"; done
  echo "$p exe -> $(readlink /proc/$p/exe)"
done
grep -v '^intr\|^softirq' /proc/stat > $out/proc/stat
mkdir -p $out/etc; cp /etc/passwd $out/etc/passwd
getconf CLK_TCK; getconf PAGESIZE
