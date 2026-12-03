namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Serilog;
    using System;
    using System.Buffers.Binary;
    using System.Collections;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using System.Xml;

    /// <summary>
    /// A MELSEC controller reached with the MC protocol, read and written as the W3C WoT MC protocol binding
    /// describes: each tag holds a binding form, whose value is transferred with Batch Read and Batch Write
    /// in bit units for a <c>mcpv:BOOL</c> or an array of them, and in word units for every other type, for
    /// arrays and for structures. Batches of tags are transferred with Multiple Block Batch Read and Write and
    /// with Random Write in bit units (<see cref="IBatchAsset"/>).
    /// </summary>
    public partial class MitsubishiAsset : IBatchAsset
    {
        private static readonly TimeSpan s_connectTimeout = TimeSpan.FromSeconds(10);

        private static readonly Lazy<Encoding> s_shiftJis = new(() =>
            CodePagesEncodingProvider.Instance.GetEncoding(932, EncoderFallback.ExceptionFallback, DecoderFallback.ReplacementFallback));

        private readonly ConcurrentDictionary<string, ParsedTag> _tags = new(StringComparer.Ordinal);

        private McSettings _settings;

        private McEndpoint _endpoint;

        private McClient _client;

        /// <summary>A controller with the message format of <paramref name="settings"/>, the defaults of the binding when null.</summary>
        public MitsubishiAsset(McSettings settings = null)
        {
            _settings = settings ?? new McSettings();
        }

        /// <summary>Uses an MC protocol client, whose settings and request destination the asset takes over.</summary>
        public MitsubishiAsset(McClient client)
        {
            _client = client ?? throw new ArgumentNullException(nameof(client));
            _settings = client.Settings;
            _endpoint = client.Endpoint;
        }

        public bool IsConnected => _client?.IsOpen == true;

        /// <summary>The message format the asset uses.</summary>
        public McSettings Settings => _settings;

        public string GetRemoteEndpoint()
        {
            return _endpoint?.ToBaseUri() ?? string.Empty;
        }

        /// <summary>Connects to the controller of an endpoint; a failure is logged and leaves the asset disconnected.</summary>
        public async Task ConnectAsync(McEndpoint endpoint, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(endpoint);
            await DisconnectAsync(cancellationToken).ConfigureAwait(false);

            _endpoint = endpoint;
            ResetBatching();
            McClient client = new(_settings, endpoint, McClient.TcpConnector(endpoint.Host, endpoint.Port));
            _client = client;

            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(s_connectTimeout);
            try
            {
                await client.OpenAsync(timeout.Token).ConfigureAwait(false);
                Log.Logger.Information($"Connected to the MELSEC controller at {endpoint}.");
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                Log.Logger.Error($"Could not connect to the MELSEC controller at {endpoint}: {ex.Message}");
            }
        }

        /// <summary>Connects to a host and port, keeping the network and station number of the request destination.</summary>
        public Task ConnectAsync(string ipAddress, int port, CancellationToken cancellationToken = default)
        {
            McEndpoint endpoint = new()
            {
                Host = ipAddress,
                Port = port,
                Network = _endpoint?.Network ?? McEndpoint.DefaultNetwork,
                Station = _endpoint?.Station ?? McEndpoint.DefaultStation
            };

            return ConnectAsync(endpoint, cancellationToken);
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            McClient client = _client;
            _client = null;
            client?.Close();
            return Task.CompletedTask;
        }

        public async ValueTask DisposeAsync()
        {
            await DisconnectAsync().ConfigureAwait(false);
            GC.SuppressFinalize(this);
        }

        public async Task<object> ReadAsync(AssetTag tag, CancellationToken cancellationToken = default)
        {
            ParsedTag parsed = ParseTag(tag);
            McClient client = _client ?? throw new InvalidOperationException("Not connected to the MELSEC controller.");
            McForm form = parsed.Form;
            McAddress address = parsed.Address;
            TimeSpan timeout = TimeSpan.FromMilliseconds(form.EffectiveTimeout);

            if (address.IsBit)
            {
                bool[] bits = await client.ReadBitsAsync(address.Device, address.Number, address.Count, form.MonitoringTimer, timeout, cancellationToken).ConfigureAwait(false);
                return FromBits(address, bits);
            }

            ushort[] words = await ReadWordsAsync(client, form, address, cancellationToken).ConfigureAwait(false);
            return FromWords(form, address, words);
        }

        private static object FromBits(McAddress address, bool[] bits)
        {
            return address.ElementCount.HasValue ? bits.Take(address.Count).ToArray() : bits[0];
        }

        private static object FromWords(McForm form, McAddress address, ushort[] words)
        {
            object value = Decode(address, words);
            if (!form.HasValueConversion)
            {
                return value;
            }

            if (value is Array elements)
            {
                double[] scaled = new double[elements.Length];
                for (int i = 0; i < scaled.Length; i++)
                {
                    scaled[i] = (double)form.ToApplicationValue(elements.GetValue(i));
                }

                return scaled;
            }

            return form.ToApplicationValue(value);
        }

        /// <summary>
        /// Writes a value. A structure is read first and the fields the value names are written over it, so that the words
        /// the value does not cover keep their content; a value the device cannot hold never reaches the controller.
        /// </summary>
        public async Task WriteAsync(AssetTag tag, object value, CancellationToken cancellationToken = default)
        {
            ParsedTag parsed = ParseTag(tag);
            McForm form = parsed.Form;
            McAddress address = parsed.Address;
            TimeSpan timeout = TimeSpan.FromMilliseconds(form.EffectiveTimeout);

            // encode first, so that a value the device cannot hold never reaches the controller
            if (address.IsBit)
            {
                bool[] bits = ToBits(address, value);
                McClient bitClient = _client ?? throw new InvalidOperationException("Not connected to the MELSEC controller.");
                await bitClient.WriteBitsAsync(address.Device, address.Number, bits, form.MonitoringTimer, timeout, cancellationToken).ConfigureAwait(false);
                return;
            }

            ushort[] words;
            if (address.IsStructure)
            {
                Encode(address, value);
                McClient readClient = _client ?? throw new InvalidOperationException("Not connected to the MELSEC controller.");
                ushort[] current = await ReadWordsAsync(readClient, form, address, cancellationToken).ConfigureAwait(false);
                words = Encode(address, value, current);
            }
            else
            {
                words = ToWords(form, address, value);
            }

            McClient client = _client ?? throw new InvalidOperationException("Not connected to the MELSEC controller.");
            await client.WriteWordsAsync(address.Device, address.Number, words, form.MonitoringTimer, timeout, cancellationToken).ConfigureAwait(false);
        }

        private static bool[] ToBits(McAddress address, object value)
        {
            return address.ElementCount.HasValue ? ToBooleans(value, address.Count) : [ToBoolean(value)];
        }

        /// <summary>Encodes the value of a tag of an elementary type, or an array of them, transferred in word units.</summary>
        private static ushort[] ToWords(McForm form, McAddress address, object value)
        {
            if (address.ElementCount.HasValue && form.HasValueConversion && (value != null))
            {
                return Encode(address, ElementsOf(value, $"Expected an array of {address.Count} {form.Type} values.").Select(form.ToControllerValue).ToArray());
            }

            return Encode(address, form.ToControllerValue(value));
        }

        public Task<AssetActionResult> ExecuteActionAsync(MethodState method, IList<object> inputArgs, CancellationToken cancellationToken = default)
        {
            // the binding maps no action
            return Task.FromResult(AssetActionResult.FromOutputs(null, null));
        }

        private static async Task<ushort[]> ReadWordsAsync(McClient client, McForm form, McAddress address, CancellationToken cancellationToken)
        {
            TimeSpan timeout = TimeSpan.FromMilliseconds(form.EffectiveTimeout);
            ushort[] words = await client.ReadWordsAsync(address.Device, address.Number, (int)address.WordCount, form.MonitoringTimer, timeout, cancellationToken).ConfigureAwait(false);
            if (words.Length != address.WordCount)
            {
                throw new InvalidDataException($"The controller returned {words.Length} words for {address}, but {form.TypeLabel} occupies {address.WordCount}.");
            }

            return words;
        }

        /// <summary>
        /// Decodes the words of a value: multi-word values are stored least significant word first, strings with two
        /// characters per word, the first in the lower byte. An array is decoded into a typed array, a structure into
        /// one member per field, which the server encodes with the DataType of the structure.
        /// </summary>
        public static object Decode(McAddress address, ushort[] words)
        {
            ArgumentNullException.ThrowIfNull(address);
            ArgumentNullException.ThrowIfNull(words);

            if (address.IsStructure)
            {
                if (words.Length < address.WordCount)
                {
                    throw new ArgumentException($"{address.Structure.TypeName} occupies {address.WordCount} words, but only {words.Length} were read.");
                }

                return address.ElementCount.HasValue
                    ? DecodeStructureArray(address.Structure, address.Count, words, 0)
                    : DecodeStructure(address.Structure, words, 0);
            }

            if (address.IsBit)
            {
                throw new ArgumentException($"{address.Type} is not a word type.");
            }

            if (address.ElementCount.HasValue)
            {
                if (words.Length < address.WordCount)
                {
                    throw new ArgumentException($"{address.Count} {address.Type} values occupy {address.WordCount} words, but only {words.Length} were read.");
                }

                return DecodeArray(address.Type, address.Length, address.Count, words, 0);
            }

            return DecodeValue(address.Type, address.Length, words, 0, words.Length);
        }

        private static Array DecodeArray(McDataType type, int? length, int count, ushort[] words, int offset)
        {
            int stride = (int)McDataTypes.WordCount(type, length ?? 0);
            Array values = Array.CreateInstance(ClrType(type), count);
            for (int i = 0; i < count; i++)
            {
                values.SetValue(DecodeValue(type, length, words, offset + (i * stride), stride), i);
            }

            return values;
        }

        private static Dictionary<string, object> DecodeStructure(McStructureDefinition definition, ushort[] words, int offset)
        {
            Dictionary<string, object> values = new(StringComparer.Ordinal);
            foreach (McFieldDefinition field in definition.Fields)
            {
                int at = offset + (int)field.WordOffset.Value;
                int count = (int)field.Count;
                if (field.StructureDefinition != null)
                {
                    values[field.Name] = field.ElementCount.HasValue
                        ? DecodeStructureArray(field.StructureDefinition, count, words, at)
                        : DecodeStructure(field.StructureDefinition, words, at);
                }
                else if (field.IsBit)
                {
                    long first = (at * 16L) + (field.BitOffset ?? 0);
                    if (field.ElementCount.HasValue)
                    {
                        bool[] bits = new bool[count];
                        for (int i = 0; i < count; i++)
                        {
                            bits[i] = GetBit(words, first + i);
                        }

                        values[field.Name] = bits;
                    }
                    else
                    {
                        values[field.Name] = GetBit(words, first);
                    }
                }
                else
                {
                    McDataType type = field.DataType.Value;
                    int? length = field.Length.HasValue ? field.StringLength : null;
                    values[field.Name] = field.ElementCount.HasValue
                        ? DecodeArray(type, length, count, words, at)
                        : DecodeValue(type, length, words, at, (int)field.ElementWords);
                }
            }

            return values;
        }

        private static Dictionary<string, object>[] DecodeStructureArray(McStructureDefinition definition, int count, ushort[] words, int offset)
        {
            int stride = (int)definition.WordSize.Value;
            Dictionary<string, object>[] elements = new Dictionary<string, object>[count];
            for (int i = 0; i < count; i++)
            {
                elements[i] = DecodeStructure(definition, words, offset + (i * stride));
            }

            return elements;
        }

        /// <summary>Decodes the elementary value in <paramref name="count"/> words from <paramref name="offset"/>.</summary>
        private static object DecodeValue(McDataType type, int? length, ushort[] words, int offset, int count)
        {
            byte[] bytes = new byte[count * 2];
            for (int i = 0; i < count; i++)
            {
                bytes[i * 2] = (byte)words[offset + i];
                bytes[(i * 2) + 1] = (byte)(words[offset + i] >> 8);
            }

            switch (type)
            {
                case McDataType.WORD:
                case McDataType.UINT: return BitConverter.ToUInt16(bytes, 0);
                case McDataType.INT: return BitConverter.ToInt16(bytes, 0);
                case McDataType.DWORD:
                case McDataType.UDINT: return BitConverter.ToUInt32(bytes, 0);
                case McDataType.DINT: return BitConverter.ToInt32(bytes, 0);
                case McDataType.REAL: return BitConverter.ToSingle(bytes, 0);
                case McDataType.LREAL: return BitConverter.ToDouble(bytes, 0);
                case McDataType.TIME: return XmlConvert.ToString(TimeSpan.FromMilliseconds(BitConverter.ToInt32(bytes, 0)));
                case McDataType.STRING:
                {
                    int end = Array.IndexOf(bytes, (byte)0);
                    int characters = Math.Min(end < 0 ? bytes.Length : end, length ?? bytes.Length);
                    return s_shiftJis.Value.GetString(bytes, 0, characters);
                }

                case McDataType.WSTRING:
                {
                    StringBuilder text = new();
                    int limit = Math.Min(count, length ?? count);
                    for (int i = 0; i < limit && words[offset + i] != 0; i++)
                    {
                        text.Append((char)words[offset + i]);
                    }

                    return text.ToString();
                }

                default:
                    throw new ArgumentException($"{type} is not a word type.");
            }
        }

        private static Type ClrType(McDataType type)
        {
            switch (type)
            {
                case McDataType.BOOL: return typeof(bool);
                case McDataType.WORD:
                case McDataType.UINT: return typeof(ushort);
                case McDataType.INT: return typeof(short);
                case McDataType.DWORD:
                case McDataType.UDINT: return typeof(uint);
                case McDataType.DINT: return typeof(int);
                case McDataType.REAL: return typeof(float);
                case McDataType.LREAL: return typeof(double);
                default: return typeof(string);
            }
        }

        private static bool GetBit(ushort[] words, long bit)
        {
            return (words[bit / 16] & (1 << (int)(bit % 16))) != 0;
        }

        private static void SetBit(ushort[] words, long bit, bool on)
        {
            int mask = 1 << (int)(bit % 16);
            words[bit / 16] = (ushort)(on ? words[bit / 16] | mask : words[bit / 16] & ~mask);
        }

        /// <summary>
        /// Encodes a value into the words of its device address; a value the type cannot hold is rejected with an
        /// <see cref="OverflowException"/>, <see cref="FormatException"/> or <see cref="ArgumentException"/>. An array
        /// needs exactly <c>mcpv:elementCount</c> values. A structure is encoded over <paramref name="current"/>, the
        /// words the device holds, so that the words and bits the value does not cover keep their content; without
        /// them they are zero.
        /// </summary>
        public static ushort[] Encode(McAddress address, object value, ushort[] current = null)
        {
            ArgumentNullException.ThrowIfNull(address);
            if (value == null)
            {
                throw new ArgumentNullException(nameof(value), $"No value to write to {address}.");
            }

            if (address.IsStructure)
            {
                ushort[] structure = new ushort[address.WordCount];
                if (current != null)
                {
                    if (current.Length != structure.Length)
                    {
                        throw new InvalidDataException($"The controller holds {current.Length} words for {address.Structure.TypeName}, but the structure definition describes {structure.Length}.");
                    }

                    current.CopyTo(structure, 0);
                }

                McStructureDefinition definition = address.Structure;
                if (address.ElementCount.HasValue)
                {
                    EncodeStructureArray(definition, address.Count, value, structure, 0, definition.TypeName);
                }
                else
                {
                    EncodeStructure(definition, value, structure, 0, definition.TypeName);
                }

                return structure;
            }

            if (address.IsBit)
            {
                throw new ArgumentException($"{address.Type} is not a word type.");
            }

            if (!address.ElementCount.HasValue)
            {
                if ((value is IEnumerable) && !(value is string))
                {
                    throw new ArgumentException($"Expected a single {address.Type} value for {address}, not an array.");
                }

                return EncodeValue(address.Type, address.Length, value, address.ToString());
            }

            List<object> elements = ElementsOf(value, $"Expected an array of {address.Count} {address.Type} values for {address}.");
            if (elements.Count != address.Count)
            {
                throw new ArgumentException($"Expected {address.Count} {address.Type} values for {address}, not {elements.Count}; the array is only written as a whole.");
            }

            ushort[] words = new ushort[address.WordCount];
            int stride = (int)address.ElementWords;
            for (int i = 0; i < elements.Count; i++)
            {
                if (elements[i] == null)
                {
                    throw new ArgumentNullException(nameof(value), $"Element {i} of the array for {address} is null.");
                }

                EncodeValue(address.Type, address.Length, elements[i], address.ToString()).CopyTo(words, i * stride);
            }

            return words;
        }

        private static void EncodeStructureArray(McStructureDefinition definition, int count, object value, ushort[] words, int offset, string path)
        {
            List<object> elements = ElementsOf(value, $"Expected an array of {count} {definition.TypeName} values for {path}.");
            if (elements.Count != count)
            {
                throw new ArgumentException($"Expected {count} {definition.TypeName} values for {path}, not {elements.Count}; the array is only written as a whole.");
            }

            int stride = (int)definition.WordSize.Value;
            for (int i = 0; i < count; i++)
            {
                EncodeStructure(definition, elements[i], words, offset + (i * stride), string.Create(CultureInfo.InvariantCulture, $"{path}[{i}]"));
            }
        }

        /// <summary>
        /// Encodes the fields a structure value names; a field the value omits keeps its words. The value is an object with
        /// one member per field (a dictionary or JSON object) or an OPC UA structure (an ExtensionObject or its binary body).
        /// </summary>
        private static void EncodeStructure(McStructureDefinition definition, object value, ushort[] words, int offset, string path)
        {
            if (value == null)
            {
                return;
            }

            Dictionary<string, object> members = MembersOf(definition, value, path);
            foreach (string name in members.Keys)
            {
                if (!definition.Fields.Exists(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new ArgumentException($"{path}: the structure {definition.TypeName} has no field {name}.");
                }
            }

            foreach (McFieldDefinition field in definition.Fields)
            {
                if (!members.TryGetValue(field.Name, out object member) || (member == null))
                {
                    continue;
                }

                int at = offset + (int)field.WordOffset.Value;
                string fieldPath = path + "." + field.Name;
                if (field.StructureDefinition != null)
                {
                    if (field.ElementCount.HasValue)
                    {
                        EncodeStructureArray(field.StructureDefinition, (int)field.ElementCount.Value, member, words, at, fieldPath);
                    }
                    else
                    {
                        EncodeStructure(field.StructureDefinition, member, words, at, fieldPath);
                    }

                    continue;
                }

                if (!field.ElementCount.HasValue)
                {
                    if ((member is IEnumerable) && !(member is string))
                    {
                        throw new ArgumentException($"{fieldPath}: expected a single {field.Type} value, not an array.");
                    }

                    EncodeField(field, 0, member, words, at, fieldPath);
                    continue;
                }

                long count = field.ElementCount.Value;
                List<object> elements = ElementsOf(member, $"{fieldPath}: expected an array of {count} {field.Type} values.");
                if (elements.Count != count)
                {
                    throw new ArgumentException($"{fieldPath}: expected {count} {field.Type} values, not {elements.Count}; the array is only written as a whole.");
                }

                for (int i = 0; i < elements.Count; i++)
                {
                    if (elements[i] != null)
                    {
                        EncodeField(field, i, elements[i], words, at, fieldPath);
                    }
                }
            }
        }

        /// <summary>Encodes element <paramref name="index"/> of an elementary field; the element owns its words or its bit.</summary>
        private static void EncodeField(McFieldDefinition field, int index, object value, ushort[] words, int at, string path)
        {
            try
            {
                if (field.IsBit)
                {
                    SetBit(words, (at * 16L) + (field.BitOffset ?? 0) + index, ToBoolean(value));
                    return;
                }

                int? length = field.Length.HasValue ? field.StringLength : null;
                EncodeValue(field.DataType.Value, length, value, path).CopyTo(words, at + (index * (int)field.ElementWords));
            }
            catch (Exception ex) when ((ex is ArgumentException) || (ex is FormatException) || (ex is OverflowException) || (ex is InvalidCastException))
            {
                throw new ArgumentException($"{path}: {ex.Message}", ex);
            }
        }

        /// <summary>Encodes an elementary value into the words of its type; <paramref name="target"/> names the value in messages.</summary>
        private static ushort[] EncodeValue(McDataType type, int? declaredLength, object value, string target)
        {
            if (value is JValue json)
            {
                value = json.Value;
            }

            CultureInfo invariant = CultureInfo.InvariantCulture;
            byte[] bytes;
            switch (type)
            {
                case McDataType.WORD:
                case McDataType.UINT: bytes = BitConverter.GetBytes(Convert.ToUInt16(value, invariant)); break;
                case McDataType.INT: bytes = BitConverter.GetBytes(Convert.ToInt16(value, invariant)); break;
                case McDataType.DWORD:
                case McDataType.UDINT: bytes = BitConverter.GetBytes(Convert.ToUInt32(value, invariant)); break;
                case McDataType.DINT: bytes = BitConverter.GetBytes(Convert.ToInt32(value, invariant)); break;
                case McDataType.REAL:
                {
                    double number = Convert.ToDouble(value, invariant);
                    if (!double.IsFinite(number) || Math.Abs(number) > float.MaxValue)
                    {
                        throw new OverflowException($"{number} is outside the range of a REAL.");
                    }

                    bytes = BitConverter.GetBytes((float)number);
                    break;
                }

                case McDataType.LREAL: bytes = BitConverter.GetBytes(Convert.ToDouble(value, invariant)); break;
                case McDataType.TIME: bytes = BitConverter.GetBytes(ToMilliseconds(value)); break;
                case McDataType.STRING:
                {
                    int length = declaredLength ?? throw new ArgumentException($"{target} declares no length.");
                    byte[] text;
                    try
                    {
                        text = s_shiftJis.Value.GetBytes(Convert.ToString(value, invariant));
                    }
                    catch (EncoderFallbackException ex)
                    {
                        throw new ArgumentException($"The string cannot be written to {target}: {ex.Message}", ex);
                    }

                    if (text.Length > length)
                    {
                        throw new ArgumentException($"The string is {text.Length} bytes long, but {target} holds at most {length}.");
                    }

                    bytes = new byte[McDataTypes.WordCount(type, length) * 2];
                    Array.Copy(text, bytes, text.Length);
                    break;
                }

                case McDataType.WSTRING:
                {
                    int length = declaredLength ?? throw new ArgumentException($"{target} declares no length.");
                    string text = Convert.ToString(value, invariant);
                    if (text.Length > length)
                    {
                        throw new ArgumentException($"The string is {text.Length} characters long, but {target} holds at most {length}.");
                    }

                    ushort[] characters = new ushort[McDataTypes.WordCount(type, length)];
                    for (int i = 0; i < text.Length; i++)
                    {
                        characters[i] = text[i];
                    }

                    return characters;
                }

                default:
                    throw new ArgumentException($"{type} is not a word type.");
            }

            ushort[] words = new ushort[bytes.Length / 2];
            for (int i = 0; i < words.Length; i++)
            {
                words[i] = (ushort)(bytes[i * 2] | (bytes[(i * 2) + 1] << 8));
            }

            return words;
        }

        private static List<object> ElementsOf(object value, string message)
        {
            if ((value is string) || (value is byte[]) || !(value is IEnumerable items) || (value is IDictionary) || (value is JObject))
            {
                throw new ArgumentException(message);
            }

            List<object> elements = [];
            foreach (object item in items)
            {
                elements.Add((item is JValue json) ? json.Value : item);
            }

            return elements;
        }

        /// <summary>The members of a structure value by field name, compared without regard to case.</summary>
        private static Dictionary<string, object> MembersOf(McStructureDefinition definition, object value, string path)
        {
            IEnumerable<KeyValuePair<string, object>> members = value switch
            {
                IDictionary<string, object> dictionary => dictionary,
                JObject json => json.Properties().Select(p => new KeyValuePair<string, object>(p.Name, p.Value)),
                string text when text.TrimStart().StartsWith('{') => ParseObject(text, path).Properties().Select(p => new KeyValuePair<string, object>(p.Name, p.Value)),
                IDictionary map => map.Keys.Cast<object>().Select(k => new KeyValuePair<string, object>(Convert.ToString(k, CultureInfo.InvariantCulture), map[k])),
                ExtensionObject extension => ReadBody(definition, BodyOf(extension, path), path),
                byte[] body => ReadBody(definition, body, path),
                _ => throw new ArgumentException($"{path}: expected a {definition.TypeName} structure, an object with one member per field.")
            };

            Dictionary<string, object> result = new(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, object> member in members)
            {
                object memberValue = (member.Value is JValue json) ? json.Value : member.Value;
                if (!result.TryAdd(member.Key, memberValue))
                {
                    throw new ArgumentException($"{path}: the field {member.Key} is given more than once.");
                }
            }

            return result;
        }

        private static JObject ParseObject(string text, string path)
        {
            try
            {
                return JObject.Parse(text);
            }
            catch (JsonException ex)
            {
                throw new ArgumentException($"{path}: the structure value is not a JSON object: {ex.Message}", ex);
            }
        }

        private static byte[] BodyOf(ExtensionObject extension, string path)
        {
            if (extension.TryGetAsBinary(out ByteString binary))
            {
                return binary.IsNull ? [] : binary.ToArray();
            }

            // values that pass the WoT Connectivity registry carry a decoded structure with the same binary layout
            if (extension.TryGetValue(out IEncodeable encodeable))
            {
                using BinaryEncoder encoder = new(ServiceMessageContext.Create(Program.Telemetry));
                encodeable.Encode(encoder);
                return encoder.CloseAndReturnBuffer();
            }

            throw new ArgumentException($"{path}: the structure value is neither binary encoded nor a decoded structure.");
        }

        /// <summary>
        /// Reads the OPC UA binary body of a structure (OPC 10000-6, 5.2) into one member per field: the fields in
        /// declaration order, an array as an Int32 length and its elements, a nested structure inline. The elementary
        /// types follow the DataTypes the driver registers for the fields (see <see cref="McStructureTypes"/>).
        /// A null string leaves its field unchanged.
        /// </summary>
        internal static Dictionary<string, object> ReadBody(McStructureDefinition definition, byte[] body, string path)
        {
            int position = 0;
            Dictionary<string, object> values = ReadBodyFields(definition, body, ref position, path);
            if (position != body.Length)
            {
                throw new ArgumentException($"{path}: the encoded structure has {body.Length - position} bytes more than the fields of {definition.TypeName}.");
            }

            return values;
        }

        private static Dictionary<string, object> ReadBodyFields(McStructureDefinition definition, byte[] body, ref int position, string path)
        {
            Dictionary<string, object> values = new(StringComparer.Ordinal);
            foreach (McFieldDefinition field in definition.Fields)
            {
                string fieldPath = path + "." + field.Name;
                if (!field.ElementCount.HasValue)
                {
                    values[field.Name] = ReadBodyElement(field, body, ref position, fieldPath);
                    continue;
                }

                int length = BinaryPrimitives.ReadInt32LittleEndian(Take(body, ref position, 4, fieldPath));
                if (length != field.ElementCount.Value)
                {
                    throw new ArgumentException($"{fieldPath}: expected {field.ElementCount.Value} values, not {Math.Max(length, 0)}; the array is only written as a whole.");
                }

                object[] elements = new object[length];
                for (int i = 0; i < length; i++)
                {
                    elements[i] = ReadBodyElement(field, body, ref position, fieldPath);
                }

                values[field.Name] = elements;
            }

            return values;
        }

        private static object ReadBodyElement(McFieldDefinition field, byte[] body, ref int position, string path)
        {
            if (field.StructureDefinition != null)
            {
                return ReadBodyFields(field.StructureDefinition, body, ref position, path);
            }

            switch (field.DataType.Value)
            {
                case McDataType.BOOL: return Take(body, ref position, 1, path)[0] != 0;
                case McDataType.WORD:
                case McDataType.UINT: return BinaryPrimitives.ReadUInt16LittleEndian(Take(body, ref position, 2, path));
                case McDataType.INT: return BinaryPrimitives.ReadInt16LittleEndian(Take(body, ref position, 2, path));
                case McDataType.DWORD:
                case McDataType.UDINT: return BinaryPrimitives.ReadUInt32LittleEndian(Take(body, ref position, 4, path));
                case McDataType.DINT: return BinaryPrimitives.ReadInt32LittleEndian(Take(body, ref position, 4, path));
                case McDataType.REAL: return BinaryPrimitives.ReadSingleLittleEndian(Take(body, ref position, 4, path));
                case McDataType.LREAL: return BinaryPrimitives.ReadDoubleLittleEndian(Take(body, ref position, 8, path));
                default:
                    // strings and durations are OPC UA Strings
                    int length = BinaryPrimitives.ReadInt32LittleEndian(Take(body, ref position, 4, path));
                    return (length < 0) ? null : Encoding.UTF8.GetString(Take(body, ref position, length, path));
            }
        }

        private static ReadOnlySpan<byte> Take(byte[] body, ref int position, int count, string path)
        {
            if ((count < 0) || (position + count > body.Length))
            {
                throw new ArgumentException($"{path}: the encoded structure ends before its fields do.");
            }

            ReadOnlySpan<byte> span = body.AsSpan(position, count);
            position += count;
            return span;
        }

        private static bool ToBoolean(object value)
        {
            if (value is JValue json)
            {
                value = json.Value;
            }

            return value is string text ? bool.Parse(text.Trim()) : Convert.ToBoolean(value, CultureInfo.InvariantCulture);
        }

        private static bool[] ToBooleans(object value, int count)
        {
            if (value == null)
            {
                throw new ArgumentNullException(nameof(value), "No values to write.");
            }

            List<object> elements = ElementsOf(value, $"Expected an array of {count} BOOL values.");
            if (elements.Count != count)
            {
                throw new ArgumentException($"Expected {count} BOOL values, not {elements.Count}; the array is only written as a whole.");
            }

            return elements.Select(e => ToBoolean(e ?? throw new ArgumentNullException(nameof(value), "An element of the BOOL array is null."))).ToArray();
        }

        private static int ToMilliseconds(object value)
        {
            double milliseconds = value switch
            {
                TimeSpan span => span.TotalMilliseconds,
                string text => XmlConvert.ToTimeSpan(text.Trim()).TotalMilliseconds,
                _ => Convert.ToDouble(value, CultureInfo.InvariantCulture)
            };

            if (milliseconds != Math.Floor(milliseconds))
            {
                throw new ArgumentException($"A TIME holds whole milliseconds, not {milliseconds} ms.");
            }

            return checked((int)milliseconds);
        }

        private ParsedTag ParseTag(AssetTag tag)
        {
            ArgumentNullException.ThrowIfNull(tag);
            string key = tag.Address ?? string.Empty;
            if (_tags.TryGetValue(key, out ParsedTag parsed))
            {
                return parsed;
            }

            McForm form = key.TrimStart().StartsWith('{') ? JsonConvert.DeserializeObject<McForm>(key) : LegacyForm(tag);
            if (form.IsLegacy && form.ContentType == null)
            {
                form.ContentType = McForm.OctetStream;
            }

            string problem = form.Validate(_settings);
            if (problem != null)
            {
                throw new ArgumentException($"Tag {tag.Name}: {problem}");
            }

            form.TryResolveAddress(_settings.Series, out McAddress address);
            parsed = new ParsedTag(form, address);
            _tags[key] = parsed;
            return parsed;
        }

        /// <summary>A tag created before the binding holds the href in its address and the coarse type in its type.</summary>
        private static McForm LegacyForm(AssetTag tag)
        {
            string type = tag.Type switch
            {
                "Float" => "float",
                "Boolean" => "boolean",
                "Integer" => "integer",
                "String" => "string",
                _ => tag.Type
            };

            JObject json = new()
            {
                ["href"] = tag.Address,
                ["op"] = new JArray(McForm.ReadProperty, McForm.WriteProperty),
                ["type"] = type
            };

            return json.ToObject<McForm>();
        }

        private sealed record ParsedTag(McForm Form, McAddress Address);
    }
}
