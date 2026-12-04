import { Component, OnInit, computed, inject } from '@angular/core';
import { Button } from 'primeng/button';
import { Card } from 'primeng/card';
import { PrimeTemplate } from 'primeng/api';
import { Skeleton } from 'primeng/skeleton';
import { TableModule } from 'primeng/table';
import {
  Payslip,
  PayslipStore,
  ViewModeService,
  ViewToggleComponent,
  monthLabel,
} from 'shared-lib';

/**
 * The signed-in person's own payslips, newest month first (the list or cards). A payslip exists only for a locked month,
 * and the PDF opens with the last 6 digits of the person's IC number. The server only ever returns the person's own.
 */
@Component({
  selector: 'app-payslips',
  standalone: true,
  imports: [Button, Card, PrimeTemplate, Skeleton, TableModule, ViewToggleComponent],
  templateUrl: './payslips.component.html',
  styleUrl: './payslips.component.scss',
})
export class PayslipsComponent implements OnInit {
  private readonly store = inject(PayslipStore);
  private readonly views = inject(ViewModeService);

  /** The list (table) by default, cards on request; remembered on this device. */
  readonly viewMode = this.views.mode('payslips');

  readonly payslips = this.store.mine;
  readonly loading = this.store.mineLoading;
  readonly downloadingId = this.store.downloadingId;
  readonly empty = computed(() => !this.loading() && this.payslips().length === 0);
  readonly monthLabel = monthLabel;

  ngOnInit(): void {
    this.store.loadMine();
  }

  download(slip: Payslip): void {
    this.store.download(slip);
  }
}
