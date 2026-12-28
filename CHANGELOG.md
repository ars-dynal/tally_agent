# Changelog

## 2.6.0 - Whole-year re-read restarts each night; Tally-closed alerts before a sync; new Manager screen

**1. The nightly whole-year re-read never restarted (data loss).** The step
resumed from its frontier whenever the frontier was before `end`, and `end`
moves forward one day every night. So the night after the first COMPLETE pass
the frontier was again "before end" by one day: the step read that single day,
reported success, and never started the year again. From 20 Nov 2026 nothing
older than the lookback was re-read. Two purchase bills dated 11-Oct-2026,
entered in late December, never reached the cloud; a bill allocation changed on
an 18-Nov-2026 payment was missed the same way. `FullYearRefreshPlanner` now
decides the night's range: a pass that reached the end is complete and the next
night starts again from the start of the financial year; a pass that stopped
early resumes. A new checkpoint, `_full_year_refresh_complete`, records what the
last complete pass covered and when. NOTE: this makes the step read the whole
year every night, as 2.5.1 intended (`fullYearRefreshMaxDays`, default 400,
spreads it over several nights if that is too much for one).

**2. "Tally is closed" is now said BEFORE the sync, not after.** Tally was looked
at only when a sync started, and `TallyNotRunning` went out in the hourly
summary, after the sync had failed (26 such reports, 11 Nov to 21 Dec). A new
Tally watch looks every `tallyCheckMinutes` (5): a bare connection test, with
the company checked only close to a sync or when something is already wrong.
When Tally is not ready, alerts go out at once at `tallyAlertMinutesBefore`
("60,30") before each scheduled sync, naming the sync and what to do; one
"Tally is back" when it is ready again. A scheduled sync that finds Tally closed
is no longer lost until the next scheduled time: it is retried every
`missedSyncRetryMinutes` (10) for `missedSyncRetryWindowMinutes` (90) and runs
late as soon as Tally answers; when the period ends, one "sync was missed"
alert. After a missed sync, later syncs get no "at risk" alerts until Tally has
been seen again, so a Tally left closed over a holiday is one "missed" mail per
sync, not a mail every half hour. The heartbeat's `tally_connected` is now the
present state. Off switch: `tallyWatchEnabled`. All settings are under
`notifications`.

**3. The Manager says what is true now.** One sentence at the top (red when a
sync is at risk), four boxes (Tally now, next sync, last sync, cloud), and a
panel "How far back the agent reads": the daily lookback, the last complete
whole-year pass, the month-ends held. Problems are grouped, one row per kind
with first seen, last seen and count. Five buttons; the rarely used ones are
under More. Every sentence is built in `StatusBoardBuilder` (Core) and tested.

**4. Saved settings take effect.** The service read config.json once at start
while the Manager said "the service is restarting to pick them up". The service
now notices a saved file: schedule, lookback, datasets and alert settings apply
within a minute without a restart; a change to the Tally or cloud connection
makes the service stop with a failure code so Windows restarts it. Never during
a sync. Settings also warns before saving sync times with none inside the night
window (21:00 to 07:00): with such a schedule the whole-year re-read and the
month-end reports never ran, silently.

**5. Daily health summary.** It now carries the three coverage lines and reports
DEGRADED when no complete whole-year pass has finished for 36 hours. It is sent
with severity `warning`: the cloud answers HTTP 422 to `info`, so a HEALTHY
summary could not arrive before.

Prove by hand before tagging: (a) the morning after the first night, the
Manager shows "Whole year, each night: 1 Apr to <lookback start - 1>, complete
<last night>" and the cloud has the 11-Oct-2026 bills of Manly Silicon Steel
(MSS/26-2712070) and Shrinwas Sales (3648); (b) with Tally closed 70 minutes
before a scheduled sync on a test machine: two alerts, then "Tally is back"
after opening it, and the sync runs; (c) Tally left closed through a sync:
retries in the log every 10 minutes, the late run when Tally is opened, and
with Tally kept closed one "missed" alert at the end of the period.

## 2.5.4 - Detailed Trial Balance every sync: lines Tally computes reach the cloud

The nightly tie-out (23 Nov 2026) showed 7 deviations from one cause: Tally's
Trial Balance carried "Sales Bills to Make" (-)38,800 inside both Sales Accounts
and Sundry Debtors -- a line Tally computes from Delivery Note tracking (an
invoice not linked to its Delivery Note). It has no ledger and no voucher, so
nothing the agent sent had it, and the cloud could see the group totals differ
but not why. Every sync with snapshots now also uploads
`trial_balance_detailed`: the "Trial Balance" report with EXPLODEFLAG for the
year to date, EVERY row in report order with repeats kept (that line appears
under two groups) and Tally's sign kept (`debit_raw`, `credit_raw`,
`net_debit_signed`; a (-) amount reverses its column). Record key: ledger_name +
row_index. Default ON like trial_balance; `snapshotDatasets` can turn it off.
Prove by hand before tagging: the first upload's "Sales Bills to Make" rows
against Tally's Trial Balance > Sales Accounts and > Sundry Debtors.


## 2.5.3 - Month-end supplier bills: Tally's Bills Payable as at each month-end

Accounts asked for a supplier-wise ageing (17 Nov 2026) with a Not Yet Due
column and days overdue counted from each bill's DUE date -- invoice date plus
the supplier's credit period. The cloud rebuilt supplier bills from
bill-allocation lines, which carry no credit period, so it could age only from
the bill date. The month-end step now also uploads `bills_payable_month_end`:
Tally's own Bills Payable report as at each month-end (party, bill ref, bill
date, pending amount, due date, Tally's overdue days), the same report and
parser as Bills Receivable in 2.5.0. Only rows from the dated report are
uploaded. Checkpoints move to `_month_end_v6:` so Apr..Oct are captured once
more. Prove by hand before tagging: Tally's Bills Payable for 1-Apr..31-Oct
against the first night's upload, to the paisa.

## 2.5.2 - Month-ends re-checked weekly after they are frozen

A month-end snapshot (Trial Balance and Stock Summary as at the month-end) was
re-read nightly until the 20th of the following month, then frozen for good.
Accounts changed a September entry after 20 October, Tally revalued September's
closing stock by 606.30, and the cloud kept the old figure: the app's monthly
P&L showed September 606.30 more loss and October 606.30 more profit than Tally
(the year total still matched). Frozen month-ends of the current financial year
are now asked again once a week (`monthEndRecheckDays`, default 7; 0 turns it
off), inside the same night window and the same per-night limit.

## 2.5.1 - Nightly full-year refresh; more than one daily sync time

ALTERED OLD VOUCHERS NEVER REACHED THE CLOUD. The daily sync re-reads only the
lookback (30 days), so an entry Accounts change or delete after that stays as it
was first sent: Indirect Expenses was 35,105.99 out on 29 Oct 2026 (Professional
Expenses 41,903.81, out since 15 Oct), and Tally's Edit Log shows 403 August
vouchers altered after August. Every night, after the month-end step and inside
the same night window, the agent now re-reads from the Day Book every day of the
financial year the lookback no longer reaches, a week at a time, with a probe
before each week; the first problem stops it for the night and it resumes from
there the next night (`fullYearRefreshEnabled`, `fullYearRefreshMaxDays`). The
daily sync's checkpoints are not moved. Days go up whole, so the cloud can also
tell deleted vouchers.

"Daily sync at" now takes several times, e.g. `19:00, 21:30`. With the daily
sync moved to 19:00 the night steps (month-end reports, the refresh) had no run
inside their 21:00-07:00 window; the 21:30 slot is that run.

## 2.5.0 - Month-end book debts: Tally's Bills Receivable as at each month-end

The app rebuilt pending customer bills from bill-allocation lines. Checked on 16 Oct
2026 against Tally's Bills Receivable (Sundry Debtors, 1-Apr..31-Aug): the rebuild
put 70,39,281 over 90 days against Tally's 62,18,767 -- old bills Tally shows
settled were still open in the replay. The month-end step now also uploads
`bills_receivable_month_end`: Tally's own Bills Receivable report as at each
month-end (party, bill ref, bill date, pending amount, due date, Tally's
overdue days). Proven by hand first: the same request for 31-Aug returned
13,42,24,879.16, Tally's screen to the paisa. Only rows from the dated report
are uploaded. Checkpoints move to `_month_end_v5:` so Apr..Sep are captured once
more. (The 21:00 retry when Tally is closed and the cached-balance fix are NOT
in this release: both need investigation first, and nothing goes in untested.)

## 2.4.9 - Month-end detail from Tally's DETAILED Trial Balance report

2.4.8 read ledger balances from a dated Ledger collection. Tally ignores the
date there: every month-end came back with today's balances (Loans 44,77,53,450.45
in April and September alike) and one ledger with 0.00. The cloud's tie to the
Trial Balance report refused all six months, so nothing wrong reached the app.
Tested by hand on 15 Oct 2026, 23:20: the "Trial Balance" report with
EXPLODEFLAG=Yes, 1-Apr..30-Apr, gives Interest on Corporate Loan-603090077525
= 5,89,479.45 Dr, exactly Tally's Ledger Vouchers screen for that period.
`ledger_balances_month_end` now comes from that report (rows are sub-groups and
ledgers, `source` = report_detailed), with no collection fallback. Checkpoints
move to `_month_end_v4:` so Apr..Sep are captured once more.

