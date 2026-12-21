using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace Tronee.Api.Features.Identity;

internal sealed class IdentityPasswords
{
    private static readonly object Subject = new();
    private readonly PasswordHasher<object> hasher = new(Options.Create(new PasswordHasherOptions
    {
        IterationCount = 210_000
    }));
    private readonly string dummyHash;

    public IdentityPasswords() => dummyHash = Hash(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));

    public string Hash(string password) => hasher.HashPassword(Subject, password);

    public bool Verify(string? storedHash, string password)
    {
        try
        {
            var result = hasher.VerifyHashedPassword(Subject, storedHash ?? dummyHash, password);
            return storedHash is not null && result != PasswordVerificationResult.Failed;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
