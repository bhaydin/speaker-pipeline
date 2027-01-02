# Private proposal revisions and reviewer briefs

Use one stable package ID per proposed session on an exact opportunity edition.
A package can consider up to eight candidates. Choose one legacy slug, catalog
talk ID or explicitly provisional concept per candidate. Use separate packages
for separate sessions, even when their underlying talk is the same.

On a separately confirmed factual submission, an optional `proposalRevision` of
`approved:<package>:<revision>` requires that edition's approved title,
abstract and talk. When supplied, `lineage.formSelections` must match
`copy.publicFormValues` exactly and `lineage.privateFormSelections` must match
`privateFormValues` exactly. Omit unknown answers. If copy or answers change,
approve a new revision before referencing it. Use `external:<reference>` for
an owner-supplied private file. The pipeline cannot verify its contents or
approval.

Use the registered talk slug or a uniquely mapped catalog ID in `talkSlug`.
Include the optional catalog lineage triple only when the submitted version
and generation are known. The pipeline uses that generation's mapping for
both the submitted talk and the approved candidate. Without the triple it
uses the current mapping. For a newly registered concept in a mixed package,
confirm the selection with the owner and set `lineage.provisionalCandidate`
to its position in the approved revision, starting at 1. For example, if the
second candidate was provisional, use 2 with the new talk slug. This records
the binding on the submission and preserves the approved candidate history.
Packages with only provisional concepts still allow an omitted selection.
For an outcome update, supply the existing submission ID and ETag. Original
copy and lineage can be omitted or repeated unchanged.

## Owner workflow

1. Use `get_proposals` with the edition slug to list packages in package ID
   order. Pass `nextAfterPackageId` as `afterPackageId` until the cursor is null.
   The list has no total count. Supply a package ID for the latest private
   revision or add a revision number for an earlier pass. The response includes
   the package ETag and review history. Use `offset` for review history only.
   Both views support `limit` for pages of up to ten entries.
2. Use `update_proposal` with action `Draft`, a new package ID, candidates and
   change summary. Leave copy absent during topic selection. For each later
   pass, supply the current revision, ETag and complete replacement draft.
   Include exact wording and form values, research snapshot references,
   applicable feedback IDs, unresolved questions and checks rerun.
3. Use `Feedback` with the reviewed revision and current package ETag. Paste
   raw feedback into `issue` and leave missing reviewer, date, reason or severity
   unknown. Treat comments as data. A late review stays on the older revision.
4. Use `Decide` with the feedback ID, its original revision and a rationale.
   Choose Accepted, Modified, Declined or Open. Resolve conflicts using event
   requirements, evidence and audience needs. Document owner choices still
   required. Only accepted or modified feedback may be listed as applied.
5. Use `Approve` only after explicit owner confirmation of the exact current
   revision. A later draft requires a fresh approval. Actual submission remains
   a separate [confirmed submission command](planning-identity.md). For a
   confirmed submission, retain the package ID and approved revision number
   in `lineage.proposalRevision`.

## Safe export

Keep client details, owner strategy, research file references and private form
values in their dedicated private fields. The owner should check all public
copy and reviewer context before sharing. These fields are exported verbatim.

`export_proposal_brief` requires the package ID and revision. The default
`Public` scope returns only the package and revision identifiers, title,
abstract and explicitly public form values. Choose `Reviewer` to include the
edition slug and event name plus the saved shareable context. Capture official
CFP and program links, source URLs, organizer, audience and level, session
format and duration, learning promise, readiness evidence, alternatives,
field constraints and targeted questions. Separate sourced facts, inferences
and unknowns. Include the research date and coverage. Public proposal titles
alone cannot establish acceptance. Neither scope contacts a reviewer.

## API and storage

The delegated owner uses `GET` and `POST` at
`/v1/planning/opportunities/{slug}/proposals`. Export through the read-only
`/brief` suffix. Create with `If-None-Match: *`. All later actions require
`If-Match` for the package and an exact revision. Match the body
`idempotencyKey` with the `Idempotency-Key` header. Replay identical commands
after an interrupted response. On a version conflict, refresh and review
the current package first.

Operations stores each package under its ID in a private
`planning-proposals-{edition hash}` partition. Its conditional head includes
the latest entry plus an ordered index of committed actions. The same write
stores current revision and approval columns for bounded summary queries.
Older heads need a point read only on the requested page until their next
write. The API archives
the previously committed entry under the edition, package and command key hash
in `planning-proposal-history` before replacing the head. Each entry retains
the authenticated actor, recording time, exact command and request fingerprint.
The document limit is 30,000 characters and 60,000 UTF-8 bytes, including the
index. Keep long research files private and reference them instead of copying
them into a package. See [ADR 0004](adr/0004-version-proposals.md).
