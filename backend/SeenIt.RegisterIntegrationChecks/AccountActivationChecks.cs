using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using SeenIt.Api.Data;
using SeenIt.Api.Domain;

internal static class AccountActivationChecks
{
    private const string PreviousMigration = "20261106114244_AddSeriesAnimeClassification";
    private const string LegacyEmail = "legacy@example.invalid";
    private const string Password = "  synthetic password  ";

    public static async Task RunAsync(bool postgres = false)
    {
        var pendingEmail = "pending@example.invalid";
        var logs = new ActivationLogs();
        await using var factory = new RegistrationFactory
        {
            ActivationPostgres = postgres,
            LogProvider = logs
        };
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        var legacy = new User { Name = "Legacy", Email = LegacyEmail, PasswordHash = "" };
        var legacySeriesId = Guid.NewGuid();
        legacy.PasswordHash = new PasswordHasher<User>().HashPassword(legacy, Password);
        await WithDbAsync(factory, async db =>
        {
            if (postgres)
            {
                Check(!(await db.Database.GetAppliedMigrationsAsync()).Any(), "Use a fresh disposable activation database.");
                var migrator = db.GetService<IMigrator>();
                await migrator.MigrateAsync(PreviousMigration);
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO "Users" ("Id", "Name", "Email", "PasswordHash", "CreatedAtUtc")
                    VALUES ({legacy.Id}, {legacy.Name}, {legacy.Email}, {legacy.PasswordHash}, {legacy.CreatedAtUtc})
                    """);
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO "UserSeries" ("Id", "UserId", "ExternalSeriesId", "Name", "Status", "AddedAtUtc", "UpdatedAtUtc", "IsFavorite")
                    VALUES ({legacySeriesId}, {legacy.Id}, 1, 'Synthetic series', 1, {legacy.CreatedAtUtc}, {legacy.CreatedAtUtc}, true)
                    """);
                await db.Database.MigrateAsync();
            }
            else
            {
                await db.Database.EnsureCreatedAsync();
                db.Users.Add(legacy);
                await db.SaveChangesAsync();
            }
            var stored = await db.Users.SingleAsync(user => user.Id == legacy.Id);
            Check(stored.PasswordHash == legacy.PasswordHash && stored.EmailVerifiedAtUtc is null &&
                stored.EmailVerificationState == EmailVerificationState.Legacy, "Legacy identity/hash and status");
            if (postgres)
                Check(await db.UserSeries.AnyAsync(series => series.Id == legacySeriesId && series.UserId == legacy.Id && series.IsFavorite),
                    "Legacy library relationship and favorite preserved");
        });

        Task<HttpResponseMessage> Register(string email) =>
            client.PostAsJsonAsync("/api/auth/register", new { name = "Synthetic", email });
        Task<HttpResponseMessage> Login(string email, string password = Password) =>
            client.PostAsJsonAsync("/api/auth/login", new { email, password });
        Task<HttpResponseMessage> Activate(string token, string password = Password) =>
            client.PostAsJsonAsync("/api/auth/activate", new { token, password });
        Task<HttpResponseMessage> Resend(string email) =>
            client.PostAsJsonAsync("/api/auth/resend-confirmation", new { email });

