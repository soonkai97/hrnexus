import { Component, OnInit, signal, viewChild, computed, inject, DestroyRef } from '@angular/core';
import { Subject, EMPTY } from 'rxjs';
import { catchError, switchMap } from 'rxjs/operators';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { DatePipe } from '@angular/common';
import { FormsModule } from '@angular/forms';
import {
  LeaveRecord, UpsertLeaveRequest, LeaveBalance, StaffLeaveBalance,
  LeaveSummary, LeavePatternWarning, LeaveTypeBalance, LeaveColour,
  ViewModeService, ViewToggleComponent, initials,
  AuthService, LeaveService, StaffStore, ToastService, ConfirmService, toLocalDateString,
  TrimInputDirective, CanComponentDeactivate,
  apiErrorMessage, nowRoundedToHalfHour, skippedHolidaysText, CompanyPolicyService, PublicHolidayService, LeavePreview, LeaveTypeService,
} from 'shared-lib';
import { Button } from 'primeng/button';
import { Tag } from 'primeng/tag';
import { ProgressBar } from 'primeng/progressbar';
import { InputText } from 'primeng/inputtext';
import { Tabs, TabList, Tab } from 'primeng/tabs';
import { Paginator } from 'primeng/paginator';
import { InputNumber } from 'primeng/inputnumber';
import { Card } from 'primeng/card';
import { TooltipModule } from 'primeng/tooltip';
import { Message } from 'primeng/message';
import { Select } from 'primeng/select';
import { Skeleton } from 'primeng/skeleton';
import { DatePicker } from 'primeng/datepicker';
import { Checkbox } from 'primeng/checkbox';
import { Dialog } from 'primeng/dialog';
import { HolidayDifferencesComponent } from './holiday-differences.component';
import { PrimeTemplate } from 'primeng/api';   // provides the pTemplate="footer" directive for the dialogs

const STATUSES    = ['approved', 'pending', 'rejected', 'cancelled'] as const;

@Component({
  selector: 'app-leave',
  standalone: true,
  imports: [DatePipe, FormsModule, TrimInputDirective,
    Button, Tag, ProgressBar, InputText, InputNumber, Card, TooltipModule,
    Message, Select, Skeleton, DatePicker, Tabs, TabList, Tab, Paginator, Checkbox, Dialog, PrimeTemplate, ViewToggleComponent, HolidayDifferencesComponent],
  templateUrl: './leave.component.html',
  styleUrl: './leave.component.scss',
})
export class LeaveComponent implements OnInit, CanComponentDeactivate {
  readonly staffStore  = inject(StaffStore);
  private readonly auth       = inject(AuthService);
  private readonly leaveSvc   = inject(LeaveService);
  private readonly policySvc  = inject(CompanyPolicyService);
  private readonly holidaySvc = inject(PublicHolidayService);
  protected readonly typeSvc  = inject(LeaveTypeService);
  protected readonly skippedText = skippedHolidaysText;
  private readonly views      = inject(ViewModeService);
  /** The leave summary as cards (default) or the table, remembered on this device. */
  readonly summaryView = this.views.mode('leave-summary');
  readonly initials = initials;

  /** What a person used this year, one chip per leave type they used (the card view of the summary). */
  summaryChips(s: LeaveSummary): { key: string; label: string; used: number }[] {
    return (s.types ?? []).filter(t => t.used > 0).map(t => ({ key: t.key, label: t.label, used: t.used }));
  }
  private readonly toast      = inject(ToastService);
  private readonly confirmSvc = inject(ConfirmService);
  private readonly destroyRef = inject(DestroyRef);

  // switchMap cancels any in-flight getAll request when a newer load(page) call arrives —
  // prevents stale page data appearing after rapid filter changes or pagination clicks.
  private readonly _loadTrigger$ = new Subject<number>();

  constructor() {
    this._loadTrigger$.pipe(
      switchMap(page => {
        this.loading.set(true);
        this.currentPage.set(page);
        return this.leaveSvc.getAll({
          employeeId: this.filterEmployeeId || undefined,
          dateFrom:   this.filterFrom       || undefined,
          dateTo:     this.filterTo         || undefined,
          status:     this.filterStatus     || undefined,
          leaveType:  this.filterLeaveType  || undefined,
          page,
          pageSize:   this.pageSize,
        }).pipe(
          catchError(() => {
            this.toast.error('Failed to load leave records.');
            this.loading.set(false);
            return EMPTY;
          }),
        );
      }),
      takeUntilDestroyed(this.destroyRef),
    ).subscribe(r => {
      this.records.set(r?.items ?? []);
      this.totalRecords.set(r?.total ?? 0);
      this.loading.set(false);
      this.loadBalances();
    });
  }


  records  = signal<LeaveRecord[]>([]);
  loading  = signal(false);
  saving   = signal(false);
  showForm = signal(false);
  editing  = signal<string | null>(null);
  formError = signal('');

