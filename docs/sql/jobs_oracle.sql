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
    update_time   TIMESTAMP      DEFAULT SYS_EXTRACT_UTC(SYSTIMESTAMP) NOT NULL
);

-- Covers the dequeue query: status filter + ordering
CREATE INDEX ix_jobs_dequeue ON jobs (status, priority DESC, update_time);
-- Covers lease reclaim
CREATE INDEX ix_jobs_lease ON jobs (status, lease_expire);
