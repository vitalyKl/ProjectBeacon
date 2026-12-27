namespace ProjectBeacon.Domain.Entities.Agents;

using ProjectBeacon.Domain.Common;
using ProjectBeacon.Domain.Enums;

/// <summary>
/// A user's model provider connection. User-owned, not tenant-scoped.
/// <see cref="ApiKeyCipher"/> is stored as supplied; this type does not hash or encrypt it.
/// One logical provider may have several connections; identity is the row id and the display
/// <see cref="Name"/> is unique per user (TZ multi-provider §4.1).
/// </summary>
public class AgentProviderConnection : Entity
{
    public AgentProviderConnection() { }

    public Guid UserId { get; private set; }
    public string ProviderId { get; private set; } = string.Empty;
    public string ModelId { get; private set; } = string.Empty;
    public string BaseUrl { get; private set; } = string.Empty;
    public string ApiKeyCipher { get; private set; } = string.Empty;
    public string Name { get; private set; } = string.Empty;
    public ModelProtocol Protocol { get; private set; } = ModelProtocol.OpenAiCompatible;
    public ExecutionLocation ExecutionLocation { get; private set; } = ExecutionLocation.Remote;
    public Guid? WorkstationId { get; private set; }
    public bool Enabled { get; private set; } = true;
    public DateTime UpdatedAt { get; private set; }

    /// <summary>
    /// Creates a connection for <paramref name="userId"/>. <paramref name="providerId"/> is trimmed and lowercased; a null cipher is stored as empty.
    /// A null/blank <paramref name="name"/> falls back to the provider id so legacy single-connection rows keep a stable display name.
    /// </summary>
    public static AgentProviderConnection Create(
        Guid userId,
        string providerId,
        string modelId,
        string? baseUrl,
        string? apiKeyCipher,
        string? name = null,
        ModelProtocol protocol = ModelProtocol.OpenAiCompatible,
        ExecutionLocation executionLocation = ExecutionLocation.Remote,
        Guid? workstationId = null,
        bool enabled = true)
    {
        var row = Entity.New<AgentProviderConnection>();
        row.UserId = userId;
        row.ProviderId = providerId.Trim().ToLowerInvariant();
        row.ModelId = modelId.Trim();
        row.BaseUrl = baseUrl?.Trim() ?? string.Empty;
        row.ApiKeyCipher = apiKeyCipher ?? string.Empty;
        var trimmedName = name?.Trim();
        row.Name = string.IsNullOrEmpty(trimmedName) ? row.ProviderId : trimmedName;
        row.Protocol = protocol;
        row.ExecutionLocation = executionLocation;
        row.WorkstationId = workstationId;
        row.Enabled = enabled;
        row.UpdatedAt = DateTime.UtcNow;
        return row;
    }

    /// <summary>
    /// Replaces the model and base URL. A null <paramref name="apiKeyCipher"/> leaves the stored cipher unchanged.
    /// Null identity fields keep their stored value; a blank name keeps the stored name; the provider key is immutable.
    /// </summary>
    public void Update(
        string modelId,
        string? baseUrl,
        string? apiKeyCipher,
        string? name = null,
        ModelProtocol? protocol = null,
        ExecutionLocation? executionLocation = null,
        Guid? workstationId = null,
        bool? enabled = null)
    {
        ModelId = modelId.Trim();
        BaseUrl = baseUrl?.Trim() ?? string.Empty;
        if (apiKeyCipher is not null)
            ApiKeyCipher = apiKeyCipher;
        var trimmedName = name?.Trim();
        if (!string.IsNullOrEmpty(trimmedName))
            Name = trimmedName;
        if (protocol is { } nextProtocol)
            Protocol = nextProtocol;
        if (executionLocation is { } nextLocation)
            ExecutionLocation = nextLocation;
        if (workstationId is { } nextWorkstation)
            WorkstationId = nextWorkstation;
        if (enabled is { } nextEnabled)
            Enabled = nextEnabled;
        UpdatedAt = DateTime.UtcNow;
    }

    /// <summary>Replaces the stored ciphertext only (key re-encryption); does not touch <see cref="UpdatedAt"/>.</summary>
    public void UpdateApiKeyCipher(string cipher) => ApiKeyCipher = cipher ?? string.Empty;
}