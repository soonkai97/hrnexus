import { TestBed } from '@angular/core/testing';
import { signal } from '@angular/core';
import { of, throwError } from 'rxjs';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting, HttpTestingController } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { MessageService, ConfirmationService } from 'primeng/api';
import { MyLeaveComponent } from './my-leave.component';
import { LeaveService, ToastService, ConfirmService, LeaveRecord, CompanyPolicyService, DEFAULT_SCHEDULE, WorkSchedule, PublicHolidayService } from 'shared-lib';

/**
 * MyLeaveComponent — staff leave management page.
 *
 * WHY these tests matter:
 *  - submit() enforces 4 business rules that protect the data integrity of leave requests.
 *    A bug here could allow overlapping or excessive leave without manager review.
 *  - cancel() requires a confirmation step — a missing or wrong confirmation flow
 *    could let staff accidentally withdraw approved leave.
 *  - onStartDateChange() auto-fills endDate to prevent invalid date ranges in UX.
 */

// ── Helpers ──────────────────────────────────────────────────────────────────

/** YYYY-MM-DD offset from today (local), with Saturday/Sunday rolled forward to Monday so the working-day rule never makes a test date-dependent. */
function weekdayStr(offsetDays: number): string {
  const d = new Date();
  d.setDate(d.getDate() + offsetDays);
  while (d.getDay() === 0 || d.getDay() === 6) d.setDate(d.getDate() + 1);
  const y   = d.getFullYear();
  const m   = String(d.getMonth() + 1).padStart(2, '0');
  const day = String(d.getDate()).padStart(2, '0');
  return `${y}-${m}-${day}`;
}

function makeRecord(overrides: Partial<LeaveRecord> = {}): LeaveRecord {
  return {
    id:              'r1',
    employeeId:      'e1',
    staffId:         'NC001',
    staffName:       'Test User',
    leaveType:       'annual',
    startDate:       '2026-06-01',
    endDate:         '2026-06-05',
    startTime:       '18:00',
    endTime:         '02:00',
    hours:           8,
    notes:           null,
    status:          'pending',
    createdAt:       '2026-05-01T00:00:00Z',
    rejectionReason: null,
    skippedHolidays: [],
    ...overrides,
  };
}

// ── Suite ─────────────────────────────────────────────────────────────────────

