import { TestBed } from '@angular/core/testing';
import { of, throwError } from 'rxjs';
import { describe, it, expect, beforeEach, vi } from 'vitest';
import { PayslipStore } from './payslip.store';
import { PayslipService } from '../services/payslip.service';
import { ToastService } from '../services/toast.service';
import { FileSaverService } from '../services/file-saver.service';

const slip = {
  id: 'p1',
  number: '202610-ALICE',
  year: 2026,
  month: 10,
  issuedAt: '2026-11-14T09:00:00Z',
};

/**
 * WHY these tests matter: the page only reads these signals. A download that never clears its busy flag would leave the
 * button spinning for ever, and a refusal ("no IC number on file") must reach the person instead of failing silently.
 */
describe('PayslipStore', () => {
  let svc: {
    mine: ReturnType<typeof vi.fn>;
    register: ReturnType<typeof vi.fn>;
    file: ReturnType<typeof vi.fn>;
  };
  let toast: { error: ReturnType<typeof vi.fn> };
  let files: { save: ReturnType<typeof vi.fn> };
  let store: PayslipStore;

  beforeEach(() => {
    svc = {
      mine: vi.fn().mockReturnValue(of([slip])),
      register: vi.fn().mockReturnValue(of([])),
      file: vi.fn().mockReturnValue(of(new Blob(['x']))),
    };
    toast = { error: vi.fn() };
    files = { save: vi.fn() };
    TestBed.configureTestingModule({
      providers: [
        PayslipStore,
        { provide: PayslipService, useValue: svc },
        { provide: ToastService, useValue: toast },
        { provide: FileSaverService, useValue: files },
      ],
    });
    store = TestBed.inject(PayslipStore);
  });

  it('loadMine() fills the list and stops the loading state', () => {
    store.loadMine();
    expect(store.mine()).toEqual([slip]);
    expect(store.mineLoading()).toBe(false);
  });

  it('loadMine() shows the failure and stops loading', () => {
    svc.mine.mockReturnValue(throwError(() => ({ error: { error: 'Boom.' } })));
    store.loadMine();
    expect(toast.error).toHaveBeenCalledWith('Boom.');
    expect(store.mineLoading()).toBe(false);
  });

  it('loadRegister() asks for the month and keeps the rows', () => {
    const row = { ...slip, staffId: 'ALICE', name: 'Alice' };
    svc.register.mockReturnValue(of([row]));
    store.loadRegister(2026, 10);
    expect(svc.register).toHaveBeenCalledWith(2026, 10);
    expect(store.register()).toEqual([row]);
    expect(store.registerLoading()).toBe(false);
  });

  it('loadRegister() clears the rows when the month is refused so another month’s pay is never shown', () => {
    svc.register.mockReturnValue(of([{ ...slip, staffId: 'ALICE', name: 'Alice' }]));
    store.loadRegister(2026, 10);
    svc.register.mockReturnValue(throwError(() => ({ error: { error: 'Not allowed.' } })));
    store.loadRegister(2026, 9);
    expect(store.register()).toEqual([]);
    expect(toast.error).toHaveBeenCalledWith('Not allowed.');
  });

  it('download() saves the PDF under the payslip number and clears the busy flag', () => {
    store.download(slip);
    expect(svc.file).toHaveBeenCalledWith('p1');
    expect(files.save).toHaveBeenCalledWith(expect.any(Blob), '202610-ALICE.pdf');
    expect(store.downloadingId()).toBeNull();
  });

  it('download() shows the server’s reason and clears the busy flag when it is refused', () => {
    svc.file.mockReturnValue(throwError(() => ({ error: { error: 'No IC number on file.' } })));
    store.download(slip);
    expect(toast.error).toHaveBeenCalledWith('No IC number on file.');
    expect(files.save).not.toHaveBeenCalled();
    expect(store.downloadingId()).toBeNull();
  });
});
