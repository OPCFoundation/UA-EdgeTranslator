namespace Opc.Ua.Edge.Translator.Tests.Integration
{
    using Opc.Ua;
    using Opc.Ua.Edge.Translator;
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections.Concurrent;
    using System.Linq;
    using System.Reflection;
    using System.Threading.Tasks;
    using Xunit;

    /// <summary>
    /// Assets onboarded from Thing Descriptions without <c>uav:mapToType</c> get the DataTypes
    /// of OPC 10100-1 section 6.3.8, Table 14, and driver values are stored in them.
    /// </summary>
    [Collection(WorkingDirectoryCollection.Name)]
    public sealed class WotTypeMappingIntegrationTests : IAsyncLifetime
    {
        private const BindingFlags _privateInstance = BindingFlags.NonPublic | BindingFlags.Instance;

        private OpcUaServerFixture _fixture;

        public Task InitializeAsync()
        {
            _fixture = new OpcUaServerFixture();
            return Task.CompletedTask;
        }

        public async Task DisposeAsync() => await _fixture.DisposeAsync().ConfigureAwait(false);

        [Fact]
        public async Task Scalar_and_array_properties_follow_table_14()
        {
            await OnboardAsync("types", """
                "properties": {
                  "flag": { "type": "boolean", "forms": [ { "href": "1", "op": [ "readproperty" ] } ] },
                  "level": { "type": "number", "forms": [ { "href": "2", "op": [ "readproperty" ] } ] },
                  "count": { "type": "integer", "forms": [ { "href": "3", "op": [ "readproperty" ] } ] },
                  "label": { "type": "string", "forms": [ { "href": "4", "op": [ "readproperty" ] } ] },
                  "record": { "type": "object", "forms": [ { "href": "5", "op": [ "readproperty" ] } ] },
                  "nothing": { "type": "null", "forms": [ { "href": "6", "op": [ "readproperty" ] } ] },
                  "untyped": { "forms": [ { "href": "7", "op": [ "readproperty" ] } ] },
                  "counts": { "type": "array", "maxItems": 2, "items": { "type": "integer" }, "forms": [ { "href": "8", "op": [ "readproperty" ] } ] },
                  "levels": { "type": "array", "items": { "type": "number" }, "forms": [ { "href": "9", "op": [ "readproperty" ] } ] },
                  "mapped": { "type": "integer", "uav:mapToType": "nsu=http://opcfoundation.org/UA/;i=9", "forms": [ { "href": "10", "op": [ "readproperty" ] } ] },
                  "unresolved": { "type": "integer", "uav:mapToType": "nsu=http://no-such-namespace/;i=9", "forms": [ { "href": "11", "op": [ "readproperty" ] } ] },
                  "malformed": { "type": "string", "uav:mapToType": "bogus", "forms": [ { "href": "12", "op": [ "readproperty" ] } ] },
                  "mappedItems": { "type": "array", "items": { "type": "integer" }, "uav:mapToType": "nsu=http://opcfoundation.org/UA/;i=9", "forms": [ { "href": "13", "op": [ "readproperty" ] } ] },
                  "unresolvedItems": { "type": "array", "items": { "type": "integer" }, "uav:mapToType": "nsu=http://no-such-namespace/;i=9", "forms": [ { "href": "14", "op": [ "readproperty" ] } ] }
                }
                """);


            AssertType("types:flag", DataTypeIds.Boolean);
            AssertType("types:level", DataTypeIds.Double);
            AssertType("types:count", DataTypeIds.Int64);
            AssertType("types:label", DataTypeIds.String);
            AssertType("types:record", DataTypeIds.BaseDataType);
            AssertType("types:nothing", DataTypeIds.BaseDataType);
            AssertType("types:untyped", DataTypeIds.BaseDataType);
            AssertType("types:counts", DataTypeIds.Int64, ValueRanks.OneDimension);
            AssertType("types:levels", DataTypeIds.Double, ValueRanks.OneDimension);

            // uav:mapToType selects another DataType; one that cannot be resolved does not.
            AssertType("types:mapped", DataTypeIds.UInt64);
            AssertType("types:unresolved", DataTypeIds.Int64);
            AssertType("types:malformed", DataTypeIds.String);
            AssertType("types:mappedItems", DataTypeIds.UInt64, ValueRanks.OneDimension);
            AssertType("types:unresolvedItems", DataTypeIds.Int64, ValueRanks.OneDimension);
        }

        [Fact]
        public async Task Unsigned_64_bit_values_above_the_Int64_range_are_kept_when_mapped_to_UInt64()
        {
            await OnboardAsync("unsigned", """
                "properties": {
                  "Pattern": { "type": "integer", "uav:mapToType": "nsu=http://opcfoundation.org/UA/;i=9", "forms": [ { "href": "1", "op": [ "readproperty" ] } ] },
                  "Patterns": { "type": "array", "items": { "type": "integer" }, "uav:mapToType": "nsu=http://opcfoundation.org/UA/;i=9", "forms": [ { "href": "2", "op": [ "readproperty" ] } ] },
                  "Default": { "type": "integer", "forms": [ { "href": "3", "op": [ "readproperty" ] } ] }
                }
                """);

            Update("unsigned:Pattern", 13835058055282163712UL, connected: true);
            Update("unsigned:Patterns", new[] { 1UL, ulong.MaxValue }, connected: true);
            Update("unsigned:Default", 7UL, connected: true);
            Update("unsigned:Default", 13835058055282163712UL, connected: true);

            AssertValue("unsigned:Pattern", 13835058055282163712UL, StatusCodes.Good);
            AssertValue("unsigned:Patterns", new[] { 1UL, ulong.MaxValue }, StatusCodes.Good);
            AssertValue("unsigned:Default", 7L, StatusCodes.BadTypeMismatch);
        }

        [Fact]
        public async Task Driver_values_are_stored_in_the_data_type_of_the_property()
        {
            await OnboardAsync("values", """
                "properties": {
                  "Counter": { "type": "integer", "forms": [ { "href": "1", "op": [ "readproperty" ] } ] },
                  "flag": { "type": "boolean", "forms": [ { "href": "2", "op": [ "readproperty" ] } ] },
                  "counts": { "type": "array", "items": { "type": "integer" }, "forms": [ { "href": "3", "op": [ "readproperty" ] } ] },
                  "record": { "type": "object", "forms": [ { "href": "4", "op": [ "readproperty" ] } ] }
                }
                """);

            Update("values:Counter", 1234f, connected: true);
            Update("values:flag", 1f, connected: true);
            Update("values:counts", new short[] { 1, 2 }, connected: true);
            Update("values:record", 1.5f, connected: true);

            AssertValue("values:Counter", 1234L, StatusCodes.Good);
            AssertValue("values:flag", true, StatusCodes.Good);
            AssertValue("values:counts", new long[] { 1, 2 }, StatusCodes.Good);
            AssertValue("values:record", 1.5f, StatusCodes.Good);
        }

        [Fact]
        public async Task A_value_that_does_not_fit_keeps_the_last_value_and_reports_a_type_mismatch()
        {
            await OnboardAsync("mismatch", """
                "properties": {
                  "Counter": { "type": "integer", "forms": [ { "href": "1", "op": [ "readproperty" ] } ] }
                }
                """);

            Update("mismatch:Counter", 5f, connected: true);
            Update("mismatch:Counter", "five", connected: true);
            AssertValue("mismatch:Counter", 5L, StatusCodes.BadTypeMismatch);

            Update("mismatch:Counter", "five", connected: false);
            AssertValue("mismatch:Counter", 5L, StatusCodes.BadDataUnavailable);

            Update("mismatch:Counter", 6f, connected: true);
            AssertValue("mismatch:Counter", 6L, StatusCodes.Good);
        }

        [Fact]
        public async Task Constant_properties_follow_table_14()
        {
            await OnboardAsync("constants", """
                "properties": {
                  "poles": { "type": "integer", "const": 5000000000 },
                  "ratio": { "type": "number", "const": 2 },
                  "enabled": { "type": "boolean", "const": true },
                  "maker": { "type": "string", "const": "Contoso" },
                  "ranges": { "type": "array", "items": { "type": "integer" }, "const": [ 1, 2, 3 ] },
                  "untyped": { "const": 7 },
                  "record": { "type": "object", "const": { "a": 1 } },
                  "wrong": { "type": "integer", "const": "seven" }
                }
                """);

            AssertConstant("poles", DataTypeIds.Int64, 5000000000L);
            AssertConstant("ratio", DataTypeIds.Double, 2d);
            AssertConstant("enabled", DataTypeIds.Boolean, true);
            AssertConstant("maker", DataTypeIds.String, "Contoso");
            AssertConstant("ranges", DataTypeIds.Int64, new long[] { 1, 2, 3 });
            AssertConstant("untyped", DataTypeIds.BaseDataType, 7L);
            Assert.Equal(DataTypeIds.String, Variable("constants:record").DataType);
            Assert.Equal(ValueRanks.OneDimension, Variable("constants:ranges").ValueRank);

            // A constant that does not match its type is left out; the rest of the asset is not.
            Assert.False(Variables().ContainsKey("constants:wrong"));
        }

        [Fact]
        public async Task Events_follow_table_14()
        {
            await OnboardAsync("events", """
                "properties": { "p": { "type": "integer", "forms": [ { "href": "1", "op": [ "readproperty" ] } ] } },
                "events": {
                  "tripped": { "data": { "type": "boolean" }, "forms": [ { "href": "2", "op": [ "subscribeevent" ] } ] },
                  "overload": { "data": { "type": "integer" }, "forms": [ { "href": "3", "op": [ "subscribeevent" ] } ] },
                  "ping": { "forms": [ { "href": "4", "op": [ "subscribeevent" ] } ] }
                }
                """);

            Assert.Equal(DataTypeIds.Boolean, Variable("events:tripped").DataType);
            Assert.Equal(DataTypeIds.Int64, Variable("events:overload").DataType);
            Assert.Equal(DataTypeIds.BaseDataType, Variable("events:ping").DataType);
        }

        private static async Task OnboardAsync(string name, string affordances)
        {
            await UANodeManager.Instance.ImportWoTFileAsync(name + ".jsonld", $$"""
                {
                  "@context": [ "https://www.w3.org/2022/wot/td/v1.1" ],
                  "id": "urn:{{name}}",
                  "securityDefinitions": { "nosec_sc": { "scheme": "nosec" } },
                  "security": [ "nosec_sc" ],
                  "@type": [ "Thing" ],
                  "name": "{{name}}",
                  "title": "{{name}}",
                  "base": "mock://127.0.0.1:1234/1",
                  {{affordances}}
                }
                """).ConfigureAwait(false);

            await StopPollingAsync(name).ConfigureAwait(false);
        }

        // The mock driver returns no value for a tag nobody wrote; without its tags the
        // background poll cannot overwrite the values a test stores.
        private static async Task StopPollingAsync(string name)
        {
            object tags = typeof(UANodeManager).GetField("_tags", _privateInstance).GetValue(UANodeManager.Instance);
            ((System.Collections.IDictionary)tags).Remove(name);
            await Task.Delay(200).ConfigureAwait(false);
        }

        private static ConcurrentDictionary<string, BaseDataVariableState> Variables() =>
            (ConcurrentDictionary<string, BaseDataVariableState>)typeof(UANodeManager).GetField("_uaVariables", _privateInstance).GetValue(UANodeManager.Instance);

        private static BaseDataVariableState Variable(string id)
        {
            ConcurrentDictionary<string, BaseDataVariableState> variables = Variables();
            Assert.True(variables.TryGetValue(id, out BaseDataVariableState variable), $"{id} not found among {string.Join(", ", variables.Keys)}");
            return variable;
        }

        private static void Update(string id, object value, bool connected) =>
            typeof(UANodeManager).GetMethod("UpdateUAServerVariable", _privateInstance)
                .Invoke(UANodeManager.Instance, [new AssetTag { Name = id }, value, connected]);

        private static void AssertType(string id, NodeId dataType, int? valueRank = null)
        {
            BaseDataVariableState variable = Variable(id);
            Assert.True(dataType == variable.DataType, $"{id}: {variable.DataType}");
            if (valueRank != null)
            {
                Assert.Equal(valueRank, variable.ValueRank);
            }
        }

        private static void AssertValue(string id, object expected, StatusCode status)
        {
            BaseDataVariableState variable = Variable(id);
            object actual = VariantConversion.ToClrValue(variable.Value);
            Assert.Equal(expected.GetType(), actual?.GetType());
            Assert.Equal(expected, actual);
            Assert.Equal(status, variable.StatusCode);
        }

        private static void AssertConstant(string name, NodeId dataType, object expected)
        {
            BaseDataVariableState variable = Variable("constants:" + name);
            Assert.Equal(dataType, variable.DataType);
            object actual = VariantConversion.ToClrValue(variable.Value);
            Assert.Equal(expected.GetType(), actual?.GetType());
            Assert.Equal(expected, actual);
        }
    }
}
