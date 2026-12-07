#!/usr/bin/env bash
set -euo pipefail
source "$(dirname -- "${BASH_SOURCE[0]}")/linux-mod-common.sh"

usage() {
    printf '%s\n' 'Usage: bash scripts/test-mod.sh [--game-dir DIR] [--enhanced-reactors-dir DIR] [--server-only]'
}

game_dir=
enhanced_reactors=
mode=full
while (( $# > 0 )); do
    case "$1" in
        --game-dir) game_dir=${2:?Missing game directory}; shift 2 ;;
        --enhanced-reactors-dir) enhanced_reactors=${2:?Missing Enhanced Reactors directory}; shift 2 ;;
        --server-only) mode=server-only; shift ;;
        -h|--help) usage; exit 0 ;;
        *) usage >&2; fail "Unknown argument: $1" ;;
    esac
done

game_dir=${game_dir:-$(mod_path "${BAROTRAUMA_DIR:-}" BarotraumaDir)}
enhanced_reactors=${enhanced_reactors:-$(mod_path "${ENHANCED_REACTORS_DIR:-}" EnhancedReactorsDir)}
[[ -n $game_dir && -f $game_dir/DedicatedServer.dll && -f $game_dir/libsteam_api64.so ]] ||
    fail 'Point --game-dir, BAROTRAUMA_DIR or BarotraumaDir at a native Linux Barotrauma installation.'
[[ -n $enhanced_reactors && -f $enhanced_reactors/filelist.xml ]] ||
    fail 'Point --enhanced-reactors-dir, ENHANCED_REACTORS_DIR or EnhancedReactorsDir at the folder containing filelist.xml.'
game_dir=$(realpath -e -- "$game_dir")
enhanced_reactors=$(realpath -e -- "$enhanced_reactors")

runner_dir="$repo_root/tests/OutpostScenarios"
dotnet build "$runner_dir/OutpostScenarios.csproj" --configuration Release --verbosity quiet \
    -p:NuGetAudit=false "-p:BarotraumaDir=$game_dir"
project="$repo_root/EnhancedReactorAI.sln"
if [[ $mode == server-only ]]; then
    project="$repo_root/src/Server/EnhancedReactorAI.Server.csproj"
fi
dotnet build "$project" --configuration Release "-p:BarotraumaDir=$game_dir"
test_root=$(python3 "$mod_files" scenario "$game_dir" "$enhanced_reactors" "$mode")

cd -- "$test_root"
export LD_LIBRARY_PATH="$game_dir/linux64:$game_dir${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"
exec dotnet "$runner_dir/bin/Linux/Release/net8.0/OutpostScenarios.dll" "$game_dir"
