using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace IVDoc.Application;

public sealed class ProjectRagService(
    IProjectRagStore store,
    IEmbeddingService embeddings,
    IRagAnswerGenerator answerGenerator,
    IClock clock)
{
    private const int TopK = 10;
    private const int TargetChunkCharacters = 4200;
    private const int OverlapCharacters = 800;
    private const double LowConfidenceThreshold = 0.28;
    private const string LowConfidenceAnswer = """
        English:
        I couldn't find enough information inside the project documents.

        العربية:
        لم أتمكن من العثور على معلومات كافية داخل مستندات المشروع.
        """;
    private const string NotFoundAnswer = """
        English:
        I couldn't find that information in the uploaded project documents.

        العربية:
        لم أتمكن من العثور على هذه المعلومات في مستندات المشروع المرفوعة.
        """;
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);
    private readonly ConcurrentDictionary<string, ProjectChatResponse> _queryCache = new(StringComparer.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<ProjectSourceResponse>> ListSourcesAsync(string projectId, AuthenticatedCaller caller, CancellationToken cancellationToken)
    {
        ValidateProjectAccess(projectId, caller);
        await EnsureProjectIndexedAsync(projectId, caller.UserId, caller.AccessToken, cancellationToken);
        var files = await store.ListFilesAsync(projectId, caller.UserId, cancellationToken);
        return files
            .OrderByDescending(file => file.CreatedAt)
            .Select(file => new ProjectSourceResponse(
                file.Id,
                file.FileName,
                file.MimeType,
                file.FileSize,
                file.Status,
                file.ChunkCount,
                file.Error,
                file.CreatedAt))
            .ToArray();
    }

    public async Task<ProjectChatResponse> ChatAsync(string projectId, ProjectChatRequest request, AuthenticatedCaller caller, CancellationToken cancellationToken)
    {
        ValidateProjectAccess(projectId, caller);
        var question = CleanText(request.Message);
        if (string.IsNullOrWhiteSpace(question))
        {
            throw new ArgumentException("Message is required.", nameof(request));
        }

        await EnsureProjectIndexedAsync(projectId, caller.UserId, caller.AccessToken, cancellationToken);
        var session = await store.GetOrCreateChatSessionAsync(projectId, caller.UserId, request.SessionId, cancellationToken);
        var cacheKey = $"{projectId}:{caller.UserId}:{session.Id}:{question}";
        if (_queryCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        var history = await store.GetChatMessagesAsync(projectId, caller.UserId, session.Id, 12, cancellationToken);
        var questionEmbedding = await embeddings.EmbedAsync(question, cancellationToken);
        var chunks = await store.SearchChunksAsync(projectId, caller.UserId, questionEmbedding, TopK, cancellationToken);
        var confidence = chunks.Count == 0 ? 0 : chunks.Max(chunk => chunk.ConfidenceScore);
        var sources = ToSources(chunks);

        string answer;
        if (chunks.Count == 0 || (confidence < LowConfidenceThreshold && !CanAnswerFromRetrievedChunks(question, chunks)))
        {
            answer = LowConfidenceAnswer;
        }
        else
        {
            answer = await answerGenerator.GenerateAnswerAsync(question, history, chunks, cancellationToken);
            if (string.IsNullOrWhiteSpace(answer))
            {
                answer = NotFoundAnswer;
            }
        }

        var now = clock.UtcNow;
        await store.AddChatMessagesAsync(projectId, caller.UserId, session.Id, [
            new ChatMessageRecord
            {
                SessionId = session.Id,
                ProjectId = projectId,
                UserId = caller.UserId,
                Role = ChatRole.User,
                Content = question,
                CreatedAt = now,
            },
            new ChatMessageRecord
            {
                SessionId = session.Id,
                ProjectId = projectId,
                UserId = caller.UserId,
                Role = ChatRole.Assistant,
                Content = answer,
                Sources = sources.ToList(),
                ConfidenceScore = confidence,
                CreatedAt = now,
            },
        ], cancellationToken);

        var response = new ProjectChatResponse(session.Id, answer, sources, confidence, now);
        _queryCache[cacheKey] = response;
        return response;
    }

    public async Task<IReadOnlyList<ProjectChatMessageResponse>> GetHistoryAsync(string projectId, string? sessionId, AuthenticatedCaller caller, CancellationToken cancellationToken)
    {
        ValidateProjectAccess(projectId, caller);
        var messages = await store.GetChatMessagesAsync(projectId, caller.UserId, sessionId, 100, cancellationToken);
        return messages
            .OrderBy(message => message.CreatedAt)
            .Select(message => new ProjectChatMessageResponse(
                message.Id,
                message.SessionId,
                message.Role,
                message.Content,
                message.Sources,
                message.ConfidenceScore,
                message.CreatedAt))
            .ToArray();
    }

    internal static string CleanText(string text)
        => Whitespace.Replace(text.Trim(), " ");

    private async Task EnsureProjectIndexedAsync(string projectId, string userId, string? accessToken, CancellationToken cancellationToken)
    {
        var sources = await store.ListSourceDocumentsAsync(projectId, userId, accessToken, cancellationToken);
        if (sources.Count == 0)
        {
            return;
        }

        var indexed = (await store.ListFilesAsync(projectId, userId, cancellationToken))
            .ToDictionary(file => file.Id, StringComparer.OrdinalIgnoreCase);

        foreach (var source in sources)
        {
            if (string.IsNullOrWhiteSpace(source.RawText) && source.Pages.All(page => string.IsNullOrWhiteSpace(page.Text)))
            {
                continue;
            }

            if (indexed.TryGetValue(source.Id, out var existing) &&
                existing.Status == RagFileStatus.Ready &&
                existing.UpdatedAt >= source.UpdatedAt &&
                existing.ChunkCount > 0)
            {
                continue;
            }

            await IndexSourceDocumentAsync(source, cancellationToken);
        }
    }

    private async Task IndexSourceDocumentAsync(ProjectDocumentSourceRecord source, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var file = new RagFileRecord
        {
            Id = source.Id,
            ProjectId = source.ProjectId,
            UserId = source.UserId,
            FileName = source.FileName,
            MimeType = source.MimeType,
            FileSize = source.FileSize,
            StoragePath = $"project_documents:{source.Id}",
            Status = RagFileStatus.Processing,
            CreatedAt = source.CreatedAt,
            UpdatedAt = now,
        };
        await store.UpsertFileAsync(file, cancellationToken);

        try
        {
            var chunks = CreateChunks(source, now).ToList();
            if (chunks.Count == 0)
            {
                await store.UpdateFileStatusAsync(source.ProjectId, source.Id, source.UserId, RagFileStatus.Failed, "No OCR text is available for this document.", cancellationToken);
                return;
            }

            var vectors = await embeddings.EmbedBatchAsync(chunks.Select(chunk => chunk.ChunkText).ToArray(), cancellationToken);
            for (var i = 0; i < chunks.Count; i++)
            {
                chunks[i] = chunks[i].WithEmbedding(vectors[i]);
            }

            await store.ReplaceChunksAsync(source.ProjectId, source.Id, source.UserId, chunks, cancellationToken);
            await store.UpdateFileStatusAsync(source.ProjectId, source.Id, source.UserId, RagFileStatus.Ready, null, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await store.UpdateFileStatusAsync(source.ProjectId, source.Id, source.UserId, RagFileStatus.Failed, ex.Message, cancellationToken);
        }
    }

    private static IReadOnlyList<DocumentChunkRecord> CreateChunks(ProjectDocumentSourceRecord source, DateTimeOffset now)
    {
        var pages = source.Pages.Count > 0
            ? source.Pages
            : [new PageTextRecord(null, source.RawText ?? "")];

        var chunks = new List<DocumentChunkRecord>();
        foreach (var page in pages)
        {
            var text = CleanText(page.Text);
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            var offset = 0;
            var ordinal = 0;
            while (offset < text.Length)
            {
                var remaining = text.Length - offset;
                var length = Math.Min(TargetChunkCharacters, remaining);
                var end = FindBoundary(text, offset, length);
                var chunkText = text[offset..end].Trim();
                if (chunkText.Length > 0)
                {
                    chunks.Add(new DocumentChunkRecord
                    {
                        ProjectId = source.ProjectId,
                        FileId = source.Id,
                        UserId = source.UserId,
                        FileName = source.FileName,
                        ChunkText = chunkText,
                        PageNumber = page.PageNumber,
                        Metadata = new Dictionary<string, object?>
                        {
                            ["source"] = "project_documents.raw_text",
                            ["chunkOrdinal"] = ordinal,
                            ["sourceLength"] = chunkText.Length,
                        },
                        CreatedAt = now,
                    });
                }

                if (end >= text.Length)
                {
                    break;
                }

                offset = Math.Max(end - OverlapCharacters, offset + 1);
                ordinal++;
            }
        }

        return chunks;
    }

    private static int FindBoundary(string text, int offset, int length)
    {
        var max = Math.Min(text.Length, offset + length);
        if (max >= text.Length)
        {
            return text.Length;
        }

        for (var i = max; i > offset + length / 2; i--)
        {
            if (text[i - 1] is '.' or '!' or '?' or '\n')
            {
                return i;
            }
        }

        for (var i = max; i > offset + length / 2; i--)
        {
            if (char.IsWhiteSpace(text[i - 1]))
            {
                return i;
            }
        }

        return max;
    }

    private static IReadOnlyList<ProjectChatSource> ToSources(IReadOnlyList<DocumentChunkRecord> chunks)
        => chunks
            .GroupBy(chunk => new { chunk.FileId, chunk.FileName, chunk.PageNumber })
            .Select(group => new ProjectChatSource(
                group.Key.FileId,
                group.Key.FileName,
                group.Key.PageNumber,
                Math.Round(group.Max(chunk => chunk.ConfidenceScore), 4)))
            .OrderByDescending(source => source.ConfidenceScore)
            .Take(5)
            .ToArray();

    private static bool CanAnswerFromRetrievedChunks(string question, IReadOnlyList<DocumentChunkRecord> chunks)
        => IsProjectReviewQuestion(question) || HasKeywordOverlap(question, chunks);

    private static bool IsProjectReviewQuestion(string question)
    {
        if (string.IsNullOrWhiteSpace(question))
        {
            return false;
        }

        var normalized = question.ToLowerInvariant();
        var reviewTerms = new[]
        {
            "summarize",
            "summary",
            "overview",
            "key",
            "important",
            "names",
            "dates",
            "amounts",
            "mentioned",
            "extract",
            "list",
            "fields",
            "details",
            "what information",
            "missing",
            "unclear",
        };

        return reviewTerms.Any(term => normalized.Contains(term, StringComparison.Ordinal));
    }

    private static bool HasKeywordOverlap(string question, IReadOnlyList<DocumentChunkRecord> chunks)
    {
        var queryTerms = ExtractLookupTerms(question);
        if (queryTerms.Count == 0)
        {
            return false;
        }

        return chunks.Any(chunk =>
        {
            var text = NormalizeLookupText($"{chunk.FileName} {chunk.ChunkText}");
            return queryTerms.Any(term => text.Contains(term, StringComparison.Ordinal));
        });
    }

    private static IReadOnlyList<string> ExtractLookupTerms(string question)
    {
        var stopWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "the",
            "and",
            "from",
            "what",
            "when",
            "where",
            "which",
            "tell",
            "about",
            "give",
            "show",
            "find",
            "date",
            "page",
            "document",
            "documents",
            "pdf",
        };

        return Regex.Matches(NormalizeLookupText(question), @"[\p{L}\p{N}]+")
            .Select(match => match.Value)
            .Where(term => term.Length >= 3 && !stopWords.Contains(term))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .ToArray();
    }

    private static string NormalizeLookupText(string text)
        => text.ToLowerInvariant()
            .Replace("licence", "license", StringComparison.Ordinal)
            .Replace("licensing", "license", StringComparison.Ordinal)
            .Replace("licensed", "license", StringComparison.Ordinal);

    private static void ValidateProjectAccess(string projectId, AuthenticatedCaller caller)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            throw new ArgumentException("ProjectId is required.", nameof(projectId));
        }

        if (!string.IsNullOrWhiteSpace(caller.ProjectId) &&
            !string.Equals(caller.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException("API key cannot access this project.");
        }
    }
}

file static class DocumentChunkRecordExtensions
{
    public static DocumentChunkRecord WithEmbedding(this DocumentChunkRecord record, float[] embedding)
        => new()
        {
            Id = record.Id,
            ProjectId = record.ProjectId,
            FileId = record.FileId,
            UserId = record.UserId,
            FileName = record.FileName,
            ChunkText = record.ChunkText,
            Embedding = embedding,
            PageNumber = record.PageNumber,
            Metadata = record.Metadata,
            ConfidenceScore = record.ConfidenceScore,
            CreatedAt = record.CreatedAt,
        };
}
