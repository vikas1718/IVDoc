using IVDoc.Application;
using IVDoc.Domain;
using IVDoc.Infrastructure;
using IVDoc.Infrastructure.OpenAI;
using IVDoc.Infrastructure.OpenAI.Models;

var tests = new List<(string Name, Func<Task> Run)>
{
    ("IBAN checksum passes known valid IBAN", TestIban),
    ("Numeric IBAN field value is accepted as account identifier", TestNumericIbanFieldValue),
    ("Currency words are normalized for Tier 1", TestCurrencyWordNormalization),
    ("Tier 1 handles aliases currency words and redacted literals consistently", TestTier1ConsistencyForExtractionVariants),
    ("Sparse OCR text passes yield check", TestSparseOcrYield),
    ("Required redacted field is skipped", TestRedactedRequired),
    ("Customer name aliases satisfy form required fields", TestCustomerNameAliasForFormValidation),
    ("Page segmentation splits on confident doc type change", TestPageSegmentation),
    ("OpenAI parser accepts numeric OCR field values", TestOpenAIParserNumericFields),
    ("OpenAI parser tolerates non-integer field detail pages", TestOpenAIParserFlexibleFieldDetailPage),
    ("Package validation warns on mismatched applicant names", TestPackageValidation),
    ("API keys authenticate and revoke", TestApiKeys),
    ("RAG vector search is scoped to the current project", TestRagSearchProjectIsolation),
    ("RAG broad project review questions bypass low vector threshold", TestRagBroadQuestionUsesAvailableContext),
    ("RAG short field lookup questions can use keyword-matching chunks", TestRagShortLookupUsesKeywordMatchingChunk),
};

var failed = 0;
foreach (var test in tests)
{
    try
    {
        await test.Run();
        Console.WriteLine($"PASS {test.Name}");
    }
    catch (Exception ex)
    {
        failed++;
        Console.WriteLine($"FAIL {test.Name}: {ex.Message}");
    }
}

if (failed > 0)
{
    Environment.ExitCode = 1;
}

static Task TestIban()
{
    var check = ValidationShield.ValidateIban("GB82 WEST 1234 5698 7654 32");
    AssertEqual(ValidationStatus.Pass, check.Status);
    return Task.CompletedTask;
}

static Task TestNumericIbanFieldValue()
{
    var check = ValidationShield.ValidateIban("310066072745300022600");
    AssertEqual(ValidationStatus.Pass, check.Status);
    AssertEqual("IBAN/account identifier format", check.Label);
    AssertEqual("310066072745300022600", check.Detail);
    return Task.CompletedTask;
}

static Task TestCurrencyWordNormalization()
{
    var currency = ValidationShield.ValidateCurrency("DOLLARS");
    AssertEqual(ValidationStatus.Pass, currency.Status);
    AssertEqual("USD", currency.Detail);

    var amount = ValidationShield.ValidateAmount("DOLLARS");
    AssertEqual(ValidationStatus.Skipped, amount.Status);
    AssertContains("Currency-only", amount.Detail);
    return Task.CompletedTask;
}

