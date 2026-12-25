import { test, expect, type APIRequestContext } from '@playwright/test';
import { ADMIN, STAFF, loginAdmin } from '../shared/helpers';

/**
 * Public holidays, from the page to the hours people are charged (Phase 7s).
 *
 * WHY: a holiday must not cost leave, but typing one in must never move hours somebody already has; only the explicit
 * update may. Everything here runs against the real server.
 *
 * The calendar is GLOBAL and a year that was saved can be emptied but never "un-saved" (an empty saved year means "no
 * holidays", which silences the reminder to enter them). So this runs in 2001, a year nobody uses, and empties it again.
 * (A far year ahead would not do: leave starts at most one year from now.)
 */
const BASE = process.env['BASE_URL'] ?? 'http://localhost:8080';
const YEAR = 2001;
// A Monday to Friday week in January 2001; the holiday is its Wednesday.
const MONDAY = '2001-01-15';
const WEDNESDAY = '2001-01-17';
const FRIDAY = '2001-01-19';
const NAME = 'E2E Holiday';

interface HolidayYear {
  version: number;
  holidays: { date: string; name: string }[];
}
interface Leave {
  id: string;
  startDate: string;
  hours: number;
}

const login = (ctx: APIRequestContext, staffId: string, password: string) =>
  ctx.post('/api/auth/login', { data: { staffId, password } });

async function getYear(ctx: APIRequestContext): Promise<HolidayYear> {
  const res = await ctx.get(`/api/public-holidays?year=${YEAR}`);
  expect(res.ok(), 'GET /api/public-holidays').toBeTruthy();
  return (await res.json()) as HolidayYear;
}

const putYear = (ctx: APIRequestContext, version: number, holidays: HolidayYear['holidays']) =>
  ctx.put(`/api/public-holidays/${YEAR}`, { data: { version, holidays } });

test.describe.serial('Public holidays', () => {
  let adminApi: APIRequestContext;
  let employeeApi: APIRequestContext;
  let original: HolidayYear['holidays'];
  let employeeId: string;

  /** An administrator records unpaid leave (it needs no balance) for the employee; people cannot ask for the past. */
  const record = (startDate: string, endDate: string) =>
    adminApi.post('/api/admin/leave', {
      data: { employeeId, leaveType: 'unpaid', startDate, endDate, hours: 0, notes: 'e2e' },
    });

  async function recordTheWeek(): Promise<string> {
    const res = await record(MONDAY, FRIDAY);
    expect(res.ok(), `record (${res.status()}): ${await res.text()}`).toBeTruthy();
    return ((await res.json()) as { id: string }).id;
  }

  /** Deletes every leave the employee has in the test year, also from a run that was stopped half way. */
  async function removeLeave(): Promise<void> {
    const mine = (await (await employeeApi.get('/api/leave/mine')).json()) as Leave[];
    for (const l of mine.filter((l) => l.startDate.startsWith(`${YEAR}-`)))
      expect((await adminApi.delete(`/api/admin/leave/${l.id}`)).ok(), 'remove').toBeTruthy();
  }

  async function hoursOf(id: string): Promise<number | undefined> {
    const mine = (await (await employeeApi.get('/api/leave/mine')).json()) as Leave[];
    return mine.find((l) => l.id === id)?.hours;
  }

  test.beforeAll(async ({ playwright }) => {
    adminApi = await playwright.request.newContext({ baseURL: BASE });
    employeeApi = await playwright.request.newContext({ baseURL: BASE });
    expect((await login(adminApi, ADMIN.staffId, ADMIN.password)).ok(), 'admin').toBeTruthy();
    expect((await login(employeeApi, STAFF.staffId, STAFF.password)).ok(), 'staff').toBeTruthy();

    employeeId = ((await (await employeeApi.get('/api/auth/me')).json()) as { id: string }).id;
    await removeLeave();
    const year = await getYear(adminApi);
    original = year.holidays.filter((h) => h.name !== NAME);
    if (year.holidays.length > 0)
      expect((await putYear(adminApi, year.version, [])).ok(), 'empty the year').toBeTruthy();
  });

  test.afterAll(async () => {
    await removeLeave();
    const year = await getYear(adminApi);
    if (JSON.stringify(year.holidays) !== JSON.stringify(original))
      expect((await putYear(adminApi, year.version, original)).ok(), 'restore').toBeTruthy();
    await adminApi.dispose();
    await employeeApi.dispose();
  });

  test('an employee can read the holidays but can neither change nor apply them', async () => {
    const year = await getYear(employeeApi);
    expect((await putYear(employeeApi, year.version, [])).status()).toBe(403);
    const apply = await employeeApi.post('/api/admin/leave/apply-holidays', {
      data: { items: [] },
    });
    expect(apply.status()).toBe(403);
  });

  test('a holiday typed in late leaves recorded leave alone, costs new leave nothing, and is applied on request', async ({
    page,
  }) => {
    const id = await recordTheWeek();
    expect(await hoursOf(id), 'five working days').toBe(40);

    // The page opens on the current year, so let the browser believe it is 2001.
    await page.clock.setFixedTime(new Date(`${YEAR}-01-05T02:00:00Z`));
    await loginAdmin(page);
    await page.goto('/policy');
    const editor = page.locator('app-holidays-editor');
    await expect(editor.locator('.year')).toHaveText(String(YEAR));
    await editor.getByRole('button', { name: 'Add holiday' }).click();
    await editor.getByRole('button', { name: 'Choose the date of holiday 1' }).click();
    await page
      .locator('.p-datepicker-panel td:not(.p-datepicker-other-month)')
      .getByText('17', { exact: true })
      .click();
    const name = editor.getByLabel('Name of holiday 1');
    await name.click(); // inputs are read-only until they are clicked (no autofill)
    await name.fill(NAME);
    await editor.getByRole('button', { name: 'Save holidays' }).click();
    await expect(page.getByText(`Public holidays of ${YEAR} saved.`)).toBeVisible();
    expect((await getYear(adminApi)).holidays).toEqual([{ date: WEDNESDAY, name: NAME }]);

    expect(await hoursOf(id), 'saving the calendar moves nothing').toBe(40);

    // The leave page offers the difference; only the button applies it.
    await page.goto('/leave');
    const panel = page.locator('app-holiday-differences');
    await panel.getByRole('button', { name: /do not match the public holidays/ }).click();
    const card = panel.locator('.nc-card', { hasText: '15 Jan 2001 to 19 Jan 2001' });
    await expect(card).toContainText(`Now a holiday: ${NAME} (17 Jan 2001)`);
    await card.getByRole('button', { name: 'Update' }).click();
    await page.getByRole('button', { name: 'Update hours' }).click();
    await expect(card).toHaveCount(0);
    expect(await hoursOf(id), 'the holiday is given back').toBe(32);

    // The same week recorded again is counted without the holiday from the start.
    await removeLeave();
    expect(await hoursOf(await recordTheWeek()), 'new leave').toBe(32);
  });

  test('a save made from a stale copy is refused and changes nothing', async () => {
    const before = await getYear(adminApi);
    expect((await putYear(adminApi, before.version - 1, [])).status()).toBe(409);
    expect((await getYear(adminApi)).holidays).toEqual(before.holidays);
  });

  test('leave on the holiday alone is refused', async () => {
    await removeLeave();
    const res = await record(WEDNESDAY, WEDNESDAY);
    expect(res.status()).toBe(400);
  });
});
