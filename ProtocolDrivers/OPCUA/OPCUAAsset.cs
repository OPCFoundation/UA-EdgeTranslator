namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua;
    using Opc.Ua.Client;
    using Opc.Ua.Client.ComplexTypes;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Serilog;
    using System;
    using System.Collections;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;

    public class BrowsedNode
    {
        public string BrowsePath { get; set; }

        public string ExpandedNodeId { get; set; }

        public TypeEnum WoTType { get; set; }

        public TypeString XsdType { get; set; }

        public bool ReadOnly { get; set; }

        /// <summary>For a method, the expanded node id of the object it is called on.</summary>
        public string ObjectExpandedNodeId { get; set; }

        /// <summary>For a method, its input arguments by name.</summary>
        public Dictionary<string, Property> InputArguments { get; set; }

        /// <summary>For a method, its output arguments by name.</summary>
        public Dictionary<string, Property> OutputArguments { get; set; }

        public bool IsMethod => ObjectExpandedNodeId != null;

        /// <summary>For an array variable, the WoT type of its elements.</summary>
        public TypeEnum? ItemsType { get; set; }

        /// <summary>For an array variable of a fixed length, its length.</summary>
        public int? MaxItems { get; set; }

        /// <summary>For a variable of a structure DataType, the layout of the structure.</summary>
        public UAStructureDefinition StructureDefinition { get; set; }
    }

    public class OPCUAAsset : IAsset
    {
        /// <summary>
        /// When set, a server that offers no secured endpoint is connected to through
        /// SecurityPolicy#None instead of being rejected. Secured endpoints are always preferred.
        /// </summary>
        public const string AllowUnsecureVariable = "OPCUA_CLIENT_ALLOW_UNSECURE";

        /// <summary>The user name sessions log in with; when unset, sessions are anonymous.</summary>
        public const string UsernameVariable = "OPCUA_CLIENT_USERNAME";

        /// <summary>The password of <see cref="UsernameVariable"/>.</summary>
        public const string PasswordVariable = "OPCUA_CLIENT_PASSWORD";

        private static bool AllowUnsecureConnections => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(AllowUnsecureVariable));

        private ISession _session = null;
        private string _endpoint = string.Empty;

        // The server to stay connected to, or null when the asset is disconnected.
        private string _url;

        // Connecting and disconnecting replace the session, which several threads may ask for.
        private readonly SemaphoreSlim _connectionGate = new(1, 1);

        private static readonly TimeSpan s_closeTimeout = TimeSpan.FromSeconds(5);

        private static readonly HashSet<uint> s_connectionErrors =
        [
            (uint)StatusCodes.BadNotConnected,
            (uint)StatusCodes.BadConnectionClosed,
            (uint)StatusCodes.BadSecureChannelClosed,
            (uint)StatusCodes.BadSecureChannelIdInvalid,
            (uint)StatusCodes.BadSecureChannelTokenUnknown,
            (uint)StatusCodes.BadSecurityChecksFailed,
            (uint)StatusCodes.BadSessionIdInvalid,
            (uint)StatusCodes.BadSessionClosed,
            (uint)StatusCodes.BadSessionNotActivated,
            (uint)StatusCodes.BadServerHalted,
            (uint)StatusCodes.BadCertificateInvalid,
            (uint)StatusCodes.BadCertificateUntrusted,
            (uint)StatusCodes.BadCertificateTimeInvalid,
            (uint)StatusCodes.BadCertificateRevoked
        ];

        private List<SessionReconnectHandler> _reconnectHandlers = new List<SessionReconnectHandler>();
        private object _reconnectHandlersLock = new object();

        private Dictionary<string, uint> _missedKeepAlives = new Dictionary<string, uint>();
        private object _missedKeepAlivesLock = new object();

        // Keyed by reference: a session's hash code changes once it is closed, so an equality
        // lookup would no longer find the type system of a closed session to dispose it.
        private readonly Dictionary<ISession, ComplexTypeSystem> _complexTypeList = new Dictionary<ISession, ComplexTypeSystem>(System.Collections.Generic.ReferenceEqualityComparer.Instance);

        /// <summary>The tag type of a form with a <c>uav:structureDefinition</c>, which reads and writes the whole structure.</summary>
        public const string StructureTagType = "Structure";

        // The structure layouts of the variables structure tags address, read from the server once per connection.
        private readonly Dictionary<string, RemoteStructure> _remoteStructures = new(StringComparer.Ordinal);

        // The built-in type of each variable written, so that a value is sent as the type the server expects.
        private readonly ConcurrentDictionary<string, BuiltInType> _variableBuiltInTypes = new(StringComparer.Ordinal);
        private readonly Lock _remoteStructuresLock = new();

        private sealed record RemoteStructure(UAStructureDefinition Definition, ExpandedNodeId EncodingId);

        /// <summary>The structure DataTypes met while browsing, so every structure type gets one name and one layout.</summary>
        private sealed class StructureTypes
        {
            public Dictionary<NodeId, UAStructureDefinition> Definitions { get; } = new();

            public Dictionary<NodeId, NodeId> EncodingIds { get; } = new();

            public HashSet<NodeId> InProgress { get; } = new();

            public Dictionary<string, NodeId> Names { get; } = new(StringComparer.OrdinalIgnoreCase);
        }

        public bool IsConnected => _session != null && _session.Connected;

        /// <summary>Whether connecting loads the data types of the server, which reading and writing structures need.</summary>
        public bool LoadComplexTypes { get; init; } = true;

        /// <summary>The manufacturer, product name and software version in the BuildInfo of the connected server.</summary>
        public async Task<AssetIdentity> ReadBuildInfoAsync(CancellationToken cancellationToken = default)
        {
            if (_session == null)
            {
                return null;
            }

            string manufacturer = await ReadStringAsync(VariableIds.Server_ServerStatus_BuildInfo_ManufacturerName, cancellationToken).ConfigureAwait(false);
            string product = await ReadStringAsync(VariableIds.Server_ServerStatus_BuildInfo_ProductName, cancellationToken).ConfigureAwait(false);
            string version = await ReadStringAsync(VariableIds.Server_ServerStatus_BuildInfo_SoftwareVersion, cancellationToken).ConfigureAwait(false);
            return AssetIdentity.Create(manufacturer, product, version);
        }

        private async Task<string> ReadStringAsync(NodeId nodeId, CancellationToken cancellationToken)
        {
            try
            {
                DataValue value = await _session.ReadValueAsync(nodeId, cancellationToken).ConfigureAwait(false);
                return VariantConversion.ToClrValue(value.WrappedValue) as string;
            }
            catch (ServiceResultException ex)
            {
                Log.Logger.Debug(ex, "Could not read {NodeId} from the OPC UA server {Endpoint}.", nodeId, _endpoint);
                return null;
            }
        }

        public async Task ConnectAsync(string ipAddress, int port, CancellationToken cancellationToken = default)
        {
            _endpoint = ipAddress + ":" + port;
            string url = BuildEndpointUrl(ipAddress, port);

            var username = Environment.GetEnvironmentVariable(UsernameVariable);
            var password = Environment.GetEnvironmentVariable(PasswordVariable);

            await _connectionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                _url = url;
                await ConnectSessionAsync(url, username, password, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _connectionGate.Release();
            }
        }

        public async Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            await _connectionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                _url = null;
                await CloseSessionAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _connectionGate.Release();
            }
        }

        /// <summary>
        /// Gives up the session, also when its server is gone or does not answer, so that the next
        /// connect opens a new one with the certificates both sides have by then.
        /// </summary>
        private async Task CloseSessionAsync(CancellationToken cancellationToken)
        {
            StopReconnecting();

            ISession session = _session;
            _session = null;

            if (session != null)
            {
                session.KeepAlive -= KeepAliveHandler;

                try
                {
                    await session.CloseAsync(cancellationToken).WaitAsync(s_closeTimeout, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    Log.Logger.Debug("The session to the OPC UA server {Endpoint} was not closed cleanly: {Reason}", _endpoint, ex.Message);
                }
            }

            lock (_remoteStructuresLock)
            {
                _remoteStructures.Clear();
            }

            DisposeComplexTypes();
        }

        private void StopReconnecting()
        {
            SessionReconnectHandler[] handlers;
            lock (_reconnectHandlersLock)
            {
                handlers = _reconnectHandlers.ToArray();
                _reconnectHandlers.Clear();
            }

            foreach (SessionReconnectHandler handler in handlers)
            {
                handler.Dispose();
            }

            lock (_missedKeepAlivesLock)
            {
                _missedKeepAlives.Clear();
            }
        }

        private bool IsReconnecting(ISession session)
        {
            lock (_reconnectHandlersLock)
            {
                return _reconnectHandlers.Exists(handler => ReferenceEquals(handler.Session, session));
            }
        }

        /// <summary>
        /// Whether a failed request says that the connection is gone, rather than something about the
        /// node it was for. The SDK's own reconnect keeps the certificates the session was opened with,
        /// so after a certificate renewal on either side only a new session helps, which the
        /// translator opens when a read fails.
        /// </summary>
        private bool IsConnectionLost(ISession session, Exception ex)
        {
            return (ex is ServiceResultException failure && s_connectionErrors.Contains(failure.StatusCode.Code))
                || IsReconnecting(session);
        }

        /// <summary>
        /// Opens a new session when the current one is broken. Tags are polled, so their failed reads
        /// do that, but an asset with nothing but actions has no reads.
        /// </summary>
        private async Task ReplaceBrokenSessionAsync(CancellationToken cancellationToken)
        {
            if (!IsSessionBroken())
            {
                return;
            }

            await _connectionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (IsSessionBroken())
                {
                    await CloseSessionAsync(cancellationToken).ConfigureAwait(false);
                    await ConnectSessionAsync(
                        _url,
                        Environment.GetEnvironmentVariable(UsernameVariable),
                        Environment.GetEnvironmentVariable(PasswordVariable),
                        cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                _connectionGate.Release();
            }
        }

        private bool IsSessionBroken()
        {
            ISession session = _session;
            return _url != null && (session == null || IsReconnecting(session));
        }

        /// <summary>
        /// Disposes the type systems kept per session, which releases their node caches.
        /// When <paramref name="keep"/> is given, its type system is kept.
        /// </summary>
        private void DisposeComplexTypes(ISession keep = null)
        {
            foreach (ISession session in new List<ISession>(_complexTypeList.Keys))
            {
                if (!ReferenceEquals(session, keep))
                {
                    _complexTypeList[session].Dispose();
                    _complexTypeList.Remove(session);
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await DisconnectAsync().ConfigureAwait(false);
        }

        public string GetRemoteEndpoint()
        {
            return _endpoint;
        }

        private string BuildEndpointUrl(string ipAddress, int port)
        {
            // If the caller already provided a full OPC UA URL, use it as-is.
            if (!string.IsNullOrEmpty(ipAddress) && ipAddress.Contains("://"))
            {
                return ipAddress;
            }

            // If the caller passed only the scheme portion (e.g. "opc.tcp") because the
            // endpoint URL was split on ':', or supplied no usable host, fall back to the
            // last known endpoint.
            bool noUsableHost = string.IsNullOrWhiteSpace(ipAddress)
                                || ipAddress.Equals("opc.tcp", StringComparison.OrdinalIgnoreCase);

            if (noUsableHost && !string.IsNullOrEmpty(_endpoint))
            {
                return _endpoint;
            }

            // Plain host[:port] pair.
            return port > 0
                ? "opc.tcp://" + ipAddress + ":" + port
                : "opc.tcp://" + ipAddress;
        }

        public async Task<object> ReadAsync(AssetTag tag, CancellationToken cancellationToken = default)
        {
            if (IsStructureTag(tag))
            {
                return await ReadStructureAsync(tag, cancellationToken).ConfigureAwait(false);
            }

            object value = null;

            Variant? read = await ReadVariantAsync(tag.Address, cancellationToken).ConfigureAwait(false);
            object rawValue = (read is Variant variant) ? VariantConversion.ToClrValue(variant) : null;

            // An array variable is read as an array of the tag type; a ByteString is a scalar.
            if ((rawValue is Array elements) && (read.Value.TypeInfo.ValueRank >= ValueRanks.OneDimension))
            {
                return ToTypedArray(tag, elements);
            }

            byte[] tagBytes = ToBytes(rawValue);

            if ((tagBytes != null) && (tagBytes.Length > 0))
            {

                if (tag.Type == "Float")
                {
                    value = BitConverter.ToSingle(tagBytes);
                }
                else if (tag.Type == "Boolean")
                {
                    value = BitConverter.ToBoolean(tagBytes);
                }
                else if (tag.Type == "Integer")
                {
                    value = BitConverter.ToInt32(tagBytes);
                }
                else if (tag.Type == "String")
                {
                    value = Encoding.UTF8.GetString(tagBytes);
                }
                else if (tag.Type == "Byte")
                {
                    value = tagBytes[0];
                }
                else if (tag.Type == "SByte")
                {
                    value = (sbyte)tagBytes[0];
                }
                else if (tag.Type == "Short" || tag.Type == "Int16")
                {
                    value = BitConverter.ToInt16(tagBytes);
                }
                else if (tag.Type == "UShort" || tag.Type == "UInt16" || tag.Type == "UnsignedShort")
                {
                    value = BitConverter.ToUInt16(tagBytes);
                }
                else if (tag.Type == "UInteger" || tag.Type == "UInt32" || tag.Type == "UnsignedInt")
                {
                    value = BitConverter.ToUInt32(tagBytes);
                }
                else if (tag.Type == "Long" || tag.Type == "Int64")
                {
                    value = BitConverter.ToInt64(tagBytes);
                }
                else if (tag.Type == "ULong" || tag.Type == "UInt64" || tag.Type == "UnsignedLong")
                {
                    value = BitConverter.ToUInt64(tagBytes);
                }
                else if (tag.Type == "Double")
                {
                    value = BitConverter.ToDouble(tagBytes);
                }
                else
                {
                    throw new ArgumentException("Type not supported by OPC UA.");
                }
            }

            return value;
        }

        public async Task WriteAsync(AssetTag tag, object value, CancellationToken cancellationToken = default)
        {
            if (IsStructureTag(tag))
            {
                await WriteStructureAsync(tag, value, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (TryGetArrayElements(tag, value, out List<object> elements))
            {
                Array typedElements = (Array)await ToVariableTypeAsync(tag, ToTypedArray(tag, elements), cancellationToken).ConfigureAwait(false);
                await WriteVariantAsync(tag.Address, ArrayVariant(typedElements), cancellationToken).ConfigureAwait(false);
                return;
            }

            object typedValue;
            if (tag.Type == "Float")
            {
                typedValue = float.Parse(value.ToString());
            }
            else if (tag.Type == "Boolean")
            {
                typedValue = bool.Parse(value.ToString());
            }
            else if (tag.Type == "Integer")
            {
                typedValue = int.Parse(value.ToString());
            }
            else if (tag.Type == "String")
            {
                typedValue = value.ToString();
            }
            else if (tag.Type == "Byte")
            {
                typedValue = byte.Parse(value.ToString());
            }
            else if (tag.Type == "SByte")
            {
                typedValue = sbyte.Parse(value.ToString());
            }
            else if (tag.Type == "Short" || tag.Type == "Int16")
            {
                typedValue = short.Parse(value.ToString());
            }
            else if (tag.Type == "UShort" || tag.Type == "UInt16" || tag.Type == "UnsignedShort")
            {
                typedValue = ushort.Parse(value.ToString());
            }
            else if (tag.Type == "UInteger" || tag.Type == "UInt32" || tag.Type == "UnsignedInt")
            {
                typedValue = uint.Parse(value.ToString());
            }
            else if (tag.Type == "Long" || tag.Type == "Int64")
            {
                typedValue = long.Parse(value.ToString());
            }
            else if (tag.Type == "ULong" || tag.Type == "UInt64" || tag.Type == "UnsignedLong")
            {
                typedValue = ulong.Parse(value.ToString());
            }
            else if (tag.Type == "Double")
            {
                typedValue = double.Parse(value.ToString());
            }
            else
            {
                throw new ArgumentException("Type not supported by OPC UA.");
            }

            typedValue = await ToVariableTypeAsync(tag, typedValue, cancellationToken).ConfigureAwait(false);

            // The value is runtime-typed (it arrives as object from the driver contract),
            // so the (object, TypeInfo) constructor is the only applicable overload; see
            // NodeFactory.CreateVariable for the rationale.
#pragma warning disable CS0618 // Type or member is obsolete
            Variant variant = new(typedValue, TypeInfo.Construct(typedValue));
#pragma warning restore CS0618

            await WriteVariantAsync(tag.Address, variant, cancellationToken).ConfigureAwait(false);
        }

        private NodeId ResolveNodeId(string addressWithinAsset)
        {
            // new NodeId(string) ignores ns= prefixes, so parse as an expanded node id.
            return ExpandedNodeId.ToNodeId(ExpandedNodeId.Parse(addressWithinAsset), _session.NamespaceUris);
        }

        /// <summary>The value of the variable, or null when there is no session or the server cannot read it.</summary>
        private async Task<Variant?> ReadVariantAsync(string addressWithinAsset, CancellationToken cancellationToken)
        {
            ISession session = _session;
            if (session == null)
            {
                return null;
            }

            NodeId nodeId = ExpandedNodeId.ToNodeId(ExpandedNodeId.Parse(addressWithinAsset), session.NamespaceUris);
            try
            {
                DataValue value = await session.ReadValueAsync(nodeId, cancellationToken).ConfigureAwait(false);
                return value.WrappedValue;
            }
            catch (Exception ex) when ((ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested) && !IsConnectionLost(session, ex))
            {
                // The node no longer exists on the server (e.g. ephemeral diagnostics
                // nodes whose owning session/subscription has been closed). Treat as
                // "no value" rather than failing the whole asset and triggering a reconnect.
                Log.Logger.Warning("Node {NodeId} not readable on server, skipping. ({Reason})", nodeId, ex.Message);
                return null;
            }
        }

        private static byte[] ToBytes(object rawValue)
        {
            return rawValue switch
            {
                null       => Array.Empty<byte>(),
                float f    => BitConverter.GetBytes(f),
                double d   => BitConverter.GetBytes(d),
                bool b     => BitConverter.GetBytes(b),
                int i      => BitConverter.GetBytes(i),
                uint ui    => BitConverter.GetBytes(ui),
                short s    => BitConverter.GetBytes(s),
                ushort us  => BitConverter.GetBytes(us),
                long l     => BitConverter.GetBytes(l),
                ulong ul   => BitConverter.GetBytes(ul),
                sbyte sb   => BitConverter.GetBytes((long)sb),
                byte by    => new[] { by },
                string str => Encoding.UTF8.GetBytes(str),
                byte[] arr => arr,
                _          => Encoding.UTF8.GetBytes(rawValue.ToString() ?? string.Empty)
            };
        }

        private static bool IsStructureTag(AssetTag tag) => string.Equals(tag?.Type, StructureTagType, StringComparison.Ordinal);

        /// <summary>The CLR type of a value of the tag type, or null when the driver does not support the type.</summary>
        private static Type ClrTypeOf(string tagType)
        {
            return tagType switch
            {
                "Float" => typeof(float),
                "Double" => typeof(double),
                "Boolean" => typeof(bool),
                "Integer" => typeof(int),
                "String" => typeof(string),
                "Byte" => typeof(byte),
                "SByte" => typeof(sbyte),
                "Short" or "Int16" => typeof(short),
                "UShort" or "UInt16" or "UnsignedShort" => typeof(ushort),
                "UInteger" or "UInt32" or "UnsignedInt" => typeof(uint),
                "Long" or "Int64" => typeof(long),
                "ULong" or "UInt64" or "UnsignedLong" => typeof(ulong),
                _ => null
            };
        }

        /// <summary>The elements as an array of the CLR type of the tag type, for example a float[] for a Float tag.</summary>
        private static Array ToTypedArray(AssetTag tag, IList elements)
        {
            Type elementType = ClrTypeOf(tag.Type) ?? throw new ArgumentException("Type not supported by OPC UA.");
            Array result = Array.CreateInstance(elementType, elements.Count);
            for (int i = 0; i < elements.Count; i++)
            {
                result.SetValue(ConvertElement(elements[i], elementType, $"{tag.Name}[{i}]"), i);
            }

            return result;
        }

        private static object ConvertElement(object value, Type type, string path)
        {
            if (value is JValue json)
            {
                value = json.Value;
            }

            if (type == typeof(string))
            {
                return value switch
                {
                    null => null,
                    DateTime time => DateTime.SpecifyKind(time, (time.Kind == DateTimeKind.Unspecified) ? DateTimeKind.Utc : time.Kind).ToString("o", CultureInfo.InvariantCulture),
                    byte[] bytes => Convert.ToBase64String(bytes),
                    _ => Convert.ToString(value, CultureInfo.InvariantCulture)
                };
            }

            try
            {
                if ((type == typeof(bool)) && (value is string text))
                {
                    return bool.Parse(text);
                }

                return Convert.ChangeType(value ?? throw new FormatException("the element has no value."), type, CultureInfo.InvariantCulture);
            }
            catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
            {
                throw new ArgumentException($"{path}: {value} is not a valid {type.Name}: {ex.Message}", ex);
            }
        }

        /// <summary>
        /// The numeric value, or array of them, converted to the built-in type of the variable when the tag has
        /// another numeric type, e.g. a Short tag of an SByte variable, which the server would reject with
        /// BadTypeMismatch. Any other value, or one of a variable whose type is unknown, is returned unchanged.
        /// </summary>
        private async Task<object> ToVariableTypeAsync(AssetTag tag, object value, CancellationToken cancellationToken)
        {
            Type valueType = (value is Array array) ? array.GetType().GetElementType() : value?.GetType();
            if (!IsNumeric(valueType))
            {
                return value;
            }

            Type variableType = NumericClrTypeOf(await VariableBuiltInTypeAsync(tag.Address, cancellationToken).ConfigureAwait(false));
            if ((variableType == null) || (variableType == valueType))
            {
                return value;
            }

            if (value is Array elements)
            {
                Array converted = Array.CreateInstance(variableType, elements.Length);
                for (int i = 0; i < elements.Length; i++)
                {
                    converted.SetValue(ConvertElement(elements.GetValue(i), variableType, $"{tag.Name}[{i}]"), i);
                }

                return converted;
            }

            return ConvertElement(value, variableType, tag.Name);
        }

        private static bool IsNumeric(Type type) => (type != null) && (Type.GetTypeCode(type) is >= TypeCode.SByte and <= TypeCode.Double);

        private static Type NumericClrTypeOf(BuiltInType builtInType)
        {
            return builtInType switch
            {
                BuiltInType.SByte => typeof(sbyte),
                BuiltInType.Byte => typeof(byte),
                BuiltInType.Int16 => typeof(short),
                BuiltInType.UInt16 => typeof(ushort),
                BuiltInType.Int32 => typeof(int),
                BuiltInType.UInt32 => typeof(uint),
                BuiltInType.Int64 => typeof(long),
                BuiltInType.UInt64 => typeof(ulong),
                BuiltInType.Float => typeof(float),
                BuiltInType.Double => typeof(double),
                _ => null
            };
        }

        /// <summary>The built-in type of the DataType of the variable, or Null when the server cannot tell it.</summary>
        private async Task<BuiltInType> VariableBuiltInTypeAsync(string addressWithinAsset, CancellationToken cancellationToken)
        {
            if (_session == null)
            {
                return BuiltInType.Null;
            }

            if (_variableBuiltInTypes.TryGetValue(addressWithinAsset, out BuiltInType known))
            {
                return known;
            }

            try
            {
                ArrayOf<ReadValueId> nodesToRead = new(new[] { new ReadValueId() { NodeId = ResolveNodeId(addressWithinAsset), AttributeId = Attributes.DataType } });
                ReadResponse response = await _session.ReadAsync(null, 0, TimestampsToReturn.Neither, nodesToRead, cancellationToken).ConfigureAwait(false);
                if ((response.Results.Count == 0) || (VariantConversion.ToClrValue(response.Results[0].WrappedValue) is not NodeId dataTypeId) || dataTypeId.IsNull)
                {
                    return BuiltInType.Null;
                }

                BuiltInType builtInType = await BuiltInTypeOfAsync(dataTypeId, cancellationToken).ConfigureAwait(false);
                if (builtInType != BuiltInType.Null)
                {
                    _variableBuiltInTypes[addressWithinAsset] = builtInType;
                }

                return builtInType;
            }
            catch (ServiceResultException ex)
            {
                Log.Logger.Debug("The DataType of the variable {Address} is unknown: {Error}", addressWithinAsset, ex.Message);
                return BuiltInType.Null;
            }
        }

        /// <summary>
        /// The elements of a value that is an array: a CLR array or list, a JSON array, or the text of one for a tag
        /// that is not a String. Any other value is a scalar.
        /// </summary>
        private static bool TryGetArrayElements(AssetTag tag, object value, out List<object> elements)
        {
            elements = null;
            if ((value is string text) && (tag.Type != "String") && text.TrimStart().StartsWith('['))
            {
                try
                {
                    value = JArray.Parse(text);
                }
                catch (JsonException)
                {
                    return false;
                }
            }

            if ((value is null) || (value is string) || (value is IDictionary) || (value is JObject) || (value is not IEnumerable items))
            {
                return false;
            }

            elements = new List<object>();
            foreach (object item in items)
            {
                elements.Add(item);
            }

            return true;
        }

        /// <summary>A one-dimensional array Variant of the elements; a byte[] is an array of Byte, not a ByteString.</summary>
        private static Variant ArrayVariant(Array elements)
        {
            return elements switch
            {
                float[] a => new Variant(new ArrayOf<float>(a)),
                double[] a => new Variant(new ArrayOf<double>(a)),
                bool[] a => new Variant(new ArrayOf<bool>(a)),
                int[] a => new Variant(new ArrayOf<int>(a)),
                string[] a => new Variant(new ArrayOf<string>(a)),
                // the CLR lets an sbyte[] pass as a byte[], so it is matched first
                sbyte[] a => new Variant(new ArrayOf<sbyte>(a)),
                byte[] a => new Variant(new ArrayOf<byte>(a)),
                short[] a => new Variant(new ArrayOf<short>(a)),
                ushort[] a => new Variant(new ArrayOf<ushort>(a)),
                uint[] a => new Variant(new ArrayOf<uint>(a)),
                long[] a => new Variant(new ArrayOf<long>(a)),
                ulong[] a => new Variant(new ArrayOf<ulong>(a)),
                _ => throw new ArgumentException("Type not supported by OPC UA.")
            };
        }

        private async Task WriteVariantAsync(string addressWithinAsset, Variant variant, CancellationToken cancellationToken)
        {
            if (_session == null)
            {
                return;
            }

            WriteValue nodeToWrite = new()
            {
                NodeId = ResolveNodeId(addressWithinAsset),
                AttributeId = Attributes.Value,
                Value = new DataValue(variant)
            };

            ArrayOf<WriteValue> nodesToWrite = new(new[] { nodeToWrite });

            RequestHeader requestHeader = new()
            {
                ReturnDiagnostics = (uint)DiagnosticsMasks.All
            };

            WriteResponse response = await _session.WriteAsync(
                requestHeader,
                nodesToWrite,
                cancellationToken).ConfigureAwait(false);

            ClientBase.ValidateResponse(response.Results, nodesToWrite);
            ClientBase.ValidateDiagnosticInfos(response.DiagnosticInfos, nodesToWrite);

            if (StatusCode.IsBad(response.Results[0]))
            {
                throw ServiceResultException.Create(response.Results[0], 0, response.DiagnosticInfos, response.ResponseHeader.StringTable);
            }
        }

        /// <summary>
        /// Reads a structure variable as one member per field, or an array of structures as an array of such
        /// dictionaries, which the translator encodes as values of the structure DataType it registered.
        /// </summary>
        private async Task<object> ReadStructureAsync(AssetTag tag, CancellationToken cancellationToken)
        {
            if (_session == null)
            {
                return null;
            }

            Variant? read = await ReadVariantAsync(tag.Address, cancellationToken).ConfigureAwait(false);
            object rawValue = (read is Variant variant) ? VariantConversion.ToClrValue(variant) : null;
            if (rawValue == null)
            {
                return null;
            }

            RemoteStructure remote = await GetRemoteStructureAsync(tag.Address, cancellationToken).ConfigureAwait(false);
            return rawValue switch
            {
                ExtensionObject structure => DecodeRemote(remote, structure, tag.Name),
                ExtensionObject[] structures => DecodeRemote(remote, structures, tag.Name),
                _ => throw new ArgumentException($"{tag.Name}: the OPC UA variable {tag.Address} does not hold a structure.")
            };
        }

        private Dictionary<string, object> DecodeRemote(RemoteStructure remote, ExtensionObject structure, string path)
        {
            if (structure.IsNull)
            {
                return null;
            }

            return UAStructureCodec.Decode(remote.Definition, BodyOf(structure, _session.MessageContext, path), _session.MessageContext, localLayout: false, path);
        }

        private IDictionary<string, object>[] DecodeRemote(RemoteStructure remote, ExtensionObject[] structures, string path)
        {
            IDictionary<string, object>[] result = new IDictionary<string, object>[structures.Length];
            for (int i = 0; i < structures.Length; i++)
            {
                result[i] = DecodeRemote(remote, structures[i], $"{path}[{i}]") ?? new Dictionary<string, object>(StringComparer.Ordinal);
            }

            return result;
        }

        /// <summary>
        /// Writes a structure variable. The value is the structure of the translator's own DataType, or an object
        /// with a member per field to change; fields it does not name keep their current value on the server.
        /// An array of structures is written element by element in the same way.
        /// </summary>
        private async Task WriteStructureAsync(AssetTag tag, object value, CancellationToken cancellationToken)
        {
            if (_session == null)
            {
                return;
            }

            RemoteStructure remote = await GetRemoteStructureAsync(tag.Address, cancellationToken).ConfigureAwait(false);
            if (remote.EncodingId.IsNull)
            {
                throw new ArgumentException($"{tag.Name}: the structure DataType of {tag.Address} names no binary encoding, so it cannot be written.");
            }

            Variant? read = await ReadVariantAsync(tag.Address, cancellationToken).ConfigureAwait(false);
            object current = (read is Variant variant) ? VariantConversion.ToClrValue(variant) : null;

            List<object> updates = StructureUpdates(value, remote.Definition, tag.Name, out bool isArray);
            if ((current != null) && ((current is ExtensionObject[]) != isArray))
            {
                throw new ArgumentException(isArray
                    ? $"{tag.Name}: the OPC UA variable {tag.Address} holds one {remote.Definition.TypeName} structure, not an array."
                    : $"{tag.Name}: the OPC UA variable {tag.Address} holds an array of {remote.Definition.TypeName} structures; write a JSON array.");
            }

            if (!isArray)
            {
                Dictionary<string, object> currentFields = (current is ExtensionObject structure) ? DecodeRemote(remote, structure, tag.Name) : null;
                Dictionary<string, object> fields = UAStructureCodec.Merge(remote.Definition, currentFields, updates[0], tag.Name);
                await WriteVariantAsync(tag.Address, Variant.From(EncodeRemote(remote, fields, tag.Name)), cancellationToken).ConfigureAwait(false);
                return;
            }

            IDictionary<string, object>[] currentElements = (current is ExtensionObject[] structures) ? DecodeRemote(remote, structures, tag.Name) : [];
            ExtensionObject[] elements = new ExtensionObject[updates.Count];
            for (int i = 0; i < updates.Count; i++)
            {
                string path = $"{tag.Name}[{i}]";
                IDictionary<string, object> currentFields = (i < currentElements.Length) ? currentElements[i] : null;
                elements[i] = EncodeRemote(remote, UAStructureCodec.Merge(remote.Definition, currentFields, updates[i], path), path);
            }

            await WriteVariantAsync(tag.Address, new Variant(new ArrayOf<ExtensionObject>(elements)), cancellationToken).ConfigureAwait(false);
        }

        /// <summary>The field values of each structure the value holds; a structure of the translator's DataType is decoded first.</summary>
        private static List<object> StructureUpdates(object value, UAStructureDefinition definition, string path, out bool isArray)
        {
            if ((value is string text) && text.TrimStart().StartsWith('['))
            {
                try
                {
                    value = JArray.Parse(text);
                }
                catch (JsonException ex)
                {
                    throw new ArgumentException($"{path}: the structure array is not a JSON array: {ex.Message}", ex);
                }
            }

            isArray = (value is IEnumerable) && (value is not string) && (value is not IDictionary) && (value is not IDictionary<string, object>) && (value is not JObject);
            List<object> updates = new();
            foreach (object element in isArray ? (IEnumerable)value : new[] { value })
            {
                updates.Add((element is ExtensionObject local) ? DecodeLocal(definition, local, path) : element);
            }

            return updates;
        }

        /// <summary>Decodes a structure of the DataType the translator registered for the definition, where a DateTime is a String.</summary>
        private static Dictionary<string, object> DecodeLocal(UAStructureDefinition definition, ExtensionObject structure, string path)
        {
            IServiceMessageContext context = ServiceMessageContext.Create(Program.Telemetry);
            return UAStructureCodec.Decode(definition, BodyOf(structure, context, path), context, localLayout: true, path);
        }

        private ExtensionObject EncodeRemote(RemoteStructure remote, Dictionary<string, object> fields, string path)
        {
            byte[] body = UAStructureCodec.Encode(remote.Definition, fields, _session.MessageContext, path);
            return new ExtensionObject(remote.EncodingId, new ByteString(body));
        }

        private static byte[] BodyOf(ExtensionObject structure, IServiceMessageContext context, string path)
        {
            if (structure.TryGetAsBinary(out ByteString binary, context))
            {
                return binary.IsNull ? [] : binary.ToArray();
            }

            // a structure the session decoded with the server's types re-encodes to the binary layout it was sent in
            if (structure.TryGetValue(out IEncodeable decoded, context) && (decoded != null))
            {
                using BinaryEncoder encoder = new(context);
                decoded.Encode(encoder);
                return encoder.CloseAndReturnBuffer();
            }

            throw new ArgumentException($"{path}: the structure value is neither binary encoded nor a decoded structure.");
        }

        /// <summary>The layout and binary encoding of the structure DataType of the variable, read once per connection.</summary>
        private async Task<RemoteStructure> GetRemoteStructureAsync(string addressWithinAsset, CancellationToken cancellationToken)
        {
            lock (_remoteStructuresLock)
            {
                if (_remoteStructures.TryGetValue(addressWithinAsset, out RemoteStructure known))
                {
                    return known;
                }
            }

            NodeId nodeId = ResolveNodeId(addressWithinAsset);
            ArrayOf<ReadValueId> nodesToRead = new(new[] { new ReadValueId() { NodeId = nodeId, AttributeId = Attributes.DataType } });
            ReadResponse response = await _session.ReadAsync(null, 0, TimestampsToReturn.Neither, nodesToRead, cancellationToken).ConfigureAwait(false);
            NodeId dataTypeId = ((response.Results.Count > 0) && (VariantConversion.ToClrValue(response.Results[0].WrappedValue) is NodeId id)) ? id : NodeId.Null;

            StructureTypes types = new();
            UAStructureDefinition definition = dataTypeId.IsNull ? null : await DescribeStructureAsync(dataTypeId, types, 1, cancellationToken).ConfigureAwait(false);
            if (definition == null)
            {
                throw new ArgumentException($"The OPC UA variable {addressWithinAsset} does not have a structure DataType the driver can read and write.");
            }

            ExpandedNodeId encodingId = types.EncodingIds.TryGetValue(dataTypeId, out NodeId encoding) && !encoding.IsNull ? new ExpandedNodeId(encoding) : ExpandedNodeId.Null;
            RemoteStructure remote = new(definition, encodingId);
            lock (_remoteStructuresLock)
            {
                _remoteStructures[addressWithinAsset] = remote;
            }

            return remote;
        }

        private async Task ConnectSessionAsync(string endpointUrl, string username, string password, CancellationToken cancellationToken)
        {
            // check if the required session is already available
            if (_session != null && _session.Endpoint.EndpointUrl == endpointUrl)
            {
                return;
            }

            ApplicationConfiguration configuration = Program.App.ApplicationConfiguration;

            var selectedEndpoint = await CoreClientUtils.SelectEndpointAsync(configuration, endpointUrl, true, Program.Telemetry, cancellationToken).ConfigureAwait(false);
            if (selectedEndpoint == null && AllowUnsecureConnections)
            {
                selectedEndpoint = await CoreClientUtils.SelectEndpointAsync(configuration, endpointUrl, false, Program.Telemetry, cancellationToken).ConfigureAwait(false);
                if (selectedEndpoint != null)
                {
                    Log.Logger.Warning("The OPC UA server {EndpointUrl} offers no secured endpoint, connecting without security because {Variable} is set.", endpointUrl, AllowUnsecureVariable);
                }
            }

            if (selectedEndpoint == null)
            {
                throw new ServiceResultException(StatusCodes.BadSecurityPolicyRejected, $"The OPC UA server {endpointUrl} offers no secured endpoint. Set {AllowUnsecureVariable} to connect without security.");
            }

            // The configured endpoint keeps the discovered endpoints, which the session compares
            // with the ones CreateSession returns. Updating its description keeps them.
            var configuredEndpoint = new ConfiguredEndpoint(null, selectedEndpoint, EndpointConfiguration.Create(configuration));
            ArrayOf<EndpointDescription> endpoints = configuredEndpoint.DiscoveryEndpoints.IsEmpty ? new[] { selectedEndpoint } : configuredEndpoint.DiscoveryEndpoints;

            UserTokenType requestedTokenType = string.IsNullOrEmpty(username) ? UserTokenType.Anonymous : UserTokenType.UserName;
            (EndpointDescription identityEndpoint, UserTokenType tokenType) = SelectEndpoint(configuration, endpointUrl, selectedEndpoint, endpoints, requestedTokenType, AllowUnsecureConnections);
            if (!ReferenceEquals(identityEndpoint, selectedEndpoint))
            {
                configuredEndpoint.Update(identityEndpoint);

                // like CoreClientUtils.SelectEndpointAsync, connect to the host the server was discovered on
                Uri discoveryUrl = CoreClientUtils.GetDiscoveryUrl(endpointUrl);
                Uri identityUrl = Utils.ParseUri(configuredEndpoint.Description.EndpointUrl);
                if (identityUrl != null && identityUrl.Scheme == discoveryUrl.Scheme)
                {
                    configuredEndpoint.Description.EndpointUrl = new UriBuilder(identityUrl) { Host = discoveryUrl.IdnHost, Port = discoveryUrl.Port }.ToString();
                }
            }

            var timeout = (uint)configuration.ClientConfiguration.DefaultSessionTimeout;

            UserIdentity userIdentity = tokenType == UserTokenType.UserName
                ? new UserIdentity(username, Encoding.UTF8.GetBytes(password ?? string.Empty))
                : new UserIdentity(new AnonymousIdentityToken());

            try
            {
                _session = await new DefaultSessionFactory(Program.Telemetry).CreateAsync(
                    Program.App.ApplicationConfiguration,
                    configuredEndpoint,
                    true,
                    false,
                    Program.App.ApplicationConfiguration.ApplicationName,
                    timeout,
                    userIdentity,
                    default
                ).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Logger.Error(ex, "Failed to open a session to the OPC UA server {EndpointUrl}.", endpointUrl);
                throw;
            }

            // enable diagnostics
            _session.ReturnDiagnostics = DiagnosticsMasks.All;

            // register keep alive callback
            _session.KeepAlive += KeepAliveHandler;

            // enable subscriptions transfer
            _session.DeleteSubscriptionsOnClose = false;
            _session.TransferSubscriptionsOnReconnect = true;

            if (!LoadComplexTypes)
            {
                return;
            }

            // load complex type system
            try
            {
                if (!_complexTypeList.ContainsKey(_session))
                {
                    // SDK 2.0.0 moved ComplexTypeSystem to Opc.Ua.Core.Schema; it now resolves
                    // types through an IComplexTypeResolver rather than the session directly.
                    // The type system owns the resolver and its node cache, so disposing it
                    // (see DisposeComplexTypes) releases both. Loaded types stay registered in
                    // the session's encodeable factory.
                    _complexTypeList.Add(_session, new ComplexTypeSystem(
                        new NodeCacheResolver(_session, Program.Telemetry),
                        new DefaultComplexTypeFactory(),
                        Program.Telemetry,
                        ownsResolver: true));
                }

                await _complexTypeList[_session].LoadAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Logger.Error(ex.Message, ex);
            }
        }

        /// <summary>
        /// Selects the endpoint a session is opened on, together with the user token type it logs
        /// in with. <paramref name="selected"/> is the endpoint chosen by security only; it is kept
        /// when it accepts the token type. Otherwise only endpoints whose user token policies accept
        /// it are considered, because the SDK rejects an identity the endpoint does not offer.
        /// Secured endpoints are preferred; unsecured ones are only used when
        /// <paramref name="allowUnsecure"/> is set. When a user name is configured but the server
        /// offers no user name token at all, the session logs in anonymously instead, as the
        /// credentials are shared by all OPC UA assets.
        /// </summary>
        private static (EndpointDescription Endpoint, UserTokenType TokenType) SelectEndpoint(
            ApplicationConfiguration configuration,
            string endpointUrl,
            EndpointDescription selected,
            ArrayOf<EndpointDescription> endpoints,
            UserTokenType tokenType,
            bool allowUnsecure)
        {
            if (Accepts(selected, tokenType))
            {
                return (selected, tokenType);
            }

            Uri url = new(endpointUrl);
            selected = SelectEndpointAccepting(configuration, endpointUrl, url, endpoints, tokenType, allowUnsecure);
            if (selected != null)
            {
                return (selected, tokenType);
            }

            if (tokenType == UserTokenType.UserName && !endpoints.Contains(e => Accepts(e, UserTokenType.UserName)))
            {
                selected = SelectEndpointAccepting(configuration, endpointUrl, url, endpoints, UserTokenType.Anonymous, allowUnsecure);
                if (selected != null)
                {
                    Log.Logger.Warning("The OPC UA server {EndpointUrl} accepts no user name, logging in anonymously although {Variable} is set.", endpointUrl, UsernameVariable);
                    return (selected, UserTokenType.Anonymous);
                }
            }

            // Lists the user token types per security mode, so it shows when an identity is
            // only accepted without security.
            string offered = string.Join("; ", endpoints.ToArray()
                .Where(e => e != null)
                .GroupBy(e => e.SecurityMode)
                .OrderByDescending(g => g.Key)
                .Select(g => $"{g.Key}: {TokenTypes(g)}"));

            // A translator's own address is easily mistaken for the asset's, e.g. the host
            // address of its container. Another translator has the same ApplicationUri, so this
            // only adds a hint.
            string self = endpoints.Contains(e => e?.Server != null && e.Server.ApplicationUri == configuration.ApplicationUri)
                ? $" The server at this address is a UA Edge Translator ({configuration.ApplicationUri}), possibly this one; check that the address is the asset's."
                : string.Empty;

            if (!allowUnsecure && endpoints.Contains(e => e != null && e.SecurityMode == MessageSecurityMode.None && Accepts(e, tokenType)))
            {
                string alternative = tokenType == UserTokenType.Anonymous
                    ? $", or set {UsernameVariable} and {PasswordVariable} to log in with a user name"
                    : string.Empty;

                throw new ServiceResultException(
                    StatusCodes.BadIdentityTokenRejected,
                    $"The OPC UA server {endpointUrl} accepts the {tokenType} user identity only without security (offered: {offered}). Set {AllowUnsecureVariable} to connect without security{alternative}.{self}");
            }

            string hint = tokenType == UserTokenType.Anonymous
                ? $" Set {UsernameVariable} and {PasswordVariable} to log in with a user name."
                : string.Empty;

            throw new ServiceResultException(
                StatusCodes.BadIdentityTokenRejected,
                $"The OPC UA server {endpointUrl} accepts no {tokenType} user identity on its {(allowUnsecure ? string.Empty : "secured ")}endpoints (offered: {(offered.Length == 0 ? "none" : offered)}).{hint}{self}");
        }

        private static string TokenTypes(IEnumerable<EndpointDescription> endpoints)
        {
            string tokenTypes = string.Join("/", endpoints
                .SelectMany(e => (e.UserIdentityTokens.ToArray() ?? []).Where(p => p != null).Select(p => p.TokenType))
                .Distinct()
                .OrderBy(t => t));

            return tokenTypes.Length == 0 ? "none" : tokenTypes;
        }

        private static EndpointDescription SelectEndpointAccepting(
            ApplicationConfiguration configuration,
            string endpointUrl,
            Uri url,
            ArrayOf<EndpointDescription> endpoints,
            UserTokenType tokenType,
            bool allowUnsecure)
        {
            ArrayOf<EndpointDescription> accepting = endpoints.Filter(e => Accepts(e, tokenType));

            EndpointDescription selected = CoreClientUtils.SelectEndpoint(configuration, url, accepting, true, Program.Telemetry);
            if (selected == null && allowUnsecure)
            {
                selected = CoreClientUtils.SelectEndpoint(configuration, url, accepting, false, Program.Telemetry);
                if (selected != null)
                {
                    Log.Logger.Warning("The OPC UA server {EndpointUrl} offers no secured endpoint accepting a {TokenType} user identity, connecting without security because {Variable} is set.", endpointUrl, tokenType, AllowUnsecureVariable);
                }
            }

            return selected;
        }

        private static bool Accepts(EndpointDescription endpoint, UserTokenType tokenType)
        {
            return endpoint != null && endpoint.UserIdentityTokens.Contains(p => p != null && p.TokenType == tokenType);
        }

        private void KeepAliveHandler(ISession session, KeepAliveEventArgs eventArgs)
        {
            if (eventArgs != null && session != null && session.ConfiguredEndpoint != null)
            {
                try
                {
                    var endpoint = session.ConfiguredEndpoint.EndpointUrl.AbsoluteUri;

                    lock (_missedKeepAlivesLock)
                    {
                        if (!ServiceResult.IsGood(eventArgs.Status))
                        {
                            if (session.Connected)
                            {
                                // add a new entry, if required
                                if (!_missedKeepAlives.ContainsKey(endpoint))
                                {
                                    _missedKeepAlives.Add(endpoint, 0);
                                }

                                _missedKeepAlives[endpoint]++;
                            }

                            // start reconnect if there are 3 missed keep alives
                            if (_missedKeepAlives.TryGetValue(endpoint, out var missedKeepAlives) && missedKeepAlives >= 3)
                            {
                                // check if a reconnection is already in progress
                                var reconnectInProgress = false;
                                lock (_reconnectHandlersLock)
                                {
                                    foreach (var handler in _reconnectHandlers)
                                    {
                                        if (ReferenceEquals(handler.Session, session))
                                        {
                                            reconnectInProgress = true;
                                            break;
                                        }
                                    }
                                }

                                if (!reconnectInProgress)
                                {
                                    var reconnectHandler = new SessionReconnectHandler(Program.Telemetry);
                                    lock (_reconnectHandlersLock)
                                    {
                                        _reconnectHandlers.Add(reconnectHandler);
                                    }
                                    reconnectHandler.BeginReconnect(session, 10000, ReconnectCompleteHandler);
                                }
                            }
                        }
                        else
                        {
                            if (_missedKeepAlives.ContainsKey(endpoint) && _missedKeepAlives[endpoint] != 0)
                            {
                                // Reset missed keep alive count
                                _missedKeepAlives[endpoint] = 0;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Logger.Error(ex.Message, ex);
                }
            }
        }

        private void ReconnectCompleteHandler(object sender, EventArgs e)
        {
            // find our reconnect handler
            SessionReconnectHandler reconnectHandler = null;
            lock (_reconnectHandlersLock)
            {
                foreach (var handler in _reconnectHandlers)
                {
                    if (ReferenceEquals(sender, handler))
                    {
                        reconnectHandler = handler;
                        break;
                    }
                }
            }

            // ignore callbacks from discarded objects
            if (reconnectHandler == null || reconnectHandler.Session == null)
            {
                return;
            }

            // update the session
            _session = reconnectHandler.Session;

            // a reconnect may hand back a new session; drop the type systems of replaced ones
            DisposeComplexTypes(_session);


            lock (_reconnectHandlersLock)
            {
                _reconnectHandlers.Remove(reconnectHandler);
            }
            reconnectHandler.Dispose();
        }

        /// <summary>
        /// The asset's Thing Description, whose action forms name the remote methods.
        /// </summary>
        public ThingDescription ThingDescription { get; set; }

        /// <summary>
        /// Maps a translator MethodState to the method on the remote server. The TD action
        /// of the same name must name both the method (href) and the object it is called
        /// on (uav:objectId) as expanded node ids; nothing is browsed to guess them.
        /// </summary>
        private bool TryResolveRemoteMethod(MethodState method, out NodeId objectId, out NodeId methodId)
        {
            objectId = NodeId.Null;
            methodId = NodeId.Null;

            string name = method.BrowseName.Name;
            if (ThingDescription?.Actions == null
                || string.IsNullOrEmpty(name)
                || !ThingDescription.Actions.TryGetValue(name, out TDAction action)
                || action.Forms == null)
            {
                return false;
            }

            foreach (object rawForm in action.Forms)
            {
                UAForm form = rawForm as UAForm
                    ?? (rawForm == null ? null : JsonConvert.DeserializeObject<UAForm>(rawForm.ToString()));
                if (form == null || string.IsNullOrEmpty(form.Href) || string.IsNullOrEmpty(form.ObjectId))
                {
                    continue;
                }

                try
                {
                    methodId = ExpandedNodeId.ToNodeId(ExpandedNodeId.Parse(form.Href), _session.NamespaceUris);
                    objectId = ExpandedNodeId.ToNodeId(ExpandedNodeId.Parse(form.ObjectId), _session.NamespaceUris);
                }
                catch (Exception ex) when (ex is ServiceResultException or FormatException or ArgumentException)
                {
                    Log.Logger.Warning($"Action {method.BrowseName.Name} has a form whose href or uav:objectId is not an expanded node id.");
                    objectId = NodeId.Null;
                    methodId = NodeId.Null;
                    continue;
                }

                if (!objectId.IsNull && !methodId.IsNull)
                {
                    return true;
                }
            }

            objectId = NodeId.Null;
            methodId = NodeId.Null;
            return false;
        }

        public async Task<AssetActionResult> ExecuteActionAsync(MethodState method, IList<object> inputArgs, CancellationToken cancellationToken = default)
        {
            await ReplaceBrokenSessionAsync(cancellationToken).ConfigureAwait(false);

            // NodeId is a value type in SDK 2.0.0, so assignment already copies it (the old
            // NodeId(NodeId) copy constructor is gone).
            // The MethodState belongs to the translator's address space, so its NodeIds mean
            // nothing to the remote server: call the method and object its form names.
            if (!TryResolveRemoteMethod(method, out NodeId objectId, out NodeId methodId))
            {
                return AssetActionResult.Failure($"Action {method.BrowseName.Name} does not name its method (href) and object (uav:objectId) as expanded node ids.");
            }

            CallMethodRequest request = new()
            {
                ObjectId = objectId,
                MethodId = methodId
            };

            if (inputArgs != null)
            {
                List<Variant> inputArguments = new(inputArgs.Count);

                foreach (var arg in inputArgs)
                {
                    // Driver inputs are runtime-typed; see NodeFactory.CreateVariable.
#pragma warning disable CS0618 // Type or member is obsolete
                    inputArguments.Add(new Variant(arg, TypeInfo.Construct(arg)));
#pragma warning restore CS0618
                }

                request.InputArguments = new ArrayOf<Variant>(inputArguments.ToArray());
            }

            ArrayOf<CallMethodRequest> requests = new(new[] { request });

            CallResponse response = await _session.CallAsync(
                null,
                requests,
                cancellationToken).ConfigureAwait(false);

            ClientBase.ValidateResponse(response.Results, requests);
            ClientBase.ValidateDiagnosticInfos(response.DiagnosticInfos, requests);

            StatusCode status = new StatusCode(0);
            IList<object> outputArgs = null;
            if (response.Results.Count > 0)
            {
                status = response.Results[0].StatusCode;

                if (StatusCode.IsBad(response.Results[0].StatusCode) && (response.ResponseHeader.StringTable.Count > 0))
                {
                    return AssetActionResult.FromStatus(response.ResponseHeader.StringTable[0]);
                }

                if (StatusCode.IsBad(status))
                {
                    return AssetActionResult.Failure(status.ToString());
                }

                ArrayOf<Variant> outputArguments = response.Results[0].OutputArguments;
                if (outputArguments.Count > 0)
                {
                    outputArgs = new List<object>(outputArguments.Count);

                    for (int i = 0; i < outputArguments.Count; i++)
                    {
                        // Outputs go back through the object-based AssetActionResult, so
                        // unwrap to the CLR value rather than boxing the Variant itself.
                        outputArgs.Add(VariantConversion.ToClrValue(outputArguments[i]));
                    }
                }
            }

            return AssetActionResult.Success("Action executed successfully.", outputArgs);
        }

        /// <summary>
        /// Exhaustively browses the server's Objects folder and returns every UA Variable
        /// (which includes UA Properties, since Properties are Variables with a PropertyType
        /// type definition) found in the address space, with the full dot-notation browse path.
        /// </summary>
        public async Task<List<BrowsedNode>> BrowseObjectsFolderAsync(CancellationToken cancellationToken = default)
        {
            List<BrowsedNode> results = new();

            if (_session == null || !_session.Connected)
            {
                return results;
            }

            HashSet<NodeId> visited = new();
            await BrowseRecursiveAsync(ObjectIds.ObjectsFolder, string.Empty, results, visited, new StructureTypes(), cancellationToken).ConfigureAwait(false);

            return results;
        }

        private async Task BrowseRecursiveAsync(NodeId nodeId, string parentPath, List<BrowsedNode> results, HashSet<NodeId> visited, StructureTypes structureTypes, CancellationToken cancellationToken)
        {
            if (nodeId.IsNull)
            {
                return;
            }

            // protect against cycles in the address space
            if (!visited.Add(nodeId))
            {
                return;
            }

            BrowseDescription nodeToBrowse = new()
            {
                NodeId = nodeId,
                BrowseDirection = BrowseDirection.Forward,
                ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                IncludeSubtypes = true,
                NodeClassMask = (uint)(NodeClass.Object | NodeClass.Variable | NodeClass.Method),
                ResultMask = (uint)BrowseResultMask.All
            };

            ArrayOf<BrowseDescription> nodesToBrowse = new(new[] { nodeToBrowse });

            List<ReferenceDescription> references = new();

            try
            {
                BrowseResponse browseResponse = await _session.BrowseAsync(
                    null,
                    null,
                    0u,
                    nodesToBrowse,
                    cancellationToken).ConfigureAwait(false);

                // A null ArrayOf reports Count == 0, so this covers the old null check.
                ArrayOf<BrowseResult> browseResults = browseResponse.Results;
                if (browseResults.Count == 0)
                {
                    return;
                }

                ClientBase.ValidateResponse(browseResults, nodesToBrowse);
                ClientBase.ValidateDiagnosticInfos(browseResponse.DiagnosticInfos, nodesToBrowse);

                if (StatusCode.IsBad(browseResults[0].StatusCode))
                {
                    return;
                }

                AddReferences(references, browseResults[0].References);

                // follow continuation points to make sure the browse is exhaustive.
                // ContinuationPoint is a ByteString struct now; a null one has Length 0, so
                // this matches the old `!= null && Length > 0` exactly.
                ByteString continuationPoint = browseResults[0].ContinuationPoint;
                while (continuationPoint.Length > 0)
                {
                    ArrayOf<ByteString> continuationPoints = new(new[] { continuationPoint });

                    BrowseNextResponse browseNextResponse = await _session.BrowseNextAsync(
                        null,
                        false,
                        continuationPoints,
                        cancellationToken).ConfigureAwait(false);

                    ArrayOf<BrowseResult> nextResults = browseNextResponse.Results;
                    if (nextResults.Count == 0 || StatusCode.IsBad(nextResults[0].StatusCode))
                    {
                        break;
                    }

                    AddReferences(references, nextResults[0].References);
                    continuationPoint = nextResults[0].ContinuationPoint;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                Log.Logger.Warning($"Failed to browse node {nodeId}: {ex.Message}");
                return;
            }

            foreach (ReferenceDescription reference in references)
            {
                if (reference.NodeId.IsNull)
                {
                    continue;
                }

                // QualifiedName/LocalizedText are structs; a default one has a null
                // Name/Text, so the ?? fallback chain behaves as it did before.
                string browseName = reference.BrowseName.Name ?? reference.DisplayName.Text ?? string.Empty;
                if (string.IsNullOrEmpty(browseName))
                {
                    continue;
                }

                string childPath = string.IsNullOrEmpty(parentPath) ? browseName : parentPath + "." + browseName;
                NodeId childNodeId = ExpandedNodeId.ToNodeId(reference.NodeId, _session.NamespaceUris);

                // Skip the server diagnostics subtree: its instance NodeIds are created per
                // session/subscription and become invalid (BadNodeIdUnknown) as soon as those
                // sessions/subscriptions are closed, so persisting them as asset tags is unsafe.
                // Also skip the entire Server branch: it exposes diagnostics, redundancy and other
                // server-managed nodes whose instance NodeIds are created per session/subscription
                // and/or whose Value attribute is intentionally not implemented on non-redundant
                // servers (e.g. Server.ServerRedundancy.CurrentServerId / i=11312 returns
                // BadAttributeIdInvalid). Persisting any of these as asset tags is unsafe and
                // would raise exceptions every polling cycle.
                if ((childNodeId == ObjectIds.Server) || (reference.NodeId.NamespaceUri == "http://opcfoundation.org/UA/Diagnostics"))
                {
                    continue;
                }

                if (childPath.StartsWith("MemoryBuffers"))
                {
                    // Skip MemoryBuffers and all their children: these are used for large data transfers and have
                    // instance NodeIds that become invalid as soon as the transfer is complete, so persisting
                    // them as asset tags is unsafe.
                    continue;
                }

                // A method becomes an action called on the object it was browsed from. Its
                // argument properties are read here, not recursed into as tags.
                if (reference.NodeClass == NodeClass.Method)
                {
                    BrowsedNode method = await BuildBrowsedMethodAsync(nodeId, childNodeId, childPath, cancellationToken).ConfigureAwait(false);
                    if (method != null)
                    {
                        results.Add(method);
                    }

                    continue;
                }

                // Only add variables to the results, but keep recursing through objects since variables can be nested under objects or other variables (e.g. Properties).
                if (reference.NodeClass == NodeClass.Variable)
                {
                    BrowsedNode node = await BuildBrowsedNodeAsync(childNodeId, childPath, structureTypes, cancellationToken).ConfigureAwait(false);
                    if (node != null)
                    {
                        results.Add(node);
                    }

                    // A structure is read and written as a whole, so the variables of its fields are not tags of their own.
                    if (node?.StructureDefinition != null)
                    {
                        continue;
                    }
                }

                // Variables can themselves have children (e.g. UA Properties), so always recurse.
                await BrowseRecursiveAsync(childNodeId, childPath, results, visited, structureTypes, cancellationToken).ConfigureAwait(false);
            }
        }

        // ArrayOf<T> does not implement IEnumerable<T>, so List.AddRange cannot take it.
        private static void AddReferences(List<ReferenceDescription> target, ArrayOf<ReferenceDescription> source)
        {
            foreach (ReferenceDescription reference in source)
            {
                target.Add(reference);
            }
        }

        private async Task<BrowsedNode> BuildBrowsedMethodAsync(NodeId objectId, NodeId methodId, string browsePath, CancellationToken cancellationToken)
        {
            try
            {
                Dictionary<string, Property> inputs = null;
                Dictionary<string, Property> outputs = null;

                ArrayOf<BrowseDescription> nodesToBrowse = new(new[]
                {
                    new BrowseDescription
                    {
                        NodeId = methodId,
                        BrowseDirection = BrowseDirection.Forward,
                        ReferenceTypeId = ReferenceTypeIds.HasProperty,
                        IncludeSubtypes = true,
                        NodeClassMask = (uint)NodeClass.Variable,
                        ResultMask = (uint)BrowseResultMask.All
                    }
                });

                BrowseResponse response = await _session.BrowseAsync(null, null, 0u, nodesToBrowse, cancellationToken).ConfigureAwait(false);
                if (response.Results.Count > 0 && StatusCode.IsGood(response.Results[0].StatusCode))
                {
                    // ArrayOf enumerates a span, which cannot live across the awaits below.
                    List<ReferenceDescription> arguments = new();
                    AddReferences(arguments, response.Results[0].References);
                    foreach (ReferenceDescription argument in arguments)
                    {
                        string name = argument.BrowseName.Name;
                        if (name == BrowseNames.InputArguments)
                        {
                            inputs = await ReadArgumentsAsync(ExpandedNodeId.ToNodeId(argument.NodeId, _session.NamespaceUris), cancellationToken).ConfigureAwait(false);
                        }
                        else if (name == BrowseNames.OutputArguments)
                        {
                            outputs = await ReadArgumentsAsync(ExpandedNodeId.ToNodeId(argument.NodeId, _session.NamespaceUris), cancellationToken).ConfigureAwait(false);
                        }
                    }
                }

                return new BrowsedNode()
                {
                    BrowsePath = browsePath,
                    ExpandedNodeId = NodeId.ToExpandedNodeId(methodId, _session.NamespaceUris).ToString(),
                    ObjectExpandedNodeId = NodeId.ToExpandedNodeId(objectId, _session.NamespaceUris).ToString(),
                    InputArguments = inputs,
                    OutputArguments = outputs
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                Log.Logger.Warning($"Failed to read the arguments of method {methodId}: {ex.Message}");
                return null;
            }
        }

        private async Task<Dictionary<string, Property>> ReadArgumentsAsync(NodeId argumentsId, CancellationToken cancellationToken)
        {
            ArrayOf<ReadValueId> nodesToRead = new(new[] { new ReadValueId() { NodeId = argumentsId, AttributeId = Attributes.Value } });
            ReadResponse readResponse = await _session.ReadAsync(null, 0, TimestampsToReturn.Neither, nodesToRead, cancellationToken).ConfigureAwait(false);
            if (readResponse.Results.Count == 0 || VariantConversion.ToClrValue(readResponse.Results[0].WrappedValue) is not System.Collections.IEnumerable values)
            {
                return null;
            }

            Dictionary<string, Property> arguments = new();
            foreach (object value in values)
            {
                Argument argument = value switch
                {
                    Argument a => a,
                    ExtensionObject extension when extension.TryGetValue(out Argument decoded, _session.MessageContext) => decoded,
                    _ => null
                };

                if (argument == null || string.IsNullOrEmpty(argument.Name) || arguments.ContainsKey(argument.Name))
                {
                    continue;
                }

                MapTypes(TypeInfo.GetBuiltInType(argument.DataType, _session.TypeTree), out TypeEnum wotType, out TypeString _);
                arguments.Add(argument.Name, new Property() { Type = argument.ValueRank >= 0 ? TypeEnum.Object : wotType });
            }

            return arguments.Count > 0 ? arguments : null;
        }

        private async Task<BrowsedNode> BuildBrowsedNodeAsync(NodeId nodeId, string browsePath, StructureTypes structureTypes, CancellationToken cancellationToken)
        {
            try
            {
                ArrayOf<ReadValueId> nodesToRead = new(new[]
                {
                    new ReadValueId() { NodeId = nodeId, AttributeId = Attributes.DataType },
                    new ReadValueId() { NodeId = nodeId, AttributeId = Attributes.ValueRank },
                    new ReadValueId() { NodeId = nodeId, AttributeId = Attributes.AccessLevel },
                    new ReadValueId() { NodeId = nodeId, AttributeId = Attributes.ArrayDimensions }
                });

                ReadResponse readResponse = await _session.ReadAsync(
                    null,
                    0,
                    TimestampsToReturn.Neither,
                    nodesToRead,
                    cancellationToken).ConfigureAwait(false);

                // A null ArrayOf reports Count == 0, so this covers the old null check.
                ArrayOf<DataValue> values = readResponse.Results;
                if (values.Count < 3)
                {
                    return null;
                }

                // Unwrap each Variant before pattern matching; matching the Variant struct
                // itself would never succeed and every node would map to TypeEnum.Object.
                NodeId dataTypeId = VariantConversion.ToClrValue(values[0].WrappedValue) is NodeId id ? id : NodeId.Null;
                int valueRank = VariantConversion.ToClrValue(values[1].WrappedValue) is int rank ? rank : ValueRanks.Scalar;
                byte accessLevel = VariantConversion.ToClrValue(values[2].WrappedValue) is byte access ? access : (byte)0;

                // ArrayDimensions is optional; a length of 0 means the array has no fixed length.
                int? maxItems = (values.Count > 3) && (VariantConversion.ToClrValue(values[3].WrappedValue) is uint[] dimensions)
                    && (dimensions.Length == 1) && (dimensions[0] > 0) && (dimensions[0] <= int.MaxValue)
                    ? (int)dimensions[0]
                    : null;

                // Skip nodes the server has marked as not readable; otherwise every polling
                // cycle would throw BadNotReadable on Read.
                if ((accessLevel & AccessLevels.CurrentRead) != AccessLevels.CurrentRead)
                {
                    return null;
                }

                BuiltInType builtInType = await BuiltInTypeOfAsync(dataTypeId, cancellationToken).ConfigureAwait(false);
                bool isArray = valueRank == ValueRanks.OneDimension;

                BrowsedNode node = new()
                {
                    BrowsePath = browsePath,
                    ExpandedNodeId = NodeId.ToExpandedNodeId(nodeId, _session.NamespaceUris).ToString(),
                    ReadOnly = (accessLevel & AccessLevels.CurrentWrite) != AccessLevels.CurrentWrite
                };

                // A scalar or one-dimensional array of a structure whose fields the driver can encode is
                // read and written as a whole; any other structure is browsed into, as before.
                if (((builtInType == BuiltInType.ExtensionObject) || (builtInType == BuiltInType.Null)) && !dataTypeId.IsNull
                    && ((valueRank == ValueRanks.Scalar) || isArray))
                {
                    UAStructureDefinition structure = await DescribeStructureAsync(dataTypeId, structureTypes, 1, cancellationToken).ConfigureAwait(false);
                    if (structure != null)
                    {
                        node.StructureDefinition = structure;
                        node.WoTType = isArray ? TypeEnum.Array : TypeEnum.Object;
                        node.XsdType = TypeString.String;
                        node.ItemsType = isArray ? TypeEnum.Object : null;
                        node.MaxItems = isArray ? maxItems : null;
                        return node;
                    }
                }

                MapTypes(builtInType, out TypeEnum wotType, out TypeString xsdType);
                node.XsdType = xsdType;
                node.WoTType = wotType;

                // An array of a type the driver converts is read and written as an array of that type.
                if (isArray && (wotType != TypeEnum.Object))
                {
                    node.WoTType = TypeEnum.Array;
                    node.ItemsType = wotType;
                    node.MaxItems = maxItems;
                }

                return node;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                Log.Logger.Warning("Failed to read attributes for node {NodeId}: {Error}", nodeId, ex.Message);
                return null;
            }
        }

        /// <summary>
        /// The layout of a structure DataType of the server, from its DataTypeDefinition attribute or, for servers
        /// that only publish a type dictionary, from the loaded type system. Null when the DataType is not a plain
        /// structure (it has optional fields or is a union), a field is a matrix, or a field has a type the driver
        /// does not encode. Every DataType is described once per browse and gets a unique type name.
        /// </summary>
        private async Task<UAStructureDefinition> DescribeStructureAsync(NodeId dataTypeId, StructureTypes types, int depth, CancellationToken cancellationToken)
        {
            if (types.Definitions.TryGetValue(dataTypeId, out UAStructureDefinition known))
            {
                return known;
            }

            if ((depth > UAStructureDefinition.MaxDepth) || !types.InProgress.Add(dataTypeId))
            {
                return null;
            }

            UAStructureDefinition definition = null;
            try
            {
                (string browseName, DataTypeDefinition dataTypeDefinition) = await ReadDataTypeAsync(dataTypeId, cancellationToken).ConfigureAwait(false);
                if ((dataTypeDefinition is StructureDefinition structure) && (structure.StructureType == StructureType.Structure))
                {
                    List<UAFieldDefinition> fields = new();
                    foreach (StructureField field in structure.Fields.ToArray())
                    {
                        UAFieldDefinition fieldDefinition = await DescribeFieldAsync(field, types, depth, cancellationToken).ConfigureAwait(false);
                        if (fieldDefinition == null)
                        {
                            fields = null;
                            break;
                        }

                        fields.Add(fieldDefinition);
                    }

                    if ((fields != null) && (fields.Count > 0))
                    {
                        definition = new UAStructureDefinition() { TypeName = UniqueTypeName(browseName, dataTypeId, types), Fields = fields };
                        string problem = definition.Validate();
                        if (problem != null)
                        {
                            Log.Logger.Debug("The structure DataType {DataType} is browsed into instead: {Problem}", dataTypeId, problem);
                            types.Names.Remove(definition.TypeName);
                            definition = null;
                        }
                        else
                        {
                            types.EncodingIds[dataTypeId] = structure.DefaultEncodingId;
                        }
                    }
                }
            }
            finally
            {
                types.InProgress.Remove(dataTypeId);
            }

            types.Definitions[dataTypeId] = definition;
            return definition;
        }

        private async Task<UAFieldDefinition> DescribeFieldAsync(StructureField field, StructureTypes types, int depth, CancellationToken cancellationToken)
        {
            if (field.IsOptional || string.IsNullOrEmpty(field.Name) || ((field.ValueRank != ValueRanks.Scalar) && (field.ValueRank != ValueRanks.OneDimension)))
            {
                return null;
            }

            UAFieldDefinition result = new()
            {
                Name = field.Name,
                ValueRank = field.ValueRank,
                Description = string.IsNullOrEmpty(field.Description.Text) ? null : field.Description.Text
            };

            BuiltInType builtInType = await BuiltInTypeOfAsync(field.DataType, cancellationToken).ConfigureAwait(false);
            string dataType = builtInType.ToString();
            if (UAFieldDefinition.SupportedDataTypes.Contains(dataType))
            {
                result.DataType = dataType;
                return result;
            }

            if ((builtInType != BuiltInType.ExtensionObject) && (builtInType != BuiltInType.Null))
            {
                return null;
            }

            // a DataType the type tree does not know is a nested structure or an enumeration of the server
            UAStructureDefinition nested = await DescribeStructureAsync(field.DataType, types, depth + 1, cancellationToken).ConfigureAwait(false);
            if (nested != null)
            {
                result.StructureDefinition = nested;
                return result;
            }

            if ((builtInType == BuiltInType.Null) && ((await ReadDataTypeAsync(field.DataType, cancellationToken).ConfigureAwait(false)).Definition is EnumDefinition))
            {
                result.DataType = "Enumeration";
                return result;
            }

            return null;
        }

        /// <summary>
        /// The built-in type of a DataType of the server; Null when the server cannot tell the super types of the
        /// DataType, so that it is probed as a structure or an enumeration instead.
        /// </summary>
        private async Task<BuiltInType> BuiltInTypeOfAsync(NodeId dataTypeId, CancellationToken cancellationToken)
        {
            try
            {
                return await TypeInfo.GetBuiltInTypeAsync(dataTypeId, _session.TypeTree, cancellationToken).ConfigureAwait(false);
            }
            catch (ServiceResultException ex)
            {
                Log.Logger.Debug("The built-in type of the DataType {DataType} is unknown: {Error}", dataTypeId, ex.Message);
                return BuiltInType.Null;
            }
        }

        /// <summary>The browse name and DataTypeDefinition of a DataType; the definition is null when the server has none.</summary>
        private async Task<(string Name, DataTypeDefinition Definition)> ReadDataTypeAsync(NodeId dataTypeId, CancellationToken cancellationToken)
        {
            ArrayOf<ReadValueId> nodesToRead = new(new[]
            {
                new ReadValueId() { NodeId = dataTypeId, AttributeId = Attributes.BrowseName },
                new ReadValueId() { NodeId = dataTypeId, AttributeId = Attributes.DataTypeDefinition }
            });

            ReadResponse response = await _session.ReadAsync(null, 0, TimestampsToReturn.Neither, nodesToRead, cancellationToken).ConfigureAwait(false);
            ArrayOf<DataValue> values = response.Results;

            string name = ((values.Count > 0) && (VariantConversion.ToClrValue(values[0].WrappedValue) is QualifiedName browseName)) ? browseName.Name : null;

            DataTypeDefinition definition = null;
            if ((values.Count > 1) && StatusCode.IsGood(values[1].StatusCode))
            {
                definition = VariantConversion.ToClrValue(values[1].WrappedValue) switch
                {
                    DataTypeDefinition decoded => decoded,
                    ExtensionObject extension when extension.TryGetValue(out StructureDefinition structure, _session.MessageContext) => structure,
                    ExtensionObject extension when extension.TryGetValue(out EnumDefinition enumeration, _session.MessageContext) => enumeration,
                    _ => null
                };
            }

            return (name, definition ?? DefinitionFromTypeSystem(dataTypeId));
        }

        /// <summary>The definition of a DataType of a server without DataTypeDefinition attributes, from its type dictionary.</summary>
        private DataTypeDefinition DefinitionFromTypeSystem(NodeId dataTypeId)
        {
            if (!_complexTypeList.TryGetValue(_session, out ComplexTypeSystem typeSystem))
            {
                return null;
            }

            try
            {
                NodeIdDictionary<DataTypeDefinition> definitions = typeSystem.GetDataTypeDefinitionsForDataType(NodeId.ToExpandedNodeId(dataTypeId, _session.NamespaceUris));
                return ((definitions != null) && definitions.TryGetValue(dataTypeId, out DataTypeDefinition definition)) ? definition : null;
            }
            catch (Exception ex) when (ex is ServiceResultException or InvalidOperationException or ArgumentException)
            {
                Log.Logger.Debug("The type system has no definition of {DataType}: {Reason}", dataTypeId, ex.Message);
                return null;
            }
        }

        /// <summary>
        /// The type name of a structure DataType: its browse name as an identifier, without a trailing "Type" since
        /// the translator appends one, and with a suffix when another DataType of the browse has the same name.
        /// </summary>
        private static string UniqueTypeName(string browseName, NodeId dataTypeId, StructureTypes types)
        {
            StringBuilder name = new();
            foreach (char c in browseName ?? string.Empty)
            {
                name.Append((char.IsAsciiLetterOrDigit(c) || (c == '_')) ? c : '_');
            }

            if ((name.Length > "Type".Length) && name.ToString().EndsWith("Type", StringComparison.Ordinal))
            {
                name.Length -= "Type".Length;
            }

            if ((name.Length == 0) || char.IsAsciiDigit(name[0]))
            {
                name.Insert(0, "Structure");
            }

            string candidate = name.ToString();
            for (int suffix = 2; types.Names.TryGetValue(candidate, out NodeId owner) && (owner != dataTypeId); suffix++)
            {
                candidate = $"{name}_{suffix}";
            }

            types.Names[candidate] = dataTypeId;
            return candidate;
        }

        private static void MapTypes(BuiltInType builtInType, out TypeEnum wotType, out TypeString xsdType)
        {
            switch (builtInType)
            {
                case BuiltInType.Boolean:
                    wotType = TypeEnum.Boolean;
                    xsdType = TypeString.Boolean;
                    break;
                case BuiltInType.Byte:
                    wotType = TypeEnum.Integer;
                    xsdType = TypeString.Byte;
                    break;
                // There is no signed byte type in the binding (Byte is unsigned), so an SByte is read as a Short,
                // which holds all its values, and written back converted to the SByte of the variable.
                case BuiltInType.SByte:
                case BuiltInType.Int16:
                    wotType = TypeEnum.Integer;
                    xsdType = TypeString.Short;
                    break;
                case BuiltInType.UInt16:
                    wotType = TypeEnum.Integer;
                    xsdType = TypeString.UnsignedShort;
                    break;
                case BuiltInType.Int32:
                    wotType = TypeEnum.Integer;
                    xsdType = TypeString.Integer;
                    break;
                case BuiltInType.UInt32:
                    wotType = TypeEnum.Integer;
                    xsdType = TypeString.UnsignedInt;
                    break;
                case BuiltInType.Int64:
                    wotType = TypeEnum.Integer;
                    xsdType = TypeString.Long;
                    break;
                case BuiltInType.UInt64:
                    wotType = TypeEnum.Integer;
                    xsdType = TypeString.UnsignedLong;
                    break;
                case BuiltInType.Float:
                    wotType = TypeEnum.Number;
                    xsdType = TypeString.Float;
                    break;
                case BuiltInType.Double:
                    wotType = TypeEnum.Number;
                    xsdType = TypeString.Double;
                    break;
                case BuiltInType.String:
                case BuiltInType.DateTime:
                case BuiltInType.Guid:
                case BuiltInType.ByteString:
                case BuiltInType.XmlElement:
                case BuiltInType.NodeId:
                case BuiltInType.ExpandedNodeId:
                case BuiltInType.QualifiedName:
                case BuiltInType.LocalizedText:
                case BuiltInType.StatusCode:
                    wotType = TypeEnum.String;
                    xsdType = TypeString.String;
                    break;
                default:
                    wotType = TypeEnum.Object;
                    xsdType = TypeString.String;
                    break;
            }
        }
    }
}
