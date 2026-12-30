#!/usr/bin/env bash
# Runs the managed checks against the installed game on Linux or macOS. Needs a Release build, dotnet, mono and python3.
# A missing private fixture fails the run. To leave its checks out, ask by name:
#   SeedbeanChart=none   the Seedbean chart
#   QuartzFixture=none   every Quartz build, and the companion mods loaded beside it
set -euo pipefail
cd "$(dirname "$0")/.."
steam="$HOME/.local/share/Steam"
[[ $(uname) != Darwin ]] || steam="$HOME/Library/Application Support/Steam"
game=${GameDir:-"$steam/steamapps/common/A Dance of Fire and Ice"}
managed="$game/ADanceOfFireAndIce_Data/Managed"
mac="$game/ADanceOfFireAndIce.app/Contents/Resources/Data/Managed"
[[ -d "$managed" || ! -d "$mac" ]] || managed="$mac"
umm="$game/UnityModManager"
[[ -f "$umm/UnityModManager.dll" ]] || umm="$managed/UnityModManager"
archive=journal/001797746798999-00-profile/files/9/Runtime/versions/3.0.8-alpha-11/QuartzUmm.dll
if [[ -z ${QuartzFixture:-} ]]; then
    QuartzFixture="$game/NeoUMM/$archive"
    [[ -f "$QuartzFixture" ]] || QuartzFixture="$HOME/.local/share/neoumm-installer/games/310f2ca17ccdb6db/$archive"
fi
export QuartzFixture GameDir="$game"
# Mono maps assemblies in place. Keep concurrent builds and test runs off those files.
release=$(mktemp -d "$PWD/obj/tests.XXXXXXXX")
trap 'rm -rf -- "$release"' EXIT
cp bin/Release/netstandard2.1/Potato.dll "$release/"
cp native/bin/PotatoNative* "$release/" 2>/dev/null || true
if [[ -n ${SeedbeanChart:-} && $SeedbeanChart != none ]]; then
    # Preserve spaces and apostrophes for the file-URI tests.
    cp -- "$SeedbeanChart" "$release/"
    export SeedbeanChart="$release/${SeedbeanChart##*/}"
fi
export LevelEditorProperties="$release/metadata.json"
# Use this player's actual TextAsset, including its enum and property defaults.
python3 - "$managed/../resources.assets" "$LevelEditorProperties" <<'PY'
import mmap, struct, sys
with open(sys.argv[1], 'rb') as f, mmap.mmap(f.fileno(), 0, access=mmap.ACCESS_READ) as m:
    name = b'LevelEditorProperties'
    i = m.find(struct.pack('<I', len(name)) + name)
    assert i >= 0, "Missing LevelEditorProperties"
    i += 4 + len(name)
    i = (i + 3) & ~3
    size, = struct.unpack_from('<I', m, i)
    assert 0 < size < 1 << 20
    with open(sys.argv[2], 'xb') as out:
        out.write(m[i+4:i+4+size])
PY
sdk=$(dotnet --version)
csc=$(dotnet --list-sdks | awk -v v="$sdk" '$1==v {sub(/^[^ ]+ \[/, ""); sub(/\]$/, ""); print}')
# Mono needs the class libraries it was built with before the game's.
corlib=/usr/lib/mono/4.5
if [[ ! -d $corlib ]]; then
    mono=$(realpath "$(command -v mono)")
    corlib="${mono%/bin/*}/lib/mono/4.5"
fi
refs=("$release/Potato.dll" "$umm/0Harmony.dll" "$umm/UnityModManager.dll"
      "$managed"/{mscorlib,System,System.Core,System.Xml,netstandard,Assembly-CSharp,Assembly-CSharp-firstpass,RDTools,DOTween,UnityEngine.CoreModule,UnityEngine.AudioModule,UnityEngine.TextRenderingModule,UnityEngine.ParticleSystemModule}.dll)
