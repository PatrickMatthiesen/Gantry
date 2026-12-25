#!/usr/bin/env bash

main() (
    set -euo pipefail

    fail() {
        printf 'Error: %s\n' "$1" >&2
        exit 1
    }

    os=$(uname -s)
    arch=$(uname -m)
    case "$os/$arch" in
        Linux/x86_64|Linux/amd64) rid=linux-x64 ;;
        Darwin/arm64|Darwin/aarch64) rid=osx-arm64 ;;
        *) fail "Unsupported platform: $os/$arch. Use Linux x64 or macOS arm64." ;;
    esac

    version=${GANTRY_VERSION:-}
    if [[ -z "$version" ]]; then
        release=$(curl -fsSL --max-time 30 https://api.github.com/repos/PatrickMatthiesen/Gantry/releases/latest) ||
            fail 'Could not fetch the latest Gantry release. Set GANTRY_VERSION to install a specific version.'
        version=$(printf '%s\n' "$release" | sed -n 's/.*"tag_name"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p')
    fi
    version=${version#v}
    [[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+([-+][a-zA-Z0-9.+-]+)?$ ]] ||
        fail "Invalid Gantry release version: ${version:-<empty>}"

    archive="gantry-$version-$rid.tar.gz"
    release_url="https://github.com/PatrickMatthiesen/Gantry/releases/download/v$version"
    tmp_dir=$(mktemp -d)
    staged_binary=
    trap 'rm -rf -- "$tmp_dir"; if [[ -n "$staged_binary" ]]; then rm -f -- "$staged_binary"; fi' EXIT

    printf 'Downloading Gantry %s for %s...\n' "$version" "$rid"
    curl -fsSL --max-time 180 "$release_url/$archive" -o "$tmp_dir/$archive" ||
        fail "Could not download $release_url/$archive"
    curl -fsSL --max-time 30 "$release_url/SHA256SUMS.txt" -o "$tmp_dir/SHA256SUMS.txt" ||
        fail "Could not download $release_url/SHA256SUMS.txt"

    expected=$(awk -v name="$archive" '$2 == name || $2 == "*" name { print tolower($1) }' "$tmp_dir/SHA256SUMS.txt")
    [[ "$expected" =~ ^[a-f0-9]{64}$ ]] || fail "Expected one valid SHA-256 checksum for $archive."
    if command -v sha256sum >/dev/null 2>&1; then
        actual=$(sha256sum < "$tmp_dir/$archive")
    elif command -v shasum >/dev/null 2>&1; then
        actual=$(shasum -a 256 < "$tmp_dir/$archive")
    else
        fail 'Install sha256sum or shasum to verify the release.'
    fi
    [[ "${actual%% *}" == "$expected" ]] || fail "SHA-256 checksum mismatch for $archive."

    tar -xzf "$tmp_dir/$archive" -C "$tmp_dir" gantry
    [[ -f "$tmp_dir/gantry" && ! -L "$tmp_dir/gantry" ]] ||
        fail "Expected a regular gantry executable in $archive."

    install_dir="$HOME/.gantry/bin"
    link_dir="$HOME/.local/bin"
    binary="$install_dir/gantry"
    link="$link_dir/gantry"
    mkdir -p "$install_dir" "$link_dir"
    [[ ! -d "$binary" ]] || fail "$binary is a directory."
    if [[ -e "$link" || -L "$link" ]]; then
        [[ -L "$link" && "$(readlink "$link")" == "$binary" ]] ||
            fail "$link already exists. Move it aside before installing Gantry."
    fi

    staged_binary=$(mktemp "$install_dir/.gantry.XXXXXX")
    install -m 755 "$tmp_dir/gantry" "$staged_binary"
    mv -f -- "$staged_binary" "$binary"
    if [[ ! -L "$link" ]]; then
        ln -s "$binary" "$link"
    fi
    template_archive="gantry-templates-$version.zip"
    if awk -v name="$template_archive" '$2 == name || $2 == "*" name { found = 1 } END { exit !found }' "$tmp_dir/SHA256SUMS.txt"; then
        if ! "$binary" templates update; then
            printf 'Could not cache project templates. Retry with gantry templates update.\n' >&2
        fi
    fi

    printf 'Installed Gantry %s at %s\n' "$version" "$link"
    case ":${PATH:-}:" in
        *":$link_dir:"*) ;;
        *) printf 'Add Gantry to your PATH: export PATH="$HOME/.local/bin:$PATH"\n' ;;
    esac
)

main
