using System.Net;
using System.Globalization;
using System.Text.Json;
using Khata.Application;
using Khata.Investments;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Configuration;

namespace Khata.Api;

public sealed class BalanceFunctions(AuthenticationService authentication, IBalanceStore balances, AuthSettings settings, IConfiguration configuration,
    InvestmentTypeRegistry? registry = null, TimeProvider? clock = null)
{
    private readonly InvestmentTypeRegistry investmentTypes = registry ?? InvestmentTypeRegistry.Default;
    private readonly TimeProvider timeProvider = clock ?? TimeProvider.System;

    [Function("GetProfileBalance")]
    public async Task<HttpResponseData> GetProfileBalance(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "managed-profiles/{profileId}/balance")] HttpRequestData request,
        string profileId, CancellationToken cancellationToken)
    {
        var session = await Session(request, cancellationToken);
        if (session is null) return Response(request, HttpStatusCode.Unauthorized);
        if (!IsId(profileId)) return Response(request, HttpStatusCode.NotFound);
        var balance = await balances.GetForProfileAsync(session.UserId, profileId, cancellationToken);
        return balance is null ? Response(request, HttpStatusCode.NotFound)
            : await BalanceResponse(request, session.UserId, balance, cancellationToken);
    }

    [Function("GetBalance")]
    public async Task<HttpResponseData> GetBalance(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "balances/{balanceId}")] HttpRequestData request,
        string balanceId, CancellationToken cancellationToken)
    {
        var session = await Session(request, cancellationToken);
        if (session is null) return Response(request, HttpStatusCode.Unauthorized);
        if (!IsId(balanceId)) return Response(request, HttpStatusCode.NotFound);
        var balance = await balances.GetAsync(session.UserId, balanceId, cancellationToken);
        return balance is null ? Response(request, HttpStatusCode.NotFound)
            : await BalanceResponse(request, session.UserId, balance, cancellationToken);
    }

    [Function("GetBalanceCash")]
    public async Task<HttpResponseData> GetCash(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "balances/{balanceId}/cash")] HttpRequestData request,
        string balanceId, CancellationToken cancellationToken)
    {
        var session = await Session(request, cancellationToken);
        if (session is null) return Response(request, HttpStatusCode.Unauthorized);
        if (!IsId(balanceId)) return Response(request, HttpStatusCode.NotFound);
        var balance = await balances.GetAsync(session.UserId, balanceId, cancellationToken);
        return balance is null ? Response(request, HttpStatusCode.NotFound)
            : await JsonResponse(request, HttpStatusCode.OK,
                new { balanceId = balance.Id, currency = balance.Currency, amount = Amount(balance.Cash), version = balance.Version }, cancellationToken);
    }

    [Function("SetBalanceCurrency")]
    public async Task<HttpResponseData> SetCurrency(
        [HttpTrigger(AuthorizationLevel.Anonymous, "put", Route = "balances/{balanceId}")] HttpRequestData request,
        string balanceId, CancellationToken cancellationToken)
    {
        var session = await Session(request, cancellationToken);
        if (session is null) return Response(request, HttpStatusCode.Unauthorized);
        if (!AuthorizedWrite(request)) return Response(request, HttpStatusCode.Forbidden);
        if (!FinancialWritesEnabled())
            return await JsonResponse(request, HttpStatusCode.ServiceUnavailable,
                new { error = "Financial actions are not enabled." }, cancellationToken);
        if (!IsId(balanceId)) return Response(request, HttpStatusCode.NotFound);
        var version = Version(request);
        if (version is null) return Response(request, HttpStatusCode.BadRequest);

        try
        {
            using var reader = new StreamReader(request.Body, leaveOpen: true);
            var buffer = new char[1025];
            var count = await reader.ReadBlockAsync(buffer.AsMemory(), cancellationToken);
            if (count == buffer.Length) return Response(request, HttpStatusCode.BadRequest);
            using var json = JsonDocument.Parse(buffer.AsMemory(0, count));
            if (json.RootElement.ValueKind != JsonValueKind.Object)
                return Response(request, HttpStatusCode.BadRequest);
            var properties = json.RootElement.EnumerateObject().ToArray();
            if (properties.Length != 1 || !properties[0].NameEquals("currency") ||
                properties[0].Value.ValueKind != JsonValueKind.String || properties[0].Value.GetString() != "USD")
                return await JsonResponse(request, HttpStatusCode.BadRequest,
                    new { errors = new { currency = "Only USD is supported." } }, cancellationToken);
        }
        catch (JsonException)
        {
            return Response(request, HttpStatusCode.BadRequest);
        }

        var result = await balances.SetCurrencyAsync(session.UserId, balanceId, "USD", version, cancellationToken);
        return result.Status switch
        {
            BalanceUpdateStatus.Updated when result.Balance is not null =>
                await JsonResponse(request, HttpStatusCode.OK, Format(result.Balance), cancellationToken),
            BalanceUpdateStatus.Missing => Response(request, HttpStatusCode.NotFound),
            BalanceUpdateStatus.Conflict => Response(request, HttpStatusCode.Conflict),
            _ => throw new InvalidOperationException("The balance update result is invalid.")
        };
    }

    [Function("ListBalanceLedger")]
    public async Task<HttpResponseData> ListLedger(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "balances/{balanceId}/ledger")] HttpRequestData request,
        string balanceId, CancellationToken cancellationToken)
    {
        var session = await Session(request, cancellationToken);
        if (session is null) return Response(request, HttpStatusCode.Unauthorized);
        if (!IsId(balanceId)) return Response(request, HttpStatusCode.NotFound);
        var values = request.Query.GetValues("continuationToken");
        if (values is { Length: > 1 } || values?.FirstOrDefault() is { Length: > 8192 })
            return Response(request, HttpStatusCode.BadRequest);
        try
        {
            var page = await balances.ListLedgerAsync(session.UserId, balanceId, values?.FirstOrDefault(), cancellationToken);
            return page is null ? Response(request, HttpStatusCode.NotFound)
                : await JsonResponse(request, HttpStatusCode.OK, new
                {
                    items = page.Items.Select(FormatHistoryEntry).ToArray(),
                    continuationToken = page.ContinuationToken
                }, cancellationToken);
        }
        catch (InvalidBalanceContinuationException)
        {
            return Response(request, HttpStatusCode.BadRequest);
        }
        catch (CashHistoryChangedException)
        {
            return await JsonResponse(request, HttpStatusCode.Conflict,
                new { code = "history-changed", error = "Cash history changed. Reload activity from the beginning." }, cancellationToken);
        }
        catch (InvalidCashHistoryException)
        {
            return await JsonResponse(request, HttpStatusCode.Conflict,
                new { code = "history-invalid", error = "Cash history cannot be reconstructed." }, cancellationToken);
        }
    }

    [Function("GetBalanceLedgerEntry")]
    public async Task<HttpResponseData> GetLedgerEntry(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "balances/{balanceId}/ledger/{entryId}")] HttpRequestData request,
        string balanceId, string entryId, CancellationToken cancellationToken)
    {
        var session = await Session(request, cancellationToken);
        if (session is null) return Response(request, HttpStatusCode.Unauthorized);
        if (!IsId(balanceId) || !IsId(entryId)) return Response(request, HttpStatusCode.NotFound);
        try
        {
            var entry = await balances.GetLedgerEntryAsync(session.UserId, balanceId, entryId, cancellationToken);
            return entry is null ? Response(request, HttpStatusCode.NotFound)
                : await JsonResponse(request, HttpStatusCode.OK, FormatHistoryEntry(entry), cancellationToken);
        }
        catch (CashHistoryChangedException)
        {
            return await JsonResponse(request, HttpStatusCode.Conflict,
                new { code = "history-changed", error = "Cash history changed. Reload activity from the beginning." }, cancellationToken);
        }
        catch (InvalidCashHistoryException)
        {
            return await JsonResponse(request, HttpStatusCode.Conflict,
                new { code = "history-invalid", error = "Cash history cannot be reconstructed." }, cancellationToken);
        }
    }

    [Function("AdjustBalanceCash")]
    public async Task<HttpResponseData> AdjustCash(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "balances/{balanceId}/ledger")] HttpRequestData request,
        string balanceId, CancellationToken cancellationToken)
    {
        var session = await Session(request, cancellationToken);
        if (session is null) return Response(request, HttpStatusCode.Unauthorized);
        if (!AuthorizedWrite(request)) return Response(request, HttpStatusCode.Forbidden);
        if (!FinancialWritesEnabled())
            return await JsonResponse(request, HttpStatusCode.ServiceUnavailable,
                new { error = "Financial actions are not enabled." }, cancellationToken);
        if (!IsId(balanceId)) return Response(request, HttpStatusCode.NotFound);
        var version = Version(request);
        if (version is null || !Guid.TryParseExact(AuthenticationFunctions.Header(request, "Idempotency-Key"), "D", out var requestId))
            return Response(request, HttpStatusCode.BadRequest);
        string? operation;
        decimal amount;
        try
        {
            using var reader = new StreamReader(request.Body, leaveOpen: true);
            var buffer = new char[1025];
            var count = await reader.ReadBlockAsync(buffer.AsMemory(), cancellationToken);
            if (count == buffer.Length) return Response(request, HttpStatusCode.BadRequest);
            using var json = JsonDocument.Parse(buffer.AsMemory(0, count));
            if (json.RootElement.ValueKind != JsonValueKind.Object)
                return Response(request, HttpStatusCode.BadRequest);
            var properties = json.RootElement.EnumerateObject().ToArray();
            if (properties.Length != 2 || properties.Count(p => p.NameEquals("operation")) != 1 ||
                properties.Count(p => p.NameEquals("amount")) != 1)
                return Response(request, HttpStatusCode.BadRequest);
            var operationValue = json.RootElement.GetProperty("operation");
            var amountValue = json.RootElement.GetProperty("amount");
            operation = operationValue.ValueKind == JsonValueKind.String ? operationValue.GetString() : null;
            amount = 0;
            var validAmount = amountValue.ValueKind switch
            {
                JsonValueKind.String => decimal.TryParse(amountValue.GetString(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out amount),
                JsonValueKind.Number => amountValue.TryGetDecimal(out amount),
                _ => false
            };
            if (operation is not ("deposit" or "withdrawal") || !validAmount || !FinancialAmounts.TryCents(amount, out _))
                return Response(request, HttpStatusCode.BadRequest);
        }
        catch (JsonException)
        {
            return Response(request, HttpStatusCode.BadRequest);
        }
        var result = await balances.AdjustCashAsync(session.UserId, balanceId, requestId, operation, amount, version, cancellationToken);
        if (result.Status is LedgerWriteStatus.Created or LedgerWriteStatus.Replayed && result.Entry is not null)
        {
            var response = await JsonResponse(request, result.Status == LedgerWriteStatus.Created ? HttpStatusCode.Created : HttpStatusCode.OK,
                FormatEntry(result.Entry), cancellationToken);
            response.Headers.Add("Location", $"/api/balances/{balanceId}/ledger/{result.Entry.Id}");
            return response;
        }
        return result.Status switch
        {
            LedgerWriteStatus.Missing => Response(request, HttpStatusCode.NotFound),
            LedgerWriteStatus.Conflict => Response(request, HttpStatusCode.Conflict),
            LedgerWriteStatus.InsufficientFunds => await JsonResponse(request, HttpStatusCode.Conflict, new { error = "Insufficient available cash." }, cancellationToken),
            LedgerWriteStatus.ReceiptLimitReached => await JsonResponse(request, HttpStatusCode.Conflict, new { error = "The profile has reached its financial receipt limit." }, cancellationToken),
            LedgerWriteStatus.LimitExceeded => await JsonResponse(request, HttpStatusCode.BadRequest, new { error = "The resulting balance exceeds the supported limit." }, cancellationToken),
            _ => throw new InvalidOperationException("The ledger adjustment result is invalid.")
        };
    }

    [Function("ListBalanceInvestments")]
    public async Task<HttpResponseData> ListInvestments(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "balances/{balanceId}/investments")] HttpRequestData request,
        string balanceId, CancellationToken cancellationToken)
    {
        var session = await Session(request, cancellationToken);
        if (session is null) return Response(request, HttpStatusCode.Unauthorized);
        if (!IsId(balanceId)) return Response(request, HttpStatusCode.NotFound);
        var page = await balances.ListInvestmentsAsync(session.UserId, balanceId,
            request.Query.GetValues("continuationToken")?.FirstOrDefault(), cancellationToken);
        var asOf = DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);
        return page is null ? Response(request, HttpStatusCode.NotFound)
            : await JsonResponse(request, HttpStatusCode.OK,
                new { items = page.Items.Select(item => FormatInvestment(item, asOf)).ToArray(), continuationToken = page.ContinuationToken }, cancellationToken);
    }

    [Function("GetBalanceInvestment")]
    public async Task<HttpResponseData> GetInvestment(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "balances/{balanceId}/investments/{investmentId}")] HttpRequestData request,
        string balanceId, string investmentId, CancellationToken cancellationToken)
    {
        var session = await Session(request, cancellationToken);
        if (session is null) return Response(request, HttpStatusCode.Unauthorized);
        var investment = await balances.GetInvestmentAsync(session.UserId, balanceId, investmentId, cancellationToken);
        return investment is null ? Response(request, HttpStatusCode.NotFound)
            : await JsonResponse(request, HttpStatusCode.OK, FormatInvestment(investment), cancellationToken);
    }

    [Function("CreateBalanceInvestment")]
    public async Task<HttpResponseData> CreateInvestment(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "balances/{balanceId}/investments")] HttpRequestData request,
        string balanceId, CancellationToken cancellationToken)
    {
        var session = await Session(request, cancellationToken);
        if (session is null) return Response(request, HttpStatusCode.Unauthorized);
        if (!AuthorizedWrite(request) || !FinancialWritesEnabled()) return Response(request, HttpStatusCode.Forbidden);
        var version = Version(request);
        if (version is null || !Guid.TryParseExact(AuthenticationFunctions.Header(request, "Idempotency-Key"), "D", out var requestId))
            return Response(request, HttpStatusCode.BadRequest);
        try
        {
            using var json = JsonDocument.Parse(await ReadJson(request, cancellationToken));
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Response(request, HttpStatusCode.BadRequest);
            var kindText = root.TryGetProperty("kind", out var kindElement) && kindElement.ValueKind == JsonValueKind.String
                ? kindElement.GetString() : null;
            var investmentType = investmentTypes.Find(kindText);
            var terms = investmentType?.NormalizeRequest(root);
            if (investmentType is null || terms is null)
                return await JsonResponse(request, HttpStatusCode.BadRequest,
                    new { error = "Investment details are invalid or unavailable." }, cancellationToken);
            var result = await balances.CreateInvestmentAsync(session.UserId, balanceId, requestId,
                investmentType.Id, terms, version, cancellationToken);
            return await InvestmentResponse(request, balanceId, result, cancellationToken);
        }
        catch (JsonException)
        {
            return Response(request, HttpStatusCode.BadRequest);
        }
    }

    [Function("RecordHistoricalJourney")]
    public async Task<HttpResponseData> RecordHistoricalJourney(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "balances/{balanceId}/historical-journeys")] HttpRequestData request,
        string balanceId, CancellationToken cancellationToken)
    {
        var session = await Session(request, cancellationToken);
        if (session is null) return Response(request, HttpStatusCode.Unauthorized);
        if (!AuthorizedWrite(request)) return Response(request, HttpStatusCode.Forbidden);
        if (!FinancialWritesEnabled() || !HistoricalJourneyEnabled())
            return await JsonResponse(request, HttpStatusCode.ServiceUnavailable,
                new { error = "Historical journey recording is not enabled." }, cancellationToken);
        if (!IsId(balanceId)) return Response(request, HttpStatusCode.NotFound);
        var version = Version(request);
        if (version is null || !Guid.TryParseExact(AuthenticationFunctions.Header(request, "Idempotency-Key"), "D", out var requestId))
            return Response(request, HttpStatusCode.BadRequest);

        try
        {
            using var json = JsonDocument.Parse(await ReadJson(request, cancellationToken));
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Response(request, HttpStatusCode.BadRequest);
            var properties = root.EnumerateObject().ToArray();
            string[] allowed = ["name", "description", "gigStartDate", "effectiveDate", "payout", "annualRatePercent", "compounding"];
            if (properties.Length is < 6 or > 7 || properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != properties.Length ||
                properties.Any(p => !allowed.Contains(p.Name, StringComparer.Ordinal)) ||
                !root.TryGetProperty("name", out var nameElement) || nameElement.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("gigStartDate", out var startElement) || startElement.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("effectiveDate", out var effectiveElement) || effectiveElement.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("payout", out var payoutElement) ||
                !root.TryGetProperty("annualRatePercent", out _) || !root.TryGetProperty("compounding", out _))
                return Response(request, HttpStatusCode.BadRequest);
            var name = nameElement.GetString()!;
            string? description = null;
            if (root.TryGetProperty("description", out var descriptionElement))
            {
                if (descriptionElement.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                    return Response(request, HttpStatusCode.BadRequest);
                description = descriptionElement.GetString();
            }
            if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 100 || name.Any(char.IsControl) ||
                description?.Length > 1000 || description?.Any(char.IsControl) == true ||
                !DateOnly.TryParseExact(startElement.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var startDate) ||
                !DateOnly.TryParseExact(effectiveElement.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var effectiveDate) ||
                startDate > effectiveDate || effectiveDate > DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime) ||
                !TryAmount(payoutElement, out var payout) || !FinancialAmounts.TryCents(payout, out _))
                return await JsonResponse(request, HttpStatusCode.BadRequest,
                    new { error = "Enter a valid gig, payout and historical dates." }, cancellationToken);
            var terms = investmentTypes.Find("fixed-rate")?.NormalizeRequest(root);
            if (terms is null)
                return await JsonResponse(request, HttpStatusCode.BadRequest,
                    new { error = "Investment terms are invalid." }, cancellationToken);
            var recoveryBody = JsonSerializer.Serialize(new
            {
                Name = name,
                Description = description,
                GigStartDate = startDate,
                EffectiveDate = effectiveDate,
                Payout = payout,
                Terms = terms
            });
            var prepared = await balances.PrepareJourneyRecoveryAsync(session.UserId, balanceId,
                new JourneyRecoveryRequest(requestId, "create", version, recoveryBody, null), cancellationToken);
            if (prepared.Status is not (JourneyRecoveryStatus.Prepared or JourneyRecoveryStatus.Completed))
                return await JsonResponse(request, prepared.Status == JourneyRecoveryStatus.Missing
                    ? HttpStatusCode.NotFound : HttpStatusCode.Conflict,
                    new { error = prepared.Status == JourneyRecoveryStatus.Discarded
                        ? "The recovery request was discarded."
                        : "Another journey request is unresolved for this balance." }, cancellationToken);
            var result = await balances.ExecutePreparedJourneyCreationAsync(session.UserId, balanceId, requestId, cancellationToken);
            if (result.Status is HistoricalJourneyWriteStatus.Created or HistoricalJourneyWriteStatus.Replayed && result.Journey is not null)
                return await JsonResponse(request, result.Status == HistoricalJourneyWriteStatus.Created ? HttpStatusCode.Created : HttpStatusCode.OK,
                    new { id = result.Journey.Id, effectiveDate = result.Journey.EffectiveDate.ToString("yyyy-MM-dd"),
                        replayed = result.Status == HistoricalJourneyWriteStatus.Replayed, gig = FormatGig(result.Journey.Gig),
                        investment = FormatInvestment(result.Journey.Investment) }, cancellationToken);
            return result.Status switch
            {
                HistoricalJourneyWriteStatus.Missing => Response(request, HttpStatusCode.NotFound),
                HistoricalJourneyWriteStatus.Conflict => await JsonResponse(request, HttpStatusCode.Conflict,
                    new { error = "The balance changed or this request conflicts with an earlier request." }, cancellationToken),
                HistoricalJourneyWriteStatus.InvalidHistory => await JsonResponse(request, HttpStatusCode.Conflict,
                    new { error = "Cash history is inconsistent or would become negative." }, cancellationToken),
                HistoricalJourneyWriteStatus.ReceiptLimitReached => await JsonResponse(request, HttpStatusCode.Conflict,
                    new { error = "The profile has reached its financial receipt limit." }, cancellationToken),
                HistoricalJourneyWriteStatus.ValidationFailed or HistoricalJourneyWriteStatus.LimitExceeded =>
                    await JsonResponse(request, HttpStatusCode.BadRequest,
                        new { error = "The journey details or resulting cash history are invalid." }, cancellationToken),
                _ => throw new InvalidOperationException("The historical journey result is invalid.")
            };
        }
        catch (JsonException)
        {
            return Response(request, HttpStatusCode.BadRequest);
        }
    }

    [Function("UndoHistoricalJourney")]
    public async Task<HttpResponseData> UndoHistoricalJourney(
        [HttpTrigger(AuthorizationLevel.Anonymous, "delete", Route = "balances/{balanceId}/historical-journeys/{journeyId}")] HttpRequestData request,
        string balanceId, string journeyId, CancellationToken cancellationToken)
    {
        var session = await Session(request, cancellationToken);
        if (session is null) return Response(request, HttpStatusCode.Unauthorized);
        if (!AuthorizedWrite(request)) return Response(request, HttpStatusCode.Forbidden);
        if (!FinancialWritesEnabled() || !HistoricalJourneyEnabled())
            return await JsonResponse(request, HttpStatusCode.ServiceUnavailable,
                new { error = "Historical journey removal is not enabled." }, cancellationToken);
        if (!IsId(balanceId) || !IsId(journeyId)) return Response(request, HttpStatusCode.NotFound);
        var version = Version(request);
        if (version is null || !Guid.TryParseExact(AuthenticationFunctions.Header(request, "Idempotency-Key"), "D", out var requestId))
            return Response(request, HttpStatusCode.BadRequest);
        var prepared = await balances.PrepareJourneyRecoveryAsync(session.UserId, balanceId,
            new JourneyRecoveryRequest(requestId, "undo", version, null, journeyId), cancellationToken);
        if (prepared.Status is not (JourneyRecoveryStatus.Prepared or JourneyRecoveryStatus.Completed))
            return await JsonResponse(request, prepared.Status == JourneyRecoveryStatus.Missing
                ? HttpStatusCode.NotFound : HttpStatusCode.Conflict,
                new { error = prepared.Status == JourneyRecoveryStatus.Discarded
                    ? "The recovery request was discarded."
                    : "Another journey request is unresolved for this balance." }, cancellationToken);
        var result = await balances.ExecutePreparedJourneyUndoAsync(session.UserId, balanceId, requestId, cancellationToken);
        if (result.Status is HistoricalJourneyUndoStatus.Undone or HistoricalJourneyUndoStatus.Replayed && result.Undo is not null)
            return await JsonResponse(request, HttpStatusCode.OK,
                new { journeyId = result.Undo.JourneyId, undoneAt = result.Undo.UndoneAt,
                    replayed = result.Status == HistoricalJourneyUndoStatus.Replayed }, cancellationToken);
        return result.Status switch
        {
            HistoricalJourneyUndoStatus.Missing => Response(request, HttpStatusCode.NotFound),
            HistoricalJourneyUndoStatus.Conflict => await JsonResponse(request, HttpStatusCode.Conflict,
                new { error = "The journey or balance changed, or this request conflicts with an earlier request." }, cancellationToken),
            HistoricalJourneyUndoStatus.InvalidHistory => await JsonResponse(request, HttpStatusCode.Conflict,
                new { error = "Cash history is inconsistent or would become negative." }, cancellationToken),
            HistoricalJourneyUndoStatus.ReceiptLimitReached => await JsonResponse(request, HttpStatusCode.Conflict,
                new { error = "The profile has reached its financial receipt limit." }, cancellationToken),
            _ => throw new InvalidOperationException("The historical journey undo result is invalid.")
        };
    }

    [Function("GetHistoricalJourneyRecovery")]
    public async Task<HttpResponseData> GetHistoricalJourneyRecovery(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "balances/{balanceId}/historical-journeys/recovery")] HttpRequestData request,
        string balanceId, CancellationToken cancellationToken)
    {
        var session = await Session(request, cancellationToken);
        if (session is null) return Response(request, HttpStatusCode.Unauthorized);
        if (!IsId(balanceId)) return Response(request, HttpStatusCode.NotFound);
        var result = await balances.GetJourneyRecoveryAsync(session.UserId, balanceId, cancellationToken);
        return result.Status switch
        {
            JourneyRecoveryStatus.Missing => Response(request, HttpStatusCode.NotFound),
            JourneyRecoveryStatus.Prepared or JourneyRecoveryStatus.Completed when result.Request is not null =>
                await JsonResponse(request, HttpStatusCode.OK, new
                {
                    requestId = result.Request.RequestId,
                    operation = result.Request.Operation,
                    version = result.Request.Version,
                    body = result.Request.Body,
                    journeyId = result.Request.JourneyId,
                    completed = result.Status == JourneyRecoveryStatus.Completed
                }, cancellationToken),
            JourneyRecoveryStatus.Conflict => await JsonResponse(request, HttpStatusCode.Conflict,
                new { error = "The recovery record is inconsistent." }, cancellationToken),
            _ => throw new InvalidOperationException("The journey recovery result is invalid.")
        };
    }

    [Function("PrepareHistoricalJourneyRecovery")]
    public async Task<HttpResponseData> PrepareHistoricalJourneyRecovery(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "balances/{balanceId}/historical-journeys/recovery")] HttpRequestData request,
        string balanceId, CancellationToken cancellationToken)
    {
        var session = await Session(request, cancellationToken);
        if (session is null) return Response(request, HttpStatusCode.Unauthorized);
        if (!AuthorizedWrite(request)) return Response(request, HttpStatusCode.Forbidden);
        if (!FinancialWritesEnabled() || !HistoricalJourneyEnabled())
            return await JsonResponse(request, HttpStatusCode.ServiceUnavailable,
                new { error = "Historical journey recovery is not enabled." }, cancellationToken);
        if (!IsId(balanceId)) return Response(request, HttpStatusCode.NotFound);
        try
        {
            using var json = JsonDocument.Parse(await ReadJson(request, cancellationToken));
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("requestId", out var requestIdElement) || requestIdElement.ValueKind != JsonValueKind.String ||
                !Guid.TryParseExact(requestIdElement.GetString(), "D", out var requestId) ||
                !root.TryGetProperty("operation", out var operationElement) || operationElement.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("version", out var versionElement) || versionElement.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(versionElement.GetString()))
                return Response(request, HttpStatusCode.BadRequest);
            var operation = operationElement.GetString();
            string? body = null;
            string? journeyId = null;
            if (operation == "create")
            {
                if (!root.TryGetProperty("body", out var bodyElement) || bodyElement.ValueKind != JsonValueKind.String)
                    return Response(request, HttpStatusCode.BadRequest);
                body = bodyElement.GetString();
            }
            else if (operation == "undo")
            {
                if (!root.TryGetProperty("journeyId", out var journeyElement) || journeyElement.ValueKind != JsonValueKind.String ||
                    string.IsNullOrEmpty(journeyElement.GetString()) || !IsId(journeyElement.GetString()!))
                    return Response(request, HttpStatusCode.BadRequest);
                journeyId = journeyElement.GetString();
            }
            else
                return Response(request, HttpStatusCode.BadRequest);
            var result = await balances.PrepareJourneyRecoveryAsync(session.UserId, balanceId,
                new JourneyRecoveryRequest(requestId, operation, versionElement.GetString()!, body, journeyId),
                cancellationToken);
            return result.Status switch
            {
                JourneyRecoveryStatus.Prepared or JourneyRecoveryStatus.Completed =>
                    await JsonResponse(request, HttpStatusCode.OK,
                        new { requestId, operation, completed = result.Status == JourneyRecoveryStatus.Completed }, cancellationToken),
                JourneyRecoveryStatus.Discarded => await JsonResponse(request, HttpStatusCode.Conflict,
                    new { error = "The recovery request was discarded." }, cancellationToken),
                JourneyRecoveryStatus.Missing => Response(request, HttpStatusCode.NotFound),
                _ => await JsonResponse(request, HttpStatusCode.Conflict,
                    new { error = "The balance already has a different unresolved recovery request." }, cancellationToken)
            };
        }
        catch (JsonException)
        {
            return Response(request, HttpStatusCode.BadRequest);
        }
    }

    [Function("DiscardHistoricalJourneyRecovery")]
    public async Task<HttpResponseData> DiscardHistoricalJourneyRecovery(
        [HttpTrigger(AuthorizationLevel.Anonymous, "delete", Route = "balances/{balanceId}/historical-journeys/recovery/{requestId}")] HttpRequestData request,
        string balanceId, string requestId, CancellationToken cancellationToken)
    {
        var session = await Session(request, cancellationToken);
        if (session is null) return Response(request, HttpStatusCode.Unauthorized);
        if (!AuthorizedWrite(request)) return Response(request, HttpStatusCode.Forbidden);
        if (!IsId(balanceId) || !Guid.TryParseExact(requestId, "D", out var id))
            return Response(request, HttpStatusCode.NotFound);
        var result = await balances.DiscardJourneyRecoveryAsync(session.UserId, balanceId, id, cancellationToken);
        return result.Status switch
        {
            JourneyRecoveryStatus.Discarded => await JsonResponse(request, HttpStatusCode.OK,
                new { requestId = id, discarded = true }, cancellationToken),
            JourneyRecoveryStatus.Completed => await JsonResponse(request, HttpStatusCode.Conflict,
                new { error = "The request already completed." }, cancellationToken),
            JourneyRecoveryStatus.Missing => Response(request, HttpStatusCode.NotFound),
            _ => await JsonResponse(request, HttpStatusCode.Conflict,
                new { error = "The recovery request changed." }, cancellationToken)
        };
    }

    [Function("AcknowledgeHistoricalJourneyRecovery")]
    public async Task<HttpResponseData> AcknowledgeHistoricalJourneyRecovery(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "balances/{balanceId}/historical-journeys/recovery/{requestId}/acknowledge")] HttpRequestData request,
        string balanceId, string requestId, CancellationToken cancellationToken)
    {
        var session = await Session(request, cancellationToken);
        if (session is null) return Response(request, HttpStatusCode.Unauthorized);
        if (!AuthorizedWrite(request)) return Response(request, HttpStatusCode.Forbidden);
        if (!IsId(balanceId) || !Guid.TryParseExact(requestId, "D", out var id))
            return Response(request, HttpStatusCode.NotFound);
        var result = await balances.AcknowledgeJourneyRecoveryAsync(session.UserId, balanceId, id, cancellationToken);
        return result.Status switch
        {
            JourneyRecoveryStatus.Completed => await JsonResponse(request, HttpStatusCode.OK,
                new { requestId = id, acknowledged = true }, cancellationToken),
            JourneyRecoveryStatus.Missing => Response(request, HttpStatusCode.NotFound),
            _ => await JsonResponse(request, HttpStatusCode.Conflict,
                new { error = "The recovery request is not completed or changed." }, cancellationToken)
        };
    }

    private async Task<HttpResponseData> InvestmentResponse(HttpRequestData request, string balanceId,
        InvestmentWriteResult result, CancellationToken cancellationToken)
    {
        if (result.Investment is not null)
        {
            var status = result.Status == InvestmentWriteStatus.Created ? HttpStatusCode.Created : HttpStatusCode.OK;
            var response = await JsonResponse(request, status, FormatInvestment(result.Investment), cancellationToken);
            response.Headers.Add("Location", $"/api/balances/{balanceId}/investments/{result.Investment.Id}");
            return response;
        }
        return result.Status switch
        {
            InvestmentWriteStatus.Missing => Response(request, HttpStatusCode.NotFound),
            InvestmentWriteStatus.Conflict => Response(request, HttpStatusCode.Conflict),
            InvestmentWriteStatus.ReceiptLimitReached => await JsonResponse(request, HttpStatusCode.Conflict, new { error = "The profile has reached its financial receipt limit." }, cancellationToken),
            InvestmentWriteStatus.ValidationFailed or InvestmentWriteStatus.MarketLinkedUnavailable =>
                await JsonResponse(request, HttpStatusCode.BadRequest,
                    new { error = "Investment details are invalid or unavailable." }, cancellationToken),
            _ => throw new InvalidOperationException("The investment write result is invalid.")
        };
    }

    [Function("ListBalanceGigs")]
    public async Task<HttpResponseData> ListGigs(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "balances/{balanceId}/gigs")] HttpRequestData request,
        string balanceId, CancellationToken cancellationToken)
    {
        var session = await Session(request, cancellationToken);
        if (session is null) return Response(request, HttpStatusCode.Unauthorized);
        var page = await balances.ListGigsAsync(session.UserId, balanceId,
            request.Query.GetValues("continuationToken")?.FirstOrDefault(), cancellationToken);
        return page is null ? Response(request, HttpStatusCode.NotFound)
            : await JsonResponse(request, HttpStatusCode.OK,
                new { items = page.Items.Select(FormatGig).ToArray(), continuationToken = page.ContinuationToken }, cancellationToken);
    }

    [Function("GetBalanceGig")]
    public async Task<HttpResponseData> GetGig(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "balances/{balanceId}/gigs/{gigId}")] HttpRequestData request,
        string balanceId, string gigId, CancellationToken cancellationToken)
    {
        var session = await Session(request, cancellationToken);
        if (session is null) return Response(request, HttpStatusCode.Unauthorized);
        var gig = await balances.GetGigAsync(session.UserId, balanceId, gigId, cancellationToken);
        return gig is null ? Response(request, HttpStatusCode.NotFound)
            : await JsonResponse(request, HttpStatusCode.OK, FormatGig(gig), cancellationToken);
    }

    [Function("CreateBalanceGig")]
    public async Task<HttpResponseData> CreateGig(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "balances/{balanceId}/gigs")] HttpRequestData request,
        string balanceId, CancellationToken cancellationToken)
    {
        var session = await Session(request, cancellationToken);
        if (session is null) return Response(request, HttpStatusCode.Unauthorized);
        if (!AuthorizedWrite(request) || !FinancialWritesEnabled()) return Response(request, HttpStatusCode.Forbidden);
        var version = Version(request);
        if (version is null || !Guid.TryParseExact(AuthenticationFunctions.Header(request, "Idempotency-Key"), "D", out var requestId))
            return Response(request, HttpStatusCode.BadRequest);
        var parsed = await ParseGig(request, cancellationToken);
        if (parsed.Error is not null) return parsed.Error;
        var (name, description, startDate, payout, state) = parsed.Value!.Value;
        var result = await balances.CreateGigAsync(session.UserId, balanceId, requestId, name, description,
            startDate, payout, state, version, cancellationToken);
        return await GigWriteResponse(request, balanceId, result, HttpStatusCode.Created, cancellationToken);
    }

    [Function("UpdateBalanceGig")]
    public async Task<HttpResponseData> UpdateGig(
        [HttpTrigger(AuthorizationLevel.Anonymous, "put", Route = "balances/{balanceId}/gigs/{gigId}")] HttpRequestData request,
        string balanceId, string gigId, CancellationToken cancellationToken)
    {
        var session = await Session(request, cancellationToken);
        if (session is null) return Response(request, HttpStatusCode.Unauthorized);
        if (!AuthorizedWrite(request) || !FinancialWritesEnabled()) return Response(request, HttpStatusCode.Forbidden);
        var version = Version(request);
        if (version is null || !Guid.TryParseExact(AuthenticationFunctions.Header(request, "Idempotency-Key"), "D", out var requestId))
            return Response(request, HttpStatusCode.BadRequest);
        var parsed = await ParseGig(request, cancellationToken);
        if (parsed.Error is not null) return parsed.Error;
        var (name, description, startDate, payout, state) = parsed.Value!.Value;
        var result = await balances.UpdateGigAsync(session.UserId, balanceId, gigId, requestId, name, description,
            startDate, payout, state, version, cancellationToken);
        return await GigWriteResponse(request, balanceId, result, HttpStatusCode.OK, cancellationToken);
    }

    [Function("BalanceTransition")]
    public async Task<HttpResponseData> Transition(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "balances/{balanceId}/transition")] HttpRequestData request,
        string balanceId, CancellationToken cancellationToken)
    {
        var session = await Session(request, cancellationToken);
        if (session is null) return Response(request, HttpStatusCode.Unauthorized);
        if (!AuthorizedWrite(request) || !FinancialWritesEnabled()) return Response(request, HttpStatusCode.Forbidden);
        var balanceVersion = Version(request);
        if (balanceVersion is null || !Guid.TryParseExact(AuthenticationFunctions.Header(request, "Idempotency-Key"), "D", out var requestId))
            return Response(request, HttpStatusCode.BadRequest);
        try
        {
            using var json = JsonDocument.Parse(await ReadJson(request, cancellationToken));
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 5)
                return Response(request, HttpStatusCode.BadRequest);
            if (!root.TryGetProperty("source", out var sourceElement) || sourceElement.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("destination", out var destinationElement) || destinationElement.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("amount", out var amountElement) ||
                !root.TryGetProperty("sourceVersion", out var sourceVersionElement) || sourceVersionElement.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("destinationVersion", out var destinationVersionElement) || destinationVersionElement.ValueKind != JsonValueKind.String)
                return Response(request, HttpStatusCode.BadRequest);
            decimal amount;
            if (!TryAmount(amountElement, out amount) || !FinancialAmounts.TryCents(amount, out _))
                return Response(request, HttpStatusCode.BadRequest);
            var result = await balances.TransitionAsync(session.UserId, balanceId, requestId,
                sourceElement.GetString()!, destinationElement.GetString()!, amount,
                sourceVersionElement.GetString()!, destinationVersionElement.GetString()!,
                balanceVersion, cancellationToken);
            if (result.Status is TransitionStatus.Updated or TransitionStatus.Replayed)
                return await JsonResponse(request, HttpStatusCode.OK,
                    new { balanceId, replayed = result.Status == TransitionStatus.Replayed, cash = Amount(result.Cash), balanceVersion = result.BalanceVersion,
                        source = result.Source is null ? null : FormatInvestment(result.Source),
                        destination = result.Destination is null ? null : FormatInvestment(result.Destination),
                        ledgerEntry = result.Entry is null ? null : FormatEntry(result.Entry) }, cancellationToken);
            return result.Status switch
            {
                TransitionStatus.Missing => Response(request, HttpStatusCode.NotFound),
                TransitionStatus.Conflict => Response(request, HttpStatusCode.Conflict),
                TransitionStatus.ReceiptLimitReached => await JsonResponse(request, HttpStatusCode.Conflict, new { error = "The profile has reached its financial receipt limit." }, cancellationToken),
                TransitionStatus.InsufficientFunds => await JsonResponse(request, HttpStatusCode.Conflict,
                    new { error = "Insufficient available cash." }, cancellationToken),
                TransitionStatus.ValueUnavailable => await JsonResponse(request, HttpStatusCode.Conflict,
                    new { error = "Investment valuation is unavailable." }, cancellationToken),
                _ => await JsonResponse(request, HttpStatusCode.BadRequest,
                    new { error = "The transition is invalid." }, cancellationToken)
            };
        }
        catch (JsonException)
        {
            return Response(request, HttpStatusCode.BadRequest);
        }
    }

    private async Task<( (string Name, string? Description, DateOnly StartDate, decimal Payout, GigState State)? Value,
        HttpResponseData? Error)> ParseGig(HttpRequestData request, CancellationToken cancellationToken)
    {
        try
        {
            using var json = JsonDocument.Parse(await ReadJson(request, cancellationToken));
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                root.EnumerateObject().Count() is < 3 or > 5 ||
                !root.TryGetProperty("name", out var nameElement) || nameElement.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("startDate", out var dateElement) || dateElement.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("payout", out var payoutElement) ||
                !root.TryGetProperty("state", out var stateElement) || stateElement.ValueKind != JsonValueKind.String)
                return (null, Response(request, HttpStatusCode.BadRequest));
            var name = nameElement.GetString();
            var description = root.TryGetProperty("description", out var descriptionElement) &&
                descriptionElement.ValueKind != JsonValueKind.Null
                ? descriptionElement.GetString() : null;
            if (!DateOnly.TryParseExact(dateElement.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var startDate) ||
                !TryAmount(payoutElement, out var payout) ||
                !Enum.TryParse<GigState>(stateElement.GetString(), true, out var state))
                return (null, Response(request, HttpStatusCode.BadRequest));
            return ((name!, description, startDate, payout, state), null);
        }
        catch (JsonException)
        {
            return (null, Response(request, HttpStatusCode.BadRequest));
        }
    }

    private async Task<HttpResponseData> GigWriteResponse(HttpRequestData request, string balanceId,
        GigWriteResult result, HttpStatusCode createStatus, CancellationToken cancellationToken)
    {
        if (result.Gig is not null)
        {
            var status = result.Status is GigWriteStatus.Created ? createStatus : HttpStatusCode.OK;
            var response = await JsonResponse(request, status, FormatGig(result.Gig), cancellationToken);
            response.Headers.Add("Location", $"/api/balances/{balanceId}/gigs/{result.Gig.Id}");
            return response;
        }
        return result.Status switch
        {
            GigWriteStatus.Missing => Response(request, HttpStatusCode.NotFound),
            GigWriteStatus.Conflict => Response(request, HttpStatusCode.Conflict),
            GigWriteStatus.ReceiptLimitReached => await JsonResponse(request, HttpStatusCode.Conflict, new { error = "The profile has reached its financial receipt limit." }, cancellationToken),
            GigWriteStatus.ValidationFailed => await JsonResponse(request, HttpStatusCode.BadRequest,
                new { error = "Gig details are invalid." }, cancellationToken),
            _ => Response(request, HttpStatusCode.BadRequest)
        };
    }

    private static async Task<string> ReadJson(HttpRequestData request, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(request.Body, leaveOpen: true);
        var buffer = new char[4097];
        var count = await reader.ReadBlockAsync(buffer.AsMemory(), cancellationToken);
        if (count == buffer.Length)
            throw new JsonException("Request body is too large.");
        return new string(buffer, 0, count);
    }

    private static bool TryAmount(JsonElement value, out decimal amount)
    {
        amount = 0m;
        return value.ValueKind switch
        {
            JsonValueKind.String => decimal.TryParse(value.GetString(), NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out amount),
            JsonValueKind.Number => value.TryGetDecimal(out amount),
            _ => false
        };
    }

    private object FormatInvestment(Investment investment) =>
        FormatInvestment(investment, DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime));

    private object FormatInvestment(Investment investment, DateOnly asOf)
    {
        var body = new Dictionary<string, object?>
        {
            ["id"] = investment.Id, ["balanceId"] = investment.BalanceId, ["kind"] = investment.Type,
            ["state"] = investment.State.ToString().ToLowerInvariant(),
            ["principal"] = Amount(investment.Principal),
            ["fundedOn"] = investment.FundedOn?.ToString("yyyy-MM-dd"),
            ["origin"] = investment.Origin, ["recordedAt"] = investment.RecordedAt, ["journeyId"] = investment.JourneyId,
            ["closedOn"] = investment.ClosedOn?.ToString("yyyy-MM-dd"),
            ["closingValue"] = investment.ClosingValue.HasValue ? Amount(investment.ClosingValue.Value) : null,
            ["version"] = investment.Version
        };
        var type = investmentTypes.FindValid(investment.Type, investment.Terms)
            ?? throw new InvalidOperationException("The stored investment is invalid.");
        body["terms"] = type.Describe(investment.Terms);
        var (value, reason) = ValueInvestment(investment, type, asOf);
        var valuationDate = value.HasValue ? asOf : (DateOnly?)null;
        body["valuationAvailable"] = value.HasValue;
        body["currentValue"] = value.HasValue ? Amount(value.Value) : null;
        body["growth"] = value.HasValue ? Amount(value.Value - investment.Principal) : null;
        body["valuationAsOf"] = valuationDate?.ToString("yyyy-MM-dd");
        body["valuationUnavailableReason"] = reason;
        return body;
    }

    private static (decimal? Value, string? Reason) ValueInvestment(Investment investment, IInvestmentType type, DateOnly asOf)
    {
        string? reason = null;
        decimal? value = null;
        if (investment.State == InvestmentState.Unfunded)
            reason = "This investment is not funded.";
        else if (investment.FundedOn is null || investment.FundedOn > asOf ||
                 !BalanceRules.IsPositiveAmount(investment.Principal))
            reason = "The investment's funding details cannot be valued.";
        else if (investment.State == InvestmentState.Closed)
            reason = "This investment is closed; see its recorded closing value.";
        else if (investment.State == InvestmentState.Active && investment.ClosedOn is null && investment.ClosingValue is null)
        {
            try
            {
                value = type.Value(investment.Terms, investment.Principal, investment.FundedOn.Value, asOf).Amount;
                if (value is null)
                    reason = "Valuation is unavailable for this investment type.";
            }
            catch (OverflowException)
            {
                reason = "The calculated value exceeds the supported range.";
            }
        }
        else
            reason = "The investment state cannot be valued.";
        return (value, reason);
    }

    private static object FormatGig(Gig gig) => new
    {
        id = gig.Id, balanceId = gig.BalanceId, name = gig.Name, description = gig.Description,
        startDate = gig.StartDate.ToString("yyyy-MM-dd"), payout = Amount(gig.Payout),
        state = gig.State.ToString().ToLowerInvariant(),
        completionAmount = gig.CompletionAmount.HasValue ? Amount(gig.CompletionAmount.Value) : null,
        completedAt = gig.CompletedAt, completedOn = gig.CompletedOn?.ToString("yyyy-MM-dd"),
        journeyId = gig.JourneyId, version = gig.Version
    };

    private Task<UserSession?> Session(HttpRequestData request, CancellationToken cancellationToken) =>
        authentication.GetSessionAsync(AuthenticationFunctions.Cookie(request, AuthenticationFunctions.SessionCookie), cancellationToken);

    private bool FinancialWritesEnabled()
    {
        var value = configuration["FinancialFeatures:Enabled"];
        return value is null ? false : bool.TryParse(value, out var enabled)
            ? enabled : throw new InvalidOperationException("FinancialFeatures:Enabled must be true or false.");
    }

    private bool HistoricalJourneyEnabled()
    {
        var value = configuration["HistoricalJourney:Enabled"];
        return value is null ? false : bool.TryParse(value, out var enabled)
            ? enabled : throw new InvalidOperationException("HistoricalJourney:Enabled must be true or false.");
    }

    private bool AuthorizedWrite(HttpRequestData request)
    {
        var token = AuthenticationFunctions.Cookie(request, AuthenticationFunctions.SessionCookie);
        return token is not null && AuthenticationFunctions.Header(request, "Origin") == settings.Origin &&
            AuthenticationService.FixedEquals(AuthenticationService.CsrfToken(token), AuthenticationFunctions.Header(request, "X-CSRF-Token"));
    }

    private static bool IsId(string id) => Guid.TryParseExact(id, "N", out _);

    private static string? Version(HttpRequestData request)
    {
        var value = AuthenticationFunctions.Header(request, "If-Match");
        return string.IsNullOrWhiteSpace(value) || value.Length > 256 || value == "*" ||
            value.Contains(',') || value.Any(char.IsControl) ? null : value;
    }

    private static string Amount(decimal value) => value.ToString("0.00", CultureInfo.InvariantCulture);

    private async Task<HttpResponseData> BalanceResponse(HttpRequestData request, string ownerId, Balance balance,
        CancellationToken cancellationToken)
    {
        if (balance.Currency is null)
            return await JsonResponse(request, HttpStatusCode.OK, Format(balance), cancellationToken);

        var asOf = DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);
        var seenTokens = new HashSet<string>();
        string? token = null;
        decimal total = 0;
        string? reason = null;
        for (var pages = 0; ; pages++)
        {
            if (pages == 500 || (token is not null && !seenTokens.Add(token)))
            {
                reason = "The complete investment list could not be loaded.";
                break;
            }
            var page = await balances.ListInvestmentsAsync(ownerId, balance.Id, token, cancellationToken);
            if (page is null)
                return Response(request, HttpStatusCode.NotFound);
            foreach (var investment in page.Items)
            {
                if (investment.State is InvestmentState.Unfunded or InvestmentState.Closed)
                    continue;
                var type = investmentTypes.FindValid(investment.Type, investment.Terms);
                if (type is null)
                {
                    reason = "The investment's terms cannot be valued.";
                    break;
                }
                var (value, unavailable) = ValueInvestment(investment, type, asOf);
                if (!value.HasValue)
                {
                    reason = unavailable;
                    break;
                }
                try { total = checked(total + value.Value); }
                catch (OverflowException) { reason = "The calculated total exceeds the supported range."; break; }
            }
            if (reason is not null || page.ContinuationToken is null)
                break;
            token = page.ContinuationToken;
        }

        var latest = await balances.GetAsync(ownerId, balance.Id, cancellationToken);
        if (latest is null) return Response(request, HttpStatusCode.NotFound);
        if (latest.Version != balance.Version)
            reason = "The balance changed while calculating totals. Refresh to try again.";
        decimal? netWorth = null;
        if (reason is null)
        {
            try { netWorth = checked(latest.Cash + total); }
            catch (OverflowException) { reason = "The calculated total exceeds the supported range."; }
        }
        return await JsonResponse(request, HttpStatusCode.OK,
            Format(latest, reason is null ? total : null, netWorth, reason is null ? asOf : null, reason), cancellationToken);
    }

    private object Format(Balance balance, decimal? investmentTotal = null, decimal? netWorth = null,
        DateOnly? asOf = null, string? reason = null) => new
    {
        id = balance.Id, profileId = balance.ProfileId, currency = balance.Currency,
        cash = Amount(balance.Cash), netWorth = netWorth.HasValue ? Amount(netWorth.Value) : null,
        netWorthAvailable = netWorth.HasValue,
        investmentTotal = investmentTotal.HasValue ? Amount(investmentTotal.Value) : null,
        investmentTotalAvailable = investmentTotal.HasValue,
        valuationAsOf = asOf?.ToString("yyyy-MM-dd"),
        valuationUnavailableReason = reason ?? (netWorth.HasValue ? null : "Investment valuation is not available yet."),
        financialWritesEnabled = FinancialWritesEnabled(),
        historicalJourneyEnabled = FinancialWritesEnabled() && HistoricalJourneyEnabled(),
        version = balance.Version
    };

    private static object FormatEntry(LedgerEntry entry) => new
    {
        id = entry.Id, balanceId = entry.BalanceId, operation = entry.Kind,
        amount = Amount(entry.Amount), cashAfterAtRecording = Amount(entry.CashAfter), recordedAt = entry.CreatedAt
    };

    private static object FormatHistoryEntry(CashHistoryEntry entry) => new
    {
        id = entry.Id, balanceId = entry.BalanceId, operation = entry.Operation,
        amount = Amount(entry.Amount), cashAfter = Amount(entry.CashAfter),
        effectiveOn = entry.EffectiveOn.ToString("yyyy-MM-dd"), recordedAt = entry.RecordedAt,
        transactionId = entry.TransactionId, sequence = entry.Sequence, historical = entry.Historical
    };

    private static HttpResponseData Response(HttpRequestData request, HttpStatusCode status)
    {
        var response = request.CreateResponse(status);
        response.Headers.Add("Cache-Control", "no-store");
        return response;
    }

    private static async Task<HttpResponseData> JsonResponse<T>(HttpRequestData request, HttpStatusCode status, T value, CancellationToken cancellationToken)
    {
        var response = Response(request, status);
        await response.WriteAsJsonAsync(value, cancellationToken);
        return response;
    }
}
