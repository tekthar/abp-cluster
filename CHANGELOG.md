# Changelog

All notable changes to AbpCluster are written here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the package follows
[Semantic Versioning](https://semver.org/spec/v2.0.0.html): before 1.0, a minor version may change the API.

## [Unreleased]

## [0.8.1] - 2026-12-01

A fix in AbpCluster.Backups; the other packages are as they were in 0.8.0.

### Fixed

- **AbpCluster.Backups: a download link is refused to a caller the host doesn't name** (`Backups:NoCaller`). A link is
  for the admin who asked; where the host's `ICurrentUser` has no id, every caller was the same "nobody" and could use
  another's link. A host whose sign-in puts the account in another claim maps it (`AbpClaimTypes.UserId`).

## [0.8.0] - 2026-12-01

Three new packages, `AbpCluster.Backups`, `AbpCluster.Backups.HttpApi` and `AbpWebhooks.HttpApi`, and more in
`AbpWebhooks` and `AbpLanguages`. The other packages are as they were in 0.7.0.

### Added

- **The webhooks themselves, and their admin API** (AbpWebhooks, the new AbpWebhooks.HttpApi; ADR 0006,
  README "The webhooks themselves"): `AddWebhookDefinitions()` keeps the webhooks in the application's own context
  (`ConfigureWebhooks`, `IWebhookDefinitionsDbContext`) with `WebhookManager`, and the sender reads where to send
  from them. The host gives `IWebhookActors`, `IWebhookEvents` and `IWebhookAudit`. The HTTP API serves the site's
  webhooks and a scope's under prefixes the host sets, with `IWebhookRights`, and `IWebhookStepUp` for a change of
  where data goes. API document: `docs/openapi/abpwebhooks.json`. AbpWebhooks now depends on AbpLanguages (names
  by language) and Data Protection.

- **`AbpCluster.Backups` and `AbpCluster.Backups.HttpApi`**: scheduled backups of the app's PostgreSQL database and its
  stored files, at the times of day a site admin sets in the site's time zone, kept the days they choose, to the site's
  own storage or a place the server's configuration names (`Backup:Destinations`). `pg_dump` in the custom format, one
  server at a time (a cluster lock), each slot claimed once, a dump that hangs stopped
  after `DumpTimeout`; encrypted with `Backup:EncryptionKey` (AES-256-GCM in
  authenticated chunks, `BackupCryptoFormat` for the files' start); a download link that works once where
  `Backup:AllowDownload` is on. Tables made by SQL in the schema the app names. The HTTP API under the host's prefix, its
  OpenAPI document in `docs/openapi/abpbackups.json`. See `docs/backups.md` and `docs/adr/0005-backups.md`.

- **`LanguageChain.PickWritten(written, names)`**: a name written once with renditions in other languages, such as a
  person's. It gives the chain's first language that has a rendition, with the source language being the written name, and
  never another language's rendition in its place. Also new: **`LanguageChain.Source`** and `ToString()`
  (`ar > en`).
- **`LanguageChain.Current`**: the request's chain, which the host sets for each request (the source language alone outside
  one), and **`app.UseLanguageChain(pathPrefix?)`** in AbpLanguages.HttpApi, which sets it from `Accept-Language`
  matched to the site's enabled languages. **`LanguagesHttpOptions.PreferenceCookie`** names a cookie with the language
  a person chose on the site's web (`NEXT_LOCALE`). It comes before the header for a browser's request, meaning one
  without an Authorization header.

## [0.7.0] - 2026-11-21

Two new packages, `AbpLanguages` and `AbpLanguages.HttpApi`: a site's languages and translations. The other packages
are as they were in 0.6.0.

### Added

- **`AbpLanguages` and `AbpLanguages.HttpApi`**, a site's languages and translations, moved here from a repository of
  their own before their first release (nothing was published from it). They keep their names and modules, don't
  depend on AbpCluster, and are released with this repository's version, so their first version on nuget.org is this
  one. AbpCluster, AbpCluster.Sites, AbpCluster.Storage, AbpCluster.Storage.HttpApi, AbpGateway and AbpWebhooks don't
  change.
  - `AbpLanguages`:
    - languages as data;
    - chains (`LanguageChain`, `LanguagesSnapshot.ChainForHeader`);
    - catalogs from `ITextCatalogSource` (and `EmbeddedTextCatalogSource`), with generations;
    - admins' texts with source hashes and an ICU argument check;
    - bundles cached on every server by one row's version (`LanguagesCache`);
    - the admins' operations (`LanguagesService`), `ILanguagesEvents`, `LanguagesSeeder`;
    - the tables through `ILanguagesDbContext` and `ConfigureLanguages(schema, tables)`.
  - `AbpLanguages.HttpApi`: the API under the host's prefix. Anyone reads the enabled languages and a language's texts
    (versioned and cached for good, else by ETag); admins, by the host's policy or `ILanguagesRights`, change languages
    and texts, and export and import catalogs.
  - Their tests read the server from `ABP_CLUSTER_TEST_POSTGRES`, as the others here do.

## [0.6.0] - 2026-11-21

A new package, `AbpCluster.Storage.HttpApi`: the storage's admin API over HTTP, so an app's admin page needs no
controller of its own. AbpCluster, AbpCluster.Sites, AbpGateway and AbpWebhooks don't change.

### Added

- **`AbpCluster.Storage.HttpApi`** (`AbpClusterStorageHttpApiModule`), under the route prefix the host sets
  (`StorageHttpOptions.RoutePrefix`, `api/storage` by default):
  - `GET {prefix}`: where the storage is (`StorageDto`: the provider and its place, never a key), its stores, and the
    storage being left.
  - `POST {prefix}/test`: each store written, read back and deleted (`StorageTestDto`).
  - `GET {prefix}/copy`: the copy as every server sees it (`StorageCopyDto`).
  - `POST {prefix}/copy`: starts it; 409 when no storage is being left. It's the one action marked
    `[StorageSensitive]`, for the host's step-up through `StorageHttpOptions.Sensitive`.

  Storage stays set in configuration: nothing here changes it. Who may call it is the host's
  `StorageHttpOptions.Policy` (its site-admin policy) or its own `IStorageRights`. With neither, everyone is refused,
  so a host that forgets hands the storage to no one. No transaction is held open around a request. The actions can go
  in an OpenAPI document of their own (`OpenApiGroupName`).
- **`StorageErrorCodes`** in AbpCluster.Storage: `Forbidden`, and `NoPrevious`, which `StorageCopier.StartAsync`'s
  refusal now carries. The API maps them to 403 and 409.

## [0.5.0] - 2026-11-14

A new package, `AbpWebhooks`, for signed outgoing webhooks. AbpCluster, AbpCluster.Sites, AbpCluster.Storage and
AbpGateway don't change.

### Added

- `AbpWebhooks`, signed outgoing webhooks, a package of its own that doesn't need AbpCluster: the delivery queue in the
  application's context (`IWebhooksDbContext`, `WebhookDeliveriesModel.ConfigureWebhookDeliveries`, with the column
  names a table made before had), `WebhookQueue` (queue once per event and webhook, redeliver), the worker on each
  server (claims with a lease, POSTs and signs under each of `WebhookSendingOptions.HeaderPrefixes`, retries after 1,
  5 and 15 minutes, 1 and 4 hours, prunes after 30 days), `WebhookWakeup` and `IWebhookWakeOthers`, `IWebhookEndpoints`
  the application implements, `WebhookIds.Delivery`, and `WebhookSignature.Sign`/`Verify` for receivers.

