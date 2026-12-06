using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Kinetic3D.Application.Common.Interfaces;
using Kinetic3D.Domain.Entities;
using Kinetic3D.Infrastructure.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Kinetic3D.Infrastructure.Services;

/// <summary>
/// Kalo CRM (Chatwoot-based) client. Per event: find the contact by email/phone (create it if missing), reuse or
/// open a conversation in the configured "API channel" inbox, add a private note; orders are also upserted via
/// POST kchat/pos_sync/orders keyed by external_id = OrderNumber.
/// Registered as a singleton: work runs after the HTTP request scope ends, so it must not use scoped services.
/// </summary>
public class KaloSyncService : IKaloSyncService
{
    public const string HttpClientName = "Kalo";
    private const string LogPrefix = "[KaloSync]";
    private static int _disabledLogged;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly KaloSettings _settings;
    private readonly ILogger<KaloSyncService> _logger;

    public KaloSyncService(
        IHttpClientFactory httpClientFactory,
        IOptions<KaloSettings> options,
        ILogger<KaloSyncService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _settings = options.Value;
        _logger = logger;
    }

    public void OrderCreated(Order order)
    {
        if (!TryGetInboxId(out var inboxId)) return;

        var itemCount = order.Items?.Sum(i => i.Quantity) ?? 0;
        var note = $"Kinetic3D: đơn mới {order.OrderNumber}, {itemCount} sản phẩm, tổng {FormatVnd(order.Total)} (chờ thanh toán).";
        var contact = new ContactInput(order.ShippingFullName, order.CustomerEmail, order.CustomerPhone);
        var posOrder = BuildPosOrder(order, "pending_payment", null);

        Run($"order {order.OrderNumber}",
            ct => AddNoteAsync(inboxId, contact, note, ct),
            ct => SyncOrderAsync(posOrder, ct));
    }

    public void OrderPaid(Order order, decimal paidAmount, string transactionRef)
    {
        if (!TryGetInboxId(out var inboxId)) return;

        var note = $"Kinetic3D: đơn {order.OrderNumber} đã thanh toán {FormatVnd(paidAmount)}, mã giao dịch {transactionRef}.";
        var contact = new ContactInput(order.ShippingFullName, order.CustomerEmail, order.CustomerPhone);
        // Full payload: updates the Kalo order when it exists, creates it as paid when the create sync was missed.
        var posOrder = BuildPosOrder(order, "paid", DateTime.UtcNow);

        Run($"payment {order.OrderNumber}",
            ct => AddNoteAsync(inboxId, contact, note, ct),
            ct => SyncOrderAsync(posOrder, ct));
    }

    public void CustomRequestCreated(CustomRequest customRequest)
    {
        if (!TryGetInboxId(out var inboxId)) return;

        var shortId = customRequest.Id.ToString("N")[..8].ToUpperInvariant();
        var note = $"Kinetic3D: yêu cầu chế tác mới (mã {shortId}): {Truncate(customRequest.Description, 500)}";
        var contact = new ContactInput(null, customRequest.CustomerEmail, null);

        Run($"custom request {shortId}", ct => AddNoteAsync(inboxId, contact, note, ct));
    }

    private bool TryGetInboxId(out long inboxId)
    {
        inboxId = 0;
        var configured = !string.IsNullOrWhiteSpace(_settings.BaseUrl)
                         && !string.IsNullOrWhiteSpace(_settings.AccountId)
                         && !string.IsNullOrWhiteSpace(_settings.ApiToken)
                         && long.TryParse(_settings.InboxId?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out inboxId)
                         && inboxId > 0;
        if (!configured && Interlocked.Exchange(ref _disabledLogged, 1) == 0)
        {
            _logger.LogInformation("{Prefix} KaloSettings (BaseUrl, AccountId, ApiToken, InboxId) chưa đủ: tắt đồng bộ Kalo.", LogPrefix);
        }
        return configured;
    }

    private void Run(string label, params Func<CancellationToken, Task>[] steps)
    {
        _ = Task.Run(async () =>
        {
            foreach (var step in steps)
            {
                try
                {
                    await step(CancellationToken.None);
                }
                catch (Exception ex)
                {
                    // Message only: never log request headers (token) or bodies (customer data).
                    _logger.LogWarning("{Prefix} Đồng bộ {Label} thất bại: {Error}", LogPrefix, label, ex.Message);
                }
            }
        });
    }

    private async Task AddNoteAsync(long inboxId, ContactInput input, string note, CancellationToken ct)
    {
        var email = string.IsNullOrWhiteSpace(input.Email) ? null : input.Email.Trim().ToLowerInvariant();
        var phone = NormalizeVnPhone(input.Phone);
        if (email == null && phone == null)
        {
            _logger.LogInformation("{Prefix} Bỏ qua ghi chú: khách không có email/SĐT.", LogPrefix);
            return;
        }

        var contactId = await FindContactIdAsync(email, phone, ct);
        if (contactId == null)
        {
            var body = new Dictionary<string, object?>
            {
                ["name"] = string.IsNullOrWhiteSpace(input.Name) ? (email ?? phone) : input.Name.Trim(),
                ["custom_attributes"] = new Dictionary<string, object?> { ["source"] = "kinetic3d" }
            };
            if (email != null) body["email"] = email;
            if (phone != null) body["phone_number"] = phone;

            var created = await SendAsync(HttpMethod.Post, "/contacts", body, ct);
            contactId = created.GetProperty("payload").GetProperty("contact").GetProperty("id").GetInt64();
        }

        var conversationId = await EnsureConversationAsync(inboxId, contactId.Value, ct);

        await SendAsync(HttpMethod.Post, $"/conversations/{conversationId}/messages", new Dictionary<string, object?>
        {
            ["content"] = note,
            ["message_type"] = "outgoing",
            ["private"] = true
        }, ct);
    }

