namespace Opc.Ua.Edge.Translator.Tests.PubSub
{
    using Opc.Ua.Edge.Translator.PubSub;
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Text.Json;
    using Xunit;

    public sealed class PubSubEncoderTests
    {
        private static PubSubEncoder Create(PubSubSettings settings = null) =>
            new(PubSubTest.CreateContext(), settings ?? new PubSubSettings { PublisherName = "line1" });

        [Fact]
        public void A_data_message_has_the_format_of_ua_cloud_publisher()
        {
            PubSubEncoder encoder = Create();
            JsonElement message = PubSubTest.Json(encoder.EncodeDataHeader(7) + encoder.EncodeDataSet(3, PubSubTest.DataSet("pressure", new Variant(1.5))) + encoder.DataTrailer);

            Assert.Equal("7", message.GetProperty("MessageId").GetString());
            Assert.Equal("ua-data", message.GetProperty("MessageType").GetString());
            Assert.Equal("line1", message.GetProperty("PublisherId").GetString());
            JsonElement dataSet = message.GetProperty("Messages")[0];
            Assert.Equal(3, dataSet.GetProperty("DataSetWriterId").GetInt32());
            Assert.Equal(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), dataSet.GetProperty("Timestamp").GetDateTime());
            Assert.False(dataSet.TryGetProperty("Status", out _));
            Assert.Equal("""{"UaType":23,"Value":{"UaType":11,"Value":1.5}}""", dataSet.GetProperty("Payload").GetProperty("pressure").GetRawText());
        }

        [Fact]
        public void A_bad_status_is_part_of_the_message()
        {
            JsonElement dataSet = PubSubTest.Json(Create().EncodeDataSet(3, PubSubTest.DataSet("pressure", new Variant(1.5), StatusCodes.BadNoCommunication)));

            Assert.Equal(StatusCodes.BadNoCommunication, dataSet.GetProperty("Status").GetUInt32());
        }

        [Fact]
        public void An_event_has_no_timestamp_of_its_own()
        {
            JsonElement dataSet = PubSubTest.Json(Create().EncodeDataSet(3, PubSubTest.DataSet("Message", new Variant("hot"), isEvent: true)));

            Assert.False(dataSet.TryGetProperty("Timestamp", out _));
            Assert.Equal("hot", dataSet.GetProperty("Payload").GetProperty("Message").GetProperty("Value").GetProperty("Value").GetString());
        }

        [Fact]
        public void Reversible_encoding_keeps_the_plain_variant()
        {
            JsonElement dataSet = PubSubTest.Json(Create(new PubSubSettings { ReversibleEncoding = true }).EncodeDataSet(3, PubSubTest.DataSet("pressure", new Variant(1.5))));

            JsonElement value = dataSet.GetProperty("Payload").GetProperty("pressure");
            Assert.Equal(11, value.GetProperty("UaType").GetInt32());
            Assert.Equal(1.5, value.GetProperty("Value").GetDouble());
        }

        [Fact]
        public void The_header_can_be_left_out()
        {
            PubSubEncoder encoder = Create(new PubSubSettings { OmitHeader = true });
            string dataSet = encoder.EncodeDataSet(3, PubSubTest.DataSet("pressure", new Variant(1.5)));
            JsonElement message = PubSubTest.Json(encoder.EncodeDataHeader(7) + dataSet + "," + dataSet + encoder.DataTrailer);

            Assert.Equal(JsonValueKind.Array, message.ValueKind);
            Assert.Equal(2, message.GetArrayLength());
        }