  /** Pagination */
  readonly pageSize  = 10;
  currentPage        = signal(1);
  totalRecords       = signal(0);
  totalPages         = computed(() => Math.max(1, Math.ceil(this.totalRecords() / this.pageSize)));

  /** Top-level tab */
  tab              = signal<'records' | 'balances'>('records');
  totalPendingCount = signal(0);

  filterEmployeeId = '';
  filterFrom       = '';
  filterTo         = '';
  filterStatus     = '';
  filterLeaveType  = '';

  /** The type filter chips: every active type of the company's catalogue, plus any type that already has a record. */
  get presetTypes() {
    const used = new Set(this.records().map(r => r.leaveType));
    return [
      { label: 'All', value: '' },
      ...this.typeSvc.types()
        .filter(t => t.active || used.has(t.key))
        .map(t => ({ label: t.label, value: t.key })),
    ];
  }

  setTypeFilter(type: string): void {
    this.filterLeaveType = type;
    if (this.viewMode() === 'calendar') this.loadCalRecords();
    else this.load();
  }

  get datePresets() {
    return [
      { label: 'Today',      value: 'today'         as const },
      { label: 'This Week',    value: 'week'          as const },
      { label: 'This Month',   value: 'month'         as const },
      { label: 'Last Month',  value: 'last-month'    as const },
      { label: 'Last 3 Months',  value: 'last-3-months' as const },
    ];
  }

  /** The From/To range a preset produces, computed against today. */
  private presetRange(preset: 'today' | 'week' | 'month' | 'last-month' | 'last-3-months'): { from: string; to: string } {
    const now = new Date();
    const fmt = (d: Date) => toLocalDateString(d);
    switch (preset) {
      case 'today': return { from: fmt(now), to: fmt(now) };
      case 'week': {
        const mon = new Date(now);
        mon.setDate(now.getDate() - ((now.getDay() + 6) % 7));
        return { from: fmt(mon), to: fmt(now) };
      }
      case 'month':
        return { from: fmt(new Date(now.getFullYear(), now.getMonth(), 1)), to: fmt(now) };
      case 'last-month': {
        const first = new Date(now.getFullYear(), now.getMonth() - 1, 1);
        const last  = new Date(now.getFullYear(), now.getMonth(), 0);
        return { from: fmt(first), to: fmt(last) };
      }
      case 'last-3-months':
        return { from: fmt(new Date(now.getFullYear(), now.getMonth() - 3, 1)), to: fmt(now) };
    }
  }

  setDatePreset(preset: 'today' | 'week' | 'month' | 'last-month' | 'last-3-months'): void {
    const r = this.presetRange(preset);
    this.filterFrom = r.from;
    this.filterTo   = r.to;
    this.load(1);
  }

  /** Active when the current From/To exactly matches this preset — drives the highlight.
   *  Auto-deselects when the user picks a custom range (no preset will match). */
  isPresetActive(preset: 'today' | 'week' | 'month' | 'last-month' | 'last-3-months'): boolean {
    const r = this.presetRange(preset);
    return this.filterFrom === r.from && this.filterTo === r.to;
  }

  /** Overdue pending leaves (loaded separately, all pages) */
  overdueLeaves    = signal<LeaveRecord[]>([]);
  overdueExpanded  = signal(true);

  staffBalance       = signal<LeaveBalance | null>(null);
  formBalance        = signal<LeaveBalance | null>(null);
  allBalances        = signal<StaffLeaveBalance[]>([]);
  allBalancesLoading = signal(false);
  editingEntitlement = signal(false);
  savingEntitlement  = signal(false);
  bulkSaving         = signal(false);
  entitlementForm    = { year: new Date().getFullYear(), annualHours: 112, sickHours: 112 };
  showBulkEntForm    = signal(false);

  /** Item 12: year used for the Balances overview */
  balanceYear = signal(new Date().getFullYear());

  /** Item 11: leave summary + pattern warnings */
  leaveSummary         = signal<LeaveSummary[]>([]);
  leaveSummaryLoading  = signal(false);
  patternWarnings      = signal<LeavePatternWarning[]>([]);

  // Client-side pagination for the two Balances-tab lists (balance overview + summary table).
  readonly balancePageRows   = 15;
  readonly balanceFirst      = signal(0);
  readonly summaryFirst      = signal(0);
  readonly pagedAllBalances  = computed(() => {
    const all = this.allBalances();
    const start = this.balanceFirst() >= all.length ? 0 : this.balanceFirst();
    return all.slice(start, start + this.balancePageRows);
  });
  readonly pagedLeaveSummary = computed(() => {
    const all = this.leaveSummary();
    const start = this.summaryFirst() >= all.length ? 0 : this.summaryFirst();
    return all.slice(start, start + this.balancePageRows);
  });
  patternLoading       = signal(false);

  /** Item 3: bulk selection */
  bulkSelecting    = signal(false);
  selectedIds      = signal<Set<string>>(new Set());
  bulkRejReason    = signal('');
  bulkStatusSaving = signal(false);

