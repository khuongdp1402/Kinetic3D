using System;
using Kinetic3D.Application.Common.Payments;

namespace Kinetic3D.Infrastructure.Settings
{
    public class PaymentSettings
    {
        // "Casso" (default) or "KaloPay"; validated at startup by DependencyInjection.
        public string Provider { get; set; } = PaymentProviders.Casso;

        public bool IsKaloPay => string.Equals(Provider?.Trim(), PaymentProviders.KaloPay, StringComparison.OrdinalIgnoreCase);

        /// <summary>Canonical provider name for API responses.</summary>
        public string ProviderName => IsKaloPay ? PaymentProviders.KaloPay : PaymentProviders.Casso;
    }
}
