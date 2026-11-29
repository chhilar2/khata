using Khata.Api;
using Microsoft.Extensions.Configuration;

namespace Khata.UnitTests;

public class AuthSettingsTests
{
    [Fact]
    public void EmulatorCredentialSourceRejectsNonLoopbackEndpoints()
    {
        var config = Configuration(
            ("Auth:Origin", "http://localhost:5173"),
            ("Auth:CredentialSource", "Emulator"),
            ("Auth:LocalLoginEnabled", "true"),
            ("Cosmos:Endpoint", "https://example.test"),
            ("Cosmos:Database", "khata-local"),
            ("Cosmos:Container", "authentication"));

        var exception = Assert.Throws<InvalidOperationException>(() => AuthSettings.Load(config));

        Assert.Contains("loopback", exception.Message);
    }

    [Fact]
    public void LocalLoginRequiresEmulatorMode()
    {
        var config = Configuration(
            ("Auth:Origin", "http://localhost:5173"),
            ("Auth:CredentialSource", "AzureCli"),
            ("Auth:LocalLoginEnabled", "true"),
            ("Cosmos:Endpoint", "https://localhost:8081"),
            ("Cosmos:Database", "khata-local"),
            ("Cosmos:Container", "authentication"));

        var exception = Assert.Throws<InvalidOperationException>(() => AuthSettings.Load(config));

        Assert.Contains("Emulator", exception.Message);
    }

    [Fact]
    public void LocalLoginAllowsAnEmptyGoogleClientIdOnlyWithLocalSettings()
    {
        var config = Configuration(
            ("Auth:Origin", "http://localhost:5173"),
            ("Auth:CredentialSource", "Emulator"),
            ("Auth:LocalLoginEnabled", "true"),
            ("Cosmos:Endpoint", "https://localhost:8081"),
            ("Cosmos:Database", "khata-local"),
            ("Cosmos:Container", "authentication"));

        var settings = AuthSettings.Load(config);

        Assert.True(settings.LocalLoginEnabled);
        Assert.Equal("", settings.GoogleClientId);
    }

    private static IConfiguration Configuration(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(value => value.Key, value => (string?)value.Value))
            .Build();
}
