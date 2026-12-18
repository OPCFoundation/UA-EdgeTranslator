namespace Opc.Ua.Edge.Translator.Tests
{
    using Matter.Core;
    using Newtonsoft.Json.Linq;
    using Opc.Ua;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using System;
    using System.Collections.Generic;
    using Xunit;
    using MatterNode = Matter.Core.Node;

    /// <summary>
    /// The terms, element paths and value conversions of the W3C WoT Binding Template for
    /// Matter, and the TLV encoding and Interaction Model responses that the driver relies on.
    /// </summary>
    public class MatterBindingTests
    {
        [Theory]
        [InlineData("1/6/attributes/0", 1, 6L, MatterElementKind.Attribute, 0L)]
        [InlineData("./0x0001/0x0006/commands/0x02", 1, 6L, MatterElementKind.Command, 2L)]
        [InlineData("/0/40/attributes/1", 0, 40L, MatterElementKind.Attribute, 1L)]
        [InlineData("matter://0123456789ABCDEF-00000000000000AB/1/0x0201/events/0", 1, 0x201L, MatterElementKind.Event, 0L)]
        [InlineData("65535/0xFFFFFFFF/attributes/4294967295", 65535, 0xFFFFFFFFL, MatterElementKind.Attribute, 0xFFFFFFFFL)]
        public void Element_paths_are_parsed_in_decimal_or_hexadecimal(string href, int endpoint, long cluster, MatterElementKind kind, long element)
        {
            Assert.True(MatterProtocolBinding.TryParseElementPath(href, out MatterElementPath path));

            Assert.Equal(new MatterElementPath((ushort)endpoint, (uint)cluster, kind, (uint)element), path);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("6")]
        [InlineData("1/6/attributes")]
        [InlineData("1/6/attributes/0/1")]
        [InlineData("1/6/attrs/0")]
        [InlineData("65536/6/attributes/0")]
        [InlineData("1/0x100000000/attributes/0")]
        [InlineData("1/0x/attributes/0")]
        [InlineData("1/-6/attributes/0")]
        [InlineData("1/ 6/attributes/0")]
        [InlineData("matter://0123456789ABCDEF-00000000000000AB")]
        public void Other_hrefs_are_not_element_paths(string href)
        {
            Assert.False(MatterProtocolBinding.TryParseElementPath(href, out MatterElementPath path));
            Assert.Null(path);
        }

        [Theory]
        [InlineData("matter://0123456789ABCDEF-00000000000000AB/")]
        [InlineData("matter://0123456789ABCDEF-00000000000000AB")]
        [InlineData("matter://0123456789abcdef-00000000000000ab/")]
        public void Node_uris_name_the_compressed_fabric_and_the_node(string uri)
        {
            Assert.True(MatterProtocolBinding.TryParseNodeUri(uri, out ulong fabric, out ulong node));

            Assert.Equal(0x0123456789ABCDEFUL, fabric);
            Assert.Equal(0xABUL, node);
            Assert.Equal("0123456789ABCDEF-00000000000000AB", MatterProtocolBinding.FormatInstanceName(fabric, node));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("matter://lamp/00/QR")]
        [InlineData("matter://0123-AB/")]
        [InlineData("matter://0123456789ABCDEF-00000000000000AB/1/6/attributes/0")]
        [InlineData("http://0123456789ABCDEF-00000000000000AB/")]
        public void Other_uris_are_not_node_uris(string uri)
        {
            Assert.False(MatterProtocolBinding.TryParseNodeUri(uri, out _, out _));
        }

        [Fact]
        public void A_form_of_the_binding_becomes_a_tag_with_its_terms()
        {
            JObject form = JObject.Parse(
                "{\"href\":\"1/0x0402/attributes/0\",\"matterv:type\":\"matterv:int16\",\"matterv:scale\":0.01,\"matterv:offset\":-1," +
                "\"matterv:pollingTime\":2000,\"matterv:fabricFiltered\":false,\"matterv:timedRequest\":5000}");
            MatterProtocolBinding.TryParseElementPath((string)form["href"], out MatterElementPath path);

            MatterAssetTag tag = MatterProtocolBinding.CreateTag(form, path);

            Assert.Same(path, tag.Path);
            Assert.Equal("1/0x0402/attributes/0", tag.Address);
            Assert.Equal("int16", tag.MatterType);
            Assert.Equal(0.01, tag.Scale);
            Assert.Equal(-1, tag.Offset);
            Assert.Equal(2000, tag.PollingInterval);
            Assert.False(tag.FabricFiltered);
            Assert.Equal((ushort)5000, tag.TimedRequestTimeoutMs);
        }

        [Fact]
        public void A_form_with_the_legacy_type_and_polling_time_keeps_working()
        {
            JObject form = JObject.Parse("{\"href\":\"1/6/attributes/0\",\"type\":\"xsd:boolean\",\"pollingTime\":500}");
            MatterProtocolBinding.TryParseElementPath((string)form["href"], out MatterElementPath path);

            MatterAssetTag tag = MatterProtocolBinding.CreateTag(form, path);

            Assert.Equal("bool", tag.MatterType);
            Assert.Equal("Boolean", tag.Type);
            Assert.Equal(500, tag.PollingInterval);
            Assert.True(tag.FabricFiltered);
            Assert.Null(tag.TimedRequestTimeoutMs);
            Assert.Equal(1.0, tag.Scale);
            Assert.Equal(0.0, tag.Offset);
        }

        [Theory]
        [InlineData("\"matterv:scale\":0")]
        [InlineData("\"matterv:timedRequest\":0")]
        [InlineData("\"matterv:timedRequest\":65536")]
        [InlineData("\"matterv:timedRequest\":\"5000\"")]
        public void Invalid_terms_are_rejected(string term)
        {
            JObject form = JObject.Parse("{\"href\":\"1/6/attributes/0\"," + term + "}");
            MatterProtocolBinding.TryParseElementPath((string)form["href"], out MatterElementPath path);

            Assert.Throws<ArgumentException>(() => MatterProtocolBinding.CreateTag(form, path));
        }

        [Fact]
        public void Values_are_encoded_as_the_matter_type_after_the_inverse_scaling()
        {
            Assert.Equal(2150L, MatterProtocolBinding.EncodeValue("matterv:int16", 21.5, 0.01));
            Assert.Equal(20.0, MatterProtocolBinding.EncodeValue("double", 20, 0.5, 10));
            Assert.Equal(1.5f, MatterProtocolBinding.EncodeValue("single", 1.5));
            Assert.Equal(255UL, MatterProtocolBinding.EncodeValue("uint8", 255));
            Assert.Equal(-128L, MatterProtocolBinding.EncodeValue("int8", -128));
            Assert.Equal(3UL, MatterProtocolBinding.EncodeValue("enum8", 3));
            Assert.Equal(0x8000UL, MatterProtocolBinding.EncodeValue("map16", 0x8000));
            Assert.Equal(42UL, MatterProtocolBinding.EncodeValue("uint16", new JValue(42)));
            Assert.Equal(ulong.MaxValue, MatterProtocolBinding.EncodeValue("uint64", (double)ulong.MaxValue));
            Assert.True((bool)MatterProtocolBinding.EncodeValue("bool", "true"));
            Assert.Equal("5", MatterProtocolBinding.EncodeValue("string", 5));
            Assert.Equal(new byte[] { 1, 2, 3 }, MatterProtocolBinding.EncodeValue("octstr", "AQID"));
            Assert.Null(MatterProtocolBinding.EncodeValue("uint8", null));
        }

        [Theory]
        [InlineData("uint8", 256)]
        [InlineData("uint8", -1)]
        [InlineData("int8", 128)]
        [InlineData("int8", -129)]
        [InlineData("uint16", 65536)]
        public void Values_out_of_the_range_of_the_type_are_rejected(string type, double value)
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => MatterProtocolBinding.EncodeValue(type, value));
        }

        [Theory]
        [InlineData("enum32")]
        [InlineData("int12")]
        [InlineData("map24")]
        [InlineData("text")]
        public void Unknown_types_are_rejected(string type)
        {
            Assert.Throws<ArgumentException>(() => MatterProtocolBinding.EncodeValue(type, 1));
        }

        [Theory]
        [InlineData("struct")]
        [InlineData("list")]
        public void Structures_and_lists_cannot_be_written(string type)
        {
            Assert.Throws<NotSupportedException>(() => MatterProtocolBinding.EncodeValue(type, "{}"));
        }

        [Fact]
        public void Decoded_values_are_scaled_and_octet_strings_become_base64()
        {
            Assert.Equal(21.5, (double)MatterProtocolBinding.DecodeValue("int16", 2150L, 0.01), 9);
            Assert.Equal(15.0, MatterProtocolBinding.DecodeValue("uint8", 10UL, 0.5, 10));
            Assert.Equal(7UL, MatterProtocolBinding.DecodeValue("uint8", 7UL));
            Assert.Equal("AQID", MatterProtocolBinding.DecodeValue("octstr", new byte[] { 1, 2, 3 }));
            Assert.True((bool)MatterProtocolBinding.DecodeValue("bool", 1UL));
            Assert.Null(MatterProtocolBinding.DecodeValue("uint8", null));
        }

        [Fact]
        public void A_command_form_gives_the_command_and_its_timed_request()
        {
            MethodState timed = Method(new GenericForm { Href = "1/0x0101/commands/0", AdditionalData = new() { [MatterProtocolBinding.TimedRequestTerm] = new JValue(3000) } });
            MethodState legacyTimed = Method(new GenericForm { Href = "./1/6/commands/2" }, new GenericForm { Type = TypeString.TimedCommand });
            MethodState untimed = Method(new GenericForm { Href = "1/6/commands/1" });
            MethodState legacy = Method(new GenericForm { Href = "6" }, new GenericForm { Type = TypeString.TimedCommand });
            MethodState attribute = Method(new GenericForm { Href = "1/6/attributes/0" });

            Assert.True(MatterControllerAsset.TryGetCommandForm(timed, out MatterElementPath path, out ushort? timeout));
            Assert.Equal(new MatterElementPath(1, 0x0101, MatterElementKind.Command, 0), path);
            Assert.Equal((ushort)3000, timeout);

            Assert.True(MatterControllerAsset.TryGetCommandForm(legacyTimed, out path, out timeout));
            Assert.Equal(2u, path.ElementId);
            Assert.Equal(MatterNode.DefaultTimedRequestTimeoutMs, timeout);

            Assert.True(MatterControllerAsset.TryGetCommandForm(untimed, out _, out timeout));
            Assert.Null(timeout);

            Assert.False(MatterControllerAsset.TryGetCommandForm(legacy, out _, out _));
            Assert.False(MatterControllerAsset.TryGetCommandForm(attribute, out _, out _));
            Assert.False(MatterControllerAsset.TryGetCommandForm(new MethodState(null), out _, out _));
        }

        [Fact]
        public void Utf8_strings_are_prefixed_with_their_length_in_octets()
        {
            byte[] encoded = new MatterTLV().AddUTF8String(1, "Grüße").Serialize();

            Assert.Equal(7, encoded[2]);
            Assert.Equal(3 + 7, encoded.Length);
            Assert.Equal("Grüße", new MatterTLV(encoded).GetUTF8String(1));
        }

        [Theory]
        [InlineData((byte)200, 200UL)]
        [InlineData((ushort)60000, 60000UL)]
        [InlineData(4000000000u, 4000000000UL)]
        [InlineData((short)-3, -3L)]
        [InlineData(-70000, -70000L)]
        [InlineData(true, true)]
        [InlineData(1.5f, 1.5f)]
        [InlineData(2.25, 2.25)]
        [InlineData("text", "text")]
        public void Boxed_values_are_encoded_as_their_tlv_type(object value, object decoded)
        {
            MatterTLV tlv = new MatterTLV(new MatterTLV().AddObject(3, value).Serialize());

            Assert.Equal(decoded, tlv.GetObject(3));
        }

        [Fact]
        public void Null_is_encoded_as_a_tlv_null()
        {
            byte[] encoded = new MatterTLV().AddObject(4, null).Serialize();

            Assert.Equal(new byte[] { 0x34, 4 }, encoded);
            Assert.Null(new MatterTLV(encoded).GetObject(4));
        }

        [Theory]
        [InlineData(5.0, 5UL)]
        [InlineData(-3.0, -3L)]
        [InlineData(1.5, 1.5)]
        public void Command_fields_given_as_doubles_are_encoded_as_integers_when_whole(double value, object decoded)
        {
            MatterTLV tlv = new();
            MessageExchange.AddNumber(tlv, 0, value);

            Assert.Equal(decoded, new MatterTLV(tlv.Serialize()).GetObject(0));
        }

        [Fact]
        public void Tlv_structures_are_decoded_to_json_keyed_by_context_tag()
        {
            MatterTLV tlv = new MatterTLV()
                .AddStructure()
                .AddUInt8(0, 5)
                .AddUTF8String(1, "x")
                .AddOctetString(2, [1, 2])
                .AddObject(3, null)
                .AddArray(4).AddUInt8(1).AddUInt8(2).EndContainer()
                .AddStructure(5).AddBool(0, true).EndContainer()
                .EndContainer();

            JToken json = MatterTlvJson.ReadElement(new MatterTLV(tlv.Serialize()), null);

            Assert.True(JToken.DeepEquals(JObject.Parse("{\"0\":5,\"1\":\"x\",\"2\":\"AQI=\",\"3\":null,\"4\":[1,2],\"5\":{\"0\":true}}"), json));
        }

        [Fact]
        public void An_invoke_response_with_a_response_command_gives_its_fields()
        {
            MatterTLV response = InvokeResponse(tlv => tlv
                .AddStructure(0)
                .AddList(0).AddUInt16(0, 1).AddUInt32(1, 0x0101).AddUInt32(2, 0x1C).EndContainer()
                .AddStructure(1).AddUInt8(0, 7).AddUTF8String(1, "ok").EndContainer()
                .EndContainer());

            StatusResponseResult status = StatusResponseResult.ParseInvokeResponse(response, out JToken fields);

            Assert.True(status.IsSuccess);
            Assert.True(JToken.DeepEquals(JObject.Parse("{\"0\":7,\"1\":\"ok\"}"), fields));
        }

        [Fact]
        public void An_invoke_response_with_a_status_gives_the_status_and_no_fields()
        {
            MatterTLV success = InvokeResponse(tlv => CommandStatus(tlv, 0x00, null));
            MatterTLV unsupported = InvokeResponse(tlv => CommandStatus(tlv, (byte)ImStatus.UnsupportedCommand, null));
            MatterTLV clusterFailure = InvokeResponse(tlv => CommandStatus(tlv, (byte)ImStatus.Failure, 0x02));

            Assert.True(StatusResponseResult.ParseInvokeResponse(success, out JToken fields).IsSuccess);
            Assert.Null(fields);

            Assert.Equal(ImStatus.UnsupportedCommand, StatusResponseResult.ParseInvokeResponse(unsupported, out _).ImStatus);

            StatusResponseResult failure = StatusResponseResult.ParseInvokeResponse(clusterFailure, out _);
            Assert.False(failure.IsSuccess);
            Assert.Equal((ushort)0x02, failure.ClusterStatus);
        }

        [Fact]
        public void A_write_response_gives_the_first_unsuccessful_attribute_status()
        {
            Assert.True(StatusResponseResult.ParseWriteResponse(WriteResponse(0x00)).IsSuccess);
            Assert.Equal(ImStatus.UnsupportedWrite, StatusResponseResult.ParseWriteResponse(WriteResponse(0x00, (byte)ImStatus.UnsupportedWrite)).ImStatus);
        }

        [Fact]
        public void A_report_gives_the_attribute_value()
        {
            Assert.Equal(-5L, MatterNode.ReadReportedValue(Report(tlv => tlv.AddInt16(2, -5))));
            Assert.Null(MatterNode.ReadReportedValue(Report(tlv => tlv.AddObject(2, null))));
            Assert.Equal("{\"0\":1,\"1\":\"a\"}", MatterNode.ReadReportedValue(Report(tlv => tlv.AddStructure(2).AddUInt8(0, 1).AddUTF8String(1, "a").EndContainer())));
        }

        [Fact]
        public void A_report_without_data_gives_the_reported_status()
        {
            MatterTLV statusReport = Tlv(new MatterTLV()
                .AddStructure()
                .AddArray(1)
                .AddStructure()
                .AddStructure(0)
                .AddList(0).AddUInt16(2, 1).AddUInt32(3, 6).AddUInt32(4, 0x99).EndContainer()
                .AddStructure(1).AddUInt8(0, (byte)ImStatus.UnsupportedAttribute).EndContainer()
                .EndContainer()
                .EndContainer()
                .EndContainer()
                .EndContainer());
            MatterTLV emptyReport = Tlv(new MatterTLV().AddStructure().AddUInt8(255, 12).EndContainer());

            Assert.Equal("Read Attribute failed: UnsupportedAttribute", Assert.Throws<InvalidOperationException>(() => MatterNode.ReadReportedValue(statusReport)).Message);
            Assert.Equal("No attribute data returned.", Assert.Throws<InvalidOperationException>(() => MatterNode.ReadReportedValue(emptyReport)).Message);
        }

        private static MethodState Method(params GenericForm[] forms) => new(null) { Handle = new List<GenericForm>(forms) };

        private static MatterTLV Tlv(MatterTLV written) => new(written.Serialize());

        private static MatterTLV InvokeResponse(Func<MatterTLV, MatterTLV> invokeResponseIB)
        {
            MatterTLV tlv = new MatterTLV().AddStructure().AddBool(0, false).AddArray(1).AddStructure();
            return Tlv(invokeResponseIB(tlv).EndContainer().EndContainer().AddUInt8(255, 12).EndContainer());
        }

        private static MatterTLV CommandStatus(MatterTLV tlv, byte status, ushort? clusterStatus)
        {
            tlv.AddStructure(1)
               .AddList(0).AddUInt16(0, 1).AddUInt32(1, 6).AddUInt32(2, 1).EndContainer()
               .AddStructure(1).AddUInt8(0, status);
            if (clusterStatus.HasValue)
            {
                tlv.AddUInt16(1, clusterStatus.Value);
            }

            return tlv.EndContainer().EndContainer();
        }

        private static MatterTLV WriteResponse(params byte[] statuses)
        {
            MatterTLV tlv = new MatterTLV().AddStructure().AddArray(0);
            foreach (byte status in statuses)
            {
                tlv.AddStructure()
                   .AddList(0).AddUInt16(2, 1).AddUInt32(3, 6).AddUInt32(4, 0x4003).EndContainer()
                   .AddStructure(1).AddUInt8(0, status).EndContainer()
                   .EndContainer();
            }

            return Tlv(tlv.EndContainer().AddUInt8(255, 12).EndContainer());
        }

        private static MatterTLV Report(Func<MatterTLV, MatterTLV> data)
        {
            MatterTLV tlv = new MatterTLV()
                .AddStructure()
                .AddArray(1)
                .AddStructure()
                .AddStructure(1)
                .AddUInt32(0, 1)
                .AddList(1).AddUInt16(2, 1).AddUInt32(3, 6).AddUInt32(4, 0).EndContainer();
            return Tlv(data(tlv).EndContainer().EndContainer().EndContainer().AddUInt8(255, 12).EndContainer());
        }
    }
}
