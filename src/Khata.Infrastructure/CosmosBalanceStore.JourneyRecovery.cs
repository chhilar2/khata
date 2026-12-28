using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Khata.Application;
using Microsoft.Azure.Cosmos;
using ProfileDocument = Khata.Infrastructure.CosmosManagedProfileStore.Document;

namespace Khata.Infrastructure;

public sealed partial class CosmosBalanceStore
{
    public sealed record JourneyRecoveryRequest(Guid RequestId, string Operation, string Version, string? Body, string? JourneyId);
    public sealed record JourneyRecoveryCreateBody(
        [property: JsonRequired] string Name,
        string? Description,
        [property: JsonRequired] DateOnly GigStartDate,
        [property: JsonRequired] DateOnly EffectiveDate,
        [property: JsonRequired] decimal Payout,
        [property: JsonRequired] string Terms);
    internal enum JourneyRecoveryStatus { Prepared, Completed, Discarded, Conflict, Missing }
    internal sealed record JourneyRecoveryResult(JourneyRecoveryStatus Status, JourneyRecoveryRequest? Request = null);

    internal sealed class JourneyRecoverySlot
    {
        public required string Id { get; set; }
        public required string OwnerId { get; set; }
        public required string ProfileId { get; set; }
        public required string BalanceId { get; set; }
        public string Kind { get; set; } = "historical-journey-recovery";
        public required JourneyRecoveryRequest Request { get; set; }
        public bool Completed { get; set; }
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

    private sealed record JourneyRecoveryGuard(
        ItemResponse<JourneyRecoverySlot> Slot, ItemResponse<JourneyRecoveryMarker> Marker, bool Completed);

    public async Task<Khata.Application.JourneyRecoveryResult> PrepareJourneyRecoveryAsync(
        string ownerId, string balanceId, Khata.Application.JourneyRecoveryRequest request,
        CancellationToken cancellationToken)
    {
        var result = await PrepareJourneyRecoveryInternal(ownerId, balanceId,
            new JourneyRecoveryRequest(request.RequestId, request.Operation, request.Version, request.Body, request.JourneyId),
            cancellationToken);
        return new(MapJourneyRecoveryStatus(result.Status),
            result.Request is null ? null : new(request.RequestId, result.Request.Operation, result.Request.Version,
                result.Request.Body, result.Request.JourneyId));
    }

    public async Task<Khata.Application.JourneyRecoveryResult> PrepareJourneyRecoveryAsync(
        string ownerId, string balanceId, JourneyRecoveryRequest request,
        CancellationToken cancellationToken)
    {
        return await PrepareJourneyRecoveryAsync(ownerId, balanceId,
            new Khata.Application.JourneyRecoveryRequest(request.RequestId, request.Operation, request.Version,
                request.Body, request.JourneyId), cancellationToken);
    }

    public async Task<Khata.Application.JourneyRecoveryResult> GetJourneyRecoveryAsync(
        string ownerId, string balanceId, CancellationToken cancellationToken)
    {
        var result = await GetJourneyRecoveryInternal(ownerId, balanceId, cancellationToken);
        return new(MapJourneyRecoveryStatus(result.Status),
            result.Request is null ? null : new(result.Request.RequestId, result.Request.Operation,
                result.Request.Version, result.Request.Body, result.Request.JourneyId));
    }

    public async Task<Khata.Application.JourneyRecoveryResult> DiscardJourneyRecoveryAsync(
        string ownerId, string balanceId, Guid requestId, CancellationToken cancellationToken)
    {
        var result = await DiscardJourneyRecoveryInternal(ownerId, balanceId, requestId, cancellationToken);
        return new(MapJourneyRecoveryStatus(result.Status),
            result.Request is null ? null : new(result.Request.RequestId, result.Request.Operation,
                result.Request.Version, result.Request.Body, result.Request.JourneyId));
    }

    public async Task<Khata.Application.JourneyRecoveryResult> AcknowledgeJourneyRecoveryAsync(
        string ownerId, string balanceId, Guid requestId, CancellationToken cancellationToken)
    {
        var result = await AcknowledgeJourneyRecoveryInternal(ownerId, balanceId, requestId, cancellationToken);
        return new(MapJourneyRecoveryStatus(result.Status),
            result.Request is null ? null : new(result.Request.RequestId, result.Request.Operation,
                result.Request.Version, result.Request.Body, result.Request.JourneyId));
    }

