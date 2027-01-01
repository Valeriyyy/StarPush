-- SQL Server Writeback (ADR 0009).
--
-- Whether this application turned SQL Server's Change Data Capture on in the Target Database, so that it turns it off
-- again when no Two-way Binding is left, and never turns off what someone else turned on. A Capture that had to be
-- replaced without an overlap is a new kind of Incident: changes made in that moment may not be written back.
-- The Writeback Position and table starts are kept where MySQL's are (migration 010).
BEGIN;

ALTER TABLE salesforce.incidents DROP CONSTRAINT IF EXISTS incidents_kind_check;
ALTER TABLE salesforce.incidents ADD CONSTRAINT incidents_kind_check
    CHECK (kind IN ('Retrying', 'Blocked', 'CheckpointDiscarded', 'WritebackPositionLost', 'WritebackChangesMissed',
                    'Started', 'Stopped'));

ALTER TABLE salesforce.target_connection
    ADD COLUMN IF NOT EXISTS writeback_enabled_capture boolean NOT NULL DEFAULT false;

COMMIT;
