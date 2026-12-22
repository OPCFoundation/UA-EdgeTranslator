namespace Opc.Ua.Edge.Translator.Tests.WotCon
{
    using Opc.Ua.Edge.Translator.WotCon;
    using System.Linq;
    using System.Text;
    using System.Text.Json.Nodes;
    using Xunit;

    public sealed class WotImportNormalizerTests
    {
        private static JsonObject Normalize(string json) =>
            JsonNode.Parse(WotImportNormalizer.Normalize(Encoding.UTF8.GetBytes(json)))!.AsObject();

        [Fact]
        public void A_plain_thing_is_made_a_registry_thing_description_under_objects()
        {
            JsonObject td = Normalize("""
                {
                  "@context": ["https://www.w3.org/2022/wot/td/v1.1", { "uav": "http://opcfoundation.org/UA/PNEM/" }],
                  "@type": ["Thing"],
                  "id": "urn:pac",
                  "title": "pac",
                  "properties": {
                    "p": {
                      "uav:mapToNodeId": "s=x",
                      "uav:mapToType": "nsu=http://opcfoundation.org/UA/PNEM/;i=3005",
                      "uav:mapByFieldPath": "A",
                      "forms": [ { "href": "1" } ]
                    }
                  }
                }
                """);

            Assert.Equal(["Thing", "uav:object"], td["@type"]!.AsArray().Select(t => t!.GetValue<string>()));

            JsonObject prefixes = td["@context"]!.AsArray().OfType<JsonObject>().Single();
            Assert.Equal(WotImportNormalizer.BindingNamespace, prefixes["uav"]!.GetValue<string>());

            // Authored target mappings stay in force; a namespace-less NodeId is
            // qualified with the Thing's namespace, exactly as 1.02 resolved it.
            JsonObject p = td["properties"]!["p"]!.AsObject();
            Assert.Equal("nsu=urn:pac;s=x", p["uav:mapToNodeId"]!.GetValue<string>());
            Assert.Equal("nsu=http://opcfoundation.org/UA/PNEM/;i=3005", p["uav:mapToType"]!.GetValue<string>());
            Assert.Equal("A", p["uav:mapByFieldPath"]!.GetValue<string>());
            Assert.Null(p["uav:id"]);

            Assert.Equal(WotImportNormalizer.ObjectsFolder, td["uav:browsePathAnchor"]!.GetValue<string>());
            JsonObject link = Assert.Single(td["links"]!.AsArray().OfType<JsonObject>());
            Assert.Equal("uav:componentOf", link["rel"]!.GetValue<string>());
            Assert.Equal(WotImportNormalizer.ObjectsFolder, link["href"]!.GetValue<string>());
        }

        [Fact]
        public void A_rewritten_document_keeps_url_and_text_characters_unescaped()
        {
            string json = Encoding.UTF8.GetString(WotImportNormalizer.Normalize(Encoding.UTF8.GetBytes("""
                { "@context": "https://www.w3.org/2022/wot/td/v1.1", "@type": "Thing", "title": "Zähler <A&B>", "base": "modbus+tcp://10.0.0.5:502/1" }
                """)));

            Assert.Contains("\"base\": \"modbus+tcp://10.0.0.5:502/1\"", json, System.StringComparison.Ordinal);
            Assert.Contains("\"title\": \"Zähler <A&B>\"", json, System.StringComparison.Ordinal);
        }

        [Fact]
        public void A_scalar_context_and_type_are_widened()
        {
            JsonObject td = Normalize("""{ "@context": "https://www.w3.org/2022/wot/td/v1.1", "@type": "Thing", "title": "x" }""");

            Assert.Equal("https://www.w3.org/2022/wot/td/v1.1", td["@context"]![0]!.GetValue<string>());
            Assert.Equal(WotImportNormalizer.BindingNamespace, td["@context"]![1]!["uav"]!.GetValue<string>());
            Assert.Contains("uav:object", td["@type"]!.AsArray().Select(t => t!.GetValue<string>()));
        }

        [Fact]
        public void A_stated_anchor_is_kept_and_no_link_is_added()
        {
            JsonObject td = Normalize("""
                {
                  "@context": ["https://www.w3.org/2022/wot/td/v1.1", { "uav": "http://opcfoundation.org/UA/WoT-Binding/" }],
                  "@type": ["Thing", "uav:object"],
                  "uav:browsePathAnchor": "nsu=urn:plant;s=Line1",
                  "title": "x"
                }
                """);

            Assert.Equal("nsu=urn:plant;s=Line1", td["uav:browsePathAnchor"]!.GetValue<string>());
            Assert.Null(td["links"]);
        }

        [Fact]
        public void A_conforming_document_is_returned_byte_for_byte()
        {
            byte[] content = Encoding.UTF8.GetBytes("""
                {"@context":["https://www.w3.org/2022/wot/td/v1.1",{"uav":"http://opcfoundation.org/UA/WoT-Binding/"}],"@type":["Thing","uav:object"],"uav:browsePathAnchor":"nsu=http://opcfoundation.org/UA/;i=85","title":"x"}
                """);

            Assert.Same(content, WotImportNormalizer.Normalize(content));
        }

        [Fact]
        public void A_modbus_structure_is_mapped_to_its_structure_type_and_an_authored_type_is_kept()
        {
            // Regression: legacy onboarding maps a modv:structureDefinition to its DataType in memory only, so the
            // registry registered no structure types for a generated Modbus Thing and read its structures with
            // BadTypeMismatch.
            JsonObject td = Normalize("""
                {
                  "@context": "https://www.w3.org/2022/wot/td/v1.1",
                  "@type": "Thing",
                  "id": "urn:M251",
                  "name": "M251",
                  "properties": {
                    "Axes": {
                      "type": "array",
                      "forms": [ { "href": "0", "modv:structureDefinition": { "modv:typeName": "ST_Axis", "modv:fields": [] } } ]
                    },
                    "Authored": {
                      "type": "object",
                      "uav:mapToType": "nsu=urn:x;s=Other",
                      "forms": [ { "href": "16", "modv:structureDefinition": { "modv:typeName": "ST_Axis", "modv:fields": [] } } ]
                    },
                    "Plain": { "type": "number", "forms": [ { "href": "32" } ] }
                  }
                }
                """);

            JsonObject properties = td["properties"]!.AsObject();
            Assert.Equal("nsu=http://opcfoundation.org/UA/M251/;s=ST_AxisType", properties["Axes"]!["uav:mapToType"]!.GetValue<string>());
            Assert.Equal("nsu=urn:x;s=Other", properties["Authored"]!["uav:mapToType"]!.GetValue<string>());
            Assert.Null(properties["Plain"]!["uav:mapToType"]);
        }

        [Fact]
        public void An_opc_ua_structure_is_mapped_to_its_structure_type()
        {
            JsonObject td = Normalize("""
                {
                  "@context": "https://www.w3.org/2022/wot/td/v1.1",
                  "@type": "Thing",
                  "id": "urn:plc",
                  "name": "plc",
                  "properties": {
                    "Point": {
                      "type": "object",
                      "forms": [ { "href": "nsu=urn:plc;s=Point", "uav:structureDefinition": { "uav:typeName": "Point", "uav:fields": [] } } ]
                    }
                  }
                }
                """);

            Assert.Equal("nsu=http://opcfoundation.org/UA/plc/;s=PointType", td["properties"]!["Point"]!["uav:mapToType"]!.GetValue<string>());
        }

        [Fact]
        public void Thing_models_are_not_turned_into_objects()
        {
            JsonObject tm = Normalize("""{ "@context": "https://www.w3.org/2022/wot/td/v1.1", "@type": "tm:ThingModel", "title": "x" }""");

            Assert.DoesNotContain("uav:object", tm["@type"]!.ToJsonString());
        }

        [Fact]
        public void An_unmapped_property_is_mapped_to_its_own_variable()
        {
            JsonObject td = Normalize("""
                {
                  "@context": "https://www.w3.org/2022/wot/td/v1.1",
                  "@type": "Thing",
                  "id": "urn:pump",
                  "name": "pump",
                  "properties": {
                    "speed": { "type": "number", "forms": [ { "href": "1" } ] },
                    "mapped": { "type": "number", "uav:mapToNodeId": "nsu=urn:x;s=y", "forms": [ { "href": "2" } ] }
                  }
                }
                """);

            JsonObject speed = td["properties"]!["speed"]!.AsObject();
            Assert.Equal("nsu=urn:pump;s=pump.speed", speed["uav:id"]!.GetValue<string>());
            Assert.Equal("nsu=urn:pump;s=pump.speed", speed["uav:mapToNodeId"]!.GetValue<string>());

            // An authored, already-portable mapping is left exactly as written.
            JsonObject mapped = td["properties"]!["mapped"]!.AsObject();
            Assert.Equal("nsu=urn:x;s=y", mapped["uav:mapToNodeId"]!.GetValue<string>());
            Assert.Null(mapped["uav:id"]);
        }

        [Fact]
        public void An_authored_relative_id_is_qualified_before_it_is_mapped()
        {
            JsonObject td = Normalize("""
                {
                  "@context": "https://www.w3.org/2022/wot/td/v1.1",
                  "@type": "Thing",
                  "id": "urn:pump",
                  "name": "pump",
                  "properties": {
                    "speed": { "type": "number", "uav:id": "s=Speed", "forms": [ { "href": "1" } ] },
                    "flow": { "type": "number", "uav:id": "nsu=urn:other;s=Flow", "forms": [ { "href": "2" } ] }
                  }
                }
                """);

            // "s=Speed" would otherwise resolve in namespace 0.
            JsonObject speed = td["properties"]!["speed"]!.AsObject();
            Assert.Equal("nsu=urn:pump;s=Speed", speed["uav:id"]!.GetValue<string>());
            Assert.Equal("nsu=urn:pump;s=Speed", speed["uav:mapToNodeId"]!.GetValue<string>());

            // An already qualified id is kept as written.
            JsonObject flow = td["properties"]!["flow"]!.AsObject();
            Assert.Equal("nsu=urn:other;s=Flow", flow["uav:id"]!.GetValue<string>());
            Assert.Equal("nsu=urn:other;s=Flow", flow["uav:mapToNodeId"]!.GetValue<string>());
        }

        [Fact]
        public void Invalid_json_is_passed_through_for_the_registry_to_report()
        {
            byte[] content = Encoding.UTF8.GetBytes("not json");

            Assert.Same(content, WotImportNormalizer.Normalize(content));
        }

        [Fact]
        public void Null_mapping_terms_are_dropped_and_type_only_properties_feed_their_own_variable()
        {
            // As written by the Rockwell driver browse: absent terms are JSON null, and a
            // UDT names only its type. The registry rejects null terms as non-strings.
            JsonObject td = Normalize(
"""
                {
                  "@context": ["https://www.w3.org/2022/wot/td/v1.1"],
                  "@type": ["Thing"],
                  "id": "urn:plc",
                  "name": "plc",
                  "properties": {
                    "scalar": { "uav:mapToNodeId": null, "uav:mapToType": null, "uav:mapByFieldPath": null, "forms": [ { "href": "Cxn:1" } ] },
                    "udt": { "uav:mapToNodeId": null, "uav:mapToType": "nsu=http://opcfoundation.org/UA/plc/;s=UdtType", "uav:mapByFieldPath": null, "forms": [ { "href": "Local:2:O" } ] }
                  }
                }
                
"""
);

            JsonObject scalar = td["properties"]!["scalar"]!.AsObject();
            Assert.Equal("nsu=urn:plc;s=plc.scalar", scalar["uav:mapToNodeId"]!.GetValue<string>());
            Assert.False(scalar.ContainsKey("uav:mapToType"));
            Assert.False(scalar.ContainsKey("uav:mapByFieldPath"));

            JsonObject udt = td["properties"]!["udt"]!.AsObject();
            Assert.Equal("nsu=urn:plc;s=plc.udt", udt["uav:mapToNodeId"]!.GetValue<string>());
            Assert.Equal("nsu=http://opcfoundation.org/UA/plc/;s=UdtType", udt["uav:mapToType"]!.GetValue<string>());
            Assert.False(udt.ContainsKey("uav:mapByFieldPath"));
        }
    }
}