    private static Khata.Application.JourneyRecoveryStatus MapJourneyRecoveryStatus(JourneyRecoveryStatus status) =>
        status switch
        {
            JourneyRecoveryStatus.Prepared => Khata.Application.JourneyRecoveryStatus.Prepared,
            JourneyRecoveryStatus.Completed => Khata.Application.JourneyRecoveryStatus.Completed,
            JourneyRecoveryStatus.Discarded => Khata.Application.JourneyRecoveryStatus.Discarded,
            JourneyRecoveryStatus.Conflict => Khata.Application.JourneyRecoveryStatus.Conflict,
            JourneyRecoveryStatus.Missing => Khata.Application.JourneyRecoveryStatus.Missing,
            _ => throw new InvalidOperationException("The journey recovery status is invalid.")
        };

    public async Task<HistoricalJourneyWriteResult> ExecutePreparedJourneyCreationAsync(
        string ownerId, string balanceId, Guid requestId, CancellationToken cancellationToken)
    {
        var recovery = await ReadRecoveryGuard(ownerId, balanceId, requestId, "create", cancellationToken);
        if (recovery is null) return new(HistoricalJourneyWriteStatus.Conflict);
        JourneyRecoveryCreateBody? body;
        try { body = JsonSerializer.Deserialize<JourneyRecoveryCreateBody>(recovery.Slot.Resource.Request.Body!); }
        catch (JsonException) { return new(HistoricalJourneyWriteStatus.ValidationFailed); }
        if (body is null || body.Name is null || string.IsNullOrEmpty(body.Terms))
            return new(HistoricalJourneyWriteStatus.ValidationFailed);
        var result = await RecordHistoricalJourneyCoreAsync(ownerId, balanceId, requestId,
            body.Name, body.Description, body.GigStartDate, body.EffectiveDate, body.Payout, body.Terms,
            recovery.Slot.Resource.Request.Version, recovery, cancellationToken);
        if (result.Status == HistoricalJourneyWriteStatus.Replayed &&
            !await RecoveryIsCompleted(ownerId, balanceId, recovery, cancellationToken))
            return new(HistoricalJourneyWriteStatus.Conflict);
        return result;
    }

    public async Task<HistoricalJourneyUndoResult> ExecutePreparedJourneyUndoAsync(
        string ownerId, string balanceId, Guid requestId, CancellationToken cancellationToken)
    {
        var recovery = await ReadRecoveryGuard(ownerId, balanceId, requestId, "undo", cancellationToken);
        if (recovery is null) return new(HistoricalJourneyUndoStatus.Conflict);
        var request = recovery.Slot.Resource.Request;
        var result = await UndoHistoricalJourneyCoreAsync(ownerId, balanceId, request.JourneyId!,
            requestId, request.Version, recovery, cancellationToken);
        if (result.Status == HistoricalJourneyUndoStatus.Replayed &&
            !await RecoveryIsCompleted(ownerId, balanceId, recovery, cancellationToken))
            return new(HistoricalJourneyUndoStatus.Conflict);
        return result;
    }

    private async Task<JourneyRecoveryGuard?> ReadRecoveryGuard(string ownerId, string balanceId, Guid requestId,
        string operation, CancellationToken cancellationToken)
    {
        var profile = await RecoveryProfile(ownerId, balanceId, cancellationToken);
        if (profile is null) return null;
        var slot = await ReadRecoverySlot(ownerId, balanceId, cancellationToken);
        if (slot is null) return null;
        ValidateRecoverySlot(slot.Resource, ownerId, balanceId, profile.Resource.Id);
        var request = slot.Resource.Request;
        if (request.RequestId != requestId || request.Operation != operation) return null;
        var marker = await ReadRecoveryMarker(ownerId, RecoveryMarkerId(requestId), cancellationToken);
        if (marker is null) return null;
        ValidateRecoveryMarker(marker.Resource, ownerId);
        if (marker.Resource.BalanceId != balanceId || marker.Resource.ProfileId != profile.Resource.Id ||
            marker.Resource.Status is not ("pending" or "completed") ||
            slot.Resource.Completed != (marker.Resource.Status == "completed") ||
            !AuthenticationService.FixedEquals(marker.Resource.Fingerprint!, RecoveryFingerprint(balanceId, request)))
            return null;
        if (string.IsNullOrEmpty(slot.ETag) || string.IsNullOrEmpty(marker.ETag))
            throw new InvalidOperationException("The stored historical journey recovery has no version.");
        return new(slot, marker, slot.Resource.Completed);
    }

