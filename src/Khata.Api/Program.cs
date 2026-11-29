using Khata.Api;
using Khata.Application;
using Khata.Infrastructure;
using Khata.Investments;
using Azure.Core;
using Azure.Identity;
using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

var builder = FunctionsApplication.CreateBuilder(args);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<AuthSettings>(services =>
{
    var settings = AuthSettings.Load(services.GetRequiredService<IConfiguration>());
    var hostedInAzure = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WEBSITE_INSTANCE_ID"));
    if ((settings.CredentialSource == "Emulator" || settings.LocalLoginEnabled) &&
        (!builder.Environment.IsDevelopment() || hostedInAzure))
        throw new InvalidOperationException("The Cosmos emulator and local sign-in are available only in the Development environment.");
    return settings;
});
builder.Services.AddSingleton(_ => new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }));
builder.Services.AddSingleton<IIdentityProvider>(services =>
{
    var settings = services.GetRequiredService<AuthSettings>();
    if (settings.LocalLoginEnabled)
        return new LocalDevelopmentIdentityProvider();
    return new GoogleIdentityProvider(settings.GoogleClientId, services.GetRequiredService<HttpClient>());
});
builder.Services.AddSingleton(services =>
{
    var settings = services.GetRequiredService<AuthSettings>();
    if (settings.CredentialSource == "Emulator")
        return CreateEmulatorClient(settings);
    TokenCredential credential = settings.CredentialSource == "AzureCli"
        ? new AzureCliCredential()
        : new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(settings.ManagedIdentityClientId!));
    return new CosmosClient(settings.CosmosEndpoint, credential, new CosmosClientOptions
    {
        ConsistencyLevel = ConsistencyLevel.Strong,
        SerializerOptions = new CosmosSerializationOptions
        {
            PropertyNamingPolicy = CosmosPropertyNamingPolicy.CamelCase,
            IgnoreNullValues = true
        }
    });
});
builder.Services.AddSingleton<IAuthenticationStore>(services =>
{
    var settings = services.GetRequiredService<AuthSettings>();
    return new CosmosAuthenticationStore(services.GetRequiredService<CosmosClient>()
        .GetContainer(settings.CosmosDatabase, settings.CosmosContainer),
        services.GetRequiredService<TimeProvider>());
});
builder.Services.AddSingleton<IAccountStore>(services =>
{
    var settings = services.GetRequiredService<AuthSettings>();
    return new CosmosAccountStore(services.GetRequiredService<CosmosClient>()
        .GetContainer(settings.CosmosDatabase, settings.CosmosContainer),
        services.GetRequiredService<TimeProvider>());
});
builder.Services.AddSingleton<IManagedProfileStore>(services =>
{
    var settings = services.GetRequiredService<AuthSettings>();
    return new CosmosManagedProfileStore(services.GetRequiredService<CosmosClient>()
        .GetContainer(settings.CosmosDatabase, "managed-profiles"),
        services.GetRequiredService<TimeProvider>());
});
builder.Services.AddSingleton(InvestmentTypeRegistry.Default);
builder.Services.AddSingleton<IBalanceStore>(services =>
{
    var settings = services.GetRequiredService<AuthSettings>();
    return new CosmosBalanceStore(services.GetRequiredService<CosmosClient>()
        .GetContainer(settings.CosmosDatabase, "managed-profiles"), services.GetRequiredService<TimeProvider>(),
        services.GetRequiredService<InvestmentTypeRegistry>());
});
builder.Services.AddSingleton<AuthenticationService>();
builder.Build().Run();

static CosmosClient CreateEmulatorClient(AuthSettings settings)
{
    const string emulatorKey = "C2y6yDjf5/R+ob0N8A7Cgv30VRDJIWEHLM+4QDU5DE2nQ9nDuVTqobD4b8mGGyPMbIZnqyMsEcaGQy67XIw/Jw==";
    var client = new CosmosClient(settings.CosmosEndpoint, emulatorKey, new CosmosClientOptions
    {
        ConsistencyLevel = ConsistencyLevel.Strong,
        ConnectionMode = ConnectionMode.Gateway,
        LimitToEndpoint = true,
        HttpClientFactory = () => new HttpClient(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (request, certificate, _, errors) =>
                request?.RequestUri?.IsLoopback == true &&
                certificate?.GetNameInfo(X509NameType.DnsName, false) == "localhost" &&
                errors == SslPolicyErrors.RemoteCertificateChainErrors
        }),
        SerializerOptions = new CosmosSerializationOptions
        {
            PropertyNamingPolicy = CosmosPropertyNamingPolicy.CamelCase,
            IgnoreNullValues = true
        }
    });

    var database = client.CreateDatabaseIfNotExistsAsync(settings.CosmosDatabase).GetAwaiter().GetResult().Database;
    database.CreateContainerIfNotExistsAsync(
        new ContainerProperties(settings.CosmosContainer, "/id") { DefaultTimeToLive = -1 }).GetAwaiter().GetResult();
    database.CreateContainerIfNotExistsAsync(
        new ContainerProperties("managed-profiles", "/ownerId") { DefaultTimeToLive = -1 }).GetAwaiter().GetResult();
    return client;
}
