using System.Data;
using System.Globalization;
using System.Text.Json;
using IVDoc.Application;
using Npgsql;

namespace IVDoc.Infrastructure;

public sealed class PostgreSqlRagStore : IProjectRagStore, IAsyncDisposable
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly SemaphoreSlim _schemaLock = new(1, 1);
    private bool _schemaReady;

    public PostgreSqlRagStore(string connectionString)
    {
        _dataSource = NpgsqlDataSource.Create(connectionString);
    }

    public async Task<RagFileRecord> CreateFileAsync(RagFileRecord file, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken);
        const string sql = """
            insert into files (id, project_id, user_id, file_name, mime_type, file_size, storage_path, status, chunk_count, error, created_at, updated_at)
            values (@id, @project_id, @user_id, @file_name, @mime_type, @file_size, @storage_path, @status, @chunk_count, @error, @created_at, @updated_at);
            """;
        await using var cmd = _dataSource.CreateCommand(sql);
        AddFileParameters(cmd, file);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
        return file;
    }

    public async Task<RagFileRecord> UpsertFileAsync(RagFileRecord file, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken);
        const string sql = """
            insert into files (id, project_id, user_id, file_name, mime_type, file_size, storage_path, status, chunk_count, error, created_at, updated_at)
            values (@id, @project_id, @user_id, @file_name, @mime_type, @file_size, @storage_path, @status, @chunk_count, @error, @created_at, @updated_at)
            on conflict (id) do update
            set file_name = excluded.file_name,
                mime_type = excluded.mime_type,
                file_size = excluded.file_size,
                storage_path = excluded.storage_path,
                status = excluded.status,
                error = excluded.error,
                updated_at = excluded.updated_at
            where files.project_id = excluded.project_id and files.user_id = excluded.user_id;
            """;
        await using var cmd = _dataSource.CreateCommand(sql);
        AddFileParameters(cmd, file);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
        return file;
    }

    public async Task<RagFileRecord?> GetFileAsync(string projectId, string fileId, string userId, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken);
        const string sql = "select * from files where id = @id and project_id = @project_id and user_id = @user_id;";
        await using var cmd = _dataSource.CreateCommand(sql);
        cmd.Parameters.AddWithValue("id", fileId);
        cmd.Parameters.AddWithValue("project_id", DbId(projectId));
        cmd.Parameters.AddWithValue("user_id", DbId(userId));
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadFile(reader) : null;
    }

    public async Task<IReadOnlyList<RagFileRecord>> ListFilesAsync(string projectId, string userId, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken);
        const string sql = "select * from files where project_id = @project_id and user_id = @user_id order by created_at desc;";
        await using var cmd = _dataSource.CreateCommand(sql);
        cmd.Parameters.AddWithValue("project_id", DbId(projectId));
        cmd.Parameters.AddWithValue("user_id", DbId(userId));
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        var files = new List<RagFileRecord>();
        while (await reader.ReadAsync(cancellationToken))
        {
            files.Add(ReadFile(reader));
        }

        return files;
    }

    public async Task<IReadOnlyList<ProjectDocumentSourceRecord>> ListSourceDocumentsAsync(string projectId, string userId, string? accessToken, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken);
        const string sql = """
            select id,
                   project_id,
                   user_id,
                   file_name,
                   mime_type,
                   coalesce(file_size, 0) as file_size,
                   raw_text,
                   created_at,
                   updated_at
            from project_documents
            where project_id = @project_id
              and user_id = @user_id
              and raw_text is not null
              and btrim(raw_text) <> ''
            order by updated_at desc;
            """;
        await using var cmd = _dataSource.CreateCommand(sql);
        cmd.Parameters.AddWithValue("project_id", DbId(projectId));
        cmd.Parameters.AddWithValue("user_id", DbId(userId));
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        var documents = new List<ProjectDocumentSourceRecord>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var rawText = reader.IsDBNull(reader.GetOrdinal("raw_text")) ? null : reader.GetString(reader.GetOrdinal("raw_text"));
            documents.Add(new ProjectDocumentSourceRecord
            {
                Id = reader.GetValue(reader.GetOrdinal("id")).ToString() ?? "",
                ProjectId = reader.GetValue(reader.GetOrdinal("project_id")).ToString() ?? "",
                UserId = reader.GetValue(reader.GetOrdinal("user_id")).ToString() ?? "",
                FileName = reader.GetString(reader.GetOrdinal("file_name")),
                MimeType = reader.IsDBNull(reader.GetOrdinal("mime_type")) ? null : reader.GetString(reader.GetOrdinal("mime_type")),
                FileSize = reader.GetInt64(reader.GetOrdinal("file_size")),
                RawText = rawText,
                Pages = string.IsNullOrWhiteSpace(rawText) ? [] : [new PageTextRecord(null, rawText)],
                CreatedAt = ReadDate(reader, "created_at"),
                UpdatedAt = ReadDate(reader, "updated_at"),
            });
        }

        return documents;
    }

    public async Task UpdateFileStatusAsync(string projectId, string fileId, string userId, string status, string? error, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken);
        const string sql = """
            update files
            set status = @status,
                error = @error,
                chunk_count = (select count(*) from document_chunks where project_id = @project_id and file_id = @file_id and user_id = @user_id),
                updated_at = @updated_at
            where id = @file_id and project_id = @project_id and user_id = @user_id;
            """;
        await using var cmd = _dataSource.CreateCommand(sql);
        cmd.Parameters.AddWithValue("status", status);
        cmd.Parameters.AddWithValue("error", (object?)error ?? DBNull.Value);
        cmd.Parameters.AddWithValue("updated_at", DateTimeOffset.UtcNow);
        cmd.Parameters.AddWithValue("project_id", DbId(projectId));
        cmd.Parameters.AddWithValue("file_id", fileId);
        cmd.Parameters.AddWithValue("user_id", DbId(userId));
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task ReplaceChunksAsync(string projectId, string fileId, string userId, IReadOnlyList<DocumentChunkRecord> chunks, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken);

        await using (var delete = new NpgsqlCommand(
            "delete from document_chunks where project_id = @project_id and file_id = @file_id and user_id = @user_id;",
            connection,
            tx))
        {
            delete.Parameters.AddWithValue("project_id", DbId(projectId));
            delete.Parameters.AddWithValue("file_id", fileId);
            delete.Parameters.AddWithValue("user_id", DbId(userId));
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var chunk in chunks)
        {
            const string sql = """
                insert into document_chunks (id, project_id, file_id, user_id, chunk_text, embedding, page_number, metadata, created_at)
                values (@id, @project_id, @file_id, @user_id, @chunk_text, (@embedding)::vector, @page_number, (@metadata)::jsonb, @created_at);
                """;
            await using var insert = new NpgsqlCommand(sql, connection, tx);
            insert.Parameters.AddWithValue("id", chunk.Id);
            insert.Parameters.AddWithValue("project_id", DbId(chunk.ProjectId));
            insert.Parameters.AddWithValue("file_id", chunk.FileId);
            insert.Parameters.AddWithValue("user_id", DbId(chunk.UserId));
            insert.Parameters.AddWithValue("chunk_text", chunk.ChunkText);
            insert.Parameters.AddWithValue("embedding", VectorLiteral(chunk.Embedding));
            insert.Parameters.AddWithValue("page_number", (object?)chunk.PageNumber ?? DBNull.Value);
            insert.Parameters.AddWithValue("metadata", JsonSerializer.Serialize(chunk.Metadata));
            insert.Parameters.AddWithValue("created_at", chunk.CreatedAt);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<DocumentChunkRecord>> SearchChunksAsync(string projectId, string userId, float[] embedding, int limit, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken);
        const string sql = """
            select c.id,
                   c.project_id,
                   c.file_id,
                   c.user_id,
                   f.file_name,
                   c.chunk_text,
                   c.page_number,
                   c.metadata,
                   c.created_at,
                   greatest(0, least(1, 1 - (c.embedding <=> (@embedding)::vector))) as confidence_score
            from document_chunks c
            join files f on f.id = c.file_id and f.project_id = c.project_id and f.user_id = c.user_id
            where c.project_id = @project_id
              and c.user_id = @user_id
              and f.status = 'ready'
            order by c.embedding <=> (@embedding)::vector
            limit @limit;
            """;
        await using var cmd = _dataSource.CreateCommand(sql);
        cmd.Parameters.AddWithValue("project_id", DbId(projectId));
        cmd.Parameters.AddWithValue("user_id", DbId(userId));
        cmd.Parameters.AddWithValue("embedding", VectorLiteral(embedding));
        cmd.Parameters.AddWithValue("limit", limit);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        var chunks = new List<DocumentChunkRecord>();
        while (await reader.ReadAsync(cancellationToken))
        {
            chunks.Add(new DocumentChunkRecord
            {
                Id = reader.GetString(reader.GetOrdinal("id")),
                ProjectId = ReadId(reader, "project_id"),
                FileId = reader.GetString(reader.GetOrdinal("file_id")),
                UserId = ReadId(reader, "user_id"),
                FileName = reader.GetString(reader.GetOrdinal("file_name")),
                ChunkText = reader.GetString(reader.GetOrdinal("chunk_text")),
                PageNumber = reader.IsDBNull(reader.GetOrdinal("page_number")) ? null : reader.GetInt32(reader.GetOrdinal("page_number")),
                Metadata = ReadMetadata(reader.GetString(reader.GetOrdinal("metadata"))),
                ConfidenceScore = reader.GetDouble(reader.GetOrdinal("confidence_score")),
                CreatedAt = ReadDate(reader, "created_at"),
            });
        }

        return chunks;
    }

    public async Task<ChatSessionRecord> GetOrCreateChatSessionAsync(string projectId, string userId, string? sessionId, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken);
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            const string selectSql = "select * from chat_sessions where id = @id and project_id = @project_id and user_id = @user_id;";
            await using var select = _dataSource.CreateCommand(selectSql);
            select.Parameters.AddWithValue("id", sessionId);
            select.Parameters.AddWithValue("project_id", DbId(projectId));
            select.Parameters.AddWithValue("user_id", DbId(userId));
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                return ReadSession(reader);
            }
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

        const string insertSql = """
            insert into chat_sessions (id, project_id, user_id, created_at, updated_at)
            values (@id, @project_id, @user_id, @created_at, @updated_at)
            on conflict (id) do nothing;
            """;
        await using var insert = _dataSource.CreateCommand(insertSql);
        insert.Parameters.AddWithValue("id", created.Id);
        insert.Parameters.AddWithValue("project_id", DbId(projectId));
        insert.Parameters.AddWithValue("user_id", DbId(userId));
        insert.Parameters.AddWithValue("created_at", now);
        insert.Parameters.AddWithValue("updated_at", now);
        await insert.ExecuteNonQueryAsync(cancellationToken);
        return created;
    }

    public async Task<IReadOnlyList<ChatMessageRecord>> GetChatMessagesAsync(string projectId, string userId, string? sessionId, int limit, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken);
        var sql = string.IsNullOrWhiteSpace(sessionId)
            ? """
              select * from chat_messages
              where project_id = @project_id and user_id = @user_id
              order by created_at desc
              limit @limit;
              """
            : """
              select * from chat_messages
              where project_id = @project_id and user_id = @user_id and session_id = @session_id
              order by created_at desc
              limit @limit;
              """;
        await using var cmd = _dataSource.CreateCommand(sql);
        cmd.Parameters.AddWithValue("project_id", DbId(projectId));
        cmd.Parameters.AddWithValue("user_id", DbId(userId));
        cmd.Parameters.AddWithValue("limit", limit);
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            cmd.Parameters.AddWithValue("session_id", sessionId);
        }

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        var messages = new List<ChatMessageRecord>();
        while (await reader.ReadAsync(cancellationToken))
        {
            messages.Add(ReadMessage(reader));
        }

        messages.Reverse();
        return messages;
    }

    public async Task AddChatMessagesAsync(string projectId, string userId, string sessionId, IReadOnlyList<ChatMessageRecord> messages, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var message in messages)
        {
            const string sql = """
                insert into chat_messages (id, session_id, project_id, user_id, role, content, sources, confidence_score, created_at)
                values (@id, @session_id, @project_id, @user_id, @role, @content, (@sources)::jsonb, @confidence_score, @created_at);
                """;
            await using var cmd = new NpgsqlCommand(sql, connection, tx);
            cmd.Parameters.AddWithValue("id", message.Id);
            cmd.Parameters.AddWithValue("session_id", sessionId);
            cmd.Parameters.AddWithValue("project_id", DbId(projectId));
            cmd.Parameters.AddWithValue("user_id", DbId(userId));
            cmd.Parameters.AddWithValue("role", message.Role);
            cmd.Parameters.AddWithValue("content", message.Content);
            cmd.Parameters.AddWithValue("sources", JsonSerializer.Serialize(message.Sources, ApiJsonOptions));
            cmd.Parameters.AddWithValue("confidence_score", (object?)message.ConfidenceScore ?? DBNull.Value);
            cmd.Parameters.AddWithValue("created_at", message.CreatedAt);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var update = new NpgsqlCommand(
            "update chat_sessions set updated_at = @updated_at where id = @session_id and project_id = @project_id and user_id = @user_id;",
            connection,
            tx))
        {
            update.Parameters.AddWithValue("updated_at", DateTimeOffset.UtcNow);
            update.Parameters.AddWithValue("session_id", sessionId);
            update.Parameters.AddWithValue("project_id", DbId(projectId));
            update.Parameters.AddWithValue("user_id", DbId(userId));
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
    }

    public ValueTask DisposeAsync()
        => _dataSource.DisposeAsync();

    private async Task EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        if (_schemaReady)
        {
            return;
        }

        await _schemaLock.WaitAsync(cancellationToken);
        try
        {
            if (_schemaReady)
            {
                return;
            }

            await using var cmd = _dataSource.CreateCommand(SchemaSql);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
            _schemaReady = true;
        }
        finally
        {
            _schemaLock.Release();
        }
    }

    private static void AddFileParameters(NpgsqlCommand cmd, RagFileRecord file)
    {
        cmd.Parameters.AddWithValue("id", file.Id);
        cmd.Parameters.AddWithValue("project_id", DbId(file.ProjectId));
        cmd.Parameters.AddWithValue("user_id", DbId(file.UserId));
        cmd.Parameters.AddWithValue("file_name", file.FileName);
        cmd.Parameters.AddWithValue("mime_type", (object?)file.MimeType ?? DBNull.Value);
        cmd.Parameters.AddWithValue("file_size", file.FileSize);
        cmd.Parameters.AddWithValue("storage_path", file.StoragePath);
        cmd.Parameters.AddWithValue("status", file.Status);
        cmd.Parameters.AddWithValue("chunk_count", file.ChunkCount);
        cmd.Parameters.AddWithValue("error", (object?)file.Error ?? DBNull.Value);
        cmd.Parameters.AddWithValue("created_at", file.CreatedAt);
        cmd.Parameters.AddWithValue("updated_at", file.UpdatedAt);
    }

    private static RagFileRecord ReadFile(IDataRecord reader)
        => new()
        {
            Id = reader.GetString(reader.GetOrdinal("id")),
            ProjectId = ReadId(reader, "project_id"),
            UserId = ReadId(reader, "user_id"),
            FileName = reader.GetString(reader.GetOrdinal("file_name")),
            MimeType = reader.IsDBNull(reader.GetOrdinal("mime_type")) ? null : reader.GetString(reader.GetOrdinal("mime_type")),
            FileSize = reader.GetInt64(reader.GetOrdinal("file_size")),
            StoragePath = reader.GetString(reader.GetOrdinal("storage_path")),
            Status = reader.GetString(reader.GetOrdinal("status")),
            ChunkCount = reader.GetInt32(reader.GetOrdinal("chunk_count")),
            Error = reader.IsDBNull(reader.GetOrdinal("error")) ? null : reader.GetString(reader.GetOrdinal("error")),
            CreatedAt = ReadDate(reader, "created_at"),
            UpdatedAt = ReadDate(reader, "updated_at"),
        };

    private static ChatSessionRecord ReadSession(IDataRecord reader)
        => new()
        {
            Id = reader.GetString(reader.GetOrdinal("id")),
            ProjectId = ReadId(reader, "project_id"),
            UserId = ReadId(reader, "user_id"),
            CreatedAt = ReadDate(reader, "created_at"),
            UpdatedAt = ReadDate(reader, "updated_at"),
        };

    private static ChatMessageRecord ReadMessage(IDataRecord reader)
        => new()
        {
            Id = reader.GetString(reader.GetOrdinal("id")),
            SessionId = reader.GetString(reader.GetOrdinal("session_id")),
            ProjectId = ReadId(reader, "project_id"),
            UserId = ReadId(reader, "user_id"),
            Role = reader.GetString(reader.GetOrdinal("role")),
            Content = reader.GetString(reader.GetOrdinal("content")),
            Sources = JsonSerializer.Deserialize<List<ProjectChatSource>>(reader.GetString(reader.GetOrdinal("sources")), ApiJsonOptions) ?? [],
            ConfidenceScore = reader.IsDBNull(reader.GetOrdinal("confidence_score")) ? null : reader.GetDouble(reader.GetOrdinal("confidence_score")),
            CreatedAt = ReadDate(reader, "created_at"),
        };

    private static Dictionary<string, object?> ReadMetadata(string json)
        => JsonSerializer.Deserialize<Dictionary<string, object?>>(json, ApiJsonOptions) ?? new(StringComparer.OrdinalIgnoreCase);

    private static object DbId(string id)
        => Guid.TryParse(id, out var guid) ? guid : id;

    private static string ReadId(IDataRecord reader, string name)
        => reader.GetValue(reader.GetOrdinal(name)).ToString() ?? "";

    private static DateTimeOffset ReadDate(IDataRecord reader, string name)
    {
        var value = reader.GetValue(reader.GetOrdinal(name));
        return value switch
        {
            DateTimeOffset dto => dto,
            DateTime dt => new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)),
            _ => DateTimeOffset.Parse(Convert.ToString(value) ?? "", CultureInfo.InvariantCulture),
        };
    }

    private static string VectorLiteral(float[] embedding)
        => "[" + string.Join(",", embedding.Select(value => value.ToString("R", CultureInfo.InvariantCulture))) + "]";

    private static readonly JsonSerializerOptions ApiJsonOptions = new(JsonSerializerDefaults.Web);

    private const string SchemaSql = """
        create extension if not exists vector;

        create table if not exists files (
            id text primary key,
            project_id uuid not null,
            user_id uuid not null,
            file_name text not null,
            mime_type text null,
            file_size bigint not null,
            storage_path text not null,
            status text not null,
            chunk_count integer not null default 0,
            error text null,
            created_at timestamptz not null,
            updated_at timestamptz not null
        );

        create table if not exists document_chunks (
            id text primary key,
            project_id uuid not null,
            file_id text not null references files(id) on delete cascade,
            user_id uuid not null,
            chunk_text text not null,
            embedding vector not null,
            page_number integer null,
            metadata jsonb not null default '{}'::jsonb,
            created_at timestamptz not null
        );

        create table if not exists chat_sessions (
            id text primary key,
            project_id uuid not null,
            user_id uuid not null,
            created_at timestamptz not null,
            updated_at timestamptz not null
        );

        create table if not exists chat_messages (
            id text primary key,
            session_id text not null references chat_sessions(id) on delete cascade,
            project_id uuid not null,
            user_id uuid not null,
            role text not null,
            content text not null,
            sources jsonb not null default '[]'::jsonb,
            confidence_score double precision null,
            created_at timestamptz not null
        );

        create index if not exists ix_files_project_user on files(project_id, user_id);
        create index if not exists ix_chunks_project_user_file on document_chunks(project_id, user_id, file_id);
        create index if not exists ix_chat_messages_project_user_session on chat_messages(project_id, user_id, session_id, created_at);
        """;
}
