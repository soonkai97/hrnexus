import { Component, OnInit, computed, inject, output, signal } from '@angular/core';
import { DatePipe } from '@angular/common';
import { Button } from 'primeng/button';
import { Tag } from 'primeng/tag';
import {
  AuthService,
  ConfirmService,
  LeaveHolidayDifference,
  LeaveService,
  LeaveTypeService,
  PermissionService,
  ToastService,
  apiErrorMessage,
  holidayDate,
} from 'shared-lib';

/**
 * Leave recorded before the holiday calendar was entered or changed (Phase 7s). Saving a calendar moves no hours, so
 * this lists what is out of step and gives each leave its new hours when an administrator says so. Hidden when all is well.
 */
@Component({
  selector: 'app-holiday-differences',
  standalone: true,
  imports: [DatePipe, Button, Tag],
  templateUrl: './holiday-differences.component.html',
  styleUrl: './holiday-differences.component.scss',
})
export class HolidayDifferencesComponent implements OnInit {
  private readonly leaveSvc = inject(LeaveService);
  private readonly permissions = inject(PermissionService);
  private readonly auth = inject(AuthService);
  private readonly toast = inject(ToastService);
  private readonly confirmSvc = inject(ConfirmService);
  protected readonly typeSvc = inject(LeaveTypeService);

  /** Hours were changed, so the page's own lists and balances are out of date. */
  readonly applied = output<void>();

  readonly items = signal<LeaveHolidayDifference[]>([]);
  readonly total = signal(0);
  readonly expanded = signal(false);
  readonly saving = signal(false);
  /** The server refuses a change to your own leave, so it is shown but never sent. */
  readonly changeable = computed(() => this.items().filter((i) => !this.isOwn(i)));

  ngOnInit(): void {
    this.load();
  }

  /** Also called by the page after it changes leave. */
  load(): void {
    if (!this.permissions.has('leave.manage')) return;
    this.leaveSvc.getHolidayDifferences().subscribe({
      next: (r) => {
        this.items.set(r.items);
        this.total.set(r.total);
        this.saving.set(false); // only now: the old cards must not be sent twice
      },
      error: () => {
        this.items.set([]);
        this.saving.set(false);
        this.toast.error('Could not check leave against the public holidays.');
      },
    });
  }

  isOwn(item: LeaveHolidayDifference): boolean {
    return item.employeeId === this.auth.user()?.id;
  }

  reason(item: LeaveHolidayDifference): string {
    const added = item.added.map((h) => `${h.name} (${holidayDate(h.date)})`).join(', ');
    const removed = item.removed.map(holidayDate).join(', ');
    return [added && `Now a holiday: ${added}`, removed && `No longer a holiday: ${removed}`]
      .filter(Boolean)
      .join('. ');
  }

  apply(items: LeaveHolidayDifference[]): void {
    if (items.length === 0) return;
    const over = items.filter((i) => i.overBalance).length;
    this.confirmSvc
      .confirm({
        title: 'Update leave hours',
        message:
          `Give ${items.length} leave request(s) the new hours shown? Each person is told.` +
          (over > 0 ? ` ${over} can go over the balance.` : ''),
        confirmLabel: 'Update hours',
      })
      .subscribe((ok) => {
        if (ok) this.send(items);
      });
  }

  private send(items: LeaveHolidayDifference[]): void {
    this.saving.set(true);
    this.leaveSvc.applyHolidays(items).subscribe({
      next: (r) => {
        this.toast.success(`${r.count} leave request(s) updated.`);
        this.load();
        this.applied.emit();
      },
      error: (e: unknown) => {
        this.toast.error(apiErrorMessage(e) ?? 'The hours could not be updated.');
        this.load(); // the figures shown may be the ones that moved
      },
    });
  }
}
