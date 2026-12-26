import { test, expect, request as pwRequest, type APIRequestContext } from '@playwright/test';
import { ensureRole, FIRST_PASSWORD } from '../shared/api';
import { ADMIN, loginAs } from '../shared/helpers';

/**
 * People choose their own password.
 *
 * WHY this matters: whoever hires someone or resets their password knows it, so access given to that person later would
 * also be theirs. The first sign-in must lead to choosing an own password, and nothing else may open before.
 */
const API = process.env['BASE_URL'] ?? 'http://localhost:8080';
const OWN = 'Chosen@5678';

test.describe('Choosing your own password', () => {
  let admin: APIRequestContext;
  const staffId = `OWN${Date.now().toString().slice(-7)}`;
  let id = '';

  test.beforeAll(async () => {
    admin = await pwRequest.newContext({ baseURL: API });
    const login = await admin.post('/api/auth/login', {
      data: { staffId: ADMIN.staffId, password: ADMIN.password },
    });
    expect(login.ok(), 'admin login').toBeTruthy();
    const hire = await admin.post('/api/staff', {
      data: {
        staffId,
        firstName: 'Own',
        lastName: 'Password',
        email: null,
        password: FIRST_PASSWORD,
        roles: [await ensureRole(admin, 'EMPLOYEE')],
      },
    });
    expect(hire.ok(), `hire (${hire.status()})`).toBeTruthy();
    id = (await hire.json()).id;
  });

  test.afterAll(async () => {
    if (id) await admin.delete(`/api/staff/${id}`);
    await admin.dispose();
  });

  test('a new person chooses one before anything opens, and can change it again from the profile', async ({
    page,
  }) => {
    await loginAs(page, staffId, FIRST_PASSWORD);
    await expect(page).toHaveURL(/\/auth\/change-password/);
    await expect(page.getByText(/set by someone else/i)).toBeVisible();

    await page.goto('/home');
    await expect(page, 'no page opens before that').toHaveURL(/\/auth\/change-password/);
    expect((await page.request.get('/api/payslips/mine')).status(), 'nor the server').toBe(403);

    const fill = async (current: string, next: string) => {
      for (const [field, value] of [
        ['#cp-current', current],
        ['#cp-new', next],
        ['#cp-repeat', next],
      ]) {
        await page.locator(field).click();
        await page.locator(field).fill(value);
      }
    };
    await fill('Wrong@1234', OWN);
    await page.getByRole('button', { name: 'Save password' }).click();
    await expect(page.getByText('Your current password is not correct.')).toBeVisible();

    await fill(FIRST_PASSWORD, OWN);
    await page.getByRole('button', { name: 'Save password' }).click();
    await expect(page).toHaveURL(/\/home/);
    expect((await page.request.get('/api/payslips/mine')).status()).toBe(200);

    await page.goto('/profile');
    await page.getByRole('button', { name: 'Change password' }).click();
    await expect(page).toHaveURL(/\/auth\/change-password/);
    await expect(page.getByText(/set by someone else/i)).toHaveCount(0);
    await page.getByRole('button', { name: 'Cancel' }).click();
    await expect(page).toHaveURL(/\/profile/);
  });
});
