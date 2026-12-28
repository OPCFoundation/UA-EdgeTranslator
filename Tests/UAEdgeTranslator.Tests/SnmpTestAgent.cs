namespace Opc.Ua.Edge.Translator.Tests
{
    using Lextm.SharpSnmpLib;
    using Lextm.SharpSnmpLib.Messaging;
    using Lextm.SharpSnmpLib.Security;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using System;
    using System.Collections.Generic;
    using System.Formats.Asn1;
    using System.Linq;
    using System.Net;
    using System.Net.Sockets;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// A minimal in-process SNMPv3 agent (user-based security model, SHA-256 and AES-128) on the
    /// loopback interface for the driver tests. It answers GET, GETNEXT, GETBULK and SET, and can be
    /// told to stay silent, to report notInTimeWindow or to answer tooBig.
    /// </summary>
    public sealed class SnmpTestAgent : IDisposable
    {
        public const string UserName = "admin";
        public const string AuthPassword = "authpass123";
        public const string PrivPassword = "privpass123";

        private static readonly OctetString EngineId = new(new byte[] { 0x80, 0x00, 0x1F, 0x88, 0x80, 0x12, 0x34, 0x56, 0x78 });

        private readonly UdpClient _udp;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private readonly IPrivacyProvider _privacy;
        private readonly UserRegistry _registry = new();
        private readonly DateTime _started = DateTime.UtcNow;
        private readonly object _lock = new();
        private readonly SortedDictionary<ObjectIdentifier, ISnmpData> _mib = new(Comparer<ObjectIdentifier>.Create(SnmpOid.Compare));
        private readonly HashSet<string> _writable = new(StringComparer.Ordinal);

        private int _notInTimeWindow;

        public SnmpTestAgent()
        {
            _privacy = new AESPrivacyProvider(new OctetString(PrivPassword), new SHA256AuthenticationProvider(new OctetString(AuthPassword)));
            _registry.Add(new OctetString(UserName), _privacy);

            _udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            Endpoint = (IPEndPoint)_udp.Client.LocalEndPoint;

            Set("1.3.6.1.2.1.1.1.0", new OctetString("Test SNMPv3 agent"));
            Set("1.3.6.1.2.1.1.2.0", new ObjectIdentifier("1.3.6.1.4.1.8072.3.2.10"));
            Set("1.3.6.1.2.1.1.3.0", new TimeTicks(123456));
            Set("1.3.6.1.2.1.1.4.0", new OctetString("ops@example.com"), writable: true);
            Set("1.3.6.1.2.1.1.5.0", new OctetString("agent-1"), writable: true);
            Set("1.3.6.1.2.1.1.6.0", new OctetString("Lab"), writable: true);
            Set("1.3.6.1.2.1.1.7.0", new Integer32(72));
            Set("1.3.6.1.2.1.2.2.1.2.1", new OctetString("eth0"));
            Set("1.3.6.1.2.1.2.2.1.7.1", new Integer32(1), writable: true);
            Set("1.3.6.1.2.1.2.2.1.8.1", new Integer32(1));
            Set("1.3.6.1.2.1.2.2.1.10.1", new Counter32(1000));
            Set("1.3.6.1.2.1.2.2.1.16.1", new Counter32(2000));

            _loop = Task.Run(() => RunAsync(_stop.Token));
        }

        public IPEndPoint Endpoint { get; }

        public string BaseUri => $"snmp://127.0.0.1:{Endpoint.Port}";

        /// <summary>When set, the agent does not answer at all.</summary>
        public bool Silent { get; set; }

        /// <summary>The most variable bindings the agent answers in one response; more get tooBig.</summary>
        public int MaxVarBinds { get; set; } = int.MaxValue;

        public int DiscoveryCount { get; private set; }

        public int RequestCount { get; private set; }

        public int SetCount { get; private set; }

        /// <summary>Answers the next <paramref name="count"/> requests with a notInTimeWindow report.</summary>
        public void ReportNotInTimeWindow(int count) => _notInTimeWindow = count;

        /// <summary>Settings of a client with the credentials of the agent.</summary>
        public static SnmpSettings Settings(int timeout = 2000, int retries = 0, int maxVarBinds = 32)
        {
            return new SnmpSettings
            {
                UserName = UserName,
                AuthProtocol = SnmpAuthProtocol.SHA256,
                AuthPassword = AuthPassword,
                PrivProtocol = SnmpPrivProtocol.AES128,
                PrivPassword = PrivPassword,
                Timeout = timeout,
                Retries = retries,
                MaxVarBinds = maxVarBinds
            };
        }

        public void Set(string oid, ISnmpData value, bool writable = false)
        {
            lock (_lock)
            {
                _mib[new ObjectIdentifier(oid)] = value;
                if (writable)
                {
                    _writable.Add(oid);
                }
            }
        }

        public ISnmpData Get(string oid)
        {
            lock (_lock)
            {
                return _mib.TryGetValue(new ObjectIdentifier(oid), out ISnmpData value) ? value : null;
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _udp.Dispose();
            try
            {
                _loop.Wait(TimeSpan.FromSeconds(5));
            }
            catch (AggregateException)
            {
                // the loop ends with the socket
            }

            _stop.Dispose();
        }

        private async Task RunAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                UdpReceiveResult received;
                try
                {
                    received = await _udp.ReceiveAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }

                    continue;
                }

                if (Silent)
                {
                    continue;
                }

                byte[] reply = Handle(received.Buffer);
                if (reply != null)
                {
                    try
                    {
                        await _udp.SendAsync(reply, reply.Length, received.RemoteEndPoint).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
                    {
                        // stopped
                    }
                }
            }
        }

        private byte[] Handle(byte[] bytes)
        {
            // the header and the security parameters are never encrypted
            AsnReader message = new AsnReader(bytes, AsnEncodingRules.BER).ReadSequence();
            message.ReadInteger(); // version
            int messageId = (int)message.ReadSequence().ReadInteger();

            // msgSecurityParameters wraps the USM sequence: engine ID, boots, time, user name, auth and priv parameters
            AsnReader usm = new AsnReader(message.ReadOctetString(), AsnEncodingRules.BER).ReadSequence();
            usm.ReadOctetString();
            usm.ReadInteger();
            usm.ReadInteger();
            string userName = Encoding.ASCII.GetString(usm.ReadOctetString());

            if (userName.Length == 0)
            {
                DiscoveryCount++;
                ISnmpMessage discovery = MessageFactory.ParseMessages(bytes, _registry)[0];
                return Report(messageId, discovery.RequestId(), Messenger.UnknownEngineId);
            }

            if (userName != UserName)
            {
                return Report(messageId, 0, Messenger.UnknownSecurityName);
            }

            ISnmpMessage request;
            try
            {
                request = MessageFactory.ParseMessages(bytes, _registry)[0];
            }
            catch (Exception ex) when (ex is SnmpException or ArgumentException or InvalidOperationException or System.IO.IOException or System.Security.Cryptography.CryptographicException)
            {
                return Report(messageId, 0, Messenger.DecryptionError);
            }

            if (_notInTimeWindow > 0)
            {
                _notInTimeWindow--;
                return Report(messageId, request.RequestId(), Messenger.NotInTimeWindow);
            }

            RequestCount++;
            ISnmpPdu pdu = request.Pdu();
            ErrorCode status = ErrorCode.NoError;
            int index = 0;
            List<Variable> variables = [];

            lock (_lock)
            {
                switch (pdu.TypeCode)
                {
                    case SnmpType.GetRequestPdu:
                        foreach (Variable variable in pdu.Variables)
                        {
                            variables.Add(new Variable(variable.Id, _mib.TryGetValue(variable.Id, out ISnmpData value) ? value : new NoSuchObject()));
                        }

                        break;

                    case SnmpType.GetNextRequestPdu:
                        foreach (Variable variable in pdu.Variables)
                        {
                            variables.Add(Next(variable.Id));
                        }

                        break;

                    case SnmpType.GetBulkRequestPdu:
                        // SharpSnmpLib carries max-repetitions in the error-index field of a GetBulk PDU.
                        int repetitions = Math.Max(1, pdu.ErrorIndex.ToInt32());
                        ObjectIdentifier cursor = pdu.Variables[0].Id;
                        for (int i = 0; i < repetitions; i++)
                        {
                            Variable next = Next(cursor);
                            variables.Add(next);
                            if (next.Data.TypeCode == SnmpType.EndOfMibView)
                            {
                                break;
                            }

                            cursor = next.Id;
                        }

                        break;

                    case SnmpType.SetRequestPdu:
                        SetCount++;
                        (status, index) = CheckSet(pdu.Variables);
                        if (status == ErrorCode.NoError)
                        {
                            foreach (Variable variable in pdu.Variables)
                            {
                                _mib[variable.Id] = variable.Data;
                            }
                        }

                        variables.AddRange(pdu.Variables);
                        break;

                    default:
                        status = ErrorCode.GenError;
                        break;
                }
            }

            if (variables.Count > MaxVarBinds)
            {
                status = ErrorCode.TooBig;
                index = 0;
                variables = pdu.Variables.ToList();
            }

            ResponseMessage response = new(
                VersionCode.V3,
                new Header(new Integer32(messageId), new Integer32(Messenger.MaxMessageSize), PrivacyProviderExtension.ToSecurityLevel(_privacy)),
                new SecurityParameters(EngineId, new Integer32(1), new Integer32(EngineTime), new OctetString(userName), _privacy.AuthenticationProvider.CleanDigest, _privacy.Salt),
                new Scope(EngineId, request.Scope.ContextName, new ResponsePdu(request.RequestId(), status, index, variables)),
                _privacy,
                true,
                null);
            return response.ToBytes();
        }

        private (ErrorCode Status, int Index) CheckSet(IList<Variable> variables)
        {
            for (int i = 0; i < variables.Count; i++)
            {
                Variable variable = variables[i];
                if (!_mib.TryGetValue(variable.Id, out ISnmpData current))
                {
                    return (ErrorCode.NoCreation, i + 1);
                }

                if (!_writable.Contains(variable.Id.ToString()))
                {
                    return (ErrorCode.NotWritable, i + 1);
                }

                if (current.TypeCode != variable.Data.TypeCode)
                {
                    return (ErrorCode.WrongType, i + 1);
                }
            }

            return (ErrorCode.NoError, 0);
        }

        private Variable Next(ObjectIdentifier oid)
        {
            foreach (KeyValuePair<ObjectIdentifier, ISnmpData> entry in _mib)
            {
                if (SnmpOid.Compare(entry.Key, oid) > 0)
                {
                    return new Variable(entry.Key, entry.Value);
                }
            }

            return new Variable(oid, new EndOfMibView());
        }

        private int EngineTime => (int)(DateTime.UtcNow - _started).TotalSeconds;

        private byte[] Report(int messageId, int requestId, ObjectIdentifier reason)
        {
            ReportMessage report = new(
                VersionCode.V3,
                new Header(new Integer32(messageId), new Integer32(Messenger.MaxMessageSize), default(Levels)),
                new SecurityParameters(EngineId, new Integer32(1), new Integer32(EngineTime), OctetString.Empty, OctetString.Empty, OctetString.Empty),
                new Scope(EngineId, OctetString.Empty, new ReportPdu(requestId, ErrorCode.NoError, 0, [new Variable(reason, new Counter32(1))])),
                DefaultPrivacyProvider.DefaultPair,
                null);
            return report.ToBytes();
        }
    }
}
