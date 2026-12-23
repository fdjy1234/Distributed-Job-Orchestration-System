-- Upgrades a jobs table created when job_id was VARCHAR2(64). The API accepts job ids of up to 128 characters.
-- Existing rows are kept; the new version can be started before or after this script.
ALTER TABLE jobs MODIFY (job_id VARCHAR2(128));
