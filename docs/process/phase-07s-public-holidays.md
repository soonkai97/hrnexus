# Phase 7s: Public holiday calendar

> **Status:** `Complete`: 7s-a to 7s-g are built, on the assumed answers to the counsel questions C1 to C3 and the accountant questions P1, P2 and P4 (still to be confirmed before go-live)
> **Created:** 2026-12-22 | **Updated:** 2026-12-25
> **Depends on:** Phases 7l, 7m, 7q and 8 (all merged)
> **Why now:** public holidays were never modelled (deferred by 7l, 7m, 7q and 8). A holiday inside annual leave is charged to the balance, and a holiday inside unpaid leave is deducted from pay. Both must be fixed before payroll goes live.

---

## Objectives

1. An administrator keeps the company's holiday dates, year by year, as data. No date or holiday name is a constant in code.
2. A holiday inside leave of a working-day type is not charged to any balance. Calendar-day types (maternity, paternity) are unchanged.
3. Payroll does not deduct unpaid leave for a holiday.
4. A calendar change never rewrites stored leave hours by itself. Someone sees the difference and applies it.
5. An installation with no calendar saved behaves as it does today.

---

## What happens today (read from `master` at `0545491c`)

| #   | Behaviour                                                                                                                                                                                                                                                                                                                                                                                                                                                   | Where                                                                                                                                      |
| --- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------ |
| G1  | Every working day in a request is charged, holidays included                                                                                                                                                                                                                                                                                                                                                                                                | `LeaveHoursCalculator.Calculate`; `leaveHours()` in `leave-hours.ts`                                                                       |
| G2  | Every working day of unpaid leave is deducted, holidays included                                                                                                                                                                                                                                                                                                                                                                                            | `PayrollInputBuilder.UnpaidDays`                                                                                                           |
| D1  | **Existing defect.** Balances recompute every multi-day leave from the current working week and ignore its stored `Hours`, not only leave that crosses New Year. After a company moves from Mon-Fri to Mon-Sat, a Monday to Sunday request made before the change shows 40h in the leave list and counts as 48h in the balance                                                                                                                              | `LeaveHoursCalculator.HoursInYear` (used by the balance views, the balance check and carry-over); `GetLeaveQuery` returns the stored value |
| D2  | **Fixed 22 Dec 2026, ahead of 7s-d, together with the same fault for recoveries (a full month could be charged past the basic).** A locked-month refund is valued at the average amount deducted per day and ignores that the deduction was capped at the prorated basic. July 2026, Mon-Sat company, divisor 26, basic RM2,700, unpaid all month (27 days): RM2,700 is deducted. With one day taken back, 26 days still cost RM2,700, yet RM100 is offered | `PayrollAdjustments.DueAsync`                                                                                                              |

D1 contradicts CLAUDE.md ("stored leave `Hours` stay authoritative"). It was found by reading the code; 7s-a starts with a failing test that confirms it. D2 was found the same way (by the plan reviewer); a holiday would trigger it for anyone on a full month of unpaid leave, so it was fixed before 7s-d. D1 must be fixed first: with holidays added to the current calculation, saving a calendar would silently refund leave already recorded.

---

## Assumptions about Malaysian law (to be confirmed by counsel)

Read from the Attorney General's Chambers online text of the Employment Act 1955 (Act 265) "as at 1 January 2023", which states it is not the authentic text. Later amendments were not checked. The product covers Peninsular Malaysia only.

