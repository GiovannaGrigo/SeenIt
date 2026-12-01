using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SeenIt.Api.Data;
using SeenIt.Api.Domain;

namespace SeenIt.Api.Services.EmailVerification;

public sealed class AccountActivationService(
    AppDbContext db,
    IPasswordHasher<User> hasher,
    ResendConfirmationSender sender,
    IOptions<EmailVerificationOptions> options,
    TimeProvider clock,
    ILogger<AccountActivationService> logger)
{
    public async Task RegisterAsync(string name, string email, CancellationToken cancellationToken)
    {
        if (await db.Users.AnyAsync(user => user.Email == email, cancellationToken))
            return;

        var now = clock.GetUtcNow().UtcDateTime;
        var user = new User
        {
            Name = name,
            Email = email,
            PasswordHash = "",
            EmailVerificationState = EmailVerificationState.PendingVerification,
            LastConfirmationAttemptAtUtc = now
        };
        var (token, confirmation) = CreateConfirmation(user.Id, now);
        db.AddRange(user, confirmation);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            if (await db.Users.AnyAsync(existing => existing.Email == email, cancellationToken))
                return;
            throw;
        }

        await SendAsync(email, token, confirmation.ExpiresAtUtc, cancellationToken);
    }

    public async Task ResendAsync(string email, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var cutoff = now.AddMinutes(-options.Value.ResendCooldownMinutes);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var pending = db.Users.Where(user => user.Email == email &&
            user.EmailVerificationState == EmailVerificationState.PendingVerification);
        var reserved = await pending
            .Where(user => user.LastConfirmationAttemptAtUtc == null || user.LastConfirmationAttemptAtUtc <= cutoff)
            .ExecuteUpdateAsync(update => update.SetProperty(user => user.LastConfirmationAttemptAtUtc, now), cancellationToken);
        if (reserved == 0) return;

        var userId = await pending.Select(user => user.Id).SingleAsync(cancellationToken);
        await db.EmailConfirmations.Where(item => item.UserId == userId && item.ExpiresAtUtc <= now)
            .ExecuteDeleteAsync(cancellationToken);
        var (token, confirmation) = CreateConfirmation(userId, now);
        db.Add(confirmation);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        await SendAsync(email, token, confirmation.ExpiresAtUtc, cancellationToken);
    }

    public async Task<bool> ActivateAsync(string token, string password, CancellationToken cancellationToken)
    {
        var hash = HashToken(token);
        var now = clock.GetUtcNow().UtcDateTime;
        var validConfirmation = db.EmailConfirmations.Where(item => item.Hash == hash && item.ExpiresAtUtc > now);
        var pending = db.Users.Where(user => user.EmailVerificationState == EmailVerificationState.PendingVerification &&
            validConfirmation.Any(item => item.UserId == user.Id));
        var user = await pending.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (user is null) return false;

        var passwordHash = hasher.HashPassword(user, password);
        now = clock.GetUtcNow().UtcDateTime;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var updated = await pending.Where(candidate => candidate.Id == user.Id)
            .ExecuteUpdateAsync(update => update
                .SetProperty(candidate => candidate.PasswordHash, passwordHash)
                .SetProperty(candidate => candidate.EmailVerificationState, EmailVerificationState.Verified)
                .SetProperty(candidate => candidate.EmailVerifiedAtUtc, now)
                .SetProperty(candidate => candidate.LastConfirmationAttemptAtUtc, (DateTime?)null), cancellationToken);
        if (updated == 0) return false;

        await db.EmailConfirmations.Where(item => item.UserId == user.Id).ExecuteDeleteAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private (string Token, EmailConfirmation Confirmation) CreateConfirmation(Guid userId, DateTime now)
    {
        var token = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        return (token, new EmailConfirmation
        {
            Hash = HashToken(token),
            UserId = userId,
            ExpiresAtUtc = now.AddMinutes(options.Value.TokenExpirationMinutes)
        });
    }

    private static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(token)));

    private async Task SendAsync(string email, string token, DateTime expiresAt, CancellationToken cancellationToken)
    {
        var link = new UriBuilder(new Uri(new Uri(options.Value.FrontendBaseUrl), "/confirmar-email"))
        {
            Fragment = token
        }.Uri;
        var result = await sender.SendAsync(email, link, expiresAt, Guid.NewGuid(), cancellationToken);
        if (result != ConfirmationSendResult.Accepted)
            logger.LogWarning("O envio de confirmação retornou {ConfirmationResult}.", result);
    }
}
