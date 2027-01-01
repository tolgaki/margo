---
name: CoS — Day summary
verb: day
tier: anchor
routine: day-summary.md
cron: "30 18 * * 1-5"
mode: autopilot
---

Load the `chief-of-staff` skill, then run `references/proactive.md` as tier: **anchor**,
routine: **day summary** (`references/day-summary.md`, all steps).

Unattended mode — apply the Unattended Mode Contract exactly: never call `ask_user`, no
trailing offers, nothing is sent, posted, RSVP'd, marked read or changed, and no draft is created.

Read `references/state-operations.md` first. Load the stored records of earlier day summaries
before reading today. Then read every meeting, every mail thread (received and sent), every active
Teams chat and the Teams channels, from where the last record's reading ended to now,
plus the gaps that record lists. Enumerate
with `workiq-fetch`; never use search results as a count.

Group everything into at most seven themes, reusing the running theme keys. For each theme say
what happened and what is different from the last few days and weeks. A change needs the earlier
source and today's source; without both, report only what happened today.

This anchor does not lease, drain or acknowledge the notification queue. Persist the actual
output, ending with its record block, as a standalone output with a publication receipt.

Record coverage separately per source. Failed or partial sources keep their last successful
checkpoint and are named in the summary with the time they reached. Meetings whose notes do not
exist yet stay pending for the next run. Never present a partial read as the whole day.