  /** The server refuses to let anyone approve or reject their own leave, so the UI never offers it. */
  isOwn(r: LeaveRecord): boolean { return r.employeeId === this.auth.user()?.id; }

  /** Pending records the signed-in approver may decide (everything pending except their own). */
  private decidable(): LeaveRecord[] { return this.records().filter(r => r.status === 'pending' && !this.isOwn(r)); }

  selectedCount = computed(() => this.selectedIds().size);
  allVisibleSelected = computed(() => {
    const ids = this.selectedIds();
    const pending = this.decidable();
    return pending.length > 0 && pending.every(r => ids.has(r.id));
  });

  toggleBulkMode(): void {
    this.bulkSelecting.update(v => !v);
    if (!this.bulkSelecting()) { this.selectedIds.set(new Set()); this.bulkRejReason.set(''); }
  }

  toggleSelectAll(): void {
    const pending = this.decidable();
    if (this.allVisibleSelected()) {
      const next = new Set(this.selectedIds());
      pending.forEach(r => next.delete(r.id));
      this.selectedIds.set(next);
    } else {
      const next = new Set(this.selectedIds());
      pending.forEach(r => next.add(r.id));
      this.selectedIds.set(next);
    }
  }

  toggleSelect(id: string): void {
    const next = new Set(this.selectedIds());
    if (next.has(id)) next.delete(id); else next.add(id);
    this.selectedIds.set(next);
  }

  bulkApproveSelected(): void {
    const ids = [...this.selectedIds()];
    if (!ids.length) return;
    this.confirmSvc.confirm({
      title: `Approve ${ids.length} Leave Request(s)`,
      message: `Approve all ${ids.length} selected leave request(s)?`,
      confirmLabel: 'Approve All',
    }).subscribe(ok => {
      if (!ok) return;
      this.bulkStatusSaving.set(true);
      this.leaveSvc.bulkUpdateStatus(ids, 'approved').subscribe({
        next: r => {
          this.bulkStatusSaving.set(false);
          this.toast.success(`${r.count} leave request(s) approved.`);
          this.selectedIds.set(new Set());
          this.load(); this.loadOverdue(); this.refreshPendingCount(); this.loadBalances();
        },
        error: (e: unknown) => { this.toast.error(apiErrorMessage(e) ?? 'Bulk approve failed.'); this.bulkStatusSaving.set(false); },
      });
    });
  }

  bulkRejectSelected(): void {
    const ids = [...this.selectedIds()];
    if (!ids.length) return;
    const reason = this.bulkRejReason().trim() || undefined;
    this.confirmSvc.confirm({
      title: `Reject ${ids.length} Leave Request(s)`,
      message: reason
        ? `Reject all ${ids.length} selected leave request(s)? Reason: "${reason}"`
        : `Reject all ${ids.length} selected leave request(s)?`,
      confirmLabel: 'Reject All',
      danger: true,
    }).subscribe(ok => {
      if (!ok) return;
      this.bulkStatusSaving.set(true);
      this.leaveSvc.bulkUpdateStatus(ids, 'rejected', reason).subscribe({
        next: r => {
          this.bulkStatusSaving.set(false);
          this.toast.success(`${r.count} leave request(s) rejected.`);
          this.selectedIds.set(new Set()); this.bulkRejReason.set('');
          this.load(); this.loadOverdue(); this.refreshPendingCount(); this.loadBalances();
        },
        error: (e: unknown) => { this.toast.error(apiErrorMessage(e) ?? 'Bulk reject failed.'); this.bulkStatusSaving.set(false); },
      });
    });
  }

  bulkMarkNoShowSelected(): void {
    const ids = [...this.selectedIds()];
    if (!ids.length) return;
    this.confirmSvc.confirm({
      title: 'Mark as no-show',
      message: `Mark ${ids.length} selected leave record(s) as no-show?`,
      confirmLabel: 'Mark No-Show',
    }).subscribe(ok => {
      if (!ok) return;
      this.bulkStatusSaving.set(true);
      this.leaveSvc.bulkMarkNoShow(ids).subscribe({
        next: r => {
          this.bulkStatusSaving.set(false);
          this.toast.success(`${r.count} record(s) marked as no-show.`);
          this.selectedIds.set(new Set());
          this.load(); this.loadOverdue(); this.refreshPendingCount(); this.loadBalances();
        },
        error: (e: unknown) => { this.toast.error(apiErrorMessage(e) ?? 'Update failed.'); this.bulkStatusSaving.set(false); },
      });
    });
  }

  processingId    = signal<string | null>(null);
  deletingLeaveId = signal<string | null>(null);

  /** Item 1: inline rejection-reason flow */
  rejectingId     = signal<string | null>(null);
  rejectionInput  = signal('');

  startReject(r: LeaveRecord): void {
    this.rejectingId.set(r.id);
    this.rejectionInput.set('');
  }

