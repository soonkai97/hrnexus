import { Injectable, inject, signal } from '@angular/core';
import { PayslipService } from '../services/payslip.service';
import { ToastService } from '../services/toast.service';
import { apiErrorMessage } from '../auth/error.interceptor';
import { Payslip, PayslipRegisterRow } from '../models/payslip.model';
import { FileSaverService } from '../services/file-saver.service';

/**
 * Payslips: a person's own list, the payroll register of one month, and the download of a locked PDF. The page reads
 * these signals and calls these methods; it never calls the API. A refusal is shown as a toast with the server's reason.
 */
@Injectable({ providedIn: 'root' })
export class PayslipStore {
  private readonly svc = inject(PayslipService);
  private readonly toast = inject(ToastService);
  private readonly files = inject(FileSaverService);

  readonly #mine = signal<Payslip[]>([]);
  readonly #mineLoading = signal(true);
  readonly #register = signal<PayslipRegisterRow[]>([]);
  readonly #registerLoading = signal(true);
  readonly #downloadingId = signal<string | null>(null);

  readonly mine = this.#mine.asReadonly();
  readonly mineLoading = this.#mineLoading.asReadonly();
  readonly register = this.#register.asReadonly();
  readonly registerLoading = this.#registerLoading.asReadonly();
  /** The id of the payslip being fetched, so only that button shows a spinner. */
  readonly downloadingId = this.#downloadingId.asReadonly();

  private registerKey = '';

  loadMine(): void {
    this.#mineLoading.set(true);
    this.svc.mine().subscribe({
      next: (rows) => {
        this.#mine.set(rows);
        this.#mineLoading.set(false);
      },
      error: (e: unknown) => {
        this.toast.error(apiErrorMessage(e) ?? 'Failed to load your payslips.');
        this.#mineLoading.set(false);
      },
    });
  }

  /** The register of one month. An answer for a month the page has since left is dropped. */
  loadRegister(year: number, month: number): void {
    const key = `${year}-${month}`;
    this.registerKey = key;
    this.#registerLoading.set(true);
    this.svc.register(year, month).subscribe({
      next: (rows) => {
        if (key !== this.registerKey) return;
        this.#register.set(rows);
        this.#registerLoading.set(false);
      },
      error: (e: unknown) => {
        if (key !== this.registerKey) return;
        this.#register.set([]);
        this.toast.error(apiErrorMessage(e) ?? 'Failed to load the payslips.');
        this.#registerLoading.set(false);
      },
    });
  }

  /** Fetches the locked PDF and hands it to the browser. One download at a time. */
  download(slip: Payslip): void {
    if (this.#downloadingId() !== null) return;
    this.#downloadingId.set(slip.id);
    this.svc.file(slip.id).subscribe({
      next: (blob) => this.files.save(blob, `${slip.number}.pdf`),
      error: (e: unknown) => {
        this.toast.error(apiErrorMessage(e) ?? 'Failed to download the payslip.');
        this.#downloadingId.set(null);
      },
      complete: () => this.#downloadingId.set(null),
    });
  }
}
