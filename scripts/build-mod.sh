#!/usr/bin/env bash
set -euo pipefail
source "$(dirname -- "${BASH_SOURCE[0]}")/linux-mod-common.sh"

usage() {
    printf '%s\n' 'Usage: bash scripts/build-mod.sh [--configuration Debug|Release]' \
        '    [--game-dir DIR] [--windows-game-dir DIR] [--install [--local-mods-dir DIR]]'
}

configuration=Release
game_dir=
windows_game_dir=
local_mods=
install=false
while (( $# > 0 )); do
    case "$1" in
        --configuration) configuration=${2:?Missing configuration}; shift 2 ;;
        --game-dir) game_dir=${2:?Missing game directory}; shift 2 ;;
        --windows-game-dir) windows_game_dir=${2:?Missing Windows game directory}; shift 2 ;;
        --local-mods-dir) local_mods=${2:?Missing LocalMods directory}; shift 2 ;;
        --install) install=true; shift ;;
        -h|--help) usage; exit 0 ;;
        *) usage >&2; fail "Unknown argument: $1" ;;
    esac
done

[[ $configuration == Debug || $configuration == Release ]] || fail 'Use Debug or Release.'
game_dir=${game_dir:-$(mod_path "${BAROTRAUMA_DIR:-}" BarotraumaDir)}
[[ -n $game_dir ]] || fail 'Set BarotraumaDir in Directory.Build.local.props, set BAROTRAUMA_DIR or pass --game-dir.'
game_dir=$(realpath -e -- "$game_dir")
if $install; then
    local_mods=${local_mods:-$(mod_path "${LOCAL_MODS_DIR:-}" LocalModsDir)}
    local_mods=${local_mods:-"$game_dir/LocalMods"}
    [[ -d $local_mods ]] || fail "LocalMods directory not found: $local_mods"
fi

solution="$repo_root/EnhancedReactorAI.sln"
dotnet build "$solution" --configuration "$configuration" \
    -p:BarotraumaPlatform=Linux "-p:BarotraumaDir=$game_dir"
mode=native
if [[ -n $windows_game_dir ]]; then
    windows_game_dir=$(realpath -e -- "$windows_game_dir")
    dotnet build "$solution" --configuration "$configuration" \
        -p:BarotraumaPlatform=Windows "-p:BarotraumaDir=$windows_game_dir"
    mode=dual
fi

package=$(python3 "$mod_files" package "$configuration" "$mode")
printf 'Package: %s\n' "$package"
if $install; then
    python3 "$mod_files" install "$package" "$local_mods"
fi
