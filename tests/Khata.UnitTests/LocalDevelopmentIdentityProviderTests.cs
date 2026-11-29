using Khata.Api;
using Khata.Application;
using Microsoft.IdentityModel.Tokens;

namespace Khata.UnitTests;

public class LocalDevelopmentIdentityProviderTests
{
    [Fact]
    public async Task ValidLocalCredentialMustMatchTheFlowNonce()
    {
        var nonce = Convert.ToBase64String(new byte[32]).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var provider = new LocalDevelopmentIdentityProvider();

        var identity = await provider.ValidateTokenAsync(
            LocalDevelopmentIdentityProvider.CreateCredential(nonce),
            AuthenticationService.Hash(nonce),
            default);

        Assert.Equal("local-development", identity.Identity.Provider);
        Assert.Equal("test-parent", identity.Identity.Subject);
    }

    [Fact]
    public async Task LocalCredentialWithAnotherNonceIsRejected()
    {
        var provider = new LocalDevelopmentIdentityProvider();
        var token = LocalDevelopmentIdentityProvider.CreateCredential(new string('a', 43));

        await Assert.ThrowsAsync<SecurityTokenException>(() => provider.ValidateTokenAsync(
            token,
            AuthenticationService.Hash(new string('b', 43)),
            default));
    }
}
