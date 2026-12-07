using Microsoft.AspNetCore.Components.Server.ProtectedBrowserStorage;
using WotOpcUaMapper.Models;

namespace WotOpcUaMapper.Services
{
    /// <summary>
    /// Holds <see cref="AppSettings"/> (Cloud Library URL and credentials) for the current user.
    /// Registered as scoped so that each user configures their own Cloud Library instance and
    /// credentials without seeing or affecting other users. Settings are persisted to the
    /// browser's protected session storage, so they survive a page refresh (F5) while remaining
    /// isolated per user and are never written to shared server-side storage.
    /// </summary>
    public class SettingsService
    {
        private const string StorageKey = "wotmapper.cloudlibrary.settings";

        private readonly ProtectedSessionStorage _storage;
        private readonly CloudLibraryDefaults _defaults;
        private readonly object _lock = new();
        private AppSettings _settings;

        public SettingsService(ProtectedSessionStorage storage, CloudLibraryDefaults defaults)
        {
            _storage = storage;
            _defaults = defaults;
            _settings = new AppSettings { CloudLibraryUrl = defaults.Url };
        }

        /// <summary>True once <see cref="HydrateAsync"/> has attempted to load stored settings.</summary>
        public bool Hydrated { get; private set; }

        /// <summary>True when a server-wide Cloud Library account is configured (see <see cref="CloudLibraryDefaults"/>).</summary>
        public bool HasServerAccount => _defaults.HasCredentials;

        /// <summary>
        /// The Cloud Library settings to connect with: the user's own when they entered a user
        /// name and password, otherwise the server-wide account when one is configured.
        /// </summary>
        public AppSettings Effective
        {
            get
            {
                AppSettings user = Current;
                if ((!string.IsNullOrWhiteSpace(user.UserName) && !string.IsNullOrWhiteSpace(user.Password)) || !_defaults.HasCredentials)
                {
                    return user;
                }

                return new AppSettings
                {
                    CloudLibraryUrl = _defaults.Url,
                    UserName = _defaults.UserName,
                    Password = _defaults.Password
                };
            }
        }

        /// <summary>The settings the user entered on the Settings page (without the server-wide account).</summary>
        public AppSettings Current
        {
            get
            {
                lock (_lock)
                {
                    // return a copy so callers can edit without mutating the stored instance
                    return new AppSettings
                    {
                        CloudLibraryUrl = _settings.CloudLibraryUrl,
                        UserName = _settings.UserName,
                        Password = _settings.Password
                    };
                }
            }
        }

        /// <summary>
        /// Loads any previously saved settings from the browser's session storage into memory.
        /// Must be called from a component after the first interactive render (JS interop is not
        /// available earlier). Safe to call repeatedly; only the first call reads storage.
        /// </summary>
        public async Task HydrateAsync()
        {
            if (Hydrated)
            {
                return;
            }

            try
            {
                var result = await _storage.GetAsync<AppSettings>(StorageKey);
                if (result.Success && result.Value != null)
                {
                    lock (_lock)
                    {
                        _settings = result.Value;
                    }
                }
            }
            catch
            {
                // No/invalid stored settings; keep the in-memory defaults.
            }
            finally
            {
                Hydrated = true;
            }
        }

        /// <summary>
        /// Stores the given settings in memory for this session and persists them to the browser's
        /// session storage so they survive a page refresh.
        /// </summary>
        public async Task SaveAsync(AppSettings settings)
        {
            lock (_lock)
            {
                _settings = settings;
            }

            await _storage.SetAsync(StorageKey, settings);
        }
    }
}
