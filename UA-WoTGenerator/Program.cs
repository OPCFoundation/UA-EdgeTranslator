namespace Opc.Ua.Edge.Translator.Tools
{
#if AML_ENGINE
    using Aml.Engine.CAEX;
#endif
    using Newtonsoft.Json;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Opc.Ua.Export;
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Text.RegularExpressions;
    using System.Xml;
    using System.Xml.Serialization;
    using UAWoTGenerator.TwinCAT;
    using Property = Models.Property;

    internal class Program
    {
        static void Main()
        {
            SiemensTIAImporter.Register();

            foreach (string filename in Directory.GetFiles(Directory.GetCurrentDirectory()))
            {
                if (filename.ToLower().EndsWith(".nodeset2.xml"))
                {
                    ImportNodeset2Xml(filename);
                }

#if AML_ENGINE
                if (filename.ToLower().EndsWith(".aml"))
                {
                    ImportAutomationML(filename);
                }
#endif

                if (filename.ToLower().EndsWith(".aas.json"))
                {
                    ImportAASAID(filename);
                }

                if (filename.ToLower().EndsWith(".tmc"))
                {
                    ImportTwinCAT(filename);
                }

                // A GX Works3 label export is a .csv or a Unicode .txt; other .csv files are Rockwell or Modbus.
                if (filename.ToLower().EndsWith(".csv") || filename.ToLower().EndsWith(".txt"))
                {
                    if (!ImportGxWorks3Labels(filename) && filename.ToLower().EndsWith(".csv"))
                    {
                        ImportCSVFromRockwell(filename);
                        ImportCSVFromAzureForModbus(filename);
                    }
                }

                // TIA Portal project files (V15.1 uses ap15_1, V16..V21 use ap16..ap21).
                string lower = filename.ToLower();
                if (lower.EndsWith(".ap21") || lower.EndsWith(".ap20") ||
                    lower.EndsWith(".ap19") || lower.EndsWith(".ap18") ||
                    lower.EndsWith(".ap17") || lower.EndsWith(".ap16") ||
                    lower.EndsWith(".ap15_1"))
                {
                    SiemensTIAImporter.Import(filename);
                }

                // Schneider Electric Control Expert exchange files, Machine Expert PLCopen XML exports and Machine Expert - Basic projects.
                if (lower.EndsWith(".xsy") || lower.EndsWith(".xef") || lower.EndsWith(".zef") || lower.EndsWith(".smbp") ||
                    (lower.EndsWith(".xml") && !lower.EndsWith(".nodeset2.xml")))
                {
                    ImportSchneider(filename);
                }

                if (lower.EndsWith(".stu") || lower.EndsWith(".sta") || lower.EndsWith(".project"))
                {
                    Console.WriteLine($"Schneider Electric: {Path.GetFileName(filename)} is a binary project; export it from Control Expert (File, Export Project as .XEF/.ZEF, or Export of the variables as .XSY) or Machine Expert (Project, Export PLCopenXML) instead.");
                }
            }
        }

        /// <summary>Imports a Schneider Electric Control Expert, Machine Expert or Machine Expert - Basic export; other XML files are ignored.</summary>
        private static void ImportSchneider(string filename)
        {
            SchneiderImporter.Result result = SchneiderImporter.Import(filename);
            if (result == null)
            {
                return;
            }

            string tool;
            switch (result.Tool)
            {
                case SchneiderTool.ControlExpert:
                    tool = "Control Expert";
                    break;
                case SchneiderTool.MachineExpertBasic:
                    tool = "Machine Expert - Basic";
                    break;
                default:
                    tool = "Machine Expert";
                    break;
            }

            foreach (string skipped in result.Skipped)
            {
                Console.WriteLine($"Schneider {tool}: skipped {skipped}");
            }

            Console.WriteLine(result.Tool == SchneiderTool.MachineExpertBasic
                ? $"Schneider {tool}: {result.ThingModel.Properties.Count} properties, {result.Skipped.Count} objects skipped, {result.Unnamed} memory objects without a symbol ignored."
                : $"Schneider {tool}: {result.ThingModel.Properties.Count} properties, {result.Skipped.Count} variables skipped, {result.Unlocated} unlocated variables ignored.");

            if (result.ThingModel.Properties.Count > 0)
            {
                File.WriteAllText(
                    Path.Combine(Directory.GetCurrentDirectory(), Path.GetFileNameWithoutExtension(filename) + ".tm.jsonld"),
                    SchneiderImporter.Serialize(result));
            }
        }

        private static void ImportCSVFromAzureForModbus(string filename)
        {
            IEnumerable<string> content = File.ReadLines(filename);

            string tdName = Path.GetFileNameWithoutExtension(filename).Replace(" ", "_");

            ThingDescription td = new ThingDescription()
            {
                Context = new string[1] { "https://www.w3.org/2022/wot/td/v1.1" },
                Id = "urn:" + tdName,
                SecurityDefinitions = new SecurityDefinitions() { NosecSc = new NosecSc() { Scheme = "nosec" } },
                Security = new string[1] { "nosec_sc" },
                Type = new string[1] { "tm:ThingModel" },
                Name = "{{name}}",
                Base = "modbus+tcp://{{address}}:{{port}}",
                Title = tdName,
                Properties = new Dictionary<string, Property>(),
                Actions = new Dictionary<string, TDAction>()
            };

            foreach (string line in content)
            {
                string[] tokens = line.Split(';');

                if ((tokens.Length > 18) && tokens[0].Contains("Points List"))
                {
                    // skip header row
                    continue;
                }

                if (tokens.Length > 18)
                {
                    string propertName = tokens[4].Replace(" ", "_");

                    ModbusForm form = new ModbusForm()
                    {
                        Href = tokens[12],
                        Op = new Op[2] { Op.Readproperty, Op.Observeproperty },
                        PollingTime = 1000,
                        ModbusEntity = tokens[10].Contains("Holding Register") ? ModbusEntity.HoldingRegister : throw new NotSupportedException(),
                    };

                    if (tokens[14] == "FLOAT")
                    {
                        form.ModbusType = TypeString.Float;
                        form.Href += "?quantity=2";
                    }
                    else if (tokens[14] == "INT16")
                    {
                        form.ModbusType = TypeString.Integer;
                        form.Href += "?quantity=1";
                    }
                    else if (tokens[14] == "INT32")
                    {
                        form.ModbusType = TypeString.Integer;
                        form.Href += "?quantity=2";
                    }
                    else if (tokens[14] == "BOOL")
                    {
                        form.ModbusType = TypeString.Boolean;
                        form.Href += "?quantity=1";
                    }

                    Property property = new Property()
                    {
                        ReadOnly = true,
                        Observable = true,
                        Forms = new object[1] { form }
                    };

                    if (!td.Properties.ContainsKey(propertName))
                    {
                        td.Properties.Add(propertName, property);
                    }
                }
            }

            if (td.Properties.Count > 0)
            {
                File.WriteAllText(Path.Combine(Directory.GetCurrentDirectory(), tdName + ".tm.jsonld"), JsonConvert.SerializeObject(td, Newtonsoft.Json.Formatting.Indented));
            }
        }

        /// <summary>Imports a GX Works3 global label export; false when the file is not one.</summary>
        private static bool ImportGxWorks3Labels(string filename)
        {
            GxWorks3LabelImporter.Result result = GxWorks3LabelImporter.Import(filename);
            if (result == null)
            {
                return false;
            }

            foreach (string skipped in result.Skipped)
            {
                Console.WriteLine("GX Works3 labels: skipped " + skipped);
            }

            Console.WriteLine($"GX Works3 labels: {result.ThingModel.Properties.Count} properties, {result.Skipped.Count} labels skipped; mcv:series is {McSettings.SeriesName(result.Series)}, change it for another series.");

            if (result.ThingModel.Properties.Count > 0)
            {
                File.WriteAllText(
                    Path.Combine(Directory.GetCurrentDirectory(), Path.GetFileNameWithoutExtension(filename) + ".tm.jsonld"),
                    GxWorks3LabelImporter.Serialize(result));
            }

            return true;
        }

        private static void ImportCSVFromRockwell(string filename)
        {
            RockwellCsvImporter.Result result = RockwellCsvImporter.Import(filename);

            foreach (string skipped in result.Skipped)
            {
                Console.WriteLine("Rockwell CSV: skipped " + skipped);
            }

            Console.WriteLine($"Rockwell CSV: {result.ThingModel.Properties.Count} properties, {result.Skipped.Count} tags skipped.");

            if (result.ThingModel.Properties.Count > 0)
            {
                File.WriteAllText(
                    Path.Combine(Directory.GetCurrentDirectory(), Path.GetFileNameWithoutExtension(filename) + ".tm.jsonld"),
                    RockwellCsvImporter.Serialize(result.ThingModel));
            }
        }

        private static void ImportTwinCAT(string filename)
        {
            XmlSerializer serializer = new XmlSerializer(typeof(TwinCAT));
            TwinCAT twinCAT = null;
            using (XmlReader reader = XmlReader.Create(filename))
            {
                twinCAT = serializer.Deserialize(reader) as TwinCAT;
            }

            ThingDescription td = new ThingDescription()
            {
                Context = new object[2] { "https://www.w3.org/2022/wot/td/v1.1", new Dictionary<string, string> { { AdsForm.Prefix, AdsForm.BindingNamespace } } },
                Id = "urn:" + Path.GetFileNameWithoutExtension(filename),
                SecurityDefinitions = new SecurityDefinitions() { NosecSc = new NosecSc() { Scheme = "nosec" } },
                Security = new string[1] { "nosec_sc" },
                Type = new string[1] { "tm:ThingModel" },
                Name = "{{name}}",
                // W3C WoT ADS binding: the PLC host, its AMS Net ID (usually address.1.1) and the AMS port of the PLC runtime (851)
                Base = "ads://{{address}}/{{amsNetId}}:{{amsPort}}/",
                Title = twinCAT.Modules.Module.Name,
                Properties = new Dictionary<string, Property>(),
                Actions = new Dictionary<string, TDAction>()
            };

            Dictionary<string, AdsDataTypeInfo> dataTypes = AdsDataTypeInfo.ByName(DataTypesOf(twinCAT));

            foreach (Symbol symbol in twinCAT.Modules.Module.DataAreas.DataArea.Symbol)
            {
                string propertyName = symbol.Name;
                long byteSize = symbol.BitSize / 8;

                // an array carries its element type as BaseType and its dimensions as ArrayInfo
                List<string> skipped = new List<string>();
                Property property = null;
                bool mapped = (symbol.BitSize % 8 == 0)
                    && AdsTypeMapping.TryCreateProperty(propertyName, TypeNameOf(symbol.BaseType?.Text, symbol.ArrayInfo), byteSize, dataTypes, td.Name, out property, skipped);

                if (!mapped)
                {
                    Console.WriteLine($"Skipping TwinCAT symbol '{symbol.Name}' of type '{symbol.BaseType?.Text}': not an elementary type, structure or one-dimensional array the Beckhoff driver can read.");
                    continue;
                }

                foreach (string member in skipped)
                {
                    Console.WriteLine($"TwinCAT symbol '{symbol.Name}': the member {member} is not described, since the ADS binding has no mapping for it.");
                }

                if (!td.Properties.ContainsKey(propertyName))
                {
                    td.Properties.Add(propertyName, property);
                }
            }

            File.WriteAllText(
                Path.Combine(Directory.GetCurrentDirectory(), Path.GetFileNameWithoutExtension(filename) + ".tm.jsonld"),
                JsonConvert.SerializeObject(td, Newtonsoft.Json.Formatting.Indented, new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore }));
        }

        /// <summary>The type name of a TMC symbol or member: an array as ARRAY [lower..upper, ...] OF its element type.</summary>
        private static string TypeNameOf(string baseType, List<ArrayInfo> arrayInfo)
        {
            if ((baseType == null) || (arrayInfo == null) || (arrayInfo.Count == 0))
            {
                return baseType;
            }

            List<string> dimensions = new List<string>();
            foreach (ArrayInfo dimension in arrayInfo)
            {
                dimensions.Add($"{dimension.LBound}..{(long)dimension.LBound + dimension.Elements - 1}");
            }

            return $"ARRAY [{string.Join(", ", dimensions)}] OF {baseType}";
        }

        /// <summary>The data types of a TMC file with their members, sizes and offsets in bytes.</summary>
        private static List<AdsDataTypeInfo> DataTypesOf(TwinCAT twinCAT)
        {
            List<AdsDataTypeInfo> dataTypes = new List<AdsDataTypeInfo>();
            foreach (DataType dataType in twinCAT.DataTypes?.DataType ?? new List<DataType>())
            {
                AdsDataTypeInfo info = new AdsDataTypeInfo()
                {
                    Name = dataType.Name?.Text,
                    TypeName = TypeNameOf(dataType.BaseType?.Text, dataType.ArrayInfo),
                    Size = dataType.BitSize / 8,
                    Flags = (dataType.BitSize % 8 != 0) ? AdsDataTypeInfo.BitValues : 0
                };

                foreach (SubItem subItem in dataType.SubItem ?? new List<SubItem>())
                {
                    int bitSize = subItem.BitSize?.Text ?? 0;
                    info.SubItems.Add(new AdsDataTypeInfo()
                    {
                        Name = subItem.Name,
                        TypeName = TypeNameOf(subItem.Type?.Text, subItem.ArrayInfo),
                        Size = bitSize / 8,
                        Offset = subItem.BitOffs / 8,
                        IsPointer = (subItem.Type?.PointerTo ?? 0) > 0,
                        Flags = ((bitSize % 8 != 0) || (subItem.BitOffs % 8 != 0)) ? AdsDataTypeInfo.BitValues : 0
                    });
                }

                dataTypes.Add(info);
            }

            return dataTypes;
        }

        private static void ImportAASAID(string filename)
        {
            AAS_AID aid = JsonConvert.DeserializeObject<AAS_AID>(File.ReadAllText(filename));

            ThingDescription td = new ThingDescription()
            {
                Context = new string[1] { "https://www.w3.org/2022/wot/td/v1.1" },
                Id = "urn:" + Path.GetFileNameWithoutExtension(filename),
                SecurityDefinitions = new SecurityDefinitions() { NosecSc = new NosecSc() { Scheme = "nosec" } },
                Security = new string[1] { "nosec_sc" },
                Type = new string[1] { "tm:ThingModel" },
                Name = "{{name}}",
                Base = "{{protocol}}://{{address}}:{{port}}",
                Title = Path.GetFileNameWithoutExtension(filename),
                Properties = new Dictionary<string, Property>(),
                Actions = new Dictionary<string, TDAction>()
            };

            Dictionary<string, string> subModelElements = new Dictionary<string, string>();
            if (aid?.SubmodelElements != null)
            {
                ImportSubmodelElementCollection(aid.Id, aid.SubmodelElements, subModelElements);
            }

            foreach( KeyValuePair<string, string> pair in subModelElements)
            {
                if (pair.Key.ToLower().EndsWith(":title"))
                {
                    td.Title = pair.Value;
                }

                if (pair.Key.ToLower().EndsWith(":base"))
                {
                    td.Base = pair.Value;
                }

                if (pair.Key.ToLower().EndsWith(":number"))
                {
                    string propertyName = pair.Key.Substring(0, pair.Key.LastIndexOf(":"));

                    // check if we have to create a new property
                    CreateNewProperty(td, pair.Key, propertyName);

                    GenericForm form = (GenericForm)td.Properties[propertyName].Forms[0];
                    form.Href = pair.Value;
                }

                if (pair.Key.ToLower().Contains(":properties:"))
                {
                    string propertyName = pair.Key.Substring(pair.Key.IndexOf(":properties:") + 12);
                    propertyName = propertyName.Substring(0, propertyName.IndexOf(":"));

                    // check if we have to create a new property
                    CreateNewProperty(td, pair.Key, propertyName);

                    if (pair.Key.EndsWith(":href"))
                    {
                        if (pair.Key.Contains(":InterfaceMODBUS_TCP:"))
                        {
                            ModbusForm form = (ModbusForm)td.Properties[propertyName].Forms[0];
                            form.Href = pair.Value;
                        }
                        else
                        {
                            GenericForm form = (GenericForm)td.Properties[propertyName].Forms[0];
                            form.Href = pair.Value;
                        }
                    }

                    if (pair.Key.EndsWith(":modv_pollingTime"))
                    {
                        if (pair.Key.Contains(":InterfaceMODBUS_TCP:"))
                        {
                            ModbusForm form = (ModbusForm)td.Properties[propertyName].Forms[0];
                            form.PollingTime = long.Parse(pair.Value);
                        }
                    }
                }
            }

            File.WriteAllText(Path.Combine(Directory.GetCurrentDirectory(), Path.GetFileNameWithoutExtension(filename) + ".tm.jsonld"), JsonConvert.SerializeObject(td, Newtonsoft.Json.Formatting.Indented));
        }

        private static void CreateNewProperty(ThingDescription td, string key, string propertyName)
        {
            if (!td.Properties.ContainsKey(propertyName))
            {
                object form = null;
                if (key.Contains(":InterfaceMODBUS_TCP:"))
                {
                    ModbusForm modbusForm = new ModbusForm()
                    {
                        Op = new Op[2] { Op.Readproperty, Op.Observeproperty },
                        ModbusEntity = ModbusEntity.HoldingRegister,
                        ModbusType = TypeString.Float
                    };
                    form = modbusForm;
                }
                else
                {
                    GenericForm genericForm = new GenericForm()
                    {
                        Op = new Op[2] { Op.Readproperty, Op.Observeproperty }
                    };
                    form = genericForm;
                }

                Property property = new Property()
                {
                    Type = TypeEnum.Number,
                    ReadOnly = true,
                    Observable = true,
                    Forms = new object[1] { form }
                };

                if (!td.Properties.ContainsKey(propertyName))
                {
                    td.Properties.Add(propertyName, property);
                }
            }
        }

        private static void ImportSubmodelElementCollection(string parentName, List<SubmodelElement> smec, Dictionary<string, string> subModelElements)
        {
            foreach (SubmodelElement submodelElement in smec)
            {
                if (submodelElement.Value != null)
                {
                    if (submodelElement.ValueType == null)
                    {
                        try
                        {
                            List<SubmodelElement> nestedSMEC = JsonConvert.DeserializeObject<List<SubmodelElement>>(submodelElement.Value.ToString());
                            if (nestedSMEC.Count > 0)
                            {
                                ImportSubmodelElementCollection(parentName + ":" + submodelElement.IdShort, nestedSMEC, subModelElements);
                            }
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine("Ignoring SubmodelElement " + submodelElement.IdShort + ": " + ex.Message);
                        }
                    }
                    else
                    {
                        subModelElements.Add(parentName + ":" + submodelElement.IdShort, submodelElement.Value.ToString());
                    }
                }
            }
        }

#if AML_ENGINE
        private static void ImportAutomationML(string filename)
        {
            CAEXDocument doc = CAEXDocument.LoadFromString(File.ReadAllText(filename));

            ThingDescription td = new ThingDescription()
            {
                Context = new string[1] { "https://www.w3.org/2022/wot/td/v1.1" },
                Id = "urn:" + Path.GetFileNameWithoutExtension(filename),
                SecurityDefinitions = new SecurityDefinitions() { NosecSc = new NosecSc() { Scheme = "nosec" } },
                Security = new string[1] { "nosec_sc" },
                Type = new string[1] { "tm:ThingModel" },
                Name = "{{name}}",
                Base = "{{protocol}}://{{address}}:{{port}}",
                Title = Path.GetFileNameWithoutExtension(filename),
                Properties = new Dictionary<string, Property>(),
                Actions = new Dictionary<string, TDAction>()
            };

            foreach (InstanceHierarchyType instanceHirarchy in doc.CAEXFile.InstanceHierarchy)
            {
                foreach (InternalElementType internalElement in instanceHirarchy.InternalElement)
                {
                    ImportInternalElement(instanceHirarchy.Name, internalElement, td.Properties);
                }
            }

            File.WriteAllText(Path.Combine(Directory.GetCurrentDirectory(), Path.GetFileNameWithoutExtension(filename) + ".tm.jsonld"), JsonConvert.SerializeObject(td, Newtonsoft.Json.Formatting.Indented));
        }

        private static void ImportInternalElement(string parent, InternalElementType internalElement, Dictionary<string, Property> tdProperties)
        {
            // check if this is a leaf element
            if (internalElement.InternalElement.Count > 0)
            {
                foreach (InternalElementType childInternalElement in internalElement.InternalElement)
                {
                    ImportInternalElement(parent + "_" + internalElement.Name, childInternalElement, tdProperties);
                }
            }
            else
            {
                foreach (AttributeType attribute in internalElement.Attribute)
                {
                    ImportAttribute(parent + "_" + internalElement.Name, attribute, tdProperties);
                }
            }
        }

        private static void ImportAttribute(string parent, AttributeType attribute, Dictionary<string, Property> tdProperties)
        {
            // check if this is a leaf attribute
            if (attribute.Attribute.Count > 0)
            {
                foreach (AttributeType childAttribute in attribute.Attribute)
                {
                    ImportAttribute(parent + "_" + attribute.Name, childAttribute, tdProperties);
                }
            }
            else
            {
                // for leaf attributes, we generate WoT properties
                string reference = parent + "_" + attribute.Name;

                GenericForm form = new GenericForm()
                {
                    Href = reference,
                    Op = new Op[2] { Op.Readproperty, Op.Observeproperty },
                    Type = TypeString.Float,
                    PollingTime = 1000
                };

                Property property = new Property()
                {
                    Type = TypeEnum.Number,
                    ReadOnly = true,
                    Observable = true,
                    Forms = new object[1] { form }
                };

                if (!tdProperties.ContainsKey(reference))
                {
                    tdProperties.Add(reference, property);
                }
            }
        }
#endif
        // Nodeset2 files can be edited using e.g. the SIEMENS OPC UA Modeling Editor (SiOME)
        // see https://support.industry.siemens.com/cs/document/109755133/siemens-opc-ua-modeling-editor-(siome)-for-implementing-opc-ua-companion-specification
        private static void ImportNodeset2Xml(string filename)
        {
            Stream stream = new FileStream(filename, FileMode.Open);

            ThingDescription td = new ThingDescription() {
                Context = new string[1] { "https://www.w3.org/2022/wot/td/v1.1" },
                Id = "urn:" + Path.GetFileNameWithoutExtension(filename),
                SecurityDefinitions = new SecurityDefinitions() { NosecSc = new NosecSc() { Scheme = "nosec" } },
                Security = new string[1] { "nosec_sc" },
                Type = new string[1] { "tm:ThingModel" },
                Name = "{{name}}",
                Base = "opc.tcp://{{address}}:{{port}}",
                Title = Path.GetFileNameWithoutExtension(filename),
                Properties = new Dictionary<string, Property>(),
                Actions = new Dictionary<string, TDAction>()
            };

            UANodeSet nodeSet = UANodeSet.Read(stream);
            foreach (UANode node in nodeSet.Items)
            {
                AddPredefinedNode(node, nodeSet.NamespaceUris[0], td.Properties);
            }

            File.WriteAllText(Path.Combine(Directory.GetCurrentDirectory(), Path.GetFileNameWithoutExtension(filename) + ".tm.jsonld"), JsonConvert.SerializeObject(td, Newtonsoft.Json.Formatting.Indented));
        }

        private static void AddPredefinedNode(UANode predefinedNode, string namespaceUri, Dictionary<string, Property> tdProperties)
        {
            if (predefinedNode is UAVariable)
            {
                UAVariable variable = (UAVariable)predefinedNode;

                GenericForm form = new GenericForm()
                {
                    Href = "nsu=" + namespaceUri + ";" + variable.NodeId.Replace("ns=1;", ""),
                    Op = new Op[2] { Op.Readproperty, Op.Observeproperty },
                    Type = TypeString.Float,
                    PollingTime = 1000
                };

                foreach( Export.Reference reference in variable.References)
                {
                    if (reference.ReferenceType == "HasModellingRule")
                    {
                        // we're not interested in models, only instances
                        return;
                    }
                }

                if ((predefinedNode.DisplayName[0].Value == "InputArguments") || (predefinedNode.DisplayName[0].Value == "OuputArguments"))
                {
                    // we're not interested in method arguments
                    return;
                }

                Property property = new Property()
                {
                    Type = TypeEnum.Number,
                    ReadOnly = true,
                    Observable = true,
                    Forms = new object[1] { form }
                };

                if (!tdProperties.ContainsKey(predefinedNode.DisplayName[0].Value))
                {
                    tdProperties.Add(predefinedNode.DisplayName[0].Value, property);
                }
            }
        }
    }
}
