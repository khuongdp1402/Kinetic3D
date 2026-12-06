using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Kinetic3D.Application.Common.Interfaces;
using Kinetic3D.Application.Common.Payments;
using Kinetic3D.Domain.Entities;
using Kinetic3D.Domain.Enums;
using Kinetic3D.Infrastructure.Persistence;
using Kinetic3D.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Kinetic3D.Infrastructure.Services;

/// <summary>
/// Kalo Pay side of checkout: creates payments for orders and credit top-ups, and applies paid payments.
/// Paid state is applied with conditional updates (WHERE Status = Pending) inside a transaction, so a webhook
/// re-delivery or a concurrent status refresh can never move an order twice or grant credits twice.
/// </summary>
public class KaloPayPaymentService : IKaloPayPaymentService
{
    private const string LogPrefix = "[KaloPay]";
    private static readonly TimeSpan RefreshThrottle = TimeSpan.FromSeconds(10);

    private readonly ApplicationDbContext _db;
    private readonly IKaloPayClient _client;
    private readonly ITelegramNotificationService _telegramService;
    private readonly IKaloSyncService _kaloSyncService;
    private readonly KaloPaySettings _settings;
    private readonly IMemoryCache _cache;
    private readonly ILogger<KaloPayPaymentService> _logger;

    public KaloPayPaymentService(
        ApplicationDbContext db,
        IKaloPayClient client,
        ITelegramNotificationService telegramService,
        IKaloSyncService kaloSyncService,
        IOptions<KaloPaySettings> settings,
        IMemoryCache cache,
        ILogger<KaloPayPaymentService> logger)
    {
        _db = db;
        _client = client;
        _telegramService = telegramService;
        _kaloSyncService = kaloSyncService;
        _settings = settings.Value;
        _cache = cache;
        _logger = logger;
    }

    public async Task<KaloPayCheckoutDto> CreateOrderPaymentAsync(Guid orderId, CancellationToken cancellationToken = default)
    {
        var order = await _db.Orders.FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken)
                    ?? throw new InvalidOperationException($"Order {orderId} not found.");
        if (order.Status != OrderStatus.Pending)
        {
            throw new InvalidOperationException($"Order {order.OrderNumber} is not pending.");
        }

        var amount = ToVnd(order.Total);
        var payment = await _client.CreatePaymentAsync(new KaloPayCreatePaymentRequest
        {
            Amount = amount,
            OrderRef = order.OrderNumber,
            Description = Truncate($"Kinetic3D - đơn hàng {order.OrderNumber}", 140),
            Metadata = new Dictionary<string, string> { ["order_id"] = order.Id.ToString() }
        }, $"order:{order.OrderNumber}", cancellationToken);
        EnsureMatches(payment, amount, order.OrderNumber);

