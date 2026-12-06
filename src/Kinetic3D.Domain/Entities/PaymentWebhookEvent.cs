using System;

namespace Kinetic3D.Domain.Entities
{
    /// <summary>Kalo Pay webhook event already handled (primary key = evt.id), so re-deliveries are skipped.</summary>
    public class PaymentWebhookEvent
    {
        public string EventId { get; set; } = string.Empty;
        public string Type { get; set; } = string.Empty;
        public string? PaymentId { get; set; }
        public DateTime ReceivedAt { get; set; } = DateTime.UtcNow;
    }
}