static Task TestTier1ConsistencyForExtractionVariants()
{
    var shield = new ValidationShield();
    var firstFields = new Dictionary<string, object?>
    {
        ["iban"] = "3100666072145300022600",
        ["currency"] = "DOLLARS",
        ["date"] = "2018-09-28",
        ["beneficiary_name"] = "SHANGHAI SILK GROUP CO., LTD.",
    };
    var firstValidation = shield.RunValidationShield("swift_mt103", firstFields);
    Assert(!firstValidation.Any(c => c.Id == "req:sender"), "Sender should not be a Tier 1 required check.");
    AssertEqual(ValidationStatus.Skipped, firstValidation.First(c => c.Id == "req:amount").Status);
    AssertEqual("USD", firstValidation.First(c => c.Id == "req:currency").Detail);
    AssertEqual(ValidationStatus.Pass, firstValidation.First(c => c.Id == "req:beneficiary").Status);
    var firstSanity = shield.RunSanityChecks("swift_mt103", new string('x', 1520), 1, firstFields);
    var firstCompleteness = firstSanity.First(c => c.Id == "sanity:field-completeness").Detail ?? "";
    AssertContains("not present: amount", firstCompleteness);
    Assert(!firstCompleteness.Contains("sender", StringComparison.OrdinalIgnoreCase), "Sender should not be a Tier 1 required check.");
    Assert(!firstCompleteness.Contains("beneficiary", StringComparison.OrdinalIgnoreCase), "Beneficiary alias should count as present.");

    var secondFields = new Dictionary<string, object?>
    {
        ["iban"] = "3100666072145300022600",
        ["bic"] = "COMMCNSHSHJ",
        ["amount"] = "[redacted]",
        ["currency"] = "USD",
        ["date"] = "2018-09-28",
        ["sender"] = "[redacted]",
        ["beneficiary_name"] = "SHANGHAI SILK GROUP CO., LTD.",
    };
    var secondValidation = shield.RunValidationShield("swift_mt103", secondFields);
    AssertEqual(ValidationStatus.Skipped, secondValidation.First(c => c.Id == "amount").Status);
    Assert(!secondValidation.Any(c => c.Id == "req:sender"), "Sender should not be a Tier 1 required check.");
    AssertEqual(ValidationStatus.Skipped, secondValidation.First(c => c.Id == "req:amount").Status);
    var secondSanity = shield.RunSanityChecks("swift_mt103", new string('x', 1562), 1, secondFields);
    var secondCompleteness = secondSanity.First(c => c.Id == "sanity:field-completeness").Detail ?? "";
    AssertContains("redacted: amount", secondCompleteness);
    Assert(!secondCompleteness.Contains("sender", StringComparison.OrdinalIgnoreCase), "Sender should not be a Tier 1 required check.");
    Assert(!secondCompleteness.Contains("beneficiary", StringComparison.OrdinalIgnoreCase), "Beneficiary alias should count as present.");
    Assert(!secondSanity.Any(c => c.Id.StartsWith("sanity:redacted:", StringComparison.Ordinal)), "Redacted required fields should not be emitted as duplicate checks.");
    return Task.CompletedTask;
}

static Task TestSparseOcrYield()
{
    var checks = new ValidationShield().RunSanityChecks(
        "unknown_document",
        new string('x', 1270),
        43,
        new Dictionary<string, object?>());
    var check = checks.First(c => c.Id == "sanity:ocr-yield");
    AssertEqual(ValidationStatus.Pass, check.Status);
    return Task.CompletedTask;
}

static Task TestRedactedRequired()
{
    var details = new Dictionary<string, FieldDetail>(StringComparer.OrdinalIgnoreCase)
    {
        ["iban"] = new("redacted", null, 2, 0.99),
    };
    var checks = ValidationShield.ValidateRequired(new Dictionary<string, object?>(), ["iban"], details);
    AssertEqual(ValidationStatus.Skipped, checks[0].Status);
    AssertContains("Redacted", checks[0].Detail);
    return Task.CompletedTask;
}

static Task TestCustomerNameAliasForFormValidation()
{
    var shield = new ValidationShield();
    var fields = new Dictionary<string, object?>
    {
        ["applicant_name"] = "Maya Shah",
        ["id_number"] = "A12345",
        ["account_type"] = "Current",
    };

    var sanity = shield.RunSanityChecks(
        "account_opening_agreement",
        "Applicant Name: Maya Shah\nID Number: A12345\nAccount Type: Current",
        1,
        fields);
    var completeness = sanity.First(check => check.Id == "sanity:field-completeness");
    Assert(!completeness.Detail!.Contains("customer_name", StringComparison.OrdinalIgnoreCase), "customer_name alias should satisfy sanity required-field check.");

    var validation = shield.RunValidationShield(
        "account_opening_agreement",
        fields,
        [
            new TemplateSpec
            {
                TemplateKey = "account_opening_agreement",
                Fields = new Dictionary<string, TemplateFieldSpec>
                {
                    ["customer_name"] = new(Required: true),
                },
            },
        ]);
    AssertEqual(ValidationStatus.Pass, validation.First(check => check.Id == "req:customer_name").Status);
    return Task.CompletedTask;
}