describe('MyLeaveComponent', () => {
  let component: MyLeaveComponent;

  let mockLeaveSvc: {
    getMine:      ReturnType<typeof vi.fn>;
    getMyBalance: ReturnType<typeof vi.fn>;
    apply:        ReturnType<typeof vi.fn>;
    cancel:       ReturnType<typeof vi.fn>;
  };
  let mockToastSvc:   { success: ReturnType<typeof vi.fn>; error: ReturnType<typeof vi.fn> };
  let mockConfirmSvc: { confirm: ReturnType<typeof vi.fn> };
  let schedule: ReturnType<typeof signal<WorkSchedule>>;

  beforeEach(async () => {
    schedule = signal<WorkSchedule>(DEFAULT_SCHEDULE);
    mockLeaveSvc = {
      getMine:      vi.fn().mockReturnValue(of([])),
      getMyBalance: vi.fn().mockReturnValue(of({
        year: 2026, annualEntitlement: 14, annualUsed: 2, annualRemaining: 12,
        emergencyUsed: 0, carryOverHours: 0,
        sickEntitlement: 14, sickUsed: 0, sickRemaining: 14, unpaidUsed: 0,
      })),
      apply:  vi.fn().mockReturnValue(of({ id: 'new-id' })),
      cancel: vi.fn().mockReturnValue(of(undefined)),
    };
    mockToastSvc   = { success: vi.fn(), error: vi.fn() };
    mockConfirmSvc = { confirm: vi.fn().mockReturnValue(of(true)) };

    await TestBed.configureTestingModule({
      imports: [MyLeaveComponent],
      providers: [
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
        { provide: LeaveService,   useValue: mockLeaveSvc },
        { provide: ToastService,   useValue: mockToastSvc },
        { provide: ConfirmService, useValue: mockConfirmSvc },
        { provide: CompanyPolicyService, useValue: { schedule, policy: () => ({ annualLeaveAdvanceDays: 3 }) } },
        MessageService,
        ConfirmationService,
      ],
    }).compileComponents();

    const fixture = TestBed.createComponent(MyLeaveComponent);
    component = fixture.componentInstance;
    // Do NOT call detectChanges() — avoids PrimeNG template initialisation errors.
    // All business logic is on the component class; signals and methods are testable directly.
  });

  afterEach(() => vi.restoreAllMocks());


  /** Puts Wednesday 3 June 2026 in the company's calendar. */
  function addHoliday(): void {
    TestBed.inject(PublicHolidayService).ensure('2026-06-01', '2026-06-05');
    TestBed.inject(HttpTestingController).expectOne('/api/public-holidays?year=2026')
      .flush({ year: 2026, saved: true, version: 1, holidays: [{ date: '2026-06-03', name: 'Founders Day' }] });
  }

  describe('public holidays', () => {
    function choose(start: string, end: string): void {
      component.form.startDate = start;
      component.form.endDate = end;
      component.form.startTime = new Date(2026, 5, 1, 9, 0);
      component.form.endTime = new Date(2026, 5, 1, 17, 0);
    }

    it('shows and sends the hours the person is really charged, and names the holiday', () => {
      addHoliday();
      choose('2026-06-01', '2026-06-05');

      expect(component.calcHours).toBe(32);
      expect(component.holidayNotes).toEqual(['Not charged: Founders Day (3 Jun 2026).']);
      component.submit();
      expect(mockLeaveSvc.apply).toHaveBeenCalledWith(expect.objectContaining({ hours: 32 }));

      choose('2026-06-01', '2026-06-05');
      component.form.leaveType = 'maternity';
      expect(component.calcHours).toBe(40);   // consecutive days: the holiday counts
    });

    it('does not send leave for a holiday alone, and says why', () => {
      addHoliday();
      choose('2026-06-03', '2026-06-03');
      component.submit();
      expect(component.formError()).toContain('public holiday');
      expect(mockLeaveSvc.apply).not.toHaveBeenCalled();
    });

    it('names the holiday on the calendar, and asks for a year it is turned to', () => {
      addHoliday();
      component.calYear.set(2026);
      component.calMonth.set(5);
      expect(component.calDays().filter(d => d.holiday).map(d => [d.day, d.holiday])).toEqual([[3, 'Founders Day']]);
      component.selectCalDay('2026-06-03');
      expect(component.selectedHoliday()).toBe('Founders Day');

      component.calYear.set(2030);
      component.calMonth.set(11);
      component.nextCalMonth();
      TestBed.inject(HttpTestingController).expectOne('/api/public-holidays?year=2031');
    });

    it('reads the calendar again each time the page opens, so a change made today is used today', () => {
      component.ngOnInit();
      const year = new Date().getFullYear();
      for (const y of [year - 1, year, year + 1])
        TestBed.inject(HttpTestingController).expectOne(`/api/public-holidays?year=${y}`);
    });

    it('asks for the calendar of the year that was picked', () => {
      component.form.startDate = '2030-12-30';
      component.form.endDate = '2031-01-02';
      component.onStartDateChange('2030-12-30');
      const http = TestBed.inject(HttpTestingController);
      http.expectOne('/api/public-holidays?year=2030');
      http.expectOne('/api/public-holidays?year=2031');
    });
  });

  // ── ngOnInit() ───────────────────────────────────────────────────────────────

  describe('ngOnInit()', () => {
    it('fetches leave records so the history tab has data', () => {
      component.ngOnInit();
      expect(mockLeaveSvc.getMine).toHaveBeenCalled();
    });

    it('populates records signal with the fetched data', () => {
      const records = [makeRecord()];
      mockLeaveSvc.getMine.mockReturnValue(of(records));
      component.ngOnInit();
      expect(component.records()).toEqual(records);
    });

    it('fetches leave balance so staff can see their entitlement', () => {
      component.ngOnInit();
      expect(mockLeaveSvc.getMyBalance).toHaveBeenCalled();
    });

    it('populates balance signal with the fetched balance data', () => {
      const balance = {
        year: 2026, annualEntitlement: 14, annualUsed: 2, annualRemaining: 12,
        sickEntitlement: 14, sickUsed: 0, sickRemaining: 14, unpaidUsed: 0,
      };
      mockLeaveSvc.getMyBalance.mockReturnValue(of(balance));
      component.ngOnInit();
      expect(component.balance()).toEqual(balance);
    });

    it('shows error toast when records fail to load', () => {
      mockLeaveSvc.getMine.mockReturnValue(throwError(() => new Error('Network error')));
      component.ngOnInit();
      expect(mockToastSvc.error).toHaveBeenCalledWith('Failed to load leave records.');
    });
  });

  // ── submit() — validation rules ──────────────────────────────────────────────

  describe('submit() — validation', () => {
    it('blocks submission and sets error when startDate is missing', () => {
      component.form.startDate  = '';
      component.form.endDate    = '2026-06-05';
      component.form.startTime  = new Date(2026, 5, 1, 10, 0);
      component.form.endTime    = new Date(2026, 5, 1, 18, 0);
      component.submit();
      expect(component.formError()).toBe('Please select start date, end date, and times.');
      expect(mockLeaveSvc.apply).not.toHaveBeenCalled();
    });

    it('blocks submission and sets error when endDate is missing', () => {
      component.form.startDate  = '2026-06-01';
      component.form.endDate    = '';
      component.form.startTime  = new Date(2026, 5, 1, 10, 0);
      component.form.endTime    = new Date(2026, 5, 1, 18, 0);
      component.submit();
      expect(component.formError()).toBe('Please select start date, end date, and times.');
      expect(mockLeaveSvc.apply).not.toHaveBeenCalled();
    });

    it('blocks submission when startTime is missing', () => {
      component.form.startDate  = '2026-06-01';
      component.form.endDate    = '2026-06-05';
      component.form.startTime  = null;
      component.form.endTime    = new Date(2026, 5, 1, 18, 0);
      component.submit();
      expect(component.formError()).toBe('Please select start date, end date, and times.');
      expect(mockLeaveSvc.apply).not.toHaveBeenCalled();
    });

    it('blocks submission when end time is before start time on same date — inverted time range', () => {
      component.form.startDate  = '2026-06-01';
      component.form.endDate    = '2026-06-01';
      component.form.startTime  = new Date(2026, 5, 1, 18, 0);
      component.form.endTime    = new Date(2026, 5, 1, 10, 0); // earlier on same date
      component.submit();
      expect(component.formError()).toBe('Choose at least one working day and valid times.');
      expect(mockLeaveSvc.apply).not.toHaveBeenCalled();
    });

    it('blocks submission when the range has no working day — a weekend is not leave', () => {
      component.form.startDate  = '2026-06-06'; // Saturday
      component.form.endDate    = '2026-06-07'; // Sunday
      component.form.startTime  = new Date(2026, 5, 6, 9, 0);
      component.form.endTime    = new Date(2026, 5, 6, 17, 0);
      component.submit();
      expect(component.formError()).toBe('Choose at least one working day and valid times.');
      expect(mockLeaveSvc.apply).not.toHaveBeenCalled();
    });

    it('blocks submission when start date is more than 1 year in advance', () => {
      component.form.startDate  = weekdayStr(400);
      component.form.endDate    = weekdayStr(400);
      component.form.startTime  = new Date(2026, 5, 1, 10, 0);
      component.form.endTime    = new Date(2026, 5, 1, 18, 0);
      component.submit();
      expect(component.formError()).toBe('Leave cannot be requested more than 1 year in advance.');
      expect(mockLeaveSvc.apply).not.toHaveBeenCalled();
    });

    it('clears a stale formError before re-running validation on each submit()', () => {
      component.formError.set('old error from previous attempt');
      component.form.startDate = '';
      component.submit();
      // Error is cleared then set to the new validation message — old text never survives
      expect(component.formError()).toBe('Please select start date, end date, and times.');
    });
  });

  // ── submit() — success path ──────────────────────────────────────────────────

  describe('submit() — success', () => {
    beforeEach(() => {
      component.form.startDate  = '2026-06-01'; // Monday
      component.form.endDate    = '2026-06-03'; // Wednesday → 3 working days
      component.form.startTime  = new Date(2026, 5, 1, 10, 0);  // 10:00 AM
      component.form.endTime    = new Date(2026, 5, 3, 18, 0);  // 18:00 — ignored on multi-day leave
      component.form.leaveType  = 'annual';
      component.form.notes      = 'Family trip';
    });

    it('calls apply() with the correct payload built from the form', () => {
      component.submit();
      expect(mockLeaveSvc.apply).toHaveBeenCalledWith(
        expect.objectContaining({
          leaveType: 'annual',
          startDate: '2026-06-01',
          endDate:   '2026-06-03',
          startTime: '10:00',
          endTime:   '18:00',
          notes:     'Family trip',
        }),
      );
    });

    it('a Mon-Sat company can apply for a Saturday and is charged a full working day', () => {
      schedule.set({ days: [1, 2, 3, 4, 5, 6], hours: 8 });
      component.form.startDate = '2026-06-06'; // Saturday
      component.form.endDate   = '2026-06-06';
      component.form.startTime = new Date(2026, 5, 6, 9, 0);
      component.form.endTime   = new Date(2026, 5, 6, 17, 0);
      component.submit();
      expect(component.formError()).toBe('');
      expect(mockLeaveSvc.apply).toHaveBeenCalledWith(expect.objectContaining({ startDate: '2026-06-06', hours: 8 }));
    });

    it('a six-hour working day caps a full-day request at six hours', () => {
      schedule.set({ days: [1, 2, 3, 4, 5], hours: 6 });
      component.form.startDate = '2026-06-01';
      component.form.endDate   = '2026-06-01';
      component.form.startTime = new Date(2026, 5, 1, 9, 0);
      component.form.endTime   = new Date(2026, 5, 1, 17, 0);
      expect(component.calcHours).toBe(6);
    });

    it('sends working-day hours (Mon-Wed = 24h), not the 56h clock difference', () => {
      expect(component.calcHours).toBe(24);
      component.submit();
      expect(mockLeaveSvc.apply).toHaveBeenCalledWith(expect.objectContaining({ hours: 24 }));
    });

    it('previews 4h for a single-day morning request', () => {
      component.form.endDate   = '2026-06-01';
      component.form.startTime = new Date(2026, 5, 1, 9, 0);
      component.form.endTime   = new Date(2026, 5, 1, 13, 0);
      expect(component.calcHours).toBe(4);
    });

    it('previews 0 for an invalid request so the hours pill stays hidden', () => {
      component.form.startDate = '2026-06-06'; // Saturday
      component.form.endDate   = '2026-06-06';
      expect(component.calcHours).toBe(0);
    });

    it('converts empty notes to null so the API does not receive empty strings', () => {
      component.form.notes = '';
      component.submit();
      expect(mockLeaveSvc.apply).toHaveBeenCalledWith(
        expect.objectContaining({ notes: null }),
      );
    });

    it('resets the form to defaults so staff can start a new request', () => {
      component.submit();
      expect(component.form.startDate).toBe('');
      expect(component.form.endDate).toBe('');
      expect(component.form.startTime).toBeNull();
      expect(component.form.endTime).toBeNull();
      expect(component.form.notes).toBe('');
      expect(component.form.leaveType).toBe('annual');
    });

    it('reloads leave records so the history tab reflects the new request', () => {
      mockLeaveSvc.getMine.mockClear();
      component.submit();
      expect(mockLeaveSvc.getMine).toHaveBeenCalled();
    });

    it('shows a success toast confirming the request was submitted', () => {
      component.submit();
      expect(mockToastSvc.success).toHaveBeenCalledWith('Leave request submitted.');
    });

    it('switches to the history view so staff can see the pending request', () => {
      component.submit();
      expect(component.view()).toBe('history');
    });

    it('clears saving flag after success so the button is re-enabled', () => {
      component.submit();
      expect(component.saving()).toBe(false);
    });
  });

  // ── submit() — error path ────────────────────────────────────────────────────

  describe('submit() — API error', () => {
    beforeEach(() => {
      component.form.startDate = '2026-06-01';
      component.form.endDate   = '2026-06-02';
      component.form.startTime = new Date(2026, 5, 1, 10, 0);
      component.form.endTime   = new Date(2026, 5, 2, 18, 0);
    });

    it('shows the API error message in formError so staff know why it failed', () => {
      mockLeaveSvc.apply.mockReturnValue(
        throwError(() => ({ error: { error: 'Insufficient annual leave balance.' } })),
      );
      component.submit();
      expect(component.formError()).toBe('Insufficient annual leave balance.');
    });

    it('falls back to a generic message when the API does not provide one', () => {
      mockLeaveSvc.apply.mockReturnValue(throwError(() => ({})));
      component.submit();
      expect(component.formError()).toBe('Submission failed. Please try again.');
    });

    it('clears saving flag after an error so the submit button is re-enabled', () => {
      mockLeaveSvc.apply.mockReturnValue(throwError(() => ({})));
      component.submit();
      expect(component.saving()).toBe(false);
    });
  });

  // ── cancel() ─────────────────────────────────────────────────────────────────

  describe('cancel()', () => {
    it('shows a confirm dialog before doing anything — prevents accidental cancellation', () => {
      component.cancel(makeRecord());
      expect(mockConfirmSvc.confirm).toHaveBeenCalled();
    });

    it('uses "Withdraw Approved Leave" title for approved leave — sets correct manager expectations', () => {
      component.cancel(makeRecord({ status: 'approved' }));
      const opts = mockConfirmSvc.confirm.mock.calls[0][0];
      expect(opts.title).toBe('Withdraw Approved Leave');
    });

    it('uses "Cancel Leave Request" title for pending leave', () => {
      component.cancel(makeRecord({ status: 'pending' }));
      const opts = mockConfirmSvc.confirm.mock.calls[0][0];
      expect(opts.title).toBe('Cancel Leave Request');
    });

    it('marks the dialog as dangerous — cancel uses a red confirm button', () => {
      component.cancel(makeRecord());
      const opts = mockConfirmSvc.confirm.mock.calls[0][0];
      expect(opts.danger).toBe(true);
    });

    it('calls leaveSvc.cancel with the record id when user confirms', () => {
      mockConfirmSvc.confirm.mockReturnValue(of(true));
      component.cancel(makeRecord({ id: 'leave-42' }));
      expect(mockLeaveSvc.cancel).toHaveBeenCalledWith('leave-42');
    });

    it('shows success toast after successful cancellation', () => {
      mockConfirmSvc.confirm.mockReturnValue(of(true));
      component.cancel(makeRecord());
      expect(mockToastSvc.success).toHaveBeenCalledWith('Leave request withdrawn.');
    });

    it('reloads records after cancellation so the list is up to date', () => {
      mockConfirmSvc.confirm.mockReturnValue(of(true));
      mockLeaveSvc.getMine.mockClear();
      component.cancel(makeRecord());
      expect(mockLeaveSvc.getMine).toHaveBeenCalled();
    });

    it('does NOT call leaveSvc.cancel when user rejects the dialog', () => {
      mockConfirmSvc.confirm.mockReturnValue(of(false));
      component.cancel(makeRecord());
      expect(mockLeaveSvc.cancel).not.toHaveBeenCalled();
    });

    it('shows generic error toast on cancel API failure', () => {
      mockConfirmSvc.confirm.mockReturnValue(of(true));
      mockLeaveSvc.cancel.mockReturnValue(
        throwError(() => ({ error: { error: 'Unknown server error' } })),
      );
      component.cancel(makeRecord());
      expect(mockToastSvc.error).toHaveBeenCalledWith('Failed to cancel leave.');
    });

    it('shows "already ended" message when the API says the leave period has ended', () => {
      mockConfirmSvc.confirm.mockReturnValue(of(true));
      mockLeaveSvc.cancel.mockReturnValue(
        throwError(() => ({ error: { error: 'Leave has already ended' } })),
      );
      component.cancel(makeRecord());
      expect(mockToastSvc.error).toHaveBeenCalledWith('This leave has already ended and cannot be cancelled. Contact your manager.');
    });
  });

  // ── minStartDate / minEndDate (Item 3 — min date enforcement) ───────────────

  describe('minStartDate', () => {
    afterEach(() => vi.useRealTimers());

    it('returns today+3 days for annual leave so staff book in advance', () => {
      vi.useFakeTimers();
      vi.setSystemTime(new Date(2026, 4, 23, 12, 0, 0)); // 2026-05-23
      component.form.leaveType = 'annual';
      const min = component.minStartDate;
      const expected = new Date(2026, 4, 26); // +3 days
      expected.setHours(0, 0, 0, 0);
      expect(min.getFullYear()).toBe(expected.getFullYear());
      expect(min.getMonth()).toBe(expected.getMonth());
      expect(min.getDate()).toBe(expected.getDate());
    });

    it('returns today for sick leave so staff can log current illness', () => {
      vi.useFakeTimers();
      vi.setSystemTime(new Date(2026, 4, 23, 12, 0, 0)); // 2026-05-23
      component.form.leaveType = 'sick';
      const min = component.minStartDate;
      expect(min.getFullYear()).toBe(2026);
      expect(min.getMonth()).toBe(4);    // May
      expect(min.getDate()).toBe(23);
    });

    it('returns today for emergency leave so staff can log urgent absence', () => {
      vi.useFakeTimers();
      vi.setSystemTime(new Date(2026, 4, 23, 12, 0, 0));
      component.form.leaveType = 'emergency';
      const min = component.minStartDate;
      expect(min.getDate()).toBe(23);
    });

    it('returns today for unpaid leave', () => {
      vi.useFakeTimers();
      vi.setSystemTime(new Date(2026, 4, 23, 12, 0, 0));
      component.form.leaveType = 'unpaid';
      const min = component.minStartDate;
      expect(min.getDate()).toBe(23);
    });
  });

  // ── Phase 7q: the form follows the company's leave types ───────────────────────

  describe('leave types from the catalogue', () => {
    afterEach(() => vi.useRealTimers());

    it('offers staff only active types that an administrator does not record', () => {
      const keys = component.leaveTypeOptions.map(o => o.value);
      expect(keys).toContain('maternity');
      expect(keys).toContain('annual');
      expect(keys).not.toContain('no-show');   // admin-only
    });

    it('a type with notice asks for it, and the earliest start date moves out by that many days', () => {
      vi.useFakeTimers();
      vi.setSystemTime(new Date(2026, 4, 23, 12, 0, 0));
      component.form.leaveType = 'annual';
      expect(component.typeHints.some(h => h.includes('at least 3 days in advance'))).toBe(true);
      expect(component.minStartDate.getDate()).toBe(26);
    });

    it('a type with no notice shows no notice hint and allows today', () => {
      vi.useFakeTimers();
      vi.setSystemTime(new Date(2026, 4, 23, 12, 0, 0));
      component.form.leaveType = 'maternity';
      expect(component.typeHints.some(h => h.includes('in advance'))).toBe(false);
      expect(component.minStartDate.getDate()).toBe(23);
    });

    it('maternity says it counts every day, weekends included, up to its own limit', () => {
      component.form.leaveType = 'maternity';
      expect(component.typeHints).toContain('Every day counts, weekends included.');
      expect(component.typeHints.some(h => h.includes('98 calendar days'))).toBe(true);
    });

    it('a type that approves itself says so', () => {
      component.form.leaveType = 'sick';
      expect(component.typeHints.some(h => h.includes('approved straight away'))).toBe(true);
    });

    it('the hours preview counts every calendar day for a calendar-day type and working days for the rest', () => {
      // Saturday 6 June to Sunday 7 June 2026.
      component.form.startDate = '2026-06-06';
      component.form.endDate = '2026-06-07';
      component.form.startTime = new Date(2026, 5, 6, 9, 0);
      component.form.endTime = new Date(2026, 5, 7, 17, 0);

      component.form.leaveType = 'maternity';
      expect(component.calcHours).toBe(16);   // two calendar days
      component.form.leaveType = 'annual';
      expect(component.calcHours).toBe(0);    // a weekend has no working day: refused
    });

    it('shows a tag colour from the type and a neutral one for an unknown type', () => {
      expect(component.typeSeverity('sick')).toBe('danger');
      expect(component.typeSeverity('mystery')).toBe('secondary');
    });

    it('the history filter chips come from the catalogue', () => {
      const values = component.presetTypes.map(p => p.value);
      expect(values[0]).toBe('');
      expect(values).toContain('hospitalisation');
    });

    it('balance cards appear for an own allowance and for other leave taken, never for pay-deducting leave', () => {
      component.balance.set({
        year: 2026, annualEntitlement: 80, annualUsed: 0, annualRemaining: 80, emergencyUsed: 0, carryOverHours: 0,
        sickEntitlement: 14, sickUsed: 0, sickRemaining: 14, unpaidUsed: 8,
        types: [
          { key: 'hospitalisation', label: 'Hospitalisation', colour: 'danger', pool: 'own', active: true, used: 16, entitlement: 480, poolUsed: 16, remaining: 464 },
          { key: 'paternity', label: 'Paternity', colour: 'info', pool: 'none', active: true, used: 56, entitlement: null, poolUsed: null, remaining: null },
          { key: 'compassionate', label: 'Compassionate', colour: 'contrast', pool: 'none', active: true, used: 0, entitlement: null, poolUsed: null, remaining: null },
          { key: 'unpaid', label: 'Unpaid', colour: 'secondary', pool: 'none', active: true, used: 8, entitlement: null, poolUsed: null, remaining: null },
        ],
      });

      expect(component.extraBalances().map(b => b.key)).toEqual(['hospitalisation', 'paternity']);
    });
  });

  describe('minEndDate', () => {
    afterEach(() => vi.useRealTimers());

    it('returns the startDate value when startDate is set — end cannot be before start', () => {
      component.form.startDate = '2026-06-10';
      const min = component.minEndDate;
      expect(min.getFullYear()).toBe(2026);
      expect(min.getMonth()).toBe(5);   // June
      expect(min.getDate()).toBe(10);
    });

    it('falls back to minStartDate when startDate is empty', () => {
      vi.useFakeTimers();
      vi.setSystemTime(new Date(2026, 4, 23, 12, 0, 0));
      component.form.startDate = '';
      component.form.leaveType = 'sick';
      const min = component.minEndDate;
      expect(min.getDate()).toBe(23);   // today, same as minStartDate for sick
    });
  });

  // ── onStartDateChange() ──────────────────────────────────────────────────────

  describe('onStartDateChange()', () => {
    it('auto-fills endDate from startDate when endDate is empty — prevents invalid range on UX', () => {
      component.form.endDate = '';
      component.onStartDateChange('2026-07-15');
      expect(component.form.endDate).toBe('2026-07-15');
    });

    it('updates endDate when the new startDate is later than the current endDate', () => {
      component.form.endDate = '2026-07-01';
      component.onStartDateChange('2026-07-15');
      expect(component.form.endDate).toBe('2026-07-15');
    });

    it('leaves endDate unchanged when it is already on or after the new startDate', () => {
      component.form.endDate = '2026-07-20';
      component.onStartDateChange('2026-07-15');
      expect(component.form.endDate).toBe('2026-07-20');
    });
  });

  // ── Item 8: historyView signal ────────────────────────────────────────────────

  describe('historyView signal', () => {
    it('initialises to "list" so the list view is shown by default', () => {
      expect(component.historyView()).toBe('list');
    });
  });

  // ── Item 8: prevCalMonth() / nextCalMonth() ───────────────────────────────────

  describe('prevCalMonth() / nextCalMonth()', () => {
    it('prevCalMonth() decrements the month within the same year', () => {
      component.calMonth.set(5); // June
      component.calYear.set(2026);
      component.prevCalMonth();
      expect(component.calMonth()).toBe(4); // May
      expect(component.calYear()).toBe(2026);
    });

    it('prevCalMonth() wraps from January (0) to December (11) and decrements the year', () => {
      component.calMonth.set(0); // January
      component.calYear.set(2026);
      component.prevCalMonth();
      expect(component.calMonth()).toBe(11); // December
      expect(component.calYear()).toBe(2025);
    });

    it('nextCalMonth() increments the month within the same year', () => {
      component.calMonth.set(5); // June
      component.calYear.set(2026);
      component.nextCalMonth();
      expect(component.calMonth()).toBe(6); // July
      expect(component.calYear()).toBe(2026);
    });

    it('nextCalMonth() wraps from December (11) to January (0) and increments the year', () => {
      component.calMonth.set(11); // December
      component.calYear.set(2026);
      component.nextCalMonth();
      expect(component.calMonth()).toBe(0); // January
      expect(component.calYear()).toBe(2027);
    });

    it('prevCalMonth() resets selectedCalDay to null so stale day detail is cleared', () => {
      component.selectedCalDay.set('2026-06-15');
      component.calMonth.set(5);
      component.prevCalMonth();
      expect(component.selectedCalDay()).toBeNull();
    });

    it('nextCalMonth() resets selectedCalDay to null', () => {
      component.selectedCalDay.set('2026-06-15');
      component.calMonth.set(5);
      component.nextCalMonth();
      expect(component.selectedCalDay()).toBeNull();
    });
  });

  // ── Item 8: selectCalDay() ────────────────────────────────────────────────────

  describe('selectCalDay()', () => {
    it('sets selectedCalDay to the given ISO string when no day is selected', () => {
      component.selectedCalDay.set(null);
      component.selectCalDay('2026-06-10');
      expect(component.selectedCalDay()).toBe('2026-06-10');
    });

    it('clears selectedCalDay when the same day is selected again (toggle behaviour)', () => {
      component.selectedCalDay.set('2026-06-10');
      component.selectCalDay('2026-06-10');
      expect(component.selectedCalDay()).toBeNull();
    });

    it('switches to a different day when a new day is selected', () => {
      component.selectedCalDay.set('2026-06-10');
      component.selectCalDay('2026-06-15');
      expect(component.selectedCalDay()).toBe('2026-06-15');
    });
  });

  // ── Item 8: calDays computed ──────────────────────────────────────────────────

  describe('calDays computed', () => {
    it('generates one entry per day in the current month', () => {
      component.calYear.set(2026);
      component.calMonth.set(1); // February 2026 — 28 days
      expect(component.calDays().length).toBe(28);
    });

    it('generates 30 entries for a month with 30 days', () => {
      component.calYear.set(2026);
      component.calMonth.set(3); // April 2026 — 30 days
      expect(component.calDays().length).toBe(30);
    });

    it('each entry has the correct iso, day, and isNonWorking properties', () => {
      component.calYear.set(2026);
      component.calMonth.set(0); // January 2026 — day 1 is a Thursday
      const days = component.calDays();
      expect(days[0].iso).toBe('2026-01-01');
      expect(days[0].day).toBe(1);
      expect(days[0].isNonWorking).toBe(false); // Thursday
    });

    it('marks the days outside a Monday-to-Friday week (Saturday, Sunday) as non-working', () => {
      component.calYear.set(2026);
      component.calMonth.set(0); // January 2026: 3rd is Saturday, 4th is Sunday
      const days = component.calDays();
      expect(days[2].isNonWorking).toBe(true);  // Jan 3 — Saturday
      expect(days[3].isNonWorking).toBe(true);  // Jan 4 — Sunday
    });

    it('follows the company working week: a Mon-Sat company works Saturdays, only Sunday is non-working', () => {
      schedule.set({ days: [1, 2, 3, 4, 5, 6], hours: 8 });
      component.calYear.set(2026);
      component.calMonth.set(0);
      const days = component.calDays();
      expect(days[2].isNonWorking).toBe(false); // Jan 3 — Saturday
      expect(days[3].isNonWorking).toBe(true);  // Jan 4 — Sunday
    });

    it('populates leaves for a day when records span that date', () => {
      component.calYear.set(2026);
      component.calMonth.set(5); // June 2026
      const record = makeRecord({ startDate: '2026-06-01', endDate: '2026-06-05', status: 'approved' });
      component.records.set([record]);
      const days = component.calDays();
      // June 1–5 should have the record; June 6 should not
      expect(days[0].leaves.length).toBe(1);  // Jun 1
      expect(days[4].leaves.length).toBe(1);  // Jun 5
      expect(days[5].leaves.length).toBe(0);  // Jun 6
    });
  });
});
