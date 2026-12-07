using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kinetic3D.Application.Common.Payments;

// Wire models of the Kalo Pay API v1 contract (kalo-pay-gateway/docs/API.md). Amounts are integer VND.

public static class PaymentProviders
{
    public const string Casso = "Casso";
    public const string KaloPay = "KaloPay";
}

public static class KaloPayStatuses
{
    public const string Pending = "pending";
    public const string Underpaid = "underpaid";
    public const string Paid = "paid";
    public const string Expired = "expired";
    public const string Cancelled = "cancelled";
}

public static class KaloPayEventTypes
{
    public const string PaymentPaid = "payment.paid";
    public const string PaymentUnderpaid = "payment.underpaid";
    public const string PaymentExpired = "payment.expired";
    public const string PaymentCancelled = "payment.cancelled";
}

public sealed class KaloPayCreatePaymentRequest
{
    [JsonPropertyName("amount")] public long Amount { get; init; }
    [JsonPropertyName("order_ref")] public string OrderRef { get; init; } = string.Empty;
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("expires_in_minutes")] public int? ExpiresInMinutes { get; init; }
    [JsonPropertyName("metadata")] public Dictionary<string, string>? Metadata { get; init; }
    [JsonPropertyName("return_url")] public string? ReturnUrl { get; init; }
}

public sealed class KaloPayBank
{
    [JsonPropertyName("bin")] public string? Bin { get; init; }
    [JsonPropertyName("code")] public string? Code { get; init; }
    [JsonPropertyName("name")] public string? Name { get; init; }
    [JsonPropertyName("account_number")] public string? AccountNumber { get; init; }
    [JsonPropertyName("account_name")] public string? AccountName { get; init; }
}

public sealed class KaloPayTransaction
{
    [JsonPropertyName("id")] public string? Id { get; init; }
    [JsonPropertyName("amount")] public long Amount { get; init; }
    [JsonPropertyName("bank_reference")] public string? BankReference { get; init; }
    [JsonPropertyName("transaction_date")] public string? TransactionDate { get; init; }
    [JsonPropertyName("source")] public string? Source { get; init; }
}

public sealed class KaloPayPayment
{
    [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
    [JsonPropertyName("livemode")] public bool Livemode { get; init; }
    [JsonPropertyName("status")] public string Status { get; init; } = string.Empty;
    [JsonPropertyName("amount")] public long Amount { get; init; }
    [JsonPropertyName("amount_received")] public long AmountReceived { get; init; }
    [JsonPropertyName("code")] public string Code { get; init; } = string.Empty;
    [JsonPropertyName("transfer_content")] public string TransferContent { get; init; } = string.Empty;
    [JsonPropertyName("order_ref")] public string OrderRef { get; init; } = string.Empty;
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("bank")] public KaloPayBank? Bank { get; init; }
    [JsonPropertyName("qr_payload")] public string? QrPayload { get; init; }
    [JsonPropertyName("qr_image_url")] public string? QrImageUrl { get; init; }
    [JsonPropertyName("checkout_url")] public string? CheckoutUrl { get; init; }
    [JsonPropertyName("expires_at")] public DateTimeOffset? ExpiresAt { get; init; }
    [JsonPropertyName("paid_at")] public DateTimeOffset? PaidAt { get; init; }
    [JsonPropertyName("paid_late")] public bool PaidLate { get; init; }
    [JsonPropertyName("overpaid")] public bool Overpaid { get; init; }
    [JsonPropertyName("transactions")] public List<KaloPayTransaction>? Transactions { get; init; }
}

public sealed class KaloPayEventData
{
    [JsonPropertyName("payment")] public KaloPayPayment? Payment { get; init; }
}

/// <summary>Webhook body: {"id","type","created_at","livemode","data":{"payment":{...}}}.</summary>
public sealed class KaloPayEvent
{
    [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
    [JsonPropertyName("type")] public string Type { get; init; } = string.Empty;
    [JsonPropertyName("livemode")] public bool Livemode { get; init; }
    [JsonPropertyName("data")] public KaloPayEventData? Data { get; init; }
}

/// <summary>Payment details the storefront needs to show the VietQR (returned by order/top-up creation).</summary>
public sealed record KaloPayCheckoutDto(
    string PaymentId,
    string Code,
    string TransferContent,
    long Amount,
    string? QrImageUrl,
    string? CheckoutUrl,
    DateTimeOffset? ExpiresAt,
    KaloPayBankDto Bank)
{
    public static KaloPayCheckoutDto From(KaloPayPayment payment) => new(
        payment.Id,
        payment.Code,
        string.IsNullOrWhiteSpace(payment.TransferContent) ? payment.Code : payment.TransferContent,
        payment.Amount,
        string.IsNullOrWhiteSpace(payment.Id) ? null : $"/api/payments/qr/{Uri.EscapeDataString(payment.Id)}",
        null,
        payment.ExpiresAt,
        new KaloPayBankDto(
            payment.Bank?.Code ?? string.Empty,
            payment.Bank?.Name ?? string.Empty,
            payment.Bank?.AccountNumber ?? string.Empty,
            payment.Bank?.AccountName ?? string.Empty));
}

public sealed record KaloPayBankDto(string Code, string Name, string AccountNumber, string AccountName);

/// <summary>Error answered by Kalo Pay ({"error":{"code","message","field"}}) or a transport failure (StatusCode 0).</summary>
public sealed class KaloPayException : Exception
{
    public int StatusCode { get; }
    public string Code { get; }
    public string? Field { get; }

    public KaloPayException(int statusCode, string code, string message, string? field = null, Exception? inner = null)
        : base($"Kalo Pay {code} (HTTP {statusCode}): {message}", inner)
    {
        StatusCode = statusCode;
        Code = code;
        Field = field;
    }

    public static KaloPayException FromResponse(int statusCode, string? body)
    {
        var code = statusCode switch
        {
            401 => "unauthorized",
            403 => "forbidden",
            404 => "not_found",
            409 => "invalid_state",
            422 => "validation_failed",
            429 => "rate_limited",
            _ => "http_error"
        };
        var message = "no error body";
        string? field = null;

        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object)
            {
                if (error.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String) code = c.GetString()!;
                if (error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String) message = m.GetString()!;
                if (error.TryGetProperty("field", out var f) && f.ValueKind == JsonValueKind.String) field = f.GetString();
            }
        }
        catch (JsonException)
        {
            message = "non-JSON error body";
        }

        return new KaloPayException(statusCode, code, message, field);
    }
}
