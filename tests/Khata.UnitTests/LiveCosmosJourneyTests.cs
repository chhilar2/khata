using Azure.Identity;
using Khata.Application;
using Khata.Infrastructure;
using Khata.Investments;
using Microsoft.Azure.Cosmos;
using System.Net;
using System.Text.Json;
using JourneyAudit = Khata.Infrastructure.CosmosBalanceStore.HistoricalJourneyAudit;
using RecoveryRequest = Khata.Application.JourneyRecoveryRequest;
using RecoveryStatus = Khata.Application.JourneyRecoveryStatus;
using RecoveryCreateBody = Khata.Infrastructure.CosmosBalanceStore.JourneyRecoveryCreateBody;

namespace Khata.UnitTests;

public sealed class LiveCosmosFactAttribute : FactAttribute
{
    public LiveCosmosFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("KHATA_LIVE_COSMOS_TESTS") != "true")
            Skip = "Set KHATA_LIVE_COSMOS_TESTS=true to run against an explicitly configured development container.";
    }
}

public class LiveCosmosJourneyTests
{
    [LiveCosmosFact]
    public async Task GigPayoutCanFundFixedRateInvestment()
    {
        var owner = "khata-live-test-" + Guid.NewGuid().ToString("N");
        using var client = CreateClient();
        var container = GetContainer(client);
        var profiles = new CosmosManagedProfileStore(container, TimeProvider.System);
        var balances = new CosmosBalanceStore(container, TimeProvider.System);
        try
        {
            var profile = Assert.IsType<ManagedProfile>((await profiles.CreateAsync(
                owner, Guid.NewGuid(), new ManagedProfileFields("Synthetic core workflow", null), default)).Profile);
            var balance = Assert.IsType<Balance>(await balances.GetForProfileAsync(owner, profile.Id, default));
            balance = Assert.IsType<Balance>((await balances.SetCurrencyAsync(owner, balance.Id, "USD", balance.Version, default)).Balance);
            var date = DateOnly.FromDateTime(DateTime.UtcNow);
            var createGigKey = Guid.NewGuid();
            var createdGig = await balances.CreateGigAsync(owner, balance.Id, createGigKey,
                "Synthetic chore", null, date, 20m, GigState.Planned, balance.Version, default);
            Assert.Equal(GigWriteStatus.Created, createdGig.Status);
            var gig = Assert.IsType<Gig>(createdGig.Gig);
            Assert.Equal(0m, (await balances.GetAsync(owner, balance.Id, default))!.Cash);

            var completeKey = Guid.NewGuid();
            Task<GigWriteResult> Complete() => balances.UpdateGigAsync(owner, balance.Id, gig.Id, completeKey,
                gig.Name, gig.Description, gig.StartDate, gig.Payout, GigState.Completed, gig.Version, default);
            Assert.Equal(GigWriteStatus.Updated, (await Complete()).Status);
            Assert.Equal(GigWriteStatus.Replayed, (await Complete()).Status);
            balance = Assert.IsType<Balance>(await balances.GetAsync(owner, balance.Id, default));
            Assert.Equal(20m, balance.Cash);

            var terms = FixedRateInvestmentType.Serialize(5m, CompoundingModel.Annually);
            var createdInvestment = await balances.CreateInvestmentAsync(owner, balance.Id, Guid.NewGuid(),
                "fixed-rate", terms, balance.Version, default);
            Assert.Equal(InvestmentWriteStatus.Created, createdInvestment.Status);
            var investment = Assert.IsType<Investment>(createdInvestment.Investment);
            Assert.Equal(InvestmentState.Unfunded, investment.State);
            balance = Assert.IsType<Balance>(await balances.GetAsync(owner, balance.Id, default));
            var fundKey = Guid.NewGuid();
            Task<TransitionResult> Fund() => balances.TransitionAsync(owner, balance.Id, fundKey,
                "cash", investment.Id, 15m, balance.Version, investment.Version, balance.Version, default);
            Assert.Equal(TransitionStatus.Updated, (await Fund()).Status);
            Assert.Equal(TransitionStatus.Replayed, (await Fund()).Status);
            Assert.Equal(5m, (await balances.GetAsync(owner, balance.Id, default))!.Cash);
            var funded = Assert.IsType<Investment>(await balances.GetInvestmentAsync(owner, balance.Id, investment.Id, default));
            Assert.Equal(InvestmentState.Active, funded.State);
            Assert.Equal(15m, funded.Principal);
            Assert.Null(await balances.GetInvestmentAsync(owner + "-other", balance.Id, investment.Id, default));
            var ledger = Assert.IsType<LedgerPage>(await balances.ListLedgerAsync(owner, balance.Id, null, default));
            Assert.Equal(2, ledger.Items.Count);
        }
        finally
        {
            await CleanupPartition(container, owner);
        }
    }