static Task TestPageSegmentation()
{
    var stitcher = new PageSegmentationService();
    var segments = stitcher.StitchSegments([
        new PageMeta { Page = 1, DocumentType = "loan_contract", SegmentRole = "start", Confidence = 0.9 },
        new PageMeta { Page = 2, DocumentType = "loan_contract", SegmentRole = "end", Confidence = 0.88 },
        new PageMeta { Page = 3, DocumentType = "payment_schedule", SegmentRole = "start", Confidence = 0.92 },
    ]);
    AssertEqual(2, segments.Count);
    AssertEqual("loan_contract", segments[0].DocType);
    AssertEqual("payment_schedule", segments[1].DocType);
    return Task.CompletedTask;
}

static Task TestOpenAIParserNumericFields()
{
    var response = new ChatCompletionResponse
    {
        Choices =
        [
            new Choice
            {
                Message = new Message
                {
                    ToolCalls =
                    [
                        new ToolCall
                        {
                            Function = new ToolFunction
                            {
                                Name = "emit_extraction",
                                Arguments = """
                                {
                                  "document_type": "bank_form",
                                  "classification_confidence": 0.91,
                                  "language": "ara+eng",
                                  "raw_text": "# بنك البلاد # Bank Albilad\nDate: 3/9/2017\nCompany Name (English): KONIGFISCHER CONT. CO. LTD\nMobile: 0501266916",
                                  "fields": {
                                    "date": "3/9/2017",
                                    "company_name_english": "KONIGFISCHER CONT. CO. LTD",
                                    "mobile": 501266916,
                                    "signature_count": 3,
                                    "stamp_count": 2
                                  },
                                  "field_confidence": {
                                    "date": "0.96",
                                    "company_name_english": 0.93,
                                    "mobile": 0.9,
                                    "signature_count": 0.88,
                                    "stamp_count": 0.88
                                  },
                                  "field_details": {},
                                  "pages": [],
                                  "arabic": true,
                                  "page_count": 1
                                }
                                """,
                            },
                        },
                    ],
                },
            },
        ],
    };

    var draft = ResponseParser.Parse(response);

    AssertEqual("bank_form", draft.DocumentType);
    AssertEqual(501266916L, draft.Fields["mobile"]);
    AssertEqual(3L, draft.Fields["signature_count"]);
    AssertEqual(0.96, draft.FieldConfidence["date"]);
    AssertContains("Bank Albilad", draft.RawText);
    return Task.CompletedTask;
}

static Task TestOpenAIParserFlexibleFieldDetailPage()
{
    var response = new ChatCompletionResponse
    {
        Choices =
        [
            new Choice
            {
                Message = new Message
                {
                    ToolCalls =
                    [
                        new ToolCall
                        {
                            Function = new ToolFunction
                            {
                                Name = "emit_extraction",
                                Arguments = """
                                {
                                  "document_type": "account_opening_agreement",
                                  "classification_confidence": 0.92,
                                  "language": "ara+eng",
                                  "raw_text": "Signature boxes are visible on pages 18-19.",
                                  "fields": {
                                    "signature_count": "3"
                                  },
                                  "field_confidence": {
                                    "signature_count": "0.86"
                                  },
                                  "field_details": {
                                    "signature_count": {
                                      "status": "value",
                                      "value": "3",
                                      "page": "18-19",
                                      "confidence": "0.86",
                                      "evidence": "signature boxes"
                                    }
                                  },
                                  "pages": [],
                                  "arabic": true,
                                  "page_count": 20
                                }
                                """,
                            },
                        },
                    ],
                },
            },
        ],
    };

    var draft = ResponseParser.Parse(response);

    AssertEqual(18, draft.FieldDetails["signature_count"].Page);
    AssertEqual(0.86, draft.FieldDetails["signature_count"].Confidence);
    AssertEqual("3", draft.FieldDetails["signature_count"].Value);
    return Task.CompletedTask;
}

