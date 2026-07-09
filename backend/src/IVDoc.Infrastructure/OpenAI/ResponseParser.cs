using System.Linq;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Text.Json.Serialization;
using IVDoc.Domain;
using IVDoc.Infrastructure.OpenAI.Models;

namespace IVDoc.Infrastructure.OpenAI;

public static class ResponseParser
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static ExtractionDraft Parse(ChatCompletionResponse response)
    {
        if (response.Choices.Count == 0)
            throw new InvalidOperationException("OpenAI returned no choices.");

        var message = response.Choices[0].Message
            ?? throw new InvalidOperationException("Missing message.");

        var toolCall = message.ToolCalls?.FirstOrDefault()
            ?? throw new InvalidOperationException("Missing tool call.");

        var argumentsJson = toolCall.Function?.Arguments
            ?? throw new InvalidOperationException("Missing tool arguments.");

        var result = JsonSerializer.Deserialize<OpenAIExtractionResult>(argumentsJson, JsonOptions)
            ?? throw new InvalidOperationException("Unable to deserialize extraction result.");

        var fields = NormalizeFields(result.Fields);
        var confidence = NormalizeConfidence(result.FieldConfidence);
        var fieldDetails = NormalizeFieldDetails(result.FieldDetails);

        return new ExtractionDraft
        {
            DocumentType = result.DocumentType,
            ClassificationConfidence = result.ClassificationConfidence,
            Language = result.Language,
            RawText = result.RawText,
            Fields = fields,
            FieldConfidence = confidence,

            FieldDetails = fieldDetails,

            Pages = result.Pages,

            Arabic = result.Arabic,

            PageCount = result.PageCount > 0
                ? result.PageCount
                : Math.Max(1, result.Pages.Select(page => page.Page).DefaultIfEmpty(1).Max())
        };
    }

    private static Dictionary<string, object?> NormalizeFields(
        IReadOnlyDictionary<string, JsonElement> raw)
    {
        var fields = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in raw)
        {
            fields[key] = value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number when value.TryGetInt64(out var longValue) => longValue,
                JsonValueKind.Number when value.TryGetDouble(out var doubleValue) => doubleValue,
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Null => null,
                JsonValueKind.Undefined => null,
                _ => value.GetRawText(),
            };
        }

        return fields;
    }

    private static Dictionary<string, double> NormalizeConfidence(
        IReadOnlyDictionary<string, JsonElement> raw)
    {
        var confidence = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in raw)
        {
            if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number))
            {
                confidence[key] = Math.Clamp(number, 0, 1);
            }
            else if (value.ValueKind == JsonValueKind.String &&
                     double.TryParse(value.GetString(), out var parsed))
            {
                confidence[key] = Math.Clamp(parsed, 0, 1);
            }
        }

        return confidence;
    }

    private static Dictionary<string, FieldDetail> NormalizeFieldDetails(
        IReadOnlyDictionary<string, JsonElement> raw)
    {
        var details = new Dictionary<string, FieldDetail>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in raw)
        {
            if (value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var status = ReadString(value, "status")?.Trim().ToLowerInvariant();
            if (status is not ("value" or "redacted" or "not_present"))
            {
                status = "not_present";
            }

            details[key] = new FieldDetail(
                status,
                ReadNullableString(value, "value"),
                ReadPage(value),
                ReadConfidence(value),
                ReadNullableString(value, "evidence"));
        }

        return details;
    }

    private static string? ReadString(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null,
        };
    }

    private static string? ReadNullableString(JsonElement obj, string propertyName)
    {
        var value = ReadString(obj, propertyName);
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static int? ReadPage(JsonElement obj)
    {
        if (!obj.TryGetProperty("page", out var value))
        {
            return null;
        }

        return ReadPageValue(value);
    }

    private static int? ReadPageValue(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number > 0)
        {
            return number;
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString() ?? "";
            if (int.TryParse(text, out var parsed) && parsed > 0)
            {
                return parsed;
            }

            var match = Regex.Match(text, @"\d+", RegexOptions.CultureInvariant);
            if (match.Success && int.TryParse(match.Value, out var firstNumber) && firstNumber > 0)
            {
                return firstNumber;
            }
        }

        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
            {
                var page = ReadPageValue(item);
                if (page is not null)
                {
                    return page;
                }
            }
        }

        return null;
    }

    private static double ReadConfidence(JsonElement obj)
    {
        if (!obj.TryGetProperty("confidence", out var value))
        {
            return 0;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number))
        {
            return Math.Clamp(number, 0, 1);
        }

        if (value.ValueKind == JsonValueKind.String &&
            double.TryParse(value.GetString(), out var parsed))
        {
            return Math.Clamp(parsed, 0, 1);
        }

        return 0;
    }
}
