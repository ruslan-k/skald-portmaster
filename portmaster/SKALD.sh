#!/bin/bash
# PORTMASTER: skald.zip, SKALD.sh

XDG_DATA_HOME=${XDG_DATA_HOME:-$HOME/.local/share}

if [ -d "/opt/system/Tools/PortMaster/" ]; then
  controlfolder="/opt/system/Tools/PortMaster"
elif [ -d "/opt/tools/PortMaster/" ]; then
  controlfolder="/opt/tools/PortMaster"
elif [ -d "$XDG_DATA_HOME/PortMaster/" ]; then
  controlfolder="$XDG_DATA_HOME/PortMaster"
else
  controlfolder="/roms/ports/PortMaster"
fi

source "$controlfolder/control.txt"
[ -f "${controlfolder}/mod_${CFW_NAME}.txt" ] && source "${controlfolder}/mod_${CFW_NAME}.txt"
get_controls

GAMEDIR="/$directory/ports/skald"
cd "$GAMEDIR" || exit 1
mv -f "$GAMEDIR/log.txt" "$GAMEDIR/log.prev.txt" 2>/dev/null
> "$GAMEDIR/log.txt" && exec > >(tee "$GAMEDIR/log.txt") 2>&1
echo "SKALD: Against the Black Priory: $CFW_NAME on $DEVICE_NAME ($DEVICE_ARCH), ${DISPLAY_WIDTH}x${DISPLAY_HEIGHT}, RAM $(awk '/MemTotal/{print int($2/1024)" MB"}' /proc/meminfo)"

if [ "$(uname -m)" != aarch64 ]; then
  pm_message "SKALD requires a 64-bit ARM (aarch64) system (this one: $(uname -m))."
  sleep 8
  pm_finish
  exit 1
fi

if [ ! -f "$GAMEDIR/scratch.apk" ] || [ ! -f "$GAMEDIR/lib/libunity.so" ] || [ ! -f "$GAMEDIR/lib/libmonobdwgc-2.0.so" ]; then
  pm_message "SKALD game data or runtime libraries are missing in $GAMEDIR."
  sleep 8
  pm_finish
  exit 1
fi

mkdir -p "$GAMEDIR/data"

export SDL_GAMECONTROLLERCONFIG="${SDL_GAMECONTROLLERCONFIG:-$sdl_controllerconfig}"
export LD_LIBRARY_PATH="$GAMEDIR/lib${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"
export UA_FPS="${UA_FPS:-10}"
export UA_GL_PROGCACHE=1
export UA_GL_ARENA=1
export UA_GLES_POOL=1
export UA_PRESENT_SYNC=end
export UA_PAD_NAME="${UA_PAD_NAME:-Xbox Wireless Controller}"
export UA_TOUCH="${UA_TOUCH:-1}"

# Unlock Reinforcement Pack DLC when the user's GOG DLC metadata is present
if [ -f "$GAMEDIR/gamedata/goggame-1214557486.info" ] || [ -f "$GAMEDIR/goggame-1214557486.info" ]; then
  export SKALD_DLC_REINFORCEMENT=1
fi

[ -f "$GAMEDIR/port.env" ] && source "$GAMEDIR/port.env"

chmod +x "$GAMEDIR/ua_host"

$GPTOKEYB2 "ua_host" -c "$GAMEDIR/skald.ini" &
pm_platform_helper "$GAMEDIR/ua_host"

./ua_host "$GAMEDIR"
rc=$?
echo "SKALD exited ($rc)"

pm_finish
exit $rc
