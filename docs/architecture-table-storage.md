# Speaking pipeline — Table Storage schema

This is the persistence contract for the business tables. Keep it aligned
with `SpeakerPipeline.Core` records and `SpeakerPipeline.Storage/Mapping.cs`.
The existing estate is the only production environment; historical `dev`
resource names remain in place.

## Discovery, classification and planning extensions

Opportunity JSON is authoritative when opportunity storage is enabled.
Legacy Events projects the same optional facts. Older rows omit these fields
and retain their six-value `EventType` and existing CFP semantics.

| Event property | Events column | Meaning |
| --- | --- | --- |
| `Kind` | `OpportunityKind` (string) | Conference, IndustryConference, ExecutiveStage, PodcastOrShow, CommunityCall or Workshop |
| `Route` | `EngagementRoute` (string) | OpenCall, StandingApplication, OrganizerInquiry, Invitation or SponsorOnly |
| `ReviewBy` | `ReviewBy` (ISO local date) | Owner review date for a non-CFP route |
| `ReviewCadenceDays` | `ReviewCadenceDays` (integer) | Review interval from 1 through 730 days |
| `Audience` | `Audience` (string) | Recorded audience or rubric inference, absent when unknown |
| `DiscoverySource` | `DiscoverySource` (string) | First discovery channel, independent of the enrollment platform |
| `DiscoveryListingUrl` | `DiscoveryListingUrl` (string) | Originating listing when known |
| `DiscoveryFirstSeenUtc` | `DiscoveryFirstSeenUtc` (timestamp) | First observation, preserved on later refreshes |

Non-CFP routes require both review fields and no CFP deadline. An open call
uses neither review field. See [ADR 0003](adr/0003-separate-kind-and-engagement-route.md).
Reviewed inventory facts may supply a classification and missing provenance.
The organizer facts fingerprint covers the classification when present.
The owner status, notes, placement and existing source remain intact.

The Operations kind `editionreviews` uses the canonical URL hash as its ID.
Its payload contains the page hash, name, dates, matched slugs, proposed facts,
source, first and last sighting, count and any owner resolution. Discovery can
record observations. The owner endpoint conditionally claims the review with
the actor and command hash, records an edition via the existing planning lead
receipt where applicable, and stores the resolution and time. A reviewed
creation cannot silently bind to a competing reservation. A dismissal applies
to that edition. A verified later edition may enter review at the same URL.

The Talks partition includes private mapping claims and command receipts.
The optional Submissions lineage column and talk mapping keys are specified in
[planning identity](planning-identity.md). Generic submission reads omit
owner provenance. The private Operations kinds `planning-readiness` and
`planning-readiness-history` store version, format and duration assessments,
delivery references and lessons. Changed assets, unresolved source issues or
corrected delivery facts require another review. A catalog sync cannot
implicitly attest that a talk is ready.

The [six-month view](discovery-operations.md) joins completed catalog delivery
IDs to editions in the current generation at read time. It does not rewrite
catalog history, submissions or owner placement.

### Private proposal packages

The owner planning API stores each package under the Operations kind
`planning-proposals-<edition slug hash>` with the package ID as row key.
The head contains an ordered index of actions and the latest command.
The same conditional write maintains `CurrentRevision` and `Approved`.
Page by package ID with a partition and row-key range query that projects
summary columns only. Read at most ten results plus one lookahead. Only
legacy heads on the returned page need a point read of the private payload.
Superseded commands are immutable rows in `planning-proposal-history`.
Each command records the actor, time, revision, event name and a fingerprint
for replay. Only commands reachable from the conditionally saved head form
part of the history. Neither kind is available on the machine operations API.

Each revision carries its own candidates, copy, optional reviewer context and
private fields. Feedback decisions and approval belong to one revision.
An approved package reference on a confirmed submission must identify the
same edition and exact approved copy. Public export returns only the selected
copy and identifying metadata. The optional reviewer scope adds the explicit
shareable context. See [ADR 0004](adr/0004-version-proposals.md) and
[proposal workflows](planning-proposals.md).

## Ownership and provisioning

Only `SpeakerPipeline.Api` accesses pipeline tables. Agents, Telegram, MCP, and
operator tools use the API; they must not hold direct pipeline Table Storage
permissions. The API uses managed identity in Azure. Local Development uses
isolated loopback Azurite.

