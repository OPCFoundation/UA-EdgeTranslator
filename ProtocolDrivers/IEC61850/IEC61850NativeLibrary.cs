namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using IEC61850.Client;
    using System;
    using System.IO;
    using System.Reflection;
    using System.Runtime.InteropServices;
    using System.Threading;

    /// <summary>
    /// Loads the native libiec61850 library that ships with the driver under
    /// runtimes/&lt;rid&gt;/native, matching the operating system and the
    /// architecture of the running process.
    /// </summary>
    /// <remarks>
    /// The driver is a plug-in loaded from drivers/iec61850, and its deps.json
    /// does not describe the native assets, so the default probing would only
    /// look next to the assembly and, on Windows, for "iec61850.dll" there.
    /// </remarks>
    public static class IEC61850NativeLibrary
    {
        /// <summary>The library name used by all P/Invoke declarations of the libiec61850 wrapper.</summary>
        public const string LibraryName = "iec61850";

        private static int _registered;

        /// <summary>Registers the resolver for the driver assembly. Safe to call repeatedly.</summary>
        public static void Register()
        {
            if (Interlocked.Exchange(ref _registered, 1) == 0)
            {
                NativeLibrary.SetDllImportResolver(typeof(IEC61850NativeLibrary).Assembly, Resolve);
            }
        }

        /// <summary>Creates a client connection after making sure the native library can be resolved.</summary>
        public static IedConnection CreateConnection()
        {
            Register();
            return new IedConnection();
        }

        /// <summary>The path of the bundled native library for the current process, relative to the driver folder.</summary>
        public static string CurrentRelativePath => GetRelativePath(CurrentOSPlatform, RuntimeInformation.ProcessArchitecture);

        /// <summary>The path of the bundled native library for an operating system and process architecture, relative to the driver folder.</summary>
        public static string GetRelativePath(OSPlatform os, Architecture architecture)
        {
            string rid;
            string fileName;

            if (os == OSPlatform.Windows)
            {
                rid = "win";
                fileName = LibraryName + ".dll";
            }
            else if (os == OSPlatform.OSX)
            {
                rid = "osx";
                fileName = "lib" + LibraryName + ".dylib";
            }
            else
            {
                rid = "linux";
                fileName = "lib" + LibraryName + ".so";
            }

            return Path.Combine("runtimes", rid + "-" + architecture.ToString().ToLowerInvariant(), "native", fileName);
        }

        private static OSPlatform CurrentOSPlatform
        {
            get
            {
                if (OperatingSystem.IsWindows())
                {
                    return OSPlatform.Windows;
                }

                return OperatingSystem.IsMacOS() ? OSPlatform.OSX : OSPlatform.Linux;
            }
        }

        private static IntPtr Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
        {
            if (!string.Equals(libraryName, LibraryName, StringComparison.Ordinal))
            {
                return IntPtr.Zero;
            }

            string directory = Path.GetDirectoryName(assembly.Location);
            if (!string.IsNullOrEmpty(directory))
            {
                string path = Path.Combine(directory, CurrentRelativePath);
                if (File.Exists(path) && NativeLibrary.TryLoad(path, out IntPtr handle))
                {
                    return handle;
                }
            }

            // fall back to the default probing, e.g. for a library installed on the system
            return IntPtr.Zero;
        }
    }
}