## 2.4.8 - Month-end: every ledger's balance as at the month-end

The app worked out older month-end balances as "today's ledger balance minus
everything posted after the month-end". Tested on 15 Oct 2026 against Tally's own
Trial Balance as at each month-end: Aug and Sep tie to the paisa, but Apr-Jul were
off by up to 41,903.81 inside Indirect Expenses / Current Assets / Current
Liabilities (totals still balance), because the voucher feed and Tally disagree
on a few earlier vouchers. The month-end step now also uploads
`ledger_balances_month_end`: every ledger's closing balance as at the month-end
from the dated Ledger collection (zero balances included), so month-end
balances are Tally's own per ledger. The cloud ties them, summed by primary
group, to the `trial_balance_month_end` report before using them. Checkpoints
move to `_month_end_v3:` / `_month_end_step_v3`, so the next run (Sync now
between 21:00 and 07:00) captures Apr..Sep once more, now with ledgers.

## 2.4.7 - Re-send the month-end snapshots once

The first 2.4.6 run (15 Oct 2026 00:31) captured Apr..Sep and the ingestion API
accepted them, but the raw loader's dataset registry did not yet list
`trial_balance_month_end` / `stock_summary_month_end`, so the files were
quarantined and never reached BigQuery. The loader now lists both; this release
moves the month-end checkpoints to new keys (`_month_end_v2:`), so the next run
treats every month-end as never captured and sends them again as new batches.
No other change.

## 2.4.6 - Month-end snapshots: Tally's own figures as at each month-end

The bank Stock Statement and the month-end Balance Sheet need Tally's figures AS AT
a month-end, and the agent only ever sent them as at today. After the daily sync
(at or after `monthEndHourLocal`, default 21; never between 07:00 and 21:00) the
agent now asks Tally for its own Trial Balance and Stock Summary as at each due
month-end and uploads them as `trial_balance_month_end` and
`stock_summary_month_end` (rows carry `as_of` and `period_from`).

Which month-ends: every closed month from `monthEndBackfillFrom` (default: start of
the financial year), newest first, at most `monthEndMaxPerNight` (8) a night. A
month-end is refreshed nightly until `monthEndRefreshUntilDay` (20) of the next
month for late entries, captured once more after that, then frozen and never
asked again (`MonthEndPlanner`, tests in `MonthEndPlannerTests`).

Stock Summary is a heavy report, so: only after a sync with no failures; once a
night (12-hour guard); a reachability probe before every request and
`monthEndPauseSeconds` (30) after it; the snapshot request budget, never retried
at the same size; the first problem ends the step for the night and is reported
as a warning; and a Stock Summary that did not come from the DATED report is not
uploaded (the collection fallback ignores the date). Off switch:
`tally.monthEndSnapshotEnabled = false`.

Needs the ingestion API to accept the two dataset names (deploy it first).

## 2.4.5 - The previous month is always re-read until the 20th

Month-end entries -- production stock journals, provisions, corrections -- are
posted days after the month ends, and a 30-day lookback stops reaching the 1st
of last month by the 1st of this one. Fixing September 2026 needed a manual
Lookback-40 run for exactly this reason. Now, until day `coverPreviousMonthUntilDay`
(default 20, `tally.coverPreviousMonthUntilDay` in agent config, 0 = off) every
incremental sync starts at the 1st of the previous month or the lookback,
whichever is earlier. Tests in `SyncPlannerTests` (October back to 1 Sep;
after the 20th only the lookback; 0 turns it off; January reaches December).

## 2.4.4 - Stock journal lines

The Day Book report (2.4.0 onward) serialises a Stock Journal's lines as
`INVENTORYENTRIESOUT.LIST` (source / consumption) and `INVENTORYENTRIESIN.LIST`
(destination / production). The extractor read only `ALLINVENTORYENTRIES.LIST`
and `INVENTORYENTRIES.LIST`, so every stock journal since 4 Sep 2026
arrived with its header and no stock line (September: 137 stock journals, 0
item lines), which emptied the product P&L's production feed. Both lists are
now read, signed like every other stock line (inward qty positive / amount
negative, outward the reverse). Test `StockJournalLinesTests`. After installing,
run one sync with Lookback 40 days so September's journals are re-sent.

## 2.4.3 - The version on the window

The Manager's title bar and health banner now show the installed agent version
(`Tally BigQuery Agent v2.4.3`; "Agent v2.4.3 · service TallyBigQueryAgent" under
the banner). On 19 Sep 2026 nobody could tell from the Manager which build was
running, and the answer decided whether a known defect still applied. No
extraction changes.

Operational note from the same day: after "Sync now", the agent still UPLOADS
for a few minutes ("records queued for upload"). A BigQuery mart rebuild started
before the upload finishes rebuilds from the old data and looks like the sync
did nothing. Wait for "Sent to cloud" to drain (or for the app's strip to say
"new data landed") before rebuilding.

## 2.4.2 - One sync a day, and "nothing changed" said as such

### Daily schedule
New setting `tally.dailySyncAt` (Manager: Settings > "Daily sync at (HH:mm)").
When set -- e.g. `21:00` -- the service runs one scheduled sync a day at that
local time, after the working day, instead of every N minutes. "Sync now" is
unaffected. On a service restart in daily mode the first run waits for the
slot rather than reading half a day's books at once. Read at service start.

### A run the AlterID gate skipped is not "0 of 30 datasets"
When nothing changed in Tally, the gate skips every collection -- correct --
but the run was recorded as 0 of 30 datasets and raised the "sync incomplete"
alert every hour. On 14 Sep 2026 that produced seventeen alerts for a company
nobody had posted to, and the Manager read "Healthy ... all 0 datasets".
Datasets attempted now means attempted; an untouched run records 0 of 0 with
the message "No changes in Tally since the last sync", the Manager says
"Healthy -- Tally unchanged; checked <time>", and no alert is raised.


## 2.4.1 - Item invoices lost their sales ledger; en dashes lost their shape

Found by tying the warehouse to Tally's own ledger-wise Trial Balance for
10-Sep-2026 (1,044 of 1,048 ledgers matched by name, 979 equal to the rupee).

### Sales/purchase ledger lines missing from item invoices

From 2026-09-04 Dynalektric books sales as ITEM invoices. In that shape Tally
puts the party, the taxes and round-off in `ALLLEDGERENTRIES.LIST` and the
sales ledger ONLY inside each stock line's `ACCOUNTINGALLOCATIONS.LIST`. The
extractor read the ledger list alone, so 14 vouchers (DEPL/26-27/222..235)
arrived with the party debit and the GST credits and no sales line: every one
failed to balance and the trial balance was Rs 1,79,06,000 short on Sales,
Rs 59,70,000 on Purchases. A full re-extract did not help - the lines were
never read in either mode.

`VoucherExtractor` now appends the accounting allocations as ordinary ledger
lines (entry_type `ledger`, continuing `line_index`) when, and only when, the
ledger list does not sum to zero. An accounting invoice already balances and is
left alone, so nothing is double-counted. A voucher that still cannot balance
is logged by number.

### Windows-1252 punctuation

The Latin-1 fallback in `TallyXml.Decode` maps 0x80-0x9F to C1 control
characters; Tally writes Windows-1252, where 0x96 is the en dash. Five ledgers
("Travel Expenses – New Customer") reached BigQuery with U+0096. The 1252
table for that range is now applied by hand, with no code-page package.

Tests: `ItemInvoiceAllocationTests` (item invoice balances from the allocation;
accounting invoice not doubled; en dash survives).

## 2.4.0 - The report envelope was wrong all along

A full sync stalled Tally on 2026-09-04: 85 windows, each asking Tally to
serialise a whole financial year, on a single application thread. Five probes
against the live server found the cause, and it was not where anyone had been
looking.

### Measured, 2026-09-04, same server and company, seconds apart

| Request | Result |
|---|---|
| `TALLYREQUEST=Export Data` + `EXPORTDATA/REQUESTDESC/REPORTNAME` | **REFUSED** - "Unknown Request, cannot be processed" |
| `TALLYREQUEST=Export` + `TYPE=Data` + `ID=<report>` | **ACCEPTED** |
| Voucher collection, 1 day, no filter | 4,355 vouchers, 5,640,137 bytes |
| Voucher collection, 1 day, `##SVFromDate` filter | 4,355 vouchers, **byte-identical** |
| Voucher collection, 1 day, literal `$$Date:"1-Sep-2026"` | **4 vouchers**, 6,874 bytes |
| Day Book report, 1 day | full voucher detail, 424,860 bytes |
| Trial Balance report | `DSPACCNAME` x11, `DSPCLDRAMTA` x11, 3,055 bytes |

