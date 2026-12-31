#!/usr/bin/env bash
set -euo pipefail

# Run the publish job's inline guards in isolation. No checkout, push or release step runs here.
workflow=.github/workflows/release.yml
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
extract() {
    awk -v name="$1" '
        $0 == "      - name: " name { found=1 }
        found && /^        run: \|/ { body=1; next }
        body && /^          / { print substr($0,11); next }
        body { exit }
    ' "$workflow" > "$2"
    test -s "$2"
}
extract 'Check release ancestry and version' "$tmp/tag"
extract 'Check installer records' "$tmp/records"
expect_failure() {
    if bash "$1" >/dev/null 2>&1; then echo "Unexpected acceptance: $2" >&2; exit 1; fi
}
export GITHUB_SHA=$(git rev-parse HEAD)
export GITHUB_REF_NAME=v$(sed -n 's|.*<Version>\(.*\)</Version>.*|\1|p' src/DLSSVersionToolkit/DLSSVersionToolkit.csproj)
sed 's|origin/main|HEAD|g' "$tmp/tag" > "$tmp/on-main"
bash "$tmp/on-main"
GITHUB_REF_NAME=v0.0 expect_failure "$tmp/on-main" 'mismatched project version'
sed 's|origin/main|HEAD^|g' "$tmp/tag" > "$tmp/off-main"
expect_failure "$tmp/off-main" 'commit not on main'

export TAG=0.80 URL=fixture.exe SHA=$(printf '%064d' 1)
cd "$tmp"
mkdir winget bucket
winget=winget/dlss-version-toolkit.yaml
scoop=bucket/dlss-version-toolkit.json
printf 'PackageVersion: "%s"\n    InstallerUrl: %s\n    InstallerSha256: %s\n' "$TAG" "$URL" "$SHA" > "$winget"
printf '{"version":"%s","url":"%s","hash":"%s"}\n' "$TAG" "$URL" "$SHA" > "$scoop"
bash records
for field in PackageVersion InstallerUrl InstallerSha256; do
    cp "$winget" original
    sed "/$field:/d" original > "$winget"
    expect_failure records "$field missing"
    mv original "$winget"
done
for field in version url hash; do
    cp "$scoop" original
    jq "del(.$field)" original > "$scoop"
    expect_failure records "$field missing"
    mv original "$scoop"
done
sed 's/"0.80"/0.80/' "$winget" > unquoted
mv unquoted "$winget"
expect_failure records 'numeric Winget version'
