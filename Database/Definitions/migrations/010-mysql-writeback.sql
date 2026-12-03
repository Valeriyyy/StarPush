-- MySQL Writeback (ADR 0008).
--
-- A lost Writeback Position is a new kind of Incident, on either engine. MySQL keeps no position for a reader,
-- so this application keeps it: the binary log file and offset Writeback has confirmed up to, and when that
-- change was made, so the Bindings stage can warn before the server purges it. Each Two-way Target Table also
-- has where in the binary log it became Two-way, so changes to it from before then are never written back.
-- Postgres uses none of these: its replication slot keeps the position.
BEGIN;

ALTER TABLE salesforce.incidents DROP CONSTRAINT IF EXISTS incidents_kind_check;
ALTER TABLE salesforce.incidents ADD CONSTRAINT incidents_kind_check
    CHECK (kind IN ('Retrying', 'Blocked', 'CheckpointDiscarded', 'WritebackPositionLost', 'Started', 'Stopped'));

ALTER TABLE salesforce.target_connection
    ADD COLUMN IF NOT EXISTS writeback_position text NULL,
    ADD COLUMN IF NOT EXISTS writeback_position_at timestamptz NULL;

CREATE TABLE IF NOT EXISTS salesforce.writeback_table_starts (
    table_name varchar(255) NOT NULL,
    start_position text NOT NULL,
    CONSTRAINT writeback_table_starts_pkey PRIMARY KEY (table_name)
);

COMMIT;