  cancelReject(): void { this.rejectingId.set(null); this.rejectionInput.set(''); }

  confirmReject(id: string): void {
    const reason = this.rejectionInput().trim() || undefined;
    this.rejectingId.set(null);
    this.rejectionInput.set('');
    this._doQuickStatus(id, 'rejected', reason);
  }

  readonly currentYear = new Date().getFullYear();
  /** The types an administrator can record: every active type (admin-only ones included), plus the type of a leave being edited. */
  get leaveTypeOptions() {
    return this.typeSvc.types()
      .filter(t => t.active || t.key === this.form.leaveType)
      .map(t => ({ label: t.label, value: t.key }));
  }
  /** The types shown in the calendar legend. */
  get leaveTypes(): string[] { return this.typeSvc.active().map(t => t.key); }

  /** The chosen type's own balance (an own allowance such as hospitalisation), for the form hint. */
  get formTypeBalance(): LeaveTypeBalance | undefined {
    const line = this.formBalance()?.types?.find(t => t.key === this.form.leaveType);
    return line && line.pool === 'own' && line.remaining !== null ? line : undefined;
  }

  /** Balances for types that have no fixed chip: an own allowance, or other leave already taken. */
  extraBalances(b: { types?: LeaveTypeBalance[] }): LeaveTypeBalance[] {
    return (b.types ?? []).filter(t =>
      (t.pool === 'own' && t.used > 0) || (t.pool === 'none' && !(this.typeSvc.find(t.key)?.deductsPay ?? false) && t.used > 0));
  }

  /** Hours of leave in the summary that the fixed columns do not show (the types added by the company). */
  otherUsed(s: LeaveSummary): number {
    return Math.max(0, s.totalUsed - s.annualUsed - s.sickUsed - s.emergencyUsed - s.unpaidUsed - s.noShowUsed);
  }
  otherTooltip(s: LeaveSummary): string {
    const fixed = new Set(['annual', 'sick', 'emergency', 'unpaid', 'no-show']);
    return (s.types ?? []).filter(t => !fixed.has(t.key) && t.used > 0).map(t => `${t.label} ${t.used}h`).join(', ');
  }
  readonly calDayLabels  = ['Mon','Tue','Wed','Thu','Fri','Sat','Sun'];

  readonly tabOptions = [
    { label: 'Records',  value: 'records'  },
    { label: 'Balances', value: 'balances' },
  ];
  get viewModeOptions() {
    return [
      { label: 'Table',    value: 'table'    },
      { label: 'Calendar', value: 'calendar' },
    ];
  }

  // ── Calendar view ────────────────────────────────────────────────────────
  viewMode    = signal<'table' | 'calendar'>('table');
  calYear     = signal(new Date().getFullYear());
  calMonth    = signal(new Date().getMonth());

  calMonthName = computed(() =>
    new Date(this.calYear(), this.calMonth(), 1).toLocaleString('en-US', { month: 'long', year: 'numeric' }));

  calDays = computed(() => {
    const names = this.holidaySvc.names();
    const schedule = this.policySvc.schedule();
    const year  = this.calYear();
    const month = this.calMonth();
    const daysInMonth = new Date(year, month + 1, 0).getDate();
    const recs  = this.records();
    return Array.from({ length: daysInMonth }, (_, i) => {
      const day  = i + 1;
      const date = new Date(Date.UTC(year, month, day));
      const iso  = date.toISOString().slice(0, 10);
      const leaves = recs.filter(r => {
        const from = r.startDate.slice(0, 10);
        const to   = r.endDate.slice(0, 10);
        return iso >= from && iso <= to;
      });
      return { day, iso, isNonWorking: !schedule.days.includes(date.getUTCDay() || 7), leaves, holiday: names.get(iso) ?? '' };
    });
  });

  prevCalMonth(): void {
    if (this.calMonth() === 0) { this.calMonth.set(11); this.calYear.update(y => y - 1); }
    else                         this.calMonth.update(m => m - 1);
    this.loadCalRecords();
  }

  nextCalMonth(): void {
    if (this.calMonth() === 11) { this.calMonth.set(0); this.calYear.update(y => y + 1); }
    else                          this.calMonth.update(m => m + 1);
    this.loadCalRecords();
  }

  loadCalRecords(): void {
    this.holidaySvc.ensure(`${this.calYear()}-01-01`, '');
    const year  = this.calYear();
    const month = this.calMonth();
    const fmt   = (d: Date) => d.toISOString().slice(0, 10);
    const from  = fmt(new Date(Date.UTC(year, month, 1)));
    const to    = fmt(new Date(Date.UTC(year, month + 1, 0)));
    this.selectedCalDay.set(null);
    this.loading.set(true);
    this.leaveSvc.getAll({ dateFrom: from, dateTo: to, status: this.filterStatus || undefined, leaveType: this.filterLeaveType || undefined, page: 1, pageSize: 200 }).subscribe({
      next:  r  => { this.records.set(r?.items ?? []); this.loading.set(false); },
      error: () => { this.toast.error('Failed to load leave records.'); this.loading.set(false); },
    });
  }