        order.KaloPayPaymentId = payment.Id;
        order.KaloPayCode = payment.Code;
        order.KaloPayCheckoutUrl = payment.CheckoutUrl;
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("{Prefix} Đã tạo payment {PaymentId} (mã {Code}) cho đơn {OrderNumber}", LogPrefix, payment.Id, payment.Code, order.OrderNumber);
        return KaloPayCheckoutDto.From(payment);
    }

    public async Task<KaloPayCheckoutDto> CreateTopupPaymentAsync(CreditTopup topup, string description, CancellationToken cancellationToken = default)
    {
        var amount = ToVnd(topup.AmountVnd);
        var payment = await _client.CreatePaymentAsync(new KaloPayCreatePaymentRequest
        {
            Amount = amount,
            OrderRef = topup.TopupCode,
            Description = Truncate(description, 140),
            Metadata = new Dictionary<string, string>
            {
                ["user_id"] = topup.UserId.ToString(),
                ["package_id"] = topup.PackageId
            }
        }, $"topup:{topup.TopupCode}", cancellationToken);
        EnsureMatches(payment, amount, topup.TopupCode);

        topup.KaloPayPaymentId = payment.Id;
        topup.KaloPayCode = payment.Code;
        topup.KaloPayCheckoutUrl = payment.CheckoutUrl;
        _db.CreditTopups.Add(topup);
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("{Prefix} Đã tạo payment {PaymentId} (mã {Code}) cho nạp credit {TopupCode}", LogPrefix, payment.Id, payment.Code, topup.TopupCode);
        return KaloPayCheckoutDto.From(payment);
    }

    public async Task<KaloPayEventOutcome> HandleEventAsync(KaloPayEvent evt, CancellationToken cancellationToken = default)
    {
        var payment = evt.Data?.Payment;
        if (string.IsNullOrWhiteSpace(evt.Id) || payment == null || string.IsNullOrWhiteSpace(payment.Id))
        {
            _logger.LogWarning("{Prefix} Webhook thiếu id sự kiện hoặc payment: bỏ qua", LogPrefix);
            return KaloPayEventOutcome.Ignored;
        }

        if (await _db.PaymentWebhookEvents.AnyAsync(e => e.EventId == evt.Id, cancellationToken))
        {
            _logger.LogInformation("{Prefix} Sự kiện {EventId} đã xử lý trước đó: bỏ qua", LogPrefix, evt.Id);
            return KaloPayEventOutcome.Duplicate;
        }

        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);
        _db.PaymentWebhookEvents.Add(new PaymentWebhookEvent
        {
            EventId = evt.Id,
            Type = evt.Type,
            PaymentId = payment.Id,
            ReceivedAt = DateTime.UtcNow
        });
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // A concurrent delivery of the same event won the insert; the transaction is rolled back on dispose.
            _logger.LogInformation("{Prefix} Sự kiện {EventId} đang được xử lý song song: bỏ qua", LogPrefix, evt.Id);
            return KaloPayEventOutcome.Duplicate;
        }

        var result = await ApplyAsync(evt.Type, payment, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        Notify(result);
        return result.Outcome;
    }

    public async Task<bool> RefreshAsync(string paymentId, CancellationToken cancellationToken = default)
    {
        // Public status polling must not burn the 120 requests/minute of the API key.
        var cacheKey = $"kalopay:refresh:{paymentId}";
        if (_cache.TryGetValue(cacheKey, out _)) return false;
        _cache.Set(cacheKey, true, RefreshThrottle);

        var payment = await _client.GetPaymentAsync(paymentId, cancellationToken);
        if (payment.Status != KaloPayStatuses.Paid) return true;

        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);
        var result = await ApplyAsync(KaloPayEventTypes.PaymentPaid, payment, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        Notify(result);
        return true;
    }

    private async Task<ApplyResult> ApplyAsync(string eventType, KaloPayPayment payment, CancellationToken cancellationToken)
    {
        if (payment.Livemode != _settings.IsLivemode)
        {
            _logger.LogWarning("{Prefix} Payment {PaymentId} có livemode={Livemode} khác cấu hình: bỏ qua", LogPrefix, payment.Id, payment.Livemode);
            return ApplyResult.Of(KaloPayEventOutcome.Ignored);
        }

        // Both the order_ref and the stored payment id must match: a payment created for another order (or a stale
        // payment of the same order) never moves this order.
        var order = await _db.Orders
            .AsNoTracking()
            .Include(o => o.Items)
            .FirstOrDefaultAsync(o => o.OrderNumber == payment.OrderRef && o.KaloPayPaymentId == payment.Id, cancellationToken);
        if (order != null) return await ApplyToOrderAsync(eventType, payment, order, cancellationToken);

        var topup = await _db.CreditTopups
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.TopupCode == payment.OrderRef && t.KaloPayPaymentId == payment.Id, cancellationToken);
        if (topup != null) return await ApplyToTopupAsync(eventType, payment, topup, cancellationToken);

        _logger.LogWarning("{Prefix} Không tìm thấy đơn/nạp credit cho payment {PaymentId}, order_ref {OrderRef} ({EventType})",
            LogPrefix, payment.Id, payment.OrderRef, eventType);
        return ApplyResult.Of(KaloPayEventOutcome.NotFound);
    }

    private async Task<ApplyResult> ApplyToOrderAsync(string eventType, KaloPayPayment payment, Order order, CancellationToken cancellationToken)
    {
        if (eventType != KaloPayEventTypes.PaymentPaid)
        {
            _logger.LogInformation("{Prefix} Đơn {OrderNumber}: {EventType}, đã nhận {Received}/{Total}",
                LogPrefix, order.OrderNumber, eventType, payment.AmountReceived, order.Total);
            if (eventType == KaloPayEventTypes.PaymentUnderpaid || eventType == KaloPayEventTypes.PaymentExpired)
            {
                await PrependOrderNoteIfPendingAsync(order,
                    $"[Kalo Pay {payment.Code}: {payment.Status}, đã nhận {FormatVnd(payment.AmountReceived)}/{FormatVnd(order.Total)}] ",
                    cancellationToken);
            }
            return ApplyResult.Of(KaloPayEventOutcome.Ignored);
        }

        // Never trust the status alone.
        if (payment.AmountReceived < order.Total)
        {
            _logger.LogWarning("{Prefix} Đơn {OrderNumber}: payment.paid nhưng amount_received {Received} < tổng {Total}: không chuyển trạng thái",
                LogPrefix, order.OrderNumber, payment.AmountReceived, order.Total);
            await PrependOrderNoteIfPendingAsync(order,
                $"[Kalo Pay {payment.Code}: báo paid nhưng chỉ nhận {FormatVnd(payment.AmountReceived)}/{FormatVnd(order.Total)}] ",
                cancellationToken);
            return ApplyResult.Of(KaloPayEventOutcome.Ignored);
        }

        var transactionRef = TransactionRef(payment);
        var paidAt = (payment.PaidAt ?? DateTimeOffset.UtcNow).ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
        var lateFlag = payment.PaidLate ? ", trả trễ" : string.Empty;
        var note = $"[Đã TT Kalo Pay: {payment.Code} - {FormatVnd(payment.AmountReceived)} lúc {paidAt}, ref {transactionRef}{lateFlag}] " + (order.Note ?? "");

        var updated = await _db.Orders
            .Where(o => o.Id == order.Id && o.Status == OrderStatus.Pending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(o => o.Status, OrderStatus.Processing)
                .SetProperty(o => o.Note, note), cancellationToken);
        if (updated == 0)
        {
            _logger.LogInformation("{Prefix} Đơn {OrderNumber} không còn Pending (đã xử lý hoặc đã hủy): bỏ qua payment {PaymentId}",
                LogPrefix, order.OrderNumber, payment.Id);
            return ApplyResult.Of(KaloPayEventOutcome.AlreadyApplied);
        }

        order.Status = OrderStatus.Processing;
        order.Note = note;
        _logger.LogInformation("{Prefix} Đơn {OrderNumber} đã thanh toán qua Kalo Pay ({PaymentId})", LogPrefix, order.OrderNumber, payment.Id);
        return new ApplyResult(KaloPayEventOutcome.Applied, order, payment.AmountReceived, transactionRef);
    }

    private async Task<ApplyResult> ApplyToTopupAsync(string eventType, KaloPayPayment payment, CreditTopup topup, CancellationToken cancellationToken)
    {
        if (eventType == KaloPayEventTypes.PaymentExpired)
        {
            await _db.CreditTopups
                .Where(t => t.Id == topup.Id && t.Status == CreditTopupStatus.Pending)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, CreditTopupStatus.Expired), cancellationToken);
        }
        if (eventType != KaloPayEventTypes.PaymentPaid)
        {
            _logger.LogInformation("{Prefix} Nạp credit {TopupCode}: {EventType}, đã nhận {Received}/{Amount}",
                LogPrefix, topup.TopupCode, eventType, payment.AmountReceived, topup.AmountVnd);
            return ApplyResult.Of(KaloPayEventOutcome.Ignored);
        }

        if (payment.AmountReceived < topup.AmountVnd)
        {
            _logger.LogWarning("{Prefix} Nạp credit {TopupCode}: amount_received {Received} < {Amount}: không cộng credit",
                LogPrefix, topup.TopupCode, payment.AmountReceived, topup.AmountVnd);
            return ApplyResult.Of(KaloPayEventOutcome.Ignored);
        }

        // An expired top-up paid late still gets its credits: the money is already in the account.
        DateTime? now = DateTime.UtcNow;
        var updated = await _db.CreditTopups
            .Where(t => t.Id == topup.Id && (t.Status == CreditTopupStatus.Pending || t.Status == CreditTopupStatus.Expired))
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.Status, CreditTopupStatus.Paid)
                .SetProperty(t => t.PaidAt, now), cancellationToken);
        if (updated == 0)
        {
            _logger.LogInformation("{Prefix} Nạp credit {TopupCode} đã cộng trước đó: bỏ qua", LogPrefix, topup.TopupCode);
            return ApplyResult.Of(KaloPayEventOutcome.AlreadyApplied);
        }

        var credits = topup.Credits;
        var users = await _db.Users
            .Where(u => u.Id == topup.UserId)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.Credits, u => u.Credits + credits), cancellationToken);
        if (users == 0)
        {
            // Rolls the whole transaction back: the payment stays retryable instead of being marked paid without credits.
            throw new InvalidOperationException($"User {topup.UserId} of top-up {topup.TopupCode} not found.");
        }

        _logger.LogInformation("{Prefix} Đã cộng {Credits} credit cho nạp {TopupCode} ({PaymentId})", LogPrefix, credits, topup.TopupCode, payment.Id);
        return ApplyResult.Of(KaloPayEventOutcome.Applied);
    }

    private async Task PrependOrderNoteIfPendingAsync(Order order, string prefix, CancellationToken cancellationToken)
    {
        var note = prefix + (order.Note ?? "");
        await _db.Orders
            .Where(o => o.Id == order.Id && o.Status == OrderStatus.Pending)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.Note, note), cancellationToken);
    }

    // Runs only after commit, like the Casso path: notification failures never undo a payment.
    private void Notify(ApplyResult result)
    {
        if (result.Outcome != KaloPayEventOutcome.Applied || result.PaidOrder == null) return;

        _ = _telegramService.SendPaymentSuccessNotificationAsync(result.PaidOrder, result.Amount, result.TransactionRef!, CancellationToken.None);
        _kaloSyncService.OrderPaid(result.PaidOrder, result.Amount, result.TransactionRef!);
    }

    private void EnsureMatches(KaloPayPayment payment, long amount, string orderRef)
    {
        if (payment.Livemode != _settings.IsLivemode || payment.Amount != amount || payment.OrderRef != orderRef)
        {
            throw new KaloPayException(200, "unexpected_payment",
                $"payment {payment.Id} does not match the request (livemode/amount/order_ref)");
        }
    }

    private static string TransactionRef(KaloPayPayment payment) =>
        payment.Transactions?.LastOrDefault(t => !string.IsNullOrWhiteSpace(t.BankReference))?.BankReference ?? payment.Id;

    private static long ToVnd(decimal amount) => (long)Math.Round(amount, MidpointRounding.AwayFromZero);

    private static string FormatVnd(decimal amount) =>
        ToVnd(amount).ToString("N0", CultureInfo.InvariantCulture).Replace(",", ".") + "đ";

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max];

    private sealed record ApplyResult(KaloPayEventOutcome Outcome, Order? PaidOrder, decimal Amount, string? TransactionRef)
    {
        public static ApplyResult Of(KaloPayEventOutcome outcome) => new(outcome, null, 0, null);
    }
}
