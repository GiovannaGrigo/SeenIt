using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using SeenIt.Api.Domain;

namespace SeenIt.Api.Services;

internal sealed class LoginPasswordWork
{
    private readonly PasswordHasher<User> hasher = new();
    private readonly User placeholder = new() { Name = "", Email = "", PasswordHash = "" };

    public LoginPasswordWork()
    {
        placeholder.PasswordHash = hasher.HashPassword(placeholder, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
    }

    public void VerifyWithoutAccount(string password) =>
        hasher.VerifyHashedPassword(placeholder, placeholder.PasswordHash, password);
}