  readonly todayIso = toLocalDateString(new Date());

  selectedCalDay = signal<string | null>(null);
  selectedHoliday = computed(() => this.holidaySvc.names().get(this.selectedCalDay() ?? '') ?? '');
  selectedCalDayLeaves = computed(() => {
    const iso = this.selectedCalDay();
    if (!iso) return [];
    return this.records().filter(r => {
      const from = r.startDate.slice(0, 10);
      const to   = r.endDate.slice(0, 10);
      return iso >= from && iso <= to;
    });
  });

  selectCalDay(iso: string): void {
    this.selectedCalDay.set(this.selectedCalDay() === iso ? null : iso);
  }

  openCalLeave(r: LeaveRecord, event: Event): void {
    event.stopPropagation();
    // Select the day to reveal the detail panel — do not jump straight into edit
    this.selectedCalDay.set(r.startDate.slice(0, 10));
  }

  leadingBlanks = computed(() => {
    const d = new Date(this.calYear(), this.calMonth(), 1).getDay();
    return Array(d === 0 ? 6 : d - 1).fill(0);
  });

  switchView(mode: 'table' | 'calendar'): void {
    this.viewMode.set(mode);
    if (mode === 'calendar') this.loadCalRecords();
  }

  readonly statuses: string[] = [...STATUSES];
  private readonly statusLabels: Record<string, string> = {
    approved: 'Approved', pending: 'Pending',
    rejected: 'Rejected', cancelled: 'Cancelled',
  };

  /** i18n keys for leave-type / status enums, for the translate pipe in badges, chips and tooltips. */
  leaveTypeLabel(t: string): string { return this.typeSvc.label(t); }
  statusLabel(s: string): string { return this.statusLabels[s] ?? s; }
  get statusOptions() {
    return STATUSES.map(s => ({
      label: (this.statusLabels[s] ?? ''),
      value: s,
    }));
  }

  form: UpsertLeaveRequest = {
    employeeId: '', leaveType: 'sick', startDate: '', endDate: '',
    startTime: null, endTime: null, hours: null, notes: null, status: 'approved',
  };

  /** Intermediary Date bindings for the time pickers — converted to string on save(). */
  startTimeDate: Date | null = null;
  endTimeDate:   Date | null = null;
  /** Rounded "now" used as the time-picker default so the panel opens on a clean :00/:30. */
  defaultTime = nowRoundedToHalfHour();

  private toTimeStr(d: Date): string {
    return `${d.getHours().toString().padStart(2, '0')}:${d.getMinutes().toString().padStart(2, '0')}`;
  }

  private parseTime(t: string | null | undefined): Date | null {
    if (!t) return null;
    const [h = 0, m = 0] = t.split(':').map(Number);
    const d = new Date(); d.setHours(h, m, 0, 0); return d;
  }

  /** Calendar chip label: first name + initial of the second name (e.g. "John D."). */
  calChipLabel(staffName: string): string {
    const parts = staffName.split(' ');
    const initial = parts[1]?.[0];
    return (parts[0] ?? '') + (initial ? ` ${initial}.` : '');
  }

  /** What the form's dates cost and why, by the server's rule (working week, public holidays); null until all are chosen. */
  private get preview(): LeavePreview | null {
    const { startDate, endDate, leaveType } = this.form;
    const st = this.startTimeDate;
    const et = this.endTimeDate;
    if (!startDate || !st || !endDate || !et) return null;
    const recorded = this.recordedHours(this.toTimeStr(st), this.toTimeStr(et));
    if (recorded !== null) return { hours: recorded, error: '', notes: [] };
    return this.holidaySvc.preview(startDate, endDate, this.toTimeStr(st), this.toTimeStr(et),
      this.typeSvc.scheduleFor(leaveType, this.policySvc.schedule()), this.countsCalendarDays(leaveType));
  }

  /**
   * The hours already recorded, while the edit keeps them (as the server does): same dates and times, and a type that
   * counts days the same way or leave that has ended. Without this, leave whose only day has since become a public
   * holiday could no longer be approved here.
   */
  private recordedHours(startTime: string, endTime: string): number | null {
    const r = this.editedRecord;
    if (!r || !this.editing() || r.startDate !== this.form.startDate || r.endDate !== this.form.endDate
        || r.startTime !== startTime || r.endTime !== endTime) return null;
    // The API sends 0 for an old record with no stored hours, which the server counts now. (0 after skipping holidays is real.)
    if (r.hours === 0 && r.skippedHolidays.length === 0) return null;
    const ended = r.endDate < toLocalDateString(new Date());
    return ended || this.countsCalendarDays(r.leaveType) === this.countsCalendarDays(this.form.leaveType) ? r.hours : null;
  }

  private countsCalendarDays(type: string): boolean { return this.typeSvc.find(type)?.countsCalendarDays ?? false; }