Day Book shows 3 vouchers on that day.

### The Day Book is driven by SVCURRENTDATE, one day per request

`Report()` sending the accepted shape was necessary but not sufficient. The
Day Book **ignores SVFROMDATE and SVTODATE entirely** and reports whatever day
`SVCURRENTDATE` names.

Measured 2026-09-04: `SVCURRENTDATE=7-Apr-2026` with `SVFROMDATE=5-Apr` and
`SVTODATE=7-Apr` returned 85 vouchers, every one dated 7-Apr — 12.6 MB, ~148 KB
per voucher. A range request was never a bigger request; it was the wrong
request.

* The window is now walked a **day at a time**. Each request is tiny and bounded
  (12.6 MB on the heaviest day observed, against a 256 MB cap — ~20x headroom
  that no longer grows with the window). Empty days return empty and cost
  nothing. Nothing is discarded client-side.
* ~2,922 requests cover 2019-2027. With the default 2s/5s pauses that is ~2.2
  hours of deliberate pausing plus request time; set both to 0 for a backfill
  when nobody is using Tally.
* The window survives as the **checkpoint unit**: 7 days is 7 requests and one
  enqueue, so a resumed walk repeats at most a week of cheap requests.
* `SVCURRENTDATE` is opt-in per report. Trial Balance honours FROM/TO (probe 18
  returned the 11 primary groups for 1-Apr..1-Sep), and pinning a current date
  there would collapse a period report to a single day.

### The guard got stronger

One request asks for exactly one day, so the check is now **equality, not
range**: every voucher in a response must carry the date asked for. Each of the
~2,900 requests is individually verifiable, where before a month was
spot-checked. The rc1 failure — asked 04-May..03-Jun, served 4 vouchers dated
01-Sep — is pinned as a test.

### A diagnostic probe is not read-only

The rc1 gate run was measuring contamination, not a defect. Probes carrying
`<SYSTEM TYPE="Formulae">` and a literal date set session state that outlived
the request, and the next real extraction inherited it. A probe that injects TDL
definitions into the production Tally must be run last and followed by a restart
before any real extraction. Recorded in CLAUDE.md.

### The report envelope

The agent has sent the refused shape since its first commit. Every report
request it has ever made was refused. That single fact explains three separate
investigations:

* `trial_balance` had never once come from the report route - it has always
  served its ledger fallback, which is why it reconciled while nothing recorded
  which route produced it;
* the bills envelope hunt could never converge, because no bills envelope in
  that shape could be accepted;
* the Day Book voucher path was abandoned in `aeb6dca` for a Voucher collection,
  because the report "did not work".

`TallyEnvelopes.Report()` now sends the accepted shape and every report is
unblocked at once. `BillsReport` is simply `Report` - there is no second shape
left to get wrong.

### Vouchers go back to the Day Book report

Voucher collections ignore `SVFROMDATE` and serve from the financial-year start,
so windowing had no effect: 85 windows, each a year's worth of serialisation,
~99% discarded client-side.

This is a straight revert of `aeb6dca`, which changed **only** the envelope -
`VoucherExtractor` was written against the Day Book report and never stopped
being a Day Book parser. The revert reunites it with the response it was built
for. `VCHTYPE` is read as a fallback for `VOUCHERTYPENAME`, since Day Book
carries it as an attribute.

### The `$Date` filter ban was a misattribution

`197f055` removed the TDL date filter because 4-day and 1-month windows timed
out identically, and concluded the filter was forcing a full scan. It was not:
with and without the filter the response is **byte-identical**. The filter was
inert because `##SVFromDate` does not resolve inside a TDL formula here, and
`<FILTER>` versus `<FILTERS>` makes no difference either.

Identical timings across window sizes are exactly what you see when the window
never mattered - which happens with or without a filter. One symptom, two
candidate causes, only one of them tested. Literal dates work
(`VoucherDatesForCounting`), and that is what the per-financial-year counts use.

### The guard had to be re-derived, not kept

The v2.3.0 period guard fired on Tally OVER-serving a window. That is the
symptom of the bug this release fixes, so under the new mechanism it could never
fire again - it would have passed silently forever while appearing to protect
something. A guard that cannot fire is worse than none.

Same evidence, opposite polarity: **any** out-of-window row is now an alarm
(`TallyWindowNotHonoured`), checked on every window of every run, naming the two
things that could have regressed. The client-side skip stays as the second line
of defence.

Completeness is proven separately, because the in-cycle guard cannot see
truncation: `TallyAgent.Cli verify --fy-counts` asks Tally how many vouchers it
holds per financial year, using a literal-date filtered collection. That is the
independent number a finished walk is measured against.

### Window sizing, from bytes

One day of Day Book is 424,860 bytes for 3 vouchers - ~142 KB each, full detail
with GST duty heads, address lists and invoice lines - at ~28 vouchers/day.
7 days is ~28 MB against `maxResponseMb` 256 (~9x headroom); 30 days is ~119 MB
(~2x, too little for a busy month-end). The default stays 7, now for a measured
reason. A test asserts a default window stays under a quarter of the cap.

`FETCH` does not reduce the payload: a `FETCH DATE` collection still returned 21
fields per voucher. Do not size on the assumption that asking for less costs
less.

## 2.3.0 - Verified against Tally's own export

The final agent release for this phase. Everything in it was checked against
export files Tally produced from its own UI (TrialBal.xml, Bills.xml), not
against a number anyone remembered. Those files are live accounting data and are
deliberately not committed; `TallyAgent.Cli verify` runs them through the exact
parsers the agent uses.

### A refused report falls back again (regression fixed before release)

Caught on the Tally server: `trial_balance` uploaded **ZERO batches**.
`ReportExtractor.TrialBalance` -> `PostAsync` -> `TallyException "Tally refused
the request: Unknown Request"`. The v2.2.0 refusal detection threw straight past
the `if (rows.Count == 0)` fallback, so a dataset that had been producing 1,038
reconciling rows produced nothing at all.

Detecting a refusal and deciding what to do about it are different decisions.
The refusal is still detected, named and surfaced; then the extractor takes the
route it already had.

* `PostReportAllowingRefusal` returns null on a refusal instead of throwing.
  Every report WITH a fallback uses it - trial_balance, balance_sheet,
  profit_loss, stock_summary, bills.
* Loud, not fatal: the refusal is logged, collected in
  `ReportExtractor.RefusalsThisCycle`, and reported by the engine as a Warning
  against `extract:reports`. The rows carry `source='ledger_collection'`, so the
  route is visible in the data as well as the log.
* A refusal with NO fallback still fails hard. There is nothing else to try, and
  pretending otherwise would be the original bug.

### The period guard was reading the BOOKS range

Proven on the server: the agent logged `2019-04-01..2026-09-04` from
`STARTINGFROM`/`ENDINGAT` while Tally's Gateway showed **1-Apr-26 to 31-Mar-27**.
Those fields are the data range, not the active period, and Tally does not appear
to expose Alt+F2 over XML at all.

So it is **inferred from what Tally actually serves**. Asked for
`2026-08-05..2026-09-04`, Tally returned vouchers dated `2026-04-01` - it ignores
the requested window and serves from the active-period start, which the agent
was silently skipping client-side. That earliest volunteered date IS the start.

* `DayBookResult` now reports `ServedMinDate`/`ServedMaxDate` (every voucher
  returned, accepted or not) and `OutOfWindowCount`.
* When Tally serves earlier than asked, the engine records that date as the
  active-period start for the rest of the run and fails any later window
  beginning before it - **before** spending a request on it.
* A window that returns nothing while Tally sent vouchers from elsewhere now
  FAILS instead of checkpointing. That combination is precisely how a silent
  multi-year backfill gap is created.
* `GetActivePeriodAsync` is renamed `GetBooksPeriodAsync` and logged as
  "books range ... this is NOT the active period". It remains a valid outer
  bound - no data can exist outside it - just not the one that matters.

### bills_payable / bills_receivable are retired

We were asking Tally to compute something we already have the inputs for.
`tally-database-loader` never requests a Bills Payable report either; it derives
outstandings in SQL by matching New Ref and Advance against Agst Ref by bill
name. `bill_allocations` was carrying 7,559 rows on the day this was decided.

Audit of what the extractor carries per allocation row:

| Required | Present as | |
|---|---|---|
| bill name / reference | `bill_ref` (BILLALLOCATIONS.NAME) | yes |
| bill type | `bill_type` (New Ref / Agst Ref / Advance / On Account) | yes |
| amount | `amount` | yes |
| party ledger | `ledger_name` - allocations hang off the party's entry | yes |
| voucher guid | `voucher_guid` | yes |
| voucher date | `voucher_date` | yes |
| voucher type | **was missing** - now added | fixed |

`voucher_type` was the one gap, while every other allocation row already carried
it. Without it the SQL cannot tell a purchase from a payment. Added, and the two
report datasets are retired the same way `opening_bills` was: removed from the
registry and the Manager, with `ReportExtractor.Bills` and `ParseBillsReport`
kept so `TallyAgent.Cli verify` can still check the derivation against Tally's
own bills export.

