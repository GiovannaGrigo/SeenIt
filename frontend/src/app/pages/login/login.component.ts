import { Component, inject, signal } from "@angular/core";
import { FormBuilder, ReactiveFormsModule, Validators } from "@angular/forms";
import { Router, RouterLink } from "@angular/router";
import { finalize } from "rxjs";
import { AuthService } from "../../core/auth.service";
import { ThemeService } from "../../core/theme.service";
import { NotificationService } from "../../core/notification.service";
import { httpErrorMessage } from '../../core/http-error';

@Component({
  standalone: true,
  imports: [ReactiveFormsModule, RouterLink],
  templateUrl: "./login.component.html",
  styleUrl: "../auth.scss",
})
export class LoginComponent {
  readonly theme = inject(ThemeService);
  private readonly notification = inject(NotificationService);
  readonly loading = signal(false);
  readonly error = signal("");
  readonly form;

  constructor(
    private fb: FormBuilder,
    private auth: AuthService,
    private router: Router,
  ) {
    this.form = this.fb.nonNullable.group({
      email: ["", [Validators.required, Validators.email]],
      password: ["", Validators.required],
    });
  }

  submit(): void {
    if (this.loading()) return;
    if (this.form.invalid) {
      this.form.markAllAsTouched();
      return;
    }
    this.loading.set(true);
    this.error.set("");
    this.auth
      .login(this.form.getRawValue().email, this.form.getRawValue().password)
      .pipe(finalize(() => this.loading.set(false)))
      .subscribe({
        next: () => {
          this.notification.success("Login realizado com sucesso.", "Bem-vindo");
          this.router
            .navigateByUrl("/minha-lista", { replaceUrl: true })
            .then((navegou) => {
              if (!navegou) {
                this.error.set(
                  "Login realizado, mas não foi possível abrir sua lista.",
                );
                console.error("O Angular cancelou a navegação.");
              }
            })
            .catch(() => {
              console.error("Erro ao navegar após o login.");
              this.error.set(
                "Login realizado, mas ocorreu um erro ao abrir sua lista.",
              );
            });
        },
        error: (error) => {
          this.error.set(httpErrorMessage(error, true));
        },
      });
  }
}
