import { test, expect } from '@playwright/test';
import { loginAdmin, loginStaff } from '../shared/helpers';

/**
 * Payslips (Phase 8d): who sees which page and what the server refuses.
 *
 * WHY these tests matter: a payslip is the most private paper the company issues. Everyone must reach their own list (empty
 * until a month is locked, which these specs never do because locking needs the accountant's verified rates), nobody but
 * payroll viewers may reach the register, and the server must refuse a plain employee the register and answer an id that is
 * not theirs exactly like one that does not exist.
 */
test.describe('Payslips', () => {
  test('an employee has My Payslips, says plainly there is none yet, and has no register', async ({
    page,
  }) => {
    await loginStaff(page);
    await expect(page.getByRole('link', { name: 'My Payslips' })).toBeVisible({ timeout: 10_000 });
    await expect(page.getByRole('link', { name: 'Payslip Register' })).toHaveCount(0);

    await page.getByRole('link', { name: 'My Payslips' }).click();
    await expect(page.getByRole('heading', { name: 'My Payslips' })).toBeVisible();
    await expect(page.getByText('You have no payslip yet.')).toBeVisible({ timeout: 8_000 });
    await expect(page.getByText(/last 6 digits of your IC number/i)).toBeVisible();

    await page.goto('/payslip-register');
    await page.waitForURL(/\/home/, { timeout: 8_000 }); // no payroll.view: back to home
  });

  test('the server refuses an employee the register and hides whether a payslip id exists', async ({
    page,
  }) => {
    await loginStaff(page);
    const register = await page.request.get('/api/payslips/register?year=2026&month=10');
    expect(register.status()).toBe(403);
    const someoneElses = await page.request.get(
      '/api/payslips/00000000-0000-0000-0000-000000000001/file',
    );
    expect(someoneElses.status()).toBe(404);
  });

  test('the administrator opens the register, picks a month and is told when none was issued', async ({
    page,
  }) => {
    await loginAdmin(page);
    await page.getByRole('link', { name: 'Payslip Register' }).click();
    await expect(page.getByRole('heading', { name: 'Payslip Register' })).toBeVisible();
    await expect(page.getByText(/No payslip was issued for/i)).toBeVisible({ timeout: 8_000 });

    // A month that is not real is never sent to the server: the page keeps showing the month it has.
    const bad = await page.request.get('/api/payslips/register?year=2026&month=13');
    expect(bad.status()).toBe(400);
  });
});
