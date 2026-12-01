# 7. Coordination: the servers of a site, a slot done once, work marked for later

- Status: Proposed (1 Dec 2026), for review with the owner of the cluster screens
- Package: `AbpCluster.Coordination`, and `AbpCluster.Coordination.HttpApi`

## Context

An ABP application on more than one server needs a few things every server agrees on. AbpCluster already gives one of
them: cluster locks (`IClusterLocks`, a PostgreSQL advisory lock every server shares). The first product has the rest
in its own code (about 710 lines in `Platform/Coordination`):

- **A slot done once** (`ClaimedSlots`): the nightly recalculation once a day, a plugin's scheduled job once per
  occurrence, a limit's warning once per period. A server claims a name and a slot; the first insert wins, the others
  skip. A claim is kept a while after its slot, then swept.
- **Work marked for later** (`PendingWork`): something to recalculate soon (a project's clocks, a stretch of ranks).
  Marking returns at once; marks reach a table within moments, a burst's repeats once, and any server drains them
  `FOR UPDATE SKIP LOCKED`, so each mark is done once and one marked on a server that stops is still done.
- **The servers that are running** (`ServerRegistry`): each server has a row and holds a database connection named for
  it, so a server that stops, cleanly or not, is gone at once. It leaves a mark in each folder the servers must share
  (file storage, key folders, backup places); a server that starts and can't see a running server's mark in a folder
  they must share stops, saying which.
- **The sweep** of what they share and no longer need, every 10 minutes, on any server.

None of it names the product. Each answers a question every multi-server ABP application meets.

## Decision

1. **`AbpCluster.Coordination`**, beside AbpCluster, on ABP's EF Core and PostgreSQL:
   - `IClusterSlots`: `TryClaimAsync(name, slot, keep?)` and `SweepAsync()`.
   - `IClusterWork`: `Mark(kind, key, full = false)` and `DrainAsync(kind, max)`, with the flush worker.
   - `ClusterServers`: this server's id, `OthersAsync()` (the running servers, their version, start and facts), the
     presence connection, and the shared folders' check at start (`FolderNotSharedException`). Which folders must be
     shared is the host's to say: `IClusterSharedFolders` gives them (the first product: its file storage, the
     previous one while it moves, the key folders, backup places on a file system).
   - The sweep worker.
   - Tables in a schema and with names the host sets (`CoordinationOptions`: `Schema`, default `cluster`, and each
     table's name), made by `ConfigureCoordination(builder)` in the host's context, so a product that has them keeps
     them (`platform.claimed_slots`, `platform.pending_work`, `platform.servers`) and needs no migration. The marks
     folder's name and the connection's name prefix are options too (`.toda-servers`, `toda-server `).
   - With no database (a test host), claims and marks are kept in memory, as today.
2. **`AbpCluster.Coordination.HttpApi`**, read-only, for a site's admins, under a prefix the host sets (default
   `api/cluster`), with its OpenAPI document (`docs/openapi/abpcoordination.json`), for `@abpjs/ui/cluster`'s servers
   and queues screens. Shapes as the screens' review asked (1 Dec):
   - **Every answer** carries `now` (the server's UTC, so a screen shows ages without trusting the browser's clock) and
     `mode`, `database` or `memory` (with no database: one server, nothing shared). Times are sent as timestamps, never
     as ages.
   - **`GET servers`**: each running server's `id`, `host`, `version`, `startedAt`, `facts` (raw keys and values; a
     screen names the ones it knows), `self: true` on the one answering (behind a balancer), and `site`, the site's
     name where the host has two sites (`IClusterSiteName`, a seam: null by default, the host's site from
     AbpCluster.Sites when it uses it, so this package doesn't depend on Sites). Then `folders`, as this server sees
     them: `{ key, label, setting, required, state, problem }`, `state` being `shared`, `not shared` or `not checked` (a
     place that isn't required), `problem` the start check's sentence. No paths unless the host allows them
     (`ShowFolderPaths`): the setting is enough to act on. No uptime field (`startedAt` and `now`).
   - **`GET work`**: per kind, `{ kind, waiting, full, oldestMarkedAt, lastDrainedAt }`; `full` counts the waiting
     marks that ask for all of it. `lastDrainedAt` tells busy from stuck: a drain that took anything upserts its kind's
     row in a small table (`work_drained`: kind, at), one write per drain.
   - **`GET slots?name=&from=&to=&take=&before=`**: claims newest first, `{ name, slot, claimedAt, keepUntil, server }`,
     `server` being the claiming server's host, a new nullable column (null on rows from before). Paged by key
     (`take`, 50 by default, and `before`, the last row's claim), never by skip and total, since the table grows.
     **`GET slots/names`**: the names with their latest slot, for a picker.
   - **Rights**, as Storage's and Backups': `CoordinationHttpOptions.Policy`, `ICoordinationRights` (refusing everyone
     when the host gives neither), and `Coordination:Forbidden` (403). The screens' right is `cluster.site.admin`.
3. **The first product's move**: its `Platform/Coordination` becomes the package plus one adapter
   (`IClusterSharedFolders` over its storage, key and backup settings); its callers (calculations, SLA clocks, ranks,
   AI limit notices, the marketplace updater, plugin jobs, backups) take the package's interfaces; its tables stay.

## Left out, for now

- **The Data Protection key ring.** The first product keeps it in Postgres (`Platform/Keys`, made before migrations,
  importing old key files once), and AbpGuard has its own (`AddGuardKeyRing`, encrypted by a certificate). Two
  packages each owning the key ring would be one too many: compare them first, then decide which one keeps it.
- **Jobs.** Scheduled jobs and their runs are the product's (`Platform/Jobs`) and plugins'. A jobs screen needs their
  API, which this package doesn't have; it can follow as its own decision.
- **Cluster locks** stay in AbpCluster, where they are.

## Steps

1. The package, with tests on PostgreSQL: two servers claim a slot once; two drain disjoint marks; a server's row goes
   when its connection closes; a folder that isn't shared stops the second server; the sweep drops only what's past
   its keeping; the tables under the host's names.
2. The HTTP API and its OpenAPI document, on the shapes above (reviewed 1 Dec by the screens' owner); `work_drained`
   and the claims' `Server` column come with step 1, and a host that has the tables adds them in its own migration.
3. A release on the repository's next version.
4. The first product on it, in a scratch copy: unit tests, and the high-availability and two-site suites on a fresh
   database; no table change.
5. The screens (`@abpjs/ui/cluster`), then the product's swap to them.