  /** Live preview of the leave hours. Returns 0 if any field is missing or the request is invalid. */
  get calcHours(): number {
    return this.preview?.hours ?? 0;
  }

  /** What to know about public holidays in the chosen dates. */
  get holidayNotes(): string[] {
    return this.preview?.notes ?? [];
  }

  onStartDateChange(date: string): void {
    if (!this.form.endDate || this.form.endDate < date) {
      this.form.endDate = date;
    }
    this.onDatesChange();
  }

  /** Dates can be in a year whose holidays are not loaded yet. */
  onDatesChange(): void {
    this.holidaySvc.ensure(this.form.startDate, this.form.endDate);
  }

  ngOnInit(): void {
    this.staffStore.loadStaff();
    this.load();
    this.holidaySvc.load().subscribe();   // leave is not charged for them
    this.refreshPendingCount();
    this.loadOverdue();
    this.loadPatternWarnings();
  }

  loadOverdue(): void {
    this.leaveSvc.getAll({ status: 'pending', pageSize: 200 }).subscribe({
      next: r => {
        const today = this.todayIso;
        this.overdueLeaves.set((r?.items ?? []).filter(l => l.endDate < today));
      },
    });
  }

  markNoShow(r: LeaveRecord): void {
    const req: UpsertLeaveRequest = {
      employeeId: r.employeeId, leaveType: 'no-show',
      startDate: r.startDate, endDate: r.endDate,
      startTime: r.startTime, endTime: r.endTime, hours: r.hours,
      notes: r.notes, status: 'approved',
    };
    this.processingId.set(r.id);
    this.leaveSvc.update(r.id, req).subscribe({
      next:  () => {
        this.processingId.set(null);
        this.load(); this.loadOverdue(); this.refreshPendingCount();
        this.loadBalances();   // item 15
        this.toast.success('Marked as no-show.');
      },
      error: () => { this.processingId.set(null); this.toast.error('Update failed.'); },
    });
  }

  /** Hours changed: read again whichever list is on screen (the calendar holds a whole month, not a page). */
  onHolidaysApplied(): void {
    if (this.viewMode() === 'calendar') { this.loadCalRecords(); this.loadBalances(); }
    else this.load(this.currentPage());
    this.loadOverdue();
  }

  private readonly holidayDifferences = viewChild(HolidayDifferencesComponent);

  /** Called after every change of leave on this page, so the holiday list follows too. */
  refreshPendingCount(): void {
    this.holidayDifferences()?.load();
    this.leaveSvc.getAll({ status: 'pending', pageSize: 1 }).subscribe({
      next: r => this.totalPendingCount.set(r?.total ?? 0),
    });
  }

  load(page = 1): void {
    this._loadTrigger$.next(page);
  }

  loadBalances(): void {
    const year = this.balanceYear();
    if (this.filterEmployeeId) {
      this.allBalances.set([]);
      this.leaveSvc.getBalance(this.filterEmployeeId, year).subscribe({
        next: b => {
          this.staffBalance.set(b);
          // The balance reports the usable pool (base + carry-over); the form edits the BASE only, so
          // saving it never changes or deletes the carried-over hours.
          this.entitlementForm = { year: b.year, annualHours: b.annualEntitlement - b.carryOverHours, sickHours: b.sickEntitlement };
        },
        error: () => this.staffBalance.set(null),
      });
    } else {
      this.staffBalance.set(null);
      this.allBalancesLoading.set(true);
      this.leaveSvc.getAllBalances(year).subscribe({
        next:  b  => { this.allBalances.set(b); this.allBalancesLoading.set(false); },
        error: () => { this.allBalances.set([]); this.allBalancesLoading.set(false); },
      });
    }
  }

  /** Item 11: load leave summary for Balances tab */
  loadLeaveSummary(): void {
    this.leaveSummaryLoading.set(true);
    this.leaveSvc.getSummary(this.balanceYear()).subscribe({
      next:  s => { this.leaveSummary.set(s); this.leaveSummaryLoading.set(false); },
      error: () => this.leaveSummaryLoading.set(false),
    });
  }

  /** Item 12: load sick-leave pattern warnings */
  loadPatternWarnings(): void {
    this.patternLoading.set(true);
    this.leaveSvc.getPatternWarnings().subscribe({
      next:  w => { this.patternWarnings.set(w); this.patternLoading.set(false); },
      error: () => this.patternLoading.set(false),
    });
  }

  prevBalanceYear(): void { this.balanceYear.update(y => y - 1); this.balanceFirst.set(0); this.summaryFirst.set(0); this.loadBalances(); this.loadLeaveSummary(); }
  nextBalanceYear(): void { this.balanceYear.update(y => y + 1); this.balanceFirst.set(0); this.summaryFirst.set(0); this.loadBalances(); this.loadLeaveSummary(); }

  toggleEntitlementEdit(): void { this.editingEntitlement.update(v => !v); }

