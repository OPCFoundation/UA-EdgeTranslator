namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using OCPPCentralSystem;
    using OCPPCentralSystem.Models;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Threading;
    using System.Linq;
    using System.Text;
    using System.Threading.Tasks;

    public class OCPPCentralSystemAsset : IAsset
    {
        public static ConcurrentDictionary<string, ChargePoint> ChargePoints { get; set; } = new();

        public bool IsConnected => true;

        public OCPPCentralSystemAsset()
        {
            _ = Task.Run(CentralSystemServer.RunServerAsync);
        }

        private void ConnectCore(string ipAddress, int port)
        {
            // nothing to do, since we are the server in OCPP and the charging stations connect to us
        }

        private void DisconnectCore()
        {
            // nothing to do
        }

        public string GetRemoteEndpoint()
        {
            return string.Empty;
        }

        private object ReadCore(AssetTag tag)
        {
            object value = null;

            string[] addressParts = tag.Address.Split(['?', '/']);

            // find our charge point
            foreach (ChargePoint chargePoint in ChargePoints.Values)
            {
                if (chargePoint.ID == addressParts[2])
                {
                    // find the connector
                    if (chargePoint.Connectors.TryGetValue(int.Parse(addressParts[3]), out Connector connector))
                    {
                        if (tag.Name.EndsWith("Meter"))
                        {
                            // read the meter value
                            if (connector.MeterReadings.Count > 0)
                            {
                                // pick the last meter reading
                                value = connector.MeterReadings[connector.MeterReadings.Count - 1].MeterValue.ToString();
                            }
                            else
                            {
                                value = "0"; // no meter readings available
                            }
                        }
                        else if (tag.Name.EndsWith("Status"))
                        {
                            // read the status of the connector
                            value = connector.Status;
                        }
                        else
                        {
                            throw new ArgumentException("Unknown tag name: " + tag.Name);
                        }
                    }
                }
            }

            return value;
        }

        private void WriteCore(AssetTag tag, object value)
        {
            string[] addressParts = tag.Address.Split(['?', '&', '=']);
            byte[] tagBytes = null;

            if (tag.Type == "Float")
            {
                tagBytes = BitConverter.GetBytes(float.Parse(value.ToString()));
            }
            else if (tag.Type == "Boolean")
            {
                tagBytes = BitConverter.GetBytes(bool.Parse(value.ToString()));
            }
            else if (tag.Type == "Integer")
            {
                tagBytes = BitConverter.GetBytes(int.Parse(value.ToString()));
            }
            else if (tag.Type == "String")
            {
                tagBytes = Encoding.UTF8.GetBytes(value.ToString());
            }
            else
            {
                throw new ArgumentException("Type not supported by LoRaWAN.");
            }

            // TODO: Implement the write logic to the charge point
        }

        /// <summary>
        /// The response time allowed for an action: <c>ocppv:timeout</c> of its form, in milliseconds,
        /// or the default of the central system.
        /// </summary>
        internal static TimeSpan GetActionTimeout(MethodState method)
        {
            if (method?.Handle is IEnumerable<GenericForm> forms)
            {
                foreach (GenericForm form in forms)
                {
                    if ((form?.AdditionalData != null)
                        && form.AdditionalData.TryGetValue(OCPPProtocolDriver.TimeoutTerm, out object value)
                        && long.TryParse(value?.ToString(), out long milliseconds)
                        && (milliseconds > 0))
                    {
                        return TimeSpan.FromMilliseconds(milliseconds);
                    }
                }
            }

            return WebsocketJsonMiddlewareOCPP.DefaultCallTimeout;
        }

        public Task ConnectAsync(string ipAddress, int port, CancellationToken cancellationToken = default)
        {
            ConnectCore(ipAddress, port);
            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            DisconnectCore();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            DisconnectCore();
            return ValueTask.CompletedTask;
        }

        public Task<object> ReadAsync(AssetTag tag, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(ReadCore(tag));
        }

        public Task WriteAsync(AssetTag tag, object value, CancellationToken cancellationToken = default)
        {
            WriteCore(tag, value);
            return Task.CompletedTask;
        }

        /// <summary>
        /// Sends the action to the charge point named by the first input, built from the remaining
        /// inputs, and completes with the payload of the response. The action fails with the error
        /// code and description of a CALLERROR, or when no response arrives in time.
        /// </summary>
        public async Task<AssetActionResult> ExecuteActionAsync(MethodState method, IList<object> inputArgs, CancellationToken cancellationToken = default)
        {
            string action = method.BrowseName.Name;

            if ((inputArgs == null) || (inputArgs.Count == 0) || string.IsNullOrEmpty(inputArgs[0]?.ToString()))
            {
                throw new ArgumentException("No charge point ID provided as the first input of action: " + action);
            }

            string chargePointId = inputArgs[0].ToString();
            string[] arguments = inputArgs.Skip(1).Select(arg => arg?.ToString()).ToArray();

            OCPPCallResult result;
            try
            {
                result = await WebsocketJsonMiddlewareOCPP.ExecuteCommandAsync(chargePointId, action, arguments, GetActionTimeout(method), cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                throw new Exception($"Failed to execute action {action}: {ex.Message}", ex);
            }

            if (result.IsSuccess)
            {
                return AssetActionResult.Success("success", new List<object> { result.Payload });
            }

            return AssetActionResult.Failure($"{action} failed: {result}");
        }
    }
}