Reconcile the existing resources through [infra/README.md](../infra/README.md)
and its Bicep entrypoints, including `infra/data-tables.bicep`. Do not provision
a replacement account or assign Table Data Contributor to agent identities.
Follow the [production runbook](production-rollout.md) and
[deployment plan](../.azure/deployment-plan.md) for release and maintenance.

| Logical table | PartitionKey | RowKey | API record key |
|---|---|---|---|
| `Events` | `events` | Event slug | `Slug` |
| `Submissions` | Parent event slug | Submission ID | `EventSlug`, `SubmissionId` |
| `Talks` | `talks` | Canonical talk slug | `Slug` |
| `Topics` | `topic` | Topic ID | `TopicId` |
| `Blackouts` | `blackout` | Blackout ID | `BlackoutId` |
| `NotificationLog` | UTC month `yyyy-MM` | Notification ID | `Period`, `NotificationId` |
| `Opportunities` | Existing event slug | `current`; immutable history/command keys | `Event.Slug` |
| `Catalog` | Immutable generation, control, jobs, or extraction cache | Repository-defined catalog key | Catalog generation/talk/source IDs |
| `Operations` | Runs, deliveries, messages, callbacks, incidents | Operation ID | Operational record key |

The three new tables are additive and feature-gated. `Storage:OpportunitiesEnabled`
defaults to false; legacy `Events` remains authoritative until a verified frozen
migration and explicit cutover. After cutover, `Events` is an unchanged recovery
baseline and `/v1/events` projects `Opportunities`; there is no dual-write.

Physical table names are configured by the API and included in maintenance
snapshots. `PartitionKey` and `RowKey` are required strings on every entity.
Azure supplies `Timestamp` and `ETag`; ordinary Core records do not expose them.
Each domain record has an integer `SchemaVersion`, currently defaulting to `1`.
Optional properties may be absent in existing rows. Opportunity API envelopes expose
the aggregate ETag and scoring-input revision; these are not legacy Events columns.

## Authoritative opportunities

An opportunity current row stores `OpportunityJson`, `Status`, `CfpDeadline`, and
`ScoringInputRevision`. The JSON contains the complete event facts, separate
`SystemVerdict` and `UserStatus`, latest full scoring decision, placement provenance,
suppression, snooze expiry, user notes, and explicit repeat-talk override. Unknown
columns copied from the original event remain intact during conditional updates.
Payloads larger than a Table string property are stored in numbered chunks; readers
also accept the original single-property encoding. Notes, decision history and command
results are never truncated to fit a property.

An optional `DailyNotice` in the current opportunity JSON stores the decision ID
and prior category for a new or changed actionable daily score. The verdict,
history, receipt and notice commit together. A later daily snapshot can recover
the alert even when scoring hits its cache. The existing delivery key is stable
per edition and decision, with completion tracked separately for each outbox
part. A superseding verdict replaces or clears the notice. Weekly scoring and
older commands omit the default `DailyPass` flag from their request fingerprint.

`UserStatus` is nullable: new records follow the system verdict until explicitly
moved. Human or migration-pinned placements survive later model verdicts. Automatic
Pass/Skip map to NotPursuing without suppression; explicit Drop sets Dropped and
`DoNotResurface=true`. Snooze is an overlay lasting seven days from the accepted
action, with replay returning the original accepted result without extending expiry.

The aggregate JSON also stores optional owner planning fields. `OwnerPriority`
is a positive integer with 1 highest. Missing priority means unranked.
`ProposedTalkAngle` and `OwnerNextAction` are owner-authored text. A
`SetOwnerPlan` action can update these fields together. Omitting a field
preserves it. Use `ClearOwnerPriority` or an empty text value to clear it.
Scoring and discovery preserve the owner plan. `AppendNote` adds a line to
`UserNotes` under the same version and replay rules as other owner commands.

`DeclineEdition` records the owner's reason in `DeclineReason` and moves the
current edition to NotPursuing. `DeferEdition` records the target in
`RevisitYear` and pins the current edition to NotPursuing. Both leave future
editions eligible for discovery. The follow-up stays visible while the target
edition or its CFP is unannounced. When exactly one matching edition has
confirmed open organizer evidence, the follow-up links to it. Multiple matches
need review. Cancelling a follow-up removes the target year. Changing placement
replaces the previous edition decision. Immutable action history retains each
decision, timestamp and actor.

