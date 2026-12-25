namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Lextm.SharpSnmpLib;
    using Lextm.SharpSnmpLib.Messaging;
    using Lextm.SharpSnmpLib.Security;
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Net;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// An SNMPv3 (user-based security model) client for one agent. It discovers the
    /// authoritative engine of the agent, keeps the engine boots and time fresh and sends
    /// GET, SET and GETBULK requests. It is safe for concurrent use.
    /// </summary>
    public sealed class SnmpV3Client : IDisposable
    {
        /// <summary>
        /// The age after which the engine time learnt from the agent is refreshed. An agent accepts
        /// a request whose engine time is within 150 s of its own (RFC 3414, 3.2 step 7), and
        /// SharpSnmpLib sends the time of the discovery as is.
        /// </summary>
        public static TimeSpan RediscoveryInterval { get; set; } = TimeSpan.FromSeconds(100);

        private readonly SnmpSettings _settings;
        private readonly OctetString _user;
        private readonly OctetString _context;
        private readonly IPrivacyProvider _privacy;
        private readonly UserRegistry _registry;
        private readonly SemaphoreSlim _discoveryLock = new(1, 1);

        private ReportMessage _report;
        private DateTime _reportTime;

        public SnmpV3Client(IPEndPoint agent, SnmpSettings settings)
        {
            ArgumentNullException.ThrowIfNull(agent);
            ArgumentNullException.ThrowIfNull(settings);
            string problem = settings.Validate();
            if (problem != null)
            {
                throw new ArgumentException(problem);
            }

            Agent = agent;
            _settings = settings;
            _user = new OctetString(settings.UserName);
            _context = new OctetString(settings.ContextName ?? string.Empty);
            _privacy = settings.CreatePrivacyProvider();
            _registry = new UserRegistry();
            _registry.Add(_user, _privacy);
        }

        public IPEndPoint Agent { get; }

        /// <summary>The engine id of the agent, once discovered.</summary>
        public string EngineId => _report?.Parameters?.EngineId.ToHexString();

        /// <summary>Discovers the engine of the agent, also when it is known already.</summary>
        public Task DiscoverAsync(CancellationToken cancellationToken = default)
        {
            return EnsureDiscoveredAsync(true, cancellationToken);
        }

        public async Task<IList<Variable>> GetAsync(IEnumerable<ObjectIdentifier> oids, CancellationToken cancellationToken = default)
        {
            List<Variable> variables = oids.Select(oid => new Variable(oid)).ToList();
            ISnmpMessage reply = await SendAsync(
                report => new GetRequestMessage(VersionCode.V3, Messenger.NextMessageId, Messenger.NextRequestId, _user, _context, variables, _privacy, Messenger.MaxMessageSize, report),
                cancellationToken).ConfigureAwait(false);

            return reply.Pdu().Variables;
        }

        public async Task<IList<Variable>> SetAsync(IEnumerable<Variable> variables, CancellationToken cancellationToken = default)
        {
            List<Variable> list = variables.ToList();
            ISnmpMessage reply = await SendAsync(
                report => new SetRequestMessage(VersionCode.V3, Messenger.NextMessageId, Messenger.NextRequestId, _user, _context, list, _privacy, Messenger.MaxMessageSize, report),
                cancellationToken).ConfigureAwait(false);

            return reply.Pdu().Variables;
        }

        public async Task<IList<Variable>> GetBulkAsync(ObjectIdentifier start, int maxRepetitions, CancellationToken cancellationToken = default)
        {
            List<Variable> variables = [new Variable(start)];
            ISnmpMessage reply = await SendAsync(
                report => new GetBulkRequestMessage(VersionCode.V3, Messenger.NextMessageId, Messenger.NextRequestId, _user, _context, 0, maxRepetitions, variables, _privacy, Messenger.MaxMessageSize, report),
                cancellationToken).ConfigureAwait(false);

            return reply.Pdu().Variables;
        }

        /// <summary>Walks the subtree of <paramref name="root"/> with GETBULK requests, returning at most <paramref name="limit"/> variables.</summary>
        public async Task<IList<Variable>> WalkAsync(ObjectIdentifier root, int limit, CancellationToken cancellationToken = default)
        {
            List<Variable> result = [];
            ObjectIdentifier next = root;
            while (result.Count < limit)
            {
                IList<Variable> page = await GetBulkAsync(next, Math.Max(1, Math.Min(_settings.MaxVarBinds, limit - result.Count)), cancellationToken).ConfigureAwait(false);
                if (page.Count == 0)
                {
                    break;
                }

                foreach (Variable variable in page)
                {
                    if ((variable.Data.TypeCode == SnmpType.EndOfMibView) || !SnmpOid.IsInSubtree(variable.Id, root))
                    {
                        return result;
                    }

                    // an agent must return increasing OIDs; stop rather than loop on a broken one
                    if (SnmpOid.Compare(variable.Id, next) <= 0)
                    {
                        return result;
                    }

                    result.Add(variable);
                    next = variable.Id;
                    if (result.Count >= limit)
                    {
                        break;
                    }
                }
            }

            return result;
        }

        public void Dispose()
        {
            _discoveryLock.Dispose();
        }

        private async Task<ISnmpMessage> SendAsync(Func<ReportMessage, ISnmpMessage> createRequest, CancellationToken cancellationToken)
        {
            bool rediscovered = false;
            while (true)
            {
                ReportMessage report = await EnsureDiscoveredAsync(false, cancellationToken).ConfigureAwait(false);
                ISnmpMessage reply = await WithRetriesAsync(
                    token => createRequest(report).GetResponseAsync(Agent, _registry, token),
                    cancellationToken).ConfigureAwait(false);

                ISnmpPdu pdu = reply.Pdu();
                if (pdu.TypeCode == SnmpType.ReportPdu)
                {
                    ObjectIdentifier? reason = pdu.Variables.Count == 0 ? null : pdu.Variables[0].Id;
                    bool stale = reason.HasValue && (reason.Value.Equals(Messenger.NotInTimeWindow) || reason.Value.Equals(Messenger.UnknownEngineId));
                    if (stale && !rediscovered)
                    {
                        // the agent rebooted or its clock moved on: learn its engine boots and time again
                        rediscovered = true;
                        await EnsureDiscoveredAsync(true, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    string message = reason.HasValue ? Messenger.GetErrorMessage(reason.Value) : "The agent rejected the request with an empty report.";
                    throw new SnmpSecurityException($"The SNMPv3 agent {Agent} rejected the request of user '{_settings.UserName}' ({_settings.SecurityLevel}): {message}");
                }

                ErrorCode status = pdu.ErrorStatus.ToErrorCode();
                if (status != ErrorCode.NoError)
                {
                    throw new SnmpErrorStatusException(status, pdu.ErrorIndex.ToInt32());
                }

                return reply;
            }
        }

        private async Task<ReportMessage> EnsureDiscoveredAsync(bool force, CancellationToken cancellationToken)
        {
            ReportMessage current = _report;
            if (!force && (current != null) && ((DateTime.UtcNow - _reportTime) < RediscoveryInterval))
            {
                return current;
            }

            await _discoveryLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // another caller may have rediscovered while this one waited
                if ((_report != null) && (_report != current) && ((DateTime.UtcNow - _reportTime) < RediscoveryInterval))
                {
                    return _report;
                }

                ReportMessage report = await WithRetriesAsync(
                    token => Messenger.GetNextDiscovery(SnmpType.GetRequestPdu).GetResponseAsync(Agent, token),
                    cancellationToken).ConfigureAwait(false);

                _report = report;
                _reportTime = DateTime.UtcNow;
                return report;
            }
            finally
            {
                _discoveryLock.Release();
            }
        }

        private async Task<T> WithRetriesAsync<T>(Func<CancellationToken, Task<T>> send, CancellationToken cancellationToken)
        {
            for (int attempt = 0; ; attempt++)
            {
                using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(_settings.Timeout);
                try
                {
                    return await send(timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    if (attempt >= _settings.Retries)
                    {
                        throw new System.TimeoutException($"The SNMP agent {Agent} did not answer within {_settings.Timeout} ms ({attempt + 1} attempts).");
                    }
                }
            }
        }
    }
}
