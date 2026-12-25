-- Run once after restoring a backup, as the schema owner, before any Console or Host is started.
--
-- What happened after the backup is not in it: a job that looks unfinished may have run since. Started now, every Host would
-- run those jobs again. So they are marked as failed with an explanation; an operator retries the ones that have not run.
-- Jobs scheduled for a time that is still to come cannot have run and are left alone.
WHENEVER SQLERROR EXIT FAILURE ROLLBACK
SET SERVEROUTPUT ON FEEDBACK OFF

DECLARE
    now    CONSTANT TIMESTAMP     := SYS_EXTRACT_UTC(SYSTIMESTAMP);
    reason CONSTANT VARCHAR2(200) := 'Restored from a backup: it may have run after the backup was made. Check before retrying.';
    active NUMBER;
    held   NUMBER;
BEGIN
    -- This would stop every waiting job of a working system.
    SELECT COUNT(*) INTO active FROM jobs WHERE status = 1 AND lease_expire > now;
    IF active > 0 THEN
        RAISE_APPLICATION_ERROR(-20001, active || ' job(s) are running. Stop every Host and check that this is the restored schema. '
            || 'If the backup is only minutes old, try again in a few minutes.');
    END IF;

    UPDATE job_executions SET finished_at = now, outcome = 'LeaseExpired', error = reason WHERE finished_at IS NULL;

    UPDATE jobs
    SET status = 9, execution_id = NULL, lease_expire = NULL, last_error = reason, update_time = now
    WHERE status = 1 OR (status = 0 AND (scheduled_at IS NULL OR scheduled_at <= now));
    held := SQL%ROWCOUNT;

    -- A run that has become due may have been queued after the backup too. Turning a schedule on again plans its next run from then on.
    FOR s IN (SELECT schedule_id FROM job_schedules WHERE enabled = 1 AND next_run <= now ORDER BY schedule_id FOR UPDATE) LOOP
        UPDATE job_schedules SET enabled = 0 WHERE schedule_id = s.schedule_id;
        INSERT INTO system_events (event_level, message, event_time)
        VALUES ('warn', 'Restored from a backup: schedule ' || s.schedule_id || ' turned off. Check whether it has run, then turn it on again.', now);
        DBMS_OUTPUT.PUT_LINE('Schedule turned off: ' || s.schedule_id);
    END LOOP;

    INSERT INTO system_events (event_level, message, event_time)
    VALUES ('warn', 'Restored from a backup: ' || held || ' unfinished job(s) marked as failed.', now);
    DBMS_OUTPUT.PUT_LINE('Unfinished jobs marked as failed: ' || held);
    COMMIT;
END;
/
