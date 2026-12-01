namespace Opc.Ua.Edge.Translator.ProtocolDrivers.OpcClassic
{
    using System;
    using System.Collections.Generic;
    using System.Text;
    using System.Text.RegularExpressions;

    /// <summary>
    /// The server URI of the W3C WoT OPC Classic bindings (opcda, opcae, opchda):
    /// <c>{scheme}://localhost/{progid|clsid}/</c>.
    /// </summary>
    public sealed class OpcClassicServer
    {
        public OpcClassicServer(string scheme, string serverId, Guid? clsid, bool isLegacy)
        {
            Scheme = scheme;
            ServerId = serverId;
            Clsid = clsid;
            IsLegacy = isLegacy;
        }

        /// <summary>The scheme of the binding, such as <c>opcda</c>, also when the URI used a legacy scheme.</summary>
        public string Scheme { get; }

        /// <summary>The ProgID, or the CLSID in its 36-character registry form without braces.</summary>
        public string ServerId { get; }

        /// <summary>The CLSID when the server is identified by one, otherwise null.</summary>
        public Guid? Clsid { get; }

        /// <summary>True when the URI was written for the driver before the binding (for example <c>opc.da://host/ProgID</c>).</summary>
        public bool IsLegacy { get; }

        /// <summary>The server URI in the form the binding defines, with the trailing slash.</summary>
        public string Uri => Scheme + "://" + OpcClassicUri.LocalHost + "/" + ServerId + "/";

        /// <summary>The URL OpcNetApi connects to.</summary>
        public string ClassicUrl => Scheme + "://" + OpcClassicUri.LocalHost + "/" + ServerId;

        public override string ToString() => Uri;
    }

    /// <summary>
    /// Parses server URIs and resolves the item references of Forms as the OPC Classic bindings
    /// specify: the host is always <c>localhost</c>; the URI has no port, user information, query or
    /// fragment; and the item ID is the single, percent-decoded path segment after the server ID.
    /// </summary>
    public static class OpcClassicUri
    {
        public const string LocalHost = "localhost";

        private static readonly Regex s_progId = new("^[A-Za-z][A-Za-z0-9.]*$", RegexOptions.CultureInvariant);

        private static readonly Regex s_scheme = new("^[A-Za-z][A-Za-z0-9+.-]*:", RegexOptions.CultureInvariant);

        /// <summary>
        /// Parses <paramref name="uri"/>, the base of a Thing Description, as the server URI of the binding
        /// with the scheme <paramref name="scheme"/>. A URI with the scheme <paramref name="legacyScheme"/>
        /// is accepted with the rules of the driver before the binding: a local host name or address,
        /// and no trailing slash. Returns null on success, otherwise the reason.
        /// </summary>
        public static string TryParseServer(string uri, string scheme, string legacyScheme, out OpcClassicServer server)
        {
            server = null;
            string text = uri?.Trim() ?? string.Empty;
            int colon = text.IndexOf("://", StringComparison.Ordinal);
            if (colon <= 0)
            {
                return $"The base '{uri}' is not an absolute {scheme} URI.";
            }

            string uriScheme = text.Substring(0, colon);
            bool isLegacy = false;
            if (!string.Equals(uriScheme, scheme, StringComparison.OrdinalIgnoreCase))
            {
                if (legacyScheme == null || !string.Equals(uriScheme, legacyScheme, StringComparison.OrdinalIgnoreCase))
                {
                    return $"The base '{uri}' does not use the {scheme} scheme.";
                }

                isLegacy = true;
            }

            if (text.IndexOfAny(new[] { '?', '#' }) >= 0)
            {
                return $"The {scheme} URI '{uri}' must not contain a query or fragment.";
            }

            string rest = text.Substring(colon + 3);
            int slash = rest.IndexOf('/');
            string authority = slash < 0 ? rest : rest.Substring(0, slash);
            string path = slash < 0 ? string.Empty : rest.Substring(slash + 1);

            if (authority.Contains('@'))
            {
                return $"The {scheme} URI '{uri}' must not contain user information.";
            }

            if (!IsLocalHost(authority, isLegacy))
            {
                return isLegacy
                    ? $"The OPC Classic server of '{uri}' must run on the local computer: COM is used without DCOM."
                    : $"The host of the {scheme} URI '{uri}' must be localhost: the binding uses local COM only.";
            }

            if (path.Length == 0)
            {
                return $"The {scheme} URI '{uri}' does not name a server: use {scheme}://localhost/{{ProgID}}/.";
            }

            int segmentEnd = path.IndexOf('/');
            string segment = segmentEnd < 0 ? path : path.Substring(0, segmentEnd);
            string after = segmentEnd < 0 ? null : path.Substring(segmentEnd + 1);

            if (!isLegacy)
            {
                if (after == null)
                {
                    return $"The base '{uri}' must end with '/', otherwise reference resolution replaces the server ID with the item ID.";
                }

                if (after.Length > 0)
                {
                    return $"The base '{uri}' must be the server URI {scheme}://localhost/{{server-id}}/ without an item ID.";
                }
            }

            string problem = TryDecode(segment, out string serverId);
            if (problem != null)
            {
                return problem;
            }

            problem = TryParseServerId(serverId, isLegacy, out string normalized, out Guid? clsid);
            if (problem != null)
            {
                return problem;
            }

            server = new OpcClassicServer(scheme.ToLowerInvariant(), normalized, clsid, isLegacy);
            return null;
        }

        /// <summary>
        /// Resolves the <c>href</c> of a Form against the server URI. On success <paramref name="itemId"/>
        /// is the percent-decoded item ID, or null when the Form addresses the server object itself.
        /// Returns null on success, otherwise the reason.
        /// </summary>
        public static string TryResolveItem(OpcClassicServer server, string href, out string itemId)
        {
            ArgumentNullException.ThrowIfNull(server);
            itemId = null;
            string reference = href ?? string.Empty;

            if (server.IsLegacy)
            {
                // Before the binding, hrefs were verbatim item IDs, or the server URI for the server object.
                string trimmed = reference.Trim();
                if (trimmed.Length == 0 || trimmed == "." || trimmed == "./")
                {
                    return null;
                }

                foreach (string prefix in LegacyPrefixes(server))
                {
                    if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        trimmed = trimmed.Substring(prefix.Length).TrimStart('/');
                        if (trimmed.Length == 0)
                        {
                            return null;
                        }

                        break;
                    }
                }

                itemId = trimmed.StartsWith("./", StringComparison.Ordinal) ? trimmed.Substring(2) : trimmed;
                return null;
            }

            string path;
            Match scheme = s_scheme.Match(reference);
            if (scheme.Success && IsSchemeColon(reference, scheme.Length - 1))
            {
                // An absolute URI: it must name the same server.
                if (!reference.StartsWith(server.Scheme + "://", StringComparison.OrdinalIgnoreCase))
                {
                    return $"The href '{href}' is an absolute URI with the scheme '{scheme.Value.TrimEnd(':')}'. "
                        + "An item ID that contains a colon must start with ./ or encode the colon as %3A.";
                }

                string problem = TryParseServer(reference.Substring(0, ServerUriLength(reference, server.Scheme)), server.Scheme, null, out OpcClassicServer target);
                if (problem != null)
                {
                    return $"The href '{href}' is not a valid {server.Scheme} URI: {problem}";
                }

                if (!string.Equals(target.ServerId, server.ServerId, StringComparison.OrdinalIgnoreCase))
                {
                    return $"The href '{href}' addresses another server than the base of the Thing Description.";
                }

                path = reference.Substring(ServerUriLength(reference, server.Scheme));
            }
            else
            {
                if (reference.StartsWith("//", StringComparison.Ordinal))
                {
                    return $"The href '{href}' replaces the host of the server URI.";
                }

                if (reference.IndexOfAny(new[] { '?', '#' }) >= 0)
                {
                    return $"The href '{href}' must not contain a query or fragment; percent-encode '?' as %3F and '#' as %23.";
                }

                if (reference.StartsWith("/", StringComparison.Ordinal))
                {
                    // An absolute-path reference replaces the server ID.
                    string[] segments = RemoveDotSegments(reference).TrimStart('/').Split('/', 2);
                    string problem = TryDecode(segments[0], out string serverId);
                    if (problem != null)
                    {
                        return problem;
                    }

                    if (TryParseServerId(serverId, false, out string normalized, out _) != null
                        || !string.Equals(normalized, server.ServerId, StringComparison.OrdinalIgnoreCase))
                    {
                        return $"The href '{href}' addresses another server than the base of the Thing Description.";
                    }

                    path = segments.Length > 1 ? segments[1] : string.Empty;
                }
                else
                {
                    path = RemoveDotSegments("/" + reference);
                    if (path.StartsWith("/..", StringComparison.Ordinal) && (path.Length == 3 || path[3] == '/'))
                    {
                        return $"The href '{href}' leaves the server URI.";
                    }

                    path = path.Substring(1);
                }
            }

            if (path.IndexOfAny(new[] { '?', '#' }) >= 0)
            {
                return $"The href '{href}' must not contain a query or fragment; percent-encode '?' as %3F and '#' as %23.";
            }

            if (path.Length == 0)
            {
                return null;
            }

            if (path.Contains('/'))
            {
                return $"The item ID of the href '{href}' must be a single path segment; percent-encode '/' as %2F.";
            }

            return TryDecode(path, out itemId);
        }

        /// <summary>Returns the relative href of an item ID, percent-encoded as the bindings require.</summary>
        public static string EncodeItemHref(string itemId)
        {
            ArgumentException.ThrowIfNullOrEmpty(itemId);

            if (itemId == "." || itemId == "..")
            {
                return itemId.Replace(".", "%2E", StringComparison.Ordinal);
            }

            StringBuilder href = new();
            foreach (byte b in Encoding.UTF8.GetBytes(itemId))
            {
                char c = (char)b;
                if (b < 0x80 && (char.IsAsciiLetterOrDigit(c) || "-._~!$&'()*+,;=:@".Contains(c)))
                {
                    href.Append(c);
                }
                else
                {
                    href.Append('%').Append(b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
                }
            }

            // A colon in the first segment of a relative reference would make it an absolute URI.
            return itemId.Contains(':') ? "./" + href : href.ToString();
        }

        /// <summary>The server URI of a discovered server: by ProgID, or by CLSID when the ProgID is outside the syntax of the bindings.</summary>
        public static string DiscoveredServerUri(string scheme, string progId, Guid clsid)
        {
            if (!string.IsNullOrEmpty(progId)
                && TryParseServer($"{scheme}://{LocalHost}/{progId}/", scheme, null, out OpcClassicServer byProgId) == null)
            {
                return byProgId.Uri;
            }

            return $"{scheme}://{LocalHost}/{clsid.ToString("D").ToUpperInvariant()}/";
        }

        /// <summary>
        /// The server URI of a server that the OPC Core Components enumerate, whose URL path is ProgID/CLSID; null when
        /// the path identifies no server the bindings can address.
        /// </summary>
        public static string EnumeratedServerUri(string scheme, string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return null;
            }

            string[] parts = path.Split('/');
            if (parts.Length > 1 && Guid.TryParse(parts[1], out Guid clsid) && clsid != Guid.Empty)
            {
                return DiscoveredServerUri(scheme, parts[0], clsid);
            }

            return TryParseServer($"{scheme}://{LocalHost}/{parts[0]}/", scheme, null, out OpcClassicServer server) == null ? server.Uri : null;
        }

        /// <summary>True when <paramref name="host"/> is the local computer: localhost, and for legacy URIs a local address or the computer name.</summary>
        private static bool IsLocalHost(string host, bool isLegacy)
        {
            if (string.Equals(host, LocalHost, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (!isLegacy)
            {
                return false;
            }

            return host.Length == 0
                || host == "."
                || host == "127.0.0.1"
                || host == "::1"
                || host == "[::1]"
                || string.Equals(host, Environment.MachineName, StringComparison.OrdinalIgnoreCase);
        }

        private static string TryParseServerId(string serverId, bool isLegacy, out string normalized, out Guid? clsid)
        {
            normalized = null;
            clsid = null;
            string id = serverId;
            if (id.Length == 38 && id[0] == '{' && id[^1] == '}')
            {
                id = id.Substring(1, 36);
            }

            if (id.Length == 36 && Guid.TryParseExact(id, "D", out Guid guid))
            {
                normalized = guid.ToString("D").ToUpperInvariant();
                clsid = guid;
                return null;
            }

            if (s_progId.IsMatch(id))
            {
                normalized = id;
                return null;
            }

            if (isLegacy && id.Length > 0 && id.IndexOfAny(new[] { '/', '\\', '{', '}' }) < 0)
            {
                // The driver before the binding accepted any ProgID the registry knows.
                normalized = id;
                return null;
            }

            return $"'{serverId}' is neither a ProgID (letters, digits and periods, starting with a letter) nor a CLSID.";
        }

        private static IEnumerable<string> LegacyPrefixes(OpcClassicServer server)
        {
            foreach (string scheme in new[] { server.Scheme, "opc." + server.Scheme.Substring(3) })
            {
                foreach (string host in new[] { LocalHost, "127.0.0.1", Environment.MachineName, "" })
                {
                    yield return scheme + "://" + host + "/" + server.ServerId;
                }
            }
        }

        /// <summary>The length of the <c>scheme://authority/server-id/</c> prefix of an absolute URI.</summary>
        private static int ServerUriLength(string uri, string scheme)
        {
            int authorityEnd = uri.IndexOf('/', scheme.Length + 3);
            if (authorityEnd < 0)
            {
                return uri.Length;
            }

            int segmentEnd = uri.IndexOf('/', authorityEnd + 1);
            return segmentEnd < 0 ? uri.Length : segmentEnd + 1;
        }

        /// <summary>True when the colon at <paramref name="index"/> ends a URI scheme, that is, it precedes any '/', '?' or '#'.</summary>
        private static bool IsSchemeColon(string reference, int index)
        {
            int structural = reference.IndexOfAny(new[] { '/', '?', '#' });
            return structural < 0 || index < structural;
        }

        /// <summary>The remove_dot_segments algorithm of RFC 3986, section 5.2.4.</summary>
        private static string RemoveDotSegments(string path)
        {
            string input = path;
            StringBuilder output = new();
            while (input.Length > 0)
            {
                if (input.StartsWith("../", StringComparison.Ordinal))
                {
                    input = input.Substring(3);
                }
                else if (input.StartsWith("./", StringComparison.Ordinal))
                {
                    input = input.Substring(2);
                }
                else if (input.StartsWith("/./", StringComparison.Ordinal))
                {
                    input = input.Substring(2);
                }
                else if (input == "/.")
                {
                    input = "/";
                }
                else if (input.StartsWith("/../", StringComparison.Ordinal) || input == "/..")
                {
                    input = input == "/.." ? "/" : input.Substring(3);
                    string text = output.ToString();
                    int last = text.LastIndexOf('/');
                    if (last < 0)
                    {
                        // above the root: keep a marker so that the caller can reject it
                        output.Clear().Append("/..");
                        continue;
                    }

                    output.Length = last;
                }
                else if (input == "." || input == "..")
                {
                    input = string.Empty;
                }
                else
                {
                    int start = input[0] == '/' ? 1 : 0;
                    int end = input.IndexOf('/', start);
                    if (end < 0)
                    {
                        end = input.Length;
                    }

                    output.Append(input, 0, end);
                    input = input.Substring(end);
                }
            }

            return output.ToString();
        }

        /// <summary>Percent-decodes a URI component as UTF-8. Returns null on success, otherwise the reason.</summary>
        private static string TryDecode(string text, out string decoded)
        {
            decoded = null;
            if (!text.Contains('%'))
            {
                decoded = text;
                return null;
            }

            List<byte> bytes = new(text.Length);
            int i = 0;
            while (i < text.Length)
            {
                if (text[i] == '%')
                {
                    if (i + 2 >= text.Length || !Uri.IsHexDigit(text[i + 1]) || !Uri.IsHexDigit(text[i + 2]))
                    {
                        return $"'{text}' is not correctly percent-encoded: encode '%' as %25.";
                    }

                    bytes.Add((byte)((Uri.FromHex(text[i + 1]) << 4) | Uri.FromHex(text[i + 2])));
                    i += 3;
                }
                else
                {
                    int end = text.IndexOf('%', i);
                    if (end < 0)
                    {
                        end = text.Length;
                    }

                    bytes.AddRange(Encoding.UTF8.GetBytes(text.Substring(i, end - i)));
                    i = end;
                }
            }

            try
            {
                decoded = new UTF8Encoding(false, true).GetString(bytes.ToArray());
                return null;
            }
            catch (DecoderFallbackException)
            {
                return $"'{text}' does not percent-encode valid UTF-8.";
            }
        }
    }
}
