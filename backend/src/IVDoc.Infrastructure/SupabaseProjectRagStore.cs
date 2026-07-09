using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using IVDoc.Application;
using Microsoft.Extensions.Configuration;

namespace IVDoc.Infrastructure;

public sealed class SupabaseProjectRagStore(
    InMemoryPlatformStore inner,
    IConfiguration configuration) : IProjectRagStore
{
    private readonly HttpClient _httpClient = new();
    private readonly string? _supabaseUrl = configuration["SUPABASE_URL"] ?? configuration["VITE_SUPABASE_URL"];
    private readonly string? _publishableKey = configuration["SUPABASE_PUBLISHABLE_KEY"] ?? configuration["VITE_SUPABASE_PUBLISHABLE_KEY"];

    public Task<RagFileRecord> CreateFileAsync(RagFileRecord file, CancellationToken cancellationToken)
        => inner.CreateFileAsync(file, cancellationToken);

    public Task<RagFileRecord> UpsertFileAsync(RagFileRecord file, CancellationToken cancellationToken)
        => inner.UpsertFileAsync(file, cancellationToken);

    public Task<RagFileRecord?> GetFileAsync(string projectId, string fileId, string userId, CancellationToken cancellationToken)
        => inner.GetFileAsync(projectId, fileId, userId, cancellationToken);

    public Task<IReadOnlyList<RagFileRecord>> ListFilesAsync(string projectId, string userId, CancellationToken cancellationToken)
        => inner.ListFilesAsync(projectId, userId, cancellationToken);

    public async Task<IReadOnlyList<ProjectDocumentSourceRecord>> ListSourceDocumentsAsync(
        string projectId,
        string userId,
        string? accessToken,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_supabaseUrl) ||
            string.IsNullOrWhiteSpace(_publishableKey) ||
            string.IsNullOrWhiteSpace(accessToken))
        {
            return await inner.ListSourceDocumentsAsync(projectId, userId, accessToken, cancellationToken);
        }

        var url = $"{_supabaseUrl.TrimEnd('/')}/rest/v1/project_documents" +
                  "?select=id,project_id,user_id,file_name,mime_type,file_size,raw_text,created_at,updated_at" +
                  $"&project_id=eq.{Uri.EscapeDataString(projectId)}" +
                  $"&user_id=eq.{Uri.EscapeDataString(userId)}" +
                  "&raw_text=not.is.null";

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.TryAddWithoutValidation("apikey", _publishableKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Supabase project document lookup failed with status {(int)response.StatusCode}: {body}");
        }

        var rows = JsonSerializer.Deserialize<List<ProjectDocumentRow>>(body, JsonOptions) ?? [];
        return rows
            .Where(row => !string.IsNullOrWhiteSpace(row.RawText))
            .Select(row => new ProjectDocumentSourceRecord
            {
                Id = row.Id ?? "",
                ProjectId = row.ProjectId ?? projectId,
                UserId = row.UserId ?? userId,
                FileName = row.FileName ?? "document",
                MimeType = row.MimeType,
                FileSize = row.FileSize ?? 0,
                RawText = row.RawText,
                Pages = [new PageTextRecord(null, row.RawText ?? "")],
                CreatedAt = ParseDate(row.CreatedAt),
                UpdatedAt = ParseDate(row.UpdatedAt),
            })
            .ToArray();
    }

    public Task UpdateFileStatusAsync(string projectId, string fileId, string userId, string status, string? error, CancellationToken cancellationToken)
        => inner.UpdateFileStatusAsync(projectId, fileId, userId, status, error, cancellationToken);

    public Task ReplaceChunksAsync(string projectId, string fileId, string userId, IReadOnlyList<DocumentChunkRecord> chunks, CancellationToken cancellationToken)
        => inner.ReplaceChunksAsync(projectId, fileId, userId, chunks, cancellationToken);

    public Task<IReadOnlyList<DocumentChunkRecord>> SearchChunksAsync(string projectId, string userId, float[] embedding, int limit, CancellationToken cancellationToken)
        => inner.SearchChunksAsync(projectId, userId, embedding, limit, cancellationToken);

    public Task<ChatSessionRecord> GetOrCreateChatSessionAsync(string projectId, string userId, string? sessionId, CancellationToken cancellationToken)
        => inner.GetOrCreateChatSessionAsync(projectId, userId, sessionId, cancellationToken);

    public Task<IReadOnlyList<ChatMessageRecord>> GetChatMessagesAsync(string projectId, string userId, string? sessionId, int limit, CancellationToken cancellationToken)
        => inner.GetChatMessagesAsync(projectId, userId, sessionId, limit, cancellationToken);

    public Task AddChatMessagesAsync(string projectId, string userId, string sessionId, IReadOnlyList<ChatMessageRecord> messages, CancellationToken cancellationToken)
        => inner.AddChatMessagesAsync(projectId, userId, sessionId, messages, cancellationToken);

    private static DateTimeOffset ParseDate(string? value)
        => DateTimeOffset.TryParse(value, out var parsed) ? parsed : DateTimeOffset.UtcNow;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private sealed record ProjectDocumentRow
    {
        public string? Id { get; init; }
        [JsonPropertyName("project_id")]
        public string? ProjectId { get; init; }
        [JsonPropertyName("user_id")]
        public string? UserId { get; init; }
        [JsonPropertyName("file_name")]
        public string? FileName { get; init; }
        [JsonPropertyName("mime_type")]
        public string? MimeType { get; init; }
        [JsonPropertyName("file_size")]
        public long? FileSize { get; init; }
        [JsonPropertyName("raw_text")]
        public string? RawText { get; init; }
        [JsonPropertyName("created_at")]
        public string? CreatedAt { get; init; }
        [JsonPropertyName("updated_at")]
        public string? UpdatedAt { get; init; }
    }
}