That also ends the envelope hunt. The report route was a heavy computation on
Tally's single application thread, an envelope that took three attempts to pin
down, and a parser that could only ever be as right as the guess behind it.

### The bills envelope and parser were both wrong

Tally's export puts the amount OUTSIDE the record container:

```xml
<BILLFIXED>
  <BILLDATE>1-Nov-21</BILLDATE>
  <BILLREF>PO/21-22/00172</BILLREF>
  <BILLPARTY>Apar Industries Limited</BILLPARTY>
</BILLFIXED>
<BILLCL>-369.00</BILLCL>
<BILLDUE>1-Nov-21</BILLDUE>
<BILLOVERDUE>1768</BILLOVERDUE>
```

`BILLCL`, `BILLDUE` and `BILLOVERDUE` are FOLLOWING SIBLINGS of `BILLFIXED`.
v2.2.0 searched inside the container, so it would have found the reference and
the party but never the amount: **351 rows of 0.00 that look like a working
extraction**. A record is now the container plus the siblings up to the next
container.

* Amount tag is `BILLCL`, not the guessed `BILLAMT`/`CLOSINGBALANCE`.
* Amounts are **negative for credit** and are kept exactly as Tally reports them.
* `EXPLODEFLAG` is **removed**. v2.2.0 added it reasoning the export would
  otherwise collapse to a party summary; Tally's own bill-level export disproves
  that, and it was the only thing separating this envelope from `Report()`.
* An empty `BILLOVERDUE` stays null; `0` stays 0. 38 of the 351 records are
  blank, and "not yet due" is not "due today".

Offline gate result against Tally's own file: **351 records, total
-139,723,340.43, 313 with overdue days, 38 blank, 351/351 dates parsed, 0 zero
amounts, 123 parties.**

### Trial Balance: it has always been the ledger fallback

Tally's export uses `DSPCLDRAMTA` / `DSPCLCRAMTA` inside `DSPCLDRAMT` /
`DSPCLCRAMT`, with **debits negative**. The parser read `DSPCLDR` / `DSPCLCR` /
`BSMAINAMT` - none of which exist in that shape.

That settles the open question. The report route could only ever have produced
11 rows of zeros. `trial_balance` returns 1,038 rows and reconciles, so it has
**never** come from the report - it has been `TrialBalanceFromLedgers` the whole
time. The figures were right; nothing said which route produced them.

Offline gate result: **11 primary groups, debit 756,250,338.64, credit
756,250,338.64.**

`source` is on every dataset with a fallback (`trial_balance`, `balance_sheet`,
`profit_loss`, `stock_summary`, both bills datasets) - `report` or the specific
fallback. `net_amount` is debit-positive on both routes so they cannot disagree
on sign.

### Encoding: read what the response declares

Tally's exports are UTF-16LE with a BOM, and item names contain the
multiplication sign. `TallyXml.Decode` now resolves the encoding in the order it
can be trusted: BOM, then the XML declaration's `encoding=`, then the HTTP
`Content-Type` charset, then strict UTF-8 falling back to Latin-1.

* `SS M8×40MM` no longer arrives as `SS M8<U+FFFD>40MM`. Decoding single-byte
  text as UTF-8 turned every byte above 0x7F into U+FFFD - silently, because
  U+FFFD is a valid character nothing downstream could distinguish from data.
* A decoded BOM survives as U+FEFF and `XDocument.Parse` rejects it outright
  ("Data at the root level is invalid"). It is stripped after decoding. Reading
  a real Tally UI export failed on byte one before this.
* `d-MMM-yy` and `dd-MMM-yy` added to the date formats. Report exports use
  `1-Nov-21`; without them every bill date and due date parsed to null while the
  row still looked complete.

### Active period guard

Tally bounds every export by the company's active period (Alt+F2) regardless of
`SVFROMDATE`/`SVTODATE`, and a request outside it returns a valid, EMPTY response
with no error. That is how six years once looked empty for three weeks.

The period is read at the start of every run and any dataset whose range falls
outside it now **fails with the actual period in the message** rather than
checkpointing on nothing. It is an error, not a log line, precisely because the
symptom is silence.

Not yet confirmed: which Company field carries the ACTIVE period rather than the
books period. `STARTINGFROM`/`ENDINGAT` is used and the values are printed
wherever the guard fires. If `STARTINGFROM` turns out to be the books beginning,
the computed period is WIDER than the real one - the guard under-fires and
nothing breaks, which is the safe direction to be wrong in.

### Heavy reports off permanently

`balance_sheet`, `profit_loss` and `stock_summary` now default to **false** with
no config entry at all. They hang tally.exe and all three are derived downstream
from ledgers plus the group hierarchy. This deliberately breaks v2.1.0's promise
that an absent entry falls back to `enableSnapshots` - for these three only. An
explicit entry still wins, so a deliberate override is still possible.

### opening_bills is retired

Zero rows for its entire history. The diagnosis (a `.LIST` FETCH that Tally
ignores silently) was reasoned from the code and never confirmed against a live
Tally, and shipping an unverified fix for a dataset that has never produced a row
is how it stayed broken for months. It is removed from the registry rather than
left checkpointing successfully on nothing - a dataset that reports health it
does not have is worse than no dataset.

Nothing is lost: it never carried a row, and outstanding bill detail is now
covered by `bills_payable` / `bills_receivable`. `MasterExtractor.OpeningBills`
and `diagnose-opening-bills` remain so it can be revived with evidence. The
ledger export no longer fetches bill allocations no dataset consumes.

### The gate

`TallyAgent.Cli verify --bills <Bills.xml> --trial-balance <TrialBal.xml>`
runs Tally's own exports through the agent's parsers. With `--live` it also asks
Tally for the same reports and diffs the response against the reference **record
for record**, reports the active period, and lists every dataset with its row
count - including `voucher_lines`, so the effect of
`emitLegacyVouchersDataset: false` is shown rather than asserted. Exit 1 on any
mismatch.

The 251 / 26,351,475.28 and 358 / 152,110,022.43 targets are retired: they could
not be sourced to any report. Tally's own export is the reference now.

## 2.2.0 - Bill-level outstandings; masters stop re-uploading unchanged

The last planned agent release. Everything still outstanding is in it.

### A refused request is no longer read as an empty one

The most important change here, and it was not on the original list.

```xml
<RESPONSE>Unknown Request, cannot be processed</RESPONSE>
```

HTTP 200. Well-formed XML. Parses cleanly. Zero rows. Every extractor that says
`if (rows.Count == 0) → fall back` therefore treated a REFUSED request as an
EMPTY report: it silently ran a different code path and returned a plausible
number. The zero-row guard never fired either, because the fallback produced
rows. That is `TrialBalance`, `BalanceSheet`, `ProfitLoss`, `StockSummary` and
the new `Bills` - five datasets.

This is the same disease as the silently-ignored FETCH entry above: a valid
response that means "no" and reads as "nothing".

* `TallyXml.FindRequestError` detects a refusal; `TallyClient` raises
  `TallyRequestRejected` at the single point every response is parsed. Not
  special-cased for bills, not repeated per dataset.
* Conservative by design, so a real response is never mistaken for a refusal:
  any `LINEERROR` element, or a root `RESPONSE` carrying text and no child
  elements. A `RESPONSE` **with** children is an import acknowledgement and is
  left alone. A genuinely empty export is still empty, and its fallback still
  runs.
* Not retried - the refusal is deterministic - and **not** run-ending: the one
  dataset fails loudly and the rest of the cycle continues.
* The response body travels on the exception, so a diagnostic can show the
  refusal it tripped on without asking Tally a second time.

**Expect this to surface failures that were previously invisible.** A dataset
whose report has been refused all along will now error instead of quietly
serving its fallback. That is the point.

### `source` - which route actually produced these rows

Every dataset with a fallback now records the route on each row:
`trial_balance`, `balance_sheet`, `profit_loss`, `stock_summary`,
`bills_payable`, `bills_receivable`. Values are `report` or the specific
fallback (`ledger_collection`, `group_collection`, `stockitem_collection`,
`bills_collection`).

`trial_balance` is why this matters. It returns 1,038 rows and reconciles
exactly to Tally's own screen - but `TrialBalanceFromLedgers` would do that too,
because both routes derive from the same ledger balances. Nothing in the data
distinguishes them, so we do not currently know whether `trial_balance` has ever
come from the report route. If it has been the fallback for weeks, the figures
are still right; we simply would not have known. **A number that is right by
accident should still say which route it came by.**

`outstanding_payables` / `outstanding_receivables` are deliberately NOT given
this column - they have no fallback, and they are not being touched.

### Envelope probing

`capture-xml --envelope-file <path>` / `--envelope-dir <dir>` posts raw envelope
files to Tally verbatim and prints ACCEPTED/REFUSED with Tally's own words, an
element histogram and the response head. No parsing, no dataset, no rebuild
between attempts. Placeholders `{{COMPANY}}`, `{{FROM}}`, `{{TO}}`.

