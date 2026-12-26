import { Component, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { AuthService, ToastService } from 'shared-lib';
import { of, throwError } from 'rxjs';
import { ChangePasswordComponent } from './change-password.component';

@Component({ template: '', standalone: true })
class StubComponent {}

/**
 * ChangePasswordComponent: people choose their own password.
 *
 * WHY: whoever set a password knows it. The page must not let someone keep that one, must say what is wrong before
 * sending, and must bring a new person into the app once they have chosen.
 */
describe('ChangePasswordComponent', () => {
  let changePassword: ReturnType<typeof vi.fn>;
  let logout: ReturnType<typeof vi.fn>;
  let success: ReturnType<typeof vi.fn>;

  function make(user: { mustChangePassword?: boolean } | null) {
    changePassword = vi.fn().mockReturnValue(of({}));
    logout = vi.fn();
    success = vi.fn();
    TestBed.configureTestingModule({
      imports: [ChangePasswordComponent],
      providers: [
        provideRouter(
          ['home', 'profile', 'auth/login'].map((path) => ({ path, component: StubComponent })),
        ),
        {
          provide: AuthService,
          useValue: {
            user: signal(user),
            isAuthenticated: () => user !== null,
            changePassword,
            logout,
          },
        },
        { provide: ToastService, useValue: { success } },
      ],
    });
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    const component = TestBed.createComponent(ChangePasswordComponent).componentInstance;
    return { component, navigate };
  }

  const filled = { current: 'Given@1234', next: 'Chosen@5678', repeat: 'Chosen@5678' };

  it('sends a new person into the app once they have chosen', () => {
    const { component, navigate } = make({ mustChangePassword: true });
    component.form = { ...filled };
    component.submit();
    expect(changePassword).toHaveBeenCalledWith('Given@1234', 'Chosen@5678');
    expect(navigate).toHaveBeenCalledWith(['/home']);
    expect(success).toHaveBeenCalled();
  });

  it('returns to the profile when someone changed it by choice', () => {
    const { component, navigate } = make({});
    component.form = { ...filled };
    component.submit();
    expect(navigate).toHaveBeenCalledWith(['/profile']);
  });

  it.each([
    ['too short', { ...filled, next: 'abc', repeat: 'abc' }, /at least 6/],
    [
      'the one somebody else knows',
      { ...filled, next: filled.current, repeat: filled.current },
      /different/,
    ],
    ['typed differently the second time', { ...filled, repeat: 'Chosen@567' }, /not the same/],
  ])('does not send a new password that is %s, and says why', (_, form, reason) => {
    const { component } = make({ mustChangePassword: true });
    component.form = form;
    component.submit();
    expect(component.problem).toMatch(reason);
    expect(changePassword).not.toHaveBeenCalled();
  });

  it('does not send a half-filled form', () => {
    const { component } = make({});
    component.form = { ...filled, current: '' };
    component.submit();
    expect(changePassword).not.toHaveBeenCalled();
  });

  it('shows why the server refused and lets the person try again', () => {
    const { component, navigate } = make({});
    changePassword.mockReturnValue(
      throwError(() => ({ error: { error: 'Your current password is not correct.' } })),
    );
    component.form = { ...filled };
    component.submit();
    expect(component.error()).toBe('Your current password is not correct.');
    expect(component.saving()).toBe(false);
    expect(navigate).not.toHaveBeenCalled();
  });

  it('sends a visitor without a session to sign in', () => {
    const { component, navigate } = make(null);
    component.ngOnInit();
    expect(navigate).toHaveBeenCalledWith(['/auth/login']);
  });

  it('can always sign out', () => {
    const { component } = make({ mustChangePassword: true });
    component.signOut();
    expect(logout).toHaveBeenCalled();
  });
});
