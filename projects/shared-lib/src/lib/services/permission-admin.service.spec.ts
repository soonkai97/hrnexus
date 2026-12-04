import { TestBed } from '@angular/core/testing';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideHttpClient } from '@angular/common/http';
import { PermissionAdminService, groupedPermissions, permissionDescription, permissionLabel } from './permission-admin.service';

/**
 * PermissionAdminService — admin CRUD for the permission framework (catalog, role defaults,
 * per-user overrides). WHY these tests matter: the role/user permission editors are the only
 * way to change who can do what, so a wrong URL or body silently corrupts access control. The
 * role name is URL-encoded because role names can contain spaces / non-ASCII.
 */
describe('PermissionAdminService', () => {
  let service: PermissionAdminService;
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [PermissionAdminService, provideHttpClient(), provideHttpClientTesting()],
    });
    service = TestBed.inject(PermissionAdminService);
    http    = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  it('catalog() GETs the permission catalog', () => {
    service.catalog().subscribe(r => expect(r).toEqual(['staff.view']));
    const req = http.expectOne('/api/permissions');
    expect(req.request.method).toBe('GET');
    req.flush(['staff.view']);
  });

  it('getRolePermissions() GETs the role, URL-encoding the name', () => {
    service.getRolePermissions('FLOOR STAFF').subscribe();
    const req = http.expectOne('/api/permissions/roles/FLOOR%20STAFF');
    expect(req.request.method).toBe('GET');
    req.flush([]);
  });

  it('setRolePermissions() PUTs the permissions array in a { permissions } body', () => {
    service.setRolePermissions('FRONTDESK', ['staff.view', 'reports.view']).subscribe();
    const req = http.expectOne('/api/permissions/roles/FRONTDESK');
    expect(req.request.method).toBe('PUT');
    expect(req.request.body).toEqual({ permissions: ['staff.view', 'reports.view'] });
    req.flush(null);
  });

  it('getUserOverrides() GETs the per-user overrides', () => {
    service.getUserOverrides('emp-1').subscribe();
    const req = http.expectOne('/api/permissions/users/emp-1');
    expect(req.request.method).toBe('GET');
    req.flush([]);
  });

  it('setUserOverrides() PUTs the overrides in an { overrides } body', () => {
    const ov = [{ permissionKey: 'staff.manage', granted: true }];
    service.setUserOverrides('emp-1', ov).subscribe();
    const req = http.expectOne('/api/permissions/users/emp-1');
    expect(req.request.method).toBe('PUT');
    expect(req.request.body).toEqual({ overrides: ov });
    req.flush(null);
  });
});

/**
 * groupedPermissions — projects a flat set of visible keys onto the ordered display groups.
 * WHY: the editors render these groups; an unknown key must never be silently dropped (that would
 * hide a real permission from the admin), and empty groups must collapse so the UI stays clean.
 */
describe('groupedPermissions', () => {
  it('keeps only visible keys, in group order, dropping empty groups', () => {
    // Input order is deliberately scrambled: output must follow the group order, not input order.
    const groups = groupedPermissions(['roles.manage', 'payroll.view', 'staff.view']);
    expect(groups.map(g => g.label)).toEqual([
      'Operations',
      'Finance',
      'Setup',
    ]);
    expect(groups[0]!.keys).toEqual(['staff.view']); // leave/reports keys not visible → not listed
    expect(groups[2]!.keys).toEqual(['roles.manage']); // policy.manage not visible → not listed
  });

  it('lists payroll.lock under Finance, next to the other payroll run steps, with wording about paying out a run', () => {
    const groups = groupedPermissions(['payroll.lock', 'payroll.approve', 'roles.manage']);
    expect(groups.find(g => g.label === 'Finance')?.keys).toEqual(['payroll.approve', 'payroll.lock']);
    expect(groups.find(g => g.label === 'Setup')?.keys).toEqual(['roles.manage']);
    expect(permissionLabel('payroll.lock')).toContain('run');
  });

  it('appends any unknown key to a trailing "other" group so nothing is hidden', () => {
    const groups = groupedPermissions(['staff.view', 'some.future.key']);
    const other = groups.find(g => g.label === 'Other');
    expect(other?.keys).toEqual(['some.future.key']);
  });

  it('returns an empty array when nothing is visible', () => {
    expect(groupedPermissions([])).toEqual([]);
  });

  it('lists payroll.rates.verify under Finance with a label, so admins can grant it on its own', () => {
    const finance = groupedPermissions(['payroll.rates.verify']).find(g => g.label === 'Finance');
    expect(finance?.keys).toEqual(['payroll.rates.verify']);
    expect(permissionLabel('payroll.rates.verify')).toBe('Verify payroll rates');
  });

  /**
   * WHY: who may sign off pay is decided by these keys, so an administrator must be able to find each one,
   * with a name and an explanation, and grant it on its own (head of HR: approve; manager: sign off).
   */
  it('lists the payroll approval keys under Finance, each with a label and a description', () => {
    const keys = ['payroll.approve', 'payroll.signoff', 'payroll.reopen'];
    const finance = groupedPermissions(keys).find(g => g.label === 'Finance');

    expect(finance?.keys).toEqual(keys);
    for (const k of keys) {
      expect(permissionLabel(k), k).not.toBe(k);
      expect(permissionDescription(k), k).not.toBe('');
    }
    expect(permissionDescription('payroll.signoff')).toContain('direct reports');
  });

  /** WHY: the export files hold bank accounts and IC numbers, so an administrator must be able to grant them on their own, knowing they close the month. */
  it('lists payroll.export under Finance with a label and a description that says it closes the month', () => {
    const finance = groupedPermissions(['payroll.export']).find(g => g.label === 'Finance');

    expect(finance?.keys).toEqual(['payroll.export']);
    expect(permissionLabel('payroll.export')).toBe('Export payroll files');
    expect(permissionDescription('payroll.export')).toContain('closes the month');
  });
});