`diagnostics/envelopes/` holds the candidate set, **control first**:
`00-control-trial-balance` is the report shape that demonstrably works. If it is
also refused, the problem is the session or the company rather than the report
name, and every other variant is wasted effort. See that folder's README.

### bills_payable / bills_receivable - NEW, and the reason this release exists

`outstanding_payables` and `outstanding_receivables` are built from
`LedgerBalancesDocument` - a Collection of Ledger with CLOSINGBALANCE. That is
why they reconcile exactly to the trial balance, and equally why they carry no
bill detail: a ledger balance is one number per party. The question "which bills
make up that number, and how late are they" was never asked of Tally.

Tally's own **Bills Payable** and **Bills Receivable** reports hold it: bill
date, reference number, party, pending amount, due date and overdue days.

* Two new Snapshot datasets, `bills_payable` and `bills_receivable`, with their
  own checkboxes in the Manager's Reports section.
* **Additive.** `outstanding_payables` / `outstanding_receivables` are not
  touched - not their envelope, not their parsing, not their columns. They are
  correct, they reconcile, and staging views are deployed against them.
* **Tally's overdue-days figure is kept, never recomputed.** The due date
  depends on the credit period and the bill type and Tally is the authority on
  both. A bill with no overdue column stays null rather than becoming 0, which
  would read downstream as "due today".
* Falls back to the dated `Bills` collection if the report export comes back
  empty, the same pattern the other reports here use. That path cannot carry an
  overdue-day count, so it leaves the column null; every row records which path
  produced it in `source`.
* Business key for the staging view: `_company` + `party_name` + `bill_ref` +
  `bill_date` + `as_of_date`. The same reference can repeat across parties, and
  the dataset is a snapshot as of a date - see the inventory unit-of-measure
  incident in CLAUDE.md for what a short key costs.

**Not yet verified against live Tally.** The exact element names TallyPrime uses
in these report exports were not confirmed while this was written (the Tally
server was unreachable from the build machine), so the parser accepts several
candidate shapes and the tests pin its behaviour rather than the tag names.
Run this on the Tally server before trusting a load:

```powershell
TallyAgent.Cli verify-bills --from 2026-04-01 --to 2026-09-03 `
  --expect-rows-payable 251    --expect-total-payable 2,63,51,475.28 `
  --expect-rows-receivable 358 --expect-total-receivable 15,21,10,022.43
```

It exits non-zero on a mismatch and, when nothing parses, prints the element
histogram of the actual response - which is what the parser needs to be fixed
from. `--dump` saves the raw XML.

### opening_bills - diagnosed, not yet confirmed fixed

`opening_bills` has checkpointed on zero rows for its entire history while
bill-wise details are enabled in Tally.

The ledger FETCH list asked for one field, `BILLALLOCATIONS.LIST`. `.LIST` is
how Tally *serialises* a list-valued member, not a member that can be fetched -
and Tally ignores an unknown FETCH entry **silently**, returning a valid
response with the sub-object simply absent. Zero rows, no error, forever. The
dotted sub-field form is the technique `VoucherCollection` already uses for
`ALLLEDGERENTRIES.BILLALLOCATIONS.*`, which does produce rows.

* The request now asks for `BILLALLOCATIONS.NAME`, `.BILLDATE`,
  `.BILLCREDITPERIOD`, `.OPENINGBALANCE`, `.CLOSINGBALANCE`, `.BILLTYPE` and
  `.ISADVANCE`, and keeps the old entry - over-fetching is harmless.
* The parser reads either serialisation (`<BILLALLOCATIONS.LIST>` or bare
  `<BILLALLOCATIONS>`), matched case-insensitively.
* New columns: `bill_date`, `bill_credit_period`, `is_advance`.

This hypothesis is **not confirmed** - it was reasoned from the code, not
observed. `TallyAgent.Cli diagnose-opening-bills` sends the old and new field
lists and reports how many bill elements each returns, alongside how many
ledgers have bill-wise tracking on. Three outcomes, three different conclusions,
printed with the result. Run it before believing this is fixed.

### Masters stop being re-uploaded unchanged

Masters are re-extracted every cycle by design - they are cheap collections -
but they were also re-*uploaded* every cycle unchanged: ~10,757 rows an hour,
~247,000 redundant rows across the back-fill. `FindEquivalentActiveBatch`
already suppressed a duplicate while the earlier batch was still queued, but an
acked batch leaves `upload_batches`, so the next cycle minted a fresh one.

* New `master_content_hashes` table (schema v6) holding, per (dataset, company),
  the content hash of the last master extraction the cloud **acknowledged**.
* A hash is recorded as *pending* at enqueue and promoted to *confirmed* only
  when every batch it produced has been acked - inside the ack transaction. Only
  a confirmed hash can suppress an upload.
* `_sync_id` and `_sync_timestamp` are excluded from the hash. They are stamped
  on every row at enqueue and differ on every upload by construction; including
  them would make the hash never match and turn the whole optimisation into a
  silent no-op that still looked like it was working. `_company` is excluded for
  the same reason - the upload path writes it, so it is not what Tally said.
  `balance_as_of` is deliberately **not** excluded: it marks which daily balance
  capture the row carries, so it changes exactly when the balances do.
* Snapshots are never skipped - they are dated as-of values.
* Force Full Sync clears the hashes, so a re-walk always re-uploads.
* Expect hourly master uploads to become roughly daily (balances move once a
  day), not to stop - a ~24x reduction.

The failure mode this guards against is masters silently not uploading, which
nothing would notice. Eight tests pin it: first run uploads, changed content
uploads, unchanged content skips only after an ack, a failed upload records
nothing and recovers on retry, a partially acked upload does not confirm, an
unrelated dataset's ack does not confirm this one, and the hash survives being
enqueued.

### extractionStartDate no longer lies

It is only read inside the `!FullSyncDone` branch, so once the full-history walk
latches, editing it does nothing at all. Silently ignored settings are traps.

* The Manager shows a red note under the field, but only while it is actually
  inert.
* Changing it in that state now offers the one action that applies it -
  re-extract all history - and says what declining means. The value is saved
  either way.
* The service logs a warning every cycle the setting is present and inert.

### Release tooling

* `build.ps1` no longer defaults `-Version` to the four-versions-stale
  "1.0.0". It reads `<Version>` from `Directory.Build.props`, and now **fails
  the build** if `AgentInfo.Version` disagrees - the mismatch that ships a
  stale installer under a new tag.
* `.gitignore`: `__pycache__/`, `*.patch`.

## 2.1.0 - Snapshot reports one at a time; day_book stops being uploaded twice

### Per-dataset snapshot control

v2.0.7 made the six snapshot reports switchable, but as a single all-or-nothing
flag. That turned out to hide a worse problem. On 2026-09-02, with snapshots on,
a manual sync reached dataset 16 of 34 - `balance_sheet` - and hung tally.exe
until it was force-closed. Everything before it extracted normally (35,386
records). `outstanding_payables` and `outstanding_receivables` sit after
`balance_sheet` in run order, so they were never attempted at all - which
matches the evidence that neither has ever produced a single GCS object.

They were never broken. They were unreachable, behind a report that hangs Tally.

* `snapshotDatasets` - a per-report override keyed by dataset name. A report
  with no entry falls back to `enableSnapshots`, so an existing config.json
  keeps its current behaviour exactly. `enableSnapshots: false` still disables
  every report regardless of entries.
* `DatasetRegistry.HeavyReports` names the three that compute across the whole
  company (`balance_sheet`, `profit_loss`, `stock_summary`). Recommended off -
  derive them downstream from ledgers/groups, vouchers and
  stock_items/inventory_entries, which are extracted anyway.
* Zero-row reporting no longer keys on `DatasetKind` alone. `opening_bills` is a
  Master, so the snapshot guard never fired and it checkpointed successfully on
  nothing, month after month. `DatasetRegistry.ExpectsRows` now covers it: a
  dataset that returns nothing where rows are expected does not advance its
  checkpoint and reports a warning.
* Nine new tests, including the migration guarantee (no `snapshotDatasets`
  section behaves identically to before) and the production shape (heavy
  reports off, outstandings on).

### After installing
Set the three heavy reports off and leave the outstandings on, then run one
cycle. If the outstandings still produce nothing, they will now say so through
`/errors` instead of failing silently.

### The `vouchers` dataset was a second copy of `day_book`

`VoucherExtractor` adds the same row object to both lists:

    result.Vouchers.Add(flat);
    result.DayBook.Add(new Row(flat));

So the two datasets are byte-identical by construction. Raw holds 170,073 rows
under `vouchers` and 170,056 under `day_book` - the same data, stored, loaded
and scanned twice.

* `emitLegacyVouchersDataset` (default **false**) stops producing `vouchers`.
  `day_book` is the Tally report this data actually is; `vouchers` is an older
  name for the same thing.