static Task TestPackageValidation()
{
    var service = new PackageValidationService();
    var validation = service.RunPackageValidation([
        new ProcessedDocument
        {
            FileName = "passport.pdf",
            DocumentType = "kyc_passport",
            Fields = new Dictionary<string, object?> { ["full_name"] = "Amina Khan" },
        },
        new ProcessedDocument
        {
            FileName = "payslip.pdf",
            DocumentType = "payslip",
            Fields = new Dictionary<string, object?> { ["employee_name"] = "Omar Khan" },
        },
    ]);
    AssertEqual(Decision.ExceptionQueue, validation.Decision);
    Assert(validation.Checks.Any(c => c.Id == "pkg:name-consistency" && c.Status == ValidationStatus.Warn), "Expected name consistency warning.");
    return Task.CompletedTask;
}

static async Task TestApiKeys()
{
    var store = new InMemoryPlatformStore();
    var clock = new SystemClock();
    var service = new ApiKeyService(store, clock);
    var caller = new AuthenticatedCaller("user-1", null, "jwt", new HashSet<string>(["*"]));
    var created = await service.CreateAsync(new ApiKeyCreateRequest
    {
        ProjectId = "project-1",
        Scopes = ["jobs:write"],
    }, caller, CancellationToken.None);

    var authed = await service.AuthenticateAsync(created.Secret, CancellationToken.None);
    Assert(authed is not null, "Expected created API key to authenticate.");
    AssertEqual("project-1", authed!.ProjectId);
    Assert(authed.Scopes.Contains("jobs:write"), "Expected jobs:write scope.");

    var revoked = await service.RevokeAsync(created.Id, caller, CancellationToken.None);
    Assert(revoked, "Expected revoke to succeed.");
    var afterRevoke = await service.AuthenticateAsync(created.Secret, CancellationToken.None);
    Assert(afterRevoke is null, "Expected revoked key to stop authenticating.");
}

static async Task TestRagSearchProjectIsolation()
{
    var store = new InMemoryPlatformStore();
    var now = DateTimeOffset.UtcNow;
    await store.UpsertFileAsync(new RagFileRecord
    {
        Id = "doc-a",
        ProjectId = "project-a",
        UserId = "user-1",
        FileName = "a.pdf",
        StoragePath = "project_documents:doc-a",
        Status = RagFileStatus.Ready,
        CreatedAt = now,
        UpdatedAt = now,
    }, CancellationToken.None);
    await store.UpsertFileAsync(new RagFileRecord
    {
        Id = "doc-b",
        ProjectId = "project-b",
        UserId = "user-1",
        FileName = "b.pdf",
        StoragePath = "project_documents:doc-b",
        Status = RagFileStatus.Ready,
        CreatedAt = now,
        UpdatedAt = now,
    }, CancellationToken.None);

    await store.ReplaceChunksAsync("project-a", "doc-a", "user-1", [
        new DocumentChunkRecord
        {
            ProjectId = "project-a",
            FileId = "doc-a",
            UserId = "user-1",
            FileName = "a.pdf",
            ChunkText = "Project A answer",
            Embedding = [0.5f, 0.5f],
            CreatedAt = now,
        },
    ], CancellationToken.None);
    await store.ReplaceChunksAsync("project-b", "doc-b", "user-1", [
        new DocumentChunkRecord
        {
            ProjectId = "project-b",
            FileId = "doc-b",
            UserId = "user-1",
            FileName = "b.pdf",
            ChunkText = "Project B answer",
            Embedding = [1, 0],
            CreatedAt = now,
        },
    ], CancellationToken.None);

    var results = await store.SearchChunksAsync("project-a", "user-1", [1, 0], 10, CancellationToken.None);
    AssertEqual(1, results.Count);
    AssertEqual("project-a", results[0].ProjectId);
    AssertEqual("Project A answer", results[0].ChunkText);
}

