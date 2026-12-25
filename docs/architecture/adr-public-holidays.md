# ADR: Public holidays are company data, and recorded leave never moves by itself

> **Status:** Accepted (the legal and payroll assumptions are still waiting for counsel and the accountant, see Consequences)
> **Date:** 2026-12-25
> **Phase:** 7s, `docs/process/phase-07s-public-holidays.md`

---

## Context

- The product did not know about public holidays. One inside annual leave was charged to the balance, and one inside unpaid leave was deducted from pay.
- The dates differ by state and employer, several follow the lunar calendar, and some are declared at short notice. A list in code would be wrong somewhere every year.
- Holidays are typed in by people, sometimes late and sometimes wrongly, after leave was already recorded and months were already paid. A correction must reach those people, but a typing mistake must not silently change everybody's balance or pay.

## Decision

**The calendar is data, one year at a time.** An administrator enters the dates the company observes (`HolidayCalendar`, `policy.manage`). There is no built-in list and no import. A year nobody has entered is different from a year with no holidays: the first one warns.

**A holiday is skipped exactly when the leave type counts working days.** There is no extra setting on a leave type. Types that count calendar days (maternity, paternity) run through holidays.

**Recorded hours are what a leave costs.** Each request keeps its hours, the working week and day length they were counted with, and the holidays they left out. Balances and the New Year split read those, never today's settings.

**Saving a calendar changes no recorded leave.** The leave page lists what is out of step, with old and new hours, and someone with `leave.manage` applies it. The request carries the figures that were shown and is refused if they moved. Nobody applies it to their own leave.

**Payroll reads the live calendar.** A draft follows it when recalculated. A locked month is never changed: the difference is offered as a refund or recovery in a later run, and a person decides.

## Alternatives considered

- **Recalculate all leave when the calendar is saved.** Rejected: one mistyped date would move many balances at once, with nobody having looked.
- **Work the hours out from today's calendar each time they are read.** Rejected: a balance would change without any event to explain it, and closed years would move.
- **Freeze the calendar on each payroll run**, as the divisor and working week are. Rejected: a holiday entered late would then never be paid back. This is question P4 for the accountant.
- **A built-in or imported holiday list.** Rejected for now: it needs a source per state and somebody to check it every year.

## Consequences

- Someone has to enter each year. The leave forms, the payroll run and the editor say so when a year is missing, and the out-of-step list repairs leave booked before it was entered.
- Leave and pay are corrected by two separate decisions (apply on the leave page, keep the adjustment in payroll). Neither depends on the other.
- A saved year can be emptied but not un-saved, so an emptied year reads as "no holidays" and no longer warns.
- One calendar per installation: no second state, no per-person substitution.
- Not built: credit for working on a holiday (the venue is closed), losing holiday pay after an unauthorised absence, half-day holidays.
- **Open:** payroll chooses the days of unpaid leave by today's working week, while balances use the week the leave was recorded with. They differ only if the company changes its working week while such leave is open. See the phase document's review notes.
- To confirm before go-live: counsel questions C1 to C5 and accountant questions P1, P2 and P4 in the phase document.
