# Planning talk identities and confirmed submissions

The API owns the existing Talks and Submissions tables. Planning routes require
the authenticated delegated owner and enabled opportunity authority. The catalog
remains read-only. See [ADR 0002](adr/0002-preserve-planning-identities.md).

## Registration and mapping

Search `GET /v1/planning/talks/evidence` by title, ID or legacy slug first.
Resolve ambiguity with the owner. For a confirmed choice, send
`POST /v1/planning/talks/register` with a matching nonempty `Idempotency-Key`
header and `idempotencyKey` body value. Retry the original command unchanged.

- `Create` requires `If-None-Match: *`, a new canonical `talkSlug` and
  `canonicalTitle`. Omitted lane means `Unclassified`. No abstract, delivery
  or readiness is inferred. A title collision returns candidate identities
  with HTTP 409. Set `confirmDistinct` only for an explicitly distinct talk.
- `Map` requires `If-Match` from the legacy talk's ETag in evidence detail.
  It can fill an absent mapping once. Existing title, slug and references stay
  intact. Both operations can bind a specific `catalogTalkId` with its
  `expectedGenerationId`. Refresh the evidence after a 412 response.

The canonical row remains in partition `talks`, keyed by slug. New
`PlanningCreate` and `PlanningMap` columns with suffixes `Key`, `Fingerprint`,
`Actor`, `Generation` and `Result` retain a hash of the command key, request
fingerprint, owner identity, optional observed generation and original result
with recording time. They are saved in the same conditional write as the talk.
The key is scoped to the slug. Within the `talks` partition a hidden
`~catalog-link-<ID hash>` row records the `PlanningLinkSlug` in the same
transaction as the talk. After an interrupted response, retry with the same inputs
and owner. Keep these rows with the talk during backup and recovery.

## Confirmed sessions

Use the existing per-edition submission command with a stable `submissionId`
per confirmed proposal. The older slug-and-date fallback remains available.
Supply the exact title, abstract and submission date. A confirmation timestamp
is a source of evidence and does not establish the original submit time.

The optional `SubmissionLineage` JSON column stores the submitted
`formSelections`, `privateFormSelections`, `submittedPrecision` (Date or Instant),
`confirmationSource`, `proposalRevision`, `provisionalCandidate` and the
verified catalog triple `catalogTalkId`,
`catalogVersionId`, `catalogGenerationId`. Omit unknown information. The
catalog triple is validated against a published generation before first save.
See [proposal revisions](planning-proposals.md) for exact form comparisons
and how to select a provisional candidate after registering the talk.
Outcome edits keep the original copy and lineage. Earlier rows require no migration.

To reconcile several sessions, call
`GET /v1/planning/opportunities/{slug}/submissions/reconcile` with one
`submissionId` query parameter per expected row (1–20 distinct IDs).
The response lists recorded and missing IDs and identifies a pending write
separately. Retry an interrupted command unchanged. Refresh the edition after a
conflict and resume only the still-missing confirmed proposals. Status updates
require the current edition and submission ETags.
