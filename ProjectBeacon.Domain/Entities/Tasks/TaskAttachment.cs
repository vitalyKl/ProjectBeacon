namespace ProjectBeacon.Domain.Entities.Tasks;

using ProjectBeacon.Domain.Common;

/// <summary>File uploaded by a user or agent and attached to a task.</summary>
public sealed class TaskAttachment : Entity, IProjectScoped
{
    public TaskAttachment() { }

    public Guid ProjectId { get; private set; }
    public Guid TaskId { get; private set; }
    public string FileName { get; private set; } = string.Empty;
    public string ContentType { get; private set; } = "application/octet-stream";
    public long Length { get; private set; }
    public string StorageKey { get; private set; } = string.Empty;
    public string CreatedByType { get; private set; } = "Human";
    public Guid? CreatedById { get; private set; }
    public DateTime CreatedAt { get; private set; }
    public DateTime? DeletedAtUtc { get; private set; }
    public string? DeletedByType { get; private set; }
    public Guid? DeletedById { get; private set; }

    public bool IsDeleted => DeletedAtUtc.HasValue;

    public void MarkDeleted(DateTime deletedAtUtc, string deletedByType, Guid? deletedById)
    {
        if (deletedAtUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("Attachment deletion time must be UTC.", nameof(deletedAtUtc));
        ArgumentException.ThrowIfNullOrWhiteSpace(deletedByType);
        if (deletedByType.Length > 24)
            throw new ArgumentException("Attachment deletion actor type is too long.", nameof(deletedByType));
        if (IsDeleted)
            throw new InvalidOperationException("Attachment is already deleted.");

        DeletedAtUtc = deletedAtUtc;
        DeletedByType = deletedByType;
        DeletedById = deletedById;
    }

    public void Restore()
    {
        if (!IsDeleted)
            throw new InvalidOperationException("Attachment is not deleted.");

        DeletedAtUtc = null;
        DeletedByType = null;
        DeletedById = null;
    }

    public static TaskAttachment Create(
        Guid projectId, Guid taskId, string fileName, string contentType,
        long length, string storageKey, string createdByType, Guid? createdById)
    {
        var item = Entity.New<TaskAttachment>();
        item.ProjectId = projectId;
        item.TaskId = taskId;
        item.FileName = fileName;
        item.ContentType = contentType;
        item.Length = length;
        item.StorageKey = storageKey;
        item.CreatedByType = createdByType;
        item.CreatedById = createdById;
        item.CreatedAt = DateTime.UtcNow;
        return item;
    }
}
