#!/usr/bin/env bash
# Unpacks an archive of scripts/package.sh and runs a job with the programs in it, as after an installation.
#
#   tests/package-test.sh <archive> <expected version>
#
# Runs on Linux and, in Git Bash, on Windows. Needs the ASP.NET Core runtime, curl, jq and the ports 15249 and 15250.
set -euo pipefail

readonly ARCHIVE=$1 VERSION=$2 URL=http://localhost:15249 KEY=package-test-key-0123456789
work=$(mktemp -d)
pids=()

finish() {
  local code=$?
  [ "${#pids[@]}" -eq 0 ] || kill "${pids[@]}" 2>/dev/null || true
  wait 2>/dev/null || true
  if [ "$code" -ne 0 ]; then echo "FAILED. Logs:"; tail -n 40 "$work"/*.log || true; fi
  rm -rf "$work" 2>/dev/null || true
  exit "$code"
}
trap finish EXIT

fail() { echo "FAIL: $*" >&2; exit 1; }
wait_for() {
  local limit=$1 what=$2 end; shift 2
  end=$((SECONDS + limit))
  until "$@"; do [ "$SECONDS" -lt "$end" ] || fail "not within ${limit}s: $what"; sleep 1; done
  echo "ok: $what"
}
api() { curl -fsS -m 10 -H "X-Api-Key: $KEY" "$URL$1" "${@:2}"; }
# is <path> <jq expression> <expected value, optionally followed by +commit>
is() { local got; got=$(api "$1" 2>/dev/null | jq -r "$2" | tr -d '\r'); [ "${got%%+*}" = "$3" ]; }

case $ARCHIVE in
  *.zip) # as in the Explorer; Git Bash has no unzip
    powershell -NoProfile -Command "\$ProgressPreference = 'SilentlyContinue'; Expand-Archive -Path '$(cygpath -w "$ARCHIVE")' -DestinationPath '$(cygpath -w "$work")'"
    exe=.exe ;;
  *) tar -C "$work" -xzf "$ARCHIVE"; exe= ;;
esac
cd "$work"/skijobcontrol-*

export Repository__Provider=File Repository__JobsFilePath="$work/jobs.json"
if [ -n "$exe" ]; then Repository__JobsFilePath=$(cygpath -w "$work/jobs.json"); fi
(cd console && Security__ApiKey=$KEY Console__HttpPort=15249 Console__GrpcPort=15250 exec "./SkiJobControl.Console$exe") >"$work/console.log" 2>&1 &
pids+=($!)
wait_for 60 "the Console reports version $VERSION" is /api/auth/me .version "$VERSION"
curl -fsS "$URL/" | grep -q SkiJobControl || fail "the Web UI is missing"
echo "ok: the Web UI is there"

(cd host && Host__ApiKey=$KEY Host__ConsoleUrl=http://localhost:15250 exec "./SkiJobControl.Host$exe") >"$work/host.log" 2>&1 &
pids+=($!)
wait_for 60 "a Host of version $VERSION is connected" is /api/control/nodes '.[0].version' "$VERSION"
api /api/jobs -H 'Content-Type: application/json' -d '{"jobId":"PACKAGE_1","jobType":"report","payload":"{\"durationMs\":200}"}' >/dev/null
wait_for 60 "a Worker of the package runs a job" is /api/jobs/PACKAGE_1 .status Succeeded

echo "PASSED"
