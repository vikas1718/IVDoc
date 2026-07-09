using System.Text;
using IVDoc.Application;

namespace IVDoc.Infrastructure.OpenAI;

public sealed class OpenAIEmbeddingService(OpenAIClient client) : IEmbeddingService
{
    public Task<float[]> EmbedAsync(string input, CancellationToken cancellationToken)
        => client.CreateEmbeddingAsync(input, cancellationToken);

    public Task<IReadOnlyList<float[]>> EmbedBatchAsync(IReadOnlyList<string> inputs, CancellationToken cancellationToken)
        => client.CreateEmbeddingsAsync(inputs, cancellationToken);
}

public sealed class OpenAIRagAnswerGenerator(OpenAIClient client) : IRagAnswerGenerator
{
    public Task<string> GenerateAnswerAsync(
        string question,
        IReadOnlyList<ChatMessageRecord> history,
        IReadOnlyList<DocumentChunkRecord> chunks,
        CancellationToken cancellationToken)
    {
        var prompt = BuildPrompt(question, history, chunks);
        return client.CreateRagResponseAsync(prompt, cancellationToken);
    }

    private static string BuildPrompt(string question, IReadOnlyList<ChatMessageRecord> history, IReadOnlyList<DocumentChunkRecord> chunks)
    {
        var builder = new StringBuilder();
        builder.AppendLine("Retrieved context:");
        foreach (var chunk in chunks)
        {
            builder.AppendLine($"[Source: {chunk.FileName}; FileId: {chunk.FileId}; Page: {chunk.PageNumber?.ToString() ?? "unknown"}; Confidence: {chunk.ConfidenceScore:0.000}]");
            builder.AppendLine(chunk.ChunkText);
            builder.AppendLine();
        }

        if (history.Count > 0)
        {
            builder.AppendLine("Conversation history for resolving follow-up references:");
            foreach (var message in history.TakeLast(10))
            {
                builder.AppendLine($"{message.Role}: {message.Content}");
            }

            builder.AppendLine();
        }

        builder.AppendLine("User question:");
        builder.AppendLine(question);
        builder.AppendLine();
        builder.AppendLine("Return a concise bilingual answer with an English section and an Arabic section. Use the headings \"English:\" and \"العربية:\". Cite the source file and page only when the answer is supported by the context.");
        return builder.ToString();
    }
}
