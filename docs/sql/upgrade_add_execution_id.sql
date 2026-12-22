-- Upgrades a jobs table created before execution_id existed. Stop every Console and Host first:
-- older Hosts update jobs without checking execution_id. Jobs that were Processing at that point
-- are re-queued by the new Hosts once their lease expires.
ALTER TABLE jobs ADD (execution_id VARCHAR2(32));
