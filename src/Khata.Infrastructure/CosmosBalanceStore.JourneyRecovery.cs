using System.Net;
using System.Text.Json;
using Khata.Application;
using Microsoft.Azure.Cosmos;
using ProfileDocument = Khata.Infrastructure.CosmosManagedProfileStore.Document;

namespace Khata.Infrastructure;

public sealed partial class CosmosBalanceStore
{
    internal sealed record JourneyRecoveryRequest(Guid RequestId, string Operation, string Version, string? Body, string? JourneyId);
    internal enum JourneyRecoveryStatus { Prepared, Discarded, Conflict, Missing }
    internal sealed record JourneyRecoveryResult(JourneyRecoveryStatus Status, JourneyRecoveryRequest? Request = null);

    internal sealed class JourneyRecoverySlot
    {
        public required string Id { get; set; }
        public required string OwnerId { get; set; }
        public required string ProfileId { get; set; }
        public required string BalanceId { get; set; }
        public string Kind { get; set; } = "historical-journey-recovery";
        public required JourneyRecoveryRequest Request { get; set; }
    }

    internal sealed class JourneyRecoveryMarker
    {
        public required string Id { get; set; }
        public required string OwnerId { get; set; }
        public required string ProfileId { get; set; }
        public required string BalanceId { get; set; }
        public string Kind { get; set; } = "historical-journey-recovery-marker";
        public required string Status { get; set; }
        public string? Fingerprint { get; set; }
    }

    private static string RecoverySlotId(string balanceId) => "historical-journey-recovery-" + balanceId;
    private static string RecoveryMarkerId(Guid requestId) => "historical-journey-recovery-request-" + requestId.ToString("N");
    private static string RecoveryFingerprint(string balanceId, JourneyRecoveryRequest request) =>
        AuthenticationService.Hash(JsonSerializer.Serialize(new { balanceId, request }));

    internal async Task<JourneyRecoveryResult> PrepareJourneyRecoveryAsync(string ownerId, string balanceId,
        JourneyRecoveryRequest request, CancellationToken cancellationToken)
    {
        if (request.RequestId == Guid.Empty || string.IsNullOrWhiteSpace(request.Version) || request.Version.Length > 256 ||
            request.Version == "*" || request.Version.Contains(',') || request.Version.Any(char.IsControl) ||
            (request.Operation == "create" && (string.IsNullOrEmpty(request.Body) || request.Body.Length > 20000 || request.JourneyId is not null)) ||
            (request.Operation == "undo" && (request.Body is not null || !Guid.TryParseExact(request.JourneyId, "N", out _))) ||
            request.Operation is not ("create" or "undo"))
            throw new ArgumentException("The historical journey recovery request is invalid.", nameof(request));

        var profile = await RecoveryProfile(ownerId, balanceId, cancellationToken);
        if (profile is null) return new(JourneyRecoveryStatus.Missing);
        var fingerprint = RecoveryFingerprint(balanceId, request);
        var markerId = RecoveryMarkerId(request.RequestId);
        var prior = await ReadRecoveryMarker(ownerId, markerId, cancellationToken);
        if (prior is not null)
            return await ExistingRecovery(ownerId, balanceId, profile.Resource.Id, request, fingerprint, prior, cancellationToken);

        var marker = new JourneyRecoveryMarker
        {
            Id = markerId, OwnerId = ownerId, ProfileId = profile.Resource.Id, BalanceId = balanceId,
            Status = "pending", Fingerprint = fingerprint
        };
        var slot = new JourneyRecoverySlot
        {
            Id = RecoverySlotId(balanceId), OwnerId = ownerId, ProfileId = profile.Resource.Id,
            BalanceId = balanceId, Request = request
        };
        profile.Resource.ETag = null;
        using var batch = await container.CreateTransactionalBatch(new PartitionKey(ownerId))
            .ReplaceItem(profile.Resource.Id, profile.Resource, new TransactionalBatchItemRequestOptions { IfMatchEtag = profile.ETag })
            .CreateItem(marker).CreateItem(slot).ExecuteAsync(cancellationToken);
        if (batch.IsSuccessStatusCode) return new(JourneyRecoveryStatus.Prepared, request);
        if (batch.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound)
        {
            prior = await ReadRecoveryMarker(ownerId, markerId, cancellationToken);
            return prior is null ? new(JourneyRecoveryStatus.Conflict)
                : await ExistingRecovery(ownerId, balanceId, profile.Resource.Id, request, fingerprint, prior, cancellationToken);
        }
        throw new InvalidOperationException($"Historical journey recovery preparation failed with Cosmos status {(int)batch.StatusCode}.");
    }

