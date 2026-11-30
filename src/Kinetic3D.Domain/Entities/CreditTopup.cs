using System;
using Kinetic3D.Domain.Enums;

namespace Kinetic3D.Domain.Entities
{
    /// <summary>
    /// A credit purchase paid through Kalo Pay. Credits are added to the user only when the Kalo Pay webhook
    /// (or a status refresh) reports the payment as paid with the full amount.
    /// </summary>
    public class CreditTopup
    {
        public Guid Id { get; set; }
        public Guid UserId { get; set; }
        public string PackageId { get; set; } = string.Empty;
        public int Credits { get; set; }
        public decimal AmountVnd { get; set; }
        // Sent to Kalo Pay as order_ref.
        public string TopupCode { get; set; } = string.Empty;
        public CreditTopupStatus Status { get; set; } = CreditTopupStatus.Pending;
        public string? KaloPayPaymentId { get; set; }
        public string? KaloPayCode { get; set; }
        public string? KaloPayCheckoutUrl { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime? PaidAt { get; set; }
    }
}
