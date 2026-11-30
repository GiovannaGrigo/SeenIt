import { Component, signal } from '@angular/core';
import { FormBuilder, ReactiveFormsModule, Validators } from '@angular/forms';
import { ActivatedRoute, RouterLink } from '@angular/router';
import { finalize } from 'rxjs';
import { AuthService } from '../../core/auth.service';
import { httpErrorMessage } from '../../core/http-error';

@Component({ standalone: true, imports: [ReactiveFormsModule, RouterLink], templateUrl: './register.component.html', styleUrl: '../auth.scss' })
export class RegisterComponent {
  readonly loading = signal(false);
  readonly error = signal('');
  readonly submitted = signal(false);
  readonly resend = signal(false);
  readonly form;

  constructor(fb: FormBuilder, private readonly auth: AuthService, route: ActivatedRoute) {
    this.form = fb.nonNullable.group({
      name: ['', [Validators.required, Validators.maxLength(120)]],
      email: ['', [Validators.required, Validators.email, Validators.maxLength(200)]],
    });
    if (route.snapshot.queryParamMap.get('reenviar') === '1') this.setResend(true);
  }

  setResend(resend: boolean): void {
    if (this.loading()) return;
    this.resend.set(resend);
    this.submitted.set(false);
    this.error.set('');
    if (resend) {
      this.form.controls.name.disable();
    } else {
      this.form.controls.name.enable();
    }
  }

  submit(): void {
    if (this.loading() || this.submitted()) return;
    this.error.set('');
    if (this.form.invalid) {
      this.form.markAllAsTouched();
      this.error.set('Verifique os dados informados.');
      return;
    }

    const { name, email } = this.form.getRawValue();
    this.loading.set(true);
    const request = this.resend() ? this.auth.resendConfirmation(email) : this.auth.register(name, email);
    request.pipe(finalize(() => this.loading.set(false))).subscribe({
      next: () => this.submitted.set(true),
      error: err => this.error.set(httpErrorMessage(err)),
    });
  }
}
