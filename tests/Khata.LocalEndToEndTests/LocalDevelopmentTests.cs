using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Khata.LocalEndToEndTests;

public class LocalDevelopmentTests
{
    private const string Origin = "http://localhost:5173";
    private const string SessionCookieName = "__Host-khata-session";

    [Fact]
    public async Task LocalSignInAndManagedProfileCrudWorkAgainstTheEmulator()
    {
        using var client = CreateLocalClient();
        var auth = await SignInAsync(client);
        using var created = await CreateProfileAsync(client, auth, "Local E2E " + Guid.NewGuid().ToString("N"));
        var profile = await created.Content.ReadFromJsonAsync<ProfileResponse>();
        Assert.NotNull(profile);

        using var getRequest = AuthenticatedRequest(HttpMethod.Get, $"api/managed-profiles/{profile.Id}", auth);
        using var getResponse = await client.SendAsync(getRequest);
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);

        using var listRequest = AuthenticatedRequest(HttpMethod.Get, "api/managed-profiles", auth);
        using var listResponse = await client.SendAsync(listRequest);
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        using var list = await JsonDocument.ParseAsync(await listResponse.Content.ReadAsStreamAsync());
        Assert.Contains(list.RootElement.GetProperty("items").EnumerateArray(),
            item => item.GetProperty("id").GetString() == profile.Id);

        using var updateRequest = AuthenticatedRequest(HttpMethod.Put, $"api/managed-profiles/{profile.Id}", auth);
        updateRequest.Headers.Add("Origin", Origin);
        updateRequest.Headers.TryAddWithoutValidation("If-Match", profile.Version);
        updateRequest.Content = JsonContent.Create(new { displayName = "Updated local E2E", dateOfBirth = (string?)null });
        using var updateResponse = await client.SendAsync(updateRequest);
        Assert.Equal(HttpStatusCode.OK, updateResponse.StatusCode);
        var updated = await updateResponse.Content.ReadFromJsonAsync<ProfileResponse>();
        Assert.NotNull(updated);

        using var deleteRequest = AuthenticatedRequest(HttpMethod.Delete, $"api/managed-profiles/{profile.Id}", auth);
        deleteRequest.Headers.Add("Origin", Origin);
        deleteRequest.Headers.TryAddWithoutValidation("If-Match", updated.Version);
        using var deleteResponse = await client.SendAsync(deleteRequest);
        Assert.Equal(HttpStatusCode.NoContent, deleteResponse.StatusCode);