    [LiveCosmosFact]
    public async Task RecoveryDoesNotAdoptAnUnguardedMutationReceipt()
    {
        var owner = "khata-live-test-" + Guid.NewGuid().ToString("N");
        using var client = CreateClient();
        var container = GetContainer(client);
        var profiles = new CosmosManagedProfileStore(container, TimeProvider.System);
        var balances = new CosmosBalanceStore(container, TimeProvider.System);
        try
        {
            var profile = Assert.IsType<ManagedProfile>((await profiles.CreateAsync(
                owner, Guid.NewGuid(), new ManagedProfileFields("Synthetic old receipt", null), default)).Profile);
            var balance = Assert.IsType<Balance>(await balances.GetForProfileAsync(owner, profile.Id, default));
            balance = Assert.IsType<Balance>((await balances.SetCurrencyAsync(owner, balance.Id, "USD", balance.Version, default)).Balance);
            var date = DateOnly.FromDateTime(DateTime.UtcNow).AddYears(-1);
            var terms = FixedRateInvestmentType.Serialize(5m, CompoundingModel.Annually);
            var key = Guid.NewGuid();
            var created = await balances.RecordHistoricalJourneyAsync(owner, balance.Id, key, "Synthetic journey",
                null, date, date, 20m, terms, balance.Version, default);
            Assert.Equal(HistoricalJourneyWriteStatus.Created, created.Status);
            var body = new RecoveryCreateBody("Synthetic journey", null, date, date, 20m, terms);
            var request = new RecoveryRequest(key, "create", balance.Version, JsonSerializer.Serialize(body), null);
            Assert.Equal(RecoveryStatus.Prepared, (await balances.PrepareJourneyRecoveryAsync(owner, balance.Id, request, default)).Status);
            Assert.Equal(HistoricalJourneyWriteStatus.Conflict,
                (await balances.ExecutePreparedJourneyCreationAsync(owner, balance.Id, key, default)).Status);
            Assert.Equal(RecoveryStatus.Prepared, (await balances.GetJourneyRecoveryAsync(owner, balance.Id, default)).Status);
            Assert.Equal(2, Assert.IsType<LedgerPage>(await balances.ListLedgerAsync(owner, balance.Id, null, default)).Items.Count);
            Assert.Equal(RecoveryStatus.Discarded, (await balances.DiscardJourneyRecoveryAsync(owner, balance.Id, key, default)).Status);
        }
        finally
        {
            await CleanupPartition(container, owner);
        }
    }

