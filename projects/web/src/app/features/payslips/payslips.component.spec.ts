import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideRouter } from '@angular/router';
import { signal } from '@angular/core';
import { MessageService, ConfirmationService } from 'primeng/api';
import { describe, it, expect, beforeEach, vi } from 'vitest';
import { Payslip, PayslipStore } from 'shared-lib';
import { PayslipsComponent } from './payslips.component';

/**
 * My payslips.
 *
 * WHY these tests matter: this is the one page where a person gets their own pay record. It must load the person's list on
 * entry, say plainly when there is nothing yet (a month that is not locked has no payslip), and hand the chosen payslip to the
 * store, which fetches it; the page itself never touches the API.
 */
describe('PayslipsComponent', () => {
  const slip: Payslip = {
    id: 'p1',
    number: '202610-ALICE',
    year: 2026,
    month: 10,
    issuedAt: '2026-11-14T09:00:00Z',
  };
  let store: {
    mine: ReturnType<typeof signal<Payslip[]>>;
    mineLoading: ReturnType<typeof signal<boolean>>;
    downloadingId: ReturnType<typeof signal<string | null>>;
    loadMine: ReturnType<typeof vi.fn>;
    download: ReturnType<typeof vi.fn>;
  };

  function create(): PayslipsComponent {
    return TestBed.createComponent(PayslipsComponent).componentInstance;
  }

  beforeEach(async () => {
    store = {
      mine: signal<Payslip[]>([slip]),
      mineLoading: signal(false),
      downloadingId: signal<string | null>(null),
      loadMine: vi.fn(),
      download: vi.fn(),
    };
    await TestBed.configureTestingModule({
      imports: [PayslipsComponent],
      providers: [
        provideHttpClient(),
        provideRouter([]),
        { provide: PayslipStore, useValue: store },
        MessageService,
        ConfirmationService,
      ],
    }).compileComponents();
  });

  it('loads the person’s own payslips on entry', () => {
    create().ngOnInit();
    expect(store.loadMine).toHaveBeenCalledOnce();
  });

  it('shows the empty message only after loading finished with nothing', () => {
    store.mine.set([]);
    store.mineLoading.set(true);
    const c = create();
    expect(c.empty()).toBe(false); // still loading: the skeleton shows, not "no payslip"
    store.mineLoading.set(false);
    expect(c.empty()).toBe(true);
  });

  it('does not show the empty message when there are payslips', () => {
    expect(create().empty()).toBe(false);
  });

  it('hands the chosen payslip to the store to download', () => {
    create().download(slip);
    expect(store.download).toHaveBeenCalledWith(slip);
  });

  it('labels a month in fixed English, not by the browser locale', () => {
    expect(create().monthLabel(2026, 10)).toBe('October 2026');
  });
});
