using System.Security.Cryptography;
using Microsoft.IdentityModel.JsonWebTokens;
using Tronee.Api.Features.Identity;

namespace Tronee.UnitTests.Identity;

public sealed class AccessTokensTests
{
    [Fact]
    public async Task AccessJwtCarriesOnlySessionIdentityAndRespectsTheSessionDeadline()
    {
        var credentials = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var tokens = AccessTokens.FromConfiguration(credentials);
        var now = DateTimeOffset.UtcNow;
        var userId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var sessionDeadline = now.AddMinutes(2);
        var issued = tokens.Create(userId, sessionId, sessionDeadline, now);
        Assert.Equal(sessionDeadline.ToUnixTimeSeconds(), issued.ExpiresAt.ToUnixTimeSeconds());

        var validator = new JsonWebTokenHandler();
        var result = await validator.ValidateTokenAsync(issued.AccessToken, tokens.ValidationParameters());
        Assert.True(result.IsValid);
        Assert.Equal(userId.ToString(), result.ClaimsIdentity.FindFirst(JwtRegisteredClaimNames.Sub)?.Value);
        Assert.Equal(sessionId.ToString(), result.ClaimsIdentity.FindFirst(IdentityAccess.SessionClaim)?.Value);
        Assert.Null(result.ClaimsIdentity.FindFirst(IdentityAccess.CapabilityClaim));
        Assert.Null(result.ClaimsIdentity.FindFirst(IdentityAccess.AdminPermissionClaim));

        var past = now.AddHours(-1);
        var expired = tokens.Create(userId, sessionId, past.AddMinutes(2), past);
        Assert.False((await validator.ValidateTokenAsync(expired.AccessToken, tokens.ValidationParameters())).IsValid);
    }
}
