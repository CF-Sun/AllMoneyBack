using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AllMoneyBack.Core.Chat;

namespace AllMoneyBack.Core.Receipts;

public sealed class AmountCandidate
{
    public required long Amount { get; init; }
    public required string Label { get; init; }
}

/// <summary>Claude 回的判讀 JSON（SA 4.4 輸出 Schema）。欄位名 snake_case，缺欄位或多欄位都視為錯誤（D133、E25）</summary>
public sealed class RecognitionData
{
    public required string Kind { get; init; }
    public required string Currency { get; init; }
    public required string AmountStatus { get; init; }
    public required long? TotalAmount { get; init; }
    public required string? TotalLabel { get; init; }
    public required List<AmountCandidate> AmountCandidates { get; init; }
    public required string? Date { get; init; }
    public required string? Merchant { get; init; }
    public required List<string> Items { get; init; }
    public required int ItemCount { get; init; }
    public required string? InvoiceNumber { get; init; }
    public required string? PaymentMethod { get; init; }
    public required string? Account { get; init; }
    public required string? MainCategory { get; init; }
    public required string? SubCategory { get; init; }
}

public enum RecognitionStatus
{
    Ok,
    /// <summary>stop_reason＝refusal（安全分類器拒絕）：算一張、rejected＋1（D133）</summary>
    Refusal,
    /// <summary>非 2xx、逾時、不是合法 JSON、max_tokens：扣回額度（D133）</summary>
    Failed,
}

public sealed record RecognitionResult(RecognitionStatus Status, RecognitionData? Data, long InputTokens, long OutputTokens, string? FailReason = null);

/// <summary>
/// [新增] V008 照片判讀（D113、D114，SA 4.4）：一張照片一次 POST /v1/messages，不給工具、不給對話歷史，structured outputs 回固定 JSON，
/// 再用程式驗證一次。log 與例外訊息不得含影像或判讀內容（4.10）。
/// </summary>
public sealed class ReceiptRecognizer(IClaudeClient claude, ReceiptOptions options)
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict,
    };

    public bool IsConfigured => claude.IsConfigured;

    public JsonObject BuildRequest(IReadOnlyList<byte[]> segments, string system, DateOnly today, EInvoiceData? qr)
    {
        var content = new JsonArray();
        foreach (var seg in segments)
        {
            content.Add(new JsonObject
            {
                ["type"] = "image",
                ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = "image/jpeg", ["data"] = Convert.ToBase64String(seg) },
            });
        }

        content.Add(new JsonObject { ["type"] = "text", ["text"] = ReceiptPrompts.UserText(today, segments.Count, qr) });

        var outputConfig = new JsonObject { ["format"] = new JsonObject { ["type"] = "json_schema", ["schema"] = ReceiptPrompts.Schema() } };
        if (!string.IsNullOrEmpty(options.Effort)) outputConfig["effort"] = options.Effort; // Haiku 4.5 不支援 effort，設定留空就不送

        // 不送 temperature、top_p、top_k、tools、對話歷史、assistant 預填（D113）
        return new JsonObject
        {
            ["model"] = options.Model,
            ["max_tokens"] = options.MaxTokens,
            ["output_config"] = outputConfig,
            ["system"] = system,
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = content }),
        };
    }

    public async Task<RecognitionResult> RecognizeAsync(IReadOnlyList<byte[]> segments, string system, DateOnly today, EInvoiceData? qr, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.ClaudeTimeoutSeconds));
        JsonObject response;
        try
        {
            var request = BuildRequest(segments, system, today, qr);
            response = await claude.CreateMessageAsync(request, timeout.Token);
        }
        catch (ClaudeApiException ex)
        {
            return new RecognitionResult(RecognitionStatus.Failed, null, 0, 0, $"claude_{ex.StatusCode}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new RecognitionResult(RecognitionStatus.Failed, null, 0, 0, "claude_timeout");
        }
        catch (HttpRequestException)
        {
            return new RecognitionResult(RecognitionStatus.Failed, null, 0, 0, "claude_network");
        }

        return ParseResponse(response);
    }

    /// <summary>解析 Claude 回應：依 type 找 text 區塊（前面可能有 thinking），JSON 反序列化後再驗證型別、列舉值、範圍</summary>
    public static RecognitionResult ParseResponse(JsonObject response)
    {
        var usage = response["usage"] as JsonObject;
        var inTok = Long(usage?["input_tokens"]);
        var outTok = Long(usage?["output_tokens"]);
        var stop = response["stop_reason"] is JsonValue sv && sv.TryGetValue<string>(out var s) ? s : null;
        if (stop == "refusal") return new RecognitionResult(RecognitionStatus.Refusal, null, inTok, outTok, "refusal");
        if (stop == "max_tokens") return new RecognitionResult(RecognitionStatus.Failed, null, inTok, outTok, "max_tokens");

        var text = (response["content"] as JsonArray)?.OfType<JsonObject>()
            .FirstOrDefault(b => b["type"] is JsonValue t && t.TryGetValue<string>(out var ty) && ty == "text")?["text"];
        if (text is not JsonValue tv || !tv.TryGetValue<string>(out var json))
            return new RecognitionResult(RecognitionStatus.Failed, null, inTok, outTok, "no_text");

        RecognitionData? data;
        try
        {
            data = JsonSerializer.Deserialize<RecognitionData>(json, JsonOpts);
        }
        catch (JsonException)
        {
            return new RecognitionResult(RecognitionStatus.Failed, null, inTok, outTok, "bad_json");
        }

        return data is not null && IsValid(data)
            ? new RecognitionResult(RecognitionStatus.Ok, data, inTok, outTok)
            : new RecognitionResult(RecognitionStatus.Failed, null, inTok, outTok, "invalid");
    }

    public static bool IsValid(RecognitionData d) =>
        ReceiptPrompts.Kinds.Contains(d.Kind)
        && ReceiptPrompts.Currencies.Contains(d.Currency)
        && ReceiptPrompts.AmountStatuses.Contains(d.AmountStatus)
        && d.AmountCandidates is not null && d.AmountCandidates.All(c => c is not null && c.Label is not null)
        && d.Items is not null && d.Items.All(i => i is not null)
        && d.ItemCount >= 0;

    private static long Long(JsonNode? n) =>
        n is JsonValue v && (v.TryGetValue<long>(out var l) || (v.TryGetValue<int>(out var i) && (l = i) == i)) && l > 0 ? l : 0;
}
