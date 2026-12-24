using System.Text.Json;

namespace Openza.Tasks.Core.PersonalCloud;

/// <summary>Reports what a connected app already did, so the cloud must never ask that app to repeat it.</summary>
public static class PersonalCloudProviderObservationCodec
{
    public static bool IsObservation(string operation) => operation is PersonalCloudK0Protocol.ProviderObservedReopenOperation or
        PersonalCloudK0Protocol.ProviderObservedCompletionOperation or PersonalCloudK0Protocol.SourceUnlinkOperation;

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
