#!/usr/bin/env bash
# Backs up an Oracle schema and restores it into another one with the commands of docs/SKERPAPI-Backup-and-Restore.md.
#
#   tests/backup-test.sh <container> <password of SYSTEM>
#
# The container is a gvenzl/oracle-free one for tests. Two schemas and a directory are created in it and removed again.
set -euo pipefail
cd "$(dirname "$0")/.."

readonly CONTAINER=$1 ADMIN_PASSWORD=$2
readonly DB=//localhost/FREEPDB1 FROM=SKIJOB_BACKUP_A TO=SKIJOB_BACKUP_B DIR=SKIJOB_BACKUP_TEST PASSWORD=Backup_test_1
readonly FOLDER=/tmp/skijob-backup-test

fail() { echo "FAIL: $*" >&2; exit 1; }
# sql <user/password>: runs the script on stdin and fails with its first error
sql() { (echo "WHENEVER SQLERROR EXIT FAILURE ROLLBACK"; echo "SET FEEDBACK OFF HEADING OFF PAGESIZE 0 DEFINE OFF"; cat) | docker exec -i "$CONTAINER" sqlplus -s -L "$1@$DB"; }
admin() { sql "system/$ADMIN_PASSWORD"; }
# expect <what> <expected> <query>
expect() { local got; got=$(echo "$3;" | sql "$TO/$PASSWORD" | xargs); [ "$got" = "$2" ] || fail "$1: expected '$2', got '$got'"; echo "ok: $1"; }

remove() {
  docker exec "$CONTAINER" rm -rf "$FOLDER"
  admin <<SQL
BEGIN
  FOR u IN (SELECT username FROM all_users WHERE username IN ('$FROM', '$TO')) LOOP EXECUTE IMMEDIATE 'DROP USER ' || u.username || ' CASCADE'; END LOOP;
  FOR d IN (SELECT directory_name FROM all_directories WHERE directory_name = '$DIR') LOOP EXECUTE IMMEDIATE 'DROP DIRECTORY ' || d.directory_name; END LOOP;
END;
/
SQL
}

remove # left over from an interrupted run
trap 'remove || true' EXIT
docker exec "$CONTAINER" mkdir "$FOLDER"
admin <<SQL
CREATE DIRECTORY $DIR AS '$FOLDER';
CREATE USER $FROM IDENTIFIED BY $PASSWORD QUOTA UNLIMITED ON USERS;
CREATE USER $TO IDENTIFIED BY $PASSWORD QUOTA UNLIMITED ON USERS;
GRANT CREATE SESSION, CREATE TABLE, CREATE SEQUENCE TO $FROM, $TO;
GRANT READ, WRITE ON DIRECTORY $DIR TO $FROM, $TO;
SQL
sql "$FROM/$PASSWORD" < docs/sql/jobs_oracle.sql
sql "$FROM/$PASSWORD" <<'SQL'
INSERT INTO jobs (job_id, job_type, status) VALUES ('DONE', 'noop', 2);
INSERT INTO jobs (job_id, job_type, status, last_error) VALUES ('FAILED', 'noop', 9, 'its own error');
INSERT INTO jobs (job_id, job_type) VALUES ('WAITING', 'noop');
INSERT INTO jobs (job_id, job_type) VALUES ('DEPENDENT', 'noop');
INSERT INTO jobs (job_id, job_type, scheduled_at) VALUES ('LATER', 'noop', SYS_EXTRACT_UTC(SYSTIMESTAMP) + INTERVAL '1' DAY);
INSERT INTO jobs (job_id, job_type, status, worker_id, execution_id, lease_expire)
  VALUES ('RUNNING', 'noop', 1, 'node', 'E1', SYS_EXTRACT_UTC(SYSTIMESTAMP) + INTERVAL '1' HOUR);
INSERT INTO job_dependencies VALUES ('DEPENDENT', 'WAITING');
INSERT INTO job_executions (execution_id, job_id, worker_id, started_at) VALUES ('E1', 'RUNNING', 'node', SYS_EXTRACT_UTC(SYSTIMESTAMP));
INSERT INTO job_schedules (schedule_id, cron, time_zone, job_type, next_run) VALUES ('DUE', '0 2 * * *', 'UTC', 'noop', SYS_EXTRACT_UTC(SYSTIMESTAMP) - INTERVAL '1' HOUR);
INSERT INTO job_schedules (schedule_id, cron, time_zone, job_type, next_run) VALUES ('NOT_DUE', '0 2 * * *', 'UTC', 'noop', SYS_EXTRACT_UTC(SYSTIMESTAMP) + INTERVAL '1' HOUR);
INSERT INTO system_events (event_level, message, event_time) VALUES ('info', 'before the backup', SYSTIMESTAMP);
DECLARE c CLOB; BEGIN
  FOR i IN 1..30 LOOP c := c || RPAD(UNISTR('\4E2D\6587') || i, 2000, 'x'); END LOOP;
  UPDATE jobs SET payload = c WHERE job_id = 'DONE';
