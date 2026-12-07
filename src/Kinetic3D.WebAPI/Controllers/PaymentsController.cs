using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Kinetic3D.Application.Common.Interfaces;
using Kinetic3D.Application.Common.Payments;
using Kinetic3D.Domain.Entities;
using Kinetic3D.Domain.Enums;
using Kinetic3D.Infrastructure.Services;
using Kinetic3D.Infrastructure.Settings;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Kinetic3D.WebAPI.Controllers;

[ApiController]
[Route("api/[controller]")]
public class PaymentsController : ControllerBase
{
    private readonly IApplicationDbContext _context;
    private readonly ITelegramNotificationService _telegramService;
    private readonly IConfiguration _configuration;
    private readonly ILogger<PaymentsController> _logger;
    private readonly IWebHostEnvironment _environment;
    private readonly IKaloSyncService _kaloSyncService;
    private readonly IKaloPayPaymentService _kaloPayPaymentService;
    private readonly KaloPaySettings _kaloPaySettings;
    private readonly IHttpClientFactory _httpClientFactory;

    public PaymentsController(
        IApplicationDbContext context,
        ITelegramNotificationService telegramService,
        IConfiguration configuration,
        ILogger<PaymentsController> logger,
        IWebHostEnvironment environment,
        IKaloSyncService kaloSyncService,
        IKaloPayPaymentService kaloPayPaymentService,
        IOptions<KaloPaySettings> kaloPaySettings,
        IHttpClientFactory httpClientFactory)
    {
        _context = context;
        _telegramService = telegramService;
        _configuration = configuration;
        _logger = logger;
        _environment = environment;
        _kaloSyncService = kaloSyncService;
        _kaloPayPaymentService = kaloPayPaymentService;
        _kaloPaySettings = kaloPaySettings.Value;
        _httpClientFactory = httpClientFactory;
    }

