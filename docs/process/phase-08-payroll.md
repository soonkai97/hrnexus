# Phase 8: Payroll rebuild (monthly salary, statutory deductions, payslips)

> **Status:** `8a merged (#103); 8b merged (calculator, rate tables, verification, rates page); 8c detailed plan written and reviewed (waiting for the owner answers); 8d to 8f still summaries`
> **Created:** 2026-11-13 | **Updated:** 2026-11-14
> **Depends on:** Phases 7, 7j, 7i, 7l merged (all done). **All payroll screens (including the staff payslip page) are built in the single web app of Phase 7n**, not in separate admin and staff apps. **8b onward also depends on Phase 7m (company policy)** (`phase-07m-company-policy.md`): the working week, hours per day and the unpaid-leave divisor are company settings, not constants. 8a does not. Source of requirements: `HRNexus PRD v1.0`, section 5.4 (PAY-01 to PAY-10), section 6.2 (calculation order and run lifecycle), LEV-11, STF-05.
> **Environment note (13 Nov 2026):** no production deployment and no real data, so drop migrations and rate-table seeding need no backup yet. **Payroll go-live (not this phase's merge) is gated** by an accountant sign-off and a 3-month parallel run (PRD).

This phase is too large for one pass (Rule 13). It is delivered as **six sub-phases (8a to 8f)**, each one PR, each independently green. A later sub-phase starts only after the earlier one merged.

---

## Objectives

1. Pay is **monthly salary**, stored per person as an effective-dated history. Hourly pay is gone from the product (PRD non-goal).
2. A **payroll run** per month (draft, reviewed, approved, locked) calculates every payslip line by line in the PRD's fixed order, with exact decimals, and a locked run never changes.
3. EPF, SOCSO and EIS are computed from **rate tables stored as data with an effective date**, never hard-coded. **PCB (monthly tax) is entered by hand per person per month in v1** (owner decision, 14 Nov 2026); calculating it is deferred.
4. Staff read **only their own payslip** (PDF) in the staff app; salary is masked everywhere without a payroll permission.
5. Payroll locks and cash advances are folded into the run; unpaid leave and no-show flow in from the leave module.
6. Every figure on a payslip can be explained, and the rules exist as tests before the code (PRD risk control: "Payroll bug underpays staff").

---

## What exists today (verified on `master` at `e77ed4f`)

| Area                                                                         | State                                                                                                                                                                                                                                                           |
| ---------------------------------------------------------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `Role.HourlyRate`, `Role.PayType`, `RoleRate` (rate history)                 | Left from the shift-log era; **no consumer**. Hourly pay is a non-goal, so they are removed in 8a                                                                                                                                                               |
| `PayrollLock` (+ `PayrollLockGuard`, controller, admin page, `payroll.lock`) | Month locks with no payroll behind them; folded into the run in 8f                                                                                                                                                                                              |
| `CashAdvance` (+ commands, admin page, `cashadvance.manage`)                 | Records and settles advances; becomes a deduction source in 8c                                                                                                                                                                                                  |
| Leave                                                                        | Stored in **hours** (Mon-Fri, 8h/day, Phase 7l); leave whose type is flagged `DeductsPay` in the company's leave-type catalogue (Phase 7q; `unpaid` and `no-show` by default) is what reduces pay. The PRD stores days: payroll converts `hours / WorkdayHours` |
| Permissions                                                                  | `payroll.view`, `payroll.manage`, `payroll.lock`, `cashadvance.manage` exist as catalog keys; no payroll behaviour behind them                                                                                                                                  |
| Encryption                                                                   | `IFieldEncryptor` (AES-256-GCM) protects Staff PII; salary and bank details join the encrypted set                                                                                                                                                              |

---

## Decisions made in this plan (change them here if wrong)

1. **Monthly salary only.** Per-person `SalaryProfile` (effective-dated rows). A month is built from **salary segments**: each profile applies from its `EffectiveFrom` day (not from the first of the month), so a raise on the 15th changes pay from the 15th and a joiner whose first profile starts after the employment start has the uncovered days flagged. Pay frequency is stored (default monthly) but only monthly runs exist in v1.
2. **Money is `decimal` (MYR) end to end**, with the rounding rule of each scheme declared **in its rate table** (never in code, and not asserted here: the PRD only says "the rounding rule of each scheme", so each rule is confirmed by the accountant). No floating point anywhere in the calculator. The API returns money as JSON numbers (amounts with at most 2 decimals, rates with at most 4), as 8a already does; the frontend only displays and sends money and never does arithmetic on it.
3. **Rate tables are data.** `StatutoryRateTable` rows (scheme, effective-from, wage base rule, ceiling, employee rate, employer rate, band table where the scheme uses one). Seeded from the PRD figures but every row carries `Verified = false` until the accountant confirms; a payroll cannot be **approved** while any table it used is unverified (guard in 8b/8c).
4. **Calculation order is fixed** (PRD 6.2): prorated basic, unpaid-leave deduction, statutory, other deductions, rounding. Each step takes only earlier output so a payslip explains itself.
5. **Unpaid-leave deduction** = monthly basic / **divisor** x unpaid working days, capped at the prorated basic. Divisor is a company policy value, default **26** (UNCONFIRMED; printed on the payslip).
6. **Run lifecycle** exactly as the PRD table (start, edit/recalculate, submit, approve by a _different_ person, return, lock, reopen only before any bank or statutory file was exported, corrections go to the next run). Version token on the run; a stale save is refused with an error code.
7. **Single-person exception (dropped by the owner on 14 Nov 2026, see the 8c plan):** if only one user holds payroll permission the owner approves after signing in again; the run and payslip register are flagged "single-person approval" (PRD).
8. **Permissions:** `payroll.view` (see runs and salary), `payroll.manage` (prepare, edit, submit, lock), `payroll.approve` (new; approve and return), `payroll.reopen` (new; separate by PRD), `payroll.export` (new). Staff see only their own payslips through `/api/me/payslips` (authentication only, filtered by caller id).
9. **Overtime and other pay are hand-entered with a reason** (PAY-04); no automatic overtime in v1. A per-person overtime-rule field is deferred until the owner answers PRD question 3.
10. **No electronic filing.** v1 produces the bank file and statutory reports; a person submits them (PRD non-goal).
11. **Leavers and joiners** are prorated by calendar days; a deactivated person stays in that month's run until final pay is locked.
12. **Owner decisions of 14 Nov 2026 (8b):** the company has **10 or more Malaysian employees**, so the HRD Corp levy at 1% is on (still unverified, like every rate); **PCB is entered by hand** per person per month; a salary below the minimum wage is a **warning, not a block**; the first bank payment file is a **generic CSV**.

---

## Sub-phases

### 8a: Salary profile and employment details (about 1 day)

- `SalaryProfile` entity (employee, monthly basic, frequency, effective-from, bank name/account/holder, created by). Salary and bank fields encrypted at rest.
- STF-05 fields needed by payroll only: citizenship status (citizen or permanent resident; the only EPF/SOCSO class in scope), employment start date, optional end date. Job title, department, probation are deferred to the staff-profile phase.
- Admin UI on the staff detail page (visible with `payroll.view`; masked otherwise, PAY-09). API returns salary only to `payroll.view` holders.
- **Remove** `Role.HourlyRate`, `Role.PayType`, `RoleRate` and every consumer (roles page, DTOs, E2E); migration `DropRolePayFields`.
- Tests: effective-dating lookup, history is append-only, masked for users without the permission, encryption round trip.

### 8b: Statutory rate tables and the calculator (about 1.5 days)

- `StatutoryRateTable` entity and seed (EPF 11% employee, 13% employer up to RM5,000 of wages and 12% above; SOCSO category 1 0.5% / 1.75%; EIS 0.2% / 0.2%; SOCSO and EIS ceiling RM6,000 from 1 Oct 2024; HRD Corp 1% employer, informational). All `Verified = false`.
- Pure `PayrollCalculator` (no database): inputs are the person's month facts, outputs are payslip lines. **PCB is a hand-entered amount per person per month** (owner decision, 14 Nov 2026), applied as given; a system-calculated PCB is deferred.
- Tests first from hand-worked examples (EPF at and across RM5,000, SOCSO at the RM6,000 ceiling, proration for a mid-month joiner and leaver, unpaid-leave cap, deduction cap and carry-over) written with the accountant's sign-off in mind.

### 8c: Payroll run and inputs (9 to 11 days; see the 8c detailed plan below)

- `PayrollRun` (month, state, version token, preparer, approver, export status) and `PayrollRunLine` (one per person, with typed lines: basic, allowance, overtime, unpaid-leave deduction, EPF/SOCSO/EIS/PCB employee and employer, cash-advance repayment, adjustment).
- Allowances and deductions (PAY-02) as `PayItem` rows (fixed or one-off, per person), including cash-advance repayment schedule; manual overtime/other pay and the hand-entered PCB, each with a reason.
- Leave inputs (LEV-11): approved leave of every type flagged `DeductsPay` in the leave-type catalogue (Phase 7q: `unpaid` and `no-show` by default; payroll never names a type) in the month, converted from hours to days. Leave counted in calendar days (maternity, paternity) converts with the same hours-per-day; a change touching a locked month creates an **adjustment line** in the next open run.
- Lifecycle commands with guards and audit rows; "no negative net pay" check on submit; people without a bank account carry a payment method on the run.
- Tests: every row of the lifecycle table (allowed and refused), stale version token, preparer cannot approve, Serializable arbitration for two people editing one run.

### 8d: Payslip PDF and staff view (about 1.5 days)

- Payslip generation (server-side PDF) with the divisor used and a line-by-line explanation; payslip numbering `YYYYMM-<staffId>`; stored on lock, removed again on reopen.
- **Encryption (owner's decision, 4 Dec 2026):** the stored PDF is encrypted at rest like every pay figure, and the downloaded copy is also a password-protected PDF (AES-256). The password is the last 6 digits of the person's IC number (last 6 characters of the passport number when there is no IC); with neither on file the download is refused.
- Staff app page `/payslips` (own only) and admin "payslip register" (per month).
- Tests: a staff member can never fetch another person's payslip (BOLA), PDF contains the right figures.

### 8e: Exports (about 1 day, P1)

- Payroll summary CSV; statutory submission reports (EPF, SOCSO, EIS, PCB listings); bank payment file. **The bank format is an open question (PRD Q3)**; ship a generic CSV and a format interface, add the bank's layout when known. Exports are generated before lock and flip the "exported" flag that forbids reopening.
- CSV formula-injection protection on every exported text cell.

### 8f: Fold in locks and cash advances, close out (about 0.5 day)

- `PayrollLock` and its page/permission are replaced by the run's `locked` state; the `payroll.lock` key is retired (migration cleans grants). _Superseded in 8f-1: the key is kept as the run's Lock permission; see the 8f detailed plan._ Cash advances stay a page but their repayments are run inputs.
- E2E: start run, edit, submit, approve (second user), lock, staff reads the payslip, reopen refused after export.
- CLAUDE.md payroll rules, README, ADR for the money and rate-table decisions, sign-off, multi-perspective review.

**PAY-10 (year-end statement / EA form) is deferred** (P2; layout still to be confirmed).

---

## 8b detailed plan: rate tables and the calculator

> Reviewed by the opus reviewer on 14 Nov 2026 against the PRD and the 8a code; the confirmed findings are folded in below.

**What the PRD gives and does not give (checked on 14 Nov 2026).** PRD 6.2 gives the calculation order, the formulas, and one rate row per scheme: EPF 11% employee, 13% employer up to RM5,000 of wages and 12% above (citizens and permanent residents only); SOCSO category 1 0.5% / 1.75% and EIS 0.2% / 0.2%, both with a RM6,000 wage ceiling since 1 Oct 2024; HRD Corp 1% employer (compulsory with 10 or more Malaysian employees, optional 0.5% for 5 to 9); PCB "per LHDN schedule"; minimum wage RM1,700 from 1 Feb 2025. **It does not give** the EPF wage bands or rounding rule, any SOCSO or EIS band table or rounding, any PCB formula or schedule, which earnings belong in each scheme's wage base, payslip fields, or any worked example. So a calculator "right to the cent" cannot be proven from the PRD alone, and this plan does not pretend it can.

**The design that follows: separate the calculator from the tables.**

- The **calculator** is pure code that applies whatever rate tables it is handed, in the PRD's fixed order, with exact decimals. Its correctness (proration, segments, caps, order, rounding applied as declared, invariants) is provable now with tests.
- The **rate tables** are data. Whether a row matches the law is a different question only an accountant can answer, so every seeded row carries `Verified = false` and an unverified table blocks **approval** of a run (the guard is built here, used by 8c).
- A test therefore says "the calculator implements the rule declared in the table", never "this is the law".
- **The percentage seeds are placeholders, not a usable default.** The real EPF (Third Schedule), SOCSO and EIS schedules are believed to be **band tables** (EPF in steps of about RM20 up to RM5,000, contribution taken at the band's upper limit; SOCSO and EIS a fixed amount per wage band). A percentage of the exact wage will be wrong by some sen for most wages. The first question to the accountant is "band amounts or percentage?" (question 1 below); the band-table mechanism is built in 8b so the answer is a data load.

### Data model (migration `StatutoryRates`)

- **`StatutoryRateTable`**: `Id`, `Scheme` (`epf`, `socso`, `eis`, `hrd-compulsory`, `hrd-optional`, `minimum-wage`), `CitizenshipClass` (`citizen` or `permanent-resident`; **there is no "all" class**: a scheme with one rate for both has one row per class, so lookup is never ambiguous), `AgeFrom` (default 0) and `AgeTo` (nullable) on the person's age at month end (the over-60 rates are unconfirmed, PRD 6.2/6.6; until a row covers a person's age the calculator raises a blocking warning), `EffectiveFrom`, `Kind` (`percentage` or `band-table`), `WageCeiling` (nullable), `EmployeeRate`, `EmployerRate`, `EmployerRateMode` (`flat`, or `whole-wage-by-threshold` for EPF: the employer rate is chosen by whether the wage base is above `EmployerRateThreshold`, **then applied to the whole wage base** (assumed, not marginal)), `EmployerRateThreshold`, `EmployerRateAbove`, `Rounding` (`none`, `nearest-cent`, `nearest-5-sen`, `up-to-next-ringgit`; midpoint away from zero), `Amount` (for `minimum-wage`), `Active`, `Verified`, `VerifiedBy`, `VerifiedAt`, `Source`, `Note`. Unique on (`Scheme`, `CitizenshipClass`, `AgeFrom`, `EffectiveFrom`).
- **`StatutoryRateBand`** (child, `band-table` only): `WageFrom`, `WageTo` (inclusive from, exclusive to; a wage above the top band uses the top band, and a gap is a blocking warning), `EmployeeAmount`, `EmployerAmount`. When `WageCeiling` is set it is applied to the wage first, then the band is looked up.
- **Rows are immutable except `Active`, `Verified`, `VerifiedBy`, `VerifiedAt` and `Note`.** Rates, rounding, ceiling and **bands never change after insert**: a new rate (or a corrected band table) is a **new row** with a later `EffectiveFrom`, which starts unverified. So a verified row can never silently change, and any past month can be recalculated exactly.
- **How rows get in (8b):** the seed (insert-if-missing at startup, never `HasData`, so a runtime `Verified` flip cannot drift from the model snapshot) and a developer migration or script when the accountant supplies official tables. An admin screen for adding rows is deferred to 8f; 8b's page is read-only apart from "verify" and "active".
- **Lookup:** for a scheme, class and age, the row with the latest `EffectiveFrom` on or before the **first day of the month**. If a **newer row starts inside the month**, the calculator raises a blocking warning ("rate change inside the month, not supported") instead of guessing a split. A missing row for a scheme the person needs is a blocking warning, never a silent zero.
- Money is `decimal`: `numeric(18,4)` for rates, `numeric(12,2)` for amounts.

### Seed rows (all `Verified = false`, source "PRD 6.2 (13 Nov 2026)")

| Scheme               | Classes                                    | Kind       | Employee | Employer                                                                | Ceiling | Rounding (ASSUMED)                                                                 |
| -------------------- | ------------------------------------------ | ---------- | -------- | ----------------------------------------------------------------------- | ------- | ---------------------------------------------------------------------------------- |
| `epf`                | citizen, permanent-resident (one row each) | percentage | 11%      | 13% if the wage base is up to RM5,000, else 12%, on the whole wage base | none    | up to next ringgit                                                                 |
| `socso` (category 1) | both                                       | percentage | 0.5%     | 1.75%                                                                   | RM6,000 | nearest 5 sen                                                                      |
| `eis`                | both                                       | percentage | 0.2%     | 0.2%                                                                    | RM6,000 | nearest 5 sen                                                                      |
| `hrd-compulsory`     | both                                       | percentage | none     | 1%                                                                      | none    | nearest cent; `Active = true` (owner: 10 or more Malaysian employees, 14 Nov 2026) |
| `hrd-optional`       | both                                       | percentage | none     | 0.5%                                                                    | none    | nearest cent; `Active = false`                                                     |
| `minimum-wage`       | both                                       | amount     | n/a      | RM1,700 from 2025-02-01                                                 | n/a     | n/a                                                                                |

At most one `hrd-*` row may be active. The rounding column is **my assumption, not the PRD's**. The over-60 rates are not seeded, so a person over 60 gets the blocking warning until the accountant supplies them.

### The calculator (pure, no database; `PayrollCalculator` in Application)

**Input** (one person, one month):

- the month and its days; the person's **age at month end** (computed by the caller from the date of birth; the calculator never uses `Staff.Age`, which uses the clock and a 365.25-day year) and citizenship class;
- **salary segments**: `(from, to, basic)` built by the caller from the effective-dated profiles clipped to the employment start and end dates inside the month; days of employment not covered by any profile are returned as a blocking warning;
- **unpaid leave**: a list of `(date, days)` with days as an exact decimal fraction (for example 4 hours with an 8-hour day is 0.5; 3 hours is 0.375), already converted by 8c from the hours leave stores, using the policy's hours per day; and the divisor (company policy, default 26);
- **earnings** (allowances, overtime, other earnings), each with a reason and two flags saying whether it counts in the **EPF** and in the **SOCSO and EIS** wage base (basic and the unpaid-leave deduction always count; the defaults per pay-item type are data from 8c, UNCONFIRMED: EPF is believed to exclude some items that SOCSO includes);
- **other deductions** (each with a priority), the **deduction cap rate** (a parameter; stored in company policy by 8c; default 50% of gross, BELIEVED, applies to other deductions only as PRD 6.2 says, not to the statutory employee contributions);
- the resolved **rate tables** and the person's hand-entered **PCB** amount (with a reason; 0 when none is entered).

**Order, exactly as PRD 6.2** (each step uses only earlier output, so every line can be explained):

1. **Prorated basic**, per salary segment: basic x calendar days in the segment / days in the month; a full month with one segment is not prorated. Joiner, leaver, joined-and-left and a mid-month raise are all just segments. Rounded to the cent at the end of the step.
2. **Unpaid-leave deduction**: for each unpaid day, the basic **of the segment that day falls in** / divisor x days; the total is **never more than the prorated basic**. Rounded to the cent.
3. **Gross** = prorated basic + allowances + overtime + other earnings - unpaid-leave deduction (PRD formula).
4. **Statutory** per scheme, on that scheme's wage base (the sum of the earning lines whose flag is set, plus prorated basic, minus the unpaid-leave deduction), the ceiling applied first, then the rate or the band, then the scheme's rounding; employee and employer amounts are rounded separately. EPF's employer rate follows `EmployerRateMode`. The levy is added only if an `hrd-*` row is active.
5. **PCB** is the hand-entered amount, applied as given and never above what remains of net pay. There is no schedule, no formula and no tax profile in v1. If none is entered it is 0 with an **informational** note "no PCB entered" (a person below the tax threshold legitimately has none).
6. **Other deductions** last, in priority order, each limited so that their total never exceeds the cap share of gross and **net pay never goes below zero**; whatever cannot be applied is returned as **unapplied** (8c carries it to the next run).
7. **Net** = gross - employee EPF, SOCSO, EIS - PCB - applied other deductions. **Employer cost** = gross + employer EPF, SOCSO, EIS + HRD levy (PRD formula).

**Output:** typed lines (`basic`, `allowance`, `overtime`, `other-earning`, `unpaid-leave`, `epf-employee`, `epf-employer`, ..., `pcb`, `deduction`), gross, net, employer cost, the unapplied deductions, and **everything needed to reproduce the figures months later** (the divisor, the **ids of the rate rows used**, the salary profile ids and segments, the age class, and a calculator version constant; 8c adds the policy version). Plus **warnings**, each `blocking` or `informational`: no PCB entered (informational), an unverified table used, no rate row for a needed scheme or age, a rate change inside the month, no citizenship class, employment days with no salary, a band gap, a leaver whose end date is before the month, salary below the minimum-wage row (informational: question 6), unapplied deductions.

**Rules that are not negotiable:** no floating point anywhere; rounding happens only where a table says so; the calculator never reads the clock or the database; the same input always gives the same output.

### Verification guard, permission and API (built and tested here, used by 8c)

- `StatutoryRates.UnverifiedAsync(month, persons)` returns the tables a calculation would use that are not verified; 8c refuses **approve** while it is non-empty.
- **Separation of duties:** marking rates verified needs a **new permission `payroll.rates.verify`** (catalog key, label, description and the frontend `PermissionKey` union; the first administrator role gets it automatically). The preparer's `payroll.manage` is not enough, so the person who prepares payroll cannot also verify the rates that gate its approval.
- `GET /api/payroll/rates` (`payroll.view`) lists tables with bands; `POST /api/payroll/rates/{id}/verify` and `.../active` (`payroll.rates.verify`; a note is required). The verify handler changes the entity and then calls `LogAsync` **once** so both commit in one save (the audit service saves by itself); `VerifiedBy` comes from the current user, never from the request. The audit row carries no amounts.
- A small read-only **Statutory rates** page (under payroll, `payroll.view`) shows tables, bands and a Verified badge, with "Mark verified" for `payroll.rates.verify` holders.
- **8a fix folded in:** `AddSalaryProfileCommand` never passes `createdBy`, so `SalaryProfile.CreatedBy` is always null; 8c's "preparer is not the approver" needs it. Fix and test it here.

### Accountant review pack (a deliverable)

`tests/fixtures/payroll-calculator.json` holds named worked examples (inputs, rate rows, expected lines). **The expected numbers are worked out by hand, with the formula shown beside each figure in the pack, and are not generated by running the calculator**, so the calculator is checked against an independent calculation. A small script (culture-invariant formatting) renders the fixture to `docs/process/payroll-worked-examples.md` so the accountant can read each example as a table and sign it off or correct it. Corrections change the fixture and the table data; the tests then prove the calculator still follows them.

### Steps (tests first; about 2.5 days)

1. `[TDD]` **Money and rounding helper** (`MoneyRounding`): the four rules, midpoint away from zero, exactness, invariant culture. (~1 hour)
2. `[TDD]` **Rate tables:** entities, migration, insert-if-missing seed, immutability of rates and bands, effective-date lookup (boundary on the first day; a row starting inside the month; age rows; no overlap), missing-row and band-gap warnings, uniqueness. Integration test on real Postgres for the migration, the unique index and the seed. (~4 hours)
3. `[TDD]` **Calculator, step by step** from the hand-worked vectors, in PRD order: segments (full month, joiner, leaver, joined and left, mid-month raise, leap-year February, 28/30/31-day months, uncovered days), unpaid-leave deduction (normal, fractional days, capped at prorated basic, divisor from policy, basic of the segment the day falls in), gross, EPF (employer rate at RM5,000.00 and RM5,000.01 on the whole wage base; rounding up; base flags excluding an item), SOCSO and EIS (below, at and across the RM6,000 ceiling), HRD levy active (1%, owner: 10 or more employees), off, and the optional 0.5% row, band-table lookup (inclusive and exclusive edges, gap, above the top band, ceiling then band), PCB entered and not entered, other deductions (cap, priority, unapplied, net never negative). (~6 hours)
4. `[TDD]` **Invariants** over generated inputs: net and employer cost equal their formulas exactly; no earning or statutory line is negative (adjustment lines of 8c may be); a ceiling never increases a contribution; the output is identical across repeated calls and across cultures; money survives a JSON round trip. These guard structure; the hand-worked vectors are the oracle for the figures. (~1.5 hours)
5. **Verification guard, permission, API, page** (403 without the permission, the preparer cannot verify, audit without amounts, atomic save), the `CreatedBy` fix, and the read-only page and its spec. (~4 hours)
6. **Review pack renderer** and the first pack; CLAUDE.md "Payroll rules"; this plan's status. (~1.5 hours)

**Done when:** every vector passes, the invariants hold, the migration and seed run on a fresh and on an existing database, an unverified table is reported by the guard, verify needs `payroll.rates.verify`, the rates page works for `payroll.view`, and the review pack is in `docs/process/`. **Not done by 8b:** approving a real run, loading official band tables or calculating PCB, anything per person (8c).

**Risks specific to 8b**

| Risk                                                                     | Mitigation                                                                                                                                                                       |
| ------------------------------------------------------------------------ | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| A seeded rate or rounding assumption is wrong and looks authoritative    | `Verified = false` everywhere, "ASSUMED" in the seed notes, the percentage seeds called placeholders, approval blocked, the review pack, the 3-month parallel run before go-live |
| The wage base differs by scheme and item                                 | Two flags per earning line (EPF; SOCSO and EIS), covered by a test per rule; the accountant's answer changes data, not code                                                      |
| Hand-entered PCB is wrong or forgotten                                   | The amount is a visible input with a reason and an informational "no PCB entered" note; the accountant supplies it; calculating PCB (tax profile, schedule) is a later phase     |
| Money drifts through a rounding step applied twice or at the wrong point | Rounding only inside the step that declares it; invariants test exact equality; hand-worked vectors are the oracle; no float types in the calculator                             |
| A verified row is edited and the verification goes stale                 | Rates, ceiling and bands are immutable; a correction is a new unverified row                                                                                                     |
| The preparer verifies the rates that gate their own approval             | Separate `payroll.rates.verify` permission                                                                                                                                       |
| A month cannot be reproduced later                                       | Output records rate row ids, profile ids, segments, age class and a calculator version                                                                                           |

**Model split:** implementation on sonnet; an opus review of the finished PR because it fixes the money contract and the data shape that 8c to 8f build on.

### Questions for the accountant (the defaults are what the code starts with)

**Answered by the owner on 14 Nov 2026:** HRD Corp levy on at 1% (10 or more employees); PCB entered by hand; salary below the minimum wage warns but does not block; the first bank file is a generic CSV.

1. **EPF, SOCSO, EIS:** the official band amounts (EPF Third Schedule, PERKESO tables) or a percentage with rounding (the assumed placeholder)? The wage bands? The rounding rule? Over-60 rates and age-based exemptions (PRD 6.6)?
2. **EPF employer rate:** 13% or 12% decided by the wage base against RM5,000 and applied to the **whole** wage (assumed), or marginal?
3. **Wage base:** which earnings count in the EPF and which in the SOCSO and EIS (assumed: all of them, so the base is gross after the unpaid-leave deduction)?
4. **Section 24:** is the cap on other deductions 50% of wages (believed), of which base, and may fines be deducted at all?
5. **Minimum wage later:** a rise to RM2,000 from June 2027 is only a press report; add it as a `minimum-wage` row when confirmed.

---

## 8c detailed plan: the payroll run and its inputs

8b built the calculator (pure) and the rate tables; 8a stored salary. 8c is the part that turns them into a **monthly run a person can prepare, review, approve and lock**, with every figure explained. It is much bigger than the "about 2 days" in the summary above: the honest estimate is **9 to 11 days**, so it is split into steps that each leave `master` green. Nothing is paid or filed by this phase; it produces the figures and the audit trail (payslips are 8d, exports 8e). The plan was reviewed by the opus reviewer against the code on 14 Nov 2026; its findings are folded in and listed in the Review Notes.

### What a run is (data model, migration `PayrollRuns`)

- **`PayrollRun`**: one per calendar month (unique `Year, Month`). `State` (`draft`, `submitted`, `approved`, `locked`), `Version` (an EF **concurrency token**; every change to the run or its lines bumps it, so a stale edit is refused, not only a stale transition), `ExportedAt` (set by 8e; null here), and the **basis snapshot** that reproduces the figures: calculator version, divisor, hours per working day, the deduction cap rate (50%, the calculator input) and the policy version.
- **`PayrollRunActor`**: who did what and when (`Started`, `Edited`, `Submitted`, `Returned` + reason, `Approved`, `Locked`, `Reopened`), by **staff id** (never a display name: `SalaryProfile.CreatedBy` and `PayrollLock.LockedBy` hold names today, which cannot be compared reliably). Separation of duties queries this table.
- **`PayrollRunLine`**: one per person in the run. Snapshot of `StaffId` and name (a locked run never changes when a person is renamed), `Excluded` + reason, the **inputs** used (hand-entered PCB, one-off pay items) and the **results**: gross, net, employer cost, unapplied deductions, and warnings stored as **code + encrypted message** (the calculator's messages contain figures, for example the wage in `band-gap`). The line also holds its **sign-off** (`SignedOffBy` staff id, `SignedOffAt`; see "Who approves"). Money is `decimal`, **encrypted at rest** (text column, the converter `SalaryProfile` uses), so nothing is summed or sorted in SQL: totals are summed in memory.
- **`PayrollRunLineItem`**: the typed lines of one payslip (the calculator's `PayLine`: type, section, description, amount, rate row id, **source id**). Amount encrypted. This is what 8d prints and what Lock and Approve read.
- **`PayrollRunUnpaidDay`**: the unpaid-leave days each line used (date, days, leave id, the per-day deduction amount, encrypted). Needed so a later correction can be compared with what was really paid, per salary segment.
- **`PayItem`** (recurring, per person, PAY-02): an allowance or a deduction with a reason, amount (encrypted), flags for EPF and for SOCSO/EIS, a priority (deductions; **the lowest number is applied first**, the calculator sorts ascending) and a validity (`From`, optional `To`). One-off items belong to a run line.
- **`CashAdvanceRepayment`** and `CashAdvance.RepaymentPerMonth`: see "Cash advances".
- **`PayrollAdjustment`**: a proposed correction (source run, leave id, days difference, `proposed`/`kept`/`dismissed`), see "Corrections".
- **`Staff.ReportsToId`** (new, nullable, self-reference; owner, 14 Nov 2026): who a person reports to. A person cannot report to themselves, a loop (A reports to B reports to A) is refused, and a manager who is deleted is replaced by clearing the field on their reports (never cascade). The CEO has none. Edited on the staff detail page with `staff.manage`.
- The permission keys `payroll.approve`, `payroll.signoff` and `payroll.reopen` are added to `AppConstants` (the system role gets them at every start, like every key). `payroll.approve` is the head of HR's key; `payroll.signoff` is the manager's key (the administrator gives it to manager roles).
- **The calculator gets one small change** (8c-2, with tests): `DeductionInput` and `PayLine` carry an optional `SourceId`, so a line can be traced to the advance or pay item it came from. The hand-worked fixture does not change (the new field is optional).

### Where each calculator input comes from (rebuilt at every recalculation of a draft)

| Input                        | Source                                                                                                                                                                                                                                                                                                                                                                                                                                                   |
| ---------------------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Segments                     | the person's `SalaryProfile` rows (latest on or before each day), cut to the month and the employment dates; uncovered days are reported by the calculator                                                                                                                                                                                                                                                                                               |
| Age, class, employment dates | Staff DOB (decrypted in memory only), `CitizenshipStatus`, start and end date. **A missing date of birth or class is a blocking warning** (`no-date-of-birth`, `no-class`): age 0 must never fall into the 0 to 60 rate row silently                                                                                                                                                                                                                     |
| Unpaid leave days            | **approved** leave overlapping the month whose type has `DeductsPay` (the catalogue; payroll never names a type). Each leave day the type counts (working days, or every day for a calendar-day type) is a `UnpaidLeaveDay`; a single partial day is `stored hours / current hours per working day`, capped at 1 (a later policy change of the day length is accepted and documented); leave with `Hours = null` is recomputed by `LeaveHoursCalculator` |
| Leave that is not counted    | **pending** leave of a pay-deducting type deducts nothing and raises an informational warning (a no-show marked on a pending leave keeps its pending status); leave whose type was **removed from the catalogue** raises a warning instead of silently deducting nothing                                                                                                                                                                                 |
| Divisor and cap              | company policy `UnpaidLeaveDivisor` (default 26); cap 50%                                                                                                                                                                                                                                                                                                                                                                                                |
| Earnings                     | active `PayItem` allowances plus the one-off items on the line                                                                                                                                                                                                                                                                                                                                                                                           |
| Deductions                   | active `PayItem` deductions, one-off deductions and the **cash-advance repayments** (priority lowest number, so applied first)                                                                                                                                                                                                                                                                                                                           |
| PCB                          | the hand-entered amount on the line (blank = informational "no PCB entered", as 8b)                                                                                                                                                                                                                                                                                                                                                                      |
| Rates                        | every `StatutoryRateTable` row (the 8b resolver picks the row in force)                                                                                                                                                                                                                                                                                                                                                                                  |

**Unapplied deductions** (the 50% cap, or net would go below zero): shown as an informational warning on the line. Only cash advances carry over, naturally, because what was not taken stays owed; pay item and one-off deductions that did not fit are **not** carried forward in 8c (stated, not silent).

### The lifecycle (who may do it, and what refuses it)

| Action                                                                 | From                      | To          | Permission                                                                                        | Refused when                                                                                                                                                                                                                                                                                                                                                                             |
| ---------------------------------------------------------------------- | ------------------------- | ----------- | ------------------------------------------------------------------------------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Start run                                                              | none                      | `draft`     | `payroll.manage`                                                                                  | a run for that month exists; **an earlier run is not `locked`** (at most one open run, so two runs can never deduct the same advance); the month is more than one month ahead; nobody has a salary and employment in it                                                                                                                                                                  |
| Edit inputs, add one-off items, set PCB, exclude a person, recalculate | `draft`                   | `draft`     | `payroll.manage`                                                                                  | not `draft`; stale `Version`                                                                                                                                                                                                                                                                                                                                                             |
| Delete the run                                                         | `draft`                   | none        | `payroll.manage`                                                                                  | not `draft`                                                                                                                                                                                                                                                                                                                                                                              |
| Submit                                                                 | `draft`                   | `submitted` | `payroll.manage`                                                                                  | the recalculation inside the transaction shows a **blocking warning other than `unverified-rate`** on a non-excluded person; any non-excluded net pay is negative                                                                                                                                                                                                                        |
| Return                                                                 | `submitted` or `approved` | `draft`     | `payroll.approve`                                                                                 | no reason given; the run is `locked`. **Returning clears every sign-off**                                                                                                                                                                                                                                                                                                                |
| Sign off one person's line                                             | `submitted`               | `submitted` | `payroll.signoff` **and** the signer is that person's reporting manager, **or** `payroll.approve` | the signer is the line's own person; the signer started, edited or submitted the run in any round; not `submitted`; stale `Version`                                                                                                                                                                                                                                                      |
| Approve                                                                | `submitted`               | `approved`  | `payroll.approve`                                                                                 | any non-excluded line is not signed off; the approver **started, edited or submitted** the run in **any** round (compared by staff id; a Return does not wash it away) or has their **own pay line** in the run; any rate row the **frozen lines** used (their stored rate row ids) is unverified (`StatutoryRates` guard); there is **no** single-person exception (owner, 14 Nov 2026) |
| Lock                                                                   | `approved`                | `locked`    | `payroll.lock`                                                                                    | not `approved`                                                                                                                                                                                                                                                                                                                                                                           |
| Reopen                                                                 | `locked`                  | `draft`     | `payroll.reopen`                                                                                  | an export was made (`ExportedAt`, 8e); a later run exists                                                                                                                                                                                                                                                                                                                                |

- **`unverified-rate` is not a Submit blocker.** Every seeded rate row is unverified today and there is no un-verify, so blocking Submit would make the parallel run and every E2E impossible. The accountant's gate is **Approve**.
- **Submit recalculates once more inside the transaction** and stores the results: the approver sees what was calculated at that moment. After submit the inputs and results are frozen; a change means Return first.
- **Who approves (owner decisions, 14 Nov 2026): only a person's reporting manager or the head of HR; never the preparer; no single-person exception.** Each person's line is **signed off** by their reporting manager (`ReportsToId`) or by a head of HR (`payroll.approve`). Managers report upward (a department head, the CEO), so a manager's own line is signed off by **their** reporting manager or by the head of HR; the top of the chain has no manager, so only the head of HR can sign that line. The head of HR may sign any line, one by one or all remaining at once. When every non-excluded line is signed, a head of HR **approves the run** (the accountant's rate guard sits here). Nobody signs their own line, and nobody who submitted or edited the run signs or approves it. So an installation needs a preparer and a **different** head of HR; one person alone can never approve payroll. The PRD password exception and the `SinglePersonApproval` flag are dropped.
- **What a manager sees:** only the **direct reports** of the signed-in person (their lines, with amounts, because signing off means seeing them), through `GET runs/{id}/team`, which needs `payroll.signoff` and nothing else; it never returns anyone else's line (a BOLA test proves it). A person whose manager is inactive or unset falls back to the head of HR. A department head signs only their **direct** reports, not the whole subtree; a manager whose reports include another manager does not see that manager's reports.
- Every transition runs in a **Serializable** transaction and writes an audit row inside the same transaction (the existing lock commands save first and audit second; the run commands do not), saying which step, which month and who, never an amount.
- **Locking and the existing lock page.** `PayrollLockGuard` has **no callers today** (its own comment says so), so nothing is guarded yet; and the old `api/payroll-locks` POST and DELETE stay live until 8f. So: run **Lock adopts an existing lock row** for that month instead of inserting a second one; **Reopen deletes it**; and the old lock and reopen endpoints return **409 for any month that has a payroll run**. Wiring `PayrollLockGuard` into the leave and cash-advance writes is **8f**, not 8c.
- **Lock permission:** locking needs `payroll.lock` (the existing key). 8f decides whether the key is merged into `payroll.approve` or retired; until then it keeps its name and meaning.

### Cash advances

- `CashAdvance.RepaymentPerMonth` (nullable decimal; null = "everything still owed, in the next run"). The run schedules `min(remaining, per month)` per outstanding advance as a deduction line with the advance's id as its **source**.
- **What was really taken is what counts.** The calculator may apply less than scheduled (50% cap, net not below zero). **Lock writes a `CashAdvanceRepayment` from the frozen line items' applied amount**, never from the schedule. An advance is `settled` exactly when its repayments reach its amount (the status follows the repayments, it is not set by hand). **Reopen deletes that run's repayments** and recomputes the status.
- **Guards on the old actions:** the manual settle / reopen toggle and delete are **refused once an advance has a repayment or appears in a run that is not a draft**; before that they work as today. Nothing moves money.

### Corrections to a locked month (adjustments)

A change after lock (a leave approved late, a leave withdrawn) never touches the locked run. When a run is started (and again at every recalculation of the draft) each earlier locked run's stored `PayrollRunUnpaidDay` rows are compared, per person and per leave, with what the leave module says now; the difference becomes a **`PayrollAdjustment` proposal** in the draft. The preparer (`payroll.manage`) **keeps or dismisses** it, and the decision is the ledger: the difference offered is always `days now unpaid - (days the run deducted + signed days of adjustments already kept or dismissed for that leave)`, so nothing is offered twice and a later change to the same leave offers only the new difference. A kept adjustment is a line on that person's pay: a **positive earning** "Adjustment (refund of N days, month year)" or a **positive deduction** "Adjustment (recovery of N days, month year)" (the calculator rejects negative amounts). A run cannot be submitted while a proposal is undecided, and a decision can be changed while the run is a draft.

Valuing: a refund uses what the locked run really deducted per day for that leave (stored amount over stored days); a recovery uses what a day of that month costs now (the salary in force that day) with the **divisor the locked run used**, so a change of company policy alone never invents money. As built (8c-7): the lookback is 12 locked months (`AppConstants.Payroll.AdjustmentLookbackMonths`); a person left out of the locked run, or not paid by the draft, is not offered one; a refund counts toward no EPF, SOCSO or EIS; a recovery the 50% cap cannot take is shown as an unapplied deduction and is not carried forward. The last three are assumptions for the accountant.

### People in a run, and deleting people

- A run includes everyone whose employment overlaps the month and who has a salary profile covering at least one day of it, including people who left that month or are now inactive. People without a salary are listed as "not in the run: no salary set".
- **A person who appears in any payroll run cannot be deleted** (409 with a clear message): deleting hard-deletes their leave and cash advances today, which would break repayment history and make a later adjustment pass propose a refund. Deactivate them instead. (Wider retention rules belong to the privacy work.)

### API (under `/api/payroll`, `payroll.view` to read, the permissions above to change)

`GET runs`, `GET runs/{id}` (lines and items), `POST runs {year, month}`, `DELETE runs/{id}`, `POST runs/{id}/recalculate`, `PUT runs/{id}/lines/{employeeId}` (PCB, one-off items, exclude), `POST runs/{id}/submit | return | approve | lock | reopen`, `POST runs/{id}/lines/{employeeId}/signoff`, `POST runs/{id}/signoff-all` (`payroll.approve`), `GET runs/{id}/team` (`payroll.signoff`), `PUT /api/staff/{id}/reports-to` (`staff.manage`), `POST runs/{id}/adjustments/{id}/keep | dismiss`; `GET/POST/DELETE /api/staff/{id}/pay-items` (`payroll.view` / `payroll.manage`); `PUT /api/cash-advances/{id}/repayment`. Errors: 400 validation, 403, 404, 409 stale version, wrong state or a guard. **Money crosses the API as numbers with at most two decimals and only to `payroll.view` holders**; no amount appears in logs, audit rows, warning codes or error bodies.

### Frontend (the single web app, the 7r card/table pattern)

A **Payroll Runs** page (list of months with state, people, total gross and net), the **run detail** (a person per row or card: gross, net, warnings, excluded; a panel for one person's PCB and one-off items; a state banner and only the actions the signed-in person may take; the adjustments to keep or dismiss), **pay items** on the staff detail page, the repayment field on Cash Advances, the **Reports to** field on the staff detail page, and a **My team's pay** view for managers (their direct reports' lines with a sign-off button on each).

### Steps (tests first; about 9 to 11 days)

1. **8c-1 Domain and persistence (1 day).** The `PayrollRun` state machine as a pure aggregate (every row of the lifecycle table, allowed and refused), actors, lines, items, unpaid days, pay items, repayments, encryption converters, migration, permission keys, `Staff.ReportsToId` (with the loop check), the line sign-off columns, the calculator's optional `SourceId`.
2. **8c-2 Input gathering and the run calculator (1.5 days).** `PayrollRunInputs` builds each person's `PayrollInput` (the table above); `RunCalculator` runs the 8b calculator per person. Tests: unpaid leave conversion (partial day, calendar-day type, month edges, pending ignored, removed type, null hours), segments, joiners and leavers, missing DOB/class, pay items and repayments in order, an excluded person, unapplied deductions.
3. **8c-3 Lifecycle commands (1.5 days).** Start, edit, recalculate, submit, return, sign off (reporting manager or head of HR, never own line), approve (all lines signed, rate guard on frozen lines, separation of duties, no exception), return clears sign-offs, lock (adopt lock row, repayments from applied amounts), reopen, delete; the 409s on the old lock endpoints, the cash-advance guards and the delete-staff guard. Integration tests (Postgres): two people editing one run, two runs, every guard.
4. **8c-4 API and security tests (1 day).** Controllers, a 403 for each missing permission, a manager sees only their direct reports and signs only them (BOLA tests), no amounts in audit rows, errors or warning codes, encryption round trip in a real database.
5. **8c-5 Pay items, the repayment field and Reports to (1 day).** Reports to: command, loop and self checks, clearing on delete, staff detail field.
6. **8c-6 Frontend (2.5 to 3 days).** Pages (including My team's pay and sign-off), services, specs, screenshots at 1280 and 390 px, and E2E: start, edit, submit, return, and **approve refused while a rate is unverified**. The approve, lock and reopen path is proven in Application and Integration tests on throwaway databases with verified rate rows (verifying a rate on the shared Docker database cannot be undone).
7. **8c-7 Adjustments and review (1 day).** As above, then the multi-perspective review and the CLAUDE.md payroll-run section.

### Questions for the owner and the accountant (the defaults are what the code starts with)

1. **Approval:** ANSWERED (owner, 14 Nov 2026): only the reporting manager or the head of HR may approve, and managers report to higher people (department head, CEO). Built as line sign-off by the reporting manager or the head of HR, then run approval by the head of HR; no single-person exception. Assumed, change if wrong: a manager signs their **direct** reports only; the head of HR can sign anyone; the CEO's line is signed by the head of HR.
2. **Cash advances:** deduct everything still owed in the next run (assumed default) or a fixed amount per month? The field exists either way.
3. **Late leave changes** after a month is locked: propose adjustment lines in the next run (assumed), or ignore them in v1?
4. **No-show leave:** it deducts only when approved (assumed); should a no-show marked on a still-pending leave also deduct?
5. **Who is in a run:** everyone whose employment overlaps the month and who has a salary profile, including leavers and inactive people (assumed).
6. **Earnings that count for EPF and SOCSO/EIS** (8b question 3): each pay item has both flags; the default is "counts for both" until the accountant answers.
7. **Bank details:** a person with no bank account is paid another way; should the run record the method? (Assumed: not in 8c; the 8e bank file lists only people with an account.)

### Review Notes (opus review, 14 Nov 2026; all verified against the code)

| Issue                                                                                                                                                           | Severity | Resolution in this plan                                                                                                                      |
| --------------------------------------------------------------------------------------------------------------------------------------------------------------- | -------- | -------------------------------------------------------------------------------------------------------------------------------------------- |
| Submit blocked by `unverified-rate` (every seeded row is unverified, no un-verify exists)                                                                       | High     | Not a Submit blocker; Approve is the gate; E2E stops before approve                                                                          |
| Lock cannot tell what an advance repayment really took (50% cap, net floor) and the manual settle/delete stay live                                              | High     | `SourceId` on lines; repayments from applied amounts; status follows repayments; settle and delete refused once repaid or in a non-draft run |
| Two runs open at once deduct the same advance                                                                                                                   | High     | Start refused unless every earlier run is locked                                                                                             |
| "Existing guards keep working" is false: `PayrollLockGuard` has no callers; old lock endpoints stay live                                                        | High     | Corrected; Lock adopts an existing row; old endpoints 409 for a month with a run; guard wiring is 8f                                         |
| Separation of duties by names, editors can approve, own line, password re-entry outside lockout                                                                 | Med      | Staff-id actors table; submitter and editors refused; own-line rule and owner question; lockout counter                                      |
| Inputs wrong without a warning (missing DOB, pending no-show, changed day length, removed type, null hours)                                                     | Med      | Blocking and informational warnings and rules in the input table                                                                             |
| Adjustments cannot work (no stored per-day data, segments, repeats, negative amounts)                                                                           | Med      | `PayrollRunUnpaidDay`, `PayrollAdjustment`, positive earning or deduction                                                                    |
| Deleting a person destroys leave and advances a run depends on                                                                                                  | Med      | A person in a run cannot be deleted                                                                                                          |
| Warning messages contain figures; unapplied deductions unspecified; approve re-resolves live rates                                                              | Med/Low  | Encrypted messages with codes; stated; rate ids from frozen lines                                                                            |
| Lock permission contradiction, cap source, keys in code not migration, no way back from approved, priority order, version as a concurrency token, 8c-6 estimate | Low      | Resolved above; estimate now 9 to 11 days                                                                                                    |

### 8c-1 built (15 Nov 2026) and its opus review

Built: the `PayrollRun` aggregate (state machine, line sign-off, actors, Version token), run lines, items, unpaid days, warnings, pay items, cash advance repayments, `Staff.ReportsToId` with `ReportingLine.WouldLoop`, the three permission keys, `SourceId` on calculator lines, migration `PayrollRuns`. The review found, and 8c-1 fixed:

| Finding                                                                                               | Severity | Resolution                                                                    |
| ----------------------------------------------------------------------------------------------------- | -------- | ----------------------------------------------------------------------------- |
| A preparer who edited in an earlier round could sign off or approve after a Return                    | High     | Started, edited and submitted count in every round (owner: "never")           |
| Changing the PCB or the exclusion left the old figures marked calculated, so Submit could freeze them | High     | A change resets `Calculated`; Submit needs a fresh calculation                |
| Approver with their own line in the run                                                               | Med      | Refused in the aggregate; the run then needs another `payroll.approve` holder |
| Deleting a manager left their reports pointing at a soft-deleted row                                  | Med      | `DeleteStaffCommand` clears the reports' `ReportsToId`                        |
| Reasons longer than the column, `AddLine` recorded no editor, repayment amounts in plaintext          | Low      | Length checks, `AddLine` records the editor, repayment amount encrypted       |

**Must-haves for 8c-3 (the review's open items, not optional):** (1) `DeleteCashAdvanceCommand` and `DeleteStaffCommand` hard-delete cash advances; once Lock writes a repayment the foreign key (Restrict) would make them a 500, so both must refuse with a clean 409 first (the guards already planned in "Cash advances" and "People in a run"); (2) setting a reporting manager runs under a Serializable transaction (two concurrent changes can each pass the loop check) and checks the manager exists and is active; (3) the sign-off command checks that the signer is the person's reporting manager or holds `payroll.approve`.

### 8c-2 built (15 Nov 2026) and its opus review

Built: `PayrollInputBuilder` (one person's calculator input for a month, pure), `PayrollRunCalculator` (input, calculator, warnings and per-day unpaid cost), `PayrollRunInputs` (the loader: who is in the run and what is known about each person), `AppConstants.Payroll.DeductionCapRate`. The review found, and 8c-2 fixed:

| Finding                                                                                                                        | Severity | Resolution                                                                                                  |
| ------------------------------------------------------------------------------------------------------------------------------ | -------- | ----------------------------------------------------------------------------------------------------------- |
| A deactivated person with no employment end date was paid a full month in every later run                                      | High     | Listed in "not in the run" (set the end date); an account with no dates and no salary is not listed at all  |
| A person deleted after working part of the month vanished from the run and the list                                            | Med      | Listed as "deleted" with the reason                                                                         |
| Equal-priority deductions depended on database row order; a pay item could tie with the advances                               | Med      | Fixed order (advances by date then id, items by priority, date, id); pay item priority limited to 0 to 1000 |
| Stored per-day unpaid amounts could total more than was deducted (cap case, rounding)                                          | Med      | Days are priced in proportion and add up to the deduction exactly                                           |
| Legacy half-day with no stored hours charged as a full day; two leaves on one date charged twice; missing start date unflagged | Low      | Hours from the times; one day at most per date with a note; `no-employment-start` note                      |
| The loader decrypted IC, passport and phone for everyone                                                                       | Low      | Reads only the columns payroll needs                                                                        |

**Must-haves for 8c-3/8c-4:** (1) a calculator or builder warning's message can contain figures (a wage, an amount), so only warning **codes** may appear in a Submit 409 body, a log or an audit row; (2) the pay item endpoints (8c-5) rely on the domain's priority range, not their own; (3) "not in the run" is shown on the run page, and an inactive person with no end date is the usual reason to look at it.

### 8c-3 built (15 Nov 2026) and its opus review

Built: the lifecycle commands (start, edit a line, recalculate, delete, submit, return, sign off, sign off all, approve, lock, reopen) in `Application/Payroll/Commands/Run`, each in a Serializable transaction with a version check and an audit row that names no figures; `ForbiddenException` (403); the guards on settling or deleting a cash advance, deleting a person, and locking or reopening a month by hand. The review found, and 8c-3 fixed:

| Finding                                                                                                                                                            | Severity | Resolution                                                                                                                                            |
| ------------------------------------------------------------------------------------------------------------------------------------------------------------------ | -------- | ----------------------------------------------------------------------------------------------------------------------------------------------------- |
| Start only looked at earlier months, so a later draft and an earlier run could both deduct the same advance                                                        | High     | Start is refused while **any** run is not locked                                                                                                      |
| Reopen was allowed with a later draft run open, so two runs could again deduct the same advance                                                                    | High     | Reopen is refused while any later run exists; Lock also refuses to repay an advance more than was lent                                                |
| Sign-off had no version check (a manager could sign figures changed after they looked)                                                                             | Med      | Sign off and sign off all take the expected version                                                                                                   |
| A locked run could be reopened and then deleted, erasing a paid month                                                                                              | Med      | A run that was returned or reopened cannot be deleted                                                                                                 |
| Lock, reopen and the prepare commands did not check the permission themselves                                                                                      | Med      | Each re-checks its key (payroll.lock, payroll.reopen, payroll.manage)                                                                                 |
| Race between a manual advance delete or settle and a submit                                                                                                        | Med      | Guard and write run in one Serializable transaction; Lock refuses an advance that was deleted or settled by hand, or a pay item that no longer exists |
| Start disguised any database error as "already exists"; sign off all on a non-submitted run returned 0; the advance guard counted left-out people and had no index | Low      | Fixed (retry handles the race, 409 for the wrong state, `!Excluded`, index on `SourceId`)                                                             |

**Accepted:** a retry after a commit whose acknowledgement was lost reports the second attempt as "already exists" or "only an approved run can be locked" although the first succeeded; the message tells the user to refresh.

**Must-haves for 8c-4/8c-5:** (1) the API builds `PayrollActor` only from the signed-in user (`ICurrentUserService`), refuses a missing user id, and never takes it from a request body; (2) the pay item delete (8c-5) must be refused while any run past draft names the item, as the advance delete is; (3) the reporting-manager command (8c-5) runs under Serializable and checks the manager exists and is active.

### 8c-4 built (15 Nov 2026) and its opus review

**Built:** the HTTP surface (`/api/payroll/runs`: list, detail, a manager's team view, and each lifecycle step behind its own permission; sign-off accepts `payroll.signoff` or `payroll.approve`; a policy can name several keys joined by `|`). The review found no high issue; fixed: the three read endpoints re-check the permission in the database (the policy cache can lag a few minutes behind a deactivation or role change); sign-off decides who may sign before it reveals whether the person is on the payroll; an unknown person is a 404; the draft's "not in the run" list is only worked out with `?notInRun=true`; the audit and no-amounts tests are stricter (any figure of the run, not just salaries). **Still open (platform-wide, not payroll-only):** deactivating, deleting or changing the roles of a person does not invalidate their cached permissions for up to five minutes on every other endpoint; the run list is unpaged (it grows by headcount a year, so keep totals on the run when it matters).

**Must-haves for 8c-5 (the reports-to editor):** changing who reports to whom decides who may read and sign whose pay, so it needs `staff.manage`, is written to the audit trail, refuses loops, and a person must not be able to make themselves anyone's manager through it unless they also hold `staff.manage`.

### 8c-5 built (15 Nov 2026) and its opus review

**Built:** recurring pay items per person (`GET/POST /api/staff/{id}/pay-items`, `PUT .../pay-items/{item}/end`, `DELETE`), the monthly repayment of a cash advance (`PUT /api/cash-advances/{id}/repayment`, and the list now shows the schedule, what was repaid and what remains), and the reporting-line editor (`PUT /api/staff/{id}/reports-to`; the staff list shows each person's manager). Each is behind its own permission, re-checked in the command, and audited without amounts or reasons. The review found no high issue; fixed:

| Finding                                                                                                                                      | Severity | Resolution                                                                                                                                                                                                                          |
| -------------------------------------------------------------------------------------------------------------------------------------------- | -------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Someone with `staff.manage` and `payroll.signoff` could make themselves everyone's manager and read and sign their pay through the team view | Med      | Only a head of HR (`payroll.approve`) may place themselves in the line (as manager or by choosing their own manager); a person whose pay is in a submitted or approved run keeps their reviewer until the run is returned or locked |
| A pay item dated into an already frozen month claimed to apply to a month that never paid it (add, or extending the end date)                | Med      | An item cannot start in or before a month a submitted or locked run covers for that person, nor be extended over such a month; adding is now one Serializable transaction with its audit row                                        |
| `Remaining` showed the full amount for an advance settled by hand                                                                            | Med-low  | Zero when settled                                                                                                                                                                                                                   |
| Audit of the reporting line did not say who the previous manager was                                                                         | Low      | `ALICE: OLD -> NEW`                                                                                                                                                                                                                 |

**Accepted:** (1) the cash advance list shows what was repaid and what remains to anyone with `cashadvance.manage`, who can infer from a repayment below the schedule that the 50% cap applied; it is the information a cash advance page needs, and the owner can restrict it to `payroll.view` holders later. (2) A deduction that took nothing (squeezed out by the cap) leaves no payslip line, so it does not count as "used" and could be deleted after the fact; the run's `deductions-unapplied` warning then names an input that is gone. (3) Deleting a person clears their reports' manager without a separate audit row (the deletion is the event).

### 8c-6 built (15 Nov 2026) and its opus review

**Built:** the payroll run screens: **Payroll Runs** (list, start a month), the run page (banner by state, totals, one person's payslip with PCB and "leave out", not-in-run list, history, return dialog), **My team's pay** for a reporting manager, **Pay items** and **Reports to** on the staff Pay and Profile tabs, and the repayment schedule on **Cash Advances**. Table by default, cards one click away; checked by looking at 1280 and 390 px. E2E (`tests/e2e/admin/payroll-run.spec.ts`, 7 tests) is **draft-only**: submit, return and approve would leave an undeletable open run in the shared Docker database and block the next real month, so they are covered by the Application and Postgres HTTP tests. The suite removes the people and roles it creates.

**Frontend follows the IMS pattern** (`docs/architecture/frontend.md` in the IMS repo, section 2): pages never call the API. `PayrollRunStore`, `PayItemStore`, `CashAdvanceStore` and the new `StaffStore.setReportsTo` / `findPeople` hold the signals and run the actions; an action returns an observable that emits once on success and completes empty on a refusal (the reason is already shown). Reads keep the latest answer only. **The server decides who may do what**: the run detail carries `allowedActions` and each line `canSignOff` (`PayrollRunActions`, using the same rules the commands enforce), and the page draws only those buttons. No NgRx. **Gap to IMS:** `QueryLoader` / `ApiCommand` / `createPageState` are not built yet (Phase 7g); the stores here are written so those helpers can replace the hand-written loading and busy signals.

Opus review of the screens, all fixed:

| Finding                                                                                                                                                                 | Severity | Resolution                                                                                      |
| ----------------------------------------------------------------------------------------------------------------------------------------------------------------------- | -------- | ----------------------------------------------------------------------------------------------- |
| Lock and reopen did not check the run version, so a stale page could lock figures nobody on it saw                                                                      | Med      | Both send `expectedVersion`; a stale page is refused (409)                                      |
| Deleting a draft showed a false "not found" after "deleted"                                                                                                             | Low      | The store forgets the run and does not read it again                                            |
| "My team's pay": a slow answer for a tab already left could show one month under another's tab, and sign-off would act on it; badges stayed stale after a sign-off      | Med      | Answers for a tab the manager left are dropped; the view is cleared on a switch; badges refresh |
| The run page offered sign-off and approve to people the server always refuses (a preparer, a manager on someone else's line, an approver with their own pay in the run) | Low-med  | The server sends `allowedActions` and `canSignOff`; the page re-decides nothing                 |
| The E2E suite left active accounts with a known password and roles behind                                                                                               | Low      | Removed in `afterAll`                                                                           |
| The team-runs query loaded every non-draft run with all its lines (decrypting money) and kept twelve                                                                    | Low      | The twelve months are chosen in SQL first                                                       |

Also fixed from the minor list: "Sign off all" says how many lines it signed, the open person dialog follows the latest read after a refusal, cash advance amounts use `rm()`, a missing manager name no longer shows a GUID.

**Accepted:** a head of HR who holds `payroll.approve` without `payroll.view` cannot open the run page (give approvers both when roles are set up); the staff list, shell and other older pages still call services directly (they predate the store rule and move with Phase 7g).

### 8c-7 built (4 Dec 2026) and its opus review

**Built:** adjustments for late leave changes (see "Corrections to a locked month"): `PayrollAdjustment` (owned by the draft run, amount encrypted, migration `PayrollAdjustments`, which also adds `PayrollRuns.WorkingDaysMask`), `PayrollAdjustments.DueAsync` (the comparison), `DecidePayrollAdjustmentCommand` and `POST runs/{id}/adjustments/{adjId}/keep | dismiss`, an `adjustments` list on the run detail, and an "Adjustments for earlier months" panel on the run page. A refund is an earning line, a recovery a deduction line that names the adjustment as its source (lock ignores it when it works out cash advance repayments).

Opus review, all four must-fix findings fixed with a failing test first:

| Finding                                                                                                                     | Severity | Resolution                                                                                                                                                                                                     |
| --------------------------------------------------------------------------------------------------------------------------- | -------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| A kept adjustment for someone later left out of the draft read as settled but was never paid, so it was never offered again | High     | Leaving a person out deletes every adjustment of theirs in the draft; the difference comes back in the next run                                                                                                |
| A recovery the 50% cap only partly took was recorded as fully recovered                                                     | High     | Lock records what each kept recovery really took (`AppliedAmount`); only that share counts as settled and the rest is offered again                                                                            |
| A dismissed refund counted as days given back, so the same day could be charged twice if the leave changed back             | High     | The ledger keeps "charged" (deducted plus kept) apart from "answered" (plus dismissed): nothing is offered when the leave agrees with what was answered, otherwise the offer is measured from what was charged |
| A change of working week or day length created corrections for 12 months                                                    | Med      | The run stores its working week (`WorkingDaysMask`) and day length; the old month is compared under them. Runs made before this have no mask and use today's week                                              |
| The server still offered `submit` while an adjustment waited                                                                | Low      | `PayrollRunActions` leaves `submit` out while any adjustment is `proposed`                                                                                                                                     |

**Accepted, for the accountant or a later step:**

- A change to **which leave types cost pay** (the catalogue's `DeductsPay`) is not pinned: it can offer corrections for past months. The preparer dismisses them.
- A recovery is valued without the original month's cap (a person already deducted a whole basic can be offered more); a refund counts toward no EPF, SOCSO or EIS; both are assumptions to confirm.
- `DueAsync` reads each of up to 12 locked months inside the Serializable transaction (Start, Recalculate, Submit, leave-out). Loading the 12 months' leave and salaries once is a later optimisation if retries show up.
- Submitting can find a proposal the page has not shown yet; the run is refused with a message that says to recalculate.
- Not covered by E2E: a locked month needs verified rate rows, which cannot be undone on the shared Docker database; the adjustment paths are proven in the Application suite (21 tests) and on Postgres.

### 8d built (4 Dec 2026) and its opus review

**Built:** `Payslip` (one per paid person, made when the run locks in the same Serializable transaction, removed on reopen; the PDF is encrypted at rest; migration `Payslips`), `PayslipBuilder` (frozen figures to a document), `IPayslipRenderer` with `PdfSharpPayslipRenderer` (A4, divisor and unpaid days explained, AES-256 password copy), `GET /api/payslips/mine | register | {id}/file`, shared-lib `PayslipService` / `PayslipStore` / `FileSaverService`, the pages `/payslips` and `/payslip-register`, `fonts-liberation` in the API image and the CI `api` job, and a Dependabot ignore for PDFsharp 6.3 and later (AGPL).

Opus review, fixed with a failing test first unless noted:

| Finding                                                                                                                                    | Severity  | Resolution                                                                                                                                                                               |
| ------------------------------------------------------------------------------------------------------------------------------------------ | --------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| A reopened and relocked month could give the same payslip number different figures after a person had already downloaded it                | Important | The owner's first download marks the run exported (the 8e flag), so it cannot be reopened; payroll staff checking a file does not count. Corrections go through next month's adjustments |
| A host without the font failed downloads as well as locks (the singleton's constructor registered the font, and the error showed to staff) | Important | The font is registered only when a payslip is drawn; `Protect` works on bytes                                                                                                            |
| A 300-character description printed over its amount                                                                                        | Important | Descriptions are cut with "..." to the width left beside the amount (a renderer test)                                                                                                    |
| The last 6 IC digits are a small key space (about 700 thousand), so they stop casual opening, not a determined attacker                    | Important | Accepted and written down: it protects a file in Downloads, a forwarded email or a shared device. The real controls are the owner check, `payroll.view` and encryption at rest           |
| A test claimed to prove the PDF does not recalculate but nothing changed between approve and lock; lock atomicity was untested             | Rule 9    | Added: a raise after approval does not reach the payslip; a renderer that throws leaves the run approved with no lock row and no payslips                                                |
| The object URL was released straight after the click, which can leave a blank tab on iOS                                                   | Nit       | Released a second later                                                                                                                                                                  |

**Accepted, for the owner or a later step:**

- **Non-Latin names** (for example Chinese characters) print as empty boxes: Liberation Sans has none. Names are stored as typed, so this needs a second font if staff records hold them.
- **Rendering inside the lock transaction.** Locking draws N PDFs inside the Serializable transaction (and again on a retry), and reopen loads each stored PDF only to delete it. Fine for tens of staff; at hundreds, draw before the transaction and delete by key.
- **Response time** differs a little between someone else's real payslip id and a made-up one (extra permission queries). Ids are random and only the register lists them, so this is not exploitable in practice.
- **PDFsharp stays on 6.2.4** (last MIT release). Moving to 6.3 or later is a licence decision for the owner (AGPL source disclosure, or a paid licence).
- The PDF layout was checked by reading its text back, not by eye (a screenshot check was blocked): look at one real payslip after the first lock.

---

### 8e built (5 Dec 2026) and its opus review

**Built:** `payroll.export`; `ExportPayrollRunCommand` (summary, bank, EPF, SOCSO, EIS, PCB from a locked run), `CsvWriter` (formula-safe text, fixed-format money), `IBankFileFormat` with the generic CSV, `GET /api/payroll/runs/{id}/exports/{kind}`, the `export` action, `PayrollRunStore.exportFile`, the "Files" strip on the run page, and `blobErrorAsJson` (also used by `PayslipService`).

Opus review, each fixed with a failing test first unless noted:

| Finding                                                                                                                                                             | Severity  | Resolution                                                                                                                                                                  |
| ------------------------------------------------------------------------------------------------------------------------------------------------------------------- | --------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| A raise (entered through a form that opens with empty bank fields) is the latest salary row and has no account, so the person silently dropped out of the bank file | Important | The account is the latest row on or before month end that names one. Tests: a raise keeps the person; a newer account replaces the older; a row after the month is not used |
| The exported mark was saved on its own and the audit row after it, so a failing audit left a frozen month with no record and no file                                | Important | The mark and the audit row are saved together before the file is returned. Test: a failing audit store leaves the run unfrozen                                              |
| Excel turns an all-digit account number into a number (leading zeros lost) if someone re-saves the bank file                                                        | Important | Accepted and written down: the page hint and the accountant questions say to upload the file as downloaded. A bank-specific format can fix the layout                       |
| Whole salary rows were decrypted to read three bank fields                                                                                                          | Nit       | Only the bank columns are selected                                                                                                                                          |
| The "left out" test could pass even if the filter were deleted (the person had nothing to list anyway)                                                              | Rule 9    | The person now has an account and a PCB, and a twin case proves he is in every file when not left out                                                                       |
| The `payroll.reopen` description and the reopen error still said "a bank file" only                                                                                 | Nit       | Both now name the statutory listings too                                                                                                                                    |

**Accepted, for the owner or a later step:** the statutory listings are generic and not the official upload layouts (questions file, 6a); a deliberately cleared bank account cannot be expressed in an append-only salary history, so a person who closes their account must be given a new row with the new account; two first exports at once give one of them a harmless 409; the run page layout was not checked by eye.

---

## 8e detailed plan: exports (5 Dec 2026)

The scope line above says exports are generated "before lock". The code says otherwise: `PayrollRun.MarkExported` and the reopen guard exist only for a **locked** run, and 8d already uses them. **Decision: exports are made from a locked run only.** The run is final, so the file always matches the payslips, and "reopen only before a bank or statutory file was exported" has one meaning.

**Permission.** New key `payroll.export` (Finance group), separate from `payroll.view` and `payroll.manage`. It is re-checked in the database (`PayrollAccess`), not read from the cached token. The administrator role receives it at the next start like every catalog key; other roles get it by a grant after deploy.

**Four kinds of file, one route each** (`GET /api/payroll/runs/{id}/exports/{route}`, route as in the table, `payroll.export`, locked run only, else 409; `Cache-Control: no-store`; UTF-8 CSV with a byte-order mark so Excel reads names correctly):

| File              | Route                 | Columns                                                                                        | Marks the run exported |
| ----------------- | --------------------- | ---------------------------------------------------------------------------------------------- | ---------------------- |
| Payroll summary   | `summary`             | Staff ID, name, gross, each deduction group, net, employer cost, bank account on file (yes/no) | No (an internal view)  |
| Bank payment file | `bank?format=`        | Staff ID, beneficiary, bank, account number, amount (net), reference `Salary YYYY-MM`          | **Yes**                |
| Statutory listing | `epf`, `socso`, `eis` | Staff ID, name, IC (else passport), gross pay for reference, employee amount, employer amount  | **Yes**                |
| PCB listing       | `pcb`                 | Staff ID, name, IC (else passport), PCB amount                                                 | **Yes**                |

- **Who is in a file:** people in the run who were not left out; statutory and PCB listings skip people whose amount is zero. The bank file lists only people with net pay above zero **and** an account: the latest salary row on or before the month end that names one (a raise is entered without bank fields, so a blank account means "not entered again", not "no account"); the others are counted in the `X-Rows-Omitted` header (the page tells the user) and shown as "no" in the summary. A person with no account is paid another way (PRD Q7).
- **Bank format.** `IBankFileFormat` (key, file suffix, `Build(rows)`), one implementation `generic`, chosen by `?format=` (unknown key is a 400). A bank's own layout (PRD Q3) is a new class and one registry line; no other change.
- **CSV safety.** One `CsvWriter` for every file: quotes and doubles `"`, quotes cells with a comma or line break, and a **text** cell that starts with `=`, `+`, `-`, `@`, tab or carriage return is prefixed with `'` so a spreadsheet never runs it. Numbers are written by code (`0.00`, invariant culture, no thousands separator) and are never passed through that rule.
- **The first export of a run** sets `ExportedAt` (so reopen is refused). Payslip downloads by the owner still do the same. A concurrent change is a clean 409 "try again".
- **Audit.** One row per file: entity `PayrollRun`, action `Exported <kind>` (for example `Exported bank`), changes `YYYY-MM` only. It is saved in the same transaction as the exported mark, so a month is never frozen without a record of who took the file. **Never an amount, an account number or an IC number.**
- **The server decides the button.** `allowedActions` gains `export` when the run is locked and the caller holds `payroll.export`. The run page draws a "Files" strip from it and never works the rule out itself; the first bank or statutory file asks for confirmation because it closes the month.

**Assumptions for the owner and accountant (each goes in the questions file):** the statutory listings are generic lists of what the run took, **not** the EPF, SOCSO, EIS or e-PCB upload layouts (those need the official templates); "gross pay for reference" is shown because the contribution wage base is not stored on the line; the bank file has no header or footer line; the bank file must be uploaded as it is, because Excel turns an all-digit account number into a number (leading zeros lost).

**Tests first (intent, not output):** a non-holder gets 403 and a holder of `payroll.view` alone also gets 403; an approved (unlocked) run is refused with 409; a file never carries a person who was left out; a name starting `=` or `@` is neutralised and an ordinary name is unchanged; the bank file leaves out a person with no account and says how many; bank, statutory and PCB files flip the run to exported and reopen is then refused, the summary does not; the audit row names the month and no figure; the bank file's amounts are the frozen net figures even after a later salary change.

---

## 8f detailed plan: retire the old month lock, then close out (5 Dec 2026)

8f is two pull requests, because the first is a deletion across many files and the second is the close-out the phase needs.

### 8f-1: retire the old month lock

The run's `locked` state is now the only lock. The older `PayrollLock` feature (a table of locked months, a page, a controller, two commands, a query and a guard) was kept alive in 8c for the run to adopt. It protects nothing: `PayrollLockGuard` has no callers.

**Decisions** (the plan in 8c left both to 8f):

- **The guard is deleted, not wired into leave and cash advances.** Wiring it would refuse a leave change in a locked month, which contradicts the adjustments design: leave may change after a month is paid, and the difference is offered in the next run. A locked run is the protection; the leave module is deliberately allowed to move.
- **`payroll.lock` is kept, not merged into `payroll.approve` or retired.** It is the key the run's own Lock step needs ("pay out the month"), and a separate key keeps the choice of who releases payment apart from who approves figures. Retiring it would need a grants migration and would remove that choice for no gain. Its label and description now say what it does, and it sits in the Finance group.

**Removed:** the `PayrollLocks` table (migration `RetirePayrollLocks`), `PayrollLock`, `PayrollLockGuard`, `PayrollLocksController` (`/api/payroll-locks`), the lock and reopen period commands, `GetPayrollLocksQuery`, the `/payroll-locks` page, its service and menu entry. The run's Lock no longer writes a lock row and Reopen no longer removes one.

**Data:** the old table held one row per locked month and nothing read it, so nothing is lost that a person could see. Take a backup before applying the migration anywhere that holds data (the migration cannot bring the rows back).

**Tests first (intent):** the old API is gone (`/api/payroll-locks` answers 404 for everyone); locking and reopening a run work with no lock table and still need `payroll.lock` and `payroll.reopen`; the permission list and the shell menu no longer offer the page; the Finance group lists `payroll.lock` with a description that says it pays out a run.

### 8f-2: close-out

Full-lifecycle E2E (start, edit, submit, approve by a second person, lock, staff reads the payslip list, reopen refused after a file is taken), an ADR for the money and rate-table decisions, the CLAUDE.md and README payroll rules, the PAY requirement to test traceability table, the seven-perspective review, and the sign-off list with what only the owner and the accountant can tick.

---

## Scope

### Out of scope (deferred)

- Hourly pay, attendance, automatic overtime, foreign workers, non-citizen rates, Sabah/Sarawak, electronic filing, EA form, termination pay rules, public-holiday work pay, part-time proration beyond calendar days, probation effects, age-based SOCSO/EIS exemptions (PRD 6.6: to be specified; 8b leaves hooks in the table design).
- Public holidays in the unpaid-leave count (Phase 7l has no holiday calendar; revisit with the accountant).

---

## Dependencies

| Dependency                                                                          | Type     | Status                                                       |
| ----------------------------------------------------------------------------------- | -------- | ------------------------------------------------------------ |
| Phase 7l leave rules (Mon-Fri, 8h, hours stored)                                    | Code     | Done                                                         |
| Accountant or payroll specialist to verify rates, rounding, divisor, section 24 cap | External | **Pending** (blocks approval of any real run, not the build) |
| LHDN PCB schedule as data (only when PCB calculation is built)                      | External | Deferred                                                     |
| Company bank payment file layout                                                    | External | **Pending** (PRD Q3)                                         |
| Overtime policy                                                                     | Decision | **Pending** (PRD Q3)                                         |
| Headcount range (HRD Corp applicability)                                            | Decision | Pending (PRD Q2)                                             |

---

## Risks

| Risk                                                                        | Likelihood | Impact | Mitigation                                                                                                                                           |
| --------------------------------------------------------------------------- | ---------- | ------ | ---------------------------------------------------------------------------------------------------------------------------------------------------- |
| A statutory rate or rounding rule is wrong and staff are under or over paid | Med        | High   | Rates are data with `Verified` flags; approval blocked on unverified tables; rules as tests first; 3-month parallel run before go-live               |
| Salary data leaks (API, logs, exports, audit rows)                          | Med        | High   | Encrypted at rest; masked by permission; no salary in logs/audit `changes`; BOLA tests on every payslip route; exports require `payroll.export`      |
| Two people edit one run                                                     | Med        | Med    | Version token on the run, stale save refused, Serializable on lifecycle transitions                                                                  |
| Locked run is mutated by a later change (leave edited after lock)           | Med        | High   | Locked runs immutable; changes become adjustment lines in the next open run (tested)                                                                 |
| Scope balloons (EA form, overtime, PCB calculation)                         | High       | Med    | PCB is hand-entered in v1; EA form and automatic overtime explicitly deferred                                                                        |
| Removing `Role.HourlyRate` breaks the roles page and E2E                    | Med        | Low    | Done first in 8a with its own tests                                                                                                                  |
| Floating-point creeps in (PDF, JSON, JS)                                    | Low        | High   | Decimal in C#; money is a JSON number with at most 2 decimals (as in 8a) and the frontend only displays it, never computes with it; round-trip tests |

---

## Implementation steps (each sub-phase: tests first, then code)

1. Write the 8a to 8f branches in order; each step above is one PR with its own tests. `[TDD]` on 8a, 8b, 8c, 8d.
2. Before 8b merges: confirm the seeded rates and the divisor with the user's accountant, or leave `Verified = false` and keep approval blocked.
3. Before payroll go-live (outside the PRs): DPIA (PRD PRV-14), accountant sign-off, 3-month parallel run against a manual calculation for 20 sample staff.

---

## Validation criteria

- [ ] Every PAY requirement P0 and P1 (PAY-01 to PAY-09) maps to a test (traceability table kept in the 8f PR)
- [ ] `dotnet test` green incl. Integration (run transitions under Serializable, stale token, BOLA on payslips)
- [ ] `npx ng test` green for all three projects; both apps build; ESLint, Prettier ratchet, `dotnet format` clean
- [ ] E2E green against rebuilt Docker (full run lifecycle, staff payslip, reopen refused after export)
- [ ] A hand-calculated payroll for at least five profiles (joiner, leaver, unpaid leave, above and below the EPF and SOCSO bands, advance repayment) matches the calculator to the sen
- [ ] No salary or bank value appears in logs, audit rows, error bodies or exports without `payroll.export`
- [ ] Multi-perspective review (`REVIEW_CHECKLIST.md`)

---

## Rollback

- **Git:** revert the squash-merge of the sub-phase PR. Sub-phases are independent after 8a.
- **Data:** 8a's `DropRolePayFields` drops stored role rates (no consumer, no production data). Salary, run and payslip tables are additive; their `Down` drops them.

---

## Open questions

1. Overtime policy and the bank payment file format (PRD Q3): who answers, and when? (Assumed: later; manual overtime entry and a generic CSV ship first.)
2. Is the PRD's EPF/SOCSO/EIS rate set (researched 13 Nov 2026, UNCONFIRMED) the right starting point, and who verifies it? (Assumed: the accountant before any real run.)
3. Daily-rate divisor 26 and the 50% section 24 cap: confirm or replace. (Assumed 26 and 50%, both printed or enforced and editable as policy data.)
4. Headcount: 10 or more Malaysian employees makes the 1% HRD Corp levy compulsory. (Assumed informational only.)
5. Are public holidays paid and excluded from the unpaid-leave count? (Assumed no calendar in v1.)

---

## Review Notes

_Filled in after each sub-phase._

| Issue | Perspective | Severity | Affects Phase | Resolution |
| ----- | ----------- | -------- | ------------- | ---------- |

## Sign-off

- [ ] All sub-phases (8a to 8f) merged
- [ ] All validation criteria met
- [ ] Review completed (all 7 perspectives)
- [ ] ADR written; CLAUDE.md and README updated
- [ ] Go-live gate (accountant sign-off, parallel run) recorded outside the repo
