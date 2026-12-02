#!/usr/bin/env bash
set -euo pipefail

repo=HikariRisser/netzapret
repo_root=$(cd -- "$(dirname -- "$0")/../.." && pwd -P)
cd "$repo_root"

fail() {
    printf '%s\n' "$*" >&2
    exit 1
}

[[ $# == 2 ]] || fail "Usage: $0 PACKAGE_DIRECTORY RELEASE_NOTES.md"
directory=$(realpath -e -- "$1")
notes=$(realpath -e -- "$2")
[[ -z $(git status --porcelain) ]] || fail 'Commit the source changes before publishing.'
[[ $(git remote get-url --push origin) == "https://github.com/$repo.git" ]] || fail 'origin must be the NetZapret fork.'

version=$(sed -nE 's:^[[:space:]]*<Version>([0-9]+\.[0-9]+\.[0-9]+)</Version>.*$:\1:p' Directory.Build.props)
[[ $version =~ ^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$ ]] || fail 'A stable three-part project version is required.'
tag=v$version
commit=$(git rev-parse HEAD)
[[ $(cat "$directory/BUILD") == "$commit" ]] || fail 'The packages must be built from HEAD.'

deb="netzapret_${version}_amd64.deb"
assets=("$deb" NetZapret-Setup-x64.exe NetZapret-windows-x64.zip SHA256SUMS)
for asset in "${assets[@]}"; do
    [[ -f $directory/$asset && -s $directory/$asset ]] || fail "Missing release asset: $asset"
done
[[ $(dpkg-deb -f "$directory/$deb" Version) == "$version" ]] || fail 'The Debian package version must match the release.'
(
    cd "$directory"
    sha256sum --strict -c SHA256SUMS
)

releases() {
    gh api --paginate "repos/$repo/releases?per_page=100" | jq -sc 'add // []'
}

require_newer() {
    local published existing newest
    published=$(jq -r '.[] | select(.draft == false and .prerelease == false) | .tag_name' <<< "$1")
    while IFS= read -r existing; do
        if [[ $existing =~ ^v[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
            newest=$(printf '%s\n' "$existing" "$tag" | sort -V | tail -n 1)
            [[ $newest == "$tag" && $existing != "$tag" ]] ||
                fail "Published version $existing is equal to or newer than $tag."
        fi
    done <<< "$published"
}

all=$(releases)
require_newer "$all"

# Both updates are ordinary fast-forwards. Git rejects divergence without replacing either branch.
git -c credential.helper= -c 'credential.helper=!gh auth git-credential' push --atomic origin \
    "$commit:refs/heads/master" "$commit:refs/heads/cross-platform"

draft=$(jq -c --arg tag "$tag" '[.[] | select(.tag_name == $tag)][0] // null' <<< "$all")
if [[ $draft == null ]]; then
    gh release create "$tag" -R "$repo" --target "$commit" --draft --title "NetZapret $tag" --notes-file "$notes"
    all=$(releases)
    draft=$(jq -c --arg tag "$tag" '[.[] | select(.tag_name == $tag)][0] // null' <<< "$all")
fi
jq -e --arg commit "$commit" '(.draft == true) and (.target_commitish == $commit)' <<< "$draft" >/dev/null ||
    fail 'The release must be an unpublished draft targeting the package commit.'
release_id=$(jq -r '.id' <<< "$draft")

check_asset() {
    local entry=$1 asset=$2 digest size
    digest=$(sha256sum -- "$directory/$asset" | cut -d ' ' -f1)
    size=$(stat -c %s -- "$directory/$asset")
    jq -e --arg digest "sha256:$digest" --argjson size "$size" \
        '.state == "uploaded" and .digest == $digest and .size == $size' <<< "$entry" >/dev/null
}

for asset in "${assets[@]}"; do
    entry=$(jq -c --arg name "$asset" '[.assets[] | select(.name == $name)][0] // null' <<< "$draft")
    if [[ $entry == null ]]; then
        gh release upload "$tag" "$directory/$asset" -R "$repo"
    elif ! check_asset "$entry" "$asset"; then
        fail "Draft asset $asset differs from the verified local package."
    fi
done

remote=$(gh api "repos/$repo/releases/$release_id")
for asset in "${assets[@]}"; do
    entry=$(jq -c --arg name "$asset" '[.assets[] | select(.name == $name)][0] // null' <<< "$remote")
    check_asset "$entry" "$asset" || fail "GitHub did not verify $asset."
done

all=$(releases)
require_newer "$all"
gh release edit "$tag" -R "$repo" --draft=false --latest