Legacy Monitor/Outreach/SubmitNow/Submitted/Accepted/Delivered retain placement;
Pass maps to NotPursuing, Skip to Dropped, Quarantine to Review. Existing suppression
is copied independently. Imported history has Migration provenance, unknown scores,
and no invented human action timestamp. New/Drafting/Rejected/Dropped project through
legacy `/v1/events` as Monitor/SubmitNow/Pass/Skip respectively.

Every command conditionally replaces `current` and inserts immutable history and
idempotency rows in one same-partition Table transaction. User writes require an exact
`If-Match` (428 absent, 412 stale) and an idempotency key (428 absent). If an
`Idempotency-Key` header accompanies the body key, both must match. Scoring writes carry observed ETag and input revision;
changed facts reject the score with 409, while unrelated user movement can be retried
without overwriting that movement. Full decisions preserve rubric, catalog, match,
score-scale and feedback identifiers. Preparation effort is higher for more work.
The API ETag is an opaque quoted version stored in the aggregate JSON and command
result atomically. Conditional Table writes use the freshly loaded physical Azure ETag;
the API version is never passed to Table Storage. Existing rows without a stored API
version expose their physical ETag until their next mutation. New writes allocate a
new API version, and duplicate commands return the original snapshot and version even
after later mutations. Older command receipts retain their original blank version;
clients refresh current state before subsequent actions. Dashboard refreshes explicitly
after a command; command replay never writes an old snapshot back to the aggregate.

Planning URL intake uses the reserved `__planning_leads` partition for immutable
`lead-<hash>` command bindings. Each binding fingerprints the owner's request
and pins the prepared edition and expected version. The same command checks its
binding before contacting discovery again. In the edition partition, the facts,
owner note, history and `planning-lead-result-<hash>` receipt commit together.
Retries return the recorded result even after a later edit or a change to the
conference website.

Chat and discovery reserve new editions in the same partition using
`identity-<hash>` rows for the slug, edition year and name, and canonical dated
URLs. Concurrent organizer and CFP links can identify a single edition even
when their published names differ. An ordinary URL-based creation stores a
`facts-<hash>` recovery record and an `EditionCreation` marker on the current
row. Only an explicit owner action creates owner history.

Idempotent score replay precedes current-input validation. New actionable scores cannot
bypass known hard calendar conflicts; SubmitNow also requires an HTTP(S) CFP URL plus
observed Open status or a future deadline, and
rejects closed, expired, not-yet-open or revalidation-required CFPs, even with catalog disabled.
Catalog matches are validated against their named immutable published generation,
including eligibility, canonical title and current version within that generation.
Advancing the catalog pointer alone does not reject a valid in-flight decision.
Completed repeat talks at the same event series require the explicit aggregate override.

Verdict history retains event facts as observed when the score committed. Feedback history
contains that scored event/decision snapshot, event identity, agreement,
reason code and optional text. Corrections and retirements append entries referencing
the prior feedback and retain its original attribution even after later scoring;
calibration queries omit superseded entries. Compatibility actions require genuine
explicit reasons for Drop/demotion and never manufacture Other feedback. Repeat-talk overrides
use a distinct action and do not become calibration examples.
Moving backwards through New, Monitor, Outreach, SubmitNow, Drafting, Submitted,
Accepted, and Delivered requires an explicit reason. Reopening a rejected opportunity
does not count as a workflow demotion.

Recorded submission reconciliation reads actual `Submissions` through the API and
updates `RecordedSubmissionStatus` conditionally. It never fabricates a submission
from a board/button move. Submission evidence may guide an unpinned card but preserves
explicit user or migration placement. Recorded acceptance still participates in
calendar/preparation context; in-flight/accepted submissions are excluded from CFP
action candidates and deadline alerts even when a card remains pinned elsewhere.

## Additive table migration and snapshots

Provision new tables before setting `Storage:OpportunitiesProvisioned`,
`Storage:CatalogProvisioned`, or `Storage:OperationsProvisioned`. These gates include
the physical tables in maintenance snapshots even before their runtime features are
enabled. Enabled opportunities/catalog also include their table in inventory.
Authenticated `/health/ready` probes every provisioned table and checks the migration
readiness marker when opportunity authority is enabled.

Snapshots retain the original six-table version 1 contract and checksums. Version 2
records the complete configured table inventory, including new tables. Restore accepts
either version, requires destination support for every included table, and never
overwrites extra or conflicting destination rows. Old cleanup cannot change the frozen
Events baseline or opportunity aggregates after authority cutover.

