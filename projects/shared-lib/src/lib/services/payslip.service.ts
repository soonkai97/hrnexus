import { Injectable, inject } from '@angular/core';
import { HttpClient, HttpParams } from '@angular/common/http';
import { Observable } from 'rxjs';
import { Payslip, PayslipRegisterRow } from '../models/payslip.model';
import { blobErrorAsJson } from '../utils/blob-http';

/**
 * Payslips. Anyone signed in lists and downloads their own; the register of a month and anyone else's payslip need
 * payroll.view on the server. The file is a PDF that opens only with a password (the last 6 digits of the IC number).
 */
@Injectable({ providedIn: 'root' })
export class PayslipService {
  private readonly http = inject(HttpClient);
  private readonly base = '/api/payslips';

  mine(): Observable<Payslip[]> {
    return this.http.get<Payslip[]>(`${this.base}/mine`);
  }

  register(year: number, month: number): Observable<PayslipRegisterRow[]> {
    const params = new HttpParams().set('year', year).set('month', month);
    return this.http.get<PayslipRegisterRow[]>(`${this.base}/register`, { params });
  }

  /** The locked PDF. A refusal is turned back into a normal error so the page can show the server's reason. */
  file(id: string): Observable<Blob> {
    return this.http
      .get(`${this.base}/${id}/file`, { responseType: 'blob' })
      .pipe(blobErrorAsJson<Blob>());
  }
}
