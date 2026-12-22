namespace Opc.Ua.Edge.Translator.Tests.Integration
{
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua;
    using Opc.Ua.Client;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Threading.Tasks;
    using Xunit;

    /// <summary>
    /// Structures and arrays of a remote OPC UA server: browsed as one property with a <c>uav:structureDefinition</c>
    /// instead of one property per field, read as an object with a member per field, and written by changing the
    /// fields a value names.
    /// </summary>
    public sealed partial class OPCUADriverTests
    {
        private static readonly DateTime s_stamp = new(2024, 5, 1, 12, 0, 0, DateTimeKind.Utc);

        // ---------------------------------------------------------------- structure browse

        [Fact]
        public async Task Browsing_keeps_a_structure_variable_together_with_its_nested_structures_enumerations_and_arrays()
        {
            OPCUAAsset asset = AssetWith(new StructureAddressSpace(_server.Session.MessageContext).Wrap(_server.Session));

            List<BrowsedNode> nodes = await asset.BrowseObjectsFolderAsync().ConfigureAwait(false);

            // the variables of the fields of a structure are no tags of their own; a union and a structure with a
            // field the driver cannot encode are browsed into as before
            Assert.Equal(
                ["Machine.Choice", "Machine.Choice.Member", "Machine.Labelled", "Machine.Offsets", "Machine.Point", "Machine.Points", "Machine.Samples"],
                nodes.Select(n => n.BrowsePath).OrderBy(p => p, StringComparer.Ordinal));
            Assert.All(nodes.Where(n => n.BrowsePath is "Machine.Choice" or "Machine.Labelled"), n =>
            {
                Assert.Null(n.StructureDefinition);
                Assert.Equal(TypeEnum.Object, n.WoTType);
            });

            BrowsedNode point = nodes.Single(n => n.BrowsePath == "Machine.Point");
            Assert.Equal(TypeEnum.Object, point.WoTType);
            Assert.Null(point.ItemsType);
            Assert.False(point.ReadOnly);

            UAStructureDefinition definition = point.StructureDefinition;
            Assert.NotNull(definition);
            Assert.Null(definition.Validate());
            Assert.Equal("Point", definition.TypeName);
            Assert.Equal(["X", "Y", "Label", "Stamp", "Mode", "Inner", "History"], definition.Fields.Select(f => f.Name));
            Assert.Equal(["Double", "Double", "String", "DateTime", "Enumeration", null, "Int32"], definition.Fields.Select(f => f.DataType));
            Assert.Equal([false, false, false, false, false, false, true], definition.Fields.Select(f => f.IsArray));

            UAStructureDefinition inner = definition.Fields[5].StructureDefinition;
            Assert.Equal("Inner", inner.TypeName);
            UAFieldDefinition count = Assert.Single(inner.Fields);
            Assert.Equal(("Count", "UInt16", "the number of items"), (count.Name, count.DataType, count.Description));
        }

        [Fact]
        public async Task Browsing_an_array_of_structures_or_numbers_gives_an_array_property_of_its_length()
        {
            OPCUAAsset asset = AssetWith(new StructureAddressSpace(_server.Session.MessageContext).Wrap(_server.Session));

            List<BrowsedNode> nodes = await asset.BrowseObjectsFolderAsync().ConfigureAwait(false);

            BrowsedNode points = nodes.Single(n => n.BrowsePath == "Machine.Points");
            Assert.Equal(TypeEnum.Array, points.WoTType);
            Assert.Equal(TypeEnum.Object, points.ItemsType);
            Assert.Equal(3, points.MaxItems);
            Assert.Same(nodes.Single(n => n.BrowsePath == "Machine.Point").StructureDefinition, points.StructureDefinition);

            BrowsedNode samples = nodes.Single(n => n.BrowsePath == "Machine.Samples");
            Assert.Equal(TypeEnum.Array, samples.WoTType);
            Assert.Equal(TypeEnum.Number, samples.ItemsType);
            Assert.Equal(TypeString.Float, samples.XsdType);
            Assert.Equal(4, samples.MaxItems);
            Assert.Null(samples.StructureDefinition);
        }

        [Fact]
        public void A_structure_form_has_no_value_type_and_its_tag_reads_the_whole_structure()
        {
            UAStructureDefinition definition = new()
            {
                TypeName = "Point",
                Fields = [new UAFieldDefinition { Name = "X", DataType = "Double" }]
            };
            UAForm form = new() { Href = "nsu=urn:plc;s=Point", Op = [Op.Readproperty], PollingTime = 1000, StructureDefinition = definition };

            JObject json = JObject.Parse(JsonConvert.SerializeObject(form));

            Assert.Null(json["type"]);
            Assert.Equal("Point", (string)json["uav:structureDefinition"]["uav:typeName"]);
            Assert.Equal(-1, (int)json["uav:structureDefinition"]["uav:fields"][0]["uav:valueRank"]);

            AssetTag tag = new OPCUAProtocolDriver().CreateTag(new ThingDescription(), json, "plc", 1, "Point", null, null);

            Assert.Equal(OPCUAAsset.StructureTagType, tag.Type);
            Assert.Equal("nsu=urn:plc;s=Point", tag.Address);
            Assert.True(UAStructureDefinition.FromForm(json).SameLayout(definition));
        }

        [Theory]
        [InlineData("""{"uav:typeName":"1Point","uav:fields":[{"uav:name":"X","uav:dataType":"Double"}]}""", "must start with a letter")]
        [InlineData("""{"uav:typeName":"Point","uav:fields":[]}""", "at least one field")]
        [InlineData("""{"uav:typeName":"Point","uav:fields":[{"uav:name":"X","uav:dataType":"Variant"}]}""", "not supported")]
        [InlineData("""{"uav:typeName":"Point","uav:fields":[{"uav:name":"X"}]}""", "Exactly one of")]
        [InlineData("""{"uav:typeName":"Point","uav:fields":[{"uav:name":"X","uav:dataType":"Double","uav:valueRank":2}]}""", "uav:valueRank")]
        [InlineData("""{"uav:typeName":"Point","uav:fields":[{"uav:name":"X","uav:dataType":"Double"},{"uav:name":"x","uav:dataType":"Float"}]}""", "more than one field")]
        [InlineData("""{"uav:typeName":"Point","uav:fields":[{"uav:name":"X","uav:structureDefinition":{"uav:typeName":"In","uav:fields":[]}}]}""", "Field X of Point")]
        public void An_invalid_structure_definition_is_reported(string definition, string problem)
        {
            UAStructureDefinition parsed = UAStructureDefinition.FromForm(JObject.Parse($$"""{"href":"s=x","uav:structureDefinition":{{definition}}}"""));

            Assert.Contains(problem, parsed.Validate(), StringComparison.Ordinal);
        }

        [Fact]
        public void A_form_without_a_readable_structure_definition_has_none()
        {
            Assert.Null(UAStructureDefinition.FromForm(JObject.Parse("""{"href":"s=x","type":"xsd:float"}""")));
            Assert.Null(UAStructureDefinition.FromForm("""{"uav:structureDefinition":{"uav:fields":"not a list"}}"""));
            Assert.Null(UAStructureDefinition.FromForm("not json"));
        }

        // ---------------------------------------------------------------- structure read and write

        [Fact]
        public async Task A_structure_is_read_as_one_member_per_field()
        {
            OPCUAAsset asset = AssetWith(new StructureAddressSpace(_server.Session.MessageContext).Wrap(_server.Session));

            Dictionary<string, object> point = Assert.IsType<Dictionary<string, object>>(
                await asset.ReadAsync(StructureTag(StructureAddressSpace.Point)).ConfigureAwait(false));

            Assert.Equal(1.5, point["X"]);
            Assert.Equal(-2.0, point["Y"]);
            Assert.Equal("home", point["Label"]);
            Assert.Equal(s_stamp, DateTime.Parse((string)point["Stamp"], CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal));
            Assert.Equal(1, point["Mode"]);
            Assert.Equal((ushort)7, Assert.IsAssignableFrom<IDictionary<string, object>>(point["Inner"])["Count"]);
            Assert.Equal(new object[] { 1, 2, 3 }, point["History"]);
        }

        [Fact]
        public async Task An_array_of_structures_is_read_as_an_array_of_objects()
        {
            OPCUAAsset asset = AssetWith(new StructureAddressSpace(_server.Session.MessageContext).Wrap(_server.Session));

            IDictionary<string, object>[] points = Assert.IsType<IDictionary<string, object>[]>(
                await asset.ReadAsync(StructureTag(StructureAddressSpace.Points)).ConfigureAwait(false));

            Assert.Equal([1.5, 10.0], points.Select(p => p["X"]));
            Assert.Equal(["home", "away"], points.Select(p => p["Label"]));
        }

        [Fact]
        public async Task A_structure_write_changes_the_fields_it_names_and_keeps_the_others()
        {
            StructureAddressSpace space = new(_server.Session.MessageContext);
            OPCUAAsset asset = AssetWith(space.Wrap(_server.Session));
            AssetTag tag = StructureTag(StructureAddressSpace.Point);

            await asset.WriteAsync(tag, """{"y": 9.5, "Inner": {"Count": 8}, "History": [4], "Stamp": "2025-01-02T03:04:05Z"}""").ConfigureAwait(false);

            WriteValue written = Assert.Single(space.Writes);
            Assert.Equal(StructureAddressSpace.Point, written.NodeId);
            Assert.True(written.Value.WrappedValue.TryGetValue(out ExtensionObject structure));
            Assert.Equal(StructureAddressSpace.PointEncoding, ExpandedNodeId.ToNodeId(structure.TypeId, _server.Session.NamespaceUris));

            Dictionary<string, object> point = Assert.IsType<Dictionary<string, object>>(await asset.ReadAsync(tag).ConfigureAwait(false));
            Assert.Equal(1.5, point["X"]);
            Assert.Equal(9.5, point["Y"]);
            Assert.Equal("home", point["Label"]);
            Assert.Equal(new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc), DateTime.Parse((string)point["Stamp"], CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal));
            Assert.Equal(1, point["Mode"]);
            Assert.Equal((ushort)8, Assert.IsAssignableFrom<IDictionary<string, object>>(point["Inner"])["Count"]);
            Assert.Equal(new object[] { 4 }, point["History"]);

            // a dictionary is a structure value as well
            await asset.WriteAsync(tag, new Dictionary<string, object> { ["Mode"] = 0 }).ConfigureAwait(false);
            Assert.Equal(0, Assert.IsType<Dictionary<string, object>>(await asset.ReadAsync(tag).ConfigureAwait(false))["Mode"]);
        }

        [Theory]
        [InlineData("""{"Z": 1}""", "has no field named Z")]
        [InlineData("""{"X": "fast"}""", "is not a valid Double")]
        [InlineData("""{"Inner": {"Size": 1}}""", "has no field named Size")]
        [InlineData("42", "expected a Point structure")]
        public async Task A_structure_write_that_does_not_fit_the_structure_is_rejected_and_writes_nothing(string value, string problem)
        {
            StructureAddressSpace space = new(_server.Session.MessageContext);
            OPCUAAsset asset = AssetWith(space.Wrap(_server.Session));

            ArgumentException ex = await Assert.ThrowsAsync<ArgumentException>(
                () => asset.WriteAsync(StructureTag(StructureAddressSpace.Point), value)).ConfigureAwait(false);

            Assert.Contains(problem, ex.Message, StringComparison.Ordinal);
            Assert.Empty(space.Writes);
        }

        [Fact]
        public async Task An_array_of_structures_is_written_element_by_element()
        {
            StructureAddressSpace space = new(_server.Session.MessageContext);
            OPCUAAsset asset = AssetWith(space.Wrap(_server.Session));
            AssetTag tag = StructureTag(StructureAddressSpace.Points, "Points");

            await asset.WriteAsync(tag, """
                [
                  { "X": 20 },
                  { "Label": "back" },
                  { "X": 30, "Y": 0, "Label": "new", "Stamp": "2024-01-01T00:00:00Z", "Mode": 0, "Inner": { "Count": 1 }, "History": [] }
                ]
                """).ConfigureAwait(false);

            IDictionary<string, object>[] points = Assert.IsType<IDictionary<string, object>[]>(await asset.ReadAsync(tag).ConfigureAwait(false));
            Assert.Equal([20.0, 10.0, 30.0], points.Select(p => p["X"]));
            Assert.Equal(["home", "back", "new"], points.Select(p => p["Label"]));

            // a new element has no current value to keep, so it names every field
            ArgumentException ex = await Assert.ThrowsAsync<ArgumentException>(
                () => asset.WriteAsync(tag, """[{}, {}, {}, { "X": 1 }]""")).ConfigureAwait(false);
            Assert.Contains("Points[3].Y", ex.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task A_structure_write_of_the_wrong_shape_is_rejected_and_writes_nothing()
        {
            StructureAddressSpace space = new(_server.Session.MessageContext);
            OPCUAAsset asset = AssetWith(space.Wrap(_server.Session));

            ArgumentException single = await Assert.ThrowsAsync<ArgumentException>(
                () => asset.WriteAsync(StructureTag(StructureAddressSpace.Points), """{"X": 1}""")).ConfigureAwait(false);
            ArgumentException array = await Assert.ThrowsAsync<ArgumentException>(
                () => asset.WriteAsync(StructureTag(StructureAddressSpace.Point), """[{"X": 1}]""")).ConfigureAwait(false);

            Assert.Contains("write a JSON array", single.Message, StringComparison.Ordinal);
            Assert.Contains("not an array", array.Message, StringComparison.Ordinal);
            Assert.Empty(space.Writes);
        }

        [Fact]
        public async Task A_number_array_is_read_and_written_as_an_array_of_the_tag_type()
        {
            StructureAddressSpace space = new(_server.Session.MessageContext);
            OPCUAAsset asset = AssetWith(space.Wrap(_server.Session));
            AssetTag tag = Tag(StructureAddressSpace.Samples, "Float");

            Assert.Equal(new[] { 1.5f, 2.5f }, await asset.ReadAsync(tag).ConfigureAwait(false));

            await asset.WriteAsync(tag, "[3, 4.5]").ConfigureAwait(false);
            Assert.Equal(new[] { 3f, 4.5f }, await asset.ReadAsync(tag).ConfigureAwait(false));

            await asset.WriteAsync(tag, new[] { 5, 6 }).ConfigureAwait(false);
            Assert.Equal(new[] { 5f, 6f }, await asset.ReadAsync(tag).ConfigureAwait(false));

            ArgumentException ex = await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(tag, "[1, \"x\"]")).ConfigureAwait(false);
            Assert.Contains("tag[1]", ex.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task An_sbyte_array_is_browsed_and_read_as_shorts_and_written_back_as_sbytes()
        {
            StructureAddressSpace space = new(_server.Session.MessageContext);
            OPCUAAsset asset = AssetWith(space.Wrap(_server.Session));

            // Byte is unsigned, so the negative values of an SByte array would overflow a Byte tag
            BrowsedNode offsets = (await asset.BrowseObjectsFolderAsync().ConfigureAwait(false)).Single(n => n.BrowsePath == "Machine.Offsets");
            Assert.Equal(TypeEnum.Array, offsets.WoTType);
            Assert.Equal(TypeEnum.Integer, offsets.ItemsType);
            Assert.Equal(TypeString.Short, offsets.XsdType);

            AssetTag tag = Tag(StructureAddressSpace.Offsets, "Short");
            Assert.Equal(new short[] { -29, 0, 127 }, await asset.ReadAsync(tag).ConfigureAwait(false));

            await asset.WriteAsync(tag, "[-128, 5, 100]").ConfigureAwait(false);
            Assert.Equal(new sbyte[] { -128, 5, 100 }, VariantConversion.ToClrValue(space.Writes.Last().Value.WrappedValue));
            Assert.Equal(new short[] { -128, 5, 100 }, await asset.ReadAsync(tag).ConfigureAwait(false));

            ArgumentException ex = await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(tag, "[1, 200]")).ConfigureAwait(false);
            Assert.Contains("tag[1]", ex.Message, StringComparison.Ordinal);
            Assert.Single(space.Writes);
        }

        // ---------------------------------------------------------------- structures of a real server

        [Fact]
        public async Task The_build_info_of_a_server_is_read_as_a_structure()
        {
            OPCUAAsset asset = AssetWith(_server.Session);

            Dictionary<string, object> buildInfo = Assert.IsType<Dictionary<string, object>>(
                await asset.ReadAsync(StructureTag(VariableIds.Server_ServerStatus_BuildInfo)).ConfigureAwait(false));

            Assert.Equal(["ProductUri", "ManufacturerName", "ProductName", "SoftwareVersion", "BuildNumber", "BuildDate"], buildInfo.Keys);
            Assert.False(string.IsNullOrEmpty((string)buildInfo["ProductUri"]));
            Assert.True(DateTime.TryParse((string)buildInfo["BuildDate"], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _));
        }

        [Fact]
        public async Task A_write_of_the_build_info_sends_its_binary_encoding_with_the_fields_it_does_not_name_unchanged()
        {
            WriteValue written = null;
            OPCUAAsset asset = AssetWith(OPCUAFakeSession.Wrap(_server.Session, (name, args) =>
            {
                if (name == "WriteAsync" && args.Length == 3 && args[1] is ArrayOf<WriteValue> nodes)
                {
                    written = nodes[0];
                    return new WriteResponse { ResponseHeader = new ResponseHeader(), Results = new ArrayOf<StatusCode>(new[] { (StatusCode)StatusCodes.Good }) };
                }

                return OPCUAFakeSession.PassThrough;
            }));
            AssetTag tag = StructureTag(VariableIds.Server_ServerStatus_BuildInfo);
            Dictionary<string, object> current = Assert.IsType<Dictionary<string, object>>(await asset.ReadAsync(tag).ConfigureAwait(false));

            await asset.WriteAsync(tag, """{"ProductName": "renamed"}""").ConfigureAwait(false);

            Assert.NotNull(written);
            Assert.True(written.Value.WrappedValue.TryGetValue(out ExtensionObject structure));
            Assert.Equal(ObjectIds.BuildInfo_Encoding_DefaultBinary, ExpandedNodeId.ToNodeId(structure.TypeId, _server.Session.NamespaceUris));
            Assert.True(structure.TryGetValue(out BuildInfo sent, _server.Session.MessageContext));
            Assert.Equal("renamed", sent.ProductName);
            Assert.Equal(current["ManufacturerName"], sent.ManufacturerName);
            Assert.Equal(current["SoftwareVersion"], sent.SoftwareVersion);
        }

        [Fact]
        public async Task A_structure_with_a_field_the_driver_cannot_encode_is_not_read_as_a_structure()
        {
            // ServerStatusDataType has a LocalizedText field
            OPCUAAsset asset = AssetWith(_server.Session);

            ArgumentException ex = await Assert.ThrowsAsync<ArgumentException>(
                () => asset.ReadAsync(StructureTag(VariableIds.Server_ServerStatus))).ConfigureAwait(false);

            Assert.Contains("does not have a structure DataType", ex.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task The_namespace_array_of_a_server_is_read_as_a_string_array()
        {
            OPCUAAsset asset = AssetWith(_server.Session);

            string[] namespaces = Assert.IsType<string[]>(await asset.ReadAsync(Tag(VariableIds.Server_NamespaceArray, "String")).ConfigureAwait(false));

            Assert.Equal(Namespaces.OpcUa, namespaces[0]);
        }

        // ---------------------------------------------------------------- structure helpers

        private static AssetTag StructureTag(NodeId nodeId, string name = "tag") => new() { Name = name, Address = nodeId.ToString(), Type = OPCUAAsset.StructureTagType };

        /// <summary>
        /// A machine below the Objects folder with a variable of a structure DataType (with a nested structure, an
        /// enumeration, a UtcTime and an array field), an array of that structure, an array of numbers, a union and a
        /// structure with a LocalizedText field. Its DataTypes publish their DataTypeDefinition, and it keeps the
        /// values written to it.
        /// </summary>
        private sealed class StructureAddressSpace
        {
            public static readonly NodeId Point = new("Machine.Point", 1);
            public static readonly NodeId Points = new("Machine.Points", 1);
            public static readonly NodeId Samples = new("Machine.Samples", 1);
            public static readonly NodeId Offsets = new("Machine.Offsets", 1);
            public static readonly NodeId PointEncoding = new("PointType.Binary", 1);

            private static readonly NodeId s_machine = new("Machine", 1);
            private static readonly NodeId s_pointX = new("Machine.Point.X", 1);
            private static readonly NodeId s_choice = new("Machine.Choice", 1);
            private static readonly NodeId s_choiceMember = new("Machine.Choice.Member", 1);
            private static readonly NodeId s_labelled = new("Machine.Labelled", 1);
            private static readonly NodeId s_pointType = new("PointType", 1);
            private static readonly NodeId s_innerType = new("InnerType", 1);
            private static readonly NodeId s_modeType = new("ModeEnum", 1);
            private static readonly NodeId s_choiceType = new("ChoiceType", 1);
            private static readonly NodeId s_labelledType = new("LabelledType", 1);

            private readonly Dictionary<NodeId, (NodeId DataType, int ValueRank, uint[] Dimensions)> _variables = new()
            {
                [Point] = (s_pointType, ValueRanks.Scalar, null),
                [s_pointX] = (DataTypeIds.Double, ValueRanks.Scalar, null),
                [Points] = (s_pointType, ValueRanks.OneDimension, [3]),
                [Samples] = (DataTypeIds.Float, ValueRanks.OneDimension, [4]),
                [Offsets] = (DataTypeIds.SByte, ValueRanks.OneDimension, [3]),
                [s_choice] = (s_choiceType, ValueRanks.Scalar, null),
                [s_choiceMember] = (DataTypeIds.Int32, ValueRanks.Scalar, null),
                [s_labelled] = (s_labelledType, ValueRanks.Scalar, null)
            };

            private static readonly Dictionary<NodeId, string> s_dataTypeNames = new()
            {
                [s_pointType] = "PointType",
                [s_innerType] = "InnerType",
                [s_modeType] = "ModeEnum",
                [s_choiceType] = "ChoiceType",
                [s_labelledType] = "LabelledType"
            };

            private readonly Dictionary<NodeId, Variant> _values = new();

            private readonly IServiceMessageContext _context;

            public StructureAddressSpace(IServiceMessageContext context)
            {
                _context = context;
                _values[Point] = Variant.From(PointValue(1.5, -2.0, "home", 1, 7, [1, 2, 3]));
                _values[Points] = new Variant(new ArrayOf<ExtensionObject>(new[] { PointValue(1.5, -2.0, "home", 1, 7, [1, 2, 3]), PointValue(10.0, 0.5, "away", 0, 2, []) }));
                _values[Samples] = new Variant(new ArrayOf<float>(new[] { 1.5f, 2.5f }));
                _values[Offsets] = new Variant(new ArrayOf<sbyte>(new sbyte[] { -29, 0, 127 }));
            }

            public List<WriteValue> Writes { get; } = new();

            public ISession Wrap(ISession session) => OPCUAFakeSession.Wrap(session, Handle);

            private object Handle(string name, object[] args)
            {
                if (name == "BrowseAsync" && args.Length == 5 && args[3] is ArrayOf<BrowseDescription> toBrowse)
                {
                    return Browse(toBrowse[0].NodeId);
                }

                if (name == "ReadAsync" && args.Length == 5 && args[3] is ArrayOf<ReadValueId> toRead)
                {
                    return new ReadResponse { ResponseHeader = new ResponseHeader(), Results = new ArrayOf<DataValue>(toRead.ToArray().Select(Read).ToArray()) };
                }

                if (name == "WriteAsync" && args.Length == 3 && args[1] is ArrayOf<WriteValue> toWrite)
                {
                    foreach (WriteValue write in toWrite.ToArray())
                    {
                        Writes.Add(write);
                        _values[write.NodeId] = write.Value.WrappedValue;
                    }

                    return new WriteResponse
                    {
                        ResponseHeader = new ResponseHeader(),
                        Results = new ArrayOf<StatusCode>(toWrite.ToArray().Select(_ => (StatusCode)StatusCodes.Good).ToArray())
                    };
                }

                return OPCUAFakeSession.PassThrough;
            }

            private ExtensionObject PointValue(double x, double y, string label, int mode, ushort count, int[] history)
            {
                using BinaryEncoder encoder = new(_context);
                encoder.WriteDouble(null, x);
                encoder.WriteDouble(null, y);
                encoder.WriteString(null, label);
                encoder.WriteDateTime(null, s_stamp);
                encoder.WriteInt32(null, mode);
                encoder.WriteUInt16(null, count);
                encoder.WriteInt32(null, history.Length);
                foreach (int entry in history)
                {
                    encoder.WriteInt32(null, entry);
                }

                return new ExtensionObject(new ExpandedNodeId(PointEncoding), new ByteString(encoder.CloseAndReturnBuffer()));
            }

            private static BrowseResponse Browse(NodeId nodeId)
            {
                ReferenceDescription[] references;
                if (nodeId == ObjectIds.ObjectsFolder)
                {
                    references = [Reference(s_machine, "Machine", NodeClass.Object)];
                }
                else if (nodeId == s_machine)
                {
                    references =
                    [
                        Reference(Point, "Point", NodeClass.Variable),
                        Reference(Points, "Points", NodeClass.Variable),
                        Reference(Samples, "Samples", NodeClass.Variable),
                        Reference(Offsets, "Offsets", NodeClass.Variable),
                        Reference(s_choice, "Choice", NodeClass.Variable),
                        Reference(s_labelled, "Labelled", NodeClass.Variable)
                    ];
                }
                else if (nodeId == Point)
                {
                    references = [Reference(s_pointX, "X", NodeClass.Variable)];
                }
                else if (nodeId == s_choice)
                {
                    references = [Reference(s_choiceMember, "Member", NodeClass.Variable)];
                }
                else
                {
                    references = [];
                }

                BrowseResult result = new() { StatusCode = (StatusCode)StatusCodes.Good, References = new ArrayOf<ReferenceDescription>(references) };
                return new BrowseResponse { ResponseHeader = new ResponseHeader(), Results = new ArrayOf<BrowseResult>(new[] { result }) };
            }

            private static ReferenceDescription Reference(NodeId nodeId, string name, NodeClass nodeClass)
            {
                return new ReferenceDescription
                {
                    NodeId = new ExpandedNodeId(nodeId),
                    BrowseName = new QualifiedName(name),
                    DisplayName = new LocalizedText(name),
                    NodeClass = nodeClass
                };
            }

            private DataValue Read(ReadValueId toRead)
            {
                NodeId nodeId = toRead.NodeId;
                if (_variables.TryGetValue(nodeId, out (NodeId DataType, int ValueRank, uint[] Dimensions) variable))
                {
                    return toRead.AttributeId switch
                    {
                        Attributes.DataType => new DataValue(Variant.From(variable.DataType)),
                        Attributes.ValueRank => new DataValue(Variant.From(variable.ValueRank)),
                        Attributes.AccessLevel => new DataValue(Variant.From((byte)(AccessLevels.CurrentRead | AccessLevels.CurrentWrite))),
                        Attributes.ArrayDimensions => (variable.Dimensions == null) ? new DataValue(Variant.Null) : new DataValue(new Variant(new ArrayOf<uint>(variable.Dimensions))),
                        Attributes.Value => _values.TryGetValue(nodeId, out Variant value) ? new DataValue(value) : new DataValue(Variant.Null),
                        _ => DataValue.FromStatusCode(StatusCodes.BadAttributeIdInvalid)
                    };
                }

                DataTypeDefinition definition = Definition(nodeId);
                if (definition == null)
                {
                    return DataValue.FromStatusCode(StatusCodes.BadNodeIdUnknown);
                }

                return toRead.AttributeId switch
                {
                    Attributes.BrowseName => new DataValue(Variant.From(new QualifiedName(s_dataTypeNames[nodeId], 1))),
                    Attributes.DataTypeDefinition => new DataValue(Variant.From(new ExtensionObject(definition))),
                    _ => DataValue.FromStatusCode(StatusCodes.BadAttributeIdInvalid)
                };
            }

            private static DataTypeDefinition Definition(NodeId dataTypeId)
            {
                if (dataTypeId == s_pointType)
                {
                    return Structure(
                        PointEncoding,
                        StructureType.Structure,
                        Field("X", DataTypeIds.Double),
                        Field("Y", DataTypeIds.Double),
                        Field("Label", DataTypeIds.String),
                        Field("Stamp", DataTypeIds.UtcTime),
                        Field("Mode", s_modeType),
                        Field("Inner", s_innerType),
                        Field("History", DataTypeIds.Int32, ValueRanks.OneDimension));
                }

                if (dataTypeId == s_innerType)
                {
                    StructureField count = Field("Count", DataTypeIds.UInt16);
                    count.Description = new LocalizedText("the number of items");
                    return Structure(new NodeId("InnerType.Binary", 1), StructureType.Structure, count);
                }

                if (dataTypeId == s_modeType)
                {
                    return new EnumDefinition
                    {
                        Fields = new ArrayOf<EnumField>(new[] { new EnumField { Name = "Off", Value = 0 }, new EnumField { Name = "On", Value = 1 } })
                    };
                }

                if (dataTypeId == s_choiceType)
                {
                    return Structure(new NodeId("ChoiceType.Binary", 1), StructureType.Union, Field("Member", DataTypeIds.Int32));
                }

                if (dataTypeId == s_labelledType)
                {
                    return Structure(new NodeId("LabelledType.Binary", 1), StructureType.Structure, Field("Text", DataTypeIds.LocalizedText));
                }

                return null;
            }

            private static StructureDefinition Structure(NodeId encodingId, StructureType structureType, params StructureField[] fields)
            {
                return new StructureDefinition
                {
                    DefaultEncodingId = encodingId,
                    BaseDataType = DataTypeIds.Structure,
                    StructureType = structureType,
                    Fields = new ArrayOf<StructureField>(fields)
                };
            }

            private static StructureField Field(string name, NodeId dataType, int valueRank = ValueRanks.Scalar)
            {
                return new StructureField { Name = name, DataType = dataType, ValueRank = valueRank };
            }
        }
    }
}
