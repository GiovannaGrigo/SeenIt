using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using SeenIt.Api.DTOs;
using SeenIt.Api.RateLimiting;

namespace SeenIt.Api.Services.EmailVerification;

public sealed class EmailVerificationOptions
{
    public bool Enabled { get; set; }
    public bool ProductionSenderValidated { get; set; }
    public string FrontendBaseUrl { get; set; } = "";
    public int TokenExpirationMinutes { get; set; } = 1440;
    public int ResendCooldownMinutes { get; set; } = 15;
}

public static class EmailVerificationEndpoints
{
    public static void AddEmailVerification(this WebApplicationBuilder builder)
    {
        var configuration = builder.Configuration;
        var production = builder.Environment.IsProduction();
        var resend = configuration.GetSection("Resend");
        builder.Services.Configure<ResendOptions>(resend);
        builder.Services.AddOptions<EmailVerificationOptions>()
            .BindConfiguration("EmailVerification")
            .Validate(options => !options.Enabled ||
                (options.TokenExpirationMinutes is >= 1 and <= 1440 &&
                 options.ResendCooldownMinutes is >= 1 and <= 1440 &&
                 (!production || options.ProductionSenderValidated) &&
                 ResendConfirmationSender.IsConfigured(resend.Get<ResendOptions>() ?? new()) &&
                 Uri.TryCreate(options.FrontendBaseUrl, UriKind.Absolute, out var url) &&
                 (url.Scheme == Uri.UriSchemeHttps || (!production && url.Scheme == Uri.UriSchemeHttp && url.IsLoopback)) &&
                 (!production || !url.IsLoopback) &&
                 url.AbsolutePath == "/" && url.UserInfo == "" && url.Query == "" && url.Fragment == ""),
                "Configure o remetente e a origem do frontend antes de habilitar a ativação.")
            .ValidateOnStart();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddScoped<AccountActivationService>();
        builder.Services.AddHttpClient<ResendConfirmationSender>(client => client.Timeout = TimeSpan.FromSeconds(5))
            .ConfigurePrimaryHttpMessageHandler(() => production
                ? new HttpClientHandler { AllowAutoRedirect = false }
                : new OfflineConfirmationTransport())
            .RemoveAllLoggers();
    }

    public static void MapEmailVerification(this RouteGroupBuilder auth)
    {
        var verification = auth.MapGroup("").AllowAnonymous()
            .AddEndpointFilter((context, next) =>
            {
                context.HttpContext.Response.Headers.CacheControl = "no-store";
                return context.HttpContext.RequestServices.GetRequiredService<IOptions<EmailVerificationOptions>>().Value.Enabled
                    ? next(context)
                    : ValueTask.FromResult<object?>(Results.StatusCode(StatusCodes.Status503ServiceUnavailable));
            });

        verification.MapPost("/register", async (
            RegisterRequest request, AccountActivationService service, CancellationToken cancellationToken) =>
        {
            await service.RegisterAsync(request.Name!, request.Email!, cancellationToken);
            return Accepted();
        }).AddEndpointFilter<RegisterValidationFilter>().RequireRateLimiting(AbuseProtection.Register);

        verification.MapPost("/resend-confirmation", async (
            ResendConfirmationRequest request, AccountActivationService service, CancellationToken cancellationToken) =>
        {
            if (!RegisterValidationFilter.IsValidEmail(request.Email))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["email"] = ["Informe um e-mail válido."] });

            await service.ResendAsync(request.Email!.Trim().ToLowerInvariant(), cancellationToken);
            return Accepted();
        }).WithMetadata(new RequestSizeLimitAttribute(RegisterRequest.MaxBodyBytes))
          .RequireRateLimiting(AbuseProtection.ResendConfirmation);

        verification.MapPost("/activate", async (
            ActivateAccountRequest request, AccountActivationService service, CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.Password) || request.Password.Length is < 8 or > 128)
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["password"] = ["Informe uma senha de 8 a 128 caracteres que não seja composta apenas por espaços."]
                });

            if (request.Token is not { Length: 43 } token ||
                !token.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
                !await service.ActivateAsync(token, request.Password, cancellationToken))
                return Results.BadRequest(new { message = "Link inválido ou expirado." });

            return Results.NoContent();
        }).WithMetadata(new RequestSizeLimitAttribute(RegisterRequest.MaxBodyBytes))
          .RequireRateLimiting(AbuseProtection.ActivateAccount);
    }

    private static IResult Accepted() => Results.Json(
        new { message = "Se a solicitação puder ser atendida, você receberá um e-mail de confirmação." },
        statusCode: StatusCodes.Status202Accepted);

    private sealed class OfflineConfirmationTransport : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.Accepted));
    }
}
