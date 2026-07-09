using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using IVDoc.Infrastructure.OpenAI.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace IVDoc.Infrastructure.OpenAI;

public sealed class OpenAIClient
{
    private readonly HttpClient _httpClient;
    private readonly IConfiguration _configuration;
    private readonly ILogger<OpenAIClient> _logger;

    public OpenAIClient(
        HttpClient httpClient,
        IConfiguration configuration,
        ILogger<OpenAIClient> logger)
    {
        _httpClient = httpClient;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task<ChatCompletionResponse> CreateChatCompletionAsync(
        List<ChatMessage> messages,
        JsonObject tool,
        CancellationToken cancellationToken)
    {
        var apiKey = _configuration["OPENAI_API_KEY"];

        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("OPENAI_API_KEY is not configured.");

        var model =
            _configuration["OPENAI_MODEL_PRIMARY"] ?? "gpt-5";

        var request = new ChatCompletionRequest
        {
            Model = model,
            Messages = messages,
            Tools =[
                tool
            ],
            ToolChoice = new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "emit_extraction"
                }
            }
        };
        var json = JsonSerializer.Serialize(request);

        using var httpRequest = new HttpRequestMessage(
            HttpMethod.Post,
            "https://api.openai.com/v1/chat/completions");

        httpRequest.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", apiKey);

        httpRequest.Content =
            new StringContent(json, Encoding.UTF8, "application/json");

        _logger.LogInformation(
            "Sending OpenAI Chat Completion request using model {Model}",
            model);

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("OpenAI extraction request timed out before the model returned a response.", ex);
        }

        using (response)
        {

            if (!response.IsSuccessStatusCode)
            {
                var responseBody =
                    await response.Content.ReadAsStringAsync(cancellationToken);

                _logger.LogError(
                    "OpenAI request failed. StatusCode: {StatusCode}. Response: {Response}",
                    (int)response.StatusCode,
                    responseBody);

                throw new HttpRequestException(
                    $"OpenAI request failed with status code {(int)response.StatusCode}: {response.ReasonPhrase}");
            }

            _logger.LogInformation(
                "OpenAI response received successfully.");

            await using var stream =
                await response.Content.ReadAsStreamAsync(cancellationToken);

            try
            {
                return await JsonSerializer.DeserializeAsync<ChatCompletionResponse>(
                    stream,
                    cancellationToken: cancellationToken)
                    ?? throw new InvalidOperationException("Invalid OpenAI response.");
            }
            catch (JsonException ex)
            {
                _logger.LogError(
                    ex,
                    "Failed to deserialize OpenAI response.");

                throw;
            }
        }
    }

    public async Task<float[]> CreateEmbeddingAsync(string input, CancellationToken cancellationToken)
    {
        var embeddings = await CreateEmbeddingsAsync([input], cancellationToken);
        return embeddings.Count == 0 ? [] : embeddings[0];
    }

    public async Task<IReadOnlyList<float[]>> CreateEmbeddingsAsync(IReadOnlyList<string> inputs, CancellationToken cancellationToken)
    {
        var apiKey = _configuration["OPENAI_API_KEY"];
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException("OPENAI_API_KEY is not configured.");
        }

        var model = _configuration["OPENAI_EMBEDDING_MODEL"] ?? "text-embedding-3-small";
        var request = new JsonObject
        {
            ["model"] = model,
            ["input"] = new JsonArray(inputs.Select(input => JsonValue.Create(input)).ToArray()),
        };

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/embeddings");
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        httpRequest.Content = new StringContent(request.ToJsonString(), Encoding.UTF8, "application/json");

        using var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogError("OpenAI embeddings request failed. StatusCode: {StatusCode}. Response: {Response}", (int)response.StatusCode, body);
            throw new HttpRequestException($"OpenAI embeddings request failed with status code {(int)response.StatusCode}: {response.ReasonPhrase}");
        }

        using var doc = JsonDocument.Parse(body);
        return doc.RootElement
            .GetProperty("data")
            .EnumerateArray()
            .OrderBy(item => item.GetProperty("index").GetInt32())
            .Select(item => item.GetProperty("embedding").EnumerateArray().Select(value => value.GetSingle()).ToArray())
            .ToArray();
    }

    public async Task<string> CreateRagResponseAsync(string prompt, CancellationToken cancellationToken)
    {
        var apiKey = _configuration["OPENAI_API_KEY"];
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException("OPENAI_API_KEY is not configured.");
        }

        var model = _configuration["OPENAI_RAG_MODEL"] ?? _configuration["OPENAI_MODEL_PRIMARY"] ?? "gpt-5";
        var request = new JsonObject
        {
            ["model"] = model,
            ["input"] = prompt,
            ["instructions"] = """
                You are a bilingual project assistant.

                Answer ONLY using the retrieved context.
                Never use outside knowledge.
                Always answer in both English and Arabic using exactly this structure:

                English:
                <English answer>

                العربية:
                <Arabic answer>

                Keep the Arabic answer equivalent to the English answer.
                If the answer is not found inside the retrieved context, clearly reply:

                English:
                I couldn't find that information in the uploaded project documents.

                العربية:
                لم أتمكن من العثور على هذه المعلومات في مستندات المشروع المرفوعة.

                Never hallucinate.
                """,
        };

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/responses");
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        httpRequest.Content = new StringContent(request.ToJsonString(), Encoding.UTF8, "application/json");

        using var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogError("OpenAI RAG response request failed. StatusCode: {StatusCode}. Response: {Response}", (int)response.StatusCode, body);
            throw new HttpRequestException($"OpenAI RAG response request failed with status code {(int)response.StatusCode}: {response.ReasonPhrase}");
        }

        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("output_text", out var outputText))
        {
            return outputText.GetString() ?? "";
        }

        if (!doc.RootElement.TryGetProperty("output", out var output))
        {
            return "";
        }

        var parts = new List<string>();
        foreach (var item in output.EnumerateArray())
        {
            if (!item.TryGetProperty("content", out var content))
            {
                continue;
            }

            foreach (var contentItem in content.EnumerateArray())
            {
                if (contentItem.TryGetProperty("text", out var text))
                {
                    parts.Add(text.GetString() ?? "");
                }
            }
        }

        return string.Join("\n", parts.Where(part => !string.IsNullOrWhiteSpace(part)));
    }
}
