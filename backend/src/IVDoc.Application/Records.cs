using IVDoc.Domain;

namespace IVDoc.Application;

public sealed record ProcessingEvent
{
    public long Sequence { get; init; }
    public string JobId { get; init; } = "";
    public string Step { get; init; } = "";
    public string? Message { get; init; }
    public object? Payload { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}

public sealed class JobRecord
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string SessionId { get; init; } = Guid.NewGuid().ToString("N");
    public string? ProjectId { get; init; }
    public string UserId { get; init; } = "";
    public string Status { get; set; } = JobStatus.Queued;
    public string CurrentStep { get; set; } = "queued";
    public int Progress { get; set; }
    public string? Error { get; set; }
    public ProcessingInput Input { get; init; } = new();
    public ProcessedDocument? Result { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class ProjectRecord
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string UserId { get; init; } = "";
    public string Name { get; set; } = "IV Doc Project";
    public string? Description { get; set; }
    public string? WebhookUrl { get; set; }
    public string? WebhookSecret { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class SessionRecord
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string? ProjectId { get; init; }
    public string UserId { get; init; } = "";
    public string Name { get; init; } = "IV Doc Package";
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; set; }
    public List<ProcessedDocument> Documents { get; init; } = [];
    public PackageValidation PackageValidation { get; set; } = new([], Decision.AutoApprove, "");
    public IReadOnlyList<ValidationCheck> Tier3Validation { get; set; } = [];
    public string PackageDecision { get; set; } = Decision.AutoApprove;
    public string PackageDecisionReason { get; set; } = "";
}

public sealed class ApiKeyRecord
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string ProjectId { get; init; } = "";
    public string UserId { get; init; } = "";
    public string Prefix { get; init; } = "";
    public string SecretHash { get; init; } = "";
    public string Name { get; init; } = "API key";
    public HashSet<string> Scopes { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public int RateLimitPerMinute { get; init; } = 60;
    public DateTimeOffset? ExpiresAt { get; init; }
    public DateTimeOffset? LastUsedAt { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? RevokedAt { get; set; }
    public bool Active => RevokedAt is null && (ExpiresAt is null || ExpiresAt > DateTimeOffset.UtcNow);
}

public static class RagFileStatus
{
    public const string Processing = "processing";
    public const string Ready = "ready";
    public const string Failed = "failed";
}

public static class ChatRole
{
    public const string User = "user";
    public const string Assistant = "assistant";
}

public sealed class RagFileRecord
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string ProjectId { get; init; } = "";
    public string UserId { get; init; } = "";
    public string FileName { get; init; } = "";
    public string? MimeType { get; init; }
    public long FileSize { get; init; }
    public string StoragePath { get; init; } = "";
    public string Status { get; set; } = RagFileStatus.Processing;
    public int ChunkCount { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class DocumentChunkRecord
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string ProjectId { get; init; } = "";
    public string FileId { get; init; } = "";
    public string UserId { get; init; } = "";
    public string FileName { get; init; } = "";
    public string ChunkText { get; init; } = "";
    public float[] Embedding { get; init; } = [];
    public int? PageNumber { get; init; }
    public Dictionary<string, object?> Metadata { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public double ConfidenceScore { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}

public sealed class ChatSessionRecord
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string ProjectId { get; init; } = "";
    public string UserId { get; init; } = "";
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class ChatMessageRecord
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string SessionId { get; init; } = "";
    public string ProjectId { get; init; } = "";
    public string UserId { get; init; } = "";
    public string Role { get; init; } = ChatRole.User;
    public string Content { get; init; } = "";
    public List<ProjectChatSource> Sources { get; init; } = [];
    public double? ConfidenceScore { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}

public sealed class ProjectDocumentSourceRecord
{
    public string Id { get; init; } = "";
    public string ProjectId { get; init; } = "";
    public string UserId { get; init; } = "";
    public string FileName { get; init; } = "";
    public string? MimeType { get; init; }
    public long FileSize { get; init; }
    public string? RawText { get; init; }
    public IReadOnlyList<PageTextRecord> Pages { get; init; } = [];
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
}

public sealed record PageTextRecord(int? PageNumber, string Text);
