namespace Kinetic3D.Infrastructure.Settings
{
    public class KaloSettings
    {
        // All strings on purpose: docker-compose passes empty values when unset, and binding "" to an int would throw.
        public string BaseUrl { get; set; } = string.Empty;
        public string AccountId { get; set; } = string.Empty;
        public string ApiToken { get; set; } = string.Empty;
        public string InboxId { get; set; } = string.Empty;
    }
}
