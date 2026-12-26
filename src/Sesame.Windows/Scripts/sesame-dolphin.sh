#!/bin/bash
# SESAME Dolphin wrapper: ROM in argv, then exec so Steam Input keeps this PID.
stripq() { local s="$1"; s="${s#\"}"; s="${s%\"}"; s="${s#\'}"; s="${s%\'}"; printf '%s' "$s"; }
ROM=""
MODE=""
prev=""
for a in "$@"; do
  a=$(stripq "$a")
  case "$a" in
    --wii|--gc|--gc-manual) MODE="$a"; continue ;;
    -b|--batch|-e|--exec) prev=e; continue ;;
  esac
  if [ "$prev" = e ]; then ROM="$a"; prev=""; continue; fi
  case "$a" in
    -*) continue ;;
  esac
  ROM="$a"
done
if [ -z "$ROM" ]; then echo "SESAME: geen ROM" >&2; exit 1; fi

export HOME="${HOME:-/home/deck}"
# Steam/Game Mode env doorgeven; alleen defaults zetten als ze ontbreken.
export SDL_GAMECONTROLLER_ALLOW_STEAM_VIRTUAL_GAMEPAD="${SDL_GAMECONTROLLER_ALLOW_STEAM_VIRTUAL_GAMEPAD:-1}"
export SDL_JOYSTICK_HIDAPI_STEAM="${SDL_JOYSTICK_HIDAPI_STEAM:-1}"
export SDL_JOYSTICK_HIDAPI_JOY_CONS="${SDL_JOYSTICK_HIDAPI_JOY_CONS:-1}"
export SDL_JOYSTICK_HIDAPI_SWITCH="${SDL_JOYSTICK_HIDAPI_SWITCH:-1}"
export SDL_JOYSTICK_HIDAPI_PS4="${SDL_JOYSTICK_HIDAPI_PS4:-1}"
export SDL_JOYSTICK_HIDAPI_PS5="${SDL_JOYSTICK_HIDAPI_PS5:-1}"
export SDL_JOYSTICK_HIDAPI_XBOX="${SDL_JOYSTICK_HIDAPI_XBOX:-1}"
export SDL_JOYSTICK_HIDAPI_GAMECUBE="${SDL_JOYSTICK_HIDAPI_GAMECUBE:-1}"
export SESAME_JOYCON_DSU_PORT="${SESAME_JOYCON_DSU_PORT:-26761}"

HERE="$(cd "$(dirname "$0")" && pwd)"
GC="$HOME/Emulation/tools/launchers/gc.sh"
WII="$HOME/Emulation/tools/launchers/wii.sh"
DOL="$HOME/Emulation/tools/launchers/dolphin.sh"
DOL2="$HOME/Emulation/tools/launchers/dolphin-emu.sh"
IS_WII=0
# Explicit platform works for mixed library folders. Older shortcuts only pass a path.
case "$MODE:$ROM" in
  --wii:*|:*/wii/*)
    IS_WII=1
    # Combined Joy-Cons (L+R) → SDL "Nintendo Switch Joy-Con (L/R)" for Joy2Wii.
    export SDL_JOYSTICK_HIDAPI_COMBINE_JOY_CONS="${SDL_JOYSTICK_HIDAPI_COMBINE_JOY_CONS:-1}"
    set -- "$WII" "$DOL" "$DOL2" "$GC"
    # Optional DSU (cemuhook). Joy2Wii uses SDL Accel R/L — skip by default for faster Game Mode starts.
    if [ "${SESAME_JOYCON_DSU:-0}" = "1" ] && [ -f "$HERE/sesame-joycon-dsu.sh" ]; then
      bash "$HERE/sesame-joycon-dsu.sh" >/dev/null 2>&1 || true
      sleep 0.5
    fi
    ;;
  *)
    export SDL_JOYSTICK_HIDAPI_COMBINE_JOY_CONS="${SDL_JOYSTICK_HIDAPI_COMBINE_JOY_CONS:-1}"
    set -- "$GC" "$DOL" "$DOL2" "$WII"
    ;;
esac

# Apply SESAME - Joy2Wii (or no-nunchuk) into WiimoteNew.ini — never invent IMU maps.
# SESAME_WII_NUNCHUK=0 → Extension=None for games that require removing the Nunchuk.
if [ "$IS_WII" = 1 ] && [ -f "$HERE/sesame-dolphin-cfg.py" ]; then
  python3 "$HERE/sesame-dolphin-cfg.py" >/dev/null 2>&1 || true
elif [ "$MODE" = --gc ] && [ -f "$HERE/sesame-pads.py" ]; then
  python3 "$HERE/sesame-pads.py" >/dev/null 2>&1 || true
fi

WATCH_PID=""
stop_watch() {
  if [ -n "$WATCH_PID" ] && kill -0 "$WATCH_PID" 2>/dev/null; then
    kill "$WATCH_PID" 2>/dev/null || true
    wait "$WATCH_PID" 2>/dev/null || true
  fi
  WATCH_PID=""
}

# Wii: watch Combined ↔ Right-solo and swap Joy2Wii ↔ Joy2Wii (solo) live.
if [ "$IS_WII" = "1" ] && [ "${SESAME_JOYCON_WATCH:-1}" = "1" ] && [ -f "$HERE/sesame-joycon-watch.py" ]; then
  # Replace any previous watcher from a crashed launch.
  pkill -f "sesame-joycon-watch.py" 2>/dev/null || true
  python3 "$HERE/sesame-joycon-watch.py" >/dev/null 2>&1 &
  WATCH_PID=$!
  trap stop_watch EXIT
fi

run_emu() {
  local s
  for s in "$@"; do
    [ "$s" = "$HERE/sesame-dolphin.sh" ] && continue
    [ "$s" = "$HERE/vssh-dolphin.sh" ] && continue
    if [ -x "$s" ]; then
      "$s" "$ROM"
      return $?
    fi
  done
  /usr/bin/flatpak run --filesystem=host --device=all org.DolphinEmu.dolphin-emu -b -e "$ROM"
  return $?
}

# Wii keeps this shell as parent so the watcher can be stopped on exit.
# GC/other still exec (Steam Input PID tracking unchanged for those).
if [ "$IS_WII" = "1" ] && [ -n "$WATCH_PID" ]; then
  run_emu "$@"
  rc=$?
  stop_watch
  exit "$rc"
fi

for s in "$@"; do
  [ "$s" = "$HERE/sesame-dolphin.sh" ] && continue
  [ "$s" = "$HERE/vssh-dolphin.sh" ] && continue
  if [ -x "$s" ]; then exec "$s" "$ROM"; fi
done
exec /usr/bin/flatpak run --filesystem=host --device=all org.DolphinEmu.dolphin-emu -b -e "$ROM"
