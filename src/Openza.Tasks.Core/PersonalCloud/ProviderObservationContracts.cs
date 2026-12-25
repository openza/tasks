using System.Text.Json;

namespace Openza.Tasks.Core.PersonalCloud;

/// <summary>Reports what a connected app already did, so the cloud must never ask that app to repeat it.</summary>
public static class PersonalCloudProviderObservationCodec
{
    public static bool IsObservation(string operation) => operation is PersonalCloudK0Protocol.ProviderObservedReopenOperation or
        PersonalCloudK0Protocol.ProviderObservedCompletionOperation or PersonalCloudK0Protocol.SourceUnlinkOperation or
        PersonalCloudK0Protocol.SourceTakeoverOperation;

    public static string CreateCompletion(string instanceId, string deviceId, string mutationId, long deviceSequence,
        string entityId, long baseEntityVersion, string completedAt, string observedAt, string clientCreatedAt)
    {
        PersonalCloudK0Codec.ValidateTimestamp(completedAt, "payload.completedAt");
        return Create(instanceId, deviceId, mutationId, deviceSequence, PersonalCloudK0Protocol.ProviderObservedCompletionOperation,
            entityId, baseEntityVersion, new { completedAt, observedAt }, observedAt, clientCreatedAt);
    }

    public static string CreateUnlink(string instanceId, string deviceId, string mutationId, long deviceSequence,
        string entityId, long baseEntityVersion, K0SafeSourceDescriptor source, string observedAt, string clientCreatedAt)
    {
        PersonalCloudK0Codec.ValidateSafeSource(source);
        return Create(instanceId, deviceId, mutationId, deviceSequence, PersonalCloudK0Protocol.SourceUnlinkOperation,
            entityId, baseEntityVersion, new { integrationKind = source.IntegrationKind, externalIdHash = source.ExternalIdHash, observedAt },
            observedAt, clientCreatedAt);
    }

    /// <summary>Asks to become the computer that keeps this task in step with its connected app. The cloud allows it only after the old one was removed.</summary>
    public static string CreateTakeover(string instanceId, string deviceId, string mutationId, long deviceSequence,
        string entityId, long baseEntityVersion, string integrationKind, string externalIdHash, string clientCreatedAt)
    {
        if (string.IsNullOrWhiteSpace(integrationKind) || integrationKind.Length > 64 || externalIdHash.Length != 64 ||
            externalIdHash.Any(c => !char.IsAsciiHexDigit(c) || char.IsUpper(c)))
            throw new PersonalCloudK0ContractException("invalid_request", "The source takeover is invalid.");
        return Create(instanceId, deviceId, mutationId, deviceSequence, PersonalCloudK0Protocol.SourceTakeoverOperation,
            entityId, baseEntityVersion, new { integrationKind, externalIdHash }, clientCreatedAt, clientCreatedAt);
    }

    public static long BaseEntityVersion(string canonicalJson)
    {
        using var document = JsonDocument.Parse(canonicalJson);
        return document.RootElement.GetProperty("baseEntityVersion").GetInt64();
    }

    private static string Create(string instanceId, string deviceId, string mutationId, long deviceSequence, string operation,
        string entityId, long baseEntityVersion, object payload, string observedAt, string clientCreatedAt)
    {
        PersonalCloudK0Codec.ValidateIdentifier(instanceId, nameof(instanceId));
        PersonalCloudK0Codec.ValidateIdentifier(deviceId, nameof(deviceId));
        PersonalCloudK0Codec.ValidateIdentifier(mutationId, nameof(mutationId));
        PersonalCloudK0Codec.ValidateIdentifier(entityId, nameof(entityId));
        if (deviceSequence <= 0 || baseEntityVersion <= 0)
            throw new PersonalCloudK0ContractException("invalid_request", "The connected app observation is invalid.");
        PersonalCloudK0Codec.ValidateTimestamp(observedAt, "payload.observedAt");
        PersonalCloudK0Codec.ValidateTimestamp(clientCreatedAt, nameof(clientCreatedAt));
        return PersonalCloudK0Codec.Canonicalize(PersonalCloudK0Codec.Serialize(new
        {
            protocolVersion = PersonalCloudK0Protocol.Version, product = PersonalCloudK0Protocol.TasksProduct,
            instanceId, deviceId, mutationId, deviceSequence, operation, entityId, baseEntityVersion, payload, clientCreatedAt,
        }));
    }
}
