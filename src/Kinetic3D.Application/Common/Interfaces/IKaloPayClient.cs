using System.Threading;
using System.Threading.Tasks;
using Kinetic3D.Application.Common.Payments;

namespace Kinetic3D.Application.Common.Interfaces;

/// <summary>Kalo Pay API v1 client. Every failure throws <see cref="KaloPayException"/>.</summary>
public interface IKaloPayClient
{
    Task<KaloPayPayment> CreatePaymentAsync(KaloPayCreatePaymentRequest request, string? idempotencyKey = null, CancellationToken cancellationToken = default);
    Task<KaloPayPayment> GetPaymentAsync(string paymentId, CancellationToken cancellationToken = default);
    Task<KaloPayPayment> CancelPaymentAsync(string paymentId, CancellationToken cancellationToken = default);
}
