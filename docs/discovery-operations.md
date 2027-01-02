# Discovery and speaking-plan operations

## Check daily coverage

Discovery runs before the daily scoring timer at 06:00 UTC. Monday performs
the full pass. Daily runs prioritize live deadlines within 60 days, then new
unscored items including undated opportunities. Token limits still apply.
Compare the number due in 14 days, missing current decisions, missing fresh
organizer evidence and risk before the next run. A date-only cutoff can remain
in triage without proof the call is open.

Run an aggregate, read-only report with ordinary API access. Set the API origin
and scope to the owner's configured environment. An optional `--output` writes
edition details which must stay private.

```powershell
dotnet run --project tools/SpeakerPipeline.Migrate -- gap-report --api https://pipeline.example/ --scope api://example/.default
```

A failed source and a healthy feed with no results have different counters.
Inspect source incidents, counts by stage and pending reviews before increasing
budgets. The normal recheck rotation uses three slots. Imminent stale calls
can expand that allocation within `MaxCfpRechecksPerRun` and `MaxTargetsPerRun`.
The [series calendar](series-tracking.md) uses remaining probe capacity.

## Resolve candidates and classify existing editions

Use `list_edition_reviews` to page through ambiguities. For an explicit owner
choice, use `resolve_edition_review` with the observed review ETag. Attach
requires a listed slug and its ETag. Create requires an unused slug. Dismiss
takes no destination. Repeat an interrupted command identically. Refresh both
records after a conflict.

Use the [reviewed workbook procedure](../tools/SpeakerPipeline.Migrate/README.md#planning-workbook-reconciliation)
for corrections. A `facts` decision names an existing edition and can include a
`classification` object with required `kind`, `route` and `format`. Supply
`reviewBy` and `reviewCadenceDays` on standing routes. Fill missing
`discoverySource`, `firstSeenUtc` and `listingUrl` only with documented facts.
Use verified organizer dates and evidence for deadlines and edition dates.
Review the preview, saved snapshot and checksums before any separately
authorized apply. Repeat the preview to confirm zero remaining changes.

## Review standing opportunities

Configure fictional examples like [the sample](../samples/standing-opportunities.json)
under `Discovery:StandingOpportunities` privately. Do not commit organizer
targets. Inspect the route evidence and the review reminder. Change the next
review date through reviewed intake. A sponsor-only recommendation defaults
to pass. Only an explicit final owner note such as “Sponsorship approved”
permits sponsor outreach to be recommended. No action sends an inquiry.

## Read monthly commitments

The dashboard and `get_speaking_cadence` show the current Chicago month and the
following five. A month with pending decisions and no commitment remains empty.
Source and kind counts use distinct editions. A confirmed invitation can be
accepted without a recorded submission. A model suggestion alone does not
count as pursuit. Only completed deliveries with an unambiguous dated match
contribute catalog delivery evidence. Use `offset` and `limit` to inspect
unmatched or ambiguous deliveries and correct source facts through catalog
review. A passed date on a planned delivery never marks it delivered.

## Verification and rollout

Offline fixtures cover directory evidence, edition ambiguity, mixed-year
calls, standing applications and sponsor-only pages. The changed rubric needs
the full scoring evaluation suite. Outcome reporting reads the same published
delivery history as repeat detection and never changes repeat policy. Planning
commands, owner evidence, reporting and migration do not change model prompts.
Keep private search replay, approved data corrections, production source
configuration, live catalog synchronization and post-release daily coverage
checks separate from local testing.