for suite in "${@:-UnifiedVerifier}"; do
    export TMPDIR="$release/$suite-tmp"
    mkdir "$TMPDIR"
    dotnet "$csc/$sdk/Roslyn/bincore/csc.dll" -nologo -nostdlib+ -noconfig -optimize+ \
        -out:"$release/$suite.exe" "${refs[@]/#/-r:}" tests/VirtualFixture.cs "tests/$suite"/*.cs
    export MONO_PATH="$corlib:$release:$umm:$managed"
    if [[ $suite == UnifiedVerifier ]]; then
        shards=(
            "only=synthetic,v41,v43,bounds,v40,editor,freeroam,particles,idle,cameras,blur,rendering,deco,nexttile"
            "only=padded"
            "only=stepback:0/4"
            "only=stepback:1/4"
            "only=stepback:2/4"
            "only=stepback:3/4"
            "only=poseoracle"
            "only=floor"
            "only=patches-defaults"
            "only=patches-allon"
            "only=patches-coexist-quartz"
            "only=patches-coexist-potato"
            "only=patches-off"
        )
        pids=()
        for i in "${!shards[@]}"; do
            mkdir "$TMPDIR/s$i"
            TMPDIR="$TMPDIR/s$i" mono "$release/$suite.exe" "${shards[$i]}" > "$release/s$i.log" 2>&1 &
            pids+=($!)
        done
        fail=0
        for i in "${!pids[@]}"; do
            wait "${pids[$i]}" || fail=1
            cat "$release/s$i.log"
        done
        (( fail == 0 ))
        dcount=$(sed -n 's/.*applied,.* \([0-9][0-9]*\) owned patches.*/\1/p' "$release/s8.log" | tail -n 1)
        acount=$(sed -n 's/.*applied,.* \([0-9][0-9]*\) owned patches.*/\1/p' "$release/s9.log" | tail -n 1)
        (( acount > dcount )) || { echo "Missing opt-in patches ($acount <= $dcount)"; exit 1; }
    else
        mono "$release/$suite.exe"
    fi
    if [[ $suite == UnifiedVerifier ]]; then
        if [[ -n ${OriginalCharts:-} ]]; then
            # Unity Mono retains intermediate precision in the planet angle calculations.
            mono --optimize=-float32 "$release/$suite.exe" sync44
        fi
        for fixture in SeedbeanChart QuartzFixture; do
            [[ ${!fixture:-} != none ]] || echo "INCOMPLETE: ran without the $fixture checks"
        done
        [[ $QuartzFixture != none ]] || continue
        other=${QuartzFixture12:-"$game/Mods/Quartz/Runtime/versions/3.0.8-alpha-12/QuartzUmm.dll"}
        [[ $QuartzFixture != *alpha-12* ]] || other="${other/alpha-12/alpha-11}"
        # The updater retains only two versions. Use the pinned release when alpha-12 has rotated out.
        if [[ ! -f "$other" && -z ${QuartzFixture12:-} && "$other" == *alpha-12* ]]; then
            curl -fsSL --max-time 60 https://github.com/PrismMods/Quartz/releases/download/v3.0.8-alpha-12/QuartzUmm.zip -o "$release/QuartzUmm.zip"
            echo "2babea647d25b0c7a4cf101359fb23608a123cb5a1656acff8fe74f0a736228c  $release/QuartzUmm.zip" | sha256sum -c -
            other="$release/3.0.8-alpha-12/QuartzUmm.dll"
            mkdir "${other%/*}"
            unzip -p "$release/QuartzUmm.zip" Quartz/Runtime/versions/3.0.8-alpha-12/QuartzUmm.dll > "$other"
        fi
        QuartzFixture="$other" mono "$release/$suite.exe" quartz
        for latest in "$game"/Mods/Quartz/Runtime/versions/3.0.8-alpha-{13,14}/QuartzUmm.dll; do
            if [[ -f "$latest" && "$latest" != "$QuartzFixture" && "$latest" != "$other" ]]; then
                QuartzFixture="$latest" mono "$release/$suite.exe" quartz
            fi
        done
    fi
done