    private static void CompleteRecovery(TransactionalBatch batch, JourneyRecoveryGuard recovery)
    {
        recovery.Slot.Resource.Completed = true;
        recovery.Marker.Resource.Status = "completed";
        batch.ReplaceItem(recovery.Marker.Resource.Id, recovery.Marker.Resource,
            new TransactionalBatchItemRequestOptions { IfMatchEtag = recovery.Marker.ETag });
        batch.ReplaceItem(recovery.Slot.Resource.Id, recovery.Slot.Resource,
            new TransactionalBatchItemRequestOptions { IfMatchEtag = recovery.Slot.ETag });
    }

    private async Task<bool> RecoveryIsCompleted(string ownerId, string balanceId, JourneyRecoveryGuard recovery,
        CancellationToken cancellationToken)
    {
        var marker = await ReadRecoveryMarker(ownerId, recovery.Marker.Resource.Id, cancellationToken);
        if (marker is null) return false;
        ValidateRecoveryMarker(marker.Resource, ownerId);
        return marker.Resource.Status == "completed" && marker.Resource.BalanceId == balanceId &&
            marker.Resource.ProfileId == recovery.Slot.Resource.ProfileId &&
            AuthenticationService.FixedEquals(marker.Resource.Fingerprint!,
                RecoveryFingerprint(balanceId, recovery.Slot.Resource.Request));
    }

