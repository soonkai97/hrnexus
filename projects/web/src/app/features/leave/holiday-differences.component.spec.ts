import { TestBed } from '@angular/core/testing';
import { of, throwError } from 'rxjs';
import {
  AuthService,
  ConfirmService,
  LeaveHolidayDifference,
  LeaveService,
  PermissionService,
  ToastService,
} from 'shared-lib';
import { HolidayDifferencesComponent } from './holiday-differences.component';

/**
 * Leave whose hours no longer match the holiday calendar.
 *
 * WHY these tests matter: this changes balances and pay of leave already recorded. The page must only ever send what
 * it showed, never the signed-in person's own leave (the server refuses the whole batch), and must load the list
 * again when the server says the figures moved.
 */
function item(overrides: Partial<LeaveHolidayDifference> = {}): LeaveHolidayDifference {
  return {
    id: 'l1',
    employeeId: 'e1',
    staffId: 'S1',
    staffName: 'Jane Doe',
    leaveType: 'annual',
    startDate: '2026-12-21',
    endDate: '2026-12-25',
    status: 'approved',
    hours: 40,
    newHours: 32,
    added: [{ date: '2026-12-25', name: 'Christmas' }],
    removed: [],
    overBalance: false,
    ...overrides,
  };
}

describe('HolidayDifferencesComponent', () => {
  let leaveSvc: {
    getHolidayDifferences: ReturnType<typeof vi.fn>;
    applyHolidays: ReturnType<typeof vi.fn>;
  };
  let toast: { success: ReturnType<typeof vi.fn>; error: ReturnType<typeof vi.fn> };
  let confirm: ReturnType<typeof vi.fn>;
  let mayManage: boolean;

  function create(items: LeaveHolidayDifference[] = [], total = items.length) {
    leaveSvc.getHolidayDifferences.mockReturnValue(of({ total, items }));
    const component = TestBed.createComponent(HolidayDifferencesComponent).componentInstance;
    component.ngOnInit();
    return component;
  }

  beforeEach(async () => {
    mayManage = true;
    leaveSvc = {
      getHolidayDifferences: vi.fn(),
      applyHolidays: vi.fn().mockReturnValue(of({ count: 1 })),
    };
    toast = { success: vi.fn(), error: vi.fn() };
    confirm = vi.fn().mockReturnValue(of(true));
    await TestBed.configureTestingModule({
      imports: [HolidayDifferencesComponent],
      providers: [
        { provide: LeaveService, useValue: leaveSvc },
        { provide: ToastService, useValue: toast },
        { provide: ConfirmService, useValue: { confirm } },
        { provide: AuthService, useValue: { user: () => ({ id: 'me' }) } },
        { provide: PermissionService, useValue: { has: () => mayManage } },
      ],
    }).compileComponents();
  });

  it('asks nothing of the server for someone who may only approve leave', () => {
    mayManage = false;
    expect(create([item()]).items()).toEqual([]);
    expect(leaveSvc.getHolidayDifferences).not.toHaveBeenCalled();
  });

  it('says which holidays make the difference', () => {
    const component = create();
    expect(component.reason(item())).toBe('Now a holiday: Christmas (25 Dec 2026)');
    expect(component.reason(item({ added: [], removed: ['2026-12-24'] }))).toBe(
      'No longer a holiday: 24 Dec 2026',
    );
  });

  it('updates everything shown except your own leave, then tells the page', () => {
    const [theirs, mine] = [item(), item({ id: 'l2', employeeId: 'me' })];
    const component = create([theirs, mine]);
    const applied = vi.fn();
    component.applied.subscribe(applied);
    leaveSvc.getHolidayDifferences.mockReturnValue(of({ total: 1, items: [mine] }));

    component.apply(component.changeable());

    expect(leaveSvc.applyHolidays).toHaveBeenCalledWith([theirs]);
    expect(applied).toHaveBeenCalledOnce();
    expect(component.items()).toEqual([mine]);
    expect(component.saving()).toBe(false);
  });

  it('changes nothing until it is confirmed', () => {
    const component = create([item()]);
    confirm.mockReturnValue(of(false));
    component.apply(component.changeable());
    expect(leaveSvc.applyHolidays).not.toHaveBeenCalled();
  });

  it('warns before charging someone more than they have left', () => {
    const component = create([item({ hours: 32, newHours: 40, overBalance: true })]);
    component.apply(component.changeable());
    expect(confirm.mock.calls[0][0].message).toContain('1 can go over the balance');
  });

  it('shows the reason and loads the figures again when the server refuses', () => {
    const component = create([item()]);
    leaveSvc.applyHolidays.mockReturnValue(
      throwError(() => ({ error: { error: 'The holidays changed.' } })),
    );
    leaveSvc.getHolidayDifferences.mockClear();

    component.apply(component.changeable());

    expect(toast.error).toHaveBeenCalledWith('The holidays changed.');
    expect(leaveSvc.getHolidayDifferences).toHaveBeenCalledOnce();
    expect(component.saving()).toBe(false);
  });

  it('says so when the list cannot be read, instead of looking as if all is well', () => {
    const component = create();
    leaveSvc.getHolidayDifferences.mockReturnValue(throwError(() => new Error('down')));
    component.load();
    expect(toast.error).toHaveBeenCalledWith('Could not check leave against the public holidays.');
  });
});
