using System.Collections.Concurrent;
using IVDoc.Application;
using IVDoc.Domain;

namespace IVDoc.Infrastructure;

public sealed class InMemoryPlatformStore :
    IProcessingJobStore,
    ISessionStore,
    IProjectStore,
    IApiKeyStore,
    IProjectRagStore
{
    private readonly ConcurrentDictionary<string, JobRecord> _jobs = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, List<ProcessingEvent>> _events = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SessionRecord> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ProcessedDocument> _documents = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ProjectRecord> _projects = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ApiKeyRecord> _apiKeysById = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _apiKeyIdsByPrefix = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, RagFileRecord> _ragFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, List<DocumentChunkRecord>> _ragChunksByFile = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ChatSessionRecord> _chatSessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, List<ChatMessageRecord>> _chatMessagesBySession = new(StringComparer.OrdinalIgnoreCase);

    public Task<JobRecord> CreateJobAsync(JobRecord job, CancellationToken cancellationToken)
    {
        _jobs[job.Id] = job;
        _events.TryAdd(job.Id, []);
        return Task.FromResult(job);
    }

    public Task<JobRecord?> GetJobAsync(string jobId, CancellationToken cancellationToken)
        => Task.FromResult(_jobs.TryGetValue(jobId, out var job) ? job : null);

    public Task<JobRecord?> GetJobByIdempotencyKeyAsync(string userId, string idempotencyKey, CancellationToken cancellationToken)
    {
        var job = _jobs.Values.FirstOrDefault(candidate =>
            candidate.UserId == userId &&
            string.Equals(candidate.Input.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));
        return Task.FromResult(job);
    }

    public Task UpdateJobAsync(JobRecord job, CancellationToken cancellationToken)
    {
        _jobs[job.Id] = job;
        if (job.Result is not null)
        {
            _documents[job.Result.Id] = job.Result;
        }

        return Task.CompletedTask;
    }

    public Task AddEventAsync(ProcessingEvent processingEvent, CancellationToken cancellationToken)
    {
        var list = _events.GetOrAdd(processingEvent.JobId, _ => []);
        lock (list)
        {
            list.Add(processingEvent with { Sequence = list.Count == 0 ? 1 : list[^1].Sequence + 1 });
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ProcessingEvent>> GetEventsAsync(string jobId, long afterSequence, CancellationToken cancellationToken)
    {
        if (!_events.TryGetValue(jobId, out var list))
        {
            return Task.FromResult<IReadOnlyList<ProcessingEvent>>([]);
        }

        lock (list)
        {
            return Task.FromResult<IReadOnlyList<ProcessingEvent>>(list.Where(e => e.Sequence > afterSequence).ToArray());
        }
    }

    public Task<SessionRecord> SaveSessionAsync(SessionRecord session, CancellationToken cancellationToken)
    {
        _sessions[session.Id] = session;
        foreach (var document in session.Documents)
        {
            _documents[document.Id] = document;
        }

        return Task.FromResult(session);
    }

    public Task<SessionRecord?> GetSessionAsync(string sessionId, string userId, CancellationToken cancellationToken)
    {
        if (!_sessions.TryGetValue(sessionId, out var session) || session.UserId != userId)
        {
            return Task.FromResult<SessionRecord?>(null);
        }

        return Task.FromResult<SessionRecord?>(session);
    }

    public Task<ProcessedDocument?> GetDocumentAsync(string documentId, string userId, CancellationToken cancellationToken)
    {
        if (!_documents.TryGetValue(documentId, out var document))
        {
            return Task.FromResult<ProcessedDocument?>(null);
        }

        var owned = _jobs.Values.Any(job => job.UserId == userId && job.Result?.Id == documentId) ||
                    _sessions.Values.Any(session => session.UserId == userId && session.Documents.Any(doc => doc.Id == documentId));
        return Task.FromResult(owned ? document : null);
    }

    public Task SaveDocumentAsync(ProcessedDocument document, string userId, string? sessionId, CancellationToken cancellationToken)
    {
        _documents[document.Id] = document;
        if (!string.IsNullOrWhiteSpace(sessionId) && _sessions.TryGetValue(sessionId, out var session) && session.UserId == userId)
        {
            var index = session.Documents.FindIndex(doc => doc.Id == document.Id);
            if (index >= 0)
            {
                session.Documents[index] = document;
            }
            else
            {
                session.Documents.Add(document);
            }
        }

        return Task.CompletedTask;
    }

    public Task<ProjectRecord> GetOrCreateProjectAsync(string userId, string? projectId, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(projectId) &&
            _projects.TryGetValue(projectId, out var project) &&
            project.UserId == userId)
        {
            return Task.FromResult(project);
        }

        var existing = _projects.Values.FirstOrDefault(p => p.UserId == userId);
        if (existing is not null)
        {
            return Task.FromResult(existing);
        }

        var now = DateTimeOffset.UtcNow;
        var created = new ProjectRecord
        {
            Id = string.IsNullOrWhiteSpace(projectId) ? Guid.NewGuid().ToString("N") : projectId!,
            UserId = userId,
            CreatedAt = now,
            UpdatedAt = now,
        };
        _projects[created.Id] = created;
        return Task.FromResult(created);
    }

    public Task<ProjectRecord?> GetProjectAsync(string projectId, string userId, CancellationToken cancellationToken)
    {
        if (!_projects.TryGetValue(projectId, out var project) || project.UserId != userId)
        {
            return Task.FromResult<ProjectRecord?>(null);
        }

        return Task.FromResult<ProjectRecord?>(project);
    }

    public Task<ProjectRecord> UpsertProjectAsync(ProjectRecord project, CancellationToken cancellationToken)
    {
        _projects[project.Id] = project;
        return Task.FromResult(project);
    }

    public Task<ApiKeyRecord> CreateKeyAsync(ApiKeyRecord record, CancellationToken cancellationToken)
    {
        _apiKeysById[record.Id] = record;
        _apiKeyIdsByPrefix[record.Prefix] = record.Id;
        return Task.FromResult(record);
    }

    public Task<ApiKeyRecord?> FindByPrefixAsync(string prefix, CancellationToken cancellationToken)
    {
        if (!_apiKeyIdsByPrefix.TryGetValue(prefix, out var id) ||
            !_apiKeysById.TryGetValue(id, out var record))
        {
            return Task.FromResult<ApiKeyRecord?>(null);
        }

        return Task.FromResult<ApiKeyRecord?>(record);
    }

    public Task MarkUsedAsync(string keyId, DateTimeOffset usedAt, CancellationToken cancellationToken)
    {
        if (_apiKeysById.TryGetValue(keyId, out var record))
        {
            record.LastUsedAt = usedAt;
        }

        return Task.CompletedTask;
    }

    public Task<bool> RevokeAsync(string keyId, string userId, CancellationToken cancellationToken)
    {
        if (!_apiKeysById.TryGetValue(keyId, out var record) || record.UserId != userId)
        {
            return Task.FromResult(false);
        }

        record.RevokedAt = DateTimeOffset.UtcNow;
        return Task.FromResult(true);
    }

    public Task<RagFileRecord> CreateFileAsync(RagFileRecord file, CancellationToken cancellationToken)
    {
        _ragFiles[file.Id] = file;
        return Task.FromResult(file);
    }

    public Task<RagFileRecord> UpsertFileAsync(RagFileRecord file, CancellationToken cancellationToken)
    {
        _ragFiles[file.Id] = file;
        return Task.FromResult(file);
    }

    public Task<RagFileRecord?> GetFileAsync(string projectId, string fileId, string userId, CancellationToken cancellationToken)
    {
        if (!_ragFiles.TryGetValue(fileId, out var file) ||
            !Owns(file.ProjectId, file.UserId, projectId, userId))
        {
            return Task.FromResult<RagFileRecord?>(null);
        }

        return Task.FromResult<RagFileRecord?>(file);
    }

    public Task<IReadOnlyList<RagFileRecord>> ListFilesAsync(string projectId, string userId, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<RagFileRecord>>(
            _ragFiles.Values
                .Where(file => Owns(file.ProjectId, file.UserId, projectId, userId))
                .OrderByDescending(file => file.CreatedAt)
                .ToArray());

    public Task<IReadOnlyList<ProjectDocumentSourceRecord>> ListSourceDocumentsAsync(string projectId, string userId, string? accessToken, CancellationToken cancellationToken)
    {
        var documents = _jobs.Values
            .Where(job => job.UserId == userId &&
                          string.Equals(job.ProjectId, projectId, StringComparison.OrdinalIgnoreCase) &&
                          job.Result is not null)
            .Select(job => new ProjectDocumentSourceRecord
            {
                Id = job.Result!.Id,
                ProjectId = projectId,
                UserId = userId,
                FileName = job.Result.FileName,
                MimeType = job.Result.MimeType,
                FileSize = job.Result.FileSize ?? 0,
                RawText = job.Result.RawText,
                Pages = BuildPageText(job.Result),
                CreatedAt = job.CreatedAt,
                UpdatedAt = job.UpdatedAt,
            })
            .ToArray();

        return Task.FromResult<IReadOnlyList<ProjectDocumentSourceRecord>>(documents);
    }

    public Task UpdateFileStatusAsync(string projectId, string fileId, string userId, string status, string? error, CancellationToken cancellationToken)
    {
        if (_ragFiles.TryGetValue(fileId, out var file) && Owns(file.ProjectId, file.UserId, projectId, userId))
        {
            file.Status = status;
            file.Error = error;
            file.UpdatedAt = DateTimeOffset.UtcNow;
            if (_ragChunksByFile.TryGetValue(fileId, out var chunks))
            {
                file.ChunkCount = chunks.Count;
            }
        }

        return Task.CompletedTask;
    }

    public Task ReplaceChunksAsync(string projectId, string fileId, string userId, IReadOnlyList<DocumentChunkRecord> chunks, CancellationToken cancellationToken)
    {
        if (!_ragFiles.TryGetValue(fileId, out var file) || !Owns(file.ProjectId, file.UserId, projectId, userId))
        {
            return Task.CompletedTask;
        }

        _ragChunksByFile[fileId] = chunks.ToList();
        file.ChunkCount = chunks.Count;
        file.UpdatedAt = DateTimeOffset.UtcNow;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<DocumentChunkRecord>> SearchChunksAsync(string projectId, string userId, float[] embedding, int limit, CancellationToken cancellationToken)
    {
        var chunks = _ragChunksByFile.Values
            .SelectMany(chunkList => chunkList)
            .Where(chunk => Owns(chunk.ProjectId, chunk.UserId, projectId, userId))
            .Select(chunk => WithConfidence(chunk, CosineSimilarity(embedding, chunk.Embedding)))
            .Where(chunk => chunk.ConfidenceScore > 0)
            .OrderByDescending(chunk => chunk.ConfidenceScore)
            .Take(limit)
            .ToArray();
        return Task.FromResult<IReadOnlyList<DocumentChunkRecord>>(chunks);
    }

    public Task<ChatSessionRecord> GetOrCreateChatSessionAsync(string projectId, string userId, string? sessionId, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(sessionId) &&
            _chatSessions.TryGetValue(sessionId, out var existing) &&
            Owns(existing.ProjectId, existing.UserId, projectId, userId))
        {
            return Task.FromResult(existing);
        }

        var now = DateTimeOffset.UtcNow;
        var created = new ChatSessionRecord
        {
            Id = string.IsNullOrWhiteSpace(sessionId) ? Guid.NewGuid().ToString("N") : sessionId!,
            ProjectId = projectId,
            UserId = userId,
            CreatedAt = now,
            UpdatedAt = now,
        };
        _chatSessions[created.Id] = created;
        _chatMessagesBySession.TryAdd(created.Id, []);
        return Task.FromResult(created);
    }

    public Task<IReadOnlyList<ChatMessageRecord>> GetChatMessagesAsync(string projectId, string userId, string? sessionId, int limit, CancellationToken cancellationToken)
    {
        var messages = string.IsNullOrWhiteSpace(sessionId)
            ? _chatMessagesBySession.Values.SelectMany(list => list)
            : _chatMessagesBySession.TryGetValue(sessionId, out var list) ? list : [];

        return Task.FromResult<IReadOnlyList<ChatMessageRecord>>(
            messages
                .Where(message => Owns(message.ProjectId, message.UserId, projectId, userId))
                .OrderByDescending(message => message.CreatedAt)
                .Take(limit)
                .OrderBy(message => message.CreatedAt)
                .ToArray());
    }

    public Task AddChatMessagesAsync(string projectId, string userId, string sessionId, IReadOnlyList<ChatMessageRecord> messages, CancellationToken cancellationToken)
    {
        var list = _chatMessagesBySession.GetOrAdd(sessionId, _ => []);
        lock (list)
        {
            list.AddRange(messages.Where(message => Owns(message.ProjectId, message.UserId, projectId, userId)));
        }

        if (_chatSessions.TryGetValue(sessionId, out var session))
        {
            session.UpdatedAt = DateTimeOffset.UtcNow;
        }

        return Task.CompletedTask;
    }

    private static bool Owns(string candidateProjectId, string candidateUserId, string projectId, string userId)
        => string.Equals(candidateProjectId, projectId, StringComparison.OrdinalIgnoreCase) &&
           string.Equals(candidateUserId, userId, StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<PageTextRecord> BuildPageText(ProcessedDocument document)
    {
        if (string.IsNullOrWhiteSpace(document.RawText))
        {
            return [];
        }

        return [new PageTextRecord(null, document.RawText)];
    }

    private static DocumentChunkRecord WithConfidence(DocumentChunkRecord record, double confidence)
        => new()
        {
            Id = record.Id,
            ProjectId = record.ProjectId,
            FileId = record.FileId,
            UserId = record.UserId,
            FileName = record.FileName,
            ChunkText = record.ChunkText,
            Embedding = record.Embedding,
            PageNumber = record.PageNumber,
            Metadata = record.Metadata,
            ConfidenceScore = Math.Clamp(confidence, 0, 1),
            CreatedAt = record.CreatedAt,
        };

    private static double CosineSimilarity(float[] left, float[] right)
    {
        if (left.Length == 0 || left.Length != right.Length)
        {
            return 0;
        }

        double dot = 0;
        double leftNorm = 0;
        double rightNorm = 0;
        for (var i = 0; i < left.Length; i++)
        {
            dot += left[i] * right[i];
            leftNorm += left[i] * left[i];
            rightNorm += right[i] * right[i];
        }

        return leftNorm <= 0 || rightNorm <= 0 ? 0 : dot / (Math.Sqrt(leftNorm) * Math.Sqrt(rightNorm));
    }
}