        [Fact]
        public void Metadata_describes_the_field_and_repeats_its_id()
        {
            PubSubEncoder encoder = Create();
            PublishedDataSet dataSet = PubSubTest.DataSet("pressure", new Variant(1.5)) with
            {
                Fields = [new PublishedField("pressure", Variant.Null, DataTypeIds.Double, ValueRanks.Scalar, "in bar")]
            };

            JsonElement first = PubSubTest.Json(encoder.EncodeMetadata(1, 3, dataSet));
            JsonElement second = PubSubTest.Json(encoder.EncodeMetadata(2, 3, dataSet));

            Assert.Equal("ua-metadata", first.GetProperty("MessageType").GetString());
            Assert.Equal(3, first.GetProperty("DataSetWriterId").GetInt32());
            JsonElement metadata = first.GetProperty("MetaData");
            Assert.Equal(dataSet.Name, metadata.GetProperty("Name").GetString());
            JsonElement field = metadata.GetProperty("Fields")[0];
            Assert.Equal("pressure", field.GetProperty("Name").GetString());
            Assert.Equal(11, field.GetProperty("BuiltInType").GetInt32());
            Assert.Contains("in bar", field.GetProperty("Description").GetRawText(), StringComparison.Ordinal);
            Assert.Equal(
                field.GetProperty("DataSetFieldId").GetString(),
                second.GetProperty("MetaData").GetProperty("Fields")[0].GetProperty("DataSetFieldId").GetString());
        }

        [Fact]
        public void Cloud_events_carry_the_header_as_attributes_and_the_metadata_alone()
        {
            PubSubEncoder encoder = Create();
            IReadOnlyDictionary<string, string> attributes = encoder.CreateCloudEventAttributes(9, 3);
            JsonElement metadata = PubSubTest.Json(encoder.EncodeCloudEventMetadata(PubSubTest.DataSet("pressure", new Variant(1.5))));

            Assert.Equal("1.0", attributes["specversion"]);
            Assert.Equal("ua-metadata", attributes["type"]);
            Assert.Equal("9", attributes["id"]);
            Assert.Equal("line1", attributes["source"]);
            Assert.Equal("3", attributes["subject"]);
            Assert.Equal("application/json", attributes["datacontenttype"]);
            Assert.True(DateTime.TryParse(attributes["time"], out _));
            Assert.False(metadata.TryGetProperty("MessageType", out _));
            Assert.Single(metadata.GetProperty("Fields").EnumerateArray());
        }

        [Fact]
        public void Status_messages_announce_the_next_one()
        {
            JsonElement status = PubSubTest.Json(Create().EncodeStatus(1, TimeSpan.FromMinutes(1)));

            Assert.Equal("ua-status", status.GetProperty("MessageType").GetString());
            Assert.True(status.GetProperty("IsCyclic").GetBoolean());
            Assert.True(status.GetProperty("NextReportTime").GetDateTime() > status.GetProperty("Timestamp").GetDateTime());
        }

        [Theory]
        [InlineData("MQTT", "mqtt://broker.local:8883", true)]
        [InlineData("Kafka", "broker.local:9093", false)]
        [InlineData("NATS", "nats://broker.local:4222", false)]
        public void Connection_messages_describe_the_data_broker_and_all_writers(string protocol, string url, bool hasProfile)
        {
            PubSubSettings settings = PubSubSettings.Read(name => name switch
            {
                "PUBSUB_DATA_PROTOCOL" => protocol,
                "PUBSUB_DATA_BROKER_URL" => "broker.local",
                "PUBSUB_DATA_TOPIC" => "plant",
                _ => null
            });
            string text = Create(settings).EncodeConnection(1, new Dictionary<ushort, string> { [3] = "pressure", [4] = "speed" });
            JsonElement connection = PubSubTest.Json(text).GetProperty("Connection");

            Assert.Equal("ua-connection", PubSubTest.Json(text).GetProperty("MessageType").GetString());
            Assert.Contains($"\"{url}\"", connection.GetProperty("Address").GetRawText(), StringComparison.Ordinal);
            Assert.Equal(hasProfile, connection.TryGetProperty("TransportProfileUri", out JsonElement profile) && profile.GetString()?.Length > 0);
            JsonElement group = connection.GetProperty("WriterGroups")[0];
            Assert.Contains("\"plant\"", group.GetProperty("TransportSettings").GetRawText(), StringComparison.Ordinal);
            Assert.Equal(["pressure", "speed"], group.GetProperty("DataSetWriters").EnumerateArray().Select(w => w.GetProperty("Name").GetString()));
        }
    }
}
