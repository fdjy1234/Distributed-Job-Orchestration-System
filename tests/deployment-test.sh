#!/usr/bin/env bash
# Starts the whole docker-compose.yml, runs jobs through it and stops it again.
# The images run under the names of a release (docker-compose.release.yml), so that the release workflow can publish what was tested here.
#
#   tests/deployment-test.sh              build the images first
#   SKIP_BUILD=1 tests/deployment-test.sh use the images of the previous run
#
# Needs docker compose, curl and jq, and the ports 5249 and 5250 to be free.
# It has a compose project of its own, so it never touches the containers or data of a real deployment.
set -euo pipefail
cd "$(dirname "$0")/.."

export COMPOSE_PROJECT_NAME=skijob-deployment-test
export COMPOSE_FILE=docker-compose.yml
export SKIJOB_VERSION=${SKIJOB_VERSION:-0.0.0-test}
SKIJOB_OPERATOR_KEY=$(od -An -N24 -tx1 /dev/urandom | tr -d ' \n')
SKIJOB_HOST_KEY=$(od -An -N24 -tx1 /dev/urandom | tr -d ' \n')
export SKIJOB_OPERATOR_KEY SKIJOB_HOST_KEY
readonly URL=http://localhost:5249

finish() {
  local code=$?
  if [ "$code" -ne 0 ]; then
    echo "FAILED. Container state and logs:"
    docker compose ps -a || true
    docker compose logs --no-color --tail 150 || true
  fi
  docker compose down -v --timeout 5 >/dev/null 2>&1 || true
  exit "$code"
}
trap finish EXIT

fail() { echo "FAIL: $*" >&2; exit 1; }

# wait_for <seconds> <what> <command...>
wait_for() {
  local limit=$1 what=$2 end; shift 2
  end=$((SECONDS + limit))
  until "$@"; do
    [ "$SECONDS" -lt "$end" ] || fail "not within ${limit}s: $what"
    sleep 1
  done
  echo "ok: $what"
}

api() { curl -fsS -m 10 -H "X-Api-Key: $SKIJOB_OPERATOR_KEY" "$URL$1" "${@:2}"; }
# status_code <key> <path>
status_code() { curl -s -m 10 -o /dev/null -w '%{http_code}' ${1:+-H "X-Api-Key: $1"} "$URL$2"; }
expect_code() { local got; got=$(status_code "$2" "$3"); [ "$got" = "$1" ] || fail "$4: expected $1, got $got"; echo "ok: $4 ($1)"; }

nodes_connected() { [ "$(api /api/control/nodes 2>/dev/null | jq length)" = "$1" ]; }
job_is() { [ "$(api "/api/jobs/$1" 2>/dev/null | jq -r .status)" = "$2" ]; }
enqueue() { api /api/jobs -H 'Content-Type: application/json' -d "{\"jobId\":\"$1\",\"jobType\":\"report\",\"payload\":\"{\\\"durationMs\\\":$2}\"}" >/dev/null; }
host_metrics() { docker compose exec -T console curl -fsS -m 5 http://host:9464/metrics 2>/dev/null | grep -q '^skijob'; }

docker compose down -v --timeout 5 >/dev/null 2>&1 || true # left over from an interrupted run
if [ -z "${SKIP_BUILD:-}" ]; then
  docker compose build
  for name in console host; do docker tag "$COMPOSE_PROJECT_NAME-$name" "ghcr.io/fdjy1234/skijobcontrol-$name:$SKIJOB_VERSION"; done
fi
export COMPOSE_FILE=docker-compose.yml:docker-compose.release.yml
docker compose up -d --no-build --pull never --wait --wait-timeout 90 --scale host=2
wait_for 30 "both Hosts connected with the Host key" nodes_connected 2
versions=$({ api /api/auth/me | jq -r .version; api /api/control/nodes | jq -r '.[].version'; } | sort | uniq -c | xargs)
[ "$versions" = "3 $SKIJOB_VERSION" ] || fail "expected the Console and both Hosts to report $SKIJOB_VERSION, got: $versions"
echo "ok: the Console and both Hosts report version $SKIJOB_VERSION"

expect_code 401 "" /api/jobs "no key is refused"
expect_code 403 "$SKIJOB_HOST_KEY" /api/jobs "the Host key cannot use the API"
wait_for 20 "Host metrics are reachable inside the network" host_metrics

enqueue DEPLOY_1 500
wait_for 30 "a job queued through the API is run by a Worker" job_is DEPLOY_1 Succeeded

docker compose restart console >/dev/null 2>&1
wait_for 60 "Hosts reconnect after a Console restart" nodes_connected 2
wait_for 5 "the job survived the restart" job_is DEPLOY_1 Succeeded

enqueue DEPLOY_2 10000
wait_for 20 "a long job is running" job_is DEPLOY_2 Processing
docker compose stop host >/dev/null 2>&1
wait_for 5 "stopping the Hosts let the running job finish" job_is DEPLOY_2 Succeeded
codes=$(docker compose ps -aq host | xargs docker inspect -f '{{.State.ExitCode}}' | sort -u)
[ "$codes" = 0 ] || fail "Hosts should exit with 0, got: $codes"
echo "ok: Hosts exited cleanly"

# The commands of docs/SKERPAPI-Backup-and-Restore.md, section 7
backup=$(mktemp)
docker compose stop >/dev/null 2>&1
docker compose run --rm -T --no-deps --entrypoint tar console -C /data -czf - . > "$backup"
docker compose start console >/dev/null 2>&1
wait_for 60 "the Console is back after the backup" job_is DEPLOY_1 Succeeded
enqueue AFTER_BACKUP 500
docker compose stop >/dev/null 2>&1
docker compose run --rm -T --no-deps --entrypoint sh console -c 'rm -f /data/* && tar -C /data -xzf -' < "$backup"
rm -f "$backup"
docker compose start console >/dev/null 2>&1
wait_for 60 "a job of the backup is there after restoring it" job_is DEPLOY_1 Succeeded
expect_code 404 "$SKIJOB_OPERATOR_KEY" /api/jobs/AFTER_BACKUP "a job queued after the backup is not"
docker compose start host >/dev/null 2>&1
wait_for 30 "both Hosts are back" nodes_connected 2
enqueue DEPLOY_3 500
wait_for 30 "jobs run on the restored data" job_is DEPLOY_3 Succeeded

echo "PASSED"
