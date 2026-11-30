using System.Data.Common;
using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using SeenIt.Api.Data;
using SeenIt.Api.Domain;
using SeenIt.Api.Services;
using SeenIt.Api.Services.Avatars;

// TokenService is only an assembly marker: WebApplicationFactory executes the API's
// actual entry point (Program.cs), including its middleware and route registration.
internal sealed class RegistrationFactory : WebApplicationFactory<TokenService>
{
    public bool CheckRateLimiting { get; init; }
    public int GlobalPerMinute { get; init; } = 10000;
    public Dictionary<string, string> Settings { get; init; } = [];
    public Action<IServiceCollection>? ExtraServices { get; init; }
    public ILoggerProvider? LogProvider { get; init; }
    // Fixed loopback-only disposable PostgreSQL. Never read ambient production connections.
    public bool IsolatedPostgres { get; init; }
    public bool ActivationPostgres { get; init; }
    public const string ActivationConnection = "Host=127.0.0.1;Port=55422;Database=seenit_f422;Username=seenit_local;Timeout=3;Command Timeout=10";
    public const string PostgresConnection = "Host=127.0.0.1;Port=15432;Database=seenit_b03;Username=postgres;Password=synthetic_b03_local_only;Timeout=3;Command Timeout=10";
    public SqliteConnection Connection { get; } = new("Data Source=:memory:");
    public DatabaseProbe Database { get; } = new();
    public ObservedHasher Hasher { get; } = new();
    public ConfirmationTransport Confirmation { get; } = new();
    public TestClock Clock { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Production");
        builder.UseSetting("RateLimiting:GlobalPerMinute", GlobalPerMinute.ToString());
        builder.UseSetting("RateLimiting:Register:PerMinute", CheckRateLimiting ? "2" : "10000");
        builder.UseSetting("RateLimiting:Register:Concurrency", ActivationPostgres ? "4" : "1");
        builder.UseSetting("RateLimiting:ResendConfirmation:PerMinute", CheckRateLimiting ? "2" : "10000");
        builder.UseSetting("RateLimiting:ActivateAccount:PerMinute", "10000");
        builder.UseSetting("RateLimiting:Login:PerMinute", CheckRateLimiting ? "2" : "10000");
        builder.UseSetting("RateLimiting:Mutation:PerMinute", "2");
        // Synthetic settings override ambient configuration; no production secrets required.
        builder.UseSetting("Jwt:Key", Convert.ToBase64String(Enumerable.Range(1, 32).Select(n => (byte)n).ToArray()));
        builder.UseSetting("Jwt:Issuer", "SeenIt.LocalChecks");
        builder.UseSetting("Jwt:Audience", "SeenIt.LocalChecks.Client");
        builder.UseSetting("Jwt:ExpirationMinutes", "120");
        builder.UseSetting("ConnectionStrings:DefaultConnection", "unused-replaced-by-sqlite");
        builder.UseSetting("SupabaseStorage:Url", "https://localchecksonly.supabase.co");
        builder.UseSetting("SupabaseStorage:SecretKey", "sb_secret_synthetic_local_checks_only");
        builder.UseSetting("SupabaseStorage:Bucket", "avatars");
        builder.UseSetting("EmailVerification:Enabled", "true");
        builder.UseSetting("EmailVerification:ProductionSenderValidated", "true");
        builder.UseSetting("EmailVerification:FrontendBaseUrl", "https://frontend.example.invalid");
        builder.UseSetting("Resend:ApiKey", "re_synthetic");
        builder.UseSetting("Resend:FromEmail", "accounts@example.invalid");
        foreach (var (key, value) in Settings) builder.UseSetting(key, value);
        builder.ConfigureLogging(logging =>
        {
            logging.ClearProviders();
            if (LogProvider is { } provider) logging.AddProvider(provider);
        });
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<AppDbContext>();
            services.RemoveAll<DbContextOptions<AppDbContext>>();
            services.RemoveAll<IDbContextOptionsConfiguration<AppDbContext>>();
            if (ActivationPostgres)
                services.AddDbContext<AppDbContext>(options => options.UseNpgsql(ActivationConnection).AddInterceptors(Database));
            else if (IsolatedPostgres)
                services.AddDbContext<AppDbContext>(options => options.UseNpgsql(PostgresConnection, pg => pg.MaxBatchSize(1)).AddInterceptors(Database));
            else
            {
                Connection.Open();
                services.AddDbContext<AppDbContext>(options => options.UseSqlite(Connection).AddInterceptors(Database));
            }
            services.RemoveAll<IPasswordHasher<User>>();
            services.AddSingleton<IPasswordHasher<User>>(Hasher);
            services.RemoveAll<IAvatarStorageService>();
            services.AddSingleton<IAvatarStorageService, IsolatedAvatars>();
            // Fail closed if a path unexpectedly tries to access an external HTTP service.
            services.RemoveAll<IHttpClientFactory>();
            services.AddSingleton<IHttpClientFactory>(new NoExternalHttp(Confirmation));
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(Clock);
            ExtraServices?.Invoke(services);
        });
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await Connection.DisposeAsync();
        Confirmation.Dispose();
    }

    private sealed class NoExternalHttp(ConfirmationTransport transport) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => name == "ResendConfirmationSender"
            ? new HttpClient(transport, disposeHandler: false)
            : throw new InvalidOperationException("External HTTP is forbidden in registration checks.");
    }

    private sealed class IsolatedAvatars : IAvatarStorageService
    {
        public string? GetPublicUrl(Guid userId, string? path, Microsoft.AspNetCore.Http.HttpRequest request) => null;
        public Task<string> UploadAsync(Guid userId, ValidatedAvatar image, CancellationToken cancellationToken) => throw new InvalidOperationException("Unexpected upload.");
        public Task DeleteAsync(Guid userId, string path, CancellationToken cancellationToken) => throw new InvalidOperationException("Unexpected deletion.");
    }
}

