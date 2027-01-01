# 0002. Preserve planning identities and owner evidence

- **Status:** Proposed
- **Date:** 2026-12-31
- **Deciders:** Brian Haydin

## Context

Catalog imports may replace the current version, and some reusable talks have
no legacy slug. Two distinct proposals can share an edition, talk and date.
A delivery and its assets are evidence only for the version actually used.

## Decision

Keep the existing talk slug and submission row key stable. Add an authenticated
planning operation to create a missing identity or explicitly link a catalog
talk after checking the observed version. Preserve ambiguous matches for owner
choice. Allow an unclassified concept without asserting a topic or readiness.

New submissions may supply a distinct proposal ID through the existing
submission ID field. Store confirmed form selections and version or revision
references alongside the immutable copy. Retain the old ID fallback for old
clients. Reconcile a group of submissions by ID, resuming only missing commands.

Keep readiness and delivery observations in API-owned records separate from
imported catalog generations. Bind them to the talk, version, format, duration
and asset revisions. Use audited conditional owner writes with replayable
idempotency keys. Limit exported detail and keep source repositories read-only.

## Consequences

Existing rows require no migration. Owner evidence survives resync. Consumers
must check the version and scope before reusing evidence. Unknown fields remain
unknown and changed material requires another assessment.

## Alternatives considered

Title matching can merge separate talks. Unrestricted upserts can overwrite a
canonical identity. Storing assessments inside imported snapshots would lose
owner history on the next refresh.

## References

- [Catalog](../talk-catalog.md)
- [Identity and submissions](https://github.com/bhaydin/speaker-pipeline/issues/84)
- [Evidence and readiness](https://github.com/bhaydin/speaker-pipeline/issues/83)
