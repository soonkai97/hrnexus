# ADR: Payroll money, statutory rates and the run

> **Status:** Accepted (rates and rounding rules are still waiting for the accountant, see Consequences)
> **Date:** 2026-12-05
> **Phase:** 8a to 8f, `docs/process/phase-08-payroll.md`

---

## Context

- The product used to derive pay from clock-in hours. That feature was removed (Phase 7) and replaced by a monthly salary and a monthly payroll run (Phase 8).
- Payroll is the part of the product where a bug under- or over-pays a real person, where the figures are the most sensitive data the system holds, and where the rules (EPF, SOCSO, EIS, section 24 deduction cap, rounding) come from authorities and change over time. The owner is not an accountant and no accountant has yet signed the rates off.
- The company is one installation with a small team that runs payroll, so the controls have to separate the people who prepare, sign and approve a month without needing a large finance department.

## Decision

**Money is `decimal` all the way, and the frontend never calculates it.**

- C# `decimal` (MYR, two places) in the domain and the database; JSON numbers with at most two decimals (rates four) on the API. The browser only displays and sends money.
- Rounding is a **property of a rate row** (`MoneyRounding`), never a call scattered through the code. The calculator rounds only where a row declares it.

**The calculator is a pure function.** `PayrollCalculator.Calculate(PayrollInput)` has no database, no clock and no floating point. Same input, same output. It applies the fixed order of PRD 6.2 (prorated basic per salary segment, unpaid leave capped at the prorated basic, gross, EPF/SOCSO/EIS each on its own wage base, hand-entered PCB, other deductions capped and never below zero net). It returns lines, warnings and everything needed to reproduce the figures (rate row ids, segments, divisor, calculator version). A payslip therefore explains itself, and a locked run is never recomputed: the stored figures are the record.

**Statutory rates are data, in rows that never change.** `StatutoryRateTable` rows are immutable after creation except for `Verify` and the optional HRD Corp switch. A new rate is a new row with a later `EffectiveFrom`. A run uses the row in force on the first of the month; a newer row starting inside the month raises a warning. Every seeded row starts **unverified**, and the run cannot be approved while any row it used is unverified. Verifying is a separate permission (`payroll.rates.verify`), so the person who prepares a month cannot verify the rates that gate their own approval.

**PCB (income tax) is typed in by a person, not calculated**, and the statutory and bank files are generic lists, not the authorities' upload layouts. Both were owner decisions: the schedules and the layouts are external inputs the system does not yet have.

**A run is a state machine with separated duties.** `draft → submitted → approved → locked`, with `return` and `reopen` going back to draft. Whoever started, edited or submitted a run, in any round, never signs or approves it; nobody signs their own line or approves a run that contains their own pay; a manager signs only their direct reports. There is no single-person exception. Each step runs in one Serializable transaction, checks the version the page read (a stale save is a 409) and writes an audit row saying that the step happened.

**Locked means final; corrections move forward.** A locked run is never edited. If leave changes after a month was paid, the next draft run offers the difference as an adjustment (a refund or a recovery) that a preparer keeps or dismisses, and the decision is the ledger, so a difference is offered once. Nothing else freezes a month: leave stays editable. The older separate month-lock table was removed in 8f because it protected nothing and could disagree with the run.

**Money and identity are protected in layers.**

- Salary, bank account, run figures and the stored payslip PDF are **encrypted at rest** (`IFieldEncryptor`, AES-256-GCM); because the columns are ciphertext they are never queried or sorted on in SQL.
- Salary is returned only to `payroll.view` holders; ordinary staff endpoints never carry it.
- **Audit rows say that something happened, never the amount, the account number or the IC number.**
- A payslip is readable by its owner or by a holder of `payroll.view`; anyone else gets a 404 identical to a made-up id.
- The downloaded payslip is a PDF with a user password (AES-256) taken from the owner's IC number. It is a convenience lock that survives email and chat, not strong secrecy.
- Payroll files (`payroll.export`) carry every bank account and IC number, so the permission is separate from viewing, preparing and locking. Every cell goes through one `CsvWriter` that neutralises formula injection.

**Handing money out closes the month.** The first time the owner downloads a payslip, or anyone takes the bank file or a statutory listing, the run is marked exported and can no longer be reopened, so one payslip number never means two sets of figures.

**Access is by permission, not by role name** (see `adr-permissions-not-roles.md`): `payroll.view`, `payroll.manage`, `payroll.signoff`, `payroll.approve`, `payroll.lock`, `payroll.reopen`, `payroll.rates.verify`, `payroll.export`.

## Alternatives considered

- **Floating point or JavaScript arithmetic for display totals.** Rejected: one stray `0.1 + 0.2` in the browser makes the screen disagree with the payslip.
- **Rates as constants in code.** Rejected: the rates change by date, an accountant must be able to see and verify each row, and a past month must reproduce with the rates it used.
- **Letting a locked month be re-opened and edited in place.** Rejected: a payslip number would then mean two sets of figures. Adjustments in the next run keep both months honest.
- **Wiring the old lock guard into leave and cash advances.** Rejected in 8f-1: it would refuse a leave change in a locked month, which contradicts the adjustments design.
- **Calculating PCB and producing the authorities' upload files in v1.** Deferred: it needs the LHDN schedule and the official templates, which the company has not supplied.

## Consequences

- **Go-live is gated outside the code.** The seeded percentages are placeholders for the official band tables and the rounding rules are assumptions. Until the accountant answers `docs/process/payroll-accountant-questions.md` and verifies the rows, a run cannot be approved. A 3-month parallel run against a manual calculation is recommended before anyone is paid from the system.
- Correcting a rate is a data change (a new row), not a release. A change to the order or the rules of the calculator is a code change that bumps the calculator version and the worked examples in `tests/fixtures/payroll-calculator.json`, which are hand-worked and must never be regenerated by running the calculator.
- PDFsharp 6.2.4 is the last MIT release; 6.3 and later are AGPL-3.0 or paid. Upgrading it is an owner decision.
- An installation that cannot reach a font (`fonts-liberation` on Linux, Arial on Windows) cannot lock a run; the message says what to install.
- **Accepted gap in separation of duties.** The rule is enforced from the run's own history (who started, edited, submitted, signed). A person who only set up an input the run uses (a salary row, a pay item, a cash advance) is not counted as its preparer, so one person holding every payroll key could set up an input, have someone else prepare the run, then sign and approve it. Mitigation today is operational: give people separate keys and never use the administrator role as the approver. Closing it needs the author's id on those inputs and a check at sign-off.
- **A salary row cannot start in a frozen month** (found in the 8f-2 review). The bank file pays the account on the latest salary row on or before the month's last day, read when the file is taken; a row dated inside an approved month could change the payee after the approver looked. Adding such a row is refused until the run is returned or reopened. Snapshotting the bank details onto the run at submit, and showing a masked account to the signers, would be stronger and is recorded as follow-up work.
- **The service worker must never cache pay data.** Its URL patterns are substring matches and it ignores `Cache-Control`; only the role names are cached (the staff list carries IC and passport numbers, so it is not), the data caches are deleted at sign-out as defence in depth (a running worker keeps its open cache handle, so not caching is the real protection), and a test fails if a pay or identity URL matches.
- Not built, on purpose: the EA form (year-end), automatic overtime, calculated PCB, foreign-worker rates, public-holiday pay, electronic filing.
