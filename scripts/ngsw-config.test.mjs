// Run with: node --test scripts/ngsw-config.test.mjs
// WHY: the Angular service worker stores every successful answer it is configured for in Cache Storage, keyed by URL and not
// by person, and it ignores Cache-Control. Its URL patterns are tested as substrings of the full URL, so a broad glob such as
// /api/staff/** (or /api/staff/*) also catches /api/staff/{id}/salary and /pay-items and would keep salary and bank account
// numbers on the device after sign-out. Pay data and anything person-scoped must never match a cached group. (Signing out
// deletes the worker's data caches, but a running worker keeps its open cache handle, so not caching is the real protection.)
import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import { Generator } from '@angular/service-worker/config';

const config = JSON.parse(
  fs.readFileSync(new URL('../projects/web/ngsw-config.json', import.meta.url), 'utf8'),
);
const patterns = new Generator({}, '/')
  .processDataGroups(config)
  .flatMap((g) => g.patterns)
  .map((p) => new RegExp(p));
const origin = 'http://localhost:8080';
const cached = (path) => patterns.some((r) => r.test(origin + path));

test('pay and identity data is never cached by the service worker', () => {
  for (const path of [
    // The staff list carries IC and passport numbers, dates of birth and phone numbers; the last six IC digits open payslips.
    '/api/staff?search=ann&page=1&pageSize=10',
    '/api/staff',
    '/api/staff/3fa85f64-5717-4562-b3fc-2c963f66afa6',
    '/api/staff/3fa85f64-5717-4562-b3fc-2c963f66afa6/salary',
    '/api/staff/3fa85f64-5717-4562-b3fc-2c963f66afa6/pay-items',
    '/api/staff/3fa85f64-5717-4562-b3fc-2c963f66afa6/employment',
    '/api/staff/3fa85f64-5717-4562-b3fc-2c963f66afa6/reports-to',
    '/api/payroll/runs',
    '/api/payroll/runs/3fa85f64-5717-4562-b3fc-2c963f66afa6',
    '/api/payslips/mine',
    '/api/payslips/register?year=2026&month=10',
    '/api/payroll/runs/3fa85f64-5717-4562-b3fc-2c963f66afa6/exports/bank',
  ]) {
    assert.equal(cached(path), false, `${path} must not be cached`);
  }
});

test('only the role names are still cached for offline use', () => {
  assert.equal(cached('/api/staff/roles'), true);
});