The API-only `migrate-opportunities` CLI command previews by default. It consumes a
checksummed, target-bound frozen snapshot; apply additionally requires the current
writer freeze and maintenance authorization. Every source row's exact ETag and content
are checked before copying. Each current row and imported-history entry are copied
atomically with snapshot/source checksums; interrupted copies resume from the same
snapshot without overwriting changed rows. A private snapshot archive and per-record
history retain recovery evidence. The `__migration/ready` marker is written only after
the copy finishes; enabled authority refuses requests without it. Resume verifies all
copied properties and the complete migration history row. Unknown source properties
that collide with new owned metadata fail preflight for explicit review.

After new writes begin, rollback requires a migration-compatible application package
or an explicitly reviewed reverse migration; switching back to an old Events writer
would fork the data. See the production runbook and the actionable-pipeline rollout
instructions before enabling authority.

### Planning inventory import

The maintenance-only inventory endpoint reconciles reviewed workbook decisions into the
authoritative Opportunities table. Apply requires frozen writers, a frozen target-bound
snapshot, the workbook fingerprint and the exact reviewed plan. Cloud data files remain private.
Each affected edition commits its conditional current-row change and a `history-inventory-{planHash}`
receipt in one table transaction. The receipt records source fingerprint, historical evidence
and resulting logical version. Later previews recognize the same source content after a workbook
save or row move and preserve subsequent owner activity.

