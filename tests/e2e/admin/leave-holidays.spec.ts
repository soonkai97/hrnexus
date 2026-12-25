import { test, expect } from '@playwright/test';
import { loginAdmin } from '../shared/helpers';

/**
 * Leave that is out of step with the public holidays (Phase 7s-f).
 *
 * WHY: this changes hours people already have, so what is sent must be exactly the figure on the card, and only after a
 * confirmation. The list is supplied by the test: a real calendar cannot be removed again once it is saved, and the
 * server's own rules are covered by the API tests.
 */
// The service worker would make the requests itself, where page.route cannot answer them.
test.use({ serviceWorkers: 'block' });

test('the leave page opens the list and sends the figure it showed', async ({ page }) => {
  await loginAdmin(page);
  const me = await page.evaluate(
    () => JSON.parse(localStorage.getItem('auth_user') ?? '{}').id as string,
  );
  const leave = {
    id: 'l1',
    employeeId: 'e1',
    staffId: 'S1',
    staffName: 'Muhammad Faizal bin Abdullah',
    leaveType: 'annual',
    startDate: '2026-12-21',
    endDate: '2026-12-25',
    status: 'approved',
    hours: 40,
    newHours: 32,
    added: [{ date: '2026-12-25', name: 'Christmas Day' }],
    removed: [],
    overBalance: false,
  };
  const mine = { ...leave, id: 'l2', staffName: 'Own Leave', employeeId: me };
  let items = [leave, mine];
  let sent: unknown;
  await page.route('**/api/admin/leave/holiday-differences', (r) =>
    r.fulfill({ json: { total: items.length, items } }),
  );
  await page.route('**/api/admin/leave/apply-holidays', (r) => {
    sent = r.request().postDataJSON();
    items = [mine];
    return r.fulfill({ json: { count: 1 } });
  });

  await page.goto('/leave');
  const panel = page.locator('app-holiday-differences');
  const head = panel.getByRole('button', { name: /do not match the public holidays/ });
  await head.click();
  await expect(head).toHaveAttribute('aria-expanded', 'true');
  const card = panel.locator('.nc-card', { hasText: 'Muhammad Faizal' });
  await expect(card).toContainText('Now a holiday: Christmas Day (25 Dec 2026)');
  await expect(card).toContainText('32h');
  await expect(panel.locator('.nc-card', { hasText: 'Own Leave' }).getByRole('button')).toHaveCount(
    0,
  );

  await card.getByRole('button', { name: 'Update' }).click();
  await page.getByRole('button', { name: 'Update hours' }).click();

  await expect(card).toHaveCount(0);
  expect(sent).toEqual({ items: [{ id: 'l1', hours: 32 }] });
});
