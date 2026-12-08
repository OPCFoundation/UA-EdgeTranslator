namespace Opc.Ua.Edge.Translator
{
    using System;
    using System.Globalization;
    using System.Reflection;

    /// <summary>
    /// The product version of UA Edge Translator and its protocol drivers:
    /// <c>major.minor.patch.build</c>, where the build number is passed by CI as
    /// <c>/p:BuildNumber</c> (the GitHub run number) and is 0 for local builds.
    /// The version is read from the assembly file version, which carries the build number;
    /// the assembly version deliberately stays <c>major.minor.patch.0</c> so drivers
    /// built in a different run still bind to the server's interfaces.
    /// </summary>
    public static class AppVersion
    {
        private static readonly Lazy<string> s_version = new(() => Of(typeof(AppVersion).Assembly));
        private static readonly Lazy<string> s_commit = new(() => CommitOf(typeof(AppVersion).Assembly));

        /// <summary>The full version of UA Edge Translator, for example "1.3.0.42".</summary>
        public static string Version => s_version.Value;

        /// <summary>The build number, the last part of <see cref="Version"/>.</summary>
        public static string BuildNumber => BuildNumberOf(Version);

        /// <summary>The short commit hash the build was made from, or empty when unknown.</summary>
        public static string Commit => s_commit.Value;

        /// <summary>
        /// The full version with the build number of an assembly, for example a protocol
        /// driver's; empty when it has no version.
        /// </summary>
        public static string Of(Assembly assembly)
        {
            ArgumentNullException.ThrowIfNull(assembly);

            string fileVersion = assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version;
            if (System.Version.TryParse(fileVersion, out Version parsed))
            {
                return parsed.ToString(parsed.Revision >= 0 ? 4 : parsed.Build >= 0 ? 3 : 2);
            }

            return assembly.GetName().Version?.ToString() ?? string.Empty;
        }

        /// <summary>The build number (the last of four version parts), "0" when there is none.</summary>
        public static string BuildNumberOf(string version)
        {
            return System.Version.TryParse(version, out Version parsed) && parsed.Revision >= 0
                ? parsed.Revision.ToString(CultureInfo.InvariantCulture)
                : "0";
        }

        // The informational version is "<version>+<commit>" when the SDK knew the commit.
        private static string CommitOf(Assembly assembly)
        {
            string informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            int plus = informational?.IndexOf('+', StringComparison.Ordinal) ?? -1;
            if (informational is null || plus < 0 || plus >= informational.Length - 1)
            {
                return string.Empty;
            }

            string commit = informational[(plus + 1)..];
            return commit.Length > 7 ? commit[..7] : commit;
        }
    }
}
