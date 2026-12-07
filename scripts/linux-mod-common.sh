# Sourced by the Linux build and scenario commands.
repo_root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
mod_files="$repo_root/scripts/linux-mod-files.py"

fail() {
    printf '%s\n' "$*" >&2
    exit 1
}

mod_path() {
    if [[ -n $1 ]]; then
        printf '%s\n' "$1"
    elif [[ ${GITHUB_ACTIONS:-} != true ]]; then
        python3 "$mod_files" property "$2"
    fi
}
