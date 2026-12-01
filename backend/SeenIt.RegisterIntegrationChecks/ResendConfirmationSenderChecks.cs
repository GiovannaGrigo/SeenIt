using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;
using SeenIt.Api.Services.EmailVerification;

internal static class ResendConfirmationSenderChecks
{
    public static async Task RunAsync()
    {
        using var transport = new FakeResend();
        using var client = new HttpClient(transport);
        var options = new ResendOptions { ApiKey = "re_synthetic", FromEmail = "accounts@example.invalid" };
        var sender = new ResendConfirmationSender(client, Options.Create(options));
        var link = new Uri("https://frontend.example.invalid/confirmar-email#synthetic&value");
        var expiry = new DateTimeOffset(2026, 11, 28, 13, 0, 0, TimeSpan.Zero);
        var attempt = Guid.NewGuid();

        async Task<ConfirmationSendResult> SendAsync() =>
            await sender.SendAsync("recipient@example.invalid", link, expiry, attempt, default);

        Check(await SendAsync() == ConfirmationSendResult.Accepted, "Synthetic acceptance");
        transport.Status = HttpStatusCode.TooManyRequests;
        Check(await SendAsync() == ConfirmationSendResult.TemporaryFailure, "Temporary provider limit");
        transport.Status = HttpStatusCode.ServiceUnavailable;
        Check(await SendAsync() == ConfirmationSendResult.TemporaryFailure, "Temporary provider failure");
        transport.Status = HttpStatusCode.Forbidden;
        Check(await SendAsync() == ConfirmationSendResult.Rejected, "Permanent provider rejection");
        transport.NetworkFailure = true;
        Check(await SendAsync() == ConfirmationSendResult.TemporaryFailure, "Temporary transport failure");

        Check(transport.Attempts == 5, "Exactly one outbound call per attempt");
        Check(transport.IdempotencyKeys.All(key => key == $"email-confirmation/{attempt:N}"), "Stable idempotency key");
        using var payload = JsonDocument.Parse(transport.Body!);
        var body = payload.RootElement;
        Check(body.GetProperty("to")[0].GetString() == "recipient@example.invalid", "Synthetic recipient");
        Check(body.GetProperty("subject").GetString() == "Confirme seu e-mail no SeenIt", "Confirmation subject");
        var html = body.GetProperty("html").GetString()!;
        var plain = body.GetProperty("text").GetString()!;
        Check(html.Contains("&amp;value") && html.Contains("Confirmar meu e-mail"), "Encoded HTML link");
        Check(plain.Contains(link.AbsoluteUri) && plain.Contains("28/11/2026 13:00 UTC"), "Plain link and expiration");
        Check(html.Contains("28/11/2026 13:00 UTC"), "HTML expiration");

        options.FromEmail = "accounts@seenit.vercel.app";
        Check(await SendAsync() == ConfirmationSendResult.Unconfigured, "Shared sender domain disabled");
        options.FromEmail = "onboarding@resend.dev";
        Check(await SendAsync() == ConfirmationSendResult.Unconfigured, "Sandbox sender disabled");
        options.FromEmail = "accounts@example.invalid";
        options.ApiKey = "";
        Check(await SendAsync() == ConfirmationSendResult.Unconfigured, "Missing key disabled");
        Check(transport.Attempts == 5, "Invalid configuration must not reach transport");
        Console.WriteLine("PASS: synthetic Resend transport, message, idempotency and failure classification.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class FakeResend : HttpMessageHandler
    {
        public int Attempts { get; private set; }
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public bool NetworkFailure { get; set; }
        public List<string> IdempotencyKeys { get; } = [];
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Attempts++;
            Check(request.Method == HttpMethod.Post && request.RequestUri == new Uri("https://api.resend.com/emails"),
                "Expected fixed Resend endpoint");
            Check(request.Headers.Authorization?.Parameter == "re_synthetic", "Synthetic bearer");
            IdempotencyKeys.Add(request.Headers.GetValues("Idempotency-Key").Single());
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            if (NetworkFailure) throw new HttpRequestException("Synthetic network failure.");
            return new HttpResponseMessage(Status);
        }
    }
}
