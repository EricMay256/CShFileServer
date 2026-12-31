#!/usr/bin/env bash
set -euo pipefail

project_root=$(cd -- "$(dirname -- "$0")/.." && pwd)
cd -- "$project_root"
publish_root="$project_root/bin/publish"
package="$publish_root/linux-x64"
archive="$publish_root/TestProject-linux-x64.tar.gz"

if [[ -e $package || -e $archive ]]; then
    printf 'The package or archive already exists in %s. Move it before republishing.\n' "$publish_root" >&2
    exit 1
fi

dotnet publish TestProject.csproj -c Release -r linux-x64 --self-contained false -p:UseAppHost=true -o "$package"
git archive --format=tar HEAD SampleContent | tar -xf - -C "$package"

log="$publish_root/smoke-linux.log"
(
    cd -- "$package"
    exec ./TestProject --urls=http://127.0.0.1:0 --FolderStats:Enabled=false \
        --Logging:LogLevel:Microsoft.Hosting.Lifetime=Information
) >"$log" 2>&1 &
server_pid=$!

cleanup() {
    kill "$server_pid" 2>/dev/null || true
    wait "$server_pid" 2>/dev/null || true
}
trap cleanup EXIT

base_url=
for ((attempt = 0; attempt < 150; attempt++)); do
    base_url=$(sed -nE 's/.*Now listening on: (http:\/\/127\.0\.0\.1:[0-9]+).*/\1/p' "$log")
    if [[ -n $base_url ]] || ! kill -0 "$server_pid" 2>/dev/null; then
        break
    fi
    sleep 0.2
done

if [[ -z $base_url ]]; then
    cat "$log" >&2
    printf 'The published Linux executable did not bind a local port.\n' >&2
    exit 1
fi

page=$(curl --fail --silent --show-error --max-time 10 "$base_url/")
javascript=$(curl --fail --silent --show-error --max-time 10 "$base_url/js/app.js")
listing=$(curl --fail --silent --show-error --max-time 10 "$base_url/api/files?path=")
if [[ $page != *'Browse files'* || -z $javascript || $listing != *'"name":"readme.txt"'* ]]; then
    printf 'The published app did not serve its UI, JavaScript, and default sample listing.\n' >&2
    exit 1
fi

tar -czf "$archive" -C "$publish_root" linux-x64
printf 'Created %s\n' "$archive"
