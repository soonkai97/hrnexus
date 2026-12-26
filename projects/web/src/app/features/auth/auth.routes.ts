import { Routes } from '@angular/router';

export const AUTH_ROUTES: Routes = [
  { path: 'login',          loadComponent: () => import('./login/login.component').then(m => m.AdminLoginComponent) },
  { path: 'forgot-password', loadComponent: () => import('./forgot-password/forgot-password.component').then(m => m.ForgotPasswordComponent) },
  { path: 'change-password', loadComponent: () => import('./change-password/change-password.component').then(m => m.ChangePasswordComponent) },
  { path: '', redirectTo: 'login', pathMatch: 'full' },
];
