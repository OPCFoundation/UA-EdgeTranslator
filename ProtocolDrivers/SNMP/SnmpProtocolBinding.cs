namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Lextm.SharpSnmpLib;
    using Lextm.SharpSnmpLib.Security;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;

    /// <summary>
    /// The SNMP binding of the driver. The W3C has not published an SNMP protocol binding,
    /// so the driver defines one in the style of the published bindings: base
    /// <c>snmp://host[:port]</c>, an object identifier (OID) as href and the snmpv vocabulary.
    /// </summary>
    public static class SnmpBinding
    {
        public const string Scheme = "snmp";

        public const string BindingNamespace = "https://www.w3.org/2026/wot/snmp";

        public const string Prefix = "snmpv";

        public const int DefaultPort = 161;

        /// <summary>Thing-level terms (all optional).</summary>
        public const string UserNameTerm = Prefix + ":userName";
        public const string AuthProtocolTerm = Prefix + ":authProtocol";
        public const string PrivProtocolTerm = Prefix + ":privProtocol";
        public const string ContextNameTerm = Prefix + ":contextName";
        public const string TimeoutTerm = Prefix + ":timeout";
        public const string RetriesTerm = Prefix + ":retries";
        public const string MaxVarBindsTerm = Prefix + ":maxVarBinds";

        /// <summary>Form-level terms.</summary>
        public const string TypeTerm = Prefix + ":type";
        public const string ValueTerm = Prefix + ":value";
    }

    /// <summary>An SNMP agent endpoint, snmp://host[:port][/oid].</summary>
    public sealed class SnmpEndpoint
    {
        public SnmpEndpoint(string host, int port, string rootOid = null)
        {
            Host = host;
            Port = port;
            RootOid = rootOid;
        }

        public string Host { get; }

        public int Port { get; }

        /// <summary>The OID in the path of the endpoint, which limits browsing to its subtree, or null.</summary>
        public string RootOid { get; }

        /// <summary>Parses an endpoint; returns null on success, else the problem.</summary>
        public static string TryParse(string text, out SnmpEndpoint endpoint)
        {
            endpoint = null;
            if (string.IsNullOrWhiteSpace(text))
            {
                return "The endpoint is empty.";
            }

            if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out Uri uri))
            {
                return $"'{text}' is not an absolute URI.";
            }

            if (!string.Equals(uri.Scheme, SnmpBinding.Scheme, StringComparison.OrdinalIgnoreCase))
            {
                return $"The scheme must be {SnmpBinding.Scheme}, not {uri.Scheme}.";
            }

            if (string.IsNullOrEmpty(uri.Host))
            {
                return "The host is missing.";
            }

            if (!string.IsNullOrEmpty(uri.UserInfo))
            {
                return "Credentials must not be part of the endpoint; set them in the environment.";
            }

            if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            {
                return "The endpoint must not have a query or a fragment.";
            }

            int port = uri.IsDefaultPort || (uri.Port <= 0) ? SnmpBinding.DefaultPort : uri.Port;

            string path = uri.AbsolutePath.Trim('/');
            string rootOid = null;
            if (path.Length > 0)
            {
                string problem = SnmpOid.TryNormalize(path, out rootOid);
                if (problem != null)
                {
                    return "The path of the endpoint must be an OID: " + problem;
                }
            }

            endpoint = new SnmpEndpoint(uri.Host, port, rootOid);
            return null;
        }

        public static SnmpEndpoint Parse(string text)
        {
            string problem = TryParse(text, out SnmpEndpoint endpoint);
            if (problem != null)
            {
                throw new ArgumentException($"Expected an SNMP endpoint in the format snmp://host[:port], such as snmp://192.168.1.20:161: {problem}");
            }

            return endpoint;
        }

        public bool SameAgent(SnmpEndpoint other)
        {
            return (other != null) && string.Equals(Host, other.Host, StringComparison.OrdinalIgnoreCase) && (Port == other.Port);
        }

        /// <summary>The base URI of the agent, without a path.</summary>
        public string ToBaseUri()
        {
            string host = Host.Contains(':', StringComparison.Ordinal) && !Host.StartsWith('[') ? "[" + Host + "]" : Host;
            return $"{SnmpBinding.Scheme}://{host}:{Port.ToString(CultureInfo.InvariantCulture)}";
        }

        public override string ToString() => ToBaseUri();
    }

    /// <summary>Helpers for object identifiers in dotted notation.</summary>
    public static class SnmpOid
    {
        /// <summary>
        /// Normalizes an OID such as <c>1.3.6.1.2.1.1.3.0</c>, <c>.1.3.6.1.2.1.1.3.0</c> or
        /// <c>./1.3.6.1.2.1.1.3.0</c>; returns null on success, else the problem.
        /// </summary>
        public static string TryNormalize(string text, out string oid)
        {
            oid = null;
            string value = text?.Trim() ?? string.Empty;
            if (value.StartsWith("./", StringComparison.Ordinal))
            {
                value = value.Substring(2);
            }

            value = value.TrimStart('/').TrimStart('.');
            if (value.Length == 0)
            {
                return "The OID is empty.";
            }

            string[] arcs = value.Split('.');
            if (arcs.Length < 2)
            {
                return $"'{text}' is not an OID: an OID has at least two arcs.";
            }

            foreach (string arc in arcs)
            {
                if ((arc.Length == 0) || !arc.All(char.IsAsciiDigit) || !uint.TryParse(arc, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                {
                    return $"'{text}' is not an OID in dotted decimal notation, such as 1.3.6.1.2.1.1.3.0.";
                }
            }

            if (uint.Parse(arcs[0], CultureInfo.InvariantCulture) > 2)
            {
                return $"'{text}' is not an OID: the first arc is 0, 1 or 2.";
            }

            oid = string.Join('.', arcs.Select(a => uint.Parse(a, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture)));
            return null;
        }

        /// <summary>True when <paramref name="oid"/> lies in the subtree of <paramref name="root"/> (not the root itself).</summary>
        public static bool IsInSubtree(ObjectIdentifier oid, ObjectIdentifier root)
        {
            uint[] child = oid.ToNumerical();
            uint[] parent = root.ToNumerical();
            if (child.Length <= parent.Length)
            {
                return false;
            }

            for (int i = 0; i < parent.Length; i++)
            {
                if (child[i] != parent[i])
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>Compares two OIDs in lexicographic order of their arcs.</summary>
        public static int Compare(ObjectIdentifier left, ObjectIdentifier right)
        {
            uint[] a = left.ToNumerical();
            uint[] b = right.ToNumerical();
            for (int i = 0; i < Math.Min(a.Length, b.Length); i++)
            {
                if (a[i] != b[i])
                {
                    return a[i].CompareTo(b[i]);
                }
            }

            return a.Length.CompareTo(b.Length);
        }
    }

    /// <summary>The SMIv2 syntaxes a variable can have.</summary>
    public static class SnmpSyntax
    {
        private static readonly Dictionary<string, SnmpType> Names = new(StringComparer.OrdinalIgnoreCase)
        {
            ["integer32"] = SnmpType.Integer32,
            ["integer"] = SnmpType.Integer32,
            ["octetstring"] = SnmpType.OctetString,
            ["objectidentifier"] = SnmpType.ObjectIdentifier,
            ["oid"] = SnmpType.ObjectIdentifier,
            ["ipaddress"] = SnmpType.IPAddress,
            ["counter32"] = SnmpType.Counter32,
            ["gauge32"] = SnmpType.Gauge32,
            ["unsigned32"] = SnmpType.Gauge32,
            ["timeticks"] = SnmpType.TimeTicks,
            ["opaque"] = SnmpType.Opaque,
            ["counter64"] = SnmpType.Counter64
        };

        /// <summary>Parses a syntax name such as <c>Counter32</c> or <c>OCTET STRING</c>.</summary>
        public static bool TryParse(string name, out SnmpType type)
        {
            string key = new((name ?? string.Empty).Where(c => !char.IsWhiteSpace(c) && (c != '-') && (c != '_')).ToArray());
            return Names.TryGetValue(key, out type);
        }

        /// <summary>The canonical SMIv2 name of a syntax.</summary>
        public static string ToName(SnmpType type)
        {
            return type switch
            {
                SnmpType.Integer32 => "Integer32",
                SnmpType.OctetString => "OctetString",
                SnmpType.ObjectIdentifier => "ObjectIdentifier",
                SnmpType.IPAddress => "IpAddress",
                SnmpType.Counter32 => "Counter32",
                SnmpType.Gauge32 => "Gauge32",
                SnmpType.TimeTicks => "TimeTicks",
                SnmpType.Opaque => "Opaque",
                SnmpType.Counter64 => "Counter64",
                _ => type.ToString()
            };
        }

        public static bool IsValueSyntax(SnmpType type)
        {
            return type is SnmpType.Integer32 or SnmpType.OctetString or SnmpType.ObjectIdentifier or SnmpType.IPAddress
                or SnmpType.Counter32 or SnmpType.Gauge32 or SnmpType.TimeTicks or SnmpType.Opaque or SnmpType.Counter64;
        }

        /// <summary>The xsd type the values of a syntax are exposed with when a form names none.</summary>
        public static TypeString DefaultXsdType(SnmpType type)
        {
            return type switch
            {
                SnmpType.Integer32 => TypeString.Integer,
                SnmpType.Counter32 or SnmpType.Gauge32 or SnmpType.TimeTicks => TypeString.UnsignedInt,
                SnmpType.Counter64 => TypeString.UnsignedLong,
                _ => TypeString.String
            };
        }

        /// <summary>The WoT data schema type matching an xsd type.</summary>
        public static TypeEnum ToSchemaType(TypeString type)
        {
            return type switch
            {
                TypeString.Boolean => TypeEnum.Boolean,
                TypeString.Float or TypeString.Double => TypeEnum.Number,
                TypeString.Byte or TypeString.Short or TypeString.UnsignedShort or TypeString.Integer
                    or TypeString.UnsignedInt or TypeString.Long or TypeString.UnsignedLong => TypeEnum.Integer,
                _ => TypeEnum.String
            };
        }

        /// <summary>Checks that values of a syntax can be exposed as an xsd type; returns null when they can.</summary>
        public static string CheckCompatible(SnmpType syntax, TypeString type)
        {
            bool numeric = syntax is SnmpType.Integer32 or SnmpType.Counter32 or SnmpType.Gauge32 or SnmpType.TimeTicks or SnmpType.Counter64;
            bool compatible = type switch
            {
                TypeString.String => true,
                TypeString.Boolean => syntax == SnmpType.Integer32,
                TypeString.Duration => syntax == SnmpType.TimeTicks,
                TypeString.DateTime => syntax == SnmpType.OctetString,
                TypeString.Float or TypeString.Double or TypeString.Byte or TypeString.Short or TypeString.UnsignedShort
                    or TypeString.Integer or TypeString.UnsignedInt or TypeString.Long or TypeString.UnsignedLong
                    => numeric || (syntax == SnmpType.OctetString),
                _ => false
            };

            return compatible ? null : $"Values of syntax {ToName(syntax)} cannot be exposed as xsd:{char.ToLowerInvariant(type.ToString()[0])}{type.ToString().Substring(1)}.";
        }
    }

    /// <summary>
    /// The address of a tag: the OID and, when known from the form, the syntax of the variable,
    /// written as <c>oid</c> or <c>oid;Syntax</c>.
    /// </summary>
    public sealed class SnmpTagAddress
    {
        public SnmpTagAddress(string oid, SnmpType? syntax)
        {
            Oid = oid;
            Syntax = syntax;
        }

        public string Oid { get; }

        public SnmpType? Syntax { get; }

        public static SnmpTagAddress Parse(string address)
        {
            if (string.IsNullOrWhiteSpace(address))
            {
                throw new ArgumentException("The SNMP tag has no address.");
            }

            string[] parts = address.Split(';', 2);
            string problem = SnmpOid.TryNormalize(parts[0], out string oid);
            if (problem != null)
            {
                throw new ArgumentException(problem);
            }

            SnmpType? syntax = null;
            if ((parts.Length == 2) && !string.IsNullOrWhiteSpace(parts[1]))
            {
                if (!SnmpSyntax.TryParse(parts[1], out SnmpType parsed))
                {
                    throw new ArgumentException($"Unknown SNMP syntax '{parts[1]}'.");
                }

                syntax = parsed;
            }

            return new SnmpTagAddress(oid, syntax);
        }

        public override string ToString() => Syntax.HasValue ? Oid + ";" + SnmpSyntax.ToName(Syntax.Value) : Oid;
    }

    /// <summary>A form of the SNMP binding.</summary>
    public sealed class SnmpForm
    {
        [JsonProperty("href")]
        public string Href { get; set; }

        [JsonProperty("op", NullValueHandling = NullValueHandling.Ignore)]
        [JsonConverter(typeof(SingleOrArrayConverter<Op>))]
        public Op[] Ops { get; set; }

        [JsonProperty("type", NullValueHandling = NullValueHandling.Ignore)]
        public TypeString? Type { get; set; }

        [JsonProperty(SnmpBinding.TypeTerm, NullValueHandling = NullValueHandling.Ignore)]
        public string SyntaxName { get; set; }

        [JsonProperty(SnmpBinding.ValueTerm, NullValueHandling = NullValueHandling.Ignore)]
        public JToken Value { get; set; }

        [JsonProperty("pollingTime", NullValueHandling = NullValueHandling.Ignore)]
        public long? PollingTime { get; set; }

        [JsonExtensionData]
        public Dictionary<string, JToken> AdditionalData { get; set; }

        public static SnmpForm FromObject(object form)
        {
            ArgumentNullException.ThrowIfNull(form);
            JObject json = form switch
            {
                string text => JObject.Parse(text),
                JObject obj => obj,
                _ => JObject.FromObject(form)
            };

            return json.ToObject<SnmpForm>();
        }

        /// <summary>The syntax named by snmpv:type, or null.</summary>
        public SnmpType? Syntax => SnmpSyntax.TryParse(SyntaxName, out SnmpType type) ? type : null;

        /// <summary>The xsd type of the values: the form's type, else the default of its syntax, else xsd:string.</summary>
        public TypeString EffectiveType => Type ?? (Syntax.HasValue ? SnmpSyntax.DefaultXsdType(Syntax.Value) : TypeString.String);

        public bool HasOp(Op op) => Ops?.Contains(op) == true;

        /// <summary>
        /// Resolves the href against the agent of the Thing Description and checks the form;
        /// returns null when it is valid, else the problem.
        /// </summary>
        public string Resolve(SnmpEndpoint agent, out SnmpTagAddress address)
        {
            address = null;
            string href = Href?.Trim();
            if (string.IsNullOrEmpty(href))
            {
                return "The form has no href.";
            }

            string oidText = href;
            if (href.Contains("://", StringComparison.Ordinal))
            {
                string problem = SnmpEndpoint.TryParse(href, out SnmpEndpoint target);
                if (problem != null)
                {
                    return problem;
                }

                if ((agent != null) && !target.SameAgent(agent))
                {
                    return $"The href addresses the agent {target}, but this Thing Description connects to {agent}.";
                }

                if (target.RootOid == null)
                {
                    return "An absolute href needs the OID as its path, such as snmp://host:161/1.3.6.1.2.1.1.3.0.";
                }

                oidText = target.RootOid;
            }

            string oidProblem = SnmpOid.TryNormalize(oidText, out string oid);
            if (oidProblem != null)
            {
                return oidProblem;
            }

            SnmpType? syntax = null;
            if (!string.IsNullOrWhiteSpace(SyntaxName))
            {
                if (!SnmpSyntax.TryParse(SyntaxName, out SnmpType parsed))
                {
                    return $"Unknown {SnmpBinding.TypeTerm} '{SyntaxName}'; use Integer32, OctetString, ObjectIdentifier, IpAddress, Counter32, Gauge32, Unsigned32, TimeTicks, Opaque or Counter64.";
                }

                syntax = parsed;
                string typeProblem = SnmpSyntax.CheckCompatible(parsed, EffectiveType);
                if (typeProblem != null)
                {
                    return typeProblem;
                }
            }

            if (Type is TypeString.TimedCommand)
            {
                return "xsd:timedCommand is not supported by the SNMP binding.";
            }

            if ((syntax is SnmpType.Counter32 or SnmpType.Counter64) && HasOp(Op.Writeproperty))
            {
                return "Counters are read-only in SNMP, so a form for a Counter32 or Counter64 must not have writeproperty.";
            }

            if ((syntax == SnmpType.Opaque) && HasOp(Op.Writeproperty))
            {
                return "The SNMP binding reads Opaque values as hexadecimal text, but cannot write them.";
            }

            if (PollingTime is < 0)
            {
                return "The pollingTime must not be negative.";
            }

            address = new SnmpTagAddress(oid, syntax);
            return null;
        }
    }

    public enum SnmpAuthProtocol
    {
        None,
        MD5,
        SHA1,
        SHA256,
        SHA384,
        SHA512
    }

    public enum SnmpPrivProtocol
    {
        None,
        DES,
        TripleDES,
        AES128,
        AES192,
        AES256
    }

    /// <summary>
    /// The SNMPv3 user-based security model settings of an asset. Secrets (the authentication
    /// and privacy passphrases) are only ever read from the environment, never from the Thing Description.
    /// </summary>
    public sealed class SnmpSettings
    {
        public const string UserNameVariable = "SNMP_USERNAME";
        public const string AuthProtocolVariable = "SNMP_AUTH_PROTOCOL";
        public const string AuthPasswordVariable = "SNMP_AUTH_PASSWORD";
        public const string PrivProtocolVariable = "SNMP_PRIV_PROTOCOL";
        public const string PrivPasswordVariable = "SNMP_PRIV_PASSWORD";
        public const string ContextNameVariable = "SNMP_CONTEXT_NAME";

        /// <summary>RFC 3414 requires passphrases of at least 8 characters.</summary>
        public const int MinimumPasswordLength = 8;

        public string UserName { get; set; }

        public SnmpAuthProtocol AuthProtocol { get; set; }

        public string AuthPassword { get; set; }

        public SnmpPrivProtocol PrivProtocol { get; set; }

        public string PrivPassword { get; set; }

        public string ContextName { get; set; } = string.Empty;

        /// <summary>The time to wait for a response, in milliseconds.</summary>
        public int Timeout { get; set; } = 5000;

        /// <summary>How often a request that timed out is sent again.</summary>
        public int Retries { get; set; } = 1;

        /// <summary>The most variable bindings sent in one request.</summary>
        public int MaxVarBinds { get; set; } = 32;

        /// <summary>The settings from the environment variables.</summary>
        public static SnmpSettings FromEnvironment()
        {
            return FromThingDescription(null);
        }

        /// <summary>
        /// The settings from the environment variables, overridden by the non-secret
        /// thing-level terms of <paramref name="td"/>.
        /// </summary>
        public static SnmpSettings FromThingDescription(ThingDescription td)
        {
            Dictionary<string, object> terms = td?.AdditionalData ?? new Dictionary<string, object>();
            foreach (string key in terms.Keys)
            {
                if (key.StartsWith(SnmpBinding.Prefix + ":", StringComparison.Ordinal)
                    && key.Contains("password", StringComparison.OrdinalIgnoreCase))
                {
                    throw new ArgumentException($"The Thing Description must not contain {key}: set the passphrases in the environment variables {AuthPasswordVariable} and {PrivPasswordVariable}.");
                }
            }

            string authPassword = Environment.GetEnvironmentVariable(AuthPasswordVariable);
            string privPassword = Environment.GetEnvironmentVariable(PrivPasswordVariable);

            SnmpSettings settings = new()
            {
                UserName = Term(terms, SnmpBinding.UserNameTerm) ?? Environment.GetEnvironmentVariable(UserNameVariable),
                AuthPassword = string.IsNullOrEmpty(authPassword) ? null : authPassword,
                PrivPassword = string.IsNullOrEmpty(privPassword) ? null : privPassword,
                ContextName = Term(terms, SnmpBinding.ContextNameTerm) ?? Environment.GetEnvironmentVariable(ContextNameVariable) ?? string.Empty
            };

            string auth = Term(terms, SnmpBinding.AuthProtocolTerm) ?? Environment.GetEnvironmentVariable(AuthProtocolVariable);
            settings.AuthProtocol = string.IsNullOrWhiteSpace(auth)
                ? (settings.AuthPassword != null ? SnmpAuthProtocol.SHA1 : SnmpAuthProtocol.None)
                : ParseAuthProtocol(auth);

            string priv = Term(terms, SnmpBinding.PrivProtocolTerm) ?? Environment.GetEnvironmentVariable(PrivProtocolVariable);
            settings.PrivProtocol = string.IsNullOrWhiteSpace(priv)
                ? (settings.PrivPassword != null ? SnmpPrivProtocol.AES128 : SnmpPrivProtocol.None)
                : ParsePrivProtocol(priv);

            settings.Timeout = IntTerm(terms, SnmpBinding.TimeoutTerm, settings.Timeout, 1, 600000);
            settings.Retries = IntTerm(terms, SnmpBinding.RetriesTerm, settings.Retries, 0, 10);
            settings.MaxVarBinds = IntTerm(terms, SnmpBinding.MaxVarBindsTerm, settings.MaxVarBinds, 1, 1000);

            string problem = settings.Validate();
            if (problem != null)
            {
                throw new ArgumentException(problem);
            }

            return settings;
        }

        /// <summary>Checks the settings; returns null when they are valid, else the problem.</summary>
        public string Validate()
        {
            if (string.IsNullOrWhiteSpace(UserName))
            {
                return $"SNMPv3 needs a user name: set the environment variable {UserNameVariable} or the Thing-level term {SnmpBinding.UserNameTerm}.";
            }

            if (AuthProtocol == SnmpAuthProtocol.None)
            {
                return PrivProtocol == SnmpPrivProtocol.None ? null : "SNMPv3 privacy (encryption) requires authentication: set an authentication protocol and passphrase too.";
            }

            if ((AuthPassword == null) || (AuthPassword.Length < MinimumPasswordLength))
            {
                return $"The authentication passphrase in {AuthPasswordVariable} must have at least {MinimumPasswordLength} characters.";
            }

            if ((PrivProtocol != SnmpPrivProtocol.None) && ((PrivPassword == null) || (PrivPassword.Length < MinimumPasswordLength)))
            {
                return $"The privacy passphrase in {PrivPasswordVariable} must have at least {MinimumPasswordLength} characters.";
            }

            return null;
        }

        /// <summary>The security level: noAuthNoPriv, authNoPriv or authPriv.</summary>
        public string SecurityLevel => AuthProtocol == SnmpAuthProtocol.None ? "noAuthNoPriv" : (PrivProtocol == SnmpPrivProtocol.None ? "authNoPriv" : "authPriv");

        /// <summary>Creates the SharpSnmpLib privacy provider (with its authentication provider) for these settings.</summary>
        public IPrivacyProvider CreatePrivacyProvider()
        {
#pragma warning disable CS0618 // MD5, SHA1, DES and 3DES are deprecated, but still the only protocols of many older agents.
            IAuthenticationProvider auth = AuthProtocol switch
            {
                SnmpAuthProtocol.None => DefaultAuthenticationProvider.Instance,
                SnmpAuthProtocol.MD5 => new MD5AuthenticationProvider(new OctetString(AuthPassword)),
                SnmpAuthProtocol.SHA1 => new SHA1AuthenticationProvider(new OctetString(AuthPassword)),
                SnmpAuthProtocol.SHA256 => new SHA256AuthenticationProvider(new OctetString(AuthPassword)),
                SnmpAuthProtocol.SHA384 => new SHA384AuthenticationProvider(new OctetString(AuthPassword)),
                SnmpAuthProtocol.SHA512 => new SHA512AuthenticationProvider(new OctetString(AuthPassword)),
                _ => throw new ArgumentOutOfRangeException(nameof(AuthProtocol))
            };

            if (AuthProtocol == SnmpAuthProtocol.None)
            {
                return new DefaultPrivacyProvider(auth);
            }

            return PrivProtocol switch
            {
                SnmpPrivProtocol.None => new DefaultPrivacyProvider(auth),
                SnmpPrivProtocol.DES => new DESPrivacyProvider(new OctetString(PrivPassword), auth),
                SnmpPrivProtocol.TripleDES => new TripleDESPrivacyProvider(new OctetString(PrivPassword), auth),
                SnmpPrivProtocol.AES128 => new AESPrivacyProvider(new OctetString(PrivPassword), auth),
                SnmpPrivProtocol.AES192 => new AES192PrivacyProvider(new OctetString(PrivPassword), auth),
                SnmpPrivProtocol.AES256 => new AES256PrivacyProvider(new OctetString(PrivPassword), auth),
                _ => throw new ArgumentOutOfRangeException(nameof(PrivProtocol))
            };
#pragma warning restore CS0618
        }

        public static SnmpAuthProtocol ParseAuthProtocol(string text)
        {
            return Normalize(text) switch
            {
                "none" or "noauth" => SnmpAuthProtocol.None,
                "md5" or "hmacmd5" => SnmpAuthProtocol.MD5,
                "sha" or "sha1" or "hmacsha" => SnmpAuthProtocol.SHA1,
                "sha256" or "sha2256" or "hmac192sha256" => SnmpAuthProtocol.SHA256,
                "sha384" or "sha2384" or "hmac256sha384" => SnmpAuthProtocol.SHA384,
                "sha512" or "sha2512" or "hmac384sha512" => SnmpAuthProtocol.SHA512,
                _ => throw new ArgumentException($"Unknown SNMPv3 authentication protocol '{text}'; use none, MD5, SHA1, SHA256, SHA384 or SHA512.")
            };
        }

        public static SnmpPrivProtocol ParsePrivProtocol(string text)
        {
            return Normalize(text) switch
            {
                "none" or "nopriv" => SnmpPrivProtocol.None,
                "des" or "cbcdes" => SnmpPrivProtocol.DES,
                "3des" or "tripledes" or "des3" or "3desede" => SnmpPrivProtocol.TripleDES,
                "aes" or "aes128" or "cfb128aes128" or "aescfb128" => SnmpPrivProtocol.AES128,
                "aes192" or "aescfb192" => SnmpPrivProtocol.AES192,
                "aes256" or "aescfb256" => SnmpPrivProtocol.AES256,
                _ => throw new ArgumentException($"Unknown SNMPv3 privacy protocol '{text}'; use none, DES, 3DES, AES (AES128), AES192 or AES256.")
            };
        }

        private static string Normalize(string text)
        {
            // also accept the USM object names, such as usmHMAC192SHA256AuthProtocol or usmAesCfb128Protocol
            string value = new string((text ?? string.Empty).Where(char.IsAsciiLetterOrDigit).ToArray()).ToLowerInvariant();
            if (value.StartsWith("usm", StringComparison.Ordinal))
            {
                value = value.Substring(3);
            }

            foreach (string suffix in (string[])["authprotocol", "privprotocol", "protocol"])
            {
                if (value.EndsWith(suffix, StringComparison.Ordinal) && (value.Length > suffix.Length))
                {
                    return value.Substring(0, value.Length - suffix.Length);
                }
            }

            return value;
        }

        private static string Term(Dictionary<string, object> terms, string name)
        {
            if (!terms.TryGetValue(name, out object value) || (value == null))
            {
                return null;
            }

            string text = (value is JValue json) ? json.Value?.ToString() : value.ToString();
            return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        }

        private static int IntTerm(Dictionary<string, object> terms, string name, int fallback, int min, int max)
        {
            string text = Term(terms, name);
            if (text == null)
            {
                return fallback;
            }

            if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) || (value < min) || (value > max))
            {
                throw new ArgumentException($"{name} must be an integer from {min} to {max}, not '{text}'.");
            }

            return value;
        }
    }
}
