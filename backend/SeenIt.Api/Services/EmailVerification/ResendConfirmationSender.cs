using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Mail;
using System.Text.Encodings.Web;
using Microsoft.Extensions.Options;

namespace SeenIt.Api.Services.EmailVerification;

public sealed class ResendOptions
{
    public string ApiKey { get; set; } = "";
    public string FromEmail { get; set; } = "";
    public string FromName { get; set; } = "SeenIt";
}

public enum ConfirmationSendResult
{
    Accepted,
    TemporaryFailure,
    Rejected,
    Unconfigured
}

public sealed class ResendConfirmationSender(HttpClient client, IOptions<ResendOptions> options)
{
    public static bool IsConfigured(ResendOptions settings) =>
        settings.ApiKey.StartsWith("re_", StringComparison.Ordinal) &&
        settings.ApiKey.Length > 3 &&
        !settings.ApiKey.Any(char.IsWhiteSpace) &&
        MailAddress.TryCreate(settings.FromEmail, out var sender) &&
        sender.Address == settings.FromEmail &&
        sender.Host.Contains('.') &&
        !sender.Host.Equals("vercel.app", StringComparison.OrdinalIgnoreCase) &&
        !sender.Host.EndsWith(".vercel.app", StringComparison.OrdinalIgnoreCase) &&
        !sender.Host.Equals("resend.dev", StringComparison.OrdinalIgnoreCase) &&
        !string.IsNullOrWhiteSpace(settings.FromName) &&
        !settings.FromName.Any(char.IsControl);

    public async Task<ConfirmationSendResult> SendAsync(
        string recipient, Uri confirmationLink, DateTimeOffset expiresAt, Guid attemptId,
        CancellationToken cancellationToken)
    {
        var settings = options.Value;
        if (!IsConfigured(settings))
            return ConfirmationSendResult.Unconfigured;

        var message = ConfirmationEmail.Create(confirmationLink, expiresAt);
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.resend.com/emails");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
        request.Headers.Add("Idempotency-Key", $"email-confirmation/{attemptId:N}");
        request.Content = JsonContent.Create(new
        {
            from = new MailAddress(settings.FromEmail, settings.FromName).ToString(),
            to = new[] { recipient },
            subject = "Confirme seu e-mail no SeenIt",
            html = message.Html,
            text = message.Text
        });

        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.IsSuccessStatusCode)
                return ConfirmationSendResult.Accepted;

            return response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests ||
                (int)response.StatusCode >= 500
                ? ConfirmationSendResult.TemporaryFailure
                : ConfirmationSendResult.Rejected;
        }
        catch (HttpRequestException)
        {
            return ConfirmationSendResult.TemporaryFailure;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ConfirmationSendResult.TemporaryFailure;
        }
    }
}

internal sealed record ConfirmationEmail(string Html, string Text)
{
    public static ConfirmationEmail Create(Uri link, DateTimeOffset expiresAt)
    {
        if (!link.IsAbsoluteUri || (link.Scheme != Uri.UriSchemeHttps &&
            (link.Scheme != Uri.UriSchemeHttp || !link.IsLoopback)))
            throw new ArgumentException("A confirmação exige HTTPS ou loopback local.", nameof(link));

        var url = link.AbsoluteUri;
        var htmlUrl = HtmlEncoder.Default.Encode(url);
        var expiration = expiresAt.ToUniversalTime().ToString("dd/MM/yyyy HH:mm 'UTC'", System.Globalization.CultureInfo.InvariantCulture);
        return new ConfirmationEmail(
            $"""
            <!doctype html>
            <html lang="pt-BR">
            <body style="background:#16161d;color:#ffffff;font:16px Arial,sans-serif;padding:24px">
              <main style="max-width:520px;margin:auto">
                <h1>SeenIt</h1>
                <p>Confirme seu e-mail para concluir o cadastro.</p>
                <p><a href="{htmlUrl}" style="display:inline-block;background:#decaff;color:#201632;padding:12px 16px;border-radius:8px">Confirmar meu e-mail</a></p>
                <p>Se o botão não funcionar, copie e cole este endereço no navegador:</p>
                <p style="overflow-wrap:anywhere">{htmlUrl}</p>
                <p>O link é válido até {expiration}.</p>
                <p>Se você não solicitou o cadastro, ignore esta mensagem.</p>
              </main>
            </body>
            </html>
            """,
            $"""
            SeenIt

            Confirme seu e-mail para concluir o cadastro:
            {url}

            O link é válido até {expiration}.
            Se você não solicitou o cadastro, ignore esta mensagem.
            """);
    }
}
