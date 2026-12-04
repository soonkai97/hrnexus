import { TestBed } from '@angular/core/testing';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideHttpClient } from '@angular/common/http';
import { describe, it, expect, beforeEach, afterEach } from 'vitest';
import { PayslipService } from './payslip.service';

/**
 * WHY these tests matter: a payslip is fetched by id from a route the server guards, and the page shows the server's
 * reason when it refuses (for example "no IC number on file"). With a blob response the reason arrives as a Blob, so a
 * service that does not read it would leave the person with a blank error.
 */
describe('PayslipService', () => {
  let service: PayslipService;
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [PayslipService, provideHttpClient(), provideHttpClientTesting()],
    });
    service = TestBed.inject(PayslipService);
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  it('mine() GETs only the signed-in person’s payslips', () => {
    service.mine().subscribe();
    const req = http.expectOne('/api/payslips/mine');
    expect(req.request.method).toBe('GET');
    req.flush([]);
  });

  it('register() asks for one month', () => {
    service.register(2026, 10).subscribe();
    const req = http.expectOne((r) => r.url === '/api/payslips/register');
    expect(req.request.params.get('year')).toBe('2026');
    expect(req.request.params.get('month')).toBe('10');
    req.flush([]);
  });

  it('file() downloads the PDF as a blob', () => {
    let blob: Blob | undefined;
    service.file('p1').subscribe((b) => (blob = b));
    const req = http.expectOne('/api/payslips/p1/file');
    expect(req.request.responseType).toBe('blob');
    req.flush(new Blob(['%PDF-'], { type: 'application/pdf' }));
    expect(blob?.size).toBe(5);
  });

  it('file() turns a refusal into an error that carries the server’s reason', async () => {
    const failed = new Promise<{ status: number; error: { error: string } }>((resolve) =>
      service.file('p1').subscribe({ error: (e) => resolve(e) }),
    );
    http
      .expectOne('/api/payslips/p1/file')
      .flush(new Blob([JSON.stringify({ error: 'No IC number on file.' })]), {
        status: 409,
        statusText: 'Conflict',
      });
    const e = await failed;
    expect(e.status).toBe(409);
    expect(e.error.error).toBe('No IC number on file.');
  });
});
