namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using IEC61850.Client;
    using IEC61850.Common;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;

    public sealed class IEC61850Asset : IAsset
    {
        private readonly Lock _lock = new();

        private IedConnection _client;

        private string _endpoint = string.Empty;

        public bool IsConnected { get; private set; }

        public string GetRemoteEndpoint()
        {
            return _endpoint;
        }

        public Task ConnectAsync(string ipAddress, int port, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(ipAddress);
            cancellationToken.ThrowIfCancellationRequested();

            // the server passes the host of the URI from GetRemoteEndpoint, which keeps the brackets of IPv6 addresses
            string host = ipAddress.Trim().TrimStart('[').TrimEnd(']');
            if (port <= 0)
            {
                port = IEC61850Endpoint.DefaultPort;
            }

            lock (_lock)
            {
                CloseClient();

                // a new connection per connect, as an aborted IedConnection is not reliably reusable
                IedConnection client = IEC61850NativeLibrary.CreateConnection();
                try
                {
                    client.Connect(host, port);
                }
                catch
                {
                    client.Dispose();
                    throw;
                }

                _client = client;
                _endpoint = IEC61850Endpoint.ToUri(host, port);
                IsConnected = true;
            }

            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                CloseClient();
            }

            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            lock (_lock)
            {
                CloseClient();
            }

            return ValueTask.CompletedTask;
        }

        public Task<object> ReadAsync(AssetTag tag, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(tag);
            cancellationToken.ThrowIfCancellationRequested();

            IEC61850Address address = IEC61850Address.Parse(tag.Address);

            lock (_lock)
            {
                IedConnection client = GetConnectedClient();
                try
                {
                    using MmsValue value = client.ReadValue(address.ObjectReference, address.FunctionalConstraint);
                    return Task.FromResult(IEC61850ValueConverter.ToTagValue(value, tag.Type));
                }
                catch (IedConnectionException ex)
                {
                    TrackConnectionLoss(ex);
                    throw;
                }
            }
        }

        public Task WriteAsync(AssetTag tag, object value, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(tag);
            ArgumentNullException.ThrowIfNull(value);
            cancellationToken.ThrowIfCancellationRequested();

            IEC61850Address address = IEC61850Address.Parse(tag.Address);

            lock (_lock)
            {
                IedConnection client = GetConnectedClient();
                try
                {
                    // the current value tells the MMS type (and float width) the server expects
                    using MmsValue current = client.ReadValue(address.ObjectReference, address.FunctionalConstraint);
                    using MmsValue newValue = IEC61850ValueConverter.ToMmsValue(value, current);
                    client.WriteValue(address.ObjectReference, address.FunctionalConstraint, newValue);
                }
                catch (IedConnectionException ex)
                {
                    TrackConnectionLoss(ex);
                    throw;
                }
            }

            return Task.CompletedTask;
        }

        public Task<AssetActionResult> ExecuteActionAsync(MethodState method, IList<object> inputArgs, CancellationToken cancellationToken = default)
        {
            // IEC 61850 control models are not mapped to WoT actions
            return Task.FromResult(AssetActionResult.FromOutputs(null, null));
        }

        private IedConnection GetConnectedClient()
        {
            if (_client == null)
            {
                throw new InvalidOperationException("Not connected to the IEC 61850 server.");
            }

            return _client;
        }

        private void TrackConnectionLoss(IedConnectionException ex)
        {
            IedClientError error = ex.GetIedClientError();
            if (error is IedClientError.IED_ERROR_NOT_CONNECTED or IedClientError.IED_ERROR_CONNECTION_LOST or IedClientError.IED_ERROR_TIMEOUT)
            {
                IsConnected = false;
            }
        }

        private void CloseClient()
        {
            IedConnection client = _client;
            _client = null;
            IsConnected = false;

            if (client == null)
            {
                return;
            }

            try
            {
                client.Abort();
            }
            catch (IedConnectionException)
            {
                // the connection is already closed
            }

            client.Dispose();
        }
    }
}