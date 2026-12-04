/** A payslip in a list. There is no amount: the figures are only in the PDF, which opens with a password. */
export interface Payslip {
  id: string;
  /** `YYYYMM-<staffId>`, the number printed on the PDF. */
  number: string;
  year: number;
  month: number;
  issuedAt: string;
}

/** A payslip in the payroll register: whose it is as well. */
export interface PayslipRegisterRow extends Payslip {
  staffId: string;
  name: string;
}
