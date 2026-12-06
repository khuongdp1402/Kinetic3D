using System;

namespace Kinetic3D.Infrastructure.Settings
{
    public class KaloPaySettings
    {
        // All strings on purpose: docker-compose passes empty values when unset, and binding "" to a bool would throw.
        public string BaseUrl { get; set; } = string.Empty;
        public string ApiKey { get; set; } = string.Empty;
        public string WebhookSecret { get; set; } = string.Empty;
        public string Livemode { get; set; } = string.Empty;

        /// <summary>True when any value is set: then every value must be valid (checked at startup).</summary>
        public bool IsConfigured =>
            !string.IsNullOrWhiteSpace(BaseUrl)
            || !string.IsNullOrWhiteSpace(ApiKey)
            || !string.IsNullOrWhiteSpace(WebhookSecret)
            || !string.IsNullOrWhiteSpace(Livemode);

        public bool IsLivemode => bool.TryParse(Livemode?.Trim(), out var live) && live;

        /// <summary>Throws with the name of the first missing/invalid value. Never includes secret values.</summary>
        public void Validate()
        {
            if (!Uri.TryCreate(BaseUrl?.Trim(), UriKind.Absolute, out var baseUri)
                || (baseUri.Scheme != Uri.UriSchemeHttps && baseUri.Scheme != Uri.UriSchemeHttp))
            {
                throw new InvalidOperationException("KaloPaySettings:BaseUrl must be an absolute http(s) URL (KALOPAY_BASE_URL).");
            }

            var apiKey = ApiKey?.Trim() ?? string.Empty;
            var isLiveKey = apiKey.StartsWith("kp_live_", StringComparison.Ordinal);
            var isTestKey = apiKey.StartsWith("kp_test_", StringComparison.Ordinal);
            if (!isLiveKey && !isTestKey)
            {
                throw new InvalidOperationException("KaloPaySettings:ApiKey must start with kp_live_ or kp_test_ (KALOPAY_API_KEY).");
            }

            if (string.IsNullOrWhiteSpace(WebhookSecret))
            {
                throw new InvalidOperationException("KaloPaySettings:WebhookSecret is missing (KALOPAY_WEBHOOK_SECRET).");
            }

            if (!bool.TryParse(Livemode?.Trim(), out var live))
            {
                throw new InvalidOperationException("KaloPaySettings:Livemode must be true or false (KALOPAY_LIVEMODE).");
            }

            if (live != isLiveKey)
            {
                throw new InvalidOperationException(
                    "KaloPaySettings:Livemode does not match the API key type: use a kp_live_ key with Livemode=true, a kp_test_ key with Livemode=false.");
            }
        }
    }
}
