#!/bin/sh
# usage: run3.sh <scenario> <log> [skipbuild]   GPU で描く。音は出さない（ALSA を null にし、PulseAudio と PipeWire を無いソケットにする）。
W=$(cd "$(dirname "$0")" && pwd)
fhs=$(cat $W/fhs.txt); xi=$(cat $W/xi.txt)
unity=$HOME/Unity/Hub/Editor/6000.3.30f1/Editor/Unity
export DISPLAY=:231
unset WAYLAND_DISPLAY
rm -rf $W/app/Temp/__Backupscenes $W/app/Temp/UnityLockfile
nix shell nixpkgs#xorg.xorgserver -c Xvfb :231 -screen 0 1000x1800x24 -nolisten tcp &
echo $! > $W/xvfb.pid
sleep 3
export CHECK_SCENARIO=$1 CHECK_SHOTS=$W/shots/$1 CHECK_SKIPBUILD=${3:-0}
nice -n 19 taskset -c 4-7 "$fhs" sh -c "export LD_LIBRARY_PATH=$xi/lib:\$LD_LIBRARY_PATH PULSE_SERVER=unix:/nonexistent ALSA_CONFIG_PATH=$W/asound-null.conf PIPEWIRE_REMOTE=/nonexistent; exec $unity -projectPath $W/app -logFile $W/$2.log -executeMethod TempCheck.Run" &
echo $! > $W/unity.pid
wait $(cat $W/unity.pid)
kill $(cat $W/xvfb.pid) 2>/dev/null
for p in $(pgrep -x Xvfb); do tr "\0" " " < /proc/$p/cmdline | grep -q ":231 " && kill $p; done
