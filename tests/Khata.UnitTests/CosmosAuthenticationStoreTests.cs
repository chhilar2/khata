using Khata.Application;
using Khata.Infrastructure;
using Microsoft.Azure.Cosmos;
using Moq;
using Document = Khata.Infrastructure.CosmosAuthenticationStore.Document;

namespace Khata.UnitTests;

public class CosmosAuthenticationStoreTests
{
    [Fact]
    public async Task AuthenticationDocumentsUseTheirLookupKeyAsPartitionKey()
    {
        var documents = new List<Document>();
        var container = new Mock<Container>();
        container.Setup(c => c.CreateItemAsync(It.IsAny<Document>(), It.IsAny<PartitionKey?>(),
                It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>()))
            .Callback<Document, PartitionKey?, ItemRequestOptions, CancellationToken>((doc, key, _, _) =>
            {
                Assert.Equal(new PartitionKey(doc.Id), key);
                Assert.Equal(doc.Id, doc.OwnerId);
                documents.Add(doc);
            }).ReturnsAsync(Mock.Of<ItemResponse<Document>>());
        var store = new CosmosAuthenticationStore(container.Object, TimeProvider.System);
        var expires = DateTimeOffset.UtcNow.AddMinutes(10);

        await store.SaveFlowAsync(new LoginFlow("flow-id", "binding", "nonce", expires), default);
        await store.SaveSessionAsync(new UserSession("session-id", "user-id", expires), default);
        await store.GetOrCreateUserAsync(new ExternalIdentity("google", "issuer", "subject"), default);

        Assert.Equal(new[] { "flow", "session", "user" }, documents.Select(doc => doc.Kind));
        Assert.Equal(600, documents[0].Ttl);
        Assert.Equal(28800, documents[1].Ttl);
    }
}
