# Backups: the settings, the places, and what a backup holds

`AbpCluster.Backups` backs up the app's PostgreSQL database, and the files it keeps in storage, at the times of day a
site admin sets. Where backups may go, the key that encrypts them and whether they may be downloaded are the operator's,
set in the server's configuration under one section (`Backup` unless the app names another, `BackupsOptions.Section`).

## What a site admin sets

On or off, the times of day (in the site's time zone), how many days backups are kept (1 to 365), and the place among
those the server names. A new site starts on, at 02:00 and 14:00, kept 7 days, to its own storage. Changing the times
doesn't make a backup for a time already past.

## What the operator sets

| Key | Meaning |
| --- | --- |
| `Backup:Destinations:{key}` | A place backups may go besides the site's own storage, in the shape of the storage's section (`Provider`, `FileSystem:Path`, `S3:Bucket`, `Azure:Container`...), with a `Label` a site admin reads. A key is letters, digits and dashes, and not `site`. A place on the file system with no path is `{DataRoot}/backups/{key}`. |
| `Backup:EncryptionKey` | 32 bytes in base64 (`openssl rand -base64 32`). Set, every backup from then on is encrypted (`database.dump.enc`, and the copies of files as `*.enc`). Keep it somewhere other than the backups. |
| `Backup:AllowDownload` | `true` lets a site admin download a backup's file through a link that works once, for them, within five minutes. Off by default. The link is tied to the admin by ABP's `ICurrentUser.Id`, so a host whose sign-in doesn't fill it gets no links (`Backups:NoCaller`). |
| `Backup:PgDump` | The `pg_dump` to run: `pg_dump` on the path by default. Its major version must be the database's or newer. |
| `Backup:PgDumpArguments:{n}` | Arguments before pg_dump's own, for a wrapper (one that runs pg_dump in the database's container). |
| `Backup:TimeZone` | The site's time zone, where the app doesn't give one of its own (`IBackupTimeZone`): an IANA id (`Asia/Riyadh`). UTC by default. |

A problem stops the app at start and names the key: `Backup:Destinations:site: a destination's key is letters, digits and
dashes, and not "site".`

## What a backup holds

In the place, under `backups/{prefix}{yyyyMMddTHHmmssZ}/`:

- `database.dump` (or `database.dump.enc`): `pg_dump --format=custom --no-owner --no-privileges`.
- `files.json`: every file the app keeps (each `IStoredFiles`): its store, name and SHA-256.
- `README.txt`: when, how big, whether encrypted, and how to restore.

To a place other than the site's own storage, the files themselves too, under `backups/files/{store}/{name}`, each copied
once: a file that can be saved again under its name is kept by version, its hash's first 16 characters after its name.
The site's own storage holds its files already, so a backup there lists them only.

## How it runs

Every server runs the schedule. Each minute, a server fails any run whose server stopped beating for three minutes,
queues a slot that's due (once: a slot is unique), and, if no other server holds the backup lock, makes what's queued,
one at a time. A run writes its dump under `{DataRoot}/backup-work` first, encrypted as it comes when there's a key, and
deletes it after. A `pg_dump` still running after `BackupsOptions.DumpTimeout` (6 hours) is stopped and its run fails,
so a dump that hangs (a connection that never comes) can't hold up every backup after it. After each run, backups older than the days kept are deleted from wherever they went; their rows stay,
marked deleted.

A place on the file system must be one folder every server sees. An app that knows its servers' folders says when one
isn't (`IBackupPlaces`), and backups to it fail with its words until it is.

## Restoring

Not from a page. With the app's servers stopped, copy a backup's folder down; decrypt `database.dump.enc` with the key
(`BackupCrypto.DecryptAsync`, or the app's own tool); `pg_restore` into an empty database; put the files from
`backups/files/` back into storage if the site's storage was lost too; point the servers at the database and start them.