Scoped restore uses the archived snapshot, verifies the accepted version and records a
`history-inventory-{planHash}-restore` receipt. Updated editions regain their prior logical
fields with a fresh version. A created edition can be removed only while it still has the
imported version and has acquired no submissions. The audit history remains available.
See the [workbook reconciliation procedure](../tools/SpeakerPipeline.Migrate/README.md#planning-workbook-reconciliation).

## Events

One row represents a speaking opportunity. Slugs are URL-safe keys such as the
fictional `northwoods-tech-summit-2027`. The normal partition is `events`.

| Property | Stored type | Required | Meaning / values |
|---|---|---|---|
| `Name` | string | Yes | Display name |
| `EventType` | string | Yes | `Conference`, `CodeCamp`, `UserGroup`, `CommunityChapter`, `Workshop`, `Virtual` |
| `Category` | string | Yes | `Delivered`, `Accepted`, `SubmitNow`, `Submitted`, `Outreach`, `Monitor`, `Quarantine`, `Pass`, `Skip` |
| `Priority` | string | Yes | `Committed`, `High`, `MediumHigh`, `Medium`, `Low`, `NA` |
| `FocusFit` | string | No | Comma-separated `AgentOps`, `HybridAgents`, `M365Governance`, `PracticalEnterpriseAI` |
| `StatusDetail` | string | No | Status explanation |
| `EventDateStart` | DateTime | No | UTC start |
| `EventDateEnd` | DateTime | No | UTC end |
| `CfpDeadline` | DateTime | No | UTC submission deadline |
| `CfpUrl` | string | No | Submission page |
| `CfpStatus` | string | No | `Open`, `Closed`, `NotYetOpen`, `Unknown`, `RevalidateLive` |
| `CfpEvidence` | object in opportunity JSON | No | Source URL, organizer-source flag, observed status and verification time, published cutoff text, deadline and precision (`Unknown`, `DateOnly`, `ZonedTime`, `Rolling`). An optional `SeriesSchedule` records the next published meeting date and whether the organizer calls it tentative. A standing call can have no event dates. |
| `EditionNameAliases`, `EditionSourceUrls` | lists in opportunity JSON | No | Names and source URLs associated with this edition |
| `EventUrl` | string | No | Canonical event page |
| `Location` | string | No | Place or virtual location |
| `Format` | string | No | `InPerson`, `Virtual`, `Hybrid` |
| `TravelBurden` | string | No | `None`, `Low`, `Medium`, `High` |
| `NextAction` | string | No | Suggested next step |
| `Notes` | string | No | Operator/source notes |
| `SourceSeenOn` | string | No | `Sessionize`, `PaperCall`, `CfpNinja`, `Meetup`, `GlobalAI`, `ConfsTech`, `Direct`, `Manual` |
| `DiscoveryDirectory` | string | No | First directory for new publishers, currently `CallingAllPapers` or `CommunityDays`. Additive to preserve compatibility with earlier clients. |
| `LastVerifiedUtc` | DateTime | No | Last recorded live-source verification |
| `DoNotResurface` | bool | No | Explicit suppression; absent reads as false |
| `FamilyConflictFlag` | bool | No | Hard blackout overlap, recomputed by tracker; absent reads as false |
| `PrepConflictFlag` | bool | No | Preparation congestion, recomputed by tracker; absent reads as false |
| `DiscoveredByAgent` | string | No | Discovery provenance |
| `DecidedByAgent` | string | No | Scoring/decision provenance |
| `SchemaVersion` | int | No | Defaults to `1` |

`Quarantine` is retained for review and excluded from scoring until promoted.
`Delivered` and `Skip` are terminal/manual categories respected by tracker
reconciliation. Source enumeration values identify provenance; they do not
imply that a separate scanner for every source is deployed.

Fictional examples: [sample-events.json](../samples/sample-events.json).

## Submissions

The partition is the parent event slug, referencing `Events.RowKey`. A submission
ID convention is `{talk-slug}-{yyyy-MM-dd}`. New imports must resolve both the
event and talk references; Azure Table Storage does not enforce foreign keys.

| Property | Stored type | Required | Meaning / values |
|---|---|---|---|
| `EventName` | string | Yes | Denormalized event name |
| `TalkSlug` | string | Yes | Reference to `Talks.RowKey` |
| `TalkTitleUsed` | string | Yes | Actual submitted title |
| `AbstractUsed` | string | Yes | Actual submitted abstract |
| `SubmittedOnUtc` | DateTime | Yes | UTC submission timestamp |
| `Status` | string | Yes | `Submitted`, `InReview`, `Accepted`, `Rejected`, `Withdrawn` |
| `DecisionReceivedUtc` | DateTime | No | UTC decision timestamp |
| `ContactPerson` | string | No | Organizer contact; private production data |
| `ContactEmail` | string | No | Organizer address; private production data |
| `FollowUpNeededBy` | DateTime | No | Recorded follow-up date; no OpenClaw follow-up runtime is deployed |
| `Notes` | string | No | Submission notes |
| `SchemaVersion` | int | No | Defaults to `1` |

Submissions represent recorded submissions, not Telegram `/approve` intent.
Tracker derives event categories from submission statuses. There is no
`Delivered` submission status and no automatic talk-delivery increment today.

Submission reads expose the physical entity ETag. The planning command needs
the observed opportunity version, an idempotency key and the actual talk. A new
record needs the title, abstract and original submission date. An outcome
update uses the existing submission ID and its exact ETag. The title, abstract,
talk identity and original submission time remain part of the factual record.

The command reserves one operation per edition in its opportunity partition.
A conditional submission write stores an `AppliedPlanningSubmission` marker on
the actual submission row. A second transaction reconciles all talks' outcomes
on the latest opportunity, writes the owner's immutable audit entry and result,
and releases the reservation. Retrying the same command returns its accepted
result. An interrupted operation can also be finished by the next submission
command for that edition. Each step preserves unrelated owner decisions and
legacy submission properties.

Fictional examples: [sample-submissions.json](../samples/sample-submissions.json).
Use placeholders instead of real contact details in documentation.

## Talks

The normal partition is `talks`; the row key is the canonical talk slug. These
records are the speaker's reusable repertoire. All four existing canonical talks
are retained during production cleanup.

| Property | Stored type | Required | Meaning / values |
|---|---|---|---|
| `CanonicalTitle` | string | Yes | Default title |
| `Lane` | string | Yes | `AgentOps`, `HybridAgents`, `M365Governance`, `PracticalEnterpriseAI` |
| `AbstractShort` | string | No | Short abstract |
| `AbstractLong` | string | No | Full abstract |
| `BioVariant` | string | No | Bio reference |
| `LengthMinutes` | int | No | Session duration |
| `Format` | string | No | `Talk`, `Workshop`, `Lightning`, `Panel` |
| `DeckUrl` | string | No | Actual deck URL; remove exact placeholder values during cleanup |
| `LastDeliveredUtc` | DateTime | No | Recorded last delivery; not automatically maintained today |
| `DeliveryCount` | int | No | Recorded count; absent reads as `0` |
| `ReusabilityScore` | int | No | Intended 1–5 input to scoring effort |
| `Retired` | bool | No | Retirement flag; absent reads as false |
| `SchemaVersion` | int | No | Defaults to `1` |

Examples: [sample-talks.json](../samples/sample-talks.json). Fixture deck URLs are
placeholders, not production configuration.

## Topics

The normal partition is `topic`; `RowKey` maps to `TopicId`. Topic capture is
available through the API and Telegram; MCP adapters also exist in source.

| Property | Stored type | Required | Meaning / values |
|---|---|---|---|
| `Title` | string | Yes | Topic idea |
| `Stage` | string | Yes | `Idea`, `Validated`, `Built` |
| `Source` | string | Yes | `Claude`, `Copilot`, `Manual`, `Telegram`, `TechTrekkerPost` |
| `OneLiner` | string | No | Short premise |
| `Lane` | string | No | One of the four talk lanes |
| `EffortClass` | string | No | `NewTopic`, `DeckAdapt` |
| `Notes` | string | No | Topic notes |
| `RelatedContentUrls` | string | No | Newline-separated URLs; maps to an API list |
| `CreatedUtc` | DateTime | No | UTC creation time |
| `UpdatedUtc` | DateTime | No | UTC last update |
| `SchemaVersion` | int | No | Defaults to `1` |

## Blackouts

The normal partition is `blackout`; `RowKey` maps to `BlackoutId`. These records
are the portable availability source used by tracker conflict evaluation.

| Property | Stored type | Required | Meaning / values |
|---|---|---|---|
| `StartDate` | DateTime | Yes | UTC interval start |
| `EndDate` | DateTime | Yes | UTC interval end, on/after start |
| `Reason` | string | Yes | Unavailability reason; private production data |
| `Hardness` | string | Yes | `Hard`, `Soft` |
| `Source` | string | No | Free-form provenance |
| `CreatedUtc` | DateTime | No | UTC creation time |
| `UpdatedUtc` | DateTime | No | UTC last update |
| `SchemaVersion` | int | No | Defaults to `1` |

No deployed calendar connector automatically populates this table. Preserve real
blackouts during cleanup, including rows that were entered before this rollout.

## NotificationLog

The partition is the UTC send month, `yyyy-MM`; `RowKey` maps to `NotificationId`.
This is delivery history and deduplication state, not disposable test output.

| Property | Stored type | Required | Meaning / values |
|---|---|---|---|
| `Channel` | string | Yes | `Telegram`, `Email`, `Teams`; Teams is a schema value, not a deployed lane |
| `Urgency` | string | Yes | `Urgent`, `Digest` |
| `SentUtc` | DateTime | Yes | UTC successful-delivery timestamp |
| `DedupeKey` | string | Yes | Trigger key; empty when not deduplicated |
| `EntityRef` | string | No | Related event/topic slug |
| `Summary` | string | No | Notification summary |
| `SchemaVersion` | int | No | Defaults to `1` |

Notifier reads the current month's keys before sending and records each
successful lane. This is not a transactional exactly-once delivery guarantee:
delivery/logging failures or concurrent runs require operational review. Keep
real notification records to avoid replaying alerts after cleanup.

## Access, updates, and backup

- Ordinary consumers use the typed API and `ISpeakerPipelineApiClient`; only
  repositories in `SpeakerPipeline.Storage` use `Azure.Data.Tables`.
- Normal writes are keyed upserts using merge semantics. Null/omitted properties
  do not reliably remove stored columns. Explicit placeholder removal uses the
  maintenance API's conditional replacement while preserving all other columns.
- Keys cannot contain `/`, `\`, `#`, `?`, or control characters. Store dates in
  UTC; Core uses `DateTimeOffset`, and Storage maps dates to UTC.
- There are no joins or cross-table transactions. The API assembles context;
  callers must preserve references and handle partial writes. A normal event
  delete does not imply cascading deletion of submissions or notifications.
- Non-key queries scan their partition. `SchemaVersion` supports explicit
  migrations; adding a property does not backfill old rows automatically.
- Domain projections omit unknown properties and queries may exclude unexpected
  partitions. Maintenance export therefore scans every partition of all six
  tables and preserves raw typed properties, ETags, and timestamps, including
  orphan submissions and future columns.
- Private Blob artifacts hold cleanup snapshots/journals; they are operational
  artifacts, not a seventh business table. They must not enter Git or public logs.
- Cleanup checks the target, complete snapshot, expected ETags, and operation
  journal. Restore recovers affected properties/rows with conflict checks; new
  storage ETags/timestamps are expected. Full backup rehearsal uses an isolated
  loopback destination and compares logical typed content.

Use [SpeakerPipeline.Migrate](../tools/SpeakerPipeline.Migrate/README.md) for
validated private imports and maintenance. Fictional fixtures stay in the repo
for local tests; deployed cleanup does not remove them from source control.