    internal async Task<JourneyRecoveryResult> GetJourneyRecoveryAsync(string ownerId, string balanceId, CancellationToken cancellationToken)
    {
        var profile = await RecoveryProfile(ownerId, balanceId, cancellationToken);
        if (profile is null) return new(JourneyRecoveryStatus.Missing);
        var slot = await ReadRecoverySlot(ownerId, balanceId, cancellationToken);
        if (slot is null) return new(JourneyRecoveryStatus.Missing);
        ValidateRecoverySlot(slot.Resource, ownerId, balanceId, profile.Resource.Id);
        return new(JourneyRecoveryStatus.Prepared, slot.Resource.Request);
    }

    internal async Task<JourneyRecoveryResult> DiscardJourneyRecoveryAsync(string ownerId, string balanceId, Guid requestId,
        CancellationToken cancellationToken)
    {
        if (requestId == Guid.Empty) throw new ArgumentException("The recovery request ID is invalid.", nameof(requestId));
        var profile = await RecoveryProfile(ownerId, balanceId, cancellationToken);
        if (profile is null) return new(JourneyRecoveryStatus.Missing);
        var partition = new PartitionKey(ownerId);
        var markerId = RecoveryMarkerId(requestId);
        var marker = await ReadRecoveryMarker(ownerId, markerId, cancellationToken);
        if (marker is not null)
        {
            ValidateRecoveryMarker(marker.Resource, ownerId);
            if (marker.Resource.BalanceId != balanceId || marker.Resource.ProfileId != profile.Resource.Id)
                return new(JourneyRecoveryStatus.Conflict);
            if (marker.Resource.Status == "discarded") return new(JourneyRecoveryStatus.Discarded);
            if (marker.Resource.Status != "pending") return new(JourneyRecoveryStatus.Conflict);
            var slot = await ReadRecoverySlot(ownerId, balanceId, cancellationToken);
            if (slot is null)
                return await DiscardedOrConflict(ownerId, balanceId, profile.Resource.Id, markerId, cancellationToken);
            ValidateRecoverySlot(slot.Resource, ownerId, balanceId, profile.Resource.Id);
            if (slot.Resource.Request.RequestId != requestId) return new(JourneyRecoveryStatus.Conflict);
            if (string.IsNullOrEmpty(marker.ETag) || string.IsNullOrEmpty(slot.ETag))
                throw new InvalidOperationException("The stored historical journey recovery has no version.");
            marker.Resource.Status = "discarded";
            marker.Resource.Fingerprint = null;
            profile.Resource.ETag = null;
            using var batch = await container.CreateTransactionalBatch(partition)
                .ReplaceItem(profile.Resource.Id, profile.Resource, new TransactionalBatchItemRequestOptions { IfMatchEtag = profile.ETag })
                .ReplaceItem(markerId, marker.Resource, new TransactionalBatchItemRequestOptions { IfMatchEtag = marker.ETag })
                .DeleteItem(slot.Resource.Id, new TransactionalBatchItemRequestOptions { IfMatchEtag = slot.ETag })
                .ExecuteAsync(cancellationToken);
            if (batch.IsSuccessStatusCode) return new(JourneyRecoveryStatus.Discarded);
            if (batch.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound)
                return await DiscardedOrConflict(ownerId, balanceId, profile.Resource.Id, markerId, cancellationToken);
            throw new InvalidOperationException($"Historical journey recovery discard failed with Cosmos status {(int)batch.StatusCode}.");
        }

        var tombstone = new JourneyRecoveryMarker
        {
            Id = markerId, OwnerId = ownerId, ProfileId = profile.Resource.Id,
            BalanceId = balanceId, Status = "discarded"
        };
        profile.Resource.ETag = null;
        using var result = await container.CreateTransactionalBatch(partition)
            .ReplaceItem(profile.Resource.Id, profile.Resource, new TransactionalBatchItemRequestOptions { IfMatchEtag = profile.ETag })
            .CreateItem(tombstone).ExecuteAsync(cancellationToken);
        if (result.IsSuccessStatusCode) return new(JourneyRecoveryStatus.Discarded);
        if (result.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound)
            return await DiscardedOrConflict(ownerId, balanceId, profile.Resource.Id, markerId, cancellationToken);
        throw new InvalidOperationException($"Historical journey recovery discard failed with Cosmos status {(int)result.StatusCode}.");
    }

