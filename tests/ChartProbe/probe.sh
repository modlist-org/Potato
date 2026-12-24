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
       probe.sh visual CHART NEW_DIR TIME...
       probe.sh verify DIR
FROM, TO and TIME are song seconds from 0 to below 36000. visual takes one screenshot
at each TIME: up to 20, increasing by at least 0.5. verify checks the chart files and
that every capture finished; it does not compare captures.
Set GameDir for another game location, Settle for the seconds to wait between loading
and Play (1 to 600, default 5), and Uncapped=0 to keep the player's own VSync and FPS
limit.
EOF
    exit 2
}
hash() { if command -v sha256sum >/dev/null; then sha256sum "$1"; else shasum -a 256 "$1"; fi | cut -c1-64; }
value() { sed -n "s/^$1=//p" "$2"; }
number='^[0-9]+([.][0-9]+)?$'
fail() { echo "$1" >&2; exit 1; }
# The limits below match Request in ChartProbe.cs, which checks them again in the game.
holds() { awk -v a="$1" -v b="$2" "BEGIN { exit !($3) }"; }

# prepare CHART NEW_DIR REQUEST_LINE...
prepare() {
    local chart=$1 dir=$2 folder sha
    shift 2
    [[ -f $chart ]] || fail "No such chart: $chart"
    [[ ${Settle:-5} =~ $number && ${Uncapped:-1} = [01] ]] || usage
    holds "${Settle:-5}" 0 'a >= 1 && a <= 600' || fail "Settle must be from 1 to 600"
    chart="$(cd "$(dirname "$chart")" && pwd -P)/$(basename "$chart")"
    folder=$(dirname "$chart")
    # Create the parent first so a target inside the chart folder can be recognized.
    mkdir -p "$(dirname "$dir")"
    dir="$(cd "$(dirname "$dir")" && pwd -P)/$(basename "$dir")"
    case "$dir/" in "$folder"/*) fail "NEW_DIR must be outside the chart folder" ;; esac
    mkdir "$dir"
    # Follow links so that no file in the copy leads back to the original.
    cp -RL "$folder" "$dir/chart"
    sha=$(hash "$chart")
    [[ $(hash "$dir/chart/$(basename "$chart")") = "$sha" ]] || fail "Copy differs from the original"
    printf '%s\n' "source=$chart" "chart=$(basename "$chart")" "sha256=$sha" "$@" \
        "settle=${Settle:-5}" "uncapped=${Uncapped:-1}" > "$dir/request.txt"
    echo "Game arguments, with a new LABEL for each capture:"
    printf '%s\n' "-chartProbe \"$dir/request.txt\" -chartProbeLabel LABEL"
}

case ${1:-} in
build)
    [[ $# = 1 ]] || usage
    if [[ -n ${GameDir:-} ]]; then dotnet build "$here/ChartProbe.csproj" -c Release "-p:GameDir=$GameDir"
    else dotnet build "$here/ChartProbe.csproj" -c Release; fi
    echo "Mod folder: $repo/bin/ChartProbe"
    ;;
prepare)
    [[ $# = 5 && $3 =~ $number && $4 =~ $number ]] || usage
    holds "$3" "$4" 'b > a && b < 36000' || fail "TO must be after FROM and below 36000"
    prepare "$2" "$5" "from=$3" "to=$4"
    ;;
visual)
    [[ $# -ge 4 ]] || usage
    [[ $# -le 23 ]] || fail "Use up to 20 times"
    chart=$2 dir=$3
    shift 3
    last=-1
    for time in "$@"; do
        [[ $time =~ $number ]] || usage
        holds "$last" "$time" 'b - a >= 0.5 - 1e-9 && b < 36000' ||
            fail "Times must increase by at least 0.5 seconds and stay below 36000"
        last=$time
    done
    prepare "$chart" "$dir" "shots=$*"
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
        grep -E ' (chart loaded|song loaded|starting|setup|mods|sample|shot|frames|warning|RESULT)' "$log" || true
        if ! grep -q ' RESULT PASS$' "$log" || [[ ! -s ${log%.log}.tsv ]]; then echo "INCOMPLETE"; bad=1; fi
    done
    [[ $found = 1 ]] || { echo "No captures yet"; bad=1; }
    exit $bad
    ;;
*) usage ;;
esac
