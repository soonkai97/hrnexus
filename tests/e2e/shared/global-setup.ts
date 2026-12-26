import { request } from '@playwright/test';
import { FIRST_PASSWORD, chooseOwnPassword, ensureRole } from './api';

/**
 * Global setup — runs once before all Playwright tests.
 *
 * Creates the TESTSTAFF01 employee account that the employee E2E scenarios need.
 * The staff specs assert a plain employee's view, so they need a dedicated
 * EMPLOYEE-role account rather than the HRADMIN administrator.
 *
 * Safe to run repeatedly: a 409 Conflict response means the account already
 * exists; it then only chooses its password again if it was asked to.
 */
const ADMIN_BASE = process.env['BASE_URL'] ?? 'http://localhost:8080';

/**
 * The first administrator. A new install gets the password chosen in FIRST_ADMIN_PASSWORD, so run the tests with the
 * same variable. The fallback is what local databases from before that setting still have.
 */
export const ADMIN_CREDS = {
  staffId: 'HRADMIN',
  password: process.env['FIRST_ADMIN_PASSWORD'] || 'Admin@1234',
};

export const STAFF_CREDS = {
  staffId:  'TESTSTAFF01',
  password: 'Test@1234',
};

export default async function globalSetup(): Promise<void> {
  // Tokens come back as httpOnly Set-Cookie headers; the request context stores and replays them.
  const api = await request.newContext({ baseURL: ADMIN_BASE });

  try {
    // ── Step 1: Authenticate as HRADMIN ───────────────────────────────────────
    let loginStatus: number;
    let mustChoose = false;
    try {
      const login = await api.post('/api/auth/login', {
        data: ADMIN_CREDS,
      });
      loginStatus = login.status();
      mustChoose = login.ok() && (await login.json()).user.mustChangePassword;
    } catch (err) {
      console.warn(`[global-setup] Could not reach API at ${ADMIN_BASE}. Is Docker running? Staff E2E tests will fail.\n${err}`);
      return;
    }
    if (loginStatus === 401) {
      // Carrying on would fail every admin scenario and lock the account.
      throw new Error('[global-setup] HRADMIN was refused. Set FIRST_ADMIN_PASSWORD to the password this database was created with.');
    }
    if (loginStatus !== 200) {
      console.warn(`[global-setup] HRADMIN login failed (HTTP ${loginStatus}). Staff E2E tests will fail.`);
      return;
    }

    if (mustChoose) {
      throw new Error('[global-setup] HRADMIN has to choose a password first: sign in to the app, choose one, and set FIRST_ADMIN_PASSWORD to it.');
    }

    // ── Step 2: Create the test staff account (roles are identified by GUID) ──
    try {
      const employeeRoleId = await ensureRole(api, 'EMPLOYEE');
      const register = await api.post('/api/staff', {
        data: {
          staffId:   STAFF_CREDS.staffId,
          firstName: 'Test',
          lastName:  'Staff',
          password:  FIRST_PASSWORD,
          roles:     [employeeRoleId],
        },
      });

      if (register.ok()) {
        const staff = await request.newContext({ baseURL: ADMIN_BASE });
        await chooseOwnPassword(staff, STAFF_CREDS.staffId, STAFF_CREDS.password);
        await staff.dispose();
      }

      // 409 = the account already exists from an earlier run. It may have been asked to choose a password since.
      if (register.status() === 409) {
        const staff = await request.newContext({ baseURL: ADMIN_BASE });
        const login = await staff.post('/api/auth/login', { data: STAFF_CREDS });
        const user = login.ok() ? (await login.json()).user : null;
        if (user?.mustChangePassword) {
          await api.post(`/api/staff/${user.id}/reset-password`, { data: { newPassword: FIRST_PASSWORD } });
          await chooseOwnPassword(staff, STAFF_CREDS.staffId, STAFF_CREDS.password);
        }
        await staff.dispose();
      }

      if (!register.ok() && register.status() !== 409) {
        console.warn(`[global-setup] Failed to create ${STAFF_CREDS.staffId} (HTTP ${register.status()}): ${await register.text()}. Staff E2E tests will fail.`);
      }
    } catch (err) {
      console.warn(`[global-setup] Error registering test staff account: ${err}. Staff E2E tests will fail.`);
    }
  } finally {
    await api.dispose();
  }
}