static async Task TestRagBroadQuestionUsesAvailableContext()
{
    var store = new InMemoryPlatformStore();
    var now = DateTimeOffset.UtcNow;
    await store.UpsertFileAsync(new RagFileRecord
    {
        Id = "doc-review",
        ProjectId = "project-review",
        UserId = "user-1",
        FileName = "review.pdf",
        StoragePath = "project_documents:doc-review",
        Status = RagFileStatus.Ready,
        ChunkCount = 1,
        CreatedAt = now,
        UpdatedAt = now,
    }, CancellationToken.None);

    await store.ReplaceChunksAsync("project-review", "doc-review", "user-1", [
        new DocumentChunkRecord
        {
            ProjectId = "project-review",
            FileId = "doc-review",
            UserId = "user-1",
            FileName = "review.pdf",
            ChunkText = "Agreement Date: 2026-01-10. Applicant: Amina Khan. Amount: USD 25,000.",
            Embedding = [0.1f, 1f],
            CreatedAt = now,
        },
    ], CancellationToken.None);

    var service = new ProjectRagService(
        store,
        new FixedEmbeddingService([1f, 0f]),
        new FixedRagAnswerGenerator("Date: 2026-01-10. Applicant: Amina Khan. Amount: USD 25,000."),
        new SystemClock());
    var caller = new AuthenticatedCaller("user-1", null, "jwt", new HashSet<string>(["*"]));

    var broad = await service.ChatAsync("project-review", new ProjectChatRequest
    {
        Message = "What key names, dates, and amounts are mentioned?",
    }, caller, CancellationToken.None);
    AssertContains("Amina Khan", broad.Answer);

    var narrow = await service.ChatAsync("project-review", new ProjectChatRequest
    {
        Message = "What is the shipment tracking number?",
    }, caller, CancellationToken.None);
    AssertContains("English:", narrow.Answer);
    AssertContains("I couldn't find enough information inside the project documents.", narrow.Answer);
    AssertContains("العربية:", narrow.Answer);
}

static async Task TestRagShortLookupUsesKeywordMatchingChunk()
{
    var store = new InMemoryPlatformStore();
    var now = DateTimeOffset.UtcNow;
    await store.UpsertFileAsync(new RagFileRecord
    {
        Id = "doc-license",
        ProjectId = "project-license",
        UserId = "user-1",
        FileName = "license.pdf",
        StoragePath = "project_documents:doc-license",
        Status = RagFileStatus.Ready,
        ChunkCount = 1,
        CreatedAt = now,
        UpdatedAt = now,
    }, CancellationToken.None);

    await store.ReplaceChunksAsync("project-license", "doc-license", "user-1", [
        new DocumentChunkRecord
        {
            ProjectId = "project-license",
            FileId = "doc-license",
            UserId = "user-1",
            FileName = "license.pdf",
            ChunkText = "Licensing Decision Date: 2024-02-19.",
            Embedding = [0.1f, 1f],
            CreatedAt = now,
        },
    ], CancellationToken.None);

    var service = new ProjectRagService(
        store,
        new FixedEmbeddingService([1f, 0f]),
        new FixedRagAnswerGenerator("English:\nLicensing decision date: 2024-02-19.\n\nالعربية:\nتاريخ قرار الترخيص: 2024-02-19."),
        new SystemClock());
    var caller = new AuthenticatedCaller("user-1", null, "jwt", new HashSet<string>(["*"]));

    var response = await service.ChatAsync("project-license", new ProjectChatRequest
    {
        Message = "Licensing decision date",
    }, caller, CancellationToken.None);

    AssertContains("2024-02-19", response.Answer);
    Assert(response.ConfidenceScore < 0.28, "Test should cover a low vector confidence query.");
}

static void Assert(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}

static void AssertEqual<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
    {
        throw new InvalidOperationException($"Expected '{expected}', got '{actual}'.");
    }
}

static void AssertContains(string expected, string? actual)
{
    if (actual is null || !actual.Contains(expected, StringComparison.OrdinalIgnoreCase))
    {
        throw new InvalidOperationException($"Expected '{actual}' to contain '{expected}'.");
    }
}

file sealed class FixedEmbeddingService(float[] embedding) : IEmbeddingService
{
    public Task<float[]> EmbedAsync(string input, CancellationToken cancellationToken)
        => Task.FromResult(embedding);

    public Task<IReadOnlyList<float[]>> EmbedBatchAsync(IReadOnlyList<string> inputs, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<float[]>>(inputs.Select(_ => embedding).ToArray());
}

file sealed class FixedRagAnswerGenerator(string answer) : IRagAnswerGenerator
{
    public Task<string> GenerateAnswerAsync(
        string question,
        IReadOnlyList<ChatMessageRecord> history,
        IReadOnlyList<DocumentChunkRecord> chunks,
        CancellationToken cancellationToken)
        => Task.FromResult(answer);
}
