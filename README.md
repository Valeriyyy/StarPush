<img src="StarPush/wwwroot/favicon.svg" alt="" width="96" height="96">

# StarPush

StarPush keeps a SQL database in step with Salesforce. It listens to Salesforce **Change Data Capture** events
over the **Pub/Sub API** (gRPC) and applies every create, update, delete and undelete to tables you choose in
Postgres, SQL Server, MySQL or SQLite. It can also go the other way: rows your own systems change are written back
to Salesforce. Two-way sync works on Postgres and MySQL, and is [coming soon](#coming-soon) for SQL Server and
SQLite.

Everything is configured from a web UI: connect an org, choose which objects to follow, point each one at a table
and map fields to columns. No code, and no Salesforce password stored anywhere. The same UI shows what syncing is
doing right now, what went wrong recently, and every change that couldn't be applied, with how to fix it.

## Why

Most Salesforce-to-database integrations poll the REST API on a schedule. That is slow (changes arrive minutes
late), expensive (every poll spends API calls whether anything changed or not) and lossy (deletes and fast
successive edits slip between polls).

Change Data Capture pushes each change the moment it is committed, and the event carries **only the fields that
changed**, so payloads are tiny. The Pub/Sub API delivers those events over a single long-lived gRPC stream and can
replay the last 72 hours, so nothing is lost across a restart. StarPush turns that stream into rows in your
database, so reporting, analytics and the rest of your systems can work from a copy that is seconds behind
Salesforce instead of hours.

Information on the Salesforce Pub/Sub API: <https://developer.salesforce.com/docs/platform/pub-sub-api/overview>

## How it works

```
 Salesforce org                          StarPush                                 Your database
┌────────────────────┐   gRPC stream   ┌──────────────────────────────┐   SQL   ┌──────────────────┐
│ Change Data Capture│ ──────────────▶ │ Worker                       │ ──────▶ │ Target Tables    │
│ (Primary Channel)  │  Avro payloads  │  decode → map → write        │         │ e.g. accounts    │
└────────────────────┘                 │                              │         └──────────────────┘
          ▲                            │ Writeback worker             │                  │
          └─────────── REST API ────── │  read changes → Salesforce   │ ◀─ change log ───┘
                                       └──────────────────────────────┘  (Postgres logical
                                                                          replication, MySQL
                                                                          binary log)
                                         App Database (Postgres): configuration, Checkpoints, keys
```

**Inbound: Salesforce → database**

1. StarPush subscribes to one Salesforce **Channel** (the **Primary Channel**), which carries change events for
   the objects you picked, such as `AccountChangeEvent`.
2. Each event arrives as an Apache Avro payload. StarPush fetches the Avro schema it was written with (and caches
   it), decodes it, and reads its header: which records changed, and whether it was a create, update, delete or
   undelete.
3. A **Binding** says which table the object lands in, and its **Field Mappings** say which Salesforce field feeds
   which column. Compound fields are flattened (`BillingAddress.City` becomes `BillingAddressCity`). Updates carry
   only the changed fields, so only those columns are written.
4. The **Key Mapping** column, which holds the Salesforce record ID, finds the row to update or delete. Creates
   are upserts on it, so an event delivered twice still leaves one row.

After each batch, StarPush saves a **Checkpoint**: the position in the stream it has fully applied. A dropped
connection, a database outage or a restart resumes from there. Delivery is therefore *at least once*, and every
write is safe to repeat. Events touching the same record are applied in order; unrelated records are applied in
parallel.

**Writeback: database → Salesforce (Postgres, MySQL and SQL Server)**

A Binding can be switched from **Inbound** to **Two-way**. StarPush then reads the table's changes from the
database's own change log and writes them to Salesforce: logical replication on Postgres, the row-based binary log
on MySQL, and SQL Server's Change Data Capture.

- A changed row with a Salesforce ID updates that record with only the fields that changed.
- A new row is upserted on a **Writeback Key**: a column that identifies the row, stored in a Salesforce External
  ID field. Sending it twice still creates one record, and the new record's ID is written back into the row.
- StarPush tags its own writes (a replication origin on Postgres, a tagged GTID on MySQL, a marker row on SQL Server), so changes it made itself
  are never sent back to Salesforce. Salesforce's change event for a written-back record is still applied inbound,
  because it carries whatever Salesforce automation changed in the same save.
- Changes in one database transaction are sent together, up to 200 records per Salesforce call.
- Each field can be Two-way, Inbound only or Writeback only. Fields Salesforce won't let you write are locked to
  Inbound only.
- Rows Salesforce refuses (a validation rule, a required field) are recorded as **Writeback Failures**, with
  Salesforce's reason, and can be retried or dismissed from the UI.
- Deletes are not written back.
- Writeback keeps its own place in the change log (its **Writeback Position**), so a restart resumes where it left
  off. If the database throws away changes Writeback hadn't read yet (a Postgres slot invalidated by
  `max_slot_wal_keep_size`, a MySQL binary log purged after `binlog_expire_logs_seconds`, or SQL Server's captured changes past their retention), StarPush records an
  Incident saying so and carries on from now. The Overview warns well before that happens.

SQLite is next; see [Coming soon](#coming-soon).

**Watching it run**

- The **Overview**'s worker card shows each direction's **Run State** (Idle, Blocked, Running or Retrying), how many
  events have been applied since startup, when Salesforce was last heard from, and how far behind Writeback is. It
  refreshes every 10 seconds.
- **Incidents** list what went wrong in the last 24 hours: a stretch of retrying (Salesforce or the database
  unreachable), a direction becoming blocked, a rejected Checkpoint, a lost Writeback Position, and each start and
  stop of the application (a start with no stop before it means the previous run crashed).
- An event StarPush could not apply (the database refused the row, for example a value too long for its column) is
  recorded as an **Inbound Failure** on its Binding's page, with what went wrong and how to fix it in Salesforce's
  and the database's terms, then skipped so the rest keep flowing. Dismiss it once it's dealt with. StarPush never
  edits or re-syncs your data itself.

**Connecting to Salesforce**

StarPush signs in with the OAuth 2.0 JWT Bearer flow against an **External Client App**, using a keypair it
generates for itself. It never asks for a Salesforce password or security token. The private key and the database
passwords you enter are encrypted with ASP.NET Data Protection, protected by a certificate you supply from outside
the database.

## Concepts

| Term | Meaning |
| --- | --- |
| **Org Connection** | How StarPush signs in to your Salesforce org. There is exactly one. |
| **Channel** / **Primary Channel** | A Salesforce stream carrying change events for chosen objects. StarPush follows one, the Primary Channel. |
| **Channel Member** | One object (an Entity such as `AccountChangeEvent`) carried on a Channel. |
| **Target Connection** | How StarPush reaches the database it writes to. Entered in the UI, never in a config file. |
| **App Database** | StarPush's own Postgres database: configuration, Checkpoints and keys. Separate from the Target Database, though it can be the same server. |
| **Binding** | The decision that one object's changes land in one Target Table. |
| **Field Mapping** / **Key Mapping** | Salesforce field → column. The Key Mapping is the column holding the Salesforce record ID. |
| **Checkpoint** | How far through the Channel's stream StarPush has applied everything. |
| **Sync Direction** | Inbound, or Two-way with Writeback. |
| **Writeback Key** | For Two-way: a column that identifies a row, paired with a Salesforce External ID field, so a new row is upserted rather than created twice. |
| **Replication Credential** | For Two-way: a second database login that may read the change log, so the Target Connection's own login never needs replication rights. |
| **Writeback Position** | How far through the database's change log Writeback has sent everything. |
| **Run State** | What a direction (inbound or Writeback) is doing now: Idle, Blocked, Running or Retrying. |
| **Incident** | Something that went wrong or changed in the last 24 hours, shown on the Overview. |
| **Inbound Failure** / **Writeback Failure** | One change that could not be applied, kept with the reason until you dismiss (or, for Writeback, retry) it. |

## Project layout

| Project | What it holds |
| --- | --- |
| `StarPush/` | The ASP.NET Core host: the inbound `Worker`, the `Writeback/` worker, event strategies, REST API and page controllers. |
| `app/` | The Svelte 5 + Vite frontend (Skeleton on Tailwind 4), mounted into server-rendered pages. |
| `Application/` | Services: Bindings and validation, Org and Target Connections, Writeback processing, pipeline status. |
| `Database/` | The App Database repositories, one Target Database repository per engine, Postgres and MySQL Writeback (`Writeback/`), and the SQL schema and migrations under `Definitions/`. |
| `Salesforce/` | Salesforce REST, Tooling and OAuth clients. |
| `DTO/`, `Common/` | Shared request/response types and retry policies. |
| `StarPush.Tests/` | xUnit v3 tests, with NSubstitute. |
| `docs/` | User guides (`setup.md`, `writeback.md`, `observability.md`) and architecture decisions (`adr/`). |

## Setting it up

### Requirements

- **.NET 11 SDK**
- **Node 20+** for the frontend
- **Postgres** for the App Database
- **A Target Database**: Postgres, SQL Server, MySQL or SQLite. It can be the same Postgres server as the App
  Database. Its tables must already exist; StarPush never creates them. For Two-way sync: Postgres 16+ or MySQL
  8.4+.
- **`openssl`**, to make the protecting certificate (on Windows, PowerShell can make it instead; see step 2)
- **A Salesforce org** and an administrator login

The commands below are given for macOS/Linux (bash), Windows PowerShell and Windows cmd. On Windows, `psql` comes
with the Postgres installer but isn't on the `PATH` by default; add its `bin` folder, e.g.
`C:\Program Files\PostgreSQL\16\bin`, or call it by its full path.

### 1. Create the App Database

Create a Postgres database (the examples call it `salesforce_grpc`), then build the schema with the setup script
followed by every migration, in order:

```bash
export APP_DB="postgresql://postgres:password@localhost/salesforce_grpc"

psql "$APP_DB" -f Database/DatabaseSetup.sql
for f in Database/Definitions/migrations/*.sql; do psql "$APP_DB" -v ON_ERROR_STOP=1 -f "$f"; done
```

Windows PowerShell:

```powershell
$env:APP_DB = "postgresql://postgres:password@localhost/salesforce_grpc"

psql $env:APP_DB -f Database\DatabaseSetup.sql
Get-ChildItem Database\Definitions\migrations\*.sql | Sort-Object Name |
    ForEach-Object { psql $env:APP_DB -v ON_ERROR_STOP=1 -f $_.FullName }
```

Windows cmd:

```bat
set APP_DB=postgresql://postgres:password@localhost/salesforce_grpc

psql "%APP_DB%" -f Database\DatabaseSetup.sql
for %f in (Database\Definitions\migrations\*.sql) do psql "%APP_DB%" -v ON_ERROR_STOP=1 -f "%f"
```

(In a `.bat` file, write `%%f` instead of `%f`.)

The setup script also creates two tables StarPush doesn't use, which need PostGIS. Without PostGIS installed you'll
see three `extension "postgis" is not available` errors at the top; they are harmless, and everything StarPush
needs is still created. The migrations are safe to re-run.

**Upgrading an existing install:** run only the migrations you haven't applied yet, in order. They are applied by
hand, never at startup, and the application fails with a "column does not exist" error until the newest is applied.
The recent ones:

| Migration | Adds | Until it's applied |
| --- | --- | --- |
| `007-writeback.sql` | Two-way Bindings: Sync Direction, Writeback Key, field directions, Writeback Defaults and Failures, the Replication Credential | Every Binding and Target Connection read fails |
| `008-worker-status.sql` | Inbound Failures and Incidents | The Overview, the Bindings pages, Disconnect and Repoint fail |
| `009-inbound-failure-detail.sql` | What each Inbound Failure's explanation is built from | Every Inbound Failure read and write fails |
| `010-mysql-writeback.sql` | MySQL Writeback's position, and the "lost Writeback Position" Incident | MySQL Writeback, and recording that Incident, fail |
| `011-sqlserver-writeback.sql` | Whether StarPush turned SQL Server's Change Data Capture on, and the "changes may not be written back" Incident | Repointing, SQL Server Writeback, and recording that Incident, fail |

### 2. Make the protecting certificate

The keys StarPush encrypts secrets with are themselves protected by a certificate you create and keep outside the
App Database:

```bash
openssl req -x509 -newkey rsa:2048 -nodes -days 3650 \
  -keyout dp.key -out dp.crt -subj "/CN=StarPush Data Protection"
openssl pkcs12 -export -out dp.pfx -inkey dp.key -in dp.crt -passout pass:

export STARPUSH_PROTECTING_CERT="$(base64 < dp.pfx | tr -d '\n')"
```

Set `STARPUSH_PROTECTING_CERT_PASSWORD` too if you gave the PFX a password. Alternatively, point
`DataProtection:ProtectingCertificate:FilePath` at the PFX file.

Windows PowerShell, no OpenSSL needed. Windows requires a password on an exported PFX:

```powershell
$cert = New-SelfSignedCertificate -Subject "CN=StarPush Data Protection" -KeyAlgorithm RSA -KeyLength 2048 `
    -KeyExportPolicy Exportable -NotAfter (Get-Date).AddYears(10) -CertStoreLocation Cert:\CurrentUser\My
$password = Read-Host -AsSecureString "Password for dp.pfx"
Export-PfxCertificate -Cert $cert -FilePath dp.pfx -Password $password
Remove-Item "Cert:\CurrentUser\My\$($cert.Thumbprint)"   # the PFX is what StarPush reads

# For this terminal only:
$env:STARPUSH_PROTECTING_CERT = [Convert]::ToBase64String([IO.File]::ReadAllBytes("$PWD\dp.pfx"))
$env:STARPUSH_PROTECTING_CERT_PASSWORD = "<the password you chose>"

# Or for every new terminal (your Windows user's environment):
[Environment]::SetEnvironmentVariable("STARPUSH_PROTECTING_CERT", $env:STARPUSH_PROTECTING_CERT, "User")
[Environment]::SetEnvironmentVariable("STARPUSH_PROTECTING_CERT_PASSWORD", $env:STARPUSH_PROTECTING_CERT_PASSWORD, "User")
```

Windows cmd: a base64 PFX is longer than `setx` accepts (1024 characters), so point StarPush at the file instead.
Make `dp.pfx` with OpenSSL or the PowerShell above, then:

```bat
setx DataProtection__ProtectingCertificate__FilePath "C:\path\to\dp.pfx"
setx STARPUSH_PROTECTING_CERT_PASSWORD "<the password you chose>"
```

`setx` takes effect in terminals opened afterwards. Use `set` instead of `setx` for the current terminal only.

> **Back up `dp.pfx`.** Without it, the stored Salesforce key and database passwords can't be decrypted, and the
> only way out is to disconnect and set everything up again.

### 3. Configure

Copy `StarPush/appsettingstemplate.json` to `StarPush/appsettings.json` (or use `dotnet user-secrets`). Only
deployment settings live here; nothing org-specific and no secrets beyond the App Database connection:

- `ConnectionStrings:appDatabase`: the App Database from step 1.
- `SalesforceConfig:ApiVersion`: `61.0` or later.
- `SalesforceConfig:PubSubEndpoint`: leave the default (it serves sandboxes and production alike) unless your org
  uses EU data residency: `https://api.deu.pubsub.salesforce.com:7443`.
- `SalesforceConfig:CallbackUrl`: `https://localhost:5001/api/orgconnection/bootstrap/callback` for local use.
  It must be well-formed even if you never use the browser sign-in.

### 4. Run

For local development, run the backend and the Vite dev server side by side. The pages load their scripts from
Vite in Debug builds.

```bash
dotnet dev-certs https --trust                    # once: trust the local HTTPS certificate
npm --prefix app install
npm --prefix app run dev                          # terminal 1: Vite on :5173
dotnet watch run --project StarPush/StarPush.csproj   # terminal 2: https://localhost:5001
```

Windows PowerShell or cmd (the same commands, with Windows paths):

```powershell
dotnet dev-certs https --trust
npm --prefix app install
npm --prefix app run dev                                  # terminal 1
dotnet watch run --project StarPush\StarPush.csproj        # terminal 2
```

For a self-contained build, `dotnet run -c Release --project StarPush/StarPush.csproj` (or `dotnet publish`) builds
the frontend into `StarPush/wwwroot/dist` itself.

Open <https://localhost:5001>. The **Overview** shows each setup stage and what it is waiting on. A fresh install
idles rather than failing; `GET /health` reports `Degraded` until it's connected.

### 5. Connect Salesforce

On the **Org Connection** page:

1. In Salesforce Setup, enable **External Client Apps** (*External Client Apps → Settings → Allow creation of
   external client apps*), then create one with OAuth enabled, the scopes `api` and `refresh_token`, the **JWT
   Bearer flow** enabled, and your `CallbackUrl` as its callback. Copy its **Consumer Key**.
2. In StarPush, enter the Consumer Key, the **Run-as User** (the event stream runs as this user, so their
   permissions bound what StarPush can see) and the **Administering User** (used to manage Channels; may be the
   same user), and whether the org is a sandbox. Saving generates StarPush's signing keypair.
3. Download the **Signing Certificate** from the page and upload it to the External Client App's *Digital
   Signatures*. Set *Permitted Users* to **Admin approved users are pre-authorized**, and assign both users a
   permission set granting **API Enabled** and access to the app.
4. Click **Connect to Salesforce**. If Salesforce refuses, the page shows Salesforce's own error alongside the setup step that most
   likely caused it. Permission changes take a minute to propagate, so retry before changing anything.

### 6. Set up the Target Connection

On the **Target Connection** page, pick the engine and enter its details. They are proved on save by reading the
database's tables. Changing the engine, host or database later (a **Repoint**) destroys every Binding, because they
were built against the old database's tables.

Once Bindings exist, the edit form locks the engine, host and database. To move to a different database, cancel the
edit and use **Point at a different database…** further down the page; it lists what will be destroyed and asks you
to confirm by typing the current database's name.

### 7. Choose what to follow

On the **Channels** page, create a Change Data Capture Channel (or use an existing one), add a member for each
object you want, such as `AccountChangeEvent`, and make it the **Primary Channel**. For a Channel never read before,
choose where to start: **Latest** (changes from now on) or **Earliest** (everything Salesforce still keeps, up to
72 hours back).

### 8. Bind objects to tables

On the **Bindings** page, choose a Target Table for each object, pick its Key Mapping column (a text column with a
unique constraint, holding the Salesforce ID), map fields to columns, and **Activate**. The editor checks every
mapping for type compatibility as you go, and changes reach the running worker without a restart.

### 9. Optional: Two-way

Two-way is available on **Postgres 16+**, **MySQL 8.4+** and **SQL Server 2019+** (Standard, Enterprise or Developer);
SQLite is [coming soon](#coming-soon). StarPush checks everything below when you switch a Binding to Two-way, and lists
anything missing with the exact SQL to fix it. The full guide is `docs/writeback.md`.

**In Salesforce,** add a **Text, External ID, Unique** field to the object to hold the Writeback Key, for example
`Row_Key__c` on Account.

**On Postgres:**

```sql
ALTER SYSTEM SET wal_level = logical;   -- then restart Postgres (see below)
ALTER SYSTEM SET max_slot_wal_keep_size = '10GB';   -- caps what the server keeps while Writeback is down
CREATE ROLE starpush_replication LOGIN PASSWORD '…' REPLICATION;
GRANT SELECT ON salesforce.accounts TO starpush_replication;          -- each Two-way table
GRANT EXECUTE ON FUNCTION pg_replication_origin_session_setup(text) TO starpush_writer;   -- the Target Connection's login
```

Restart Postgres so `wal_level` takes effect. On Windows, from PowerShell or cmd run as Administrator (the service
name of the standard installer; `Get-Service postgresql*` lists yours):

```powershell
Restart-Service postgresql-x64-16      # PowerShell
net stop postgresql-x64-16 && net start postgresql-x64-16      # cmd
```

On macOS with the same installer, `sudo launchctl kickstart -k system/postgresql-16`; on Linux, usually
`sudo systemctl restart postgresql`.

On Postgres, switching a Binding to Two-way creates a publication over the Two-way tables and sets
`REPLICA IDENTITY FULL` on them. These are table settings only, never columns or data. Besides what
SQL Server needs (below), they are the one thing StarPush ever changes in a Target Database.

**On MySQL:** StarPush changes nothing on a MySQL server; you (or your DBA) apply these. MariaDB is not supported
for Two-way, because it has no tagged GTIDs.

```sql
-- Writeback needs each changed row, whole, with its column names:
SET PERSIST binlog_format = 'ROW';           -- the default
SET PERSIST binlog_row_image = 'FULL';       -- the default
SET PERSIST binlog_row_metadata = 'FULL';    -- not the default

-- GTID mode, so StarPush can tag its own writes. Raise it one step at a time:
SET PERSIST enforce_gtid_consistency = ON;
SET PERSIST gtid_mode = OFF_PERMISSIVE;
SET PERSIST gtid_mode = ON_PERMISSIVE;
SET PERSIST gtid_mode = ON;

-- The Replication Credential reads the binary log:
CREATE USER 'starpush_replication'@'%' IDENTIFIED BY '…';
GRANT REPLICATION SLAVE, REPLICATION CLIENT ON *.* TO 'starpush_replication'@'%';

-- The Target Connection's login must be able to tag its writes:
GRANT TRANSACTION_GTID_TAG, SESSION_VARIABLES_ADMIN ON *.* TO 'starpush_writer'@'%';
```

Things to know on MySQL:

- **Binary log retention.** MySQL deletes binary logs after `binlog_expire_logs_seconds` (30 days by default),
  whether Writeback has read them or not. If Writeback is stopped for longer than that, the changes in the gap are
  never written back: an Incident says so and Writeback starts again from now. The Overview shows **Needs
  attention** once the oldest unsent change is half the retention old.
- **Text columns must be UTF-8** (`utf8mb4`, MySQL's default) or ASCII on Two-way tables.
- **Dates and times are exchanged in UTC.** Salesforce stores datetimes in UTC and shows them in each user's time
  zone. A `TIMESTAMP` column is shown in your MySQL session's time zone, so in a UTC session 12:45 PM Pacific reads
  as 20:45. To work in local time, set `time_zone` for your own session (`SET time_zone = 'America/Los_Angeles'`),
  never globally: StarPush writes UTC values over connections that use the server's default.
- Any tagged transaction is skipped, so another tool that tags its own GTIDs on the same server would not be
  written back.

**On SQL Server:** SQL Server Agent must be running, since it runs Change Data Capture. Express and Web don't have it.

```sql
-- Once, by a sysadmin, unless StarPush's own login is one:
USE warehouse;
EXEC sys.sp_cdc_enable_db;

-- The Target Connection's login. In db_owner, StarPush sets up everything else itself:
ALTER ROLE db_owner ADD MEMBER starpush_writer;

-- The Replication Credential: a login and a user, nothing more. StarPush grants it what it reads.
CREATE LOGIN starpush_replication WITH PASSWORD = '…';
CREATE USER starpush_replication FOR LOGIN starpush_replication;
```

StarPush sets the rest up: it captures the Two-way tables, and keeps one empty table of its own, `starpush.writeback_tag`,
to mark its writes. Switching off the last Two-way Binding removes both.

Things to know on SQL Server:

- **`TRUNCATE TABLE` is refused** on a Two-way table, and so is renaming a column that is written back.
- **Retention.** SQL Server deletes captured changes after 3 days by default, read or not. The Overview shows **Needs
  attention** at half that. `sys.sp_cdc_change_job` raises it; StarPush never does.
- **If capturing stops,** the Overview says so after about 10 minutes, with SQL Server's own error and the fix.
- **Azure SQL Database, Azure SQL Managed Instance, Amazon RDS and Google Cloud SQL** are supported by design but
  untested so far.

**Then, in StarPush:** enter the replication login as the **Replication Credential** on the Target Connection page
(it is proved on save), and switch the Binding's **Sync Direction** to Two-way, choosing the Writeback Key column and
its External ID field, and each field's direction.

A local MySQL 8.4 server with all of this already set up, for trying Two-way out:

```bash
docker compose -f compose.mysql.yaml up -d
# Target Connection: localhost:3307, database starpush_target, login starpush_writer / writer
# Replication Credential: starpush_replication / replication
```

And a local SQL Server 2025:

```bash
docker compose -f compose.sqlserver.yaml up -d --wait
# Target Connection: localhost:1434, database starpush_target, login starpush_writer / Starpush!Writer1
# Replication Credential: starpush_replication / Starpush!Reader1
```

## Running the tests

```bash
dotnet test StarPush.Tests/StarPush.Tests.csproj
```

Windows: `dotnet test StarPush.Tests\StarPush.Tests.csproj`. To run the database tests, set the variables below
first: `$env:STARPUSH_TEST_TARGET_DATABASE = "Host=localhost;Database=…"` in PowerShell, or
`set STARPUSH_TEST_TARGET_DATABASE=Host=localhost;Database=…` in cmd.

Tests against real databases skip unless you point them at one. Use throwaway databases: some of these tests
create and drop tables, and the App Database ones wipe the Org Connection, Incidents and the Writeback Position.

| Variable | What it enables |
| --- | --- |
| `STARPUSH_TEST_TARGET_DATABASE` | Postgres target tests. The Writeback tests also need Postgres 16+ with `wal_level = logical`. |
| `STARPUSH_TEST_SQLSERVER_TARGET_DATABASE` | SQL Server target tests. The Writeback tests also need a sysadmin on SQL Server 2019+ with the Agent running: each makes its own database. |
| `STARPUSH_TEST_SQLSERVER_REPLICATION` | The SQL Server Writeback tests' Replication Credential (`User ID=…;Password=…`). |
| `STARPUSH_TEST_MYSQL_TARGET_DATABASE` | MySQL target tests. The Writeback tests also need MySQL 8.4+ with GTID mode on and `binlog_row_metadata = FULL`. |
| `STARPUSH_TEST_MYSQL_REPLICATION` | The MySQL Writeback tests' Replication Credential (`User ID=…;Password=…`). |
| `STARPUSH_TEST_MYSQL_ADMIN` | Optional: a MySQL login with `RELOAD`, so a test can rotate the binary log. |
| `STARPUSH_TEST_APP_DATABASE` | App Database repository tests: a Postgres with `Database/DatabaseSetup.sql` and every migration applied. |

`docker compose -f compose.mysql.yaml up -d` runs a MySQL server ready for every MySQL test, and
`docker compose -f compose.sqlserver.yaml up -d --wait` a SQL Server for its own; each compose file's header has the
variables to set. The SQL Server Writeback tests take about 5 minutes.

## Observability

Logs go to the console and to `StarPush/logs/log-<date>.txt` as JSON. Set `OTEL_EXPORTER_OTLP_ENDPOINT` to export
logs, traces and metrics over OpenTelemetry, including Writeback's lag (`starpush.writeback.lag` in bytes on
Postgres, `starpush.writeback.lag.age` in seconds on MySQL and SQL Server). `GET /health` reports the Org and Target Connections,
and `GET /api/worker-status` returns what the Overview's worker card shows.

For a local dashboard:

```bash
docker compose -f compose.observability.yaml up -d
OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:4317 dotnet run --project StarPush/StarPush.csproj
open http://localhost:18888
```

Metric names and what they mean are in `docs/observability.md`.

## Coming soon

**Two-way sync for SQLite.** Today, Bindings on SQLite sync Salesforce into the database only. Two-way sync will write
changes made in its tables back to Salesforce just as on the other engines, with the same per-field directions,
Writeback Key, Writeback Defaults and Writeback Failures. Everything after reading the database's changes is already
shared. SQLite has no log another process can read, so its changes will come from triggers writing to a change table.

Until then, its Bindings show the Two-way option but don't let you choose it, and Inbound sync keeps working as it does
now. The same applies to MariaDB, MySQL older than 8.4, and SQL Server Express, Web, or older than 2019.

## Status

Under active development. Two-way sync is implemented for Postgres and MySQL; SQL Server and SQLite are coming
soon. Docker packaging doesn't yet include the frontend. Exactly one StarPush instance per App Database is assumed:
two would overwrite each other's Checkpoints and Writeback Positions.

Formerly SalesforceGRPC. The example App Database name `salesforce_grpc` is kept as-is: an existing database keeps
its name, and renaming a Postgres database is an operational step, not a code change.
