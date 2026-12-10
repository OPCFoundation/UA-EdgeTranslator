namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using System;
    using System.Globalization;
    using System.Net;

    /// <summary>Parses and formats IEC 61850 (MMS) server addresses of the form iec61850://host[:port].</summary>
    public static class IEC61850Endpoint
    {
        public const string Scheme = "iec61850";

        /// <summary>The ISO-on-TCP port used by IEC 61850 MMS servers.</summary>
        public const int DefaultPort = 102;

        /// <summary>
        /// Parses iec61850://host[:port][/] or host[:port]. A missing or zero port becomes <see cref="DefaultPort"/>.
        /// IPv6 addresses need brackets, e.g. iec61850://[fd00::1]:102.
        /// </summary>
        public static bool TryParse(string endpoint, out string host, out int port)
        {
            host = null;
            port = DefaultPort;

            if (string.IsNullOrWhiteSpace(endpoint))
            {
                return false;
            }

            endpoint = endpoint.Trim();

            if (endpoint.Contains("://", StringComparison.Ordinal))
            {
                if (!Uri.TryCreate(endpoint, UriKind.Absolute, out Uri uri)
                    || !string.Equals(uri.Scheme, Scheme, StringComparison.OrdinalIgnoreCase)
                    || string.IsNullOrEmpty(uri.IdnHost)
                    || (uri.AbsolutePath != "/" && uri.AbsolutePath.Length > 0)
                    || !string.IsNullOrEmpty(uri.Query))
                {
                    return false;
                }

                host = uri.IdnHost;
                if (uri.Port > 0)
                {
                    port = uri.Port;
                }

                return true;
            }

            return TryParseHostAndPort(endpoint, out host, out port);
        }

        /// <summary>Formats a host and port as iec61850://host:port.</summary>
        public static string ToUri(string host, int port)
        {
            string formattedHost = IPAddress.TryParse(host, out IPAddress address) && address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
                ? "[" + host + "]"
                : host;

            return string.Create(CultureInfo.InvariantCulture, $"{Scheme}://{formattedHost}:{port}");
        }

        private static bool TryParseHostAndPort(string endpoint, out string host, out int port)
        {
            host = null;
            port = DefaultPort;

            string portText = null;

            if (endpoint.StartsWith('['))
            {
                int end = endpoint.IndexOf(']', StringComparison.Ordinal);
                if (end < 0)
                {
                    return false;
                }

                host = endpoint[1..end];
                string rest = endpoint[(end + 1)..];
                if (rest.Length > 0)
                {
                    if (rest[0] != ':')
                    {
                        host = null;
                        return false;
                    }

                    portText = rest[1..];
                }
            }
            else
            {
                int colon = endpoint.IndexOf(':', StringComparison.Ordinal);
                if (colon >= 0 && endpoint.IndexOf(':', colon + 1) >= 0)
                {
                    // a bare IPv6 address without a port
                    host = endpoint;
                }
                else if (colon >= 0)
                {
                    host = endpoint[..colon];
                    portText = endpoint[(colon + 1)..];
                }
                else
                {
                    host = endpoint;
                }
            }

            if (string.IsNullOrWhiteSpace(host) || host.Contains('/', StringComparison.Ordinal))
            {
                host = null;
                return false;
            }

            if (!string.IsNullOrEmpty(portText))
            {
                if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) || parsed > 65535)
                {
                    host = null;
                    return false;
                }

                if (parsed > 0)
                {
                    port = parsed;
                }
            }

            return true;
        }
    }
}
