import { TestBed } from '@angular/core/testing';
import { vi } from 'vitest';
import { FileSaverService } from './file-saver.service';

/**
 * WHY: every payslip and payroll file leaves the app through this one method. It must hand the browser the right name, never
 * leave a stray link in the page, and release the object URL (a payslip held in memory is a leak of pay data), but not
 * before a mobile browser has started the save.
 */
describe('FileSaverService', () => {
  let service: FileSaverService;

  beforeEach(() => {
    vi.useFakeTimers();
    TestBed.configureTestingModule({});
    service = TestBed.inject(FileSaverService);
  });

  afterEach(() => {
    vi.useRealTimers();
    vi.restoreAllMocks();
  });

  it('downloads the blob under the given name, removes its link, and releases the object URL after a second', () => {
    const create = vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:payslip');
    const revoke = vi.spyOn(URL, 'revokeObjectURL').mockImplementation(() => undefined);
    let attachedAtClick = false;
    const click = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (
      this: HTMLAnchorElement,
    ) {
      attachedAtClick = document.body.contains(this);
    });
    const blob = new Blob(['x'], { type: 'application/pdf' });

    service.save(blob, '202610-ALICE.pdf');

    expect(create).toHaveBeenCalledWith(blob);
    expect(click).toHaveBeenCalledTimes(1);
    const link = click.mock.contexts[0] as HTMLAnchorElement;
    expect(attachedAtClick).toBe(true);
    expect(link.download).toBe('202610-ALICE.pdf');
    expect(link.href).toBe('blob:payslip');
    expect(document.body.contains(link)).toBe(false);
    expect(revoke).not.toHaveBeenCalled();
    vi.advanceTimersByTime(1000);
    expect(revoke).toHaveBeenCalledWith('blob:payslip');
  });
});
