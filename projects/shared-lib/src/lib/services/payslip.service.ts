import { Injectable, inject } from '@angular/core';
import { HttpClient, HttpErrorResponse, HttpParams } from '@angular/common/http';
import { Observable, catchError, from, switchMap, throwError } from 'rxjs';
import { Payslip, PayslipRegisterRow } from '../models/payslip.model';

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
    return this.http.get(`${this.base}/${id}/file`, { responseType: 'blob' }).pipe(
      catchError((err: unknown) => {
        // With responseType 'blob' even a JSON error body arrives as a Blob; read it so `{ error }` is available as usual.
        if (err instanceof HttpErrorResponse && err.error instanceof Blob) {
          return from(err.error.text()).pipe(
            switchMap((text) =>
              throwError(
                () =>
                  new HttpErrorResponse({
                    error: parseJson(text),
                    status: err.status,
                    statusText: err.statusText,
                    url: err.url ?? undefined,
                  }),
              ),
            ),
          );
        }
        return throwError(() => err);
      }),
    );
  }
}

function parseJson(text: string): unknown {
  try {
    return JSON.parse(text);
  } catch {
    return { error: text };
  }
}
