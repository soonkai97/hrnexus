import { Component, OnInit, computed, inject } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Button } from 'primeng/button';
import { Card } from 'primeng/card';
import { InputNumber } from 'primeng/inputnumber';
import { PrimeTemplate } from 'primeng/api';
import { Select } from 'primeng/select';
import { Skeleton } from 'primeng/skeleton';
import { TableModule } from 'primeng/table';
import {
  PayslipRegisterRow,
  PayslipStore,
  ViewModeService,
  ViewToggleComponent,
  monthLabel,
} from 'shared-lib';

const MONTH_NAMES = [
  'January',
  'February',
  'March',
  'April',
  'May',
  'June',
  'July',
  'August',
  'September',
  'October',
  'November',
  'December',
];

/**
 * Every payslip issued for one month, for someone who may see payroll (payroll.view). It shows who has one, never an
 * amount; the PDF is locked with the person's own IC number. Opens on last month, the month most people are paying.
 */
@Component({
  selector: 'app-payslip-register',
  standalone: true,
  imports: [
    FormsModule,
    Button,
    Card,
    InputNumber,
    PrimeTemplate,
    Select,
    Skeleton,
    TableModule,
    ViewToggleComponent,
  ],
  templateUrl: './payslip-register.component.html',
  styleUrl: './payslip-register.component.scss',
})
export class PayslipRegisterComponent implements OnInit {
  private readonly store = inject(PayslipStore);
  private readonly views = inject(ViewModeService);

  /** The list (table) by default, cards on request; remembered on this device. */
  readonly viewMode = this.views.mode('payslip-register');

  readonly rows = this.store.register;
  readonly loading = this.store.registerLoading;
  readonly downloadingId = this.store.downloadingId;
  readonly empty = computed(() => !this.loading() && this.rows().length === 0);

  readonly monthOptions = MONTH_NAMES.map((label, i) => ({ label, value: i + 1 }));
  readonly monthLabel = monthLabel;
  month = 1;
  year = 2026;

  ngOnInit(): void {
    const now = new Date();
    const last = new Date(now.getFullYear(), now.getMonth() - 1, 1);
    this.year = last.getFullYear();
    this.month = last.getMonth() + 1;
    this.load();
  }

  get isMonthValid(): boolean {
    return (
      Number.isInteger(this.year) &&
      this.year >= 2000 &&
      this.year <= 2200 &&
      this.month >= 1 &&
      this.month <= 12
    );
  }

  /** Reads the chosen month; a month that is not valid is not sent. */
  load(): void {
    if (!this.isMonthValid) return;
    this.store.loadRegister(this.year, this.month);
  }

  download(row: PayslipRegisterRow): void {
    this.store.download(row);
  }
}
