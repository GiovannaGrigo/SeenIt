namespace SeenIt.Api.Domain;

public sealed class User
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string Name { get; set; }
    public required string Email { get; set; }
    public required string PasswordHash { get; set; }
    public EmailVerificationState EmailVerificationState { get; set; }
    public DateTime? EmailVerifiedAtUtc { get; set; }
    public DateTime? LastConfirmationAttemptAtUtc { get; set; }
    public string? AvatarFileName { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public ICollection<UserSeries> Series { get; set; } = [];
}

public enum EmailVerificationState
{
    Legacy = 0,
    PendingVerification = 1,
    Verified = 2
}
