namespace SeenIt.Api.Domain;

public sealed class EmailConfirmation
{
    public required string Hash { get; init; }
    public Guid UserId { get; init; }
    public DateTime ExpiresAtUtc { get; init; }
}