| #   | Assumption                                                                                                                                                                                                                                                                                                    | Source                   | Effect on this plan                                                                                |
| --- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | ------------------------ | -------------------------------------------------------------------------------------------------- |
| A1  | At least 11 gazetted holidays a year, five of them fixed (National Day, Yang di-Pertuan Agong's birthday, the State Ruler's birthday or Federal Territory Day, Workers' Day, Malaysia Day), plus any day declared under s.8 of the Holidays Act 1951. The employer posts the other six before the year starts | s.60D(1), (1A)           | The calendar is company data, entered per year; ad-hoc days can be added mid-year                  |
| A2  | A holiday on a rest day, or on another holiday, moves to the next working day                                                                                                                                                                                                                                 | s.60D(1) proviso         | The administrator enters the **observed** date; the product does not work it out                   |
| A3  | A holiday during annual or sick leave is replaced by another paid holiday                                                                                                                                                                                                                                     | s.60D(1B)                | Not charging that leave day is treated as the replacement. **Counsel must confirm this is enough** |
| A4  | A monthly-rated employee has had holiday pay if the month's wages are not reduced for the holiday                                                                                                                                                                                                             | s.60D(2A)                | Approved unpaid leave does not deduct a holiday                                                    |
| A5  | Holiday pay is lost for unauthorised absence on the working day before or after                                                                                                                                                                                                                               | s.60D(2)                 | Not automated; a manual pay item                                                                   |
| A6  | Working on a holiday earns holiday pay plus two days' wages; s.60D(3) does not apply above RM4,000 a month except to the categories in the First Schedule (such as manual labour)                                                                                                                             | s.60D(3), First Schedule | Not needed while the venue is closed on holidays (O2)                                              |
| A7  | Consecutive-day leave (maternity, paternity) is not extended by a holiday inside it                                                                                                                                                                                                                           | Not stated in s.60D(1B)  | Calendar-day types ignore the calendar                                                             |

---

## Decisions made in this plan (change them here if wrong)

1. **One calendar per installation.** One company, one state. Per-location, per-state and per-person calendars, and the employee-by-employee substitution agreement of s.60D(1A), are not modelled.
2. **Entered by hand, per year.** No built-in list, no import and no "copy last year": several dates follow the lunar calendar and differ by state.
3. **A holiday is skipped exactly when the leave type counts working days** (`CountsCalendarDays = false`). No new flag on a leave type. A range with only non-working days and holidays is refused, as a weekend is today.
4. **Stored hours are authoritative.** The request records the working week, day length and holidays its hours were counted with, so a later policy or calendar change does not move them, and the number can be explained and recalculated on purpose.
5. **A calendar change is applied to existing leave only by an explicit action**, including leave already taken (a holiday declared or typed in late is still owed).
6. **Payroll reads the live calendar**, also when it looks back at locked months: a late holiday inside deducted unpaid leave is **offered** as a refund, never applied by itself.
7. **Replacement leave is out of scope.** The three cases:
   - A holiday on a rest day: covered, by entering the observed date (A2).
   - A holiday during annual or sick leave: covered, the day is not charged (A3).
   - A credit for working on a holiday, taken later: **not built**. It needs attendance (removed in Phase 7) and a new ledger of earned days, and the venue is closed on holidays (O2), so nobody earns one.
8. **Permissions:** `policy.manage` edits the calendar (no new key). `leave.manage` applies it to existing leave. Every signed-in user can read it.

---

## Design

### Data

- `HolidayCalendar`: one row per year (`Year` key, version token, audit fields), with `PublicHoliday` rows (`Date`, `Name` up to 100 characters). A saved year with no rows is different from a year never saved.
- `LeaveRequest.CountedDaysMask` and `CountedDayHours` (nullable): the day mask and day length its hours were counted with, as `PayrollRun` records them (all seven days for a calendar-day type). Set whenever `Hours` is calculated. A row without them uses today's schedule.
- `LeaveRequest.SkippedHolidays` (`date[]`, empty by default): the holidays that reduced this request's hours when they were calculated.

### API

- `GET /api/public-holidays?year=` (signed in): `{ year, saved, version, holidays: [{ date, name }] }`.
- `PUT /api/public-holidays/{year}` (`policy.manage`): replaces the year under one version token (stale = 409), like the leave-type catalogue. Dates must be in the year and unique. Audit row.

### Leave hours (both stacks)

- `Calculate` and `leaveHours()` take the holiday dates. They return the hours; the server also returns the skipped dates. `WorkSchedule` is unchanged (payroll runs store its day mask).
- The server loads the years the request spans **inside** the Serializable transaction, as it does the catalogue.
- A status-only edit keeps `Hours`, the basis and `SkippedHolidays`. Changing dates or times recalculates them.
- The leave list DTO returns `skippedHolidays` and both leave lists show them, so a shorter figure is explained.
- `UpsertLeaveCommand` decides whether a type change recounts the days by comparing schedules. It must also compare `CountsCalendarDays`: for a seven-day company the two schedules are equal but only one type skips holidays.
- `HoursInYear` uses stored `Hours` for leave inside one year. Across New Year: the start year gets `min(Hours, (its working days - its skipped holidays) x day length)`, read from the **stored** basis, and the end year gets the rest, so the two add up to `Hours` and a policy change moves neither. It needs the row, not the calendar. A row with no stored hours keeps today's fallback.
- `tests/fixtures/leave-hours.json` gets `holidays` and `holidaysInYear` sections, asserted by xUnit and vitest: holiday mid-week, single-day holiday refused, holiday on a non-working day, holiday on each side of New Year, calendar-day type ignoring holidays, and (backend only, because `leaveHoursInYear()` takes no stored values) stored hours and year shares kept after a week or day-length change.

### Existing leave after a calendar change

A pending or approved request of a working-day type is **out of step** when its `SkippedHolidays` differ from the calendar's holidays on the working days **of its stored basis**. Rows with no stored hours are left out.

- (Built in 7s-f.) `GET /api/admin/leave/holiday-differences` and `POST /api/admin/leave/apply-holidays` (both `leave.manage`), next to the other administrator leave routes. The leave page shows the count, with old and new hours per request. This also catches leave booked before next year's calendar was entered.
- New hours: stored hours minus one stored day for each new holiday, plus one for each removed, never below 0. A single-day request on a new holiday becomes 0h and keeps its record; a restored one is recalculated from its times on the stored basis.
- The apply request carries the new hours shown for each leave. If the server's figure differs (the calendar was edited in between), the whole batch is refused with 409.
- Applying follows the bulk pattern: at most 100, one save, one audit row each (old and new hours), the owner is notified without naming a sensitive type. Your own leave is refused, as for no-show.
- A removed holiday can push a balance over its limit. The preview says so; the balance shows 0 remaining.
- Carry-over already run for a past year is not run again; the administrator raises the next year's entitlement by hand. The carry-over response counts the closing year's annual leave still out of step (`outOfStep`); the app has no carry-over button yet, so nothing shows it.

### Payroll

- `PayrollRunInputs` loads the year's holidays into `MonthContext`; `UnpaidDays` skips them for working-day types. Proration (calendar days), the divisor, `PayrollCalculator` and `payroll-calculator.json` do not change.
- A single day's fraction is its stored hours over its **stored** day length. A single-day leave whose `SkippedHolidays` holds its date, while the calendar no longer does, is counted from its times on the stored basis, not from the stored 0h.
- Fixed after 7s-d: a correction was priced at the leave's average day, wrong when a salary change falls inside one unpaid leave. It is now priced date by date, so a holiday moved from one side of the change to the other is offered too. What remains: in a month that reached the cap, a leave that already has an answered correction is still priced at its average day (held to what the month is out by, but a shortfall is not offered again), and a change of dates alone is not offered.
- Fixed next: when leave in a month below the cap was cancelled and recorded again on the same dates, dismissing the refund and keeping the recovery charged those dates twice. The two are now answered together (keep both, or dismiss both; refund kept and recovery dismissed is allowed, in the person's favour), and a refund given up in an earlier run is offered again when a recovery appears for that month.
- D2 (done): for one person and month, refunds (including those already decided) are at most what the run deducted minus what the month would deduct now with the cap applied. Known gap, favouring the employee: in a month capped at its basic, when two leaves each lose a day and only one refund is offered, adding the day back to the other leave offers no recovery; recording it as a new leave works.
- A draft picks up a calendar change when recalculated. A submitted or approved run is not recalculated (the same as a late leave change).
- **Locked months:** `PayrollAdjustments.DueAsync` pins the run's divisor, working week and day length, but not the calendar. A holiday added after lock therefore appears as a refund for the preparer to keep or dismiss, and a removed one as a recovery. This follows the existing precedent for leave types; the alternative (pin the holiday dates on the run) is question P4.
- A person with unpaid leave in a year with no saved calendar gets a non-blocking `no-holiday-calendar` warning.

### Frontend

- `PublicHolidayService` (shared-lib) loads last, current and next year with the company policy, and other years when a calendar view asks.
- Both leave forms use it in the preview; both leave calendars mark holidays with their name. The form says when the chosen year has no calendar yet.
- A "Public holidays" section on the Company Policy page: year picker, date and name rows, add, remove, save, 409 handling. It hints (does not block) when a date is not a working day or a year has fewer than 11 entries. No new route.
- Cards and table, and the 1280px and 390px visual check, as for other lists.

---

## Scope

### In scope

Everything under Design, plus the D1 and D2 fixes (both done).

### Out of scope (deferred)

- Replacement-leave credits and holiday work pay (decision 7, A6): a later payroll or attendance phase.
- The unauthorised-absence forfeiture (A5), half-day holidays and half working days (s.60D(4)).
- Several calendars, per-person substitution, importing gazetted lists, Sabah and Sarawak.
- Holidays in advance-notice or maximum-length rules (both stay calendar days).

---

## Dependencies

| Dependency                                                           | Type     | Status                                      |
| -------------------------------------------------------------------- | -------- | ------------------------------------------- |
| Leave types with `CountsCalendarDays` (7q), company policy page (7m) | Code     | Done                                        |
| Payroll run and adjustments (8c)                                     | Code     | Done                                        |
| This company's holiday list for the current and next year            | Data     | **Pending** (owner)                         |
| Counsel on A1 to A7, accountant on payroll questions                 | External | **Pending** (blocks go-live, not the build) |

---

## Risks

| Risk                                                                 | Likelihood | Impact | Mitigation                                                                   |
| -------------------------------------------------------------------- | ---------- | ------ | ---------------------------------------------------------------------------- |
| Nobody enters next year's calendar and leave is charged for holidays | Med        | Med    | Form hint, payroll warning, and the out-of-step list repairs it afterwards   |
| A calendar edit silently rewrites balances                           | Low        | High   | 7s-a makes stored hours authoritative; only the explicit action changes them |
| Someone adds a false holiday to gain leave                           | Low        | Med    | Two permissions (edit and apply), own leave refused, audit rows              |
| Backend and frontend disagree                                        | Med        | Med    | One shared fixture                                                           |

---

## Implementation steps

One branch and PR each, tests first, each under 1,500 changed lines (the limit in `git-workflow.md`). Sizes are changed lines including tests.

| Step              | Content                                                                                                                             | Size       |
| ----------------- | ----------------------------------------------------------------------------------------------------------------------------------- | ---------- |
| **7s-a** `[TDD]`  | D1 alone: basis columns and migration; `HoursInYear` uses stored hours and the stored basis; CLAUDE.md corrected                    | S (~500)   |
| **7s-b** `[TDD]`  | `HolidayCalendar`, migration, `GET`/`PUT`, validation, permission, audit, integration tests (stale save, 403)                       | M (~700)   |
| **7s-c1** `[TDD]` | Server: `SkippedHolidays` column, `Calculate`, `UpsertLeaveCommand`, leave list DTO, fixture                                        | M (~800)   |
| **7s-c2** `[TDD]` | Frontend: `leaveHours()`, `PublicHolidayService`, form previews, skipped holidays on the lists                                      | M (~600)   |
| **7s-d** `[TDD]`  | Payroll: `MonthContext`, unpaid days, single-day rules, warning                                                                     | M (~700)   |
| **7s-e** `[TDD]`  | Policy page calendar section; holidays on both leave calendars                                                                      | L (~1,100) |
| **7s-f** `[TDD]`  | Out-of-step list and apply action (API and leave page), notification                                                                | L (~1,100) |
| **7s-g**          | E2E (restores the calendar it found), CLAUDE.md, ADR, the Phase 8 deferred lines and accountant questions, seven-perspective review | M (~600)   |

Order: a, b, c1, c2; d any time after b; e and f after c2; g last. Payroll must not go live before a to f are merged and the current year is entered.

---

## Validation criteria

- [x] With no calendar saved, the existing leave and payroll tests pass unchanged (apart from any that assert D1). Only signatures and setup were edited, no expected figure
- [x] A working-week change no longer changes the balance of leave already recorded
- [x] Changing the working week or day length changes neither year's share of a cross-year request
- [x] A full month of unpaid leave with a late holiday offers no refund
- [x] Annual leave across a mid-week holiday charges one day less; maternity across it does not change
- [x] A cross-year request's two year shares add up to its stored hours
- [x] Unpaid leave across a holiday deducts one day less; a holiday added after lock is offered once as a refund, and not again once answered
- [x] Saving a calendar changes no leave hours; applying does, with audit rows; own leave is refused
- [x] An employee can read the calendar and gets 403 on `PUT` and on apply
- [x] The shared fixture passes in both stacks
- [x] `dotnet test`, `npx ng test`, builds, ESLint, Prettier ratchet, `dotnet format` clean (apart from old column alignment in three files); E2E green
- [x] Multi-perspective review (`REVIEW_CHECKLIST.md`)

---

## Rollback

- **Git:** revert the sub-phase squash-merges in reverse order.
- **Data:** 7s-a adds two nullable columns, 7s-b two tables, 7s-c1 one column with an empty default; each `Down` drops them. Hours already changed by the apply action stay changed (the audit rows hold the old values).

---

## Open questions

Each has the answer the plan assumes, or the answer already given. "Blocks" names the step that should not start without it.

### Owner

| #   | Question                                                                                      | Assumed                                                | Blocks   |
| --- | --------------------------------------------------------------------------------------------- | ------------------------------------------------------ | -------- |
| O1  | Which state's holidays, which six besides the five fixed ones, and who enters them each year? | One state; an administrator                            | go-live  |
| O2  | Is the venue open on holidays, with staff rostered to work them?                              | **Answered 22 Dec 2026: no, it is closed**             | answered |
| O3  | Which weekday is the rest day, and is a holiday on the other non-working day moved too?       | The administrator decides and enters the observed date | go-live  |
| O4  | When a holiday is entered late, should leave already taken be given back?                     | Yes, by the explicit action                            | 7s-f     |
| O5  | Must a no-show on a holiday be recordable?                                                    | No: nobody is rostered (follows O2)                    | answered |

### Accountant

| #   | Question                                                                                                                                                                                    | Assumed                                                                                      | Blocks |
| --- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | -------------------------------------------------------------------------------------------- | ------ |
| P1  | A holiday inside approved unpaid leave: paid, also in long spells? When the whole month is unpaid and the deduction is already capped at the basic, does the holiday still have to be paid? | Paid (A4); a capped month stays capped                                                       | 7s-d   |
| P2  | Does the divisor of 26 stay the same in months with holidays?                                                                                                                               | Yes                                                                                          | 7s-d   |
| P3  | Holiday work pay: does it count for EPF, SOCSO and EIS?                                                                                                                                     | Not needed while the venue is closed on holidays; a one-off would be a hand-entered pay item | none   |
| P4  | A late holiday in a paid month: refund in the next run, or ignore months already locked?                                                                                                    | Offer the refund                                                                             | 7s-d   |

### Counsel

| #   | Question                                                                            | Assumed                     | Blocks  |
| --- | ----------------------------------------------------------------------------------- | --------------------------- | ------- |
| C1  | Is not charging the leave day a sufficient replacement holiday under s.60D(1B)?     | Yes                         | 7s-c1   |
| C2  | Should compassionate, hospitalisation and company-defined types also skip holidays? | Yes, every working-day type | 7s-c1   |
| C3  | Are maternity and paternity unaffected by a holiday inside them (A7)?               | Yes                         | 7s-c1   |
| C4  | Are A1, A2, A5 and A6 still the law after any amendment since 2023?                 | Yes                         | go-live |
| C5  | Is a per-employee substitution agreement (s.60D(1A)) needed?                        | No                          | go-live |

---

## Review Notes

Plan review by the opus reviewer (22 Dec 2026), read from the code; no tests run. All findings are folded into the plan above. Implementation findings are added here when the phase completes.

| Issue                                                                                                                      | Perspective | Severity | Affects Phase | Resolution                                                                  |
| -------------------------------------------------------------------------------------------------------------------------- | ----------- | -------- | ------------- | --------------------------------------------------------------------------- |
| Recalculating after a working-week or day-length change gave wrong hours (double refund or overcharge)                     | Correctness | High     | 7s-a          | Each leave row stores the basis its hours were counted with                 |
| The New Year split read today's policy, so a year's share moved while the total stayed                                     | Correctness | High     | 7s-a          | Split uses the stored basis; validation criterion added                     |
| A refund in a capped month offers money the month never lost (D2, exists today)                                            | Correctness | Medium   | D2 fix        | Fixed: refunds and recoveries held to what the month is out by              |
| Payroll reads stored hours for single-day leave, so a removed or restored holiday gave a wrong fraction                    | Correctness | Medium   | 7s-d          | Fraction over the stored day length; removed holiday counted from the times |
| The calendar could change between preview and apply                                                                        | Data        | Medium   | 7s-f          | The request carries the shown figures; a mismatch is a 409                  |
| The calendar page was ordered before the service it needs                                                                  | Planning    | Medium   | all           | Order corrected, server and frontend leave steps split                      |
| Legacy rows without hours, a frontend vector that cannot be asserted, unexplained shorter figures, carry-over before apply | Various     | Low      | 7s-a, c, f    | Addressed in Design                                                         |

### Closing review (25 Dec 2026)

Seven-perspective review of the whole phase by the opus reviewer, read from the code at `376274d0`; no tests run by the reviewer. It matched every validation criterion above except the test gate to a named test. No P1.

| Issue                                                                                                                                                                                                                                      | Perspective           | Severity | Resolution                                                                                                                                                                                                                                                                              |
| ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ | --------------------- | -------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Payroll picks the days of unpaid leave by today's working week (`PayrollInputBuilder.UnpaidDays`), balances by the week the leave was recorded with. After a change from Mon-Fri to Mon-Sat, leave recorded as 5 days can be deducted as 6 | Architecture          | P2       | Fixed after the phase: the owner chose the recorded week (25 Dec 2026). A paid month still never gets a correction from a week change alone. Known limit: a day charged through a kept recovery, not by the run itself, can be offered back if the leave is recounted by a shorter week |
| The out-of-step list loaded the whole staff record, and so decrypted IC and passport numbers, to show a name                                                                                                                               | Security, Performance | P3       | Fixed: only the staff number and name are read (`TheOutOfStepList_ReadsNoIdentityNumbers`)                                                                                                                                                                                              |
| Maternity or paternity leave marked no-show keeps its seven-day basis, so a holiday on a weekend lists it as out of step                                                                                                                   | Correctness           | P3       | Accepted: rare, and no balance or pay depends on it                                                                                                                                                                                                                                     |
| The leave page needs `leave.approve` while the update needs `leave.manage`, so someone with only the second cannot open it                                                                                                                 | Product               | Note     | As the page's other `leave.manage` actions; no change                                                                                                                                                                                                                                   |
| When the calendar cannot be loaded the leave form shows the full cost without saying so                                                                                                                                                    | Product               | Note     | The server still charges correctly; no change                                                                                                                                                                                                                                           |

The browser tests cannot use a real year, because a saved year cannot be un-saved: `public-holidays.spec.ts` runs in 2001 against the real server and empties it again.

---

## Sign-off

- [x] All validation criteria met
- [x] Review completed (all 7 perspectives)
- [x] CLAUDE.md updated (leave rules, payroll run, company policy)
