namespace Opc.Ua.Edge.Translator
{
    using Microsoft.Extensions.Hosting.WindowsServices;
    using Microsoft.Win32;
    using System;
    using System.IO;
    using System.Runtime.Versioning;

    /// <summary>
    /// Prepares the process when UA Edge Translator runs as a Windows service (as installed
    /// by the Windows MSI). The service control manager starts services in the system
    /// directory without the translator's environment variables, so the working directory
    /// is moved to the installation folder (every runtime path is relative to it) and the
    /// environment variables configured for the service are loaded from the registry.
    /// </summary>
    public static class WindowsServiceHost
    {
        /// <summary>Name the MSI registers the Windows service under.</summary>
        public const string ServiceName = "UAEdgeTranslator";

        /// <summary>
        /// Registry key below HKEY_LOCAL_MACHINE whose string values (name = variable name,
        /// data = value) are applied to the environment of the service.
        /// </summary>
        public const string EnvironmentKeyPath = @"SOFTWARE\OPC Foundation\UA Edge Translator\Environment";

        /// <summary>True when the process was started by the Windows service control manager.</summary>
        public static bool IsWindowsService => OperatingSystem.IsWindows() && WindowsServiceHelpers.IsWindowsService();

        /// <summary>Number of environment variables <see cref="PrepareProcess"/> loaded from the registry.</summary>
        public static int RegistryEnvironmentCount { get; private set; }

        /// <summary>
        /// Moves the working directory to the installation folder and applies the registry
        /// environment when running as a Windows service; does nothing otherwise. Must run
        /// before anything resolves a runtime path or reads the environment.
        /// </summary>
        public static void PrepareProcess()
        {
            if (!IsWindowsService || !OperatingSystem.IsWindows())
            {
                return;
            }

            Directory.SetCurrentDirectory(AppContext.BaseDirectory);

            using RegistryKey key = Registry.LocalMachine.OpenSubKey(EnvironmentKeyPath);
            RegistryEnvironmentCount = ApplyEnvironment(key);
        }

        /// <summary>
        /// Sets an environment variable for every non-empty string value of <paramref name="key"/>
        /// and returns how many were set. The registry values win over inherited variables.
        /// </summary>
        [SupportedOSPlatform("windows")]
        public static int ApplyEnvironment(RegistryKey key)
        {
            if (key == null)
            {
                return 0;
            }

            int applied = 0;
            foreach (string name in key.GetValueNames())
            {
                // The unnamed default value is not a variable.
                if (string.IsNullOrEmpty(name))
                {
                    continue;
                }

                if (key.GetValue(name) is string value && !string.IsNullOrEmpty(value))
                {
                    Environment.SetEnvironmentVariable(name, value);
                    applied++;
                }
            }

            return applied;
        }
    }
}
