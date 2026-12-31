-- Run by the container's health check until it succeeds, and again after, so every step is safe to repeat.
IF DB_ID('starpush_target') IS NULL CREATE DATABASE starpush_target;
GO
-- The Target Connection's login: in db_owner, so StarPush sets up everything but Change Data Capture itself (ADR 0009).
IF SUSER_ID('starpush_writer') IS NULL CREATE LOGIN starpush_writer WITH PASSWORD = 'Starpush!Writer1';
-- The Replication Credential: StarPush grants it what it reads.
IF SUSER_ID('starpush_replication') IS NULL CREATE LOGIN starpush_replication WITH PASSWORD = 'Starpush!Reader1';
GO
USE starpush_target;
GO
IF USER_ID('starpush_writer') IS NULL BEGIN
    CREATE USER starpush_writer FOR LOGIN starpush_writer;
    ALTER ROLE db_owner ADD MEMBER starpush_writer;
END
IF USER_ID('starpush_replication') IS NULL CREATE USER starpush_replication FOR LOGIN starpush_replication;
-- Takes a sysadmin, which starpush_writer is not.
IF (SELECT is_cdc_enabled FROM sys.databases WHERE name = 'starpush_target') = 0 EXEC sys.sp_cdc_enable_db;
GO