* Turn it on only while something downstream still reads the `vouchers` name.
  Check the staging views before upgrading.
* Nothing already in raw is touched - this only stops adding more.

### Not in this release
Timeout and continue-past-failure were on the list and turned out to already
exist and behave correctly - `snapshotTimeoutSeconds` (300s) had not elapsed
when Tally was force-closed at 2.5 minutes, and `TallyClient.NeedsDrain`
already models "Tally is still busy with a request we abandoned". No timeout
can help here: cancelling the request does not stop Tally computing. The fix is
not asking for the report.

The four stock datasets (`stock_items`, `gst_rates`, `stock_standard_costs`,
`stock_standard_prices`) were suspected of being four copies of one collection
because they carry identical row counts. They are not. `MasterExtractor`
already fetches the StockItem document ONCE per cycle (v2.0.5) and derives all
four in memory, and each projects different fields - item attributes, GST/HSN
details, standard cost entries, standard price entries. The counts match only
because every item happens to have exactly one of each. No change made.

## 2.0.8 - Undeclared namespace prefixes no longer lose a whole window

Found during the seven-year back-fill: the March 2026 voucher window failed with
`TallyInvalidXml: 'UDF' is an undeclared prefix. Line 1912952`. Tally serialises
user-defined fields with a namespace prefix (`<UDF:MYFIELD>`) but never declares
the namespace, which makes the ENTIRE response invalid XML. One custom field on
one voucher cost a full month of data, and every other year was unaffected only
because the customisation did not exist yet.

* `TallyXml.Sanitize` now scans for namespace prefixes that are used but not
  declared, and declares them on the root element as `urn:tally:udf:<prefix>`.
* Element names the extractors read are untouched - they look up unprefixed
  names, which are unaffected. A prefix that is already declared is left alone,
  and a response with no prefixes is returned byte-identical.
* Attribute prefixes (`UDF:TAG="x"`) are handled as well as element prefixes.
* Six new tests: undeclared prefix parses, several prefixes, prefix on an
  attribute, already-declared prefix not duplicated, ordinary response
  unchanged, and the XML declaration not mistaken for the root element.

### After installing
Re-run the single window that failed: Tally period `1-4-2025 to 31-3-2026`,
agent dates `2025-04-01` / `2026-03-31`, Re-extract Whole Range.

## 2.0.7 - Snapshot reports can be turned off

Found while running the first year-by-year back-fill: the six snapshot reports
were hard-wired on, and "Re-extract Whole Range" forces all of them to run.
Each asks Tally to compute a whole financial year, and `balance_sheet` reliably
burns its full 300s timeout - roughly 20 minutes of dead time per run, which a
seven-year back-fill would have paid seven times over.

* **New setting `enableSnapshots`** (default `true`, so nothing changes for
  existing installs). `DatasetRegistry` now gates `DatasetKind.Snapshot` on it
  instead of returning `true` unconditionally.
* **New "Snapshot reports" checkbox** in the configuration window.
* Turn it OFF on a back-fill machine: the ledgers and vouchers the reports are
  derived from are still extracted, so nothing is lost that cannot be computed
  downstream. Leave it ON where the daily 20:00 snapshot is wanted.
* Three new tests: on by default; off removes exactly those six datasets and
  nothing else; the master/voucher toggles are unaffected. 75 passing.

## 2.0.6 - Year-by-year backfill, and a console that shows what is happening

Two problems this release fixes, both reported from the field: there was no way
to confine a historical backfill to one financial year, and the Management
Console showed only a list of past errors - never what the service was doing
right now, or whether a run had finished.

### Year-by-year backfill
* **New setting `extractionEndDate`** (`TallySettings`): the upper bound of the
  historical walk. Set with `extractionStartDate` to extract exactly one
  financial year - e.g. `2019-04-01` to `2020-03-31` - so no request Tally
  serves spans more than that year. Blank (the default) means walk to today,
  which is what the machine tracking live data should use.
* `SyncPlanner` clamps the newest-first walk to that ceiling, and a checkpoint
  left over from an earlier unbounded run can never push a window past it.
* `ConfigValidator` rejects an unparseable end date, and an end date earlier
  than the start date.
* The Manager's configuration window has an **Extraction end date** field.
* To walk 2019 to today: set each year's dates, Save, Restart Service, then
  "Re-extract Whole Range" (which resets the voucher checkpoint). Repeat.

### Live progress in the Management Console
* **New `SyncProgress.cs`**: the service publishes a snapshot to
  `%ProgramData%\TallyBigQueryAgent\progress.json` - current operation, mode,
  datasets done/total, date windows done/total, rows this run, status. The
  Console and the service are separate processes, so this file is how the
  Console can see anything at all. Every write is best effort and can never
  fail a sync cycle.
* `SyncEngine.CurrentOperation` publishes on assignment, so every existing
  call site reports without new plumbing. Status is recorded on all exit
  paths, including cancellation and crash.
* **New "Current run" panel** with a progress bar, plain-English operation text
  ("Reading vouchers from Tally for 2019-04-01 to 2019-04-07"), counters and
  elapsed time. Refresh is 3s, was 10s.
* **Stalled detection**: a snapshot still marked running but untouched for five
  minutes shows as "stalled (no update for 5 min)" instead of looking healthy -
  the exact state that was previously invisible when Tally hung.
* Window totals are recomputed as adaptive splitting adds windows, so the
  denominator rising is visible rather than hidden.
* Clearer buttons: "Sync Now" is now "Sync Now (catch up)"; "Force Full Sync"
  is now "Re-extract Whole Range".

### Tests
72 passing (was 68). Four new planner tests cover the bounded year, a blank
end date, a future end date, and a stale checkpoint above the ceiling.

## 2.0.5 — Tally load reduction (Tally no longer slows down / gets stuck while the agent runs)

Root cause of the v2.0.4 field reports: 2.0.4 fixed *concurrency* (one request
at a time) but not *load*. Every 15-minute cycle still fired ~25–30 heavy
requests back-to-back, several of them full-financial-year computations, and a
client-side timeout left Tally computing the abandoned request while the agent
immediately sent the next one — the requests piled up on Tally's single XML
thread, which operators saw as "Tally stuck". Full analysis in
`docs/REVIEW_v2.0.4_tally_slowness.md`.

### Stuck-Tally fixes
* **Drain after timeout** (`TallyClient`): after ANY timed-out request the
  client sends one tiny CompanyList probe with a long budget and waits for it
  to answer before sending anything else. Because Tally serves requests
  serially, the answer arrives only once the abandoned work has drained. If
  even the drain times out the request fails NON-retryably (`IsRunEnding`),
  the cycle ends, and the next cycle drains first too. The old 10/30/60 s
  same-request retry ladder — which queued up to 4 copies of a heavy report
  inside Tally — is effectively gone for a busy Tally.
* **Run-ending errors stop the whole cycle** (`SyncEngine`): retry budget
  exhausted or Tally-still-busy no longer moves on to the next dataset or
  splits the voucher window; extraction stops and resumes from checkpoints.
* **Next run is scheduled from the END of a cycle** (`SyncWorker`): a cycle
  longer than `syncFrequencyMinutes` was previously followed by another one
  immediately, so Tally never got an idle gap during office hours.
* **Idle gap after every request** (`tally.requestPauseSeconds`, default 2):
  the breathing pause now follows masters, reports and probes — not only
  voucher windows (`windowPauseSeconds` default raised 3 → 5).
* `Connection: close` on every Tally request; HTTP 4xx is now a permanent
  error (no 30-minute "reconnect" loop on a rejected TDL).
* `maxConcurrentTallyRequests` is accepted for compatibility but the effective
  in-flight concurrency is always 1 (2 is known to stall TallyPrime).
* `maxRetriesPerRun` default 20 → 5.

### Load reduction per cycle
* **Independent AlterID gates**: masters are skipped when no *master*
  changed (previously one voucher entry re-exported all 15 master tables).
* **Snapshot reports once a day**: Trial Balance, Balance Sheet, P&L, Stock
  Summary and outstanding payables/receivables (full-FY computations) now run
  on a daily slot after `tally.snapshotHourLocal` (default 20:00), on the
  first ever run, and on Force Full Sync — per dataset, so a report that timed
  out is retried next cycle without re-running the others. They use their own
  `snapshotTimeoutSeconds` (default 300) and are never retried at the same
  size within a cycle. `snapshotEveryCycle: true` restores the old behaviour.
* **One Ledger fetch and one StockItem fetch per cycle** (`MasterExtractor`):
  previously Ledger ×5 and StockItem ×4 per cycle. `ledgers`, `opening_bills`,
  bank-ledger names, `stock_items`, `gst_rates`, `stock_standard_costs` and
  `stock_standard_prices` are derived from the cached documents; the two
  outstanding datasets and the trial-balance fallback share one dated Ledger
  balance fetch (`ReportExtractor`).
