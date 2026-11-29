using Microsoft.Extensions.Configuration;

namespace Khata.Api;

public sealed record AuthSettings(string Origin, string GoogleClientId, string CredentialSource, string? ManagedIdentityClientId,
    string CosmosEndpoint, string CosmosDatabase, string CosmosContainer, bool LocalLoginEnabled = false)
{
    public static AuthSettings Load(IConfiguration config)
    {
        string Required(string key) => !string.IsNullOrWhiteSpace(config[key])
            ? config[key]!
            : throw new InvalidOperationException($"Missing configuration: {key}.");

        var origin = Required("Auth:Origin");
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.Host == "localhost")) ||
            uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidOperationException("Auth:Origin must be an HTTPS origin (HTTP is allowed for localhost only).");
        var source = Required("Auth:CredentialSource");
        if (source is not ("AzureCli" or "ManagedIdentity" or "Emulator"))
            throw new InvalidOperationException("Auth:CredentialSource must be AzureCli, ManagedIdentity or Emulator.");
        var identityId = source == "ManagedIdentity" ? Required("Auth:ManagedIdentityClientId") : null;
        var localLoginEnabled = false;
        if (config["Auth:LocalLoginEnabled"] is { } localLoginValue &&
            !bool.TryParse(localLoginValue, out localLoginEnabled))
            throw new InvalidOperationException("Auth:LocalLoginEnabled must be true or false.");
        var cosmosEndpoint = Required("Cosmos:Endpoint");
        if (source == "Emulator" &&
            (!Uri.TryCreate(cosmosEndpoint, UriKind.Absolute, out var cosmosUri) ||
             cosmosUri.Scheme != Uri.UriSchemeHttps || !cosmosUri.IsLoopback))
            throw new InvalidOperationException("Cosmos:Endpoint must be an HTTPS loopback URL when using the Emulator credential source.");
        if (localLoginEnabled && (source != "Emulator" || uri.Host != "localhost"))
            throw new InvalidOperationException("Auth:LocalLoginEnabled requires the Emulator credential source and a localhost origin.");
        var googleClientId = localLoginEnabled ? config["Auth:GoogleClientId"] ?? "" : Required("Auth:GoogleClientId");
        return new AuthSettings(uri.GetLeftPart(UriPartial.Authority), googleClientId, source,
            identityId, cosmosEndpoint, Required("Cosmos:Database"), Required("Cosmos:Container"), localLoginEnabled);
    }
}
