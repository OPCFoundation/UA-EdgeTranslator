namespace Opc.Ua.Edge.Translator.PubSub
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Security.Cryptography;
    using System.Text;
    using System.Text.Json;

    /// <summary>One value of a dataset.</summary>
    /// <param name="DataType">The declared DataType, or null to describe the value by its built-in type.</param>
    internal sealed record PublishedField(string Name, Variant Value, NodeId DataType = default, int ValueRank = ValueRanks.Scalar, string Description = null);

    /// <summary>
    /// What a message is made of: the value of one variable, or the fields of one event.
    /// </summary>
    /// <param name="AssetName">The asset the data belongs to, or null for the publisher's own diagnostics.</param>
    /// <param name="NodeId">The ExpandedNodeId, with namespace URI, of the node the data comes from.</param>
    /// <param name="ApplicationUri">The application the data comes from.</param>
    internal sealed record PublishedDataSet(
        string AssetName,
        string NodeId,
        string ApplicationUri,
        IReadOnlyList<PublishedField> Fields,
        StatusCode Status,
        DateTime Timestamp,
        bool IsEvent = false)
    {
        /// <summary>Identifies the dataset across applications.</summary>
        public string Name => $"{ApplicationUri};{NodeId}";
    }

    /// <summary>
    /// Encodes messages with the JSON mapping of OPC UA PubSub (OPC 10000-14, 7.2.5).
    /// </summary>
    internal sealed class PubSubEncoder
    {
        private const string MqttJsonTransportProfile = "http://opcfoundation.org/UA-Profile/Transport/pubsub-mqtt-json";

        private readonly IServiceMessageContext _context;
        private readonly PubSubSettings _settings;

        public PubSubEncoder(IServiceMessageContext context, PubSubSettings settings)
        {
            _context = context;
            _settings = settings;
        }

        /// <summary>The start of a data message, up to its first dataset message.</summary>
        public string EncodeDataHeader(ulong messageId) =>
            _settings.OmitHeader ? "[" : EncodeHeader(messageId, "ua-data").TrimEnd('}') + ",\"Messages\":[";

        /// <summary>What completes a data message.</summary>
        public string DataTrailer => _settings.OmitHeader ? "]" : "]}";

        public string EncodeDataSet(ushort writerId, PublishedDataSet dataSet)
        {
            using JsonEncoder encoder = CreateEncoder(_settings.ReversibleEncoding);
            encoder.WriteUInt16("DataSetWriterId", writerId);
            if (!dataSet.IsEvent)
            {
                encoder.WriteDateTime("Timestamp", dataSet.Timestamp);
                if (dataSet.Status != StatusCodes.Good)
                {
                    encoder.WriteUInt32("Status", dataSet.Status.Code);
                }
            }

            string message = encoder.CloseAndReturnText();

            using JsonEncoder payload = CreateEncoder(_settings.ReversibleEncoding);
            foreach (PublishedField field in dataSet.Fields)
            {
                // Consumers of UA Cloud Publisher's messages expect a DataValue in the compact encoding.
                payload.WriteVariant(field.Name, _settings.ReversibleEncoding
                    ? field.Value
                    : new Variant(new DataValue(field.Value, dataSet.Status, DateTimeUtc.MinValue, DateTimeUtc.MinValue)));
            }

            return message.TrimEnd('}') + ",\"Payload\":" + payload.CloseAndReturnText() + "}";
        }

        public string EncodeMetadata(ulong messageId, ushort writerId, PublishedDataSet dataSet)
        {
            using JsonEncoder encoder = CreateEncoder(_settings.ReversibleEncoding);
            WriteHeader(encoder, messageId, "ua-metadata");
            encoder.WriteUInt16("DataSetWriterId", writerId);
            encoder.WriteDateTime("Timestamp", DateTime.UtcNow);
            DataSetMetaDataType metadata = CreateMetadata(dataSet);
            encoder.WriteEncodeable("MetaData", metadata, metadata.TypeId);
            return encoder.CloseAndReturnText();
        }

        /// <summary>The metadata alone, as the data of a CloudEvent.</summary>
        public string EncodeCloudEventMetadata(PublishedDataSet dataSet)
        {
            using JsonEncoder encoder = CreateEncoder(reversible: false);
            DataSetMetaDataType metadata = CreateMetadata(dataSet);
            encoder.WriteEncodeable("MetaData", metadata, metadata.TypeId);
            using JsonDocument document = JsonDocument.Parse(encoder.CloseAndReturnText());
            return document.RootElement.GetProperty("MetaData").GetRawText();
        }

        public IReadOnlyDictionary<string, string> CreateCloudEventAttributes(ulong messageId, ushort writerId) =>
            new Dictionary<string, string>
            {
                ["specversion"] = "1.0",
                ["type"] = "ua-metadata",
                ["id"] = messageId.ToString(CultureInfo.InvariantCulture),
                ["source"] = _settings.PublisherName,
                ["subject"] = writerId.ToString(CultureInfo.InvariantCulture),
                ["time"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                ["datacontenttype"] = "application/json"
            };

        public string EncodeStatus(ulong messageId, TimeSpan interval)
        {
            using JsonEncoder encoder = CreateEncoder(_settings.ReversibleEncoding);
            WriteHeader(encoder, messageId, "ua-status");
            encoder.WriteDateTime("Timestamp", DateTime.UtcNow);
            encoder.WriteBoolean("IsCyclic", true);
            encoder.WriteEnumerated("Status", PubSubState.Operational);
            encoder.WriteDateTime("NextReportTime", DateTime.UtcNow + interval);
            return encoder.CloseAndReturnText();
        }

        /// <summary>Describes the connection and its dataset writers (OPC 10000-14, 7.2.5.5.6).</summary>
        public string EncodeConnection(ulong messageId, IReadOnlyDictionary<ushort, string> writers)
        {
            using JsonEncoder encoder = CreateEncoder(_settings.ReversibleEncoding);
            WriteHeader(encoder, messageId, "ua-connection");
            encoder.WriteDateTime("Timestamp", DateTime.UtcNow);
            PubSubConnectionDataType connection = CreateConnection(writers);
            encoder.WriteEncodeable("Connection", connection, connection.TypeId);
            return encoder.CloseAndReturnText();
        }

        private void WriteHeader(JsonEncoder encoder, ulong messageId, string messageType)
        {
            encoder.WriteString("MessageId", messageId.ToString(CultureInfo.InvariantCulture));
            encoder.WriteString("MessageType", messageType);
            encoder.WriteString("PublisherId", _settings.PublisherName);
        }

        private string EncodeHeader(ulong messageId, string messageType)
        {
            using JsonEncoder encoder = CreateEncoder(_settings.ReversibleEncoding);
            WriteHeader(encoder, messageId, messageType);
            return encoder.CloseAndReturnText();
        }

        private JsonEncoder CreateEncoder(bool reversible) =>
            new(new MemoryStream(), _context, reversible ? JsonEncoderOptions.Verbose : JsonEncoderOptions.Compact);

        private DataSetMetaDataType CreateMetadata(PublishedDataSet dataSet)
        {
            List<FieldMetaData> fields = dataSet.Fields.Select(field => new FieldMetaData
            {
                Name = field.Name,
                DataSetFieldId = new Uuid(CreateFieldId(dataSet.NodeId, field.Name)),
                BuiltInType = (byte)(field.Value.IsNull ? TypeInfo.GetBuiltInType(field.DataType) : field.Value.TypeInfo.BuiltInType),
                DataType = field.DataType.IsNull ? TypeInfo.GetDataTypeId(field.Value) : field.DataType,
                ValueRank = field.ValueRank,
                Description = string.IsNullOrEmpty(field.Description) ? LocalizedText.Null : new LocalizedText(field.Description)
            }).ToList();

            return new DataSetMetaDataType
            {
                Name = dataSet.Name,
                Description = LocalizedText.Null,
                Namespaces = fields.Select(f => _context.NamespaceUris.GetString(f.DataType.NamespaceIndex) ?? string.Empty).Distinct().ToList().ToArrayOf(),
                Fields = fields.ToArrayOf(),
                ConfigurationVersion = new ConfigurationVersionDataType { MajorVersion = 1, MinorVersion = 1 }
            };
        }

        // Repeated metadata must describe a field with the same ID.
        private static Guid CreateFieldId(string nodeId, string fieldName) =>
            new(SHA256.HashData(Encoding.UTF8.GetBytes($"{nodeId}\n{fieldName}")).AsSpan(0, 16));

        private PubSubConnectionDataType CreateConnection(IReadOnlyDictionary<ushort, string> writers)
        {
            BrokerOptions broker = _settings.Broker(PubSubPath.Data);
            string dataTopic = _settings.Topic(PubSubPath.Data);
            string scheme = broker.Scheme.Length > 0 ? broker.Scheme : broker.Protocol.ToString().ToLowerInvariant();
            JsonNetworkMessageContentMask networkMask = JsonNetworkMessageContentMask.DataSetMessageHeader;
            if (!_settings.OmitHeader)
            {
                networkMask |= JsonNetworkMessageContentMask.NetworkMessageHeader | JsonNetworkMessageContentMask.PublisherId;
            }

            var group = new WriterGroupDataType
            {
                Name = _settings.PublisherName,
                Enabled = true,
                WriterGroupId = 1,
                PublishingInterval = _settings.SendInterval.TotalMilliseconds,
                MessageSettings = new ExtensionObject(new JsonWriterGroupMessageDataType { NetworkMessageContentMask = (uint)networkMask }),
                TransportSettings = new ExtensionObject(new BrokerWriterGroupTransportDataType { QueueName = dataTopic }),
                DataSetWriters = writers.Select(writer => new DataSetWriterDataType
                {
                    Name = writer.Value,
                    Enabled = true,
                    DataSetWriterId = writer.Key,
                    DataSetName = writer.Value,
                    MessageSettings = new ExtensionObject(new JsonDataSetWriterMessageDataType
                    {
                        DataSetMessageContentMask = (uint)(JsonDataSetMessageContentMask.DataSetWriterId
                            | JsonDataSetMessageContentMask.Timestamp
                            | JsonDataSetMessageContentMask.Status)
                    }),
                    TransportSettings = new ExtensionObject(new BrokerDataSetWriterTransportDataType
                    {
                        QueueName = dataTopic,
                        MetaDataQueueName = _settings.Topic(PubSubPath.Metadata)
                    })
                }).ToList().ToArrayOf()
            };

            return new PubSubConnectionDataType
            {
                Name = _settings.PublisherName,
                Enabled = true,
                PublisherId = new Variant(_settings.PublisherName),

                // OPC UA defines a transport profile for MQTT only.
                TransportProfileUri = broker.Protocol == BrokerProtocol.MQTT ? MqttJsonTransportProfile : string.Empty,
                Address = new ExtensionObject(new NetworkAddressUrlDataType
                {
                    NetworkInterface = string.Empty,
                    Url = broker.Protocol == BrokerProtocol.Kafka
                        ? broker.BootstrapServers
                        : $"{scheme}://{broker.Host}:{broker.Port.ToString(CultureInfo.InvariantCulture)}"
                }),
                TransportSettings = new ExtensionObject(new BrokerConnectionTransportDataType()),
                WriterGroups = [group]
            };
        }
    }
}
