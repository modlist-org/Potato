#!/usr/bin/env bash
# Builds the probe, prepares a disposable chart copy and checks finished captures.
# It never starts the game or writes to the game directory.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../.." && pwd)

usage() {
    cat >&2 <<'EOF'
usage: probe.sh build
       probe.sh prepare CHART FROM TO NEW_DIR
       probe.sh verify DIR
FROM and TO are song seconds. Set GameDir for another game location, Settle for the
seconds to wait between loading and Play (default 5), and Uncapped=0 to keep the
player's own VSync and FPS limit.
EOF
    exit 2
}
hash() { if command -v sha256sum >/dev/null; then sha256sum "$1"; else shasum -a 256 "$1"; fi | cut -c1-64; }
value() { sed -n "s/^$1=//p" "$2"; }

case ${1:-} in
build)
    [[ $# = 1 ]] || usage
    if [[ -n ${GameDir:-} ]]; then dotnet build "$here/ChartProbe.csproj" -c Release "-p:GameDir=$GameDir"
    else dotnet build "$here/ChartProbe.csproj" -c Release; fi
    echo "Mod folder: $repo/bin/ChartProbe"
    ;;
prepare)
    [[ $# = 5 ]] || usage
    chart=$2 from=$3 to=$4 dir=$5
    [[ -f $chart ]] || { echo "No such chart: $chart" >&2; exit 1; }
    number='^[0-9]+([.][0-9]+)?$'
    [[ $from =~ $number && $to =~ $number && ${Settle:-5} =~ $number ]] || usage
    awk -v a="$from" -v b="$to" 'BEGIN { exit !(b + 0 > a + 0) }' || { echo "TO must be after FROM" >&2; exit 1; }
    awk -v s="${Settle:-5}" 'BEGIN { exit !(s + 0 >= 1) }' || { echo "Settle must be at least 1" >&2; exit 1; }
    [[ ${Uncapped:-1} = [01] ]] || usage
    chart="$(cd "$(dirname "$chart")" && pwd -P)/$(basename "$chart")"
    folder=$(dirname "$chart")
    # Create the parent first so a target inside the chart folder can be recognized.
    mkdir -p "$(dirname "$dir")"
    dir="$(cd "$(dirname "$dir")" && pwd -P)/$(basename "$dir")"
    case "$dir/" in "$folder"/*) echo "NEW_DIR must be outside the chart folder" >&2; exit 1 ;; esac
    mkdir "$dir"
    # Follow links so that no file in the copy leads back to the original.
    cp -RL "$folder" "$dir/chart"
    sha=$(hash "$chart")
    [[ $(hash "$dir/chart/$(basename "$chart")") = "$sha" ]] || { echo "Copy differs from the original" >&2; exit 1; }
    printf '%s\n' "source=$chart" "chart=$(basename "$chart")" "sha256=$sha" "from=$from" "to=$to" \
        "settle=${Settle:-5}" "uncapped=${Uncapped:-1}" > "$dir/request.txt"
    echo "Game arguments, with a new LABEL for each capture:"
    printf '%s\n' "-chartProbe \"$dir/request.txt\" -chartProbeLabel LABEL"
    ;;
verify)
    [[ $# = 2 && -f $2/request.txt ]] || usage
    request=$2/request.txt bad=0 found=0
    sha=$(value sha256 "$request")
    for file in "$(value source "$request")" "$2/chart/$(value chart "$request")"; do
        if [[ -f $file && $(hash "$file") = "$sha" ]]; then echo "unchanged $file"
        else echo "CHANGED OR MISSING $file"; bad=1; fi
    done
    for log in "$2"/*.log; do
        [[ -f $log ]] || continue
        found=1
        echo "== $(basename "$log" .log)"
        grep -E ' (chart loaded|song loaded|setup|mods|sample|frames|warning|RESULT)' "$log" || true
        if ! grep -q ' RESULT PASS$' "$log" || [[ ! -s ${log%.log}.tsv ]]; then echo "INCOMPLETE"; bad=1; fi
    done
    [[ $found = 1 ]] || { echo "No captures yet"; bad=1; }
    exit $bad
    ;;
*) usage ;;
esac
