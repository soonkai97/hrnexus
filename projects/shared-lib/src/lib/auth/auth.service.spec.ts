import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { vi } from 'vitest';
import { AuthService } from './auth.service';
import { AuthUser } from '../models';

function fakeUser(roles: string[]): AuthUser {
  // `roles` are role NAMES, for display only.
  return {
    id: 'u1',
    staffId: 'NC001',
    fullName: 'Test User',
    email: 't@test.com',
    roles,
  };
}

describe('AuthService — session', () => {
  let service: AuthService;

  beforeEach(() => {
    localStorage.clear();
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideRouter([])],
    });
    service = TestBed.inject(AuthService);
  });

  afterEach(() => localStorage.clear());

  // ── isAuthenticated ───────────────────────────────────────────────────────

  it('is false when user signal is null', () => {
    expect(service.isAuthenticated()).toBe(false);
  });

  it('is true once a user is loaded into the signal', () => {
    (service as any)._user.set(fakeUser(['BARTENDER']));
    expect(service.isAuthenticated()).toBe(true);
  });

  // ── logout / loggingOut ─────────────────────────────────────────────────────

  it('clears the user and flags loggingOut so guards skip the unsaved-changes prompt', async () => {
    (service as any)._user.set(fakeUser(['BARTENDER']));

    service.logout();

    // Set synchronously, before the route guard runs — otherwise the unsaved-changes
    // dialog would deadlock behind the "Signing out…" overlay.
    expect(service.loggingOut()).toBe(true);
    expect(service.user()).toBeNull();

    // Resets once the navigation settles so a later session's guard works normally again.
    await new Promise((r) => setTimeout(r));
    expect(service.loggingOut()).toBe(false);
  });

  // WHY: the service worker keeps API answers (staff details, notifications) in Cache Storage under the browser profile,
  // keyed by URL only. On a shared device the next person to open the app must not be served the previous person's data.
  it("deletes the service worker's cached API answers on logout, and leaves the app files alone", async () => {
    const deleted: string[] = [];
    vi.stubGlobal('caches', {
      keys: () =>
        Promise.resolve([
          'ngsw:/:1:data:api-staff:cache',
          'ngsw:/:db:1:data:api-staff:lru',
          'ngsw:/:db:control',
          'ngsw:/:1234:assets:app:cache',
        ]),
      delete: (name: string) => {
        deleted.push(name);
        return Promise.resolve(true);
      },
    });
    try {
      service.logout();
      await new Promise((r) => setTimeout(r));
      expect(deleted.sort()).toEqual([
        'ngsw:/:1:data:api-staff:cache',
        'ngsw:/:db:1:data:api-staff:lru',
      ]);
    } finally {
      vi.unstubAllGlobals();
    }
  });

  it('still signs out when the browser has no Cache Storage', () => {
    vi.stubGlobal('caches', undefined);
    try {
      expect(() => service.logout()).not.toThrow();
      expect(service.user()).toBeNull();
    } finally {
      vi.unstubAllGlobals();
    }
  });
});

// ── refreshToken() — only a real 401 kills the session ─────────────────────────
// WHY: a transient refresh failure (dropped mobile request, 5xx, or a 503 during a deploy) must NOT
// log the user out — the refresh token is still valid. Only a genuine 401 (server rejected the
// token) means the session is dead. This is the fix for staff getting logged out on flaky wifi.
describe('AuthService — refreshToken() logout policy', () => {
  let service: AuthService;
  let http: HttpTestingController;

  beforeEach(() => {
    localStorage.clear();
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    });
    service = TestBed.inject(AuthService);
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => {
    http.verify();
    localStorage.clear();
  });

  it('logs out on a genuine 401 (refresh token rejected)', () => {
    const logoutSpy = vi.spyOn(service, 'logout').mockImplementation(() => {});
    service.refreshToken().subscribe({ error: () => {} });
    http
      .expectOne('/api/auth/refresh')
      .flush({ error: 'invalid' }, { status: 401, statusText: 'Unauthorized' });
    expect(logoutSpy).toHaveBeenCalled();
  });

  it('does NOT log out on a 5xx (transient server error / deploy)', () => {
    const logoutSpy = vi.spyOn(service, 'logout').mockImplementation(() => {});
    service.refreshToken().subscribe({ error: () => {} });
    http
      .expectOne('/api/auth/refresh')
      .flush({ error: 'boom' }, { status: 500, statusText: 'Server Error' });
    expect(logoutSpy).not.toHaveBeenCalled();
  });

  it('does NOT log out on a network error (status 0)', () => {
    const logoutSpy = vi.spyOn(service, 'logout').mockImplementation(() => {});
    service.refreshToken().subscribe({ error: () => {} });
    http.expectOne('/api/auth/refresh').error(new ProgressEvent('error'));
    expect(logoutSpy).not.toHaveBeenCalled();
  });
});

// ── changePassword() ──────────────────────────────────────────────────────────
// WHY: someone may sit on this page longer than an access token lives, and the interceptor leaves auth endpoints alone;
// without its own renewal the change would fail for a person who did nothing wrong.
describe('AuthService — changePassword()', () => {
  let service: AuthService;
  let http: HttpTestingController;
  const user = {
    id: '1',
    staffId: 'A1',
    fullName: 'A',
    email: '',
    roles: [],
    mustChangePassword: false,
  };

  beforeEach(() => {
    localStorage.clear();
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    });
    service = TestBed.inject(AuthService);
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => {
    http.verify();
    localStorage.clear();
  });

  it('keeps the session with what the server now says about the account', () => {
    service.changePassword('old123', 'new123').subscribe();
    const req = http.expectOne('/api/auth/change-password');
    expect(req.request.body).toEqual({ currentPassword: 'old123', newPassword: 'new123' });
    req.flush({ user });
    expect(service.user()?.mustChangePassword).toBe(false);
  });

  it('renews an expired token once and sends the change again', () => {
    let done = false;
    service.changePassword('old123', 'new123').subscribe(() => (done = true));
    http
      .expectOne('/api/auth/change-password')
      .flush({}, { status: 401, statusText: 'Unauthorized' });
    http.expectOne('/api/auth/refresh').flush({ user: { ...user, mustChangePassword: true } });
    http.expectOne('/api/auth/change-password').flush({ user });
    expect(done).toBe(true);
  });

  it('passes a refusal on without trying again', () => {
    let status = 0;
    service.changePassword('wrong1', 'new123').subscribe({ error: (e) => (status = e.status) });
    http
      .expectOne('/api/auth/change-password')
      .flush({ error: 'no' }, { status: 400, statusText: 'Bad Request' });
    expect(status).toBe(400);
  });
});