* **Computed master balances once a day, never missing**: ledger
  OPENING/CLOSINGBALANCE and stock item closing qty/value/rate forced Tally to
  re-value every ledger/item on every master export. They are now requested
  from Tally only on the daily snapshot slot (and first run / Force Full Sync),
  persisted per GUID in SQLite (`master_balances`, schema v5), and every other
  `ledgers` / `stock_items` export fills the balance columns from that store —
  so the columns always carry values (as of the last daily capture). Every
  `ledgers` / `stock_items` record carries a new `balance_as_of` (UTC) field
  — the capture time, NOT the extraction time — so balance age is explicit
  in the warehouse (null until the first capture).
  `tally.includeMasterBalances: true` asks Tally for fresh balances every
  cycle (v2.0.4 behaviour, heavy).
* **Voucher export asks for each line once**: the envelope requested every
  dotted field under both `ALLLEDGERENTRIES` and `LEDGERENTRIES` (and both
  inventory shapes), so Tally serialized every line twice and the extractor
  discarded one copy. Only the `ALL*` shape is requested now;
  `tally.voucherFetchLegacyLists: true` re-enables the legacy lists for old
  builds.
* **Adaptive-down voucher windows**: `fullSyncChunkDays` default 31 → 7,
  `voucherTimeoutSeconds` default 300 → 180. A window that times out OR takes
  more than 60% of its budget shrinks *all* remaining windows (not just the one
  that failed); windows never grow within a run.

### Tests
* +12 offline tests: drain-before-retry, busy-Tally ends run after one drain,
  budget-0 ends run, 4xx not retried, per-request pause, concurrency always 1,
  envelope requests ALL* shape only, ReChunk ordering/coverage, daily balance
  capture + cache, one Ledger fetch per cycle. Two v2.0.4 tests updated for
  the drain call. 68/68 pass. Service and CLI projects compile-checked
  against the published assemblies (Manager unchanged).

### Upgrade notes
* Existing `config.json` files keep working; new keys take their defaults.
  Recommended: leave defaults, and run Force Full Sync after office hours.
* Warehouse: `ledgers` / `stock_items` balance columns are refreshed once a
  day (snapshot slot) rather than every cycle; intraday they repeat the last
  daily capture. Use `trial_balance` / `stock_summary` for intraday figures.
* SQLite schema migrates v4 → v5 automatically (new `master_balances` table).
* Known limitation: offline source-code phase; not yet validated against a
  live Windows/Tally installation.

## 2.0.4 — Server protection & synchronization stability (fix/tally-agent-server-protection)

Offline source-code phase; NOT yet validated against live Windows/Tally.

- Phase C: machine-wide SyncCoordinator (crash-safe exclusive lock file +
  in-process semaphore). One active run per machine across scheduled/manual/
  force-full/retry-failed/startup-recovery; second requests return
  sync_already_running with the active run id; stale sync_runs 'running'
  rows marked 'abandoned' at cycle start.
- Phase D: single-flight Tally request gate (in-process + cross-process,
  default concurrency 1, hard max 2 via maxConcurrentTallyRequests) held for
  the full request lifecycle by every process incl. Manager Test Tally and
  CLI test-tally/capture-xml; bounded cancellation-aware gate waits surface
  as transient TallyBusy without sending.
- Phase E: preflight taxonomy adds tally_company_mismatch (distinct from
  not-open); no raw XML/values in operator messages; double probe per cycle
  removed.
- Phase F: per-run Tally retry budget (maxRetriesPerRun, default 20) shared
  by all datasets/windows; jittered timeout ladder; cancellation never
  retried; probe-first reconnect (TCP probe, not full-payload re-posts).
- Phase G: bounded response reads (maxResponseMb 16-1024, default 256) with
  non-retryable TallyResponseTooLarge; empty SNAPSHOT reports no longer
  advance checkpoints silently (warn + retry next cycle); durable
  window_coverage evidence table (schema v4): requested window, actual
  min/max voucher dates, records, run id, status.
- Tests: +18 offline tests (coordinator exclusion/races/crash, gate
  single-flight/timeout/cancel/budget/size-cap, preflight outcomes) with
  injected delays — no real sleeps; coordinator logic additionally executed
  standalone (8/8) during development.
- Independent adversarial review found 4 defects (probe-timeout injection,
  mismatch reported as disconnected, delete-pending UnauthorizedAccessException
  wedging the semaphore, response leak on bounded-read failure) — all fixed.

Known limitation: live Windows/Tally validation is a later controlled phase;
unit tests passing does not prove the operational problem fixed.

## 2.0.3 — Low-impact extraction (Tally stays usable during sync)

Response to live feedback: clicking Force Full Sync made the interactive Tally
session noticeably slow for operators. Techniques adopted from the proven
open-source tally-database-loader project (dhananjay1405), which reports
~2x extraction performance and 40% lower RAM use inside Tally with the same
change.

* **Explicit dotted FETCH fields for vouchers**: the collection previously
  requested `ALLLEDGERENTRIES.*`, `ALLINVENTORYENTRIES.*`,
  `BILLALLOCATIONS.*`, ... which makes Tally serialize EVERY field of EVERY
  nested object (deep GST/tax structures included) even though the agent reads
  ~30 fields. The request now lists exactly the fields the extractor consumes —
  far less CPU and RAM inside Tally per window and much smaller XML responses.
* **Breathing gap between windows**: new `tally.windowPauseSeconds` (default 3)
  pauses between voucher windows. Tally's XML server shares the application
  thread, so operators feel each request; the gaps are when their screens catch
  up. Set to 0 for fastest wall-clock completion (e.g. overnight runs).
* Reality check: Tally will always slow somewhat WHILE a request is being
  served — that is Tally's architecture, not the agent's. The changes shrink
  each request and add recovery gaps; running big backfills after hours is
  still the smoothest option.

## 2.0.2 — Resilient newest-first backfill

Diagnosed from the 2026-08-12 15:07 live Force Full Sync: every voucher window
(one month down to four days) timed out identically at 120 s, which proves the
cost was company-wide, not window-bound.

### The extraction stall, fixed at the root

* **Voucher collection no longer full-scans Tally**: the explicit TDL
  `$Date >= ## AND $Date <= ##` FILTER forced Tally to materialize and walk the
  ENTIRE voucher file (all years) for every window. The collection is now
  period-bound through SVFROMDATE/SVTODATE only, so Tally serves each window
  from its date index. The extractor still validates every voucher's DATE
  client-side and skips/logs anything outside the window.
* **No same-size timeout retries for splittable windows**: a multi-day window
  that times out is split immediately instead of burning ~10 minutes retrying
  the identical request at 10/30/60 s intervals. Single-day windows (which
  cannot split) keep the full retry ladder.
* **Dedicated voucher request budget**: new `tally.voucherTimeoutSeconds`
  (default 300) gives heavy month windows a fair chance before splitting,
  without slowing down light master/report calls (still 120 s).

### Newest-first history walk

* **Full sync now walks from today BACKWARDS to the extraction start**, so the
  latest year lands in BigQuery first and every interruption resumes going
  further back — the most valuable data is always synced first.
* Timed-out windows split newer-half-first during the walk.
* The backward frontier is checkpointed (`LastFromDate` + marker); legacy
  forward checkpoints from interrupted pre-2.0.2 walks are detected and the
  walk restarts newest-first (idempotent batch IDs absorb the overlap).

### Auto-reconnect during active sync

* If Tally stops responding mid-sync (closed, restarting, machine busy), the
  agent probes at `tally.reconnectRetrySeconds` (default 30 s) for up to
  `tally.reconnectMaxMinutes` (default 30 min) and continues the same window
  exactly where it stopped — no failed cycle, no lost progress.

### Report fallbacks (0-row snapshots)

* Trial Balance falls back to a period-bound Ledger collection, Balance Sheet
  and P&L to a Group collection (revenue split via ISREVENUE), and Stock
  Summary to a StockItem collection whenever the report-form export returns
  0 rows — closing figures honour SVTODATE, so period semantics are kept.

## 2.0.1 — Runtime hardening after first live Force Full Sync

Validated against the first real v2.0.0 production Force Full Sync on 2026-08-12.
This hotfix addresses runtime failures and data-quality red flags that only appeared
under the live Dynalektric Tally workload.

### Runtime fixes

* **Adaptive window split crash fixed**: the v2.0.0 timeout-split logger had six
  message-template placeholders but only four arguments, so the logger itself
  threw before the window could split. The template now has one argument per
  placeholder, so a timed-out voucher window can split and continue.
* **Force Full Sync checkpoint reset de-duplicated**: configured-company runs no
  longer reset the voucher checkpoint twice.
* **SQLite writer contention hardened**: WAL busy timeout increased to 15 seconds;
  dequeue and ack now use IMMEDIATE write transactions to avoid the deferred
  read-to-write upgrade race that can return SQLITE_BUSY while SyncWorker writes.

### Extraction fixes and validation

* **Master attribute fallback**: TallyXml scalar readers now fall back to
  same-named attributes when child elements are absent. This specifically fixes
  Group/StockItem masters where Tally emits `NAME` as an attribute — the live
  v2.0.0 run returned 0 groups/stock items while related data existed.
