import { Location } from '@angular/common';
import { Component, signal } from '@angular/core';
import { FormBuilder, ReactiveFormsModule, Validators } from '@angular/forms';
import { ActivatedRoute, RouterLink } from '@angular/router';
import { finalize } from 'rxjs';
import { AuthService } from '../../core/auth.service';
import { httpErrorMessage } from '../../core/http-error';

@Component({
  standalone: true,
  imports: [ReactiveFormsModule, RouterLink],
  templateUrl: './email-activation.component.html',
  styleUrl: '../auth.scss',
})
export class EmailActivationComponent {
  readonly loading = signal(false);
  readonly error = signal('');
  readonly activated = signal(false);
  readonly invalidLink = signal(false);
  readonly form;
  private token: string | null;

  constructor(fb: FormBuilder, route: ActivatedRoute, location: Location, private readonly auth: AuthService) {
    this.token = route.snapshot.fragment;
    if (this.token !== null) location.replaceState('/confirmar-email');
    this.invalidLink.set(!this.token || !/^[A-Za-z0-9_-]{43}$/.test(this.token));
    this.form = fb.nonNullable.group({
      password: ['', [Validators.required, Validators.minLength(8), Validators.maxLength(128)]],
      confirmation: ['', Validators.required],
    });
  }

  submit(): void {
    if (!this.token || this.invalidLink() || this.loading() || this.activated()) return;
    this.error.set('');
    const { password, confirmation } = this.form.getRawValue();
    if (this.form.invalid || !password.trim()) {
      this.error.set('Informe uma senha de 8 a 128 caracteres.');
      return;
    }
    if (password !== confirmation) {
      this.error.set('As senhas precisam ser iguais.');
      return;
    }

    this.loading.set(true);
    this.auth.activateAccount(this.token, password).pipe(finalize(() => this.loading.set(false))).subscribe({
      next: () => {
        this.token = null;
        this.form.reset();
        this.activated.set(true);
      },
      error: err => {
        if (err.status === 400) {
          this.token = null;
          this.form.reset();
          this.invalidLink.set(true);
        } else {
          this.error.set(httpErrorMessage(err));
        }
      },
    });
  }
}