## [0.4.1] - 2026-11-13

### Fixed

- `AbpCluster.Storage`'s store test (`StorageAdmin.TestAsync`) writes its file at the store's top
  (`.storage-test-{id}`) instead of in a folder of its own, so it no longer leaves an empty `.storage-test` folder in
  each file-system store on every start. Remove one left by 0.4.0 if you like; nothing reads it. AbpCluster,
  AbpCluster.Sites and AbpGateway don't change.

## [0.4.0] - 2026-11-13

### Added

- **AbpCluster.Storage**, a new package: where an app keeps its files, set by configuration (`Storage`): the file
  system, S3 (AWS, or MinIO and other servers, keyless through AWS's own chain) or Azure Blob (a connection string, or
  the account's address to sign in as the server). `AbpClusterStorageModule` with `ClusterStorageOptions` (the app's
  stores, the section, the file system's default folder, the copy's schema); moving to another storage while the site
  runs (`Storage:Previous`: reads fall back, deletes in both, `StorageCopier` checks hashes, one run per site, its
  state in PostgreSQL); `IStoredFiles` and `StoredFilesCheck`; `StorageAdmin` (describe, test each store, the copy);
  `IStorageEvents`; `FileKinds` (known by bytes) and `ServeSafely`. Unlike the code it came from, S3 on AWS with no
  keys (an IAM role) works: ABP's configuration is never handed a null key. AbpCluster, AbpCluster.Sites and AbpGateway don't
  change.

