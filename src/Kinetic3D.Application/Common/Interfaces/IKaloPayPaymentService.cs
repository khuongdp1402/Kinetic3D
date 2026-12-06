using System;
using System.Threading;
using System.Threading.Tasks;
using Kinetic3D.Application.Common.Payments;
using Kinetic3D.Domain.Entities;

namespace Kinetic3D.Application.Common.Interfaces;

public enum KaloPayEventOutcome
{
    Applied,
    Duplicate,
    AlreadyApplied,
    Ignored,
    NotFound
}

/// <summary>Creates Kalo Pay payments for orders/top-ups and applies paid payments (webhook or status refresh).</summary>
public interface IKaloPayPaymentService
{
    /// <summary>Creates (or reuses, same order_ref + amount) the payment of a pending order and stores its id/code/url on the order.</summary>
    Task<KaloPayCheckoutDto> CreateOrderPaymentAsync(Guid orderId, CancellationToken cancellationToken = default);

    /// <summary>Creates the payment of a new top-up, stores its id/code/url and saves the top-up.</summary>
    Task<KaloPayCheckoutDto> CreateTopupPaymentAsync(CreditTopup topup, string description, CancellationToken cancellationToken = default);

    /// <summary>Handles one verified webhook event exactly once (by event id).</summary>
    Task<KaloPayEventOutcome> HandleEventAsync(KaloPayEvent evt, CancellationToken cancellationToken = default);

    /// <summary>
    /// Asks Kalo Pay for the payment's current state and applies it when paid (late webhook). Throttled per payment;
    /// returns false when throttled.
    /// </summary>
    Task<bool> RefreshAsync(string paymentId, CancellationToken cancellationToken = default);
}
