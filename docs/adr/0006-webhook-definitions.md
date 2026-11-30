# 6. The webhooks themselves, and their admin API

Date: 2026-12-01. Status: accepted.

## Context

AbpWebhooks queued and sent deliveries, but the webhooks themselves were the application's: Toda kept them, with their
API, in its own module. A screen for them can't be shared (@abpjs/ui's webhooks area) while the API is an application's,
and a second application with webhooks (Insight, the marketplace) would write the same thing again.

## Decision

- **AbpWebhooks keeps the webhooks**, when the host asks (`AddWebhookDefinitions`): a `Webhook` entity in the host's own
  context (`ConfigureWebhooks`, `IWebhookDefinitionsDbContext`), as the queue is. A table made before keeps its names:
  the scope's column (`scopeColumn`, Toda's `ProjectId`) and the Data Protection purpose its secrets were protected
  under (`WebhookDefinitionOptions.SecretPurpose`), so moving onto the package needs no data migration.
- **A webhook has a scope** (a project, say) or none (the site's). Everything is within a scope: one of another scope
  isn't found.
- **What stays the host's**, behind seams with defaults that make nothing until it's given:
  - the accounts a webhook may act as (`IWebhookActors`: an active service account, and for a scope one that may read it);
  - the events (`IWebhookEvents`, per scope);
  - the audit (`IWebhookAudit`; the types are the ones Toda wrote).
  What a delivery says stays entirely the host's: it builds the payload as the account may read it, and queues it.
- **AbpWebhooks.HttpApi** serves the site's webhooks and a scope's under prefixes the host sets, as the other HttpApi
  packages do. The host says who manages them (`IWebhookRights`). `IWebhookStepUp` is asked when a webhook is made,
  its secret replaced, or its address, events or account changed: data goes elsewhere from then on. Renaming one or
  switching it off asks nothing.
- **Refusals carry codes:** `Webhooks:Invalid` (400) and `Webhooks:Forbidden` (403).

## Consequences

- Toda's move is mechanical: map the table where it is, give the four seams over what it has, delete its own service
  and controllers. Its web screen moves to @abpjs/ui's webhooks area in the same change, since the API's names change
  (`scopeId` for `projectId`, a delivery's `subject` for `recordKey`).
- AbpWebhooks depends on AbpLanguages (names by language) and on Data Protection.
