#!/usr/bin/env bash
# Unpacks an archive of scripts/package.sh and runs a job with the programs in it, as after an installation.
# Then replaces all API keys while they run, as in docs/SKERPAPI-Developer-Handbook.md, section 2.6.
#
#   tests/package-test.sh <archive> <expected version>
#
# Runs on Linux and, in Git Bash, on Windows. Needs the ASP.NET Core runtime, curl, jq and the ports 15249 and 15250.
set -euo pipefail

readonly ARCHIVE=$1 VERSION=$2 URL=http://localhost:15249
KEY=old-operator-key-0123456789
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

# console_keys <name:role:key>...
console_keys() {
  printf '%s\n' "$@" | jq -Rn '{Security: {Keys: [inputs | sub("\r$"; "") | split(":") | {Name: .[0], Role: .[1], Key: .[2]}]}}' > console/appsettings.Production.json
}
host_key() { jq -n --arg key "$1" '{Host: {ApiKey: $key}}' > host/appsettings.Production.json; }
code_is() { [ "$(curl -s -m 10 -o /dev/null -w '%{http_code}' -H "X-Api-Key: $2" "$URL/api/auth/check")" = "$1" ]; }

export Repository__Provider=File Repository__JobsFilePath="$work/jobs.json"
if [ -n "$exe" ]; then Repository__JobsFilePath=$(cygpath -w "$work/jobs.json"); fi
console_keys "admin:Operator:$KEY" "hosts:Host:old-host-key-0123456789"
host_key old-host-key-0123456789
(cd console && Console__HttpPort=15249 Console__GrpcPort=15250 exec "./SkiJobControl.Console$exe") >"$work/console.log" 2>&1 &
pids+=($!)
wait_for 60 "the Console reports version $VERSION" is /api/auth/me .version "$VERSION"
curl -fsS "$URL/" | grep -q SkiJobControl || fail "the Web UI is missing"
echo "ok: the Web UI is there"

(cd host && Host__ConsoleUrl=http://localhost:15250 exec "./SkiJobControl.Host$exe") >"$work/host.log" 2>&1 &
pids+=($!)
wait_for 60 "a Host of version $VERSION is connected" is /api/control/nodes '.[0].version' "$VERSION"
api /api/jobs -H 'Content-Type: application/json' -d '{"jobId":"PACKAGE_1","jobType":"report","payload":"{\"durationMs\":200}"}' >/dev/null
wait_for 60 "a Worker of the package runs a job" is /api/jobs/PACKAGE_1 .status Succeeded

console_keys "admin:Operator:$KEY" "hosts:Host:old-host-key-0123456789" "admin2:Operator:new-operator-key-0123456789" "hosts2:Host:new-host-key-0123456789"
wait_for 15 "a new key works without a restart" code_is 204 new-operator-key-0123456789
host_key new-host-key-0123456789
sessions() { grep -c "Connecting to Console" "$work/host.log"; }
before=$(sessions)
sleep 2 # until the Host has read its file
console_keys "admin2:Operator:new-operator-key-0123456789" "hosts2:Host:new-host-key-0123456789"
wait_for 15 "the old key is refused" code_is 401 "$KEY"
KEY=new-operator-key-0123456789
reconnected() { [ "$(sessions)" -gt "$before" ] && is /api/control/nodes length 1; }
wait_for 30 "the Host has reconnected with its new key" reconnected
api /api/jobs -H 'Content-Type: application/json' -d '{"jobId":"PACKAGE_2","jobType":"report","payload":"{\"durationMs\":200}"}' >/dev/null
wait_for 60 "jobs still run" is /api/jobs/PACKAGE_2 .status Succeeded

echo "PASSED"