internal sealed class TestClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
}

internal sealed class ConfirmationTransport : HttpMessageHandler
{
    public ConcurrentQueue<(string Email, string Token)> Messages { get; } = new();
    public HttpStatusCode Status { get; set; } = HttpStatusCode.Accepted;
    public TaskCompletionSource? SendGate { get; set; }
    public TaskCompletionSource SendEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri != new Uri("https://api.resend.com/emails") ||
            request.Headers.Authorization?.Parameter != "re_synthetic")
            throw new InvalidOperationException("Unexpected synthetic transport request.");

        using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
        var text = payload.RootElement.GetProperty("text").GetString()!;
        var link = new Uri(text.Split('\n').Single(line => line.StartsWith("https://frontend.example.invalid/")).Trim());
        Messages.Enqueue((payload.RootElement.GetProperty("to")[0].GetString()!, link.Fragment[1..]));
        SendEntered.TrySetResult();
        if (SendGate is { } gate) await gate.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
        return new HttpResponseMessage(Status);
    }
}

internal sealed class ObservedHasher : IPasswordHasher<User>
{
    private readonly PasswordHasher<User> inner = new();
    public int HashCalls { get; private set; }
    public int VerifyCalls { get; private set; }
    public string HashPassword(User user, string password)
    {
        HashCalls++;
        return inner.HashPassword(user, password);
    }
    public PasswordVerificationResult VerifyHashedPassword(User user, string hashedPassword, string providedPassword)
    {
        VerifyCalls++;
        return inner.VerifyHashedPassword(user, hashedPassword, providedPassword);
    }
}

internal sealed class DatabaseProbe : DbCommandInterceptor, ISaveChangesInterceptor
{
    public int Commands { get; private set; }
    public int Saves { get; private set; }
    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result) { Commands++; return result; }
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) { Commands++; return ValueTask.FromResult(result); }
    public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result) { Commands++; return result; }
    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) { Commands++; return ValueTask.FromResult(result); }
    public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result) { Commands++; return result; }
    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default) { Commands++; return ValueTask.FromResult(result); }
    public InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result) { Saves++; return result; }
    public ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) { Saves++; return ValueTask.FromResult(result); }
}