    [LiveCosmosFact]
    public async Task RecoveryCreationAndDiscardAreMutuallyExclusive()
    {
        var owner = "khata-live-test-" + Guid.NewGuid().ToString("N");
        using var client = CreateClient();
        var container = GetContainer(client);
        var profiles = new CosmosManagedProfileStore(container, TimeProvider.System);
        var balances = new CosmosBalanceStore(container, TimeProvider.System);
        try
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var profile = Assert.IsType<ManagedProfile>((await profiles.CreateAsync(
                    owner, Guid.NewGuid(), new ManagedProfileFields("Synthetic creation race", null), default)).Profile);
                var balance = Assert.IsType<Balance>(await balances.GetForProfileAsync(owner, profile.Id, default));
                balance = Assert.IsType<Balance>((await balances.SetCurrencyAsync(owner, balance.Id, "USD", balance.Version, default)).Balance);
                var date = DateOnly.FromDateTime(DateTime.UtcNow).AddYears(-1);
                var body = new RecoveryCreateBody("Synthetic journey", null, date, date, 20m,
                    FixedRateInvestmentType.Serialize(5m, CompoundingModel.Annually));
                var request = new RecoveryRequest(Guid.NewGuid(), "create", balance.Version, JsonSerializer.Serialize(body), null);
                Assert.Equal(RecoveryStatus.Prepared, (await balances.PrepareJourneyRecoveryAsync(owner, balance.Id, request, default)).Status);
                Assert.Equal(RecoveryStatus.Conflict, (await balances.AcknowledgeJourneyRecoveryAsync(owner, balance.Id, request.RequestId, default)).Status);

                HistoricalJourneyWriteResult execution;
                if (attempt == 0)
                {
                    Assert.Equal(RecoveryStatus.Discarded, (await balances.DiscardJourneyRecoveryAsync(owner, balance.Id, request.RequestId, default)).Status);
                    execution = await balances.ExecutePreparedJourneyCreationAsync(owner, balance.Id, request.RequestId, default);
                }
                else if (attempt == 1)
                {
                    var executions = await Task.WhenAll(
                        balances.ExecutePreparedJourneyCreationAsync(owner, balance.Id, request.RequestId, default),
                        balances.ExecutePreparedJourneyCreationAsync(owner, balance.Id, request.RequestId, default));
                    execution = Assert.Single(executions, result => result.Status == HistoricalJourneyWriteStatus.Created);
                    Assert.Single(executions, result => result.Status is HistoricalJourneyWriteStatus.Replayed or HistoricalJourneyWriteStatus.Conflict);
                }
                else
                {
                    var create = balances.ExecutePreparedJourneyCreationAsync(owner, balance.Id, request.RequestId, default);
                    var discard = balances.DiscardJourneyRecoveryAsync(owner, balance.Id, request.RequestId, default);
                    await Task.WhenAll(create, discard);
                    execution = await create;
                }

                var final = await balances.DiscardJourneyRecoveryAsync(owner, balance.Id, request.RequestId, default);
                var ledger = Assert.IsType<LedgerPage>(await balances.ListLedgerAsync(owner, balance.Id, null, default));
                if (final.Status == RecoveryStatus.Discarded)
                {
                    Assert.Equal(HistoricalJourneyWriteStatus.Conflict, execution.Status);
                    Assert.Empty(ledger.Items);
                    Assert.Equal(HistoricalJourneyWriteStatus.Conflict,
                        (await balances.ExecutePreparedJourneyCreationAsync(owner, balance.Id, request.RequestId, default)).Status);
                }
                else
                {
                    Assert.Equal(RecoveryStatus.Completed, final.Status);
                    Assert.Equal(HistoricalJourneyWriteStatus.Created, execution.Status);
                    Assert.Equal(2, ledger.Items.Count);
                    Assert.Equal(RecoveryStatus.Completed, (await balances.GetJourneyRecoveryAsync(owner, balance.Id, default)).Status);
                    Assert.Equal(HistoricalJourneyWriteStatus.Replayed,
                        (await balances.ExecutePreparedJourneyCreationAsync(owner, balance.Id, request.RequestId, default)).Status);
                    Assert.Equal(RecoveryStatus.Conflict, (await balances.PrepareJourneyRecoveryAsync(
                        owner, balance.Id, request with { RequestId = Guid.NewGuid() }, default)).Status);
                    Assert.Equal(RecoveryStatus.Completed, (await balances.AcknowledgeJourneyRecoveryAsync(
                        owner, balance.Id, request.RequestId, default)).Status);
                    Assert.Equal(RecoveryStatus.Missing, (await balances.GetJourneyRecoveryAsync(owner, balance.Id, default)).Status);
                    Assert.Equal(RecoveryStatus.Completed, (await balances.PrepareJourneyRecoveryAsync(owner, balance.Id, request, default)).Status);
                    balance = Assert.IsType<Balance>(await balances.GetAsync(owner, balance.Id, default));
                    var next = request with { RequestId = Guid.NewGuid(), Version = balance.Version };
                    Assert.Equal(RecoveryStatus.Prepared, (await balances.PrepareJourneyRecoveryAsync(owner, balance.Id, next, default)).Status);
                    Assert.Equal(RecoveryStatus.Completed, (await balances.AcknowledgeJourneyRecoveryAsync(
                        owner, balance.Id, request.RequestId, default)).Status);
                    Assert.Equal(next, (await balances.GetJourneyRecoveryAsync(owner, balance.Id, default)).Request);
                }
            }
        }
        finally
        {
            await CleanupPartition(container, owner);
        }
    }

    [LiveCosmosFact]
    public async Task RecoveryUndoAndDiscardAreMutuallyExclusive()
    {
        var owner = "khata-live-test-" + Guid.NewGuid().ToString("N");
        using var client = CreateClient();
        var container = GetContainer(client);
        var profiles = new CosmosManagedProfileStore(container, TimeProvider.System);
        var balances = new CosmosBalanceStore(container, TimeProvider.System);
        try
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var profile = Assert.IsType<ManagedProfile>((await profiles.CreateAsync(
                    owner, Guid.NewGuid(), new ManagedProfileFields("Synthetic undo race", null), default)).Profile);
                var balance = Assert.IsType<Balance>(await balances.GetForProfileAsync(owner, profile.Id, default));
                balance = Assert.IsType<Balance>((await balances.SetCurrencyAsync(owner, balance.Id, "USD", balance.Version, default)).Balance);
                var date = DateOnly.FromDateTime(DateTime.UtcNow).AddYears(-1);
                var created = await balances.RecordHistoricalJourneyAsync(owner, balance.Id, Guid.NewGuid(), "Synthetic journey",
                    null, date, date, 20m, FixedRateInvestmentType.Serialize(5m, CompoundingModel.Annually), balance.Version, default);
                var journey = Assert.IsType<HistoricalJourney>(created.Journey);
                balance = Assert.IsType<Balance>(await balances.GetAsync(owner, balance.Id, default));
                var request = new RecoveryRequest(Guid.NewGuid(), "undo", balance.Version, null, journey.Id);
                Assert.Equal(RecoveryStatus.Prepared, (await balances.PrepareJourneyRecoveryAsync(owner, balance.Id, request, default)).Status);

                HistoricalJourneyUndoResult execution;
                if (attempt == 0)
                {
                    Assert.Equal(RecoveryStatus.Discarded, (await balances.DiscardJourneyRecoveryAsync(owner, balance.Id, request.RequestId, default)).Status);
                    execution = await balances.ExecutePreparedJourneyUndoAsync(owner, balance.Id, request.RequestId, default);
                }
                else if (attempt == 1)
                    execution = await balances.ExecutePreparedJourneyUndoAsync(owner, balance.Id, request.RequestId, default);
                else
                {
                    var undo = balances.ExecutePreparedJourneyUndoAsync(owner, balance.Id, request.RequestId, default);
                    var discard = balances.DiscardJourneyRecoveryAsync(owner, balance.Id, request.RequestId, default);
                    await Task.WhenAll(undo, discard);
                    execution = await undo;
                }

                var final = await balances.DiscardJourneyRecoveryAsync(owner, balance.Id, request.RequestId, default);
                var ledger = Assert.IsType<LedgerPage>(await balances.ListLedgerAsync(owner, balance.Id, null, default));
                if (final.Status == RecoveryStatus.Discarded)
                {
                    Assert.Equal(HistoricalJourneyUndoStatus.Conflict, execution.Status);
                    Assert.Equal(2, ledger.Items.Count);
                    Assert.NotNull(await balances.GetGigAsync(owner, balance.Id, journey.Gig.Id, default));
                }
                else
                {
                    Assert.Equal(RecoveryStatus.Completed, final.Status);
                    Assert.Equal(HistoricalJourneyUndoStatus.Undone, execution.Status);
                    Assert.Empty(ledger.Items);
                    Assert.Null(await balances.GetGigAsync(owner, balance.Id, journey.Gig.Id, default));
                    Assert.Equal(journey.Id, (await container.ReadItemAsync<JourneyAudit>(
                        execution.Undo!.AuditId, new PartitionKey(owner))).Resource.Journey.Id);
                    Assert.Equal(HistoricalJourneyUndoStatus.Replayed,
                        (await balances.ExecutePreparedJourneyUndoAsync(owner, balance.Id, request.RequestId, default)).Status);
                    Assert.Equal(RecoveryStatus.Completed, (await balances.AcknowledgeJourneyRecoveryAsync(
                        owner, balance.Id, request.RequestId, default)).Status);
                    Assert.Equal(RecoveryStatus.Completed, (await balances.AcknowledgeJourneyRecoveryAsync(
                        owner, balance.Id, request.RequestId, default)).Status);
                    Assert.Equal(RecoveryStatus.Missing, (await balances.GetJourneyRecoveryAsync(owner, balance.Id, default)).Status);
                    Assert.Equal(RecoveryStatus.Completed, (await balances.PrepareJourneyRecoveryAsync(owner, balance.Id, request, default)).Status);
                }
            }
        }
        finally
        {
            await CleanupPartition(container, owner);
        }
    }

    [LiveCosmosFact]
    public async Task RecoveryPreparationAndDiscardFenceDelayedAndConcurrentRequests()
    {
        var owner = "khata-live-test-" + Guid.NewGuid().ToString("N");
        using var client = CreateClient();
        var container = GetContainer(client);
        var profiles = new CosmosManagedProfileStore(container, TimeProvider.System);
        var balances = new CosmosBalanceStore(container, TimeProvider.System);
        try
        {
            var profile = Assert.IsType<ManagedProfile>((await profiles.CreateAsync(
                owner, Guid.NewGuid(), new ManagedProfileFields("Synthetic recovery race", null), default)).Profile);
            var balance = Assert.IsType<Balance>(await balances.GetForProfileAsync(owner, profile.Id, default));
            var first = new RecoveryRequest(Guid.NewGuid(), "create", balance.Version, """{"name":"first"}""", null);
            var second = new RecoveryRequest(Guid.NewGuid(), "create", balance.Version, """{"name":"second"}""", null);
            var prepared = await Task.WhenAll(
                balances.PrepareJourneyRecoveryAsync(owner, balance.Id, first, default),
                balances.PrepareJourneyRecoveryAsync(owner, balance.Id, second, default));
            var winner = Assert.Single(prepared, result => result.Status == RecoveryStatus.Prepared).Request!;
            var loser = winner == first ? second : first;
            Assert.Single(prepared, result => result.Status == RecoveryStatus.Conflict);
            Assert.Equal(winner, (await balances.GetJourneyRecoveryAsync(owner, balance.Id, default)).Request);
            Assert.Equal(RecoveryStatus.Missing, (await balances.GetJourneyRecoveryAsync(owner + "-other", balance.Id, default)).Status);
            Assert.Equal(RecoveryStatus.Prepared, (await balances.PrepareJourneyRecoveryAsync(owner, balance.Id, winner, default)).Status);
            Assert.Equal(RecoveryStatus.Conflict, (await balances.PrepareJourneyRecoveryAsync(
                owner, balance.Id, winner with { Body = """{"name":"changed"}""" }, default)).Status);
            Assert.Equal(RecoveryStatus.Discarded, (await balances.DiscardJourneyRecoveryAsync(owner, balance.Id, winner.RequestId, default)).Status);
            Assert.Equal(RecoveryStatus.Discarded, (await balances.PrepareJourneyRecoveryAsync(owner, balance.Id, winner, default)).Status);
            Assert.Equal(RecoveryStatus.Missing, (await balances.GetJourneyRecoveryAsync(owner, balance.Id, default)).Status);
            Assert.Equal(RecoveryStatus.Prepared, (await balances.PrepareJourneyRecoveryAsync(owner, balance.Id, loser, default)).Status);
            Assert.Equal(RecoveryStatus.Discarded, (await balances.DiscardJourneyRecoveryAsync(owner, balance.Id, loser.RequestId, default)).Status);

            var delayed = new RecoveryRequest(Guid.NewGuid(), "undo", balance.Version, null, Guid.NewGuid().ToString("N"));
            Assert.Equal(RecoveryStatus.Discarded, (await balances.DiscardJourneyRecoveryAsync(owner, balance.Id, delayed.RequestId, default)).Status);
            Assert.Equal(RecoveryStatus.Discarded, (await balances.PrepareJourneyRecoveryAsync(owner, balance.Id, delayed, default)).Status);

            var raced = new RecoveryRequest(Guid.NewGuid(), "create", balance.Version, """{"name":"race"}""", null);
            await Task.WhenAll(
                balances.PrepareJourneyRecoveryAsync(owner, balance.Id, raced, default),
                balances.DiscardJourneyRecoveryAsync(owner, balance.Id, raced.RequestId, default));
            Assert.Equal(RecoveryStatus.Discarded, (await balances.DiscardJourneyRecoveryAsync(owner, balance.Id, raced.RequestId, default)).Status);
            Assert.Equal(RecoveryStatus.Discarded, (await balances.PrepareJourneyRecoveryAsync(owner, balance.Id, raced, default)).Status);
            Assert.Equal(RecoveryStatus.Missing, (await balances.GetJourneyRecoveryAsync(owner, balance.Id, default)).Status);

            var beforeDeletion = new RecoveryRequest(Guid.NewGuid(), "create", balance.Version, """{"name":"delete"}""", null);
            Assert.Equal(RecoveryStatus.Prepared, (await balances.PrepareJourneyRecoveryAsync(owner, balance.Id, beforeDeletion, default)).Status);
            for (var attempt = 0; attempt < 20; attempt++)
            {
                var current = await profiles.GetAsync(owner, profile.Id, default);
                if (current is null) break;
                var deletion = await profiles.DeleteAsync(owner, profile.Id, current.Version, default);
                Assert.Contains(deletion.Status, new[]
                {
                    ProfileWriteStatus.Deleted, ProfileWriteStatus.DeletionPending, ProfileWriteStatus.Conflict, ProfileWriteStatus.Missing
                });
            }
            Assert.Null(await profiles.GetAsync(owner, profile.Id, default));
            Assert.Equal(RecoveryStatus.Missing, (await balances.PrepareJourneyRecoveryAsync(owner, balance.Id, beforeDeletion, default)).Status);
            Assert.Equal(RecoveryStatus.Missing, (await balances.DiscardJourneyRecoveryAsync(owner, balance.Id, beforeDeletion.RequestId, default)).Status);
        }
        finally
        {
            await CleanupPartition(container, owner);
        }
    }

    [LiveCosmosFact]
    public async Task ConcurrentRetriesCreateAndUndoOnlyOneJourney()
    {
        var owner = "khata-live-test-" + Guid.NewGuid().ToString("N");
        using var client = CreateClient();
        var container = GetContainer(client);
        var profiles = new CosmosManagedProfileStore(container, TimeProvider.System);
        var balances = new CosmosBalanceStore(container, TimeProvider.System);
        try
        {
            var profile = Assert.IsType<ManagedProfile>((await profiles.CreateAsync(
                owner, Guid.NewGuid(), new ManagedProfileFields("Synthetic retry race", null), default)).Profile);
            var balance = Assert.IsType<Balance>(await balances.GetForProfileAsync(owner, profile.Id, default));
            balance = Assert.IsType<Balance>((await balances.SetCurrencyAsync(owner, balance.Id, "USD", balance.Version, default)).Balance);
            var date = DateOnly.FromDateTime(DateTime.UtcNow).AddYears(-1);
            var terms = FixedRateInvestmentType.Serialize(5m, CompoundingModel.Annually);
            var createKey = Guid.NewGuid();
            Task<HistoricalJourneyWriteResult> Create(decimal payout = 20m, string? requestOwner = null) =>
                balances.RecordHistoricalJourneyAsync(requestOwner ?? owner, balance.Id, createKey,
                    "Synthetic retry", null, date, date, payout, terms, balance.Version, default);

            var creates = await Task.WhenAll(Create(), Create());
            Assert.Single(creates, result => result.Status == HistoricalJourneyWriteStatus.Created);
            Assert.Single(creates, result => result.Status == HistoricalJourneyWriteStatus.Replayed);
            var journey = Assert.IsType<HistoricalJourney>(creates[0].Journey);
            Assert.All(creates, result => Assert.Equal(journey.Id, result.Journey!.Id));
            Assert.Equal(HistoricalJourneyWriteStatus.Conflict, (await Create(21m)).Status);
            Assert.Equal(HistoricalJourneyWriteStatus.Missing, (await Create(requestOwner: owner + "-other")).Status);
            var ledger = Assert.IsType<LedgerPage>(await balances.ListLedgerAsync(owner, balance.Id, null, default));
            Assert.Equal(2, ledger.Items.Count);

            balance = Assert.IsType<Balance>(await balances.GetAsync(owner, balance.Id, default));
            var undoKey = Guid.NewGuid();
            Task<HistoricalJourneyUndoResult> Undo() =>
                balances.UndoHistoricalJourneyAsync(owner, balance.Id, journey.Id, undoKey, balance.Version, default);
            var undos = await Task.WhenAll(Undo(), Undo());
            Assert.Single(undos, result => result.Status == HistoricalJourneyUndoStatus.Undone);
            Assert.Single(undos, result => result.Status == HistoricalJourneyUndoStatus.Replayed);
            var undo = Assert.IsType<HistoricalJourneyUndo>(undos[0].Undo);
            Assert.All(undos, result => Assert.Equal(undo.AuditId, result.Undo!.AuditId));
            Assert.Equal(journey.Id, (await container.ReadItemAsync<JourneyAudit>(undo.AuditId, new PartitionKey(owner))).Resource.Journey.Id);
            Assert.Empty(Assert.IsType<LedgerPage>(await balances.ListLedgerAsync(owner, balance.Id, null, default)).Items);
            Assert.Null(await balances.GetGigAsync(owner, balance.Id, journey.Gig.Id, default));
            Assert.Null(await balances.GetInvestmentAsync(owner, balance.Id, journey.Investment.Id, default));
        }
        finally
        {
            await CleanupPartition(container, owner);
        }
    }

    [LiveCosmosFact]
    public async Task JourneyCreationPaginationConcurrencyUndoAndAuditUseRealCosmos()
    {
        var owner = "khata-live-test-" + Guid.NewGuid().ToString("N");
        using var client = CreateClient();
        var container = GetContainer(client);
        var profiles = new CosmosManagedProfileStore(container, TimeProvider.System);
        var balances = new CosmosBalanceStore(container, TimeProvider.System);
        try
        {
            var created = await profiles.CreateAsync(owner, Guid.NewGuid(), new ManagedProfileFields("Synthetic live test", null), default);
            Assert.Equal(ProfileCreateStatus.Created, created.Status);
            var profile = Assert.IsType<ManagedProfile>(created.Profile);
            var balance = Assert.IsType<Balance>(await balances.GetForProfileAsync(owner, profile.Id, default));
            Assert.Null(await balances.GetAsync(owner + "-other", balance.Id, default));
            var currency = await balances.SetCurrencyAsync(owner, balance.Id, "USD", balance.Version, default);
            Assert.Equal(BalanceUpdateStatus.Updated, currency.Status);
            balance = Assert.IsType<Balance>(currency.Balance);
            for (var index = 0; index < 26; index++)
            {
                var deposit = await balances.AdjustCashAsync(owner, balance.Id, Guid.NewGuid(), "deposit", 1m, balance.Version, default);
                Assert.Equal(LedgerWriteStatus.Created, deposit.Status);
                balance = Assert.IsType<Balance>(await balances.GetAsync(owner, balance.Id, default));
            }

            var date = DateOnly.FromDateTime(DateTime.UtcNow).AddYears(-1);
            var terms = FixedRateInvestmentType.Serialize(5m, CompoundingModel.Annually);
            var firstKey = Guid.NewGuid();
            var secondKey = Guid.NewGuid();
            Task<HistoricalJourneyWriteResult> Create(Guid key) => balances.RecordHistoricalJourneyAsync(
                owner, balance.Id, key, "Synthetic gig", null, date, date, 20m, terms, balance.Version, default);
            var outcomes = await Task.WhenAll(Create(firstKey), Create(secondKey));
            Assert.Single(outcomes, item => item.Status == HistoricalJourneyWriteStatus.Created);
            Assert.Single(outcomes, item => item.Status == HistoricalJourneyWriteStatus.Conflict);
            var winnerIndex = outcomes[0].Status == HistoricalJourneyWriteStatus.Created ? 0 : 1;
            var journey = Assert.IsType<HistoricalJourney>(outcomes[winnerIndex].Journey);
            var replay = await Create(winnerIndex == 0 ? firstKey : secondKey);
            Assert.Equal(HistoricalJourneyWriteStatus.Replayed, replay.Status);
            Assert.Equal(journey.Id, replay.Journey!.Id);

            var firstPage = Assert.IsType<LedgerPage>(await balances.ListLedgerAsync(owner, balance.Id, null, default));
            Assert.Equal(25, firstPage.Items.Count);
            Assert.NotNull(firstPage.ContinuationToken);
            var secondPage = Assert.IsType<LedgerPage>(
                await balances.ListLedgerAsync(owner, balance.Id, firstPage.ContinuationToken, default));
            Assert.Equal(3, secondPage.Items.Count);
            Assert.Equal(new[] { "investment-funding", "gig-payout" }, secondPage.Items.TakeLast(2).Select(item => item.Operation));
            Assert.Equal(new[] { 0m, 20m }, secondPage.Items.TakeLast(2).Select(item => item.CashAfter));
            Assert.All(secondPage.Items.TakeLast(2), item => Assert.True(item.Historical));
            var payout = secondPage.Items[^1];
            Assert.Equal(payout, await balances.GetLedgerEntryAsync(owner, balance.Id, payout.Id, default));

            balance = Assert.IsType<Balance>(await balances.GetAsync(owner, balance.Id, default));
            Assert.Equal(26m, balance.Cash);
            var undoKey = Guid.NewGuid();
            var undo = await balances.UndoHistoricalJourneyAsync(owner, balance.Id, journey.Id, undoKey, balance.Version, default);
            Assert.Equal(HistoricalJourneyUndoStatus.Undone, undo.Status);
            var audit = await container.ReadItemAsync<JourneyAudit>(undo.Undo!.AuditId, new PartitionKey(owner));
            Assert.Equal(journey.Id, audit.Resource.Journey.Id);
            Assert.Equal(2000, audit.Resource.Payout.AmountCents);
            Assert.Equal(-2000, audit.Resource.Funding.AmountCents);
            var undoReplay = await balances.UndoHistoricalJourneyAsync(owner, balance.Id, journey.Id, undoKey, balance.Version, default);
            Assert.Equal(HistoricalJourneyUndoStatus.Replayed, undoReplay.Status);
            Assert.Null(await balances.GetLedgerEntryAsync(owner, balance.Id, payout.Id, default));
            await Assert.ThrowsAsync<CashHistoryChangedException>(
                () => balances.ListLedgerAsync(owner, balance.Id, firstPage.ContinuationToken, default));
        }
        finally
        {
            await CleanupPartition(container, owner);
        }
    }

    [LiveCosmosFact]
    public async Task AuthenticationAndAccountRecordsUseTheSharedContainer()
    {
        using var client = CreateClient();
        var container = GetContainer(client);
        var auth = new CosmosAuthenticationStore(container, TimeProvider.System);
        var accounts = new CosmosAccountStore(container, TimeProvider.System);
        var unique = Guid.NewGuid().ToString("N");
        var identity = new ExternalIdentity("live-test", "synthetic-issuer", unique);
        var identityKey = "user-" + AuthenticationService.Hash($"{identity.Provider}\n{identity.Issuer}\n{identity.Subject}");
        var flowKey = "flow-" + unique;
        var sessionKey = "session-" + unique;
        string? userId = null;
        try
        {
            var flow = new LoginFlow(unique, "binding", "nonce", DateTimeOffset.UtcNow.AddMinutes(5));
            await auth.SaveFlowAsync(flow, default);
            Assert.Equal(flow, await auth.ConsumeFlowAsync(unique, "binding", default));
            Assert.Null(await auth.ConsumeFlowAsync(unique, "binding", default));
            var user = await auth.GetOrCreateUserAsync(identity, default);
            userId = user.Id;
            Assert.Equal(user, await auth.GetOrCreateUserAsync(identity, default));
            await accounts.EnsureProfileAsync(userId, new ValidatedIdentity(identity, "Synthetic", null), default);
            Assert.NotNull(await accounts.GetAsync(userId, default));
            var session = new UserSession(unique, userId, DateTimeOffset.UtcNow.AddMinutes(5));
            await auth.SaveSessionAsync(session, default);
            Assert.Equal(session, await auth.GetSessionAsync(unique, default));
            await auth.DeleteSessionAsync(unique, default);
            Assert.Null(await auth.GetSessionAsync(unique, default));
        }
        finally
        {
            if (userId is not null)
                await CleanupPartition(container, userId);
            await DeleteIfPresent(container, identityKey, identityKey);
            await DeleteIfPresent(container, flowKey, flowKey);
            await DeleteIfPresent(container, sessionKey, sessionKey);
        }
    }

    [LiveCosmosFact]
    public async Task ProfileDeletionAndJourneyCreationCannotLeaveOrphanedRecords()
    {
        var owner = "khata-live-test-" + Guid.NewGuid().ToString("N");
        using var client = CreateClient();
        var container = GetContainer(client);
        var profiles = new CosmosManagedProfileStore(container, TimeProvider.System);
        var balances = new CosmosBalanceStore(container, TimeProvider.System);
        try
        {
            var profile = Assert.IsType<ManagedProfile>((await profiles.CreateAsync(
                owner, Guid.NewGuid(), new ManagedProfileFields("Synthetic deletion race", null), default)).Profile);
            var balance = Assert.IsType<Balance>(await balances.GetForProfileAsync(owner, profile.Id, default));
            balance = Assert.IsType<Balance>((await balances.SetCurrencyAsync(owner, balance.Id, "USD", balance.Version, default)).Balance);
            profile = Assert.IsType<ManagedProfile>(await profiles.GetAsync(owner, profile.Id, default));
            var date = DateOnly.FromDateTime(DateTime.UtcNow).AddYears(-1);
            var terms = FixedRateInvestmentType.Serialize(5m, CompoundingModel.Annually);
            var deleteTask = profiles.DeleteAsync(owner, profile.Id, profile.Version, default);
            var createTask = balances.RecordHistoricalJourneyAsync(owner, balance.Id, Guid.NewGuid(),
                "Synthetic gig", null, date, date, 20m, terms, balance.Version, default);
            await Task.WhenAll(deleteTask, createTask);
            Assert.Contains(createTask.Result.Status, new[]
            {
                HistoricalJourneyWriteStatus.Created, HistoricalJourneyWriteStatus.Conflict, HistoricalJourneyWriteStatus.Missing
            });
            for (var attempt = 0; attempt < 20; attempt++)
            {
                var current = await profiles.GetAsync(owner, profile.Id, default);
                if (current is null)
                    break;
                var deletion = await profiles.DeleteAsync(owner, profile.Id, current.Version, default);
                Assert.Contains(deletion.Status, new[]
                {
                    ProfileWriteStatus.Deleted, ProfileWriteStatus.DeletionPending, ProfileWriteStatus.Conflict, ProfileWriteStatus.Missing
                });
            }
            Assert.Null(await profiles.GetAsync(owner, profile.Id, default));
            Assert.Null(await balances.GetAsync(owner, balance.Id, default));
            using var iterator = container.GetItemQueryIterator<CleanupItem>(
                new QueryDefinition("SELECT c.id FROM c WHERE c.profileId = @profileId").WithParameter("@profileId", profile.Id),
                requestOptions: new QueryRequestOptions { PartitionKey = new PartitionKey(owner) });
            while (iterator.HasMoreResults)
                Assert.Empty(await iterator.ReadNextAsync());
        }
        finally
        {
            await CleanupPartition(container, owner);
        }
    }

    private static CosmosClient CreateClient() => new(Required("KHATA_LIVE_COSMOS_ENDPOINT"), new AzureCliCredential(), new CosmosClientOptions
    {
        ConsistencyLevel = ConsistencyLevel.Strong,
        SerializerOptions = new CosmosSerializationOptions
        {
            PropertyNamingPolicy = CosmosPropertyNamingPolicy.CamelCase,
            IgnoreNullValues = true
        }
    });

    private static Container GetContainer(CosmosClient client) =>
        client.GetContainer(Required("KHATA_LIVE_COSMOS_DATABASE"), Required("KHATA_LIVE_COSMOS_CONTAINER"));

    private static async Task CleanupPartition(Container container, string owner)
    {
        using var iterator = container.GetItemQueryIterator<CleanupItem>(
            new QueryDefinition("SELECT c.id FROM c"), requestOptions: new QueryRequestOptions { PartitionKey = new PartitionKey(owner) });
        var ids = new List<string>();
        while (iterator.HasMoreResults)
            ids.AddRange((await iterator.ReadNextAsync()).Select(item => item.Id));
        foreach (var id in ids)
            await container.DeleteItemAsync<CleanupItem>(id, new PartitionKey(owner));
    }

    private static async Task DeleteIfPresent(Container container, string id, string owner)
    {
        try
        {
            await container.DeleteItemAsync<CleanupItem>(id, new PartitionKey(owner));
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
        }
    }

    private static string Required(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
            ? value : throw new InvalidOperationException($"Set {name} for live Cosmos tests.");

    private sealed class CleanupItem
    {
        public required string Id { get; set; }
    }
}
