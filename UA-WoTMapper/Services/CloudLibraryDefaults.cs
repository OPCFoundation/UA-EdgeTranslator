namespace WotOpcUaMapper.Services
{
    /// <summary>
    /// The server-wide UA Cloud Library account, from the CLOUDLIB_URL, CLOUDLIB_USERNAME and
    /// CLOUDLIB_PASSWORD environment variables (or UA Edge Translator's UACLURL, UACLUsername and
    /// UACLPassword). It is used for every user who has not entered credentials of their own on
    /// the Settings page, so nodesets and companion models can be downloaded without that step.
    /// The password stays on the server.
    /// </summary>
    public sealed class CloudLibraryDefaults
    {
        public const string DefaultUrl = "https://uacloudlibrary.opcfoundation.org";

        public CloudLibraryDefaults(IConfiguration configuration)
        {
            ArgumentNullException.ThrowIfNull(configuration);

            Url = First(configuration, "CLOUDLIB_URL", "UACLURL") ?? DefaultUrl;
            UserName = First(configuration, "CLOUDLIB_USERNAME", "UACLUsername") ?? string.Empty;
            Password = First(configuration, "CLOUDLIB_PASSWORD", "UACLPassword") ?? string.Empty;
        }

        public string Url { get; }

        public string UserName { get; }

        public string Password { get; }

        /// <summary>True when a server-wide account (user name and password) is configured.</summary>
        public bool HasCredentials => !string.IsNullOrWhiteSpace(UserName) && !string.IsNullOrWhiteSpace(Password);

        private static string? First(IConfiguration configuration, params string[] keys)
            => keys.Select(k => configuration[k]?.Trim()).FirstOrDefault(v => !string.IsNullOrEmpty(v));
    }
}
