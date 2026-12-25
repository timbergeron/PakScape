#!/usr/bin/env bash
# Works out which platforms a build has to cover and prints them as job outputs.
# When in doubt it picks all of them.
set -euo pipefail

macos=false
windows=false
linux=false

build_all() {
    echo "Building every platform: $1" >&2
    macos=true
    windows=true
    linux=true
}

# Pushes are compared with the last build of main that passed, not with the previous
# commit, so a platform that failed or never got a runner stays due until it passes.
last_passing_commit() {
    gh run list --workflow build.yml --branch main --status success --limit 30 \
        --json headSha,event \
        --jq '[.[] | select(.event != "pull_request")][0].headSha // empty'
}

changed_files() {
    local base
    case "${GITHUB_EVENT_NAME}" in
        # A pull request is checked out as its merge commit, whose first parent is main.
        pull_request) base="HEAD^1" ;;
        push)
            base="$(last_passing_commit)" || return 1
            [[ -n "${base}" ]] || return 1
            git cat-file -e "${base}^{commit}" 2>/dev/null ||
                git fetch --quiet --depth=1 origin "${base}" || return 1
            ;;
        *) return 1 ;;
    esac
    echo "Comparing with ${base}" >&2
    git diff --name-only --no-renames "${base}" HEAD
}

if [[ "${GITHUB_EVENT_NAME}" == "workflow_dispatch" ]]; then
    build_all "started by hand"
elif files="$(changed_files)"; then
    while IFS= read -r file; do
        case "${file}" in
            "") ;;
            # The Linux app ships the macOS icons and is built on the Windows libraries.
            macos/PakScape/Assets.xcassets/*) macos=true; linux=true ;;
            macos/*) macos=true ;;
            windows/*) windows=true; linux=true ;;
            linux/*) linux=true ;;
            docs/* | CHANGELOG.md | CONTRIBUTING.md | README.md | SECURITY.md | LICENSE* | .gitignore) ;;
            *) build_all "${file} changed"; break ;;
        esac
    done <<< "${files}"
else
    build_all "no earlier build to compare with"
fi

printf 'macos=%s\nwindows=%s\nlinux=%s\n' "${macos}" "${windows}" "${linux}"
