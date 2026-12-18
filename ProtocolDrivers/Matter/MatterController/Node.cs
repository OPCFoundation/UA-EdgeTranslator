using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Threading.Tasks;

namespace Matter.Core
{
    public class Node
    {
        public sealed record DiscoverCommandsResult(byte Endpoint, ushort ClusterId, List<ushort> CommandIds);

        public string Name { get; set; }

        public ulong NodeId { get; set; }

        public byte[] OperationalNOCAsTLV { get; set; }

        public ECDsa SubjectPublicKey { get; set; }

        public string SetupCode { get; set; }

        public string Discriminator { get; set; }

        public string LastKnownIpAddress { get; set; }

        public ushort LastKnownPort { get; set; }

        private ISession _secureSession;

        private List<KeyValuePair<uint, ulong>> _supportedClusters = new();

        public bool Connect(Fabric fabric)
        {
            try
            {
                if (_secureSession != null)
                {
                    return true;
                }

                IPAddress ipAddress = IPAddress.Parse(LastKnownIpAddress);
                ushort port = LastKnownPort;

                CASEClient client = new CASEClient(this, fabric, ipAddress, port);

                _secureSession = client.EstablishSession();
                if (_secureSession != null)
                {
                    Console.WriteLine($"Established secure session to node {NodeId:X16}.");
                    return true;
                }
                else
                {
                    return false;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Failed to establish connection to node {NodeId:X16}: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// The timeout of the Timed Request that the driver sends before a command flagged as timed
        /// without a timeout of its own.
        /// </summary>
        public const ushort DefaultTimedRequestTimeoutMs = 10000;

        /// <summary>The outcome of a command; <see cref="ResponseFields"/> is the JSON of a response command.</summary>
        public sealed record MatterCommandResult(bool IsSuccess, string Status, string ResponseFields = null)
        {
            public static MatterCommandResult Failed(string status) => new(false, status);
        }

        public string ExecuteCommand(Fabric fabric, string clusterName, string commandName, object[] parameters, bool timed = false)
        {
            // find our cluster ID
            ulong clusterId = MatterV13Clusters.IdToName.FirstOrDefault(x => x.Value.Equals(clusterName, StringComparison.OrdinalIgnoreCase)).Key;
            if (clusterId == 0)
            {
                return $"Cluster name '{clusterName}' not found.";
            }

            if (_secureSession == null)
            {
                return "Could not connect to Matter device!";
            }

            // map booleans for command
            if ((commandName == "True") || (commandName == "False"))
            {
                commandName = (commandName == "True") ? "1" : "0";
            }

            return InvokeCommand(fabric, 1, (uint)clusterId, ushort.Parse(commandName), parameters, timed ? DefaultTimedRequestTimeoutMs : null).Status;
        }

        /// <summary>
        /// Invokes a command on an endpoint, preceded by a Timed Request when <paramref name="timedRequestTimeoutMs"/> is given.
        /// </summary>
        public MatterCommandResult InvokeCommand(Fabric fabric, ushort endpoint, uint clusterId, uint commandId, object[] parameters, ushort? timedRequestTimeoutMs)
        {
            if (_secureSession == null)
            {
                return MatterCommandResult.Failed("Could not connect to Matter device!");
            }

            MessageExchange secureExchange = _secureSession.CreateExchange(fabric.RootNodeId, NodeId);

            if (timedRequestTimeoutMs.HasValue)
            {
                string denied = secureExchange.SendTimedRequestAsync(timedRequestTimeoutMs.Value).GetAwaiter().GetResult();
                if (denied != null)
                {
                    secureExchange.Close();
                    return MatterCommandResult.Failed(denied);
                }
            }

            MessageFrame commandResponseMessageFrame = secureExchange.SendCommandAsync(endpoint, clusterId, commandId, parameters, timedRequestTimeoutMs.HasValue).GetAwaiter().GetResult();
            if (MessageFrame.IsError(commandResponseMessageFrame))
            {
                Console.WriteLine($"Received error status in response to command 0x{commandId:X2}!");
                secureExchange.Close();
                return MatterCommandResult.Failed("Command failed.");
            }

            MatterTLV responsePayload = commandResponseMessageFrame.MessagePayload.ApplicationPayload;
            ProtocolOpCode opCode = commandResponseMessageFrame.MessagePayload.OpCode;
            if ((responsePayload == null) || ((opCode != ProtocolOpCode.StatusResponse) && (opCode != ProtocolOpCode.InvokeResponse)))
            {
                Console.WriteLine($"Unexpected OpCode {opCode} in command response.");
                secureExchange.Close();
                return MatterCommandResult.Failed($"Unexpected OpCode {opCode} in command response.");
            }

            Newtonsoft.Json.Linq.JToken responseFields = null;
            StatusResponseResult status = (opCode == ProtocolOpCode.StatusResponse)
                ? StatusResponseResult.Parse(responsePayload)
                : StatusResponseResult.ParseInvokeResponse(responsePayload, out responseFields);
            if (!status.IsSuccess)
            {
                string diag = $"Command failed: {status.ImStatus}"
                            + (status.ClusterStatus.HasValue ? $", ClusterStatus=0x{status.ClusterStatus.Value:X4}" : string.Empty);
                Console.WriteLine(diag);
                secureExchange.Close();
                return MatterCommandResult.Failed(diag);
            }

            secureExchange.AcknowledgeMessageAsync(commandResponseMessageFrame.MessageCounter).GetAwaiter().GetResult();

            secureExchange.Close();

            return new MatterCommandResult(true, "success", responseFields?.ToString(Newtonsoft.Json.Formatting.None));
        }

        /// <summary>
        /// Reads an attribute of an endpoint and returns its value as decoded from TLV: a bool, long,
        /// ulong, float, double, string, byte[], or, for structures and lists, a JSON string; null when
        /// the node returned a null value. Throws when the read fails.
        /// </summary>
        public object ReadAttributeValue(Fabric fabric, ushort endpoint, uint clusterId, uint attributeId, bool fabricFiltered = true)
        {
            if (_secureSession == null)
            {
                throw new InvalidOperationException("Could not connect to Matter device!");
            }

            MessageExchange secureExchange = _secureSession.CreateExchange(fabric.RootNodeId, NodeId);

            MessageFrame attributeReadResponse = secureExchange.SendAndReceiveMessageAsync(BuildReadRequest(endpoint, clusterId, attributeId, fabricFiltered), 1, ProtocolOpCode.ReadRequest).GetAwaiter().GetResult();
            if (MessageFrame.IsError(attributeReadResponse) || (attributeReadResponse.MessagePayload.OpCode != ProtocolOpCode.ReportData) || (attributeReadResponse.MessagePayload.ApplicationPayload == null))
            {
                secureExchange.Close();
                throw new InvalidOperationException("Read Attribute failed.");
            }

            secureExchange.AcknowledgeMessageAsync(attributeReadResponse.MessageCounter).GetAwaiter().GetResult();
            secureExchange.Close();

            return ReadReportedValue(attributeReadResponse.MessagePayload.ApplicationPayload);
        }

        private static MatterTLV BuildReadRequest(ushort endpoint, uint clusterId, uint attributeId, bool fabricFiltered = false)
        {
            var payload = new MatterTLV();
            payload.AddStructure();             // ReadRequestIB
            payload.AddArray(0);                // AttributePathList (tag 0)
            payload.AddList();                  // AttributePathIB
            payload.AddUInt16(2, endpoint);     // EndpointId
            payload.AddUInt64(3, clusterId);    // ClusterId
            payload.AddUInt32(4, attributeId);  // AttributeId
            payload.EndContainer();             // AttributePathIB
            payload.EndContainer();             // AttributePathList
            payload.AddBool(3, fabricFiltered); // FabricFiltered
            payload.AddUInt8(255, 12);          // IM Revision
            payload.EndContainer();             // ReadRequestIB
            return payload;
        }

        /// <summary>
        /// Returns the data of the first AttributeReportIB of a ReportData payload, or throws with the
        /// status that the node reported instead.
        /// </summary>
        internal static object ReadReportedValue(MatterTLV report)
        {
            report.OpenStructure();
            while (!report.IsEndContainerNext())
            {
                int? tag = report.PeekTagNumber();
                if ((tag != 1) || (report.PeekElementType() != (byte)ElementType.Array))
                {
                    report.GetObject(tag);
                    continue;
                }

                report.OpenArray(1);    // AttributeReportIBs
                while (!report.IsEndContainerNext())
                {
                    report.OpenStructure(null); // AttributeReportIB
                    while (!report.IsEndContainerNext())
                    {
                        int? reportTag = report.PeekTagNumber();
                        if ((reportTag == 1) && (report.PeekElementType() == (byte)ElementType.Structure))
                        {
                            report.OpenStructure(1);    // AttributeDataIB
                            while (!report.IsEndContainerNext())
                            {
                                int? dataTag = report.PeekTagNumber();
                                if (dataTag == 2)
                                {
                                    byte elementType = report.PeekElementType();
                                    if ((elementType == (byte)ElementType.Structure) || (elementType == (byte)ElementType.Array) || (elementType == (byte)ElementType.List))
                                    {
                                        return MatterTlvJson.ReadElement(report, 2).ToString(Newtonsoft.Json.Formatting.None);
                                    }

                                    return report.GetObject(2);
                                }

                                report.GetObject(dataTag);  // DataVersion, AttributePathIB
                            }

                            report.CloseContainer();
                        }
                        else if ((reportTag == 0) && (report.PeekElementType() == (byte)ElementType.Structure))
                        {
                            // AttributeStatusIB: the node reports why it has no data
                            Newtonsoft.Json.Linq.JToken attributeStatus = MatterTlvJson.ReadElement(report, 0);
                            Newtonsoft.Json.Linq.JToken statusIB = attributeStatus["1"];
                            ImStatus status = (ImStatus)((ulong?)statusIB?["0"] ?? (ulong)ImStatus.Failure);
                            throw new InvalidOperationException($"Read Attribute failed: {status}");
                        }
                        else
                        {
                            report.GetObject(reportTag);
                        }
                    }

                    report.CloseContainer();
                }

                report.CloseContainer();
            }

            throw new InvalidOperationException("No attribute data returned.");
        }

        public string ReadAttribute(Fabric fabric, byte endpoint, string clusterName, uint attributeId)
        {
            // find our cluster ID
            ulong clusterId = MatterV13Clusters.IdToName.FirstOrDefault(x => x.Value.Equals(clusterName, StringComparison.OrdinalIgnoreCase)).Key;
            if (clusterId == 0)
            {
                return $"Cluster name '{clusterName}' not found.";
            }

            return ReadAttribute(fabric, (ushort)endpoint, (uint)clusterId, attributeId);
        }

        public string ReadAttribute(Fabric fabric, ushort endpoint, uint clusterId, uint attributeId)
        {
            if (_secureSession == null)
            {
                return "Could not connect to Matter device!";
            }

            MessageExchange secureExchange = _secureSession.CreateExchange(fabric.RootNodeId, NodeId);

            MessageFrame attributeReadResponse = secureExchange.SendAndReceiveMessageAsync(BuildReadRequest(endpoint, clusterId, attributeId), 1, ProtocolOpCode.ReadRequest).GetAwaiter().GetResult();
            if (MessageFrame.IsError(attributeReadResponse) || (attributeReadResponse.MessagePayload.OpCode != ProtocolOpCode.ReportData))
            {
                Console.WriteLine("Received error status in response to read attribute message!");
                secureExchange.Close();
                return "Read Attribute failed.";
            }

            secureExchange.AcknowledgeMessageAsync(attributeReadResponse.MessageCounter).GetAwaiter().GetResult();
            secureExchange.Close();

            object attributeValue = null;
            MatterTLV dataReport = attributeReadResponse.MessagePayload.ApplicationPayload;
            if (dataReport != null)
            {
                dataReport.OpenStructure();
                attributeValue = ReadDataReport(dataReport, false, false);
            }
            else
            {
                return "No payload returned.";
            }

            // The report carries an attribute status instead of data, or a null value.
            if (attributeValue == null)
            {
                return "No attribute data returned.";
            }

            return attributeValue.ToString();
        }

        public string WriteAttribute(Fabric fabric, byte endpoint, string clusterName, uint attributeId, object attribute)
        {
            // find our cluster ID
            ulong clusterId = MatterV13Clusters.IdToName.FirstOrDefault(x => x.Value.Equals(clusterName, StringComparison.OrdinalIgnoreCase)).Key;
            if (clusterId == 0)
            {
                return $"Cluster name '{clusterName}' not found.";
            }

            return WriteAttribute(fabric, (ushort)endpoint, (uint)clusterId, attributeId, attribute, null);
        }

        /// <summary>
        /// Writes an attribute of an endpoint, preceded by a Timed Request when <paramref name="timedRequestTimeoutMs"/> is given.
        /// </summary>
        public string WriteAttribute(Fabric fabric, ushort endpoint, uint clusterId, uint attributeId, object attribute, ushort? timedRequestTimeoutMs)
        {
            if (_secureSession == null)
            {
                return "Could not connect to Matter device!";
            }

            MessageExchange secureExchange = _secureSession.CreateExchange(fabric.RootNodeId, NodeId);

            if (timedRequestTimeoutMs.HasValue)
            {
                string denied = secureExchange.SendTimedRequestAsync(timedRequestTimeoutMs.Value).GetAwaiter().GetResult();
                if (denied != null)
                {
                    secureExchange.Close();
                    return denied;
                }
            }

            var payload = new MatterTLV();
            payload.AddStructure();
            payload.AddBool(0, false);              // SuppressResponse
            payload.AddBool(1, timedRequestTimeoutMs.HasValue); // TimedRequest
            payload.AddArray(2);                    // WriteRequests
            payload.AddStructure();                 // AttributeDataIB
            payload.AddList(1);                     // AttributePath list
            payload.AddUInt16(2, endpoint);         // Endpoint
            payload.AddUInt64(3, clusterId);        // Cluster
            payload.AddUInt32(4, attributeId);      // Attribute
            payload.EndContainer();                 // End AttributePath list
            payload.AddObject(2, attribute);        // Data
            payload.EndContainer();                 // End AttributeDataIB
            payload.EndContainer();                 // End WriteRequest
            payload.AddUInt8(255, 12);              // IM revision
            payload.EndContainer();
            MessageFrame attributeWriteResponse = secureExchange.SendAndReceiveMessageAsync(payload, 1, ProtocolOpCode.WriteRequest).GetAwaiter().GetResult();
            if (MessageFrame.IsError(attributeWriteResponse))
            {
                Console.WriteLine("Received error status in response to write attribute message!");
                secureExchange.Close();
                return "Write Attribute failed.";
            }

            secureExchange.AcknowledgeMessageAsync(attributeWriteResponse.MessageCounter).GetAwaiter().GetResult();
            secureExchange.Close();

            MatterTLV writeResponse = attributeWriteResponse.MessagePayload.ApplicationPayload;
            if (writeResponse != null)
            {
                Console.WriteLine("Attribute write response: 0x" + Convert.ToHexString(writeResponse.Serialize()));

                StatusResponseResult status = (attributeWriteResponse.MessagePayload.OpCode == ProtocolOpCode.WriteResponse)
                    ? StatusResponseResult.ParseWriteResponse(writeResponse)
                    : StatusResponseResult.Parse(writeResponse);
                if (!status.IsSuccess)
                {
                    return $"Write Attribute failed: {status.ImStatus}"
                         + (status.ClusterStatus.HasValue ? $", ClusterStatus=0x{status.ClusterStatus.Value:X4}" : string.Empty);
                }
            }

            return "success";
        }

        public async Task<string> FetchDescriptionsAsync(Fabric fabric)
        {
            MessageExchange secureExchange = null;

            try
            {
                if (_secureSession == null)
                {
                    return "session is null";
                }

                secureExchange = _secureSession.CreateExchange(fabric.RootNodeId, NodeId);

                // Request the DeviceTypeList Attribute from the Description Cluster.
                var readCluster = new MatterTLV();
                readCluster.AddStructure();
                readCluster.AddArray(tagNumber: 0);
                readCluster.AddList();
                readCluster.AddUInt32(tagNumber: 3, 0x1D); // ClusterId 0x1D - Description
                readCluster.AddUInt32(tagNumber: 4, 0x00); // Attribute 0x00 - DeviceTypeList
                readCluster.EndContainer();
                readCluster.EndContainer();
                readCluster.AddBool(tagNumber: 3, false);
                readCluster.AddUInt8(255, 12); // interactionModelRevision
                readCluster.EndContainer();
                MessageFrame deviceTypeListResponse = await secureExchange.SendAndReceiveMessageAsync(readCluster, 1, ProtocolOpCode.ReadRequest).ConfigureAwait(false);
                if (MessageFrame.IsError(deviceTypeListResponse))
                {
                    Console.WriteLine("Received error status in response to DeviceTypeList message, abandoning FetchDescriptions!");
                    return "Send Request DeviceTypeList Attribute failed!";
                }

                await secureExchange.AcknowledgeMessageAsync(deviceTypeListResponse.MessageCounter).ConfigureAwait(false);

                bool moreChunkedMessages = false;
                do
                {
                    MatterTLV deviceTypeList = deviceTypeListResponse.MessagePayload.ApplicationPayload;
                    deviceTypeList.OpenStructure();
                    ReadDataReport(deviceTypeList, false, true);

                    if (deviceTypeList.IsTagNext(3))
                    {
                        moreChunkedMessages = deviceTypeList.GetBoolean(3);
                    }

                    if (moreChunkedMessages)
                    {
                        deviceTypeListResponse = await secureExchange.WaitForNextMessageAsync().ConfigureAwait(false);
                        if (MessageFrame.IsError(deviceTypeListResponse))
                        {
                            Console.WriteLine("Received error status in response to DeviceTypeList chunked message, abandoning FetchDescriptions!");
                            return "Send RequestDeviceTypeList Attribute failed!";
                        }

                        await secureExchange.AcknowledgeMessageAsync(deviceTypeListResponse.MessageCounter).ConfigureAwait(false);
                    }
                }
                while (moreChunkedMessages);

                secureExchange.Close();
                secureExchange = _secureSession.CreateExchange(fabric.RootNodeId, NodeId);

                // Request the ServerList Attribute from the Description Cluster.
                readCluster = new MatterTLV();
                readCluster.AddStructure();
                readCluster.AddArray(tagNumber: 0);
                readCluster.AddList();
                readCluster.AddUInt32(tagNumber: 3, 0x1D); // ClusterId 0x1D - Description
                readCluster.AddUInt32(tagNumber: 4, 0x01); // Attribute 0x01 - ServerList
                readCluster.EndContainer();
                readCluster.EndContainer();
                readCluster.AddBool(tagNumber: 3, false);
                readCluster.AddUInt8(255, 12); // interactionModelRevision
                readCluster.EndContainer();
                MessageFrame serverListResponse = await secureExchange.SendAndReceiveMessageAsync(readCluster, 1, ProtocolOpCode.ReadRequest).ConfigureAwait(false);
                if (MessageFrame.IsError(serverListResponse))
                {
                    Console.WriteLine("Received error status in response to ServerList message, abandoning FetchDescriptions!");
                    return "Send Request ServerList Attribute failed!";
                }

                await secureExchange.AcknowledgeMessageAsync(serverListResponse.MessageCounter).ConfigureAwait(false);

                moreChunkedMessages = false;
                do
                {
                    MatterTLV serverList = serverListResponse.MessagePayload.ApplicationPayload;
                    serverList.OpenStructure();
                    ReadDataReport(serverList, true, true);

                    if (serverList.IsTagNext(3))
                    {
                        moreChunkedMessages = serverList.GetBoolean(3);
                    }

                    if (moreChunkedMessages)
                    {
                        serverListResponse = await secureExchange.WaitForNextMessageAsync().ConfigureAwait(false);
                        if (MessageFrame.IsError(serverListResponse))
                        {
                            Console.WriteLine("Received error status in response to ServerList chunked message, abandoning FetchDescriptions!");
                            return "Send Request ServerList Attribute failed!";
                        }
                    }

                    await secureExchange.AcknowledgeMessageAsync(serverListResponse.MessageCounter).ConfigureAwait(false);
                }
                while (moreChunkedMessages);

                secureExchange.Close();

                return "success";
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Failed to fetch descriptions from node {NodeId:X16}: {ex.Message}");

                if (secureExchange != null)
                {
                    secureExchange.Close();
                }

                return ex.Message;
            }
        }

        private object ReadDataReport(MatterTLV payload, bool isServerList, bool parseData)
        {
            object data;
            try
            {
                if (payload.IsTagNext(0))
                {
                    payload.GetObject(0); // status
                }

                if (payload.IsTagNext(1))
                {
                    payload.OpenArray(1); // attribute reports

                    uint endpointId = 0;
                    while (!payload.IsEndContainerNext())
                    {
                        payload.OpenStructure(); // attribute report

                        if (payload.IsTagNext(0))
                        {
                            payload.OpenStructure(0); // attribute paths

                            if (payload.IsTagNext(0))
                            {
                                payload.OpenList(0); // attribute path list

                                endpointId = GetEndpoint(payload);

                                payload.CloseContainer(); // attribute path list
                            }

                            if (payload.IsTagNext(1))
                            {
                                payload.GetObject(1); // attribute path wildcard flags
                            }

                            payload.CloseContainer(); // attribute paths
                        }

                        if (payload.IsTagNext(1))
                        {
                            payload.OpenStructure(1); // attribute data

                            ulong dataVersion = payload.GetUnsignedInt(0);

                            payload.OpenList(1); // attribute data list

                            endpointId = GetEndpoint(payload);

                            payload.CloseContainer(); // attribute data list

                            data = payload.GetObject(2);
                            if (parseData)
                            {
                                ParseData(isServerList, endpointId, data);
                            }
                            else
                            {
                                return data;
                            }

                            payload.CloseContainer(); // attribute data
                        }

                        payload.CloseContainer(); // attribute report
                    }

                    payload.CloseContainer(); // attribute reports
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error parsing descriptions: {ex.Message}");
            }

            return null;
        }

        private void ParseData(bool isServerList, uint endpointId, object data)
        {
            if (data is List<object> dataList)
            {
                foreach (var item in dataList)
                {
                    if (item is List<object> innerDataList)
                    {
                        foreach (var innerItem in innerDataList)
                        {
                            string dataName = $"{innerItem:X}";
                            if (isServerList)
                            {
                                if (MatterV13Clusters.IdToName.ContainsKey((ulong)innerItem))
                                {
                                    dataName = $"Supported Matter Cluster: {MatterV13Clusters.IdToName[(ulong)innerItem]}";
                                    if (!_supportedClusters.Contains(new KeyValuePair<uint, ulong>(endpointId, (ulong)innerItem)))
                                    {
                                        _supportedClusters.Add(new KeyValuePair<uint, ulong>(endpointId, (ulong)innerItem));
                                    }
                                }
                            }
                            else
                            {
                                if (MatterV13DeviceTypes.IdToName.ContainsKey((ulong)innerItem))
                                {
                                    dataName = $"Supported Matter Device Type: {MatterV13DeviceTypes.IdToName[(ulong)innerItem]}";
                                }
                            }

                            Console.WriteLine(dataName);
                        }
                    }
                    else
                    {
                        string dataName = $"{item:X}";
                        if (isServerList)
                        {
                            if (MatterV13Clusters.IdToName.ContainsKey((ulong)item))
                            {
                                dataName = $"Supported Matter Cluster: {MatterV13Clusters.IdToName[(ulong)item]}";
                                if (!_supportedClusters.Contains(new KeyValuePair<uint, ulong>(endpointId, (ulong)item)))
                                {
                                    _supportedClusters.Add(new KeyValuePair<uint, ulong>(endpointId, (ulong)item));
                                }
                            }
                        }
                        else
                        {
                            if (MatterV13DeviceTypes.IdToName.ContainsKey((ulong)item))
                            {
                                dataName = $"Supported Matter Device Type: {MatterV13DeviceTypes.IdToName[(ulong)item]}";
                            }
                        }

                        Console.WriteLine(dataName);
                    }
                }
            }
            else
            {
                string dataName = $"{data:X}";
                if (isServerList)
                {
                    if (MatterV13Clusters.IdToName.ContainsKey((ulong)data))
                    {
                        dataName = $"Supported Matter Cluster: {MatterV13Clusters.IdToName[(ulong)data]}";
                        if (!_supportedClusters.Contains(new KeyValuePair<uint, ulong>(endpointId, (ulong)data)))
                        {
                            _supportedClusters.Add(new KeyValuePair<uint, ulong>(endpointId, (ulong)data));
                        }
                    }
                }
                else
                {
                    if (MatterV13DeviceTypes.IdToName.ContainsKey((ulong)data))
                    {
                        dataName = $"Supported Matter Device Type: {MatterV13DeviceTypes.IdToName[(ulong)data]}";
                    }
                }

                Console.WriteLine($"  {dataName}");
            }
        }

        private uint GetEndpoint(MatterTLV payload)
        {
            uint endpointId = 0;

            while (!payload.IsEndContainerNext())
            {
                if (payload.IsTagNext(0))
                {
                    payload.GetObject(0);
                }

                if (payload.IsTagNext(1))
                {
                    ulong nodeId = payload.GetUnsignedInt(1);
                }

                if (payload.IsTagNext(2))
                {
                    endpointId = (uint)payload.GetUnsignedInt(2);
                }

                if (payload.IsTagNext(3))
                {
                    uint clusterId = (uint)payload.GetUnsignedInt(3);
                }

                if (payload.IsTagNext(4))
                {
                    uint attributeId = (uint)payload.GetUnsignedInt(4);
                }

                if (payload.IsTagNext(5))
                {
                    ushort listIndex = (ushort)payload.GetUnsignedInt(5);
                }

                if (payload.IsTagNext(6))
                {
                    uint wildcardPathFlags = (uint)payload.GetUnsignedInt(6);
                }
            }

            return endpointId;
        }
    }
}
