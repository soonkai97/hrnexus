import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideRouter } from '@angular/router';
import { signal } from '@angular/core';
import { MessageService, ConfirmationService } from 'primeng/api';
import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest';
import { PayslipRegisterRow, PayslipStore } from 'shared-lib';
import { PayslipRegisterComponent } from './payslip-register.component';

/**
 * The payslip register.
 *
 * WHY these tests matter: this page lists everyone's payslips for a month, so it must ask the server for exactly the month
 * on screen (a wrong month would show the wrong people's records), never send an invalid month, and hand a download to the
 * store. Whether the viewer may see it at all is decided by the server and the route guard.
 */
describe('PayslipRegisterComponent', () => {
  const row: PayslipRegisterRow = {
    id: 'p1',
    number: '202610-ALICE',
    year: 2026,
    month: 10,
    issuedAt: '2026-11-14T09:00:00Z',
    staffId: 'ALICE',
    name: 'Alice Tan',
  };
  let store: {
    register: ReturnType<typeof signal<PayslipRegisterRow[]>>;
    registerLoading: ReturnType<typeof signal<boolean>>;
    downloadingId: ReturnType<typeof signal<string | null>>;
    loadRegister: ReturnType<typeof vi.fn>;
    download: ReturnType<typeof vi.fn>;
  };

  function create(): PayslipRegisterComponent {
    return TestBed.createComponent(PayslipRegisterComponent).componentInstance;
  }

  beforeEach(async () => {
    vi.useFakeTimers();
    vi.setSystemTime(new Date(2026, 10, 14, 9, 0, 0)); // 14 Nov 2026: last month is October
    store = {
      register: signal<PayslipRegisterRow[]>([row]),
      registerLoading: signal(false),
      downloadingId: signal<string | null>(null),
      loadRegister: vi.fn(),
      download: vi.fn(),
    };
    await TestBed.configureTestingModule({
      imports: [PayslipRegisterComponent],
      providers: [
        provideHttpClient(),
        provideRouter([]),
        { provide: PayslipStore, useValue: store },
        MessageService,
        ConfirmationService,
      ],
    }).compileComponents();
  });

  afterEach(() => vi.useRealTimers());

  it('opens on last month, the month most people are paying', () => {
    const c = create();
    c.ngOnInit();
    expect(store.loadRegister).toHaveBeenCalledWith(2026, 10);
  });

  it('opens on December of last year in January', () => {
    vi.setSystemTime(new Date(2027, 0, 5));
    const c = create();
    c.ngOnInit();
    expect(store.loadRegister).toHaveBeenCalledWith(2026, 12);
  });

  it('asks for the month chosen on screen', () => {
    const c = create();
    c.month = 3;
    c.year = 2026;
    c.load();
    expect(store.loadRegister).toHaveBeenCalledWith(2026, 3);
  });

  it('does not send a month that is not valid', () => {
    const c = create();
    c.month = 13;
    c.load();
    c.month = 5;
    c.year = 1999;
    c.load();
    expect(store.loadRegister).not.toHaveBeenCalled();
  });

  it('says there is nothing only after loading finished with no rows', () => {
    store.register.set([]);
    store.registerLoading.set(true);
    const c = create();
    expect(c.empty()).toBe(false);
    store.registerLoading.set(false);
    expect(c.empty()).toBe(true);
  });

  it('hands the chosen payslip to the store to download', () => {
    create().download(row);
    expect(store.download).toHaveBeenCalledWith(row);
  });
});
