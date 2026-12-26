import { Component, OnInit, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Router, RouterLink } from '@angular/router';
import { Button } from 'primeng/button';
import { InputText } from 'primeng/inputtext';
import { Message } from 'primeng/message';
import {
  AuthService,
  PASSWORD_MIN_LENGTH,
  ToastService,
  apiErrorMessage,
  isStrongPassword,
} from 'shared-lib';

/**
 * Choose an own password. Someone whose password was set for them (hired, or reset) is sent here and can do nothing else but
 * sign out; anyone can also open it from their profile.
 */
@Component({
  selector: 'app-change-password',
  standalone: true,
  imports: [FormsModule, RouterLink, Button, InputText, Message],
  templateUrl: './change-password.component.html',
  styleUrls: ['../login/login.component.scss', './change-password.component.scss'],
})
export class ChangePasswordComponent implements OnInit {
  private readonly auth = inject(AuthService);
  private readonly router = inject(Router);
  private readonly toast = inject(ToastService);

  readonly minLength = PASSWORD_MIN_LENGTH;
  form = { current: '', next: '', repeat: '' };
  show = signal(false);
  saving = signal(false);
  error = signal('');
  /** Read once: it turns false the moment the change succeeds, and the page must not change its words while leaving. */
  readonly required = this.auth.user()?.mustChangePassword === true;

  ngOnInit(): void {
    if (!this.auth.isAuthenticated()) this.router.navigate(['/auth/login']);
  }

  /** What still stops the change, in words; empty when the form is ready. */
  get problem(): string {
    const { current, next, repeat } = this.form;
    if (next && !isStrongPassword(next)) return `Use at least ${this.minLength} characters.`;
    if (next && next === current)
      return 'Choose a password that is different from the current one.';
    if (repeat && next !== repeat) return 'The two new passwords are not the same.';
    return '';
  }

  get isFormValid(): boolean {
    const { current, next, repeat } = this.form;
    return !!current && !!next && !!repeat && !this.problem;
  }

  submit(): void {
    if (!this.isFormValid || this.saving()) return;
    this.saving.set(true);
    this.error.set('');
    this.auth.changePassword(this.form.current, this.form.next).subscribe({
      next: () => {
        this.toast.success(
          'Password changed. Your other devices are signed out within 30 minutes.',
        );
        this.router.navigate([this.required ? '/home' : '/profile']);
      },
      error: (e: unknown) => {
        this.error.set(apiErrorMessage(e) ?? 'Could not change the password.');
        this.saving.set(false);
      },
    });
  }

  signOut(): void {
    this.auth.logout();
  }
}
