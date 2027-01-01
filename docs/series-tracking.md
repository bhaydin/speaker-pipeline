# Tracking the next CFP

Discovery builds a calendar from the opportunity board and reviewed catalog deliveries on each scheduled run. Keep real series names, URLs and call history in private configuration. The example uses fictional data.

```json
{
  "Discovery": {
    "Series": [
      {
        "Key": "pine",
        "PriorSlug": "pine-forum-2032",
        "OrganizerUrl": "https://pine.example.test/",
        "CfpUrlPattern": "https://calls.example.test/pine-{year}",
        "Calls": [
          {
            "EditionYear": 2032,
            "OpenedUtc": "2032-02-01T00:00:00Z",
            "ClosedUtc": "2032-03-08T17:00:00Z"
          }
        ]
      }
    ]
  }
}
```

Use a stable `Key` matching the catalog's `EventSeriesId` where available. `PriorSlug` identifies a board edition. A catalog-only series needs a reviewed delivery with a date and a known prior call. A delivery date alone cannot predict when proposals open.

In-play events, owner priorities and explicit revisits can also seed the calendar from their event and deadline fields. Snoozed and suppressed records are excluded. A requested revisit year takes precedence over the next annual edition. Undated revisits retain their normal organizer recheck. Recurring group schedules stay on their own discovery path.

The latest valid historical opening and closing instants shift by the difference in edition years. When only a previous closing date is known, discovery estimates a 30-day window ending on the projected close. Forecast dates are used only for scheduling and missing-edition alerts.

## Probes and evidence

Probing starts 30 days before the forecast opening. For the example above the first eligible day is January 2, 2033. Each page competes for the existing `MaxCfpRechecksPerRun` and `MaxTargetsPerRun` budgets. Urgent calls keep their priority. If one remaining slot must cover both ordinary rechecks and series probes, those two lists alternate daily. Probing stops when a matching edition appears or the window ends, allowing at least 14 days after opening for short calls.

An explicit platform pattern needs one `{year}` in the path. Otherwise discovery can replace one unambiguous prior year in the previous call path. Irregular slugs fall back to the organizer page. Each probe origin gets one bounded robots lookup per run. A missing robots file (404 or 410) allows a request. Disallowed paths, failed robots checks and cross-origin redirects block it. The standard public-page network restrictions, timeouts, redirect and size limits apply.

An organizer page must identify the target edition and contain the quoted call evidence. A prior edition that still advertises an open call is rejected. An exact deadline requires a matching published date, clock and zone. Normal edition matching and review rules apply before writing.

After 14 days without a recorded edition, discovery reports the missing series with an opaque identifier derived from the series key and target year. The notification receipt suppresses repeat alerts. The example becomes eligible on February 15, 2033. Discovery checks the updated board before reporting, so a successful write during that run cancels the alert.