  saveEntitlement(): void {
    if (!this.filterEmployeeId) return;
    this.savingEntitlement.set(true);
    this.leaveSvc.setEntitlement(
      this.filterEmployeeId,
      this.entitlementForm.year,
      this.entitlementForm.annualHours,
      this.entitlementForm.sickHours,
    ).subscribe({
      next: () => {
        this.savingEntitlement.set(false);
        this.editingEntitlement.set(false);
        this.toast.success('Entitlement updated.');
        this.load();
      },
      error: () => { this.toast.error('Failed to update entitlement.'); this.savingEntitlement.set(false); },
    });
  }

  bulkApplyEntitlement(): void {
    const { year, annualHours, sickHours } = this.entitlementForm;
    this.confirmSvc.confirm({
      title:        'Apply to All Staff',
      message:      `Set ${annualHours}h annual + ${sickHours}h sick leave for ALL active staff for ${year}? Existing entitlements will be overwritten.`,
      confirmLabel: 'Apply to All',
    }).subscribe(ok => {
      if (!ok) return;
      this.bulkSaving.set(true);
      this.leaveSvc.bulkSetEntitlement(year, annualHours, sickHours).subscribe({
        next: r => {
          this.bulkSaving.set(false);
          this.showBulkEntForm.set(false);
          this.toast.success(`Entitlements applied to ${r.count} staff members.`);
          this.loadBalances();
        },
        error: (e: unknown) => {
          this.toast.error(apiErrorMessage(e) ?? 'Bulk apply failed.');
          this.bulkSaving.set(false);
        },
      });
    });
  }

  onFormEmployeeChange(empId: string): void {
    if (!empId) { this.formBalance.set(null); return; }
    this.leaveSvc.getBalance(empId).subscribe({
      next:  b  => this.formBalance.set(b),
      error: () => this.formBalance.set(null),
    });
  }

  exportCsv(): void {
    this.leaveSvc.getAll({
      employeeId: this.filterEmployeeId || undefined,
      dateFrom:   this.filterFrom       || undefined,
      dateTo:     this.filterTo         || undefined,
      status:     this.filterStatus     || undefined,
      leaveType:  this.filterLeaveType  || undefined,
      page: 1, pageSize: 1000,
    }).subscribe({
      next: r => {
        const rows = r?.items ?? [];
        if (rows.length === 0) { this.toast.warning('No records to export.'); return; }
        const escape = (v: string | number | null | undefined) => {
          const s = String(v ?? '');
          return s.includes(',') || s.includes('"') || s.includes('\n')
            ? `"${s.replace(/"/g, '""')}"` : s;
        };
        const header = [
          'Staff ID',
          'Name',
          'Leave Type',
          'Start Date',
          'End Date',
          'Hours',
          'Status',
          'Notes',
          'Rejection Reason',
          'Created At',
        ].join(',');
        const body = rows.map(row =>
          [row.staffId, row.staffName, row.leaveType, row.startDate, row.endDate,
           row.hours, row.status, row.notes ?? '', row.rejectionReason ?? '', row.createdAt]
          .map(escape).join(',')
        ).join('\n');
        const blob = new Blob([header + '\n' + body], { type: 'text/csv;charset=utf-8;' });
        const url = URL.createObjectURL(blob);
        const a   = document.createElement('a');
        a.href = url;
        a.download = `leave-export-${new Date().toISOString().slice(0, 10)}.csv`;
        a.click();
        URL.revokeObjectURL(url);
        this.toast.success(`Exported ${rows.length} records.`);
      },
      error: () => this.toast.error('Export failed.'),
    });
  }

  /** Item 15: quickStatus now also reloads balances */
  quickStatus(id: string, status: 'approved' | 'rejected'): void {
    if (status === 'rejected') { this.startReject(this.records().find(r => r.id === id)!); return; }
    this._doQuickStatus(id, status);
  }

  private _doQuickStatus(id: string, status: 'approved' | 'rejected', rejectionReason?: string): void {
    const r = this.records().find(r => r.id === id);
    if (!r) return;
    const req: UpsertLeaveRequest = {
      employeeId: r.employeeId, leaveType: r.leaveType,
      startDate: r.startDate, endDate: r.endDate,
      startTime: r.startTime, endTime: r.endTime, hours: r.hours,
      notes: r.notes, status, rejectionReason: rejectionReason ?? null,
    };
    this.processingId.set(id);
    this.leaveSvc.update(id, req).subscribe({
      next:  () => {
        this.processingId.set(null);
        this.load(); this.loadOverdue(); this.refreshPendingCount();
        this.loadBalances();  // item 15
        this.toast.success((status === 'approved' ? 'Leave approved.' : 'Leave rejected.'));
      },
      error: () => { this.processingId.set(null); this.toast.error('Update failed.'); },
    });
  }

  /** The tag severity (and calendar colour) of a leave type: the colour chosen for it in the catalogue. */
  leaveTypeSeverity(type: string): LeaveColour {
    return this.typeSvc.severity(type);
  }

