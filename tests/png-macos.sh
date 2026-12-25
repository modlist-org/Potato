#!/usr/bin/env bash
# The PNG checks alone, on macOS: Managed=<game's Managed folder> tests/png-macos.sh
# Needs a Release build, dotnet and mono. Reads the game's assemblies and writes only below obj.
set -euo pipefail
cd "$(dirname "$0")/.."
umm="$Managed/UnityModManager"
mkdir -p obj
out=$(mktemp -d "$PWD/obj/png.XXXXXXXX")
trap 'rm -rf -- "$out"' EXIT
cp bin/Release/netstandard2.1/Potato.dll "$out/"
sdk=$(dotnet --version)
csc=$(dotnet --list-sdks | awk -v v="$sdk" '$1==v {sub(/^[^ ]+ \[/, ""); sub(/\]$/, ""); print}')
refs=("$out/Potato.dll" "$umm/0Harmony.dll" "$umm/UnityModManager.dll"
      "$Managed"/{mscorlib,System,System.Core,System.Xml,netstandard,Assembly-CSharp,Assembly-CSharp-firstpass,RDTools,DOTween,UnityEngine.CoreModule,UnityEngine.AudioModule,UnityEngine.TextRenderingModule,UnityEngine.ParticleSystemModule}.dll)
dotnet "$csc/$sdk/Roslyn/bincore/csc.dll" -nologo -nostdlib+ -noconfig -optimize+ \
    -out:"$out/UnifiedVerifier.exe" "${refs[@]/#/-r:}" tests/VirtualFixture.cs tests/UnifiedVerifier/*.cs
# Mono needs the class libraries it was built with before the game's.
MONO_PATH="$(dirname "$(dirname "$(realpath "$(command -v mono)")")")/lib/mono/4.5:$out:$umm:$Managed" TMPDIR="$out" mono "$out/UnifiedVerifier.exe" png
