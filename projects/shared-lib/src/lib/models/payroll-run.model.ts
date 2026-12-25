/** The steps a month's payroll run goes through. */
export type PayrollRunState = 'draft' | 'submitted' | 'approved' | 'locked';

export interface PayrollWarning {
  code: string;
  message: string;
  blocking: boolean;
}

/** One line of a payslip (earning, deduction, contribution). The amount is never negative; the section says which way it counts. */
export interface PayrollItemLine {
  type: string;
  section: string;
  description: string;
  amount: number;
}

export interface PayrollUnpaidDay {
  date: string;
  days: number;
  amount: number;
}

/** One person's line of a run. Dates are 'yyyy-MM-dd'. Money is only displayed here, never calculated. */
export interface PayrollRunLine {
  employeeId: string;
  staffId: string;
  name: string;
  excluded: boolean;
  excludedReason: string | null;
  pcb: number | null;
  calculated: boolean;
  gross: number;
  net: number;
  employerCost: number;
  unappliedDeductions: number;
  warnings: PayrollWarning[];
  items: PayrollItemLine[];
  unpaidDays: PayrollUnpaidDay[];
  signedOffBy: string | null;
  signedOffByName: string | null;
  signedOffAt: string | null;
  /** Whether the signed-in person may sign this line now (the server decides; the page never works it out). */
  canSignOff: boolean;
}

export type PayrollRunAction =
  | 'edit-lines'
  | 'recalculate'
  | 'submit'
  | 'delete'
  | 'signoff-all'
  | 'approve'
  | 'return'
  | 'lock'
  | 'reopen'
  | 'export';

/** The files a locked run can be turned into (the server's `exports/{kind}` route). */
export type PayrollExportKind = 'summary' | 'bank' | 'epf' | 'socso' | 'eis' | 'pcb';

export interface PayrollExportOption {
  kind: PayrollExportKind;
  label: string;
  hint: string;
  /** A file that leaves the company: the first one taken closes the month, so it can no longer be reopened. */
  closesMonth: boolean;
}

export const PAYROLL_EXPORTS: readonly PayrollExportOption[] = [
  {
    kind: 'summary',
    label: 'Summary',
    hint: "Every person's pay in one sheet. Internal; does not close the month.",
    closesMonth: false,
  },
  {
    kind: 'bank',
    label: 'Bank file',
    hint: 'Whom to pay and how much. People with no bank account on file are left out. Upload it as it is: opening and saving it in Excel can change account numbers.',
    closesMonth: true,
  },
  {
    kind: 'epf',
    label: 'EPF',
    hint: 'EPF taken from each person and from the employer.',
    closesMonth: true,
  },
  {
    kind: 'socso',
    label: 'SOCSO',
    hint: 'SOCSO taken from each person and from the employer.',
    closesMonth: true,
  },
  {
    kind: 'eis',
    label: 'EIS',
    hint: 'EIS taken from each person and from the employer.',
    closesMonth: true,
  },
  { kind: 'pcb', label: 'PCB', hint: 'The monthly tax deducted, as entered.', closesMonth: true },
];

/** A downloaded payroll file: its bytes, the name the server gave it, and how many people the bank file could not pay. */
export interface PayrollExportResult {
  blob: Blob;
  fileName: string;
  omitted: number;
}

export interface PayrollRunStep {
  action: string;
  staffId: string;
  name: string;
  at: string;
  reason: string | null;
}

export interface PayrollRunSummary {
  id: string;
  year: number;
  month: number;
  state: PayrollRunState;
  /** Counts every change; sent back with each action so a stale page is refused. */
  version: number;
  people: number;
  leftOut: number;
  signedOff: number;
  totalGross: number;
  totalNet: number;
  totalEmployerCost: number;
  createdAt: string;
  exportedAt: string | null;
}

export interface NotInRun {
  employeeId: string;
  staffId: string;
  name: string;
  reason: string;
}

/** A correction to an earlier, locked month offered in a draft run (a leave approved or withdrawn after that month was paid). */
export interface PayrollAdjustment {
  id: string;
  employeeId: string;
  staffId: string;
  name: string;
  /** "refund" adds pay back; "recovery" takes pay back. Days and amount are always positive. */
  kind: 'refund' | 'recovery';
  /** 0 when only the dates of the leave changed, so the number of days does not explain the amount. */
  days: number;
  amount: number;
  sourceYear: number;
  sourceMonth: number;
  /** "proposed" waits for a decision; "kept" is a line on the person's pay; "dismissed" changes nothing. */
  status: 'proposed' | 'kept' | 'dismissed';
}

export interface PayrollRunDetail {
  summary: PayrollRunSummary;
  calculatorVersion: string;
  divisor: number;
  hoursPerWorkingDay: number;
  deductionCapRate: number;
  lines: PayrollRunLine[];
  steps: PayrollRunStep[];
  /** Rate rows the figures rest on that the accountant has not verified; approval is refused while any exist. */
  unverifiedRates: string[];
  notInRun: NotInRun[];
  /** What the signed-in person may do with this run right now. The page draws only these buttons. */
  allowedActions: PayrollRunAction[];
  adjustments: PayrollAdjustment[];
}

/** A manager's view of one run: only the lines of the people who report to them. */
export interface PayrollTeam {
  runId: string;
  year: number;
  month: number;
  state: PayrollRunState;
  version: number;
  lines: PayrollRunLine[];
}

/** A run that has people who report to the signed-in manager (no money). */
export interface PayrollTeamRun {
  runId: string;
  year: number;
  month: number;
  state: PayrollRunState;
  lines: number;
  toSign: number;
}

export interface UpdateRunLineRequest {
  pcb: number | null;
  excluded: boolean;
  excludedReason: string | null;
  expectedVersion: number;
}

/** A recurring allowance or deduction on one person's pay. */
export interface PayItem {
  id: string;
  kind: 'allowance' | 'deduction';
  reason: string;
  amount: number;
  countsForEpf: boolean;
  countsForSocsoEis: boolean;
  priority: number;
  from: string;
  to: string | null;
  createdAt: string;
  /** A submitted or locked run used it: it can be ended but no longer deleted. */
  inUse: boolean;
}

export interface AddPayItemRequest {
  kind: 'allowance' | 'deduction';
  reason: string;
  amount: number;
  countsForEpf: boolean;
  countsForSocsoEis: boolean;
  priority: number;
  from: string;
  to: string | null;
}