## [0.3.0] - 2026-11-13

### Added

- **AbpGateway**, a new package: one origin for a site's servers and its web app, on YARP. `GatewayApp.Build(args,
  options)` with `GatewayOptions`: the server's paths (`CommonServerPaths` plus your own), public paths rewritten to the
  server's, a readiness path, and how long server-sent events may stay quiet. Several servers, named or resolved from DNS,
  checked for readiness and left out after failed requests; MCP sessions kept on the server that started them; browser
  protections (HSTS, nosniff, referrer policy, content security policy); `X-Forwarded-For` believed only from trusted
  proxies; `/_gateway/health`. It comes from Toda's gateway, for Toda and Insight to share. AbpCluster and
  AbpCluster.Sites don't change.

## [0.2.1] - 2026-11-12

### Fixed

- `AbpCluster.Sites`' messages name settings as the host configures them (`SitesOptions.Section`, set by
  `SitesOptions.From`): a host reading its options from `Site` is told to set `Site:BreakGlassKeyHash`, not
  `Sites:BreakGlassKeyHash`, which it would have set to no effect when its standby needed promoting.

## [0.2.0] - 2026-11-12

Two sites, from the first product that ran them, proven by moving it onto the package.

### Added

- `AbpCluster.Sites`, a second package: two sites, one active and one standby that runs and takes over when its
  database is promoted (ADR 0002, `docs/sites.md`). `SiteStart` decides what a server runs; `SiteHost` serves a standby,
  a replaced site or a site handing over safely on a replica; `SiteGuard` claims, fences and stands down;
  `SiteState` and `MapClusterSites` answer readiness and the signed state; `SitesAdmin` lists and changes the sites and
  starts a planned switchover; `SiteLagWatch` tells `ISiteAlerts` of a lagging standby; `SiteRunner` is the start-up
  loop. A host's own parts are seams: `OnTakeover`, `ChangesSince`, `ISiteAfterTakeover`, `ISiteSigningKey`, the
  shared settings' fingerprint, paths, error codes, schema and lock prefix.

## [0.1.0] - 2026-11-11

The first release: the cluster lock three products kept their own copies of, as one package.

### Added

- `IClusterLocks` (`TryTakeAsync`, `TakeAsync`) and its default, `ClusterLocks`: PostgreSQL advisory locks, each on a
  connection of its own, with `ClusterLocks.TakeAsync(connectionString, key, ct)` and `TryTakeAsync` for work before
  the container is built.
- `AbpClusterOptions`: the database (`ConnectionString`, else the one `ConnectionStringName` names, "Default") and a
  `KeyPrefix` before every name.
- `ClusterAbpDistributedLock`: ABP's `IAbpDistributedLock` on the cluster's locks, put in place by `AbpClusterModule`.

### Changed, from the copies it replaces

- A wait cancelled just as the lock came no longer leaves it held by a connection back in the pool: when taking fails,
  every lock of that session is undone first.
- Letting go of a lock whose connection broke while the work ran no longer throws: the database let it go already.
- While a lock is held its session is named `lock <name>` in `pg_stat_activity`, and goes back to its own name after.