    private async Task<long?> FindContactIdAsync(string? email, string? phone, CancellationToken ct)
    {
        var lookups = new (string? Query, string Field)[] { (email, "email"), (phone, "phone_number") };
        foreach (var (query, field) in lookups)
        {
            if (query == null) continue;

            var data = await SendAsync(HttpMethod.Get, $"/contacts/search?q={Uri.EscapeDataString(query)}", null, ct);
            if (!data.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Array) continue;

            // Search is ILIKE %q%, so only an exact match counts.
            foreach (var contact in payload.EnumerateArray())
            {
                if (contact.TryGetProperty(field, out var value)
                    && value.ValueKind == JsonValueKind.String
                    && string.Equals(value.GetString(), query, StringComparison.OrdinalIgnoreCase))
                {
                    return contact.GetProperty("id").GetInt64();
                }
            }
        }
        return null;
    }

    private async Task<long> EnsureConversationAsync(long inboxId, long contactId, CancellationToken ct)
    {
        var list = await SendAsync(HttpMethod.Get, $"/contacts/{contactId}/conversations", null, ct);
        if (list.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Array)
        {
            foreach (var conversation in payload.EnumerateArray())
            {
                if (conversation.TryGetProperty("inbox_id", out var inbox)
                    && inbox.ValueKind == JsonValueKind.Number
                    && inbox.GetInt64() == inboxId)
                {
                    return conversation.GetProperty("id").GetInt64();
                }
            }
        }

        var created = await SendAsync(HttpMethod.Post, "/conversations", new Dictionary<string, object?>
        {
            ["inbox_id"] = inboxId,
            ["contact_id"] = contactId
        }, ct);
        return created.GetProperty("id").GetInt64();
    }

    private async Task SyncOrderAsync(Dictionary<string, object?> posOrder, CancellationToken ct)
    {
        var result = await SendAsync(HttpMethod.Post, "/kchat/pos_sync/orders", new Dictionary<string, object?>
        {
            ["orders"] = new[] { posOrder }
        }, ct);

        if (result.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
        {
            throw new InvalidOperationException($"pos_sync từ chối đơn {posOrder["external_id"]}: {errors[0].GetRawText()}");
        }
    }

    private async Task<JsonElement> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        var client = _httpClientFactory.CreateClient(HttpClientName);
        var url = $"{_settings.BaseUrl.Trim().TrimEnd('/')}/api/v1/accounts/{Uri.EscapeDataString(_settings.AccountId.Trim())}{path}";

        using var request = new HttpRequestMessage(method, url);
        request.Headers.TryAddWithoutValidation("api_access_token", _settings.ApiToken.Trim());
        if (body != null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            // The query string holds email/phone, keep it out of the log.
            throw new HttpRequestException($"HTTP {(int)response.StatusCode} {method} {path.Split('?')[0]}");
        }

        var json = await response.Content.ReadAsStringAsync(ct);
        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
        return document.RootElement.Clone();
    }

    private static Dictionary<string, object?> BuildPosOrder(Order order, string kaloStatus, DateTime? paidAt)
    {
        var posOrder = new Dictionary<string, object?>
        {
            ["external_id"] = order.OrderNumber,
            ["external_source"] = "kinetic3d",
            ["external_status"] = order.Status.ToString(),
            ["status"] = kaloStatus,
            ["payment_method"] = "transfer_qr",
            ["customer"] = new Dictionary<string, object?>
            {
                ["name"] = order.ShippingFullName,
                ["phone_number"] = NormalizeVnPhone(order.CustomerPhone),
                ["email"] = string.IsNullOrWhiteSpace(order.CustomerEmail) ? null : order.CustomerEmail.Trim().ToLowerInvariant()
            },
            // Kalo validates money as integers (VND), so never send decimals like 30000.00.
            ["items"] = (order.Items ?? new List<OrderItem>()).Select(i => new Dictionary<string, object?>
            {
                ["name"] = i.ProductName,
                ["unit_price"] = ToVnd(i.UnitPrice),
                ["quantity"] = i.Quantity
            }).ToList(),
            ["shipping_address"] = string.Join(", ", new[] { order.ShippingAddress, order.ShippingCity }.Where(s => !string.IsNullOrWhiteSpace(s))),
            ["shipping_fee"] = ToVnd(order.ShippingFee),
            ["note"] = Truncate(order.Note, 2000)
        };
        if (paidAt.HasValue)
        {
            posOrder["paid_at"] = paidAt.Value.ToString("o", CultureInfo.InvariantCulture);
        }
        return posOrder;
    }

    /// <summary>Vietnamese phone to E.164 (Kalo rejects other formats), or null.</summary>
    private static string? NormalizeVnPhone(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        var phone = Regex.Replace(raw, @"[\s.\-()]", "");
        if (phone.StartsWith("00")) phone = "+" + phone[2..];
        else if (phone.StartsWith("84")) phone = "+" + phone;
        else if (phone.StartsWith("0")) phone = "+84" + phone[1..];

        return Regex.IsMatch(phone, @"^\+[1-9]\d{7,14}$") ? phone : null;
    }

    private static long ToVnd(decimal amount) => (long)Math.Round(amount, MidpointRounding.AwayFromZero);

    // Invariant culture + "." grouping: the container may run with invariant globalization (no vi-VN data).
    private static string FormatVnd(decimal amount) =>
        ToVnd(amount).ToString("N0", CultureInfo.InvariantCulture).Replace(",", ".") + "đ";

    private static string? Truncate(string? text, int max) =>
        text == null || text.Length <= max ? text : text[..max];

    private sealed record ContactInput(string? Name, string? Email, string? Phone);
}