  /** Item 10: cancelled maps to 'secondary', not 'danger' */
  statusSeverity(status: string): 'success' | 'warn' | 'danger' | 'secondary' {
    const map: Record<string, 'success' | 'warn' | 'danger' | 'secondary'> = {
      approved:  'success',
      pending:   'warn',
      rejected:  'danger',
      cancelled: 'secondary',
    };
    return map[status] ?? 'secondary';
  }

  countByType(type: string): number {
    return this.records()
      .filter(r => r.leaveType === type && r.status === 'approved')
      .reduce((s, r) => s + r.hours, 0);
  }

  /** Item 12: check if an employee has a pattern warning */
  patternWarningFor(employeeId: string): LeavePatternWarning | undefined {
    return this.patternWarnings().find(w => w.employeeId === employeeId);
  }

  hasUnsavedChanges(): boolean {
    return this.showForm() && !!this.form.employeeId;
  }

  openAdd(): void {
    this.form = { employeeId: '', leaveType: 'sick',
      startDate: toLocalDateString(new Date()),
      endDate:   toLocalDateString(new Date()),
      startTime: null, endTime: null, hours: null,
      notes: null, status: 'approved' };
    this.onDatesChange();
    this.startTimeDate = null;
    this.endTimeDate   = null;
    this.defaultTime   = nowRoundedToHalfHour();
    this.formBalance.set(null);
    this.editing.set(null);
    this.formError.set('');
    this.showForm.set(true);
  }

  /** The leave being edited, as it was when the form opened. */
  private editedRecord: LeaveRecord | null = null;

  startEdit(r: LeaveRecord): void {
    this.editedRecord = r;
    this.form = { employeeId: r.employeeId, leaveType: r.leaveType,
      startDate: r.startDate, endDate: r.endDate,
      startTime: r.startTime, endTime: r.endTime, hours: r.hours,
      notes: r.notes, status: r.status,
      rejectionReason: r.rejectionReason };
    this.startTimeDate = this.parseTime(r.startTime);
    this.endTimeDate   = this.parseTime(r.endTime);
    this.editing.set(r.id);
    this.onDatesChange();
    this.formError.set('');
    this.formBalance.set(null);
    this.leaveSvc.getBalance(r.employeeId).subscribe({
      next:  b  => this.formBalance.set(b),
      error: () => {},
    });
    this.showForm.set(true);
  }

  cancelForm(): void {
    this.showForm.set(false);
    this.editing.set(null);
    this.formBalance.set(null);
    this.startTimeDate = null;
    this.endTimeDate   = null;
  }

  /** Save is enabled only once all required fields are filled. The date/time-order check
   *  stays in save() so the user gets a specific reason rather than a silently-disabled button. */
  get isFormValid(): boolean {
    return !!this.form.employeeId && !!this.form.startDate && !!this.form.endDate
        && !!this.startTimeDate && !!this.endTimeDate;
  }

  save(): void {
    this.form.startTime = this.startTimeDate ? this.toTimeStr(this.startTimeDate) : null;
    this.form.endTime   = this.endTimeDate   ? this.toTimeStr(this.endTimeDate)   : null;

    if (!this.form.employeeId || !this.form.startDate || !this.form.endDate
        || !this.startTimeDate || !this.endTimeDate) {
      this.formError.set('Please fill in all required fields.'); return;
    }
    const { hours, error } = this.preview!;
    if (hours === null) { this.formError.set(error); return; }
    this.form.hours = hours;

    this.saving.set(true);
    const id   = this.editing();
    const fail = (e: unknown) => { this.formError.set(apiErrorMessage(e) ?? 'Save failed.'); this.saving.set(false); };
    if (id) {
      this.leaveSvc.update(id, this.form).subscribe({
        next: () => {
          this.saving.set(false); this.cancelForm();
          this.load(); this.loadOverdue(); this.refreshPendingCount();
          this.toast.success('Leave saved.');
        },
        error: fail,
      });
    } else {
      this.leaveSvc.create(this.form).subscribe({
        next: () => {
          this.saving.set(false); this.cancelForm();
          this.load(); this.loadOverdue(); this.refreshPendingCount();
          this.toast.success('Leave saved.');
        },
        error: fail,
      });
    }
  }

  remove(id: string): void {
    this.confirmSvc.confirm({ title: 'Delete Leave Record', message: 'Remove this leave record? This cannot be undone.', confirmLabel: 'Delete', danger: true })
      .subscribe(ok => {
        if (!ok) return;
        this.deletingLeaveId.set(id);
        this.leaveSvc.delete(id).subscribe({
          next:  () => {
            this.deletingLeaveId.set(null);
            this.load(); this.loadOverdue(); this.refreshPendingCount();
            this.loadBalances();   // item 15
            this.toast.success('Leave deleted.');
          },
          error: () => { this.deletingLeaveId.set(null); this.toast.error('Delete failed.'); },
        });
      });
  }
}
