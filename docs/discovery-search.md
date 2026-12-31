# Discovery search and coverage

## Local search settings

For a local Functions host, set these process environment variables or supply the corresponding keys in the ignored `local.settings.json` file. Supply the Tavily key from your local secret store. The query shown here is a generic public example.

```powershell
$env:Search__Enabled = 'true'
$env:Search__Provider = 'Tavily'
$env:Search__TavilyApiKey = '<local-tavily-secret>'
$env:Search__Queries__0 = 'software engineering conference call for proposals'
```

The default bounds are ten queries and ten hits per query. The credentialed client has a 20-second timeout. Tavily Basic uses general search, bearer authentication and explicit request parameters. Domain-only `site:` and `-site:` terms become native inclusion and exclusion filters. The default `Search:DateRestrict=m2` sends UTC today and the date two calendar months earlier. Tavily's publication window retains pages with no detectable publication date. Discovery ignores the returned publication date and reads submission cutoffs from the organizer or delegated CFP page. [Tavily Search API](https://docs.tavily.com/documentation/api-reference/endpoint/search)

Set `Search__Enabled=false` to roll back to feeds, watchlists and tracked rechecks. Restart the local host after changing settings. For an existing Google configuration, the provider name is `GoogleProgrammableSearch` and the credentials are `Search__ApiKey` and `Search__Cx`. Omitting the provider selects that existing Google default.

## Public community and organizer sources

The production release settings include ten Sessionize and PaperCall queries,
four public source families and two searches without a domain restriction.
Those two searches look for AI engineering and agent conferences and for
industry calls in manufacturing, financial services and law.