    internal async Task<JourneyRecoveryResult> PrepareJourneyRecoveryInternal(string ownerId, string balanceId,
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

    internal async Task<JourneyRecoveryResult> GetJourneyRecoveryInternal(string ownerId, string balanceId, CancellationToken cancellationToken)
    {
        var profile = await RecoveryProfile(ownerId, balanceId, cancellationToken);
        if (profile is null) return new(JourneyRecoveryStatus.Missing);
        var slot = await ReadRecoverySlot(ownerId, balanceId, cancellationToken);
        if (slot is null) return new(JourneyRecoveryStatus.Missing);
        ValidateRecoverySlot(slot.Resource, ownerId, balanceId, profile.Resource.Id);
        return new(slot.Resource.Completed ? JourneyRecoveryStatus.Completed : JourneyRecoveryStatus.Prepared, slot.Resource.Request);
    }

    internal async Task<JourneyRecoveryResult> DiscardJourneyRecoveryInternal(string ownerId, string balanceId, Guid requestId,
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
            if (marker.Resource.Status == "completed") return new(JourneyRecoveryStatus.Completed);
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

    internal async Task<JourneyRecoveryResult> AcknowledgeJourneyRecoveryInternal(string ownerId, string balanceId, Guid requestId,
        CancellationToken cancellationToken)
    {
        if (requestId == Guid.Empty) throw new ArgumentException("The recovery request ID is invalid.", nameof(requestId));
        var profile = await RecoveryProfile(ownerId, balanceId, cancellationToken);
        if (profile is null) return new(JourneyRecoveryStatus.Missing);
        var markerId = RecoveryMarkerId(requestId);
        var marker = await ReadRecoveryMarker(ownerId, markerId, cancellationToken);
        if (marker is null) return new(JourneyRecoveryStatus.Missing);
        ValidateRecoveryMarker(marker.Resource, ownerId);
        if (marker.Resource.BalanceId != balanceId || marker.Resource.ProfileId != profile.Resource.Id ||
            marker.Resource.Status != "completed")
            return new(JourneyRecoveryStatus.Conflict);
        var slot = await ReadRecoverySlot(ownerId, balanceId, cancellationToken);
        if (slot is null) return new(JourneyRecoveryStatus.Completed);
        ValidateRecoverySlot(slot.Resource, ownerId, balanceId, profile.Resource.Id);
        if (slot.Resource.Request.RequestId != requestId) return new(JourneyRecoveryStatus.Completed);
        if (!slot.Resource.Completed ||
            !AuthenticationService.FixedEquals(marker.Resource.Fingerprint!, RecoveryFingerprint(balanceId, slot.Resource.Request)))
            return new(JourneyRecoveryStatus.Conflict);
        if (string.IsNullOrEmpty(slot.ETag) || string.IsNullOrEmpty(marker.ETag))
            throw new InvalidOperationException("The stored historical journey recovery has no version.");

        profile.Resource.ETag = null;
        using var batch = await container.CreateTransactionalBatch(new PartitionKey(ownerId))
            .ReplaceItem(profile.Resource.Id, profile.Resource, new TransactionalBatchItemRequestOptions { IfMatchEtag = profile.ETag })
            .ReplaceItem(markerId, marker.Resource, new TransactionalBatchItemRequestOptions { IfMatchEtag = marker.ETag })
            .DeleteItem(slot.Resource.Id, new TransactionalBatchItemRequestOptions { IfMatchEtag = slot.ETag })
            .ExecuteAsync(cancellationToken);
        if (batch.IsSuccessStatusCode) return new(JourneyRecoveryStatus.Completed);
        if (batch.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound)
        {
            var current = await ReadRecoverySlot(ownerId, balanceId, cancellationToken);
            if (current is null) return await CompletedOrConflict(ownerId, balanceId, profile.Resource.Id, markerId, cancellationToken);
            ValidateRecoverySlot(current.Resource, ownerId, balanceId, profile.Resource.Id);
            if (current.Resource.Request.RequestId != requestId)
                return await CompletedOrConflict(ownerId, balanceId, profile.Resource.Id, markerId, cancellationToken);
            return new(JourneyRecoveryStatus.Conflict);
        }
        throw new InvalidOperationException($"Historical journey recovery acknowledgement failed with Cosmos status {(int)batch.StatusCode}.");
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
        if (marker.Resource.Status == "completed")
            return AuthenticationService.FixedEquals(marker.Resource.Fingerprint!, fingerprint)
                ? new(JourneyRecoveryStatus.Completed, request) : new(JourneyRecoveryStatus.Conflict);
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
        if (marker.Resource.BalanceId != balanceId || marker.Resource.ProfileId != profileId)
            return new(JourneyRecoveryStatus.Conflict);
        return marker.Resource.Status switch
        {
            "discarded" => new(JourneyRecoveryStatus.Discarded),
            "completed" => new(JourneyRecoveryStatus.Completed),
            _ => new(JourneyRecoveryStatus.Conflict)
        };
    }

    private async Task<JourneyRecoveryResult> CompletedOrConflict(string ownerId, string balanceId, string profileId,
        string markerId, CancellationToken cancellationToken)
    {
        var marker = await ReadRecoveryMarker(ownerId, markerId, cancellationToken);
        if (marker is null) return new(JourneyRecoveryStatus.Conflict);
        ValidateRecoveryMarker(marker.Resource, ownerId);
        return marker.Resource.BalanceId == balanceId && marker.Resource.ProfileId == profileId && marker.Resource.Status == "completed"
            ? new(JourneyRecoveryStatus.Completed) : new(JourneyRecoveryStatus.Conflict);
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
            marker.Status is not ("pending" or "completed" or "discarded") ||
            (marker.Status is "pending" or "completed" && string.IsNullOrEmpty(marker.Fingerprint)))
            throw new InvalidOperationException("The stored historical journey recovery marker is invalid.");
    }

    private static void ValidateRecoverySlot(JourneyRecoverySlot slot, string ownerId, string balanceId, string profileId)
    {
        if (slot.Kind != "historical-journey-recovery" || slot.Id != RecoverySlotId(balanceId) ||
            slot.OwnerId != ownerId || slot.BalanceId != balanceId || slot.ProfileId != profileId || slot.Request is null)
            throw new InvalidOperationException("The stored historical journey recovery is invalid.");
    }
}
