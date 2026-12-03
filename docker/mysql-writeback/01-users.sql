-- The Target Connection's login: writes rows, and may tag its own writes (ADR 0008).
CREATE USER IF NOT EXISTS 'starpush_writer'@'%' IDENTIFIED BY 'writer';
GRANT ALL PRIVILEGES ON starpush_target.* TO 'starpush_writer'@'%';
GRANT TRANSACTION_GTID_TAG, SESSION_VARIABLES_ADMIN ON *.* TO 'starpush_writer'@'%';

-- The Replication Credential: reads the binary log only.
CREATE USER IF NOT EXISTS 'starpush_replication'@'%' IDENTIFIED BY 'replication';
GRANT REPLICATION SLAVE, REPLICATION CLIENT ON *.* TO 'starpush_replication'@'%';
GRANT SELECT ON starpush_target.* TO 'starpush_replication'@'%';

-- A login that may write but not tag, for the tests that prove an untagged write is refused.
CREATE USER IF NOT EXISTS 'starpush_untagged'@'%' IDENTIFIED BY 'untagged';
GRANT ALL PRIVILEGES ON starpush_target.* TO 'starpush_untagged'@'%';
