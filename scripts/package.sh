#!/usr/bin/env bash
# Builds what a release offers for download: one archive per operating system and their checksums.
#
#   scripts/package.sh <version, e.g. 1.2.3> [output folder, default dist]
#
# Needs the .NET SDK, zip, tar and jq. The archives need the ASP.NET Core runtime on the target machine.
set -euo pipefail
cd "$(dirname "$0")/.."

readonly VERSION=$1 OUT=${2:-dist}
mkdir -p "$OUT"
readonly DIST=$(cd "$OUT" && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

publish() { dotnet publish "SkiJobControl.$1" -c Release -r "$2" --self-contained false -p:Version="$VERSION" -o "$3" --nologo -v quiet; }

for rid in win-x64 linux-x64; do
  name=skijobcontrol-$VERSION-$rid
  folder=$work/$name
  publish Console "$rid" "$folder/console"
  publish Host "$rid" "$folder/host"
  publish Worker "$rid" "$folder/host/worker"

  # The path in the source is that of a debug build next to it.
  worker=worker/SkiJobControl.Worker
  [ "$rid" != win-x64 ] || worker=$worker.exe
  jq --arg path "$worker" '.Host.WorkerPath = $path' SkiJobControl.Host/appsettings.json > "$folder/host/appsettings.json"

  mkdir "$folder/docs" && cp -r docs/config docs/sql docs/*.md "$folder/docs/"
  jq --arg path "$worker" '.Host.WorkerPath = $path' docs/config/host.sample.json > "$folder/docs/config/host.sample.json"
  cp docker-compose.yml docker-compose.release.yml "$folder/"

  if [ "$rid" = win-x64 ]; then
    rm -f "$DIST/$name.zip"
    (cd "$work" && zip -qr "$DIST/$name.zip" "$name")
  else
    tar -C "$work" -czf "$DIST/$name.tar.gz" "$name"
  fi
done
(cd "$DIST" && sha256sum "skijobcontrol-$VERSION-"*.* > SHA256SUMS && cat SHA256SUMS)