    private async Task<ItemResponse<ProfileDocument>?> RecoveryProfile(string ownerId, string balanceId, CancellationToken cancellationToken)
    {
        var balance = await ReadBalance(ownerId, balanceId, cancellationToken);
        var profile = balance is null ? null : await ReadProfile(ownerId, balance.Resource.ProfileId, cancellationToken);
        if (profile is null || profile.Resource.Deleting || profile.Resource.BalanceId != balanceId) return null;
        if (string.IsNullOrEmpty(profile.ETag))
            throw new InvalidOperationException("The stored managed profile has no version.");
        return profile;
    }

    private async Task<JourneyRecoveryResult> ExistingRecovery(string ownerId, string balanceId, string profileId,
        JourneyRecoveryRequest request, string fingerprint, ItemResponse<JourneyRecoveryMarker> marker, CancellationToken cancellationToken)
    {
        ValidateRecoveryMarker(marker.Resource, ownerId);
        if (marker.Resource.BalanceId != balanceId || marker.Resource.ProfileId != profileId)
            return new(JourneyRecoveryStatus.Conflict);
        if (marker.Resource.Status == "discarded") return new(JourneyRecoveryStatus.Discarded);
        if (marker.Resource.Status != "pending" || !AuthenticationService.FixedEquals(marker.Resource.Fingerprint!, fingerprint))
            return new(JourneyRecoveryStatus.Conflict);
        var slot = await ReadRecoverySlot(ownerId, balanceId, cancellationToken);
        if (slot is null) return new(JourneyRecoveryStatus.Conflict);
        ValidateRecoverySlot(slot.Resource, ownerId, balanceId, profileId);
        return slot.Resource.Request == request
            ? new(JourneyRecoveryStatus.Prepared, request) : new(JourneyRecoveryStatus.Conflict);
    }

    private async Task<JourneyRecoveryResult> DiscardedOrConflict(string ownerId, string balanceId, string profileId,
        string markerId, CancellationToken cancellationToken)
    {
        var marker = await ReadRecoveryMarker(ownerId, markerId, cancellationToken);
        if (marker is null) return new(JourneyRecoveryStatus.Conflict);
        ValidateRecoveryMarker(marker.Resource, ownerId);
        return marker.Resource.BalanceId == balanceId && marker.Resource.ProfileId == profileId && marker.Resource.Status == "discarded"
            ? new(JourneyRecoveryStatus.Discarded) : new(JourneyRecoveryStatus.Conflict);
    }

    private async Task<ItemResponse<JourneyRecoveryMarker>?> ReadRecoveryMarker(string ownerId, string id, CancellationToken cancellationToken)
    {
        try { return await container.ReadItemAsync<JourneyRecoveryMarker>(id, new PartitionKey(ownerId), cancellationToken: cancellationToken); }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<ItemResponse<JourneyRecoverySlot>?> ReadRecoverySlot(string ownerId, string balanceId, CancellationToken cancellationToken)
    {
        try { return await container.ReadItemAsync<JourneyRecoverySlot>(RecoverySlotId(balanceId), new PartitionKey(ownerId), cancellationToken: cancellationToken); }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private static void ValidateRecoveryMarker(JourneyRecoveryMarker marker, string ownerId)
    {
        if (marker.Kind != "historical-journey-recovery-marker" || marker.OwnerId != ownerId ||
            !marker.Id.StartsWith("historical-journey-recovery-request-", StringComparison.Ordinal) ||
            marker.Status is not ("pending" or "discarded") ||
            (marker.Status == "pending" && string.IsNullOrEmpty(marker.Fingerprint)))
            throw new InvalidOperationException("The stored historical journey recovery marker is invalid.");
    }

    private static void ValidateRecoverySlot(JourneyRecoverySlot slot, string ownerId, string balanceId, string profileId)
    {
        if (slot.Kind != "historical-journey-recovery" || slot.Id != RecoverySlotId(balanceId) ||
            slot.OwnerId != ownerId || slot.BalanceId != balanceId || slot.ProfileId != profileId || slot.Request is null)
            throw new InvalidOperationException("The stored historical journey recovery is invalid.");
    }
}
