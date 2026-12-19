namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Lextm.SharpSnmpLib;
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Serilog;
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Linq;
    using System.Net;
    using System.Net.Sockets;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>A WoT action of the SNMP binding: a SET of one variable.</summary>
    public sealed class SnmpAction
    {
        public SnmpAction(SnmpTagAddress address, TypeString type, JToken value)
        {
            Address = address;
            Type = type;
            Value = value;
        }

        public SnmpTagAddress Address { get; }

        public TypeString Type { get; }

        /// <summary>The value set when the action is invoked without an input, from snmpv:value.</summary>
        public JToken Value { get; }
    }

    /// <summary>An SNMPv3 agent.</summary>
    public sealed class SnmpAsset : IBatchAsset
    {
        /// <summary>sysUpTime.0, read to check the credentials when connecting.</summary>
        public const string SysUpTimeOid = "1.3.6.1.2.1.1.3.0";

        private readonly SnmpSettings _settings;
        private readonly IReadOnlyDictionary<string, SnmpAction> _actions;
        private readonly ConcurrentDictionary<string, SnmpType> _syntaxes = new(StringComparer.Ordinal);

        private SnmpV3Client _client;
        private string _host;
        private int _port;
        private volatile bool _connected;

        public SnmpAsset(SnmpSettings settings, IReadOnlyDictionary<string, SnmpAction> actions = null)
        {
            ArgumentNullException.ThrowIfNull(settings);
            string problem = settings.Validate();
            if (problem != null)
            {
                throw new ArgumentException(problem);
            }

            _settings = settings;
            _actions = actions ?? new Dictionary<string, SnmpAction>();
        }

        public bool IsConnected => _connected;

        /// <summary>The last connection error, or null.</summary>
        public string LastError { get; private set; }

        public string GetRemoteEndpoint()
        {
            return _host == null ? string.Empty : new SnmpEndpoint(_host, _port).ToBaseUri();
        }

        /// <summary>
        /// Discovers the engine of the agent and reads sysUpTime.0 to check the credentials. A failure is logged
        /// and leaves the asset disconnected, so the server retries later.
        /// </summary>
        public async Task ConnectAsync(string ipAddress, int port, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(ipAddress))
            {
                throw new ArgumentException("The SNMP agent has no host.", nameof(ipAddress));
            }

            _host = ipAddress.Trim().Trim('[', ']');
            _port = port > 0 ? port : SnmpBinding.DefaultPort;
            _connected = false;

            try
            {
                IPAddress address = await ResolveAsync(_host, cancellationToken).ConfigureAwait(false);
                SnmpV3Client client = new(new IPEndPoint(address, _port), _settings);
                _client?.Dispose();
                _client = client;

                await client.DiscoverAsync(cancellationToken).ConfigureAwait(false);
                await client.GetAsync([new ObjectIdentifier(SysUpTimeOid)], cancellationToken).ConfigureAwait(false);

                _connected = true;
                LastError = null;
                Log.Logger.Information("Connected to SNMPv3 agent {Endpoint} (engine {EngineId}) as user {User} with {SecurityLevel}.", GetRemoteEndpoint(), client.EngineId, _settings.UserName, _settings.SecurityLevel);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                LastError = ex.Message;
                Log.Logger.Error("Could not connect to SNMPv3 agent {Endpoint}: {Error}", GetRemoteEndpoint(), ex.Message);
            }
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            _connected = false;
            return Task.CompletedTask;
        }

        public async Task<object> ReadAsync(AssetTag tag, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(tag);
            SnmpTagAddress address = SnmpTagAddress.Parse(tag.Address);
            IList<Variable> variables = await TrackAsync(c => c.GetAsync([new ObjectIdentifier(address.Oid)], cancellationToken)).ConfigureAwait(false);
            return Decode(address, variables.Single(), tag.Type);
        }

        public async Task<IReadOnlyList<AssetTagResult>> ReadManyAsync(IReadOnlyList<AssetTag> tags, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(tags);
            AssetTagResult[] results = new AssetTagResult[tags.Count];
            List<(int Index, SnmpTagAddress Address)> pending = [];
            for (int i = 0; i < tags.Count; i++)
            {
                try
                {
                    pending.Add((i, SnmpTagAddress.Parse(tags[i]?.Address)));
                }
                catch (ArgumentException ex)
                {
                    results[i] = AssetTagResult.Failure(ex);
                }
            }

            foreach (var chunk in pending.Chunk(_settings.MaxVarBinds))
            {
                IList<Variable> variables = null;
                try
                {
                    variables = await TrackAsync(c => c.GetAsync(chunk.Select(p => new ObjectIdentifier(p.Address.Oid)), cancellationToken)).ConfigureAwait(false);
                }
                catch (SnmpErrorStatusException)
                {
                    // tooBig, or an SNMPv1-style error for one variable: read each variable on its own
                }

                for (int j = 0; j < chunk.Length; j++)
                {
                    (int index, SnmpTagAddress address) = chunk[j];
                    try
                    {
                        Variable variable = (variables != null) && (variables.Count == chunk.Length)
                            ? variables[j]
                            : (await TrackAsync(c => c.GetAsync([new ObjectIdentifier(address.Oid)], cancellationToken)).ConfigureAwait(false)).Single();
                        results[index] = AssetTagResult.Success(Decode(address, variable, tags[index].Type));
                    }
                    catch (Exception ex) when (IsTagError(ex))
                    {
                        results[index] = AssetTagResult.Failure(ex);
                    }
                }
            }

            return results;
        }

        public async Task WriteAsync(AssetTag tag, object value, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(tag);
            SnmpTagAddress address = SnmpTagAddress.Parse(tag.Address);
            Variable variable = await EncodeAsync(address, value, tag.Type, cancellationToken).ConfigureAwait(false);
            await TrackAsync(c => c.SetAsync([variable], cancellationToken)).ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<AssetTagResult>> WriteManyAsync(IReadOnlyList<AssetTag> tags, IReadOnlyList<object> values, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(tags);
            ArgumentNullException.ThrowIfNull(values);
            if (tags.Count != values.Count)
            {
                throw new ArgumentException("There must be one value per tag.", nameof(values));
            }

            AssetTagResult[] results = new AssetTagResult[tags.Count];
            List<(int Index, Variable Variable)> pending = [];
            for (int i = 0; i < tags.Count; i++)
            {
                try
                {
                    SnmpTagAddress address = SnmpTagAddress.Parse(tags[i]?.Address);
                    pending.Add((i, await EncodeAsync(address, values[i], tags[i].Type, cancellationToken).ConfigureAwait(false)));
                }
                catch (Exception ex) when (IsTagError(ex))
                {
                    results[i] = AssetTagResult.Failure(ex);
                }
            }

            foreach (var chunk in pending.Chunk(_settings.MaxVarBinds))
            {
                try
                {
                    await TrackAsync(c => c.SetAsync(chunk.Select(p => p.Variable), cancellationToken)).ConfigureAwait(false);
                    foreach ((int index, _) in chunk)
                    {
                        results[index] = AssetTagResult.Success();
                    }

                    continue;
                }
                catch (SnmpErrorStatusException) when (chunk.Length > 1)
                {
                    // a SET is all or nothing: set each variable on its own to find the ones that fail
                }
                catch (SnmpErrorStatusException ex)
                {
                    results[chunk[0].Index] = AssetTagResult.Failure(ex);
                    continue;
                }

                foreach ((int index, Variable variable) in chunk)
                {
                    try
                    {
                        await TrackAsync(c => c.SetAsync([variable], cancellationToken)).ConfigureAwait(false);
                        results[index] = AssetTagResult.Success();
                    }
                    catch (SnmpErrorStatusException ex)
                    {
                        results[index] = AssetTagResult.Failure(ex);
                    }
                }
            }

            return results;
        }

        /// <summary>
        /// Invokes an action: a SET of the variable of its form to the first input argument,
        /// or to the snmpv:value of the form when there is no input.
        /// </summary>
        public async Task<AssetActionResult> ExecuteActionAsync(MethodState method, IList<object> inputArgs, CancellationToken cancellationToken = default)
        {
            string name = method?.BrowseName.Name;
            if ((name == null) || !_actions.TryGetValue(name, out SnmpAction action))
            {
                return AssetActionResult.Failure($"The SNMP agent has no action {name}.");
            }

            object value = inputArgs?.FirstOrDefault(a => a != null);
            if (value == null)
            {
                if ((action.Value == null) || (action.Value.Type == JTokenType.Null))
                {
                    return AssetActionResult.Failure($"The action {name} needs an input or a {SnmpBinding.ValueTerm} in its form.");
                }

                value = action.Value is JValue json ? json.Value : action.Value.ToString();
            }

            try
            {
                Variable variable = await EncodeAsync(action.Address, value, action.Type.ToString(), cancellationToken).ConfigureAwait(false);
                await TrackAsync(c => c.SetAsync([variable], cancellationToken)).ConfigureAwait(false);
                return AssetActionResult.Success($"Set {action.Address.Oid}.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                Log.Logger.Error("SNMP action {Action} failed: {Error}", name, ex.Message);
                return AssetActionResult.Failure(ex.Message);
            }
        }

        public ValueTask DisposeAsync()
        {
            _connected = false;
            _client?.Dispose();
            _client = null;
            return ValueTask.CompletedTask;
        }

        private object Decode(SnmpTagAddress address, Variable variable, string xsdType)
        {
            if ((variable == null) || (variable.Id.ToString() != address.Oid))
            {
                throw new InvalidOperationException($"The agent answered for {variable?.Id.ToString() ?? "nothing"} instead of {address.Oid}.");
            }

            if (SnmpSyntax.IsValueSyntax(variable.Data.TypeCode))
            {
                _syntaxes[address.Oid] = variable.Data.TypeCode;
            }

            return SnmpValueCodec.Decode(variable.Data, string.IsNullOrEmpty(xsdType) ? "String" : xsdType);
        }

        /// <summary>Encodes a value in the syntax of the form, else the syntax last read, else the syntax a GET returns.</summary>
        private async Task<Variable> EncodeAsync(SnmpTagAddress address, object value, string xsdType, CancellationToken cancellationToken)
        {
            if (value == null)
            {
                throw new ArgumentNullException(nameof(value), $"No value to write to {address.Oid}.");
            }

            SnmpType? syntax = address.Syntax;
            if (!syntax.HasValue && _syntaxes.TryGetValue(address.Oid, out SnmpType known))
            {
                syntax = known;
            }

            if (!syntax.HasValue)
            {
                Variable current = (await TrackAsync(c => c.GetAsync([new ObjectIdentifier(address.Oid)], cancellationToken)).ConfigureAwait(false)).Single();
                if (!SnmpSyntax.IsValueSyntax(current.Data.TypeCode))
                {
                    if (current.Data.TypeCode is SnmpType.NoSuchObject or SnmpType.NoSuchInstance or SnmpType.EndOfMibView)
                    {
                        throw new SnmpVariableException(current.Data.TypeCode);
                    }

                    throw new InvalidOperationException($"The syntax of {address.Oid} is unknown: name it with {SnmpBinding.TypeTerm} in the form.");
                }

                syntax = current.Data.TypeCode;
                _syntaxes[address.Oid] = syntax.Value;
            }

            if (value is JValue json)
            {
                value = json.Value;
            }

            return new Variable(new ObjectIdentifier(address.Oid), SnmpValueCodec.Encode(value, syntax.Value, xsdType));
        }

        /// <summary>Runs a request, marking the asset disconnected when the agent cannot be reached or rejects the credentials.</summary>
        private async Task<T> TrackAsync<T>(Func<SnmpV3Client, Task<T>> request)
        {
            SnmpV3Client client = _client ?? throw new InvalidOperationException("The SNMP agent is not connected.");
            try
            {
                return await request(client).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or SocketException or SnmpSecurityException)
            {
                _connected = false;
                throw;
            }
        }

        /// <summary>True for errors of a single variable, which do not mean the agent is unreachable.</summary>
        private static bool IsTagError(Exception ex)
        {
            return ex is SnmpVariableException or SnmpErrorStatusException or FormatException or OverflowException
                or InvalidCastException or ArgumentException or NotSupportedException or InvalidOperationException;
        }

        private static async Task<IPAddress> ResolveAsync(string host, CancellationToken cancellationToken)
        {
            if (IPAddress.TryParse(host, out IPAddress address))
            {
                return address;
            }

            IPAddress[] addresses = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
            return addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                ?? addresses.FirstOrDefault()
                ?? throw new SocketException((int)SocketError.HostNotFound);
        }
    }
}
