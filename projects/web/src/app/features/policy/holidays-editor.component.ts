import { Component, OnInit, computed, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Button } from 'primeng/button';
import { Card } from 'primeng/card';
import { DatePicker } from 'primeng/datepicker';
import { InputText } from 'primeng/inputtext';
import { Message } from 'primeng/message';
import { Skeleton } from 'primeng/skeleton';
import {
  CanComponentDeactivate,
  CompanyPolicyService,
  ConfirmService,
  PublicHoliday,
  PublicHolidayService,
  PublicHolidayYear,
  ToastService,
  apiErrorMessage,
  holidayDate,
} from 'shared-lib';

/** The years and name length the server accepts. */
const MIN_YEAR = 2000;
const MAX_YEAR = 2100;
const MAX_NAME = 100;
/** The paid public holidays a year the Employment Act 1955 gives (assumed; counsel confirms). */
const USUAL_MINIMUM = 11;

/**
 * The company's public holidays, one year at a time (Phase 7s). Leave recorded from now on is not charged for them;
 * recorded leave keeps its hours. A save replaces the whole year and is refused when a colleague saved first.
 */
@Component({
  selector: 'app-holidays-editor',
  standalone: true,
  imports: [FormsModule, Button, Card, DatePicker, InputText, Message, Skeleton],
  templateUrl: './holidays-editor.component.html',
  styleUrl: './holidays-editor.component.scss',
})
export class HolidaysEditorComponent implements OnInit, CanComponentDeactivate {
  private readonly holidaySvc = inject(PublicHolidayService);
  private readonly policySvc = inject(CompanyPolicyService);
  private readonly toast = inject(ToastService);
  private readonly confirmSvc = inject(ConfirmService);

  readonly maxName = MAX_NAME;
  year = signal(new Date().getFullYear());
  yearStart = computed(() => new Date(this.year(), 0, 1));
  yearEnd = computed(() => new Date(this.year(), 11, 31));
  loading = signal(true);
  /** True when the year could not be read: nothing may be edited, or an empty list would replace it. */
  loadFailed = signal(false);
  saving = signal(false);
  error = signal('');
  conflict = signal(false);

  rows: PublicHoliday[] = [];
  private version = 0;
  private savedJson = '[]';

  ngOnInit(): void {
    this.load();
  }

  load(): void {
    this.loading.set(true);
    this.loadFailed.set(false);
    this.error.set('');
    this.conflict.set(false);
    this.holidaySvc.loadYear(this.year()).subscribe({
      next: (y) => {
        this.fill(y);
        this.loading.set(false);
      },
      error: (err) => {
        this.fill({ year: this.year(), saved: false, version: 0, holidays: [] });
        this.loadFailed.set(true);
        this.error.set(apiErrorMessage(err) ?? 'Could not load the public holidays.');
        this.loading.set(false);
      },
    });
  }

  canChangeYear(by: number): boolean {
    const year = this.year() + by;
    return !this.loading() && !this.saving() && year >= MIN_YEAR && year <= MAX_YEAR;
  }

  changeYear(by: number): void {
    if (!this.canChangeYear(by)) return;
    const go = () => {
      this.year.update((y) => y + by);
      this.load();
    };
    if (!this.hasUnsavedChanges()) {
      go();
      return;
    }
    this.confirmSvc
      .confirm({
        message: `Your changes to ${this.year()} are not saved. Discard them?`,
        confirmLabel: 'Discard',
        danger: true,
      })
      .subscribe((discard) => {
        if (discard) go();
      });
  }

  hasUnsavedChanges(): boolean {
    return JSON.stringify(this.rows) !== this.savedJson;
  }

  add(): void {
    this.rows.push({ date: '', name: '' });
  }

  remove(row: PublicHoliday): void {
    this.rows = this.rows.filter((r) => r !== row);
  }

  /** The first reason the server would refuse the list; empty when it is fine. */
  rowsError(): string {
    const seen = new Set<string>();
    for (const { date, name } of this.rows) {
      if (!date) return 'Choose a date for each holiday.';
      if (!date.startsWith(`${this.year()}-`))
        return `${holidayDate(date)} is not in ${this.year()}.`;
      if (!name.trim() || name.trim().length > MAX_NAME)
        return `Give each holiday a name of at most ${MAX_NAME} characters.`;
      if (seen.has(date)) return `${holidayDate(date)} is listed twice.`;
      seen.add(date);
    }
    return '';
  }

  /** Not a mistake, but worth knowing: a holiday on a day off changes no leave. */
  rowHint(row: PublicHoliday): string {
    if (!row.date) return '';
    const day = new Date(`${row.date}T00:00:00Z`);
    if (this.policySvc.schedule().days.includes(day.getUTCDay() || 7)) return '';
    const weekday = day.toLocaleDateString('en-GB', { weekday: 'long', timeZone: 'UTC' });
    return `${weekday} is not a working day, so this changes no leave. Add the replacement day if there is one.`;
  }

  countHint(): string {
    const count = this.rows.length;
    return count > 0 && count < USUAL_MINIMUM
      ? `${count} of the usual minimum of ${USUAL_MINIMUM} public holidays a year. You can save now and add the rest later.`
      : '';
  }

  save(): void {
    if (this.loading() || this.loadFailed() || this.saving()) return;
    const invalid = this.rowsError();
    if (invalid) {
      this.error.set(invalid);
      return;
    }
    const holidays = this.rows
      .map((r) => ({ date: r.date, name: r.name.trim() }))
      .sort((a, b) => a.date.localeCompare(b.date));
    const sent = JSON.stringify(this.rows);
    this.saving.set(true);
    this.error.set('');
    this.conflict.set(false);
    this.holidaySvc.save(this.year(), this.version, holidays).subscribe({
      next: (saved) => {
        if (JSON.stringify(this.rows) === sent) this.fill(saved);
        else {
          // Typed while the save was running: keep it, as a change still to save.
          this.version = saved.version;
          this.savedJson = JSON.stringify(saved.holidays);
        }
        this.toast.success(`Public holidays of ${saved.year} saved.`);
        this.saving.set(false);
      },
      error: (err) => {
        this.conflict.set(err?.status === 409);
        this.error.set(apiErrorMessage(err) ?? 'Could not save the public holidays.');
        this.saving.set(false);
      },
    });
  }

  private fill(year: PublicHolidayYear): void {
    this.version = year.version;
    this.rows = year.holidays.map(({ date, name }) => ({ date, name }));
    this.savedJson = JSON.stringify(this.rows);
  }
}
