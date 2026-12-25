import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { PublicHoliday, PublicHolidayService } from './public-holiday.service';
import { DEFAULT_SCHEDULE } from '../utils/leave-hours';

/**
 * WHY these tests matter: the server does not charge leave for a public holiday. A form that shows more hours than
 * the person is charged, or lets them send a request made only of holidays, contradicts it. And when nobody has
 * entered a year, the form must say so: otherwise a holiday is charged and nobody knows why.
 */
describe('PublicHolidayService', () => {
  let service: PublicHolidayService;
  let http: HttpTestingController;
  const thisYear = new Date().getFullYear();

  const answer = (year: number, holidays: PublicHoliday[] | null) =>
    http.expectOne(`/api/public-holidays?year=${year}`).flush({
      year,
      saved: holidays !== null,
      version: holidays ? 1 : 0,
      holidays: holidays ?? [],
    });

  /** Mon 1 to Fri 5 June 2026 unless told otherwise. */
  const preview = (start = '2026-06-01', end = '2026-06-05', countsCalendarDays = false) =>
    service.preview(start, end, '09:00', '17:00', DEFAULT_SCHEDULE, countsCalendarDays);

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
    service = TestBed.inject(PublicHolidayService);
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  it('loads last, current and next year, and one failing year does not lose the others', () => {
    let done = false;
    service.load().subscribe(() => (done = true));
    answer(thisYear - 1, null);
    http
      .expectOne(`/api/public-holidays?year=${thisYear}`)
      .flush(null, { status: 500, statusText: 'Error' });
    answer(thisYear + 1, [{ date: `${thisYear + 1}-01-01`, name: 'New Year' }]);

    expect(done).toBe(true);
    expect([...service.years().keys()].sort()).toEqual([thisYear - 1, thisYear + 1]);
  });

  it('ensure() asks once for a year it does not have, and again after a failure', () => {
    service.ensure('2020-12-30', '2021-01-02');
    service.ensure('2020-12-30', '2020-12-31'); // still on its way
    answer(2020, []);
    http
      .expectOne('/api/public-holidays?year=2021')
      .flush(null, { status: 500, statusText: 'Error' });

    service.ensure('2020-12-30', '2021-01-02');

    answer(2021, []);
  });

  it('loadYear() reads a year again and passes a failure on, so the editor never starts from a wrong copy', () => {
    service.ensure('2026-06-01', '2026-06-01');
    answer(2026, []);
    let got = 0;
    service.loadYear(2026).subscribe((y) => (got = y.holidays.length));
    answer(2026, [{ date: '2026-06-03', name: 'Founders Day' }]);
    expect(got).toBe(1);
    expect(service.names().get('2026-06-03')).toBe('Founders Day');

    let failed = false;
    service.loadYear(2027).subscribe({ error: () => (failed = true) });
    http
      .expectOne('/api/public-holidays?year=2027')
      .flush(null, { status: 500, statusText: 'Error' });
    expect(failed).toBe(true);
  });

  it('save() sends the version it was loaded with, and the forms use the saved year at once', () => {
    let version = 0;
    service
      .save(2026, 3, [{ date: '2026-06-03', name: 'Founders Day' }])
      .subscribe((y) => (version = y.version));

    const req = http.expectOne('/api/public-holidays/2026');
    expect(req.request.method).toBe('PUT');
    expect(req.request.body).toEqual({
      version: 3,
      holidays: [{ date: '2026-06-03', name: 'Founders Day' }],
    });
    req.flush({ version: 4 });

    expect(version).toBe(4);
    expect(preview().hours).toBe(32);
  });

  it('a refused save changes nothing here', () => {
    let status = 0;
    service.save(2026, 1, []).subscribe({ error: (e) => (status = e.status) });
    http.expectOne('/api/public-holidays/2026').flush({}, { status: 409, statusText: 'Conflict' });
    expect(status).toBe(409);
    expect(service.years().size).toBe(0);
  });

  it('does not charge a holiday, and names it', () => {
    service.ensure('2026-06-01', '2026-06-05');
    answer(2026, [{ date: '2026-06-03', name: 'Founders Day' }]);

    expect(preview()).toEqual({
      hours: 32,
      error: '',
      notes: ['Not charged: Founders Day (3 Jun 2026).'],
    });
  });

  it('says nothing about a holiday on a day off or outside the leave', () => {
    service.ensure('2026-06-01', '2026-06-07');
    answer(2026, [
      { date: '2026-06-06', name: 'A Saturday' },
      { date: '2026-06-09', name: 'Later' },
    ]);

    expect(preview('2026-06-01', '2026-06-07')).toEqual({ hours: 40, error: '', notes: [] });
  });

  it('refuses leave made only of holidays with the reason, not as if the dates were wrong', () => {
    service.ensure('2026-06-03', '2026-06-03');
    answer(2026, [{ date: '2026-06-03', name: 'Founders Day' }]);

    const result = preview('2026-06-03', '2026-06-03');

    expect(result.hours).toBeNull();
    expect(result.error).toBe(
      'Every working day in this leave is a public holiday, so no leave is needed.',
    );
    expect(preview('2026-06-06', '2026-06-07').error).toBe(
      'Choose at least one working day and valid times.',
    );
  });

  it('charges a calendar-day type for the holiday too, and never mentions the calendar', () => {
    service.ensure('2026-06-01', '2026-06-05');
    answer(2026, [{ date: '2026-06-03', name: 'Founders Day' }]);

    expect(preview('2026-06-01', '2026-06-05', true)).toEqual({ hours: 40, error: '', notes: [] });
  });

  it('says when a year of the leave has not been entered, but not when it is empty or did not load', () => {
    expect(preview('2026-12-28', '2027-01-05').notes).toEqual([]); // nothing loaded yet
    service.ensure('2026-12-28', '2027-01-05');
    answer(2026, []);
    answer(2027, null);

    expect(preview('2026-12-28', '2027-01-05')).toEqual({
      hours: 56,
      error: '',
      notes: [
        'The public holidays of 2027 are not entered yet, so a holiday then would be charged.',
      ],
    });
  });
});