END;
/
COMMIT;
SQL

# Oracle finds the state at a time only to about 3 seconds, so an export started right away can miss what was just committed.
for _ in $(seq 60); do
  visible=$(echo "SELECT COUNT(*) FROM jobs AS OF TIMESTAMP SYSTIMESTAMP;" | sql "$FROM/$PASSWORD" 2>&1 | xargs) || visible=
  [ "$visible" = 6 ] && break
  sleep 0.5
done
[ "$visible" = 6 ] || fail "the rows to back up do not become visible at SYSTIMESTAMP"

# pump <file for its output> <expdp or impdp> <arguments...>
pump() { local log=$1; shift; docker exec "$CONTAINER" "$@" >"$log" 2>&1 || { cat "$log"; fail "$1"; }; }
log=$(mktemp)
pump "$log" expdp "$FROM/$PASSWORD@$DB" "SCHEMAS=$FROM" "DIRECTORY=$DIR" DUMPFILE=skijob.dmp LOGFILE=export.log FLASHBACK_TIME=SYSTIMESTAMP
echo "ok: backup"
echo "UPDATE jobs SET status = 2 WHERE job_id = 'WAITING';" | sql "$FROM/$PASSWORD" # not in the backup
pump "$log" impdp "$TO/$PASSWORD@$DB" "REMAP_SCHEMA=$FROM:$TO" "DIRECTORY=$DIR" DUMPFILE=skijob.dmp LOGFILE=import.log TRANSFORM=SEGMENT_ATTRIBUTES:N
rm -f "$log"
echo "ok: restore"

expect "the restored rows are those of the backup" "6 1 1 2 1" "SELECT (SELECT COUNT(*) FROM jobs), (SELECT COUNT(*) FROM job_dependencies),
  (SELECT COUNT(*) FROM job_executions), (SELECT COUNT(*) FROM job_schedules), (SELECT COUNT(*) FROM system_events) FROM dual"
expect "changes after the backup are not in it" "0" "SELECT status FROM jobs WHERE job_id = 'WAITING'"
structure() {
  sql "$1/$PASSWORD" <<'SQL'
SET LINESIZE 200
SELECT table_name, column_name, data_type, data_length, data_precision, nullable FROM user_tab_columns ORDER BY 1, 2;
SELECT table_name, uniqueness, index_type, (SELECT COUNT(*) FROM user_ind_columns c WHERE c.index_name = i.index_name) FROM user_indexes i WHERE index_type <> 'LOB' ORDER BY 1, 2, 3, 4;
SELECT table_name, constraint_type, delete_rule, status, COUNT(*) FROM user_constraints GROUP BY table_name, constraint_type, delete_rule, status ORDER BY 1, 2, 3, 4;
SQL
}
[ "$(structure $FROM)" = "$(structure $TO)" ] || fail "tables, indexes or constraints differ: $(diff <(structure $FROM) <(structure $TO))"
echo "ok: tables, indexes and constraints are the same"
different=$(admin <<SQL | xargs
SELECT COUNT(*) FROM $FROM.jobs a JOIN $TO.jobs b ON a.job_id = b.job_id WHERE a.payload IS NOT NULL AND DBMS_LOB.COMPARE(a.payload, b.payload) = 0;
SQL
)
[ "$different" = 1 ] || fail "the large payload is not the same"
echo "ok: the large payload is the same"

if docker exec -i "$CONTAINER" sqlplus -s -L "$TO/$PASSWORD@$DB" < docs/sql/after_restore.sql >/dev/null; then fail "after_restore.sql should refuse while a job is running"; fi
expect "after_restore.sql refuses while a job is running, and changes nothing" "0" "SELECT status FROM jobs WHERE job_id = 'WAITING'"
echo "UPDATE jobs SET lease_expire = SYS_EXTRACT_UTC(SYSTIMESTAMP) - INTERVAL '1' SECOND WHERE status = 1;" | sql "$TO/$PASSWORD"
docker exec -i "$CONTAINER" sqlplus -s -L "$TO/$PASSWORD@$DB" < docs/sql/after_restore.sql
expect "nothing that may have run after the backup runs again by itself" "DEPENDENT:9 DONE:2 FAILED:9 LATER:0 RUNNING:9 WAITING:9" "SELECT job_id || ':' || status FROM jobs ORDER BY job_id"
expect "only those jobs got the explanation" "3" "SELECT COUNT(*) FROM jobs WHERE last_error LIKE 'Restored from a backup:%'"
expect "only the overdue schedule is off" "DUE:0 NOT_DUE:1" "SELECT schedule_id || ':' || enabled FROM job_schedules ORDER BY schedule_id"
expect "new events still get an id of their own" "3" "SELECT COUNT(DISTINCT event_id) FROM system_events"

echo "PASSED"
