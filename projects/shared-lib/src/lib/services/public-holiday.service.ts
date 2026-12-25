import { Injectable, computed, inject, signal } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { Observable, forkJoin, of } from 'rxjs';
import { catchError, finalize, map, tap } from 'rxjs/operators';
import { WorkSchedule, holidayDate, leaveHours } from '../utils/leave-hours';

export interface PublicHoliday {
  /** yyyy-MM-dd */
  date: string;
  name: string;
}

/** One year of the company's calendar (mirror of the API's PublicHolidayYearDto). */
export interface PublicHolidayYear {
  year: number;
  /** False while nobody has entered this year; a saved year may still hold no holidays. */
  saved: boolean;
  version: number;
  holidays: PublicHoliday[];
}

export interface LeavePreview {
  /** Null when the request would be refused. */
  hours: number | null;
  /** Why it would be refused; empty otherwise. */
  error: string;
  /** What the person should know about public holidays in the chosen dates. */
  notes: string[];
}

/**
 * The company's public holidays, by year. Every leave form previews hours with them, as the server charges them
 * (the server stays the authority). A year that fails to load is asked for again when a form next needs it.
 */
@Injectable({ providedIn: 'root' })
export class PublicHolidayService {
  private readonly http = inject(HttpClient);

  readonly #years = signal<ReadonlyMap<number, PublicHolidayYear>>(new Map());
  /** The years loaded so far, saved or not. */
  readonly years = this.#years.asReadonly();
  private readonly loading = new Set<number>();

  /** Fetch last, current and next year, replacing what is here. Never errors. */
  load(): Observable<void> {
    const now = new Date().getFullYear();
    return forkJoin([now - 1, now, now + 1].map((y) => this.fetch(y))).pipe(map(() => undefined));
  }

  /** The name of each loaded holiday, by date. */
  readonly names = computed<ReadonlyMap<string, string>>(
    () =>
      new Map([...this.#years().values()].flatMap((y) => y.holidays.map((h) => [h.date, h.name]))),
  );

  /** Read one year again. Errors reach the caller, so an editor never starts from a copy that did not load. */
  loadYear(year: number): Observable<PublicHolidayYear> {
    return this.http
      .get<PublicHolidayYear>('/api/public-holidays', { params: { year } })
      .pipe(tap((y) => this.keep(y)));
  }

  /** Replace a whole year. `version` is the one it was loaded with; a stale one is refused (409). */
  save(year: number, version: number, holidays: PublicHoliday[]): Observable<PublicHolidayYear> {
    return this.http
      .put<{ version: number }>(`/api/public-holidays/${year}`, { version, holidays })
      .pipe(
        map((saved) => ({ year, saved: true, version: saved.version, holidays })),
        tap((y) => this.keep(y)),
      );
  }

  /** Fetch the years a leave spans, if they are not here yet (yyyy-MM-dd; an empty date is skipped). */
  ensure(start: string, end: string): void {
    // A leave is at most 366 days long, so it touches its first and last year only.
    for (const year of new Set([start, end].map((d) => Number(d.slice(0, 4))))) {
      if (year && !this.#years().has(year) && !this.loading.has(year)) this.fetch(year).subscribe();
    }
  }

  /** What a request would cost, why it would be refused, and what to know about its holidays. */
  preview(
    start: string,
    end: string,
    startTime: string,
    endTime: string,
    schedule: WorkSchedule,
    countsCalendarDays: boolean,
  ): LeavePreview {
    const inside = countsCalendarDays ? [] : this.between(start, end);
    const cost = (holidays: string[]) =>
      leaveHours(start, end, startTime, endTime, schedule, holidays);
    const hours = cost(inside.map((h) => h.date));
    if (hours === null) {
      const error =
        cost([]) === null
          ? 'Choose at least one working day and valid times.'
          : 'Every working day in this leave is a public holiday, so no leave is needed.';
      return { hours, error, notes: [] };
    }

    const notes: string[] = [];
    // A holiday on a day off changes nothing, so it is not mentioned: it is no leave day on its own either.
    const skipped = inside.filter((h) => leaveHours(h.date, h.date, null, null, schedule) !== null);
    if (skipped.length > 0)
      notes.push(
        `Not charged: ${skipped.map((h) => `${h.name} (${holidayDate(h.date)})`).join(', ')}.`,
      );
    if (!countsCalendarDays) {
      for (const year of new Set([start, end].map((d) => Number(d.slice(0, 4))))) {
        if (this.#years().get(year)?.saved === false)
          notes.push(
            `The public holidays of ${year} are not entered yet, so a holiday then would be charged.`,
          );
      }
    }
    return { hours, error: '', notes };
  }

  private between(start: string, end: string): PublicHoliday[] {
    return [...this.#years().values()]
      .flatMap((y) => y.holidays)
      .filter((h) => h.date >= start && h.date <= end)
      .sort((a, b) => a.date.localeCompare(b.date));
  }

  private keep(year: PublicHolidayYear): void {
    this.#years.update((all) => new Map(all).set(year.year, year));
  }

  private fetch(year: number): Observable<unknown> {
    this.loading.add(year);
    return this.loadYear(year).pipe(
      catchError(() => of(null)),
      finalize(() => this.loading.delete(year)),
    );
  }
}
