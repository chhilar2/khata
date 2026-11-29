using Khata.Application;
using Microsoft.IdentityModel.Tokens;

namespace Khata.Api;

public sealed class LocalDevelopmentIdentityProvider : IIdentityProvider
{
    private const string CredentialPrefix = "local-development:";

    public static string CreateCredential(string nonce) => CredentialPrefix + nonce;

    public Task<ValidatedIdentity> ValidateTokenAsync(string token, string nonceHash, CancellationToken cancellationToken)
    {
        var nonce = token.StartsWith(CredentialPrefix, StringComparison.Ordinal)
            ? token[CredentialPrefix.Length..]
            : "";
        if (nonce.Length != 43 || !AuthenticationService.FixedEquals(nonceHash, AuthenticationService.Hash(nonce)))
            throw new SecurityTokenException("Invalid local development credential.");

        return Task.FromResult(new ValidatedIdentity(
            new ExternalIdentity("local-development", "khata-local", "test-parent"),
            "Local Test Parent",
            "local-parent@example.test"));
    }
}
