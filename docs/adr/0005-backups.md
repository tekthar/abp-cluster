# 0005. Backups: on a schedule, to places only the server names

- **Status:** Accepted
- **Date:** 2026-12-01

## Context

An ABP app on PostgreSQL that runs for real needs backups the site's own admins can see and set, without a call to
whoever runs the servers each time. What it needs doesn't depend on what the app keeps:

- **On a schedule, in the site's time.** "02:00 and 14:00" in the site's time zone, through a clock that moves forward
  or back; a slot missed while no server ran is still made when one starts, within hours, and never twice.
- **One server makes it.** Every server runs the schedule, so each slot must be claimed once, and only one server at a
  time may be dumping the database. A server that dies mid-run must not leave the run looking alive.
- **The places are the operator's.** A backup holds the whole database, and with it the app's key ring (ASP.NET Core's
  Data Protection keys, kept in the database). So a page may choose among places, but only the server's configuration
  may name one: a page that could add an S3 bucket could send the keys anywhere. The same goes for handing a backup out:
  off unless the operator allows it, and then once, for the admin who asked, within minutes.
- **The files too.** The database names files kept in storage; a backup to another place copies them there (once each,
  by version when a file can be saved again under its name), and lists them either way.
- **Encrypted at rest, by a key the server holds.** The dump is encrypted as `pg_dump` writes it, so the database is
  never on the server's disk in the clear, and every chunk is authenticated so a file can't be cut short or reordered.

One product built all this; a second (a self-hosted analytics app) and the marketplace will run on PostgreSQL too. What
the database holds, and how a site restores it, stay each app's.

## Decision

**Two packages, `AbpCluster.Backups` and `AbpCluster.Backups.HttpApi`**, on AbpCluster's lock and AbpCluster.Storage:

- **`BackupsOptions`** (in `PreConfigureServices`): the configuration section the operator's settings are in (`Backup`),
  the tables' schema, the lock's name, the folders' prefix, the README's words, the encryption's format, and where a
  site admin sets backups, as messages name it.
- **Tables in plain SQL**, `backup_settings` (one row), `backup_runs` and `backup_downloads`, made at first use in the
  schema the app names. An app whose migrations made them already, in the same shape, names that schema and keeps its
  rows. No DbContext: the worker runs outside requests, and the tables are the package's own.
- **`BackupWorker`** on every server: each minute (or at once when asked) it fails runs whose server stopped beating
  for three minutes, claims a due slot by inserting its run (unique by slot), then, holding the cluster lock, makes what's
  queued. **`BackupRunner`** dumps with `pg_dump` (the command and a wrapper's arguments from configuration; the
  password in its environment, never its arguments), saves the dump, `files.json` and `README.txt` under
  `backups/{prefix}{time}/` in the place, copies stored files (`IStoredFiles`) to a place that isn't the site's own
  storage, and deletes backups older than the days kept from wherever they went.
- **`BackupDestinations`**: the site's own storage (the container `backups`), and each `Backup:Destinations:{key}` in
  the storage's shape. **`BackupCrypto`**: AES-256-GCM in mebibyte chunks, each authenticated with its number and whether
  it's the last, under a start of eight characters the app may name (`BackupCryptoFormat`, with older starts it still
  reads).
- **Seams for what's the app's**: its time zone (`IBackupTimeZone`), a place's problem that its settings don't show
  (`IBackupPlaces`: a folder not shared by every server), waking the other servers (`IBackupNudge`), and its security
  log (`IBackupEvents`).
- **The HTTP API** under the host's prefix (`api/backups`), behind its policy or its `IBackupRights`, refusing everyone
  when it names neither. Saving the schedule and asking for a download link are marked (`BackupSensitiveAttribute`)
  for the host to add what they need, such as asking for the password again. Its OpenAPI document is kept in
  `docs/openapi/abpbackups.json`, for screens to generate their types from.

## Consequences

- A place is added by whoever runs the server, and a backup leaves it through the server only where the operator said so.
- Restoring is not here: it's done with the servers stopped, from a copy of the folder, by the app's own command or
  `pg_restore`. A page that could restore would be a page that could replace the database.
- The first product moves onto the packages with its tables, folders, lock and encrypted files as they were:
  it names its schema, its prefix and its format, and its old files still decrypt.
- A host that serves no HTTP API can still use `BackupService` from its own pages, and `BackupWorker.RoundAsync` from a
  job of its own with `RunWorker` off.