* **Nested report parsing**: Trial Balance, Balance Sheet, P&L and Stock Summary
  no longer assume DSP report rows are direct root children; nested layouts and
  local-name matching are supported.
* **Cross-dataset validation**: a full sync now flags contradictory counts (for
  example ledgers > 0 but groups = 0, or standard stock prices/costs > 0 but
  stock_items = 0) instead of silently certifying the baseline as successful.

### Remote health

* Missing `/heartbeat` is treated as **DEGRADED monitoring**, not cloud-offline.
  `/health` is probed to distinguish a missing optional route from a real outage;
  unsupported-heartbeat retries back off to hourly to avoid five-minute log spam.
* Added once-daily health summaries (default 08:00 server local time) containing
  agent version, Tally status, current operation, last successful sync,
  pending/failed batches, disk/memory and latest error.
* Daily summaries go to configured direct webhooks immediately and are also sent
  to the cloud notification endpoint with optional `recipient_email` for
  server-side email fan-out. SMTP credentials are never stored in the agent.
* Cloud Run still needs compatible `/heartbeat` and `/errors` routes before
  remote heartbeat history and email fan-out are fully operational.

### Release procedure

Install v2.0.1 **over** v2.0.0; do not delete `agent.db`, queue state or existing
GCS objects. After connection tests pass, trigger Force Full Sync exactly once
and verify adaptive splitting plus key dataset counts before accepting the new
GCS baseline or loading it into BigQuery.

## 2.0.0 — Production hardening release (branch `release/v2.0-production`)

Based on `main` @ `9a1b6a3` (Merge PR #12, fix/tally-voucher-full-load) — the
**latest GitHub version**, not the July snapshot. Eleven focused commits; every
change below maps to an item from the engineering review / production brief.

### Critical fixes (release blockers)

* **C1 — Idempotency restored** (`29b2847`, amended by `f7c55c5`): batch
  identity is now a *content checksum* computed over rows **without** audit
  fields (`_sync_timestamp`, `_sync_id`, `source_last_seen_at`). Previously the
  audit fields were hashed too, so every cycle minted new batch IDs for
  identical data and server-side dedupe could never fire. `checksum_sha256`
  remains the transport hash of the gzip payload; new `content_checksum`
  column via additive schema v3. Old queued batches keep their IDs.
* **C2 — No more silent data gaps** (`33fef5b`): incremental windows start at
  the earlier of (checkpoint + 1 day) and (today − lookback). An outage longer
  than the lookback is re-extracted and *reported*, not skipped. Planner
  extracted into pure `SyncPlanner` with 8 unit tests.
* **C3 — Startup can no longer destroy queued data** (`e1d8c0f`): the orphan
  sweep previously capped its "referenced files" set at 10k rows — a multi-day
  offline backlog then got its payloads *deleted at startup*. The sweep now
  reads every row (or deletes nothing if it can't); startup also flags rows
  with missing payloads, and uploads verify the payload SHA-256 before
  shipping.
* **C4 — One cloud contract** (`0af6791`): heartbeat/errors/updates moved to
  the same base + `X-API-Token` scheme as health/sync (previously half old
  `/v1/*`, half new — monitoring likely 404ed silently). The `/sync` envelope
  restores the dropped integrity metadata (sequence, sync id, record count,
  transport + content checksums, schema/agent version, window, retry count,
  Tally company). `docs/CLOUD_API_CONTRACT.md` rewritten to v2.1 matching the
  code exactly.
* **C5 — CI actually gates** (`505de25`): `TallyEnvelopeTests.cs` was missing
  `using Xunit;` (test project didn't compile); `build.ps1` never checked
  `$LASTEXITCODE` (red tests still shipped installers). Both fixed.
* **C6 — Criticals reach the admin** (`5340ce6`): all SyncEngine failures
  (Tally down, disk full, dataset errors, crashes) now route through
  `ErrorReporter` — immediate dispatch for criticals with cooldown, grouped
  digests for the rest. Previously they landed in `error_log` and nothing sent
  them.

### Production sync

* **Sync sessions**: every cycle records mode + status + sync_id in
  `sync_runs`; Manager shows `mode sync (status) · id …`.
* **Full/incremental separation & first-install behaviour**: first run (or any
  incomplete full sync) automatically plans the chunked full-history walk;
  incremental only begins after the full walk completes (`FullSyncDone`
  checkpoint) — and resumes mid-history after any interruption.
* **Force Full Sync** (`1f8d6b6`, hardened by `f7c55c5`): Manager button (with
  confirmation) + `TallyAgent.Cli force-full-sync` verb reset the voucher
  checkpoint and re-walk history; the request survives Tally being closed at
  click time; re-uploads are duplicate-safe.
* **Upload acknowledgement tracking**: unchanged ack-before-delete lifecycle,
  now with pre-upload checksum verification and correct checksums after
  crash-replay.

### Data extraction

* **Master GUID/MASTERID/ALTERID** (`f45b4ea`): all 13 master collections
  fetch and emit `master_guid`/`master_id`/`alter_id` — stable warehouse MERGE
  keys; renames can no longer create duplicates.
* **AlterID change detection** (`1f8d6b6`): company-wide ALTMSTID/ALTVCHID
  watermarks gate the masters and voucher phases independently — idle
  companies cost one tiny request per cycle. Watermarks advance only after
  fully successful cycles; gate-skipped cycles advance the window checkpoint
  (no false gap alerts).
* **Deleted voucher detection**: new `voucher_guid_manifest` dataset (guid,
  date, type, alter_id, is_cancelled per window) for warehouse anti-join →
  `is_deleted`/`source_status` updates. No physical deletes anywhere.
* **Voucher lifecycle columns** (`61192a7`): `is_optional`, `is_deleted`,
  `source_status` (active|cancelled|optional), `source_last_seen_at` on
  headers and flat rows.
* **Double-count fix** (`61192a7`): ledger/inventory entries now prefer
  `ALL*ENTRIES` and fall back to the plain variant — the previous
  Concat+Distinct was reference-equality (a no-op) and doubled every line on
  Tally builds returning both shapes.
* **Child record identity**: `entry_type` + per-voucher `line_index` on all
  child rows, with the documented contract that the warehouse replaces the
  whole child set per (company, voucher_guid, entry_type) — ordinals are never
  merged across edits.
* **Adaptive window sizing / large-company support** (`1f8d6b6`): a window
  that times out is split in half and retried down to single days — the
  same-oversized-window-forever livelock is gone.
* **Historical voucher extraction fix**: inherited from `main` (explicit
  collection date filter + window validation + header dedup, PRs #11/#12) and
  preserved.

### Reliability, UI, tooling

* Offline queue, retry matrix, resume-after-restart preserved; startup
  recovery extended (stale tmp, orphans with full reference set, missing
  payload flagging, stuck-upload reset, checksum verify).
* Manager: Force Full Sync button; activity line shows sync mode, status and
  sync id; existing Tally/cloud tests, pending/failed counts unchanged.
* CLI: `force-full-sync` and `capture-xml` (vouchers|masters|alterids →
  sanitized XML fixtures under ProgramData\fixtures) for the extraction
  validation gate.
* An adversarial review pass over this branch found and fixed 4 further
  defects before release (`f7c55c5`).

### Known issues / remaining work (tracked, not blockers for merge review)

1. **Cloud side must implement contract v2.1** — `heartbeat`, `errors`,
   `updates/check` endpoints and the restored `/sync` envelope fields
   (including `content_checksum`-based dedupe). Until then, monitoring calls
   fail gracefully (categorized, retried) but deliver nothing.
2. **`health` doesn't prove auth** — a wrong token passes the connection test
   and only surfaces at first upload. Needs an authenticated probe endpoint.
3. **Upload memory** — `/sync` inflates the NDJSON payload into a JSON body in
   memory; fine at the 5,000-record default, heavy at the 50,000 max. A
   streaming/gzip upload needs a server-side contract decision.
4. **Whole-window XML buffering** — extraction still DOM-parses each window;
   adaptive splitting caps the blast radius, but `XmlReader` streaming (or
   trimmed FETCH lists) is the long-term fix for very large companies.
5. **Voucher classification** still name-based (`Contains("sales")`); the
   `$$IsOrderVch`/parent-chain approach awaits the §8.4 validation gate
   fixtures before changing envelope semantics.
6. **Extraction validation gate (§8.4) not yet run** against live TallyPrime —
   `capture-xml` exists for exactly this; schema freeze should follow the
   10-voucher matrix.
7. Email alerting is configured in UI/installer but delivered via the cloud
   notification service only — no agent-side SMTP (by design; needs the cloud
   `errors` endpoint live).
8. Installer field gaps from the review (lookback/chunk/batch-size wizard
   inputs, dynel-electric / ars@dynalektric.com defaults) are NOT in this
   branch — they change installer behaviour and were deferred to a separate
   reviewable commit on request.