| Source family | Discovery purpose |
| --- | --- |
| [OC Groups](https://ocgroups.dev/) | Local and virtual community talks, demos and presentation programs. |
| [Linux Foundation Events](https://events.linuxfoundation.org/) | Conference and program-specific calls for proposals. |
| [CNCF](https://www.cncf.io/) | Cloud native, AI, observability and platform community speaking opportunities. |
| [OpenTelemetry](https://opentelemetry.io/) | Practitioner presentation programs and community speaker invitations. |

The additions use generic public domains and speaker-intake terms, without
private pipeline targets, contacts or owner notes. Domain filters and ungrouped
search terms are compatible with the existing adapters; do not combine `site:`
filters with parenthesized Boolean groups, which Tavily rejects before sending a
request. Existing evaluation determines topical fit. The two generic searches
follow the original fourteen queries. The release sets
`Search__MaxQueriesPerRun=16` so both are eligible within the run limit.

The result limit remains ten per query. Tavily retains its shared five-minute
search/page-fetch budget, and discovery retains its existing extraction budget
and priority for watchlists and tracked rechecks. Sixteen searches can return
up to 160 candidate hits before deduplication. Each extraction still counts
against the shared page limit. Exhausted budgets can still prevent a
source from contributing an extracted candidate in a particular run.

These queries use the existing search adapter and single-page verification.
They do not crawl directory pagination or import every group. An event listing,
community membership page or attendee registration page does not establish an
open CFP. Recurring communities without a qualifying intake page remain subject
to the existing extractor and evidence requirements; this configuration change
does not fix community-versus-meeting classification. Treat separate conference
programs and their deadlines independently, preserve date-only cutoffs, and
resolve conflicting organizer/portal evidence before claiming a verified opening.

### Release and verification

Deploy through the existing successful-CI-artifact production workflow. This
settings change does not select a provider, supply credentials, enable search,
clear check-only mode, change notifications or resume a paused timer. Until that
release completes, production retains its previous configuration. If search is
disabled, the new queries remain inactive.

Validate that the settings contain sixteen unique query entries, preserve
all fourteen previous queries, and allow all sixteen within the configured cap.
After release, check the normal scheduled run's configured-query count and
attempt count without triggering an extra discovery run. A configured count of
sixteen does not prove sixteen successful provider calls or verified coverage.
Review the existing source-failure and budget
metrics before describing the rollout as verified.

Include at least one AI-native and one industry target in the frozen private
seven-day replay described below. Keep the broad confs.tech `general` feed
excluded. The December 8 assessment found two additional open calls among
18 additional events, neither in the United States.

## Discovery selection and measurement

Tracked rechecks prioritize outstanding deadlines in the next 14 days across
imported, directory and other tracked records. A call that could close before
the next 05:00 UTC run comes first, followed by calendar date and owner
priority. Equal choices rotate daily. Preserve one rotating slot for other
checks when the budget permits. The default remains three rechecks inside
the 25-page extraction cap. An imported deadline can trigger a recheck
without confirming the call. Preserve date-only uncertainty.

Calling All Papers ranks distinct topic matches in titles and tags before
deadline and proximity. One in five slots remains available for imminent
developer calls with limited metadata. Treat owner declines for wrong
audience or topic as negative examples during tuning. Rerun discovery tests
and deterministic evaluations for selection changes.

Discovery attributes new, updated and quarantined records to their first
source. Inventory snapshots show owner declines per source and the share
declined within 14 days, expressed in basis points. Only records observed
for a full 14 days with a known first-seen time enter that calculation.
An absent rate means the cohort is empty or the inventory was unavailable.
Use the latest snapshot for each source when reviewing precision.

## Verify a provider safely

The operator controls these Functions settings across releases. Use a managed identity and a Key Vault reference for `Search__TavilyApiKey`. Keep the key out of packages, workflow inputs, logs and source control. Check that the reference resolves and that every configured query is independently authored and generic before enabling search.

| `Search__Enabled` | `Search__CheckOnly` | Protected check | Normal discovery |
| --- | --- | --- | --- |
| `false` | Either | Returns `disabled` | Existing sources only |
| `true` | `true` | One bounded provider call | Existing sources only |
| `true` | `false` or absent | One bounded provider call | Existing sources plus search |

1. Keep search off through deployment. Set `Search__Provider=Tavily` and `Search__CheckOnly=true` before switching `Search__Enabled` on.
2. Call the protected check once. It fetches no result pages and writes no board records. Inspect the returned code even on HTTP 200.
3. Clear check-only mode only after `successful_hit` or `successful_empty`. Otherwise turn search off, verify `disabled` and investigate. Observe the next scheduled discovery run without triggering an extra run.

The function-key-protected `POST /api/discovery/search-check` runs one configured query with a one-result limit. It returns `successful_hit` or `successful_empty` for a valid response. `not_configured` means the selected provider needs its credentials, and `unsupported_provider` means the selector is unknown. Tavily reports `http_401`, `http_403`, `http_432` or `http_433` for denials that stop the current run. Throttling (`http_429`), upstream errors (such as `http_503`), `timeout` and `invalid_payload` remain distinguishable. The check returns only the outcome code.

## Monitor the first scheduled run

Tavily queries and live page fetches share five minutes per discovery run. Expiry cancels outstanding search work and reports `search/budget_exhausted`. Pages already fetched still require normal organizer verification. Other sources and rechecks continue. Caller cancellation still stops the run. The time limit leaves the global extraction budget, baseline priority and existing Google behavior unchanged.

Read the discovery run metrics through the API. A value of 1 for `scheduled discovery` identifies the timer. Compare `configured search queries` (eligible nonblank queries) with `search queries` (actual provider HTTP attempts). A 403 on the first of ten queries records one attempt. The next invocation starts fresh.

- `search empty queries` and `search hit queries` count valid provider responses before deduplication. A valid empty response is a successful search.
- `search budget exhausted` records time limit expiry. Distinguish provider errors under `search` from result-page failures under `search-pages`. The count under `source SearchSource` covers fetched pages.
- Keep search enabled with a warning after partial success if baseline discovery remains healthy. Disable it for permanent denials, exhausted quota, invalid configuration, total provider failure or harm to discovery coverage, privacy or evidence quality. A permanent denial takes precedence over earlier successful queries.
- If the first run is still unverified one hour after its scheduled start, report it as inconclusive. Once the host is safely idle, set `Search__Enabled=false` and confirm the check returns `disabled`. A settings change can restart the host. Disabling search cannot reverse completed writes.

## Offline acceptance

From the repository root, run the seven-day synthetic comparison after the Release build.

```powershell
dotnet run --project tools/SpeakerPipeline.SearchReplay --configuration Release --no-build
```

The tool runs each day twice through `DiscoveryAgent` with separate in-memory boards and the same frozen starting opportunities, feed candidates, organizer pages and extraction budget. Both arms run the watchlist and tracked rechecks. The second enables `SearchSource` with the Tavily adapter. All HTTP requests terminate in local memory handlers. A local stub replays recorded extractions. The executable prints aggregates to the terminal and writes no board, result file or telemetry. The synthetic result exercises the method. Measuring actual reach requires authorized captures.

### Preparing a private comparison

1. Before collection, freeze the inventory of familiar organizers, target editions, daily source configurations and budgets in an operator-controlled directory outside every Git checkout. Keep the mapping from real targets and URLs to opaque identifiers there.
2. Pre-author the broad search queries independently of that inventory. Use generic public topics and CFP language. Never derive provider queries from benchmark names, URLs, contacts, notes, evidence or missed targets. Collect search responses separately only when authorized. The offline tool has no capture or outbound search mode.
3. For seven consecutive UTC days, retain the same pre-run inventory, ordered feed emissions, watchlist, recheck pages and captured extractions for both arms. Preserve failures, empty results, duplicates, canonical page identities and returned ranks. Record Tavily status and ordered hit indexes separately. Look up results on the organizer or delegated submission page. Record the edition, open status, published deadline precision, and literal cutoff independently of search claims and extracted output. Treat unresolved identity as review. Keep raw evidence in your private directory.
4. Prepare the external comparison JSON using opaque identifiers. Use the built-in example to see the complete shape. Keep the private capture, evidence and terminal results out of CI, shared transcripts, agent prompts and telemetry. Run the private command yourself in a local terminal.

```powershell
dotnet run --project tools/SpeakerPipeline.SearchReplay --configuration Release --no-build -- --example
dotnet run --project tools/SpeakerPipeline.SearchReplay --configuration Release --no-build -- --private 'C:\private\speaker-eval\week.json'
```

| Field | Capture format |
| --- | --- |
| `maxTargets`, `maxRechecks`, `maxQueries`, `maxResults` | Use the run's configured limits in both arms. |
| `familiarOrganizers` | Frozen organizer IDs, consistent across days. |
| `days[].date`, `inventory` | UTC timer date and complete pre-run opportunities. Use stable surrogate slugs and URLs throughout. Each replay starts at 05:00 UTC. |
| `pages` | One row per canonical page per day. Integer `host` and `path` render as `https://h{host}.example.test/{path}`. Reuse the pair for a shared landing page across editions. Preserve homepages with `isHomepage`, an edition year in the original path/query with `pathYear` (adds `-{year}`), and distinct edition-identifying query values with distinct path IDs. Use these same aliases in the inventory, extractions and feed facts. For Sessionize, `isSessionize=true` generates `https://sessionize.com/replay-{host}-{path}` with the same year suffix. Set `hostedCallForm` only when the capture contained the native form title and both publishing controls. |
| `pages[].edition`, `extraction`, `httpStatus` | Independently reviewed edition slug (null for a non-edition), the captured extractor output, and page HTTP status. Preserve year/date conflicts and confidence in the captured output. |
| `statusQuoteMatched`, `deadlineQuoteMatched` | Record whether each quote actually occurred on the normalized page. For a matched cutoff quote, specify the independently observed `quoteShape` and de-identified `quoteDate` for a date or zoned time. Apply the same date mapping to observations and truth, preserving the calendar, zone and order relative to the run. Rolling/unknown shapes use null. The local stub receives synthetic text with those structural properties. |
| `watchlist`, `feeds` | Zero-based page indexes for watch targets. Feed entries have a page index, source enum, and optional structured facts, separate `listingPage` index or group name. Capture the order each enabled feed emitted after its own filters. |
| `tavily` | One entry per configured capture with `httpStatus` and ordered `pages` indexes. The offline adapter uses generic placeholder query text. |
| `truth` | Independent daily truth per edition. Supply its expected slug, stable organizer ID, verified open flag, published precision and cutoff. Use null for rolling and unknown deadlines, a calendar date at midnight for date-only storage, and an explicit offset for a published time. Every labeled page needs truth for that day. Every starting inventory slug needs an organizer mapping in the week's ledger. The scorer excludes all starting editions and their organizers from gains. |

The replay tests intake after feed filtering and extraction using captured outcomes. It cannot measure a live engine's rankings or a model's extraction quality without those captures. If anonymization would erase a meaningful identity conflict, delegated-host signal or deadline distinction, mark the private comparison unverified. Use the original evidence only for local, independent adjudication.

The comparison checks which recurring editions actually reached page extraction each day, including closed calls. The combined arm must retain those checks and each baseline organizer-confirmed open edition that day. The seven-day bar also requires at least two additional verified open editions from two unfamiliar organizers absent from the frozen familiar list. An edition verified by the baseline anywhere in the week earns no incremental credit. The combined arm must have zero false confirmed opens, wrong-edition merges and deadline errors. Exit codes are 0 for a pass, 1 for a missed gate, and 2 for an incomplete or invalid replay. A synthetic pass or unavailable private captures leave **private coverage unverified**.
