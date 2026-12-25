import { TestBed } from '@angular/core/testing';
import { signal } from '@angular/core';
import { Subject, of, throwError } from 'rxjs';
import {
  ConfirmService,
  CompanyPolicyService,
  DEFAULT_SCHEDULE,
  PublicHoliday,
  PublicHolidayService,
  ToastService,
} from 'shared-lib';
import { HolidaysEditorComponent } from './holidays-editor.component';

/**
 * WHY these tests matter: everyone's leave is charged by these dates. A wrong or doubled date must be caught before
 * saving, a save from a stale page must not drop a colleague's holiday, and turning to another year must not
 * silently throw away what was typed.
 */
describe('HolidaysEditorComponent', () => {
  const thisYear = new Date().getFullYear();
  const newYear = { date: `${thisYear}-01-01`, name: 'New Year' };
  let component: HolidaysEditorComponent;
  let holidays: { loadYear: ReturnType<typeof vi.fn>; save: ReturnType<typeof vi.fn> };
  let toast: { success: ReturnType<typeof vi.fn> };
  let confirm: { confirm: ReturnType<typeof vi.fn> };

  const yearOf = (year: number, list: PublicHoliday[], version = 2) => ({
    year,
    saved: version > 0,
    version,
    holidays: list,
  });

  beforeEach(() => {
    holidays = {
      loadYear: vi.fn((y: number) => of(yearOf(y, y === thisYear ? [newYear] : [], 2))),
      save: vi.fn((y: number, v: number, list: PublicHoliday[]) => of(yearOf(y, list, v + 1))),
    };
    toast = { success: vi.fn() };
    confirm = { confirm: vi.fn(() => of(true)) };
    TestBed.configureTestingModule({
      providers: [
        { provide: PublicHolidayService, useValue: holidays },
        { provide: CompanyPolicyService, useValue: { schedule: signal(DEFAULT_SCHEDULE) } },
        { provide: ToastService, useValue: toast },
        { provide: ConfirmService, useValue: confirm },
      ],
    });
    // Do NOT call detectChanges(): the logic is on the class.
    component = TestBed.createComponent(HolidaysEditorComponent).componentInstance;
    component.ngOnInit();
  });

  const type = (row: Partial<PublicHoliday>) => {
    component.add();
    Object.assign(component.rows[component.rows.length - 1]!, row);
  };

  it('opens on this year with nothing unsaved', () => {
    expect(component.year()).toBe(thisYear);
    expect(component.rows).toEqual([newYear]);
    expect(component.loading()).toBe(false);
    expect(component.hasUnsavedChanges()).toBe(false);
  });

  it('saves the whole year in date order against the version it loaded, then has nothing unsaved', () => {
    component.rows = [];
    type({ date: `${thisYear}-08-31`, name: '  National Day ' });
    type(newYear);
    expect(component.hasUnsavedChanges()).toBe(true);

    component.save();

    const sorted = [newYear, { date: `${thisYear}-08-31`, name: 'National Day' }];
    expect(holidays.save).toHaveBeenCalledWith(thisYear, 2, sorted);
    expect(component.rows).toEqual(sorted);
    expect(component.hasUnsavedChanges()).toBe(false);
    expect(toast.success).toHaveBeenCalled();

    component.remove(component.rows[0]!);
    component.save();
    expect(holidays.save).toHaveBeenLastCalledWith(thisYear, 3, [sorted[1]]);
  });

  it.each([
    [{ date: '', name: 'No date' }, 'Choose a date for each holiday.'],
    [
      { date: `${thisYear}-05-01`, name: '  ' },
      'Give each holiday a name of at most 100 characters.',
    ],
    [
      { date: `${thisYear}-05-01`, name: 'x'.repeat(101) },
      'Give each holiday a name of at most 100 characters.',
    ],
    [{ date: `${thisYear}-01-01`, name: 'Twice' }, '1 Jan'],
    [{ date: `${thisYear + 1}-01-01`, name: 'Next year' }, `is not in ${thisYear}`],
  ])('refuses %j before it reaches the server', (row, message) => {
    type(row);
    expect(component.rowsError()).toContain(message);
    component.save();
    expect(component.error()).toContain(message);
    expect(holidays.save).not.toHaveBeenCalled();
  });

  it('says that a holiday on a day off changes no leave, but lets it be saved', () => {
    expect(component.rowHint({ date: '2026-06-06', name: 'x' })).toContain('Saturday');
    expect(component.rowHint({ date: '2026-06-03', name: 'x' })).toBe('');
    expect(component.rowHint({ date: '', name: '' })).toBe('');
  });

  it('points out a year with fewer than 11 holidays without blocking the save', () => {
    expect(component.countHint()).toContain('11');
    component.rows = Array.from({ length: 11 }, (_, i) => ({
      date: `${thisYear}-03-${String(i + 1).padStart(2, '0')}`,
      name: 'Day',
    }));
    expect(component.countHint()).toBe('');
    component.rows = [];
    expect(component.countHint()).toBe(''); // the empty list says that itself
  });

  it('asks before leaving a year with unsaved changes, and stays when the person says no', () => {
    type({ date: `${thisYear}-05-01`, name: 'Workers Day' });
    confirm.confirm.mockReturnValue(of(false));
    component.changeYear(1);
    expect(component.year()).toBe(thisYear);
    expect(component.rows).toHaveLength(2);

    confirm.confirm.mockReturnValue(of(true));
    component.changeYear(1);
    expect(component.year()).toBe(thisYear + 1);
    expect(component.rows).toEqual([]);
  });

  it('changes year without asking when nothing is unsaved, and never past what the server accepts', () => {
    component.changeYear(1);
    expect(confirm.confirm).not.toHaveBeenCalled();
    expect(holidays.loadYear).toHaveBeenLastCalledWith(thisYear + 1);
    component.changeYear(5000);
    expect(component.year()).toBe(thisYear + 1);
  });

  it('a stale save keeps what was typed and offers the current holidays', () => {
    holidays.save.mockReturnValue(
      throwError(() => ({ status: 409, error: { error: 'Changed by someone else.' } })),
    );
    type({ date: `${thisYear}-05-01`, name: 'Workers Day' });
    component.save();

    expect(component.conflict()).toBe(true);
    expect(component.error()).toBe('Changed by someone else.');
    expect(component.rows).toHaveLength(2);
    expect(component.saving()).toBe(false);

    component.load();
    expect(component.conflict()).toBe(false);
    expect(component.rows).toEqual([newYear]);
  });

  it('keeps what was typed while a save was still running, as unsaved', () => {
    const answer = new Subject<ReturnType<typeof yearOf>>();
    holidays.save.mockReturnValue(answer);
    type({ date: `${thisYear}-05-01`, name: 'Workers Day' });
    component.save();
    type({ date: `${thisYear}-08-31`, name: 'National Day' });
    answer.next(yearOf(thisYear, [newYear, { date: `${thisYear}-05-01`, name: 'Workers Day' }], 3));

    expect(component.rows.map((r) => r.name)).toEqual(['New Year', 'Workers Day', 'National Day']);
    expect(component.hasUnsavedChanges()).toBe(true);
    component.save();
    expect(holidays.save).toHaveBeenLastCalledWith(thisYear, 3, component.rows);
  });

  it('a year that fails to load cannot be edited, so an empty list never overwrites it', () => {
    holidays.loadYear.mockReturnValue(throwError(() => ({ status: 500 })));
    component.changeYear(1);
    expect(component.year()).toBe(thisYear + 1);
    expect(component.loadFailed()).toBe(true);
    component.save();
    expect(holidays.save).not.toHaveBeenCalled();
  });
});
