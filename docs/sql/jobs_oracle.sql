-- Oracle schema for SkiJobControl (OracleJobRepository)
CREATE TABLE jobs (
    job_id        VARCHAR2(128)  NOT NULL PRIMARY KEY,
    job_type      VARCHAR2(64)   NOT NULL,                -- Oracle treats '' as NULL, so a blank type is rejected
    payload       CLOB,
    status        NUMBER(2)      DEFAULT 0    NOT NULL,   -- 0 Pending, 1 Processing, 2 Succeeded, 9 Failed
    priority      NUMBER(5)      DEFAULT 0    NOT NULL,
    scheduled_at  TIMESTAMP,                              -- UTC, NULL = run immediately
    worker_id     VARCHAR2(128),
    execution_id  VARCHAR2(32),                           -- new value per dequeue; fences off executions that lost their lease
    lease_expire  TIMESTAMP,                              -- UTC
    retry_count   NUMBER(3)      DEFAULT 0    NOT NULL,
    max_retries   NUMBER(3)      DEFAULT 3    NOT NULL,
    last_error    VARCHAR2(2000),                         -- longer errors are cut by JobRetryPolicy.TruncateError
    timeout_seconds NUMBER(5),                            -- NULL = Host:JobTimeoutSeconds
    update_time   TIMESTAMP      DEFAULT SYS_EXTRACT_UTC(SYSTIMESTAMP) NOT NULL
);

-- Covers the dequeue query: status filter + ordering
CREATE INDEX ix_jobs_dequeue ON jobs (status, priority DESC, update_time);
-- Covers lease reclaim
CREATE INDEX ix_jobs_lease ON jobs (status, lease_expire);

-- Jobs that a job still waits for; a row disappears when depends_on has succeeded.
CREATE TABLE job_dependencies (
    job_id        VARCHAR2(128)  NOT NULL REFERENCES jobs ON DELETE CASCADE,
    depends_on    VARCHAR2(128)  NOT NULL REFERENCES jobs,
    PRIMARY KEY (job_id, depends_on)
);
CREATE INDEX ix_job_dependencies_on ON job_dependencies (depends_on);

-- One row per attempt to run a job
CREATE TABLE job_executions (
    execution_id  VARCHAR2(32)   NOT NULL PRIMARY KEY,
    job_id        VARCHAR2(128)  NOT NULL REFERENCES jobs ON DELETE CASCADE,
    worker_id     VARCHAR2(128)  NOT NULL,
    started_at    TIMESTAMP      NOT NULL,                -- UTC, like every time below
    finished_at   TIMESTAMP,
    outcome       VARCHAR2(16),                           -- Succeeded, Failed, Terminated, Released, LeaseExpired
    error         VARCHAR2(2000)
);
CREATE INDEX ix_job_executions_job ON job_executions (job_id, started_at);

CREATE TABLE job_schedules (
    schedule_id     VARCHAR2(100)  NOT NULL PRIMARY KEY,
    cron            VARCHAR2(100)  NOT NULL,
    time_zone       VARCHAR2(64)   NOT NULL,
    job_type        VARCHAR2(64)   NOT NULL,
    payload         CLOB,
    priority        NUMBER(5)      DEFAULT 0 NOT NULL,
    max_retries     NUMBER(3)      DEFAULT 3 NOT NULL,
    timeout_seconds NUMBER(5),
    enabled         NUMBER(1)      DEFAULT 1 NOT NULL,
    next_run        TIMESTAMP      NOT NULL,
    last_job_id     VARCHAR2(128)
);

-- The operators' event log
CREATE TABLE system_events (
    event_id      NUMBER         GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    event_level   VARCHAR2(8)    NOT NULL,
    message       VARCHAR2(2000) NOT NULL,
    event_time    TIMESTAMP      NOT NULL
);
CREATE INDEX ix_system_events_time ON system_events (event_time);
