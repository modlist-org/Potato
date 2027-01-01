#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
tests="$PWD/tests"
game=${GameDir:-"$HOME/.local/share/Steam/steamapps/common/A Dance of Fire and Ice"}
api=${POTATO_API:-glcore}
case $api in glcore|vulkan) ;; *) exit 2 ;; esac
case ${POTATO_PROBE:-} in
    frames|pixels|editor|continuous|textures) : "${ArcheChart:?Set ArcheChart to Arche FULL}" ;;
    blank|fixtures|seedcamera|floorgpu45|decogpu45|nexttile45|anim45|checkpoint|'') ;;
    *) exit 2 ;;
esac
if [[ ${POTATO_PROBE:-} = pixels ]]; then
    CaptureDir=$(realpath -m "${CaptureDir:?Set CaptureDir to a new directory}")
    [[ ! -e $CaptureDir ]]
fi
# PlayerCheck.Load only accepts isolated copies under /tmp.
root=$(mktemp -d /tmp/potato-player.XXXXXXXX)
trap 'rm -rf -- "$root"' EXIT
mkdir -p "$root"/{home,chart,Mods/{Potato,Verify}}
if [[ ${POTATO_PROBE:-} = checkpoint && -n ${CheckpointChart:-} ]]; then
    : "${ExpectedCheckpoint:?Set ExpectedCheckpoint to the first respawn tile}"
    cp -aL "$CheckpointChart/." "$root/chart/"
    test -f "$root/chart/main.adofai"
elif [[ ${POTATO_PROBE:-} != blank && ${POTATO_PROBE:-} != decogpu45 ]]; then
    chart=${SeedbeanChart:?Set SeedbeanChart to the original Seedbean chart}
    sha256sum "$chart" > "$root/source.sha"
    if [[ -z ${POTATO_PROBE:-} || $POTATO_PROBE = seedcamera ]]; then cp "$chart" "$root/chart/level.adofai"; fi
    cp "$(dirname "$chart")"/*.ogg "$root/chart/"
fi
cp -aL "$game"/{ADanceOfFireAndIce,ADanceOfFireAndIce_Data,Bundles,UnityPlayer.so,UnityModManager,libdoorstop.so,run.sh,libdecor*.so*} "$root/"
# Exercise the full mod combination even when the live UMM profile disables one of them.
sed -i -E -e '/<Mod Id="(CalibrationFixer|Potato|Quartz)"/s/Enabled="false"/Enabled="true"/' \
    -e 's/<ShowOnStart>[0-9]+/<ShowOnStart>0/' -e 's/<CheckUpdates>[0-9]+/<CheckUpdates>0/' "$root/UnityModManager/Params.xml"
unzip -q bin/Release/Potato.zip Potato/{Info.json,Potato.dll,PotatoNative.so} -d "$root/Mods"
if [[ -f "$game/Mods/Potato/Settings.xml" ]]; then cp "$game/Mods/Potato/Settings.xml" "$root/Mods/Potato/"; fi
if [[ -z ${POTATO_PROBE:-} ]]; then
    cp -aL "$game"/Mods/{CalibrationFixer,Quartz} "$root/Mods/"
else
    mode=${PotatoVT:-On}
    [[ $mode = On || $mode = Off ]]
    echo "<PotatoSettings><VirtualTileMode>$mode</VirtualTileMode></PotatoSettings>" > "$root/Mods/Potato/Settings.xml"
    if [[ ! $POTATO_PROBE =~ ^(blank|fixtures|seedcamera|floorgpu45|decogpu45|nexttile45|anim45|checkpoint)$ ]]; then
        sha256sum "$ArcheChart" >> "$root/source.sha"
        cp -aL "$(dirname "$ArcheChart")" "$root/arche"
    fi
fi
echo '{"Id":"Verify","DisplayName":"Verify","Version":"1.0.0","ManagerVersion":"0.22.14.0","Requirements":["Potato"],"AssemblyName":"UnifiedVerifier.dll","EntryMethod":"PlayerCheck.Load"}' > "$root/Mods/Verify/Info.json"
managed="$root/ADanceOfFireAndIce_Data/Managed"
sdk=$(dotnet --version)
csc=$(dotnet --list-sdks | awk -v v="$sdk" '$1==v {print substr($2,2,length($2)-2)}')
refs=("$root/Mods/Potato/Potato.dll" "$root"/UnityModManager/{0Harmony,UnityModManager}.dll
      "$managed"/{mscorlib,System,System.Core,System.IO.Compression,netstandard,Assembly-CSharp,Assembly-CSharp-firstpass,RDTools,DOTween,UnityEngine*,Unity.TextMeshPro}.dll)
dotnet "$csc/$sdk/Roslyn/bincore/csc.dll" -nologo -nostdlib+ -noconfig -optimize+ -target:library -define:PLAYER \
    -out:"$root/Mods/Verify/UnifiedVerifier.dll" "${refs[@]/#/-r:}" tests/UnifiedVerifier/Player*.cs
cd "$root"
export HOME="$root/home" XDG_CONFIG_HOME="$root/home/.config" XDG_DATA_HOME="$root/home/.local/share" TMPDIR="$root" POTATO_PLAYER="$root"
unset WAYLAND_DISPLAY
if [[ -n ${POTATO_PROBE:-} ]]; then
    export SDL_VIDEODRIVER=x11
    export DISPLAY=:0 __GL_SYNC_TO_VBLANK=0 vblank_mode=0
    timeout -k 5 480 bwrap --die-with-parent --ro-bind / / --tmpfs /tmp \
        --ro-bind /tmp/.X11-unix /tmp/.X11-unix --dev-bind /dev /dev --proc /proc --unshare-net \
        --bind "$root" "$root" --chdir "$root" ./run.sh ./ADanceOfFireAndIce "-force-$api" \
        -screen-fullscreen 0 -screen-width 1280 -screen-height 720 -logFile "$root/Player.log" ||
        { tail -100 Player.log; exit 1; }
    if [[ $api == vulkan ]]; then grep -F 'Vulkan driverversion=' Player.log
    else grep -Ei 'OpenGL (core|version)|Core Profile' Player.log; fi
    if [[ -f source.sha ]]; then sha256sum -c source.sha; fi
    grep -E 'VT31|Filter fusion self-test' Player.log
    grep -q 'VT31 PASS' Player.log
    if [[ $POTATO_PROBE = pixels ]]; then
        mkdir "$CaptureDir"
        cp {58,1118,2126,3873}.png "$CaptureDir/"
    fi
    exit 0
fi
timeout -k 5 120 xvfb-run -a ./run.sh ./ADanceOfFireAndIce "-force-$api" -screen-fullscreen 0 -screen-width 960 -screen-height 540 -logFile "$root/player.log" || { tail -100 player.log; exit 1; }
sha256sum -c source.sha
grep -E 'VT31|active mods:|3\.0\.8-alpha-|NullReferenceException' player.log
grep -q 'VT31 PASS' player.log
if grep -E 'VT31 FAIL|Unverified .* hook|Competing prefix|Conflicting transpiler|NullReferenceException' player.log; then exit 1; fi
time python3 -E "$tests/seedbean_parity.py" "$root/chart"