        using var created = await Register(pendingEmail);
        var generic = await PublicResponseAsync(created);
        using var duplicate = await Register(LegacyEmail);
        Check(generic == await PublicResponseAsync(duplicate), "Same contract for new and legacy email");
        Check(factory.Confirmation.Messages.Count == 1 && factory.Hasher.HashCalls == 0, "Only pending account requests delivery");
        var original = factory.Confirmation.Messages.Single().Token;
        await WithDbAsync(factory, async db =>
        {
            var pending = await db.Users.SingleAsync(user => user.Email == pendingEmail);
            var saved = await db.EmailConfirmations.SingleAsync();
            Check(pending.PasswordHash == "" && saved.UserId == pending.Id &&
                saved.Hash == Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(original))) &&
                saved.ExpiresAtUtc == factory.Clock.Now.UtcDateTime.AddHours(24), "Only token hash persisted with expected expiry");
        });
        using var pendingLogin = await Login(pendingEmail);
        using var missingLogin = await Login("missing@example.invalid");
        using var badPassword = await Login(LegacyEmail, "incorrect");
        Check(pendingLogin.StatusCode == HttpStatusCode.Unauthorized && missingLogin.StatusCode == pendingLogin.StatusCode &&
            badPassword.StatusCode == pendingLogin.StatusCode &&
            await pendingLogin.Content.ReadAsStringAsync() == await missingLogin.Content.ReadAsStringAsync() &&
            await pendingLogin.Content.ReadAsStringAsync() == await badPassword.Content.ReadAsStringAsync(),
            "Uniform unauthorized response");
        using var legacyLogin = await Login(LegacyEmail);
        Check(legacyLogin.StatusCode == HttpStatusCode.OK, "Legacy can log in");

        using var cooling = await Resend(pendingEmail);
        using var unknown = await Resend("missing@example.invalid");
        Check(generic == await PublicResponseAsync(cooling) && generic == await PublicResponseAsync(unknown) &&
            factory.Confirmation.Messages.Count == 1, "Uniform resend during cooldown");
        factory.Clock.Now = factory.Clock.Now.AddMinutes(16);
        factory.Confirmation.Status = HttpStatusCode.TooManyRequests;
        using var limited = await Resend(pendingEmail);
        Check(generic == await PublicResponseAsync(limited) && factory.Confirmation.Messages.Count == 2, "Provider 429 remains generic");
        factory.Clock.Now = factory.Clock.Now.AddMinutes(16);
        factory.Confirmation.Status = HttpStatusCode.Forbidden;
        using var rejected = await Resend(pendingEmail);
        Check(generic == await PublicResponseAsync(rejected) && factory.Confirmation.Messages.Count == 3, "Provider rejection remains generic");

        foreach (var invalidPassword in new[] { "short", new string(' ', 8), new string('p', 129) })
        {
            using var weak = await Activate(original, invalidPassword);
            Check(weak.StatusCode == HttpStatusCode.BadRequest && factory.Hasher.HashCalls == 0,
                "Invalid password rejected before hash");
        }
        using var bogus = await Activate(new string('x', 43));
        Check(bogus.StatusCode == HttpStatusCode.BadRequest, "Unknown token rejected");

        if (postgres)
        {
            await WithDbAsync(factory, db => db.Database.ExecuteSqlRawAsync("""
                CREATE FUNCTION seenit_test_fail_delete() RETURNS trigger LANGUAGE plpgsql AS
                $$ BEGIN RAISE EXCEPTION 'synthetic token deletion failure'; END; $$;
                CREATE TRIGGER seenit_test_fail_delete BEFORE DELETE ON "EmailConfirmations"
                FOR EACH ROW EXECUTE FUNCTION seenit_test_fail_delete();
                """));
            try
            {
                using var failed = await Activate(original);
                Check(failed.StatusCode == HttpStatusCode.InternalServerError, "Injected failure must reach the transaction");
            }
            catch (PostgresException exception) when (exception.SqlState == "P0001") { }
            await WithDbAsync(factory, async db =>
            {
                var pending = await db.Users.SingleAsync(user => user.Email == pendingEmail);
                Check(pending.EmailVerificationState == EmailVerificationState.PendingVerification && pending.PasswordHash == "" &&
                    await db.EmailConfirmations.CountAsync() == 3, "Failed deletion must roll back activation");
                await db.Database.ExecuteSqlRawAsync("""
                    DROP TRIGGER seenit_test_fail_delete ON "EmailConfirmations";
                    DROP FUNCTION seenit_test_fail_delete();
                    """);
            });
        }

        var activationResponses = postgres
            ? await Task.WhenAll(Activate(original), Activate(original))
            : [await Activate(original)];
        Check(activationResponses.Count(response => response.StatusCode == HttpStatusCode.NoContent) == 1 &&
            activationResponses.All(response => response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.BadRequest),
            "Exactly one activation wins");
        foreach (var response in activationResponses)
        {
            using var disposable = response;
            Check(!response.Headers.Contains("Set-Cookie") && response.Headers.CacheControl?.NoStore == true &&
                (response.StatusCode != HttpStatusCode.NoContent || await response.Content.ReadAsStringAsync() == ""),
                "Activation does not start a session");
        }
        foreach (var message in factory.Confirmation.Messages)
        {
            using var reused = await Activate(message.Token);
            Check(reused.StatusCode == HttpStatusCode.BadRequest, "All sibling tokens and the used token are invalidated");
        }
        using var verifiedLogin = await Login(pendingEmail);
        using var trimmedLogin = await Login(pendingEmail, Password.Trim());
        Check(verifiedLogin.StatusCode == HttpStatusCode.OK && trimmedLogin.StatusCode == HttpStatusCode.Unauthorized,
            "Verified account logs in with its exact password");
        await WithDbAsync(factory, async db =>
        {
            var verified = await db.Users.SingleAsync(user => user.Email == pendingEmail);
            Check(verified.EmailVerificationState == EmailVerificationState.Verified && verified.EmailVerifiedAtUtc is not null &&
                verified.PasswordHash != Password && !await db.EmailConfirmations.AnyAsync(), "Verified state, hash and token removal");
        });
        factory.Confirmation.Status = HttpStatusCode.Accepted;
        const string expiredEmail = "expired@example.invalid";
        using var expiring = await Register(expiredEmail);
        var expiredToken = factory.Confirmation.Messages.Last().Token;
        factory.Clock.Now = factory.Clock.Now.AddHours(24);
        using var expired = await Activate(expiredToken);
        Check(expired.StatusCode == HttpStatusCode.BadRequest, "Token rejected at expiry boundary");
        using var resent = await Resend(expiredEmail);
        Check(generic == await PublicResponseAsync(resent), "Resend after expiry stays generic");
        var replacementToken = factory.Confirmation.Messages.Last().Token;
        using var reactivated = await Activate(replacementToken);
        Check(replacementToken != expiredToken && reactivated.StatusCode == HttpStatusCode.NoContent,
            "Replacement link works after expiration");
        const string revokedEmail = "revoked@example.invalid";
        using var revocable = await Register(revokedEmail);
        var revokedToken = factory.Confirmation.Messages.Last().Token;
        await WithDbAsync(factory, db => db.EmailConfirmations
            .Where(item => item.Hash == Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(revokedToken))))
            .ExecuteDeleteAsync());
        using var revoked = await Activate(revokedToken);
        Check(revoked.StatusCode == HttpStatusCode.BadRequest, "Revoked token rejected while its account remains pending");

        if (postgres)
        {
            var concurrentEmail = "concurrent@example.invalid";
            var parallel = await Task.WhenAll(Register(concurrentEmail), Register(concurrentEmail));
            foreach (var response in parallel)
            {
                using var disposable = response;
                Check(generic == await PublicResponseAsync(response), "Concurrent registration contract");
            }
            Check(factory.Confirmation.Messages.Count(item => item.Email == concurrentEmail) == 1, "Concurrent registration sends once");
            factory.Clock.Now = factory.Clock.Now.AddMinutes(16);
            var resends = await Task.WhenAll(Resend(concurrentEmail), Resend(concurrentEmail));
            foreach (var response in resends)
            {
                using var disposable = response;
                Check(generic == await PublicResponseAsync(response), "Concurrent resend contract");
            }
            Check(factory.Confirmation.Messages.Count(item => item.Email == concurrentEmail) == 2, "Concurrent resend reserves cooldown once");
            await WithDbAsync(factory, async db =>
            {
                Check(await db.Users.CountAsync(user => user.Email == concurrentEmail) == 1, "Unique email survives the race");
                try
                {
                    await db.GetService<IMigrator>().MigrateAsync(PreviousMigration);
                    throw new InvalidOperationException("Database rollback must reject pending accounts.");
                }
                catch (PostgresException exception) when (exception.SqlState == "P0001") { }
                await db.Users.Where(user => user.EmailVerificationState == EmailVerificationState.PendingVerification).ExecuteDeleteAsync();
                await db.GetService<IMigrator>().MigrateAsync(PreviousMigration);
                await db.Database.MigrateAsync();
                var migrated = await db.Users.SingleAsync(user => user.Id == legacy.Id);
                Check(migrated.PasswordHash == legacy.PasswordHash &&
                    await db.UserSeries.AnyAsync(series => series.Id == legacySeriesId && series.UserId == legacy.Id && series.IsFavorite),
                    "Disposable migration round trip preserves legacy identity, hash and relationships");
            });
        }

        var confidential = factory.Confirmation.Messages.SelectMany(message => new[] { message.Email, message.Token })
            .Append(Password).Append(Password.Trim()).Append("re_synthetic").Append(LegacyEmail).ToArray();
        Check(logs.Messages.Any(message => message.Text.Contains("TemporaryFailure")), "Temporary failure diagnostic captured");
        Check(logs.Messages.Any(message => message.Text.Contains("Rejected")), "Permanent failure diagnostic captured");
        var disclosures = logs.Messages.Where(message => confidential.Any(value => message.Text.Contains(value, StringComparison.Ordinal)))
            .Select(message => $"{message.Category}/{message.EventId}").Distinct().ToArray();
        Check(disclosures.Length == 0,
            $"Backend diagnostics do not expose account or confirmation data ({string.Join(", ", disclosures)}).");

        Console.WriteLine(postgres
            ? "PASS: PostgreSQL activation, migration/rollback, concurrent registration/resend/activation and transactional failure."
            : "PASS: account activation, pending and legacy login, token expiry/reuse, resend cooldown and provider failures.");
    }

    public static async Task ConfigurationAsync()
    {
        await using var disabled = new RegistrationFactory { Settings = { ["EmailVerification:Enabled"] = "false" } };
        using var client = disabled.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using var response = await client.PostAsJsonAsync("/api/auth/register", new { name = "Local", email = "pending@example.invalid" });
        Check(response.StatusCode == HttpStatusCode.ServiceUnavailable && disabled.Database.Commands == 0 &&
            disabled.Confirmation.Messages.IsEmpty, "Disabled feature fails closed before touching data or transport");

        await using var invalid = new RegistrationFactory { Settings = { ["EmailVerification:ProductionSenderValidated"] = "false" } };
        try
        {
            using var unexpected = invalid.CreateClient();
            throw new InvalidOperationException("Production activation must require a validated sender.");
        }
        catch (OptionsValidationException) { }
        Console.WriteLine("PASS: activation disabled by default and production sender validation.");
    }

    private static async Task<string> PublicResponseAsync(HttpResponseMessage response)
    {
        Check(response.StatusCode == HttpStatusCode.Accepted && response.Headers.CacheControl?.NoStore == true &&
            response.Headers.Location is null && !response.Headers.Contains("Set-Cookie") &&
            response.Content.Headers.ContentType?.MediaType == "application/json", "Public confirmation response headers");
        return await response.Content.ReadAsStringAsync();
    }

    private static async Task WithDbAsync(RegistrationFactory factory, Func<AppDbContext, Task> action)
    {
        using var scope = factory.Services.CreateScope();
        await action(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class ActivationLogs : ILoggerProvider
    {
        public System.Collections.Concurrent.ConcurrentQueue<(string Category, EventId EventId, string Text)> Messages { get; } = new();
        public ILogger CreateLogger(string categoryName) => new CaptureLogger(categoryName, Messages);
        public void Dispose() { }

        private sealed class CaptureLogger(string categoryName,
            System.Collections.Concurrent.ConcurrentQueue<(string Category, EventId EventId, string Text)> messages) : ILogger
        {
            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public void Log<TState>(
                LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel)) messages.Enqueue((categoryName, eventId, formatter(state, exception)));
            }
        }
    }
}