        using var missingRequest = AuthenticatedRequest(HttpMethod.Get, $"api/managed-profiles/{profile.Id}", auth);
        using var missingResponse = await client.SendAsync(missingRequest);
        Assert.Equal(HttpStatusCode.NotFound, missingResponse.StatusCode);
    }

    [Fact]
    public async Task LocalFinancialWritesFollowConfiguredFeatureGate()
    {
        using var client = CreateLocalClient();
        var auth = await SignInAsync(client);
        using var createResponse = await CreateProfileAsync(client, auth, "Local finance E2E " + Guid.NewGuid().ToString("N"));
        var profile = await createResponse.Content.ReadFromJsonAsync<ProfileResponse>();
        Assert.NotNull(profile);

        using var balanceRequest = AuthenticatedRequest(HttpMethod.Get, $"api/managed-profiles/{profile.Id}/balance", auth);
        using var balanceResponse = await client.SendAsync(balanceRequest);
        Assert.Equal(HttpStatusCode.OK, balanceResponse.StatusCode);
        var balance = await balanceResponse.Content.ReadFromJsonAsync<BalanceResponse>();
        Assert.NotNull(balance);

        var financialWritesEnabled = Environment.GetEnvironmentVariable("KHATA_E2E_FINANCIAL_WRITES") != "false";
        if (financialWritesEnabled)
        {
            using var currencyRequest = AuthenticatedRequest(HttpMethod.Put, $"api/balances/{balance.Id}", auth);
            currencyRequest.Headers.Add("Origin", Origin);
            currencyRequest.Headers.TryAddWithoutValidation("If-Match", balance.Version);
            currencyRequest.Content = JsonContent.Create(new { currency = "USD" });
            using var currencyResponse = await client.SendAsync(currencyRequest);
            Assert.Equal(HttpStatusCode.OK, currencyResponse.StatusCode);
            balance = await currencyResponse.Content.ReadFromJsonAsync<BalanceResponse>();
            Assert.NotNull(balance);
        }

        using var deposit = AuthenticatedRequest(HttpMethod.Post, $"api/balances/{balance.Id}/ledger", auth);
        deposit.Headers.Add("Origin", Origin);
        deposit.Headers.TryAddWithoutValidation("If-Match", balance.Version);
        deposit.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("D"));
        deposit.Content = JsonContent.Create(new { operation = "deposit", amount = "12.34" });
        using var depositResponse = await client.SendAsync(deposit);

        if (financialWritesEnabled)
        {
            Assert.Equal(HttpStatusCode.Created, depositResponse.StatusCode);
            using var cashRequest = AuthenticatedRequest(HttpMethod.Get, $"api/balances/{balance.Id}/cash", auth);
            using var cashResponse = await client.SendAsync(cashRequest);
            Assert.Equal(HttpStatusCode.OK, cashResponse.StatusCode);
            using var cash = await JsonDocument.ParseAsync(await cashResponse.Content.ReadAsStreamAsync());
            Assert.Equal("12.34", cash.RootElement.GetProperty("amount").GetString());
        }
        else
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, depositResponse.StatusCode);
        }
    }

    private static HttpClient CreateLocalClient()
    {
        var value = Environment.GetEnvironmentVariable("KHATA_API_BASE_URL")
            ?? throw new InvalidOperationException("Set KHATA_API_BASE_URL to the local Functions host URL.");
        var baseAddress = new Uri(value);
        if (!baseAddress.IsLoopback || baseAddress.Scheme != Uri.UriSchemeHttp)
            throw new InvalidOperationException("Local development tests can only run against an HTTP loopback host.");
        return new HttpClient { BaseAddress = new Uri(baseAddress.ToString().TrimEnd('/') + "/") };
    }

    private static async Task<AuthenticatedSession> SignInAsync(HttpClient client)
    {
        using var start = new HttpRequestMessage(HttpMethod.Post, "api/auth/google/start");
        start.Headers.Add("Origin", Origin);
        using var startResponse = await client.SendAsync(start);
        Assert.Equal(HttpStatusCode.OK, startResponse.StatusCode);
        var payload = await startResponse.Content.ReadFromJsonAsync<LoginStartResponse>();
        Assert.NotNull(payload);
        Assert.True(payload.LocalLoginEnabled);

        using var complete = new HttpRequestMessage(HttpMethod.Post, "api/auth/google/complete");
        complete.Headers.Add("Origin", Origin);
        complete.Headers.Add("Cookie", $"{FlowCookieName}={CookieValue(startResponse, FlowCookieName)}");
        complete.Content = JsonContent.Create(new
        {
            state = payload.State,
            credential = $"local-development:{payload.Nonce}"
        });
        using var completeResponse = await client.SendAsync(complete);
        Assert.Equal(HttpStatusCode.NoContent, completeResponse.StatusCode);
        var sessionCookie = CookieValue(completeResponse, SessionCookieName);

        using var sessionRequest = AuthenticatedRequest(HttpMethod.Get, "api/auth/session", sessionCookie);
        using var sessionResponse = await client.SendAsync(sessionRequest);
        Assert.Equal(HttpStatusCode.OK, sessionResponse.StatusCode);
        var session = await sessionResponse.Content.ReadFromJsonAsync<SessionResponse>();
        Assert.NotNull(session);
        return new AuthenticatedSession(sessionCookie, session.CsrfToken);
    }

    private static async Task<HttpResponseMessage> CreateProfileAsync(
        HttpClient client, AuthenticatedSession auth, string displayName)
    {
        var request = AuthenticatedRequest(HttpMethod.Post, "api/managed-profiles", auth);
        request.Headers.Add("Origin", Origin);
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("D"));
        request.Content = JsonContent.Create(new { displayName, dateOfBirth = (string?)null });
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return response;
    }

    private static HttpRequestMessage AuthenticatedRequest(
        HttpMethod method, string uri, AuthenticatedSession auth)
    {
        var request = AuthenticatedRequest(method, uri, auth.SessionCookie);
        request.Headers.Add("X-CSRF-Token", auth.CsrfToken);
        return request;
    }

    private static HttpRequestMessage AuthenticatedRequest(HttpMethod method, string uri, string sessionCookie)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Add("Cookie", $"{SessionCookieName}={sessionCookie}");
        return request;
    }

    private static string CookieValue(HttpResponseMessage response, string name)
    {
        var header = response.Headers.GetValues("Set-Cookie")
            .Single(value => value.StartsWith(name + "=", StringComparison.Ordinal));
        return header[(name.Length + 1)..].Split(';', 2)[0];
    }

    private const string FlowCookieName = "__Host-khata-flow";

    private sealed record AuthenticatedSession(string SessionCookie, string CsrfToken);
    private sealed record LoginStartResponse(string State, string Nonce, bool LocalLoginEnabled);
    private sealed record SessionResponse(string CsrfToken);
    private sealed record ProfileResponse(string Id, string Version);
    private sealed record BalanceResponse(string Id, string Version);
}