    /// <summary>
    /// Same-origin VietQR PNG proxy so the underlying payment gateway domain is never exposed to browsers.
    /// </summary>
    [HttpGet("qr/{paymentId}")]
    public async Task<IActionResult> GetPaymentQrImage(string paymentId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(paymentId) || !Regex.IsMatch(paymentId, @"^pay_[A-Za-z0-9]+$"))
        {
            return NotFound();
        }
        var baseUrl = _kaloPaySettings.BaseUrl?.Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return NotFound();
        }

        using var client = _httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(8);
        using var resp = await client.GetAsync($"{baseUrl}/v1/qr/{paymentId}.png", cancellationToken);
        if (!resp.IsSuccessStatusCode)
        {
            return StatusCode((int)resp.StatusCode == 404 ? 404 : 502);
        }

        var bytes = await resp.Content.ReadAsByteArrayAsync(cancellationToken);
        Response.Headers.CacheControl = "no-store";
        return File(bytes, "image/png");
    }

    // Fake-payment and test endpoints exist only on a local Development machine that opted in explicitly
    // (PaymentSettings:AllowSimulation=true). Anywhere else they answer 404 so nobody can mark an order paid.
    private bool SimulationAllowed() =>
        _environment.IsDevelopment() && _configuration.GetValue<bool>("PaymentSettings:AllowSimulation");

    private static bool TokensMatch(string? provided, string expected)
    {
        if (string.IsNullOrEmpty(provided)) return false;
        var a = Encoding.UTF8.GetBytes(provided);
        var b = Encoding.UTF8.GetBytes(expected);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    [HttpPost("casso-webhook")]
    public async Task<IActionResult> HandleCassoWebhook(
        [FromHeader(Name = "Secure-Token")] string? secureToken,
        [FromBody] CassoWebhookPayload payload,
        CancellationToken cancellationToken)
    {
        // appsettings.json keeps an empty value, so an empty string must fall through to the environment variable.
        var configured = _configuration["CassoSettings:WebhookSecret"];
        var configuredToken = string.IsNullOrWhiteSpace(configured)
            ? Environment.GetEnvironmentVariable("CASSO_WEBHOOK_SECRET")
            : configured;

        // Fail closed: without a configured secret nobody may mark orders paid.
        if (string.IsNullOrWhiteSpace(configuredToken))
        {
            _logger.LogError("[CassoWebhook] CassoSettings:WebhookSecret chưa cấu hình: từ chối mọi webhook");
            return StatusCode(503, new { error = 1, message = "Webhook secret is not configured" });
        }

        if (!TokensMatch(secureToken, configuredToken))
        {
            _logger.LogWarning("[CassoWebhook] Sai Secure-Token (không ghi giá trị vào log)");
            return Unauthorized(new { error = 1, message = "Invalid secure token" });
        }

        if (payload?.Data == null || payload.Data.Count == 0)
        {
            return Ok(new { error = 0, message = "No transactions to process" });
        }

        int processedCount = 0;

        foreach (var tx in payload.Data)
        {
            _logger.LogInformation("[CassoWebhook] Giao dịch mới: ID={Id}, TID={Tid}, Số tiền={Amount}, Nội dung={Desc}", 
                tx.Id, tx.Tid, tx.Amount, tx.Description);

            // Idempotency: a transaction without a tid cannot be de-duplicated, and a tid already written on an
            // order (re-delivered webhook) must not be applied again.
            if (string.IsNullOrWhiteSpace(tx.Tid) || tx.Amount <= 0)
            {
                _logger.LogWarning("[CassoWebhook] Bỏ qua giao dịch thiếu TID hoặc số tiền không hợp lệ: ID={Id}", tx.Id);
                continue;
            }
            var tidMarker = $"TID={tx.Tid} ";
            if (await _context.Orders.AnyAsync(o => o.Note != null && o.Note.Contains(tidMarker), cancellationToken))
            {
                _logger.LogInformation("[CassoWebhook] TID={Tid} đã xử lý trước đó: bỏ qua", tx.Tid);
                continue;
            }

            // Match regex for order number KN3D-YYYYMMDD-XXXXXX or KINETIC_...
            var match = Regex.Match(tx.Description, @"(KN3D-\d{8}-[A-Z0-9]{6}|KINETIC_[A-Za-z0-9_-]+)", RegexOptions.IgnoreCase);
            string? matchedOrderNumber = match.Success ? match.Value.ToUpperInvariant() : null;

            Order? order = null;

            if (!string.IsNullOrEmpty(matchedOrderNumber))
            {
                order = await _context.Orders
                    .Include(o => o.Items)
                    .FirstOrDefaultAsync(o => o.OrderNumber.ToUpper() == matchedOrderNumber, cancellationToken);
            }

            // Fallback: search for OrderNumber inside the description directly
            if (order == null)
            {
                var pendingOrders = await _context.Orders
                    .Include(o => o.Items)
                    .Where(o => o.Status == OrderStatus.Pending)
                    .ToListAsync(cancellationToken);

                order = pendingOrders.FirstOrDefault(o => 
                    tx.Description.Contains(o.OrderNumber, StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrEmpty(o.CustomerPhone) && tx.Description.Contains(o.CustomerPhone)));
            }

            if (order == null)
            {
                _logger.LogWarning("[CassoWebhook] Không tìm thấy đơn hàng tương ứng với giao dịch TID={Tid}, Desc='{Desc}'", tx.Tid, tx.Description);
                continue;
            }

            // Verify amount
            if (tx.Amount >= order.Total && order.Status == OrderStatus.Pending)
            {
                order.Status = OrderStatus.Processing;
                order.Note = $"[Đã TT Casso VietQR: TID={tx.Tid} - {tx.Amount:N0}đ lúc {tx.When}] " + (order.Note ?? "");

                await _context.SaveChangesAsync(cancellationToken);
                processedCount++;

                _logger.LogInformation("[CassoWebhook] Đơn hàng {OrderNumber} đã thanh toán thành công qua Casso!", order.OrderNumber);

                // Notify workshop via Telegram
                _ = _telegramService.SendPaymentSuccessNotificationAsync(order, tx.Amount, tx.Tid, cancellationToken);
                _kaloSyncService.OrderPaid(order, tx.Amount, tx.Tid);
            }
        }

        return Ok(new { error = 0, message = $"Successfully processed {processedCount} transactions" });
    }

    // Kalo Pay webhook (contract: kalo-pay-gateway/docs/API.md section 4). The signature covers the raw body bytes,
    // so the body is read as-is and never re-serialized before verification.
    [HttpPost("kalopay-webhook")]
    [RequestSizeLimit(256 * 1024)]
    public async Task<IActionResult> HandleKaloPayWebhook(
        [FromHeader(Name = "X-KaloPay-Timestamp")] string? timestamp,
        [FromHeader(Name = "X-KaloPay-Signature")] string? signature,
        CancellationToken cancellationToken)
    {
        // Fail closed: without a configured secret nobody may mark orders paid.
        if (!_kaloPaySettings.IsConfigured || string.IsNullOrWhiteSpace(_kaloPaySettings.WebhookSecret))
        {
            _logger.LogError("[KaloPayWebhook] KaloPaySettings chưa cấu hình: từ chối mọi webhook");
            return StatusCode(503, new { message = "Kalo Pay is not configured" });
        }

        Request.EnableBuffering();
        byte[] rawBody;
        using (var buffer = new MemoryStream())
        {
            await Request.Body.CopyToAsync(buffer, cancellationToken);
            rawBody = buffer.ToArray();
        }
        Request.Body.Position = 0;

        if (!KaloPaySignature.Verify(_kaloPaySettings.WebhookSecret.Trim(), timestamp, signature, rawBody, DateTimeOffset.UtcNow))
        {
            _logger.LogWarning("[KaloPayWebhook] Chữ ký sai hoặc timestamp quá 300 s (không ghi giá trị vào log)");
            return Unauthorized(new { message = "Invalid signature" });
        }

        KaloPayEvent? evt;
        try
        {
            evt = JsonSerializer.Deserialize<KaloPayEvent>(rawBody);
        }
        catch (JsonException)
        {
            return BadRequest(new { message = "Invalid JSON body" });
        }
        if (evt == null)
        {
            return BadRequest(new { message = "Empty body" });
        }

        try
        {
            var outcome = await _kaloPayPaymentService.HandleEventAsync(evt, cancellationToken);
            _logger.LogInformation("[KaloPayWebhook] Sự kiện {EventId} ({Type}): {Outcome}", evt.Id, evt.Type, outcome);
            return Ok(new { received = true, outcome = outcome.ToString() });
        }
        catch (Exception ex)
        {
            // Non-2xx makes Kalo Pay retry later; the event was not recorded because its transaction rolled back.
            _logger.LogError(ex, "[KaloPayWebhook] Xử lý sự kiện {EventId} thất bại", evt.Id);
            return StatusCode(500, new { message = "Processing failed, retry later" });
        }
    }

    [HttpGet("order-status/{idOrOrderNumber}")]
    public async Task<IActionResult> GetOrderStatus(string idOrOrderNumber, CancellationToken cancellationToken, [FromQuery] bool refresh = false)
    {
        var order = await FindOrderAsync(idOrOrderNumber, cancellationToken);

        if (order == null)
        {
            return NotFound(new { message = "Không tìm thấy đơn hàng." });
        }

        // "Tôi đã chuyển" with a late webhook: ask Kalo Pay directly (throttled per payment inside the service).
        if (refresh && order.Status == OrderStatus.Pending && !string.IsNullOrEmpty(order.KaloPayPaymentId) && _kaloPaySettings.IsConfigured)
        {
            try
            {
                if (await _kaloPayPaymentService.RefreshAsync(order.KaloPayPaymentId, cancellationToken))
                {
                    order = await FindOrderAsync(order.Id.ToString(), cancellationToken) ?? order;
                }
            }
            catch (KaloPayException ex)
            {
                _logger.LogWarning("[KaloPay] Hỏi trạng thái payment của đơn {OrderNumber} thất bại: {Error}", order.OrderNumber, ex.Message);
            }
        }

        bool isPaid = order.Status == OrderStatus.Processing || 
                      order.Status == OrderStatus.Confirmed || 
                      order.Status == OrderStatus.Shipped || 
                      order.Status == OrderStatus.Completed;

        return Ok(new
        {
            orderId = order.Id,
            orderNumber = order.OrderNumber,
            status = order.Status.ToString(),
            isPaid,
            total = order.Total,
            note = order.Note,
            createdAt = order.CreatedAt
        });
    }

    // No tracking: the Kalo Pay service updates orders with ExecuteUpdate, which a tracked instance would hide.
    private async Task<Order?> FindOrderAsync(string idOrOrderNumber, CancellationToken cancellationToken)
    {
        if (Guid.TryParse(idOrOrderNumber, out var guidId))
        {
            var byId = await _context.Orders.AsNoTracking().FirstOrDefaultAsync(o => o.Id == guidId, cancellationToken);
            if (byId != null) return byId;
        }

        return await _context.Orders.AsNoTracking()
            .FirstOrDefaultAsync(o => o.OrderNumber.ToUpper() == idOrOrderNumber.ToUpper(), cancellationToken);
    }

    [HttpPost("simulate-casso-payment/{idOrOrderNumber}")]
    public async Task<IActionResult> SimulateCassoPayment(string idOrOrderNumber, CancellationToken cancellationToken)
    {
        if (!SimulationAllowed()) return NotFound();

        Order? order = null;

        if (Guid.TryParse(idOrOrderNumber, out var guidId))
        {
            order = await _context.Orders
                .Include(o => o.Items)
                .FirstOrDefaultAsync(o => o.Id == guidId, cancellationToken);
        }

        if (order == null)
        {
            order = await _context.Orders
                .Include(o => o.Items)
                .FirstOrDefaultAsync(o => o.OrderNumber.ToUpper() == idOrOrderNumber.ToUpper(), cancellationToken);
        }

        if (order == null)
        {
            return NotFound(new { message = "Không tìm thấy đơn hàng để giả lập thanh toán." });
        }

        var fakeTid = $"FT{DateTime.UtcNow:yyMMddHHmmss}{new Random().Next(100, 999)}";
        order.Status = OrderStatus.Processing;
        order.Note = $"[Giả lập thanh toán Casso VietQR thành công: TID={fakeTid} - {order.Total:N0}đ] " + (order.Note ?? "");

        await _context.SaveChangesAsync(cancellationToken);

        // Notify telegram
        _ = _telegramService.SendPaymentSuccessNotificationAsync(order, order.Total, fakeTid, cancellationToken);

        return Ok(new
        {
            success = true,
            message = $"Đã giả lập đối soát Casso thành công cho đơn hàng {order.OrderNumber}!",
            orderId = order.Id,
            orderNumber = order.OrderNumber,
            status = order.Status.ToString(),
            transactionRef = fakeTid
        });
    }

    [HttpPost("test-telegram")]
    public async Task<IActionResult> TestTelegram([FromBody] TestTelegramRequest? request, CancellationToken cancellationToken)
    {
        if (!SimulationAllowed()) return NotFound();

        var message = request?.Message ?? "Đây là tin nhắn kiểm tra kết nối từ hệ thống Kinetic3D.";
        var success = await _telegramService.SendTestMessageAsync(message, cancellationToken);
        return Ok(new
        {
            sent = success,
            message = success 
                ? "Gửi tin nhắn Telegram thành công! Vui lòng kiểm tra nhóm/kênh Telegram của bạn."
                : "Chưa cấu hình Telegram BotToken/ChatId hoặc gửi thất bại. Vui lòng kiểm tra log backend."
        });
    }
}

public class CassoWebhookPayload
{
    public int Error { get; set; }
    public List<CassoTransactionData> Data { get; set; } = new();
}

public class CassoTransactionData
{
    public long Id { get; set; }
    public string Tid { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public decimal CusumBalance { get; set; }
    public string When { get; set; } = string.Empty;
    public string BankSubAccId { get; set; } = string.Empty;
}

public class TestTelegramRequest
{
    public string? Message { get; set; }
}
