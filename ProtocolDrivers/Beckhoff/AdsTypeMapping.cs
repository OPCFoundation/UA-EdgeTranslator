namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Text.RegularExpressions;

    /// <summary>
    /// Maps TwinCAT data types to the data types of the WoT ADS binding. Shared by the driver's
    /// symbol browse and by the UA-WoTGenerator TMC import, so both describe a symbol the same way.
    /// </summary>
    public static class AdsTypeMapping
    {
        // a one-dimensional array as the ADS symbol table names it, for example "ARRAY [0..9] OF INT"
        private static readonly Regex s_arrayType = new Regex(
            @"^ARRAY\s*\[\s*(-?\d+)\s*\.\.\s*(-?\d+)\s*\]\s*OF\s+(\S.*)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // STRING(n) and WSTRING(n), with optional blanks
        private static readonly Regex s_stringType = new Regex(
            @"^(W?STRING)\s*(?:\(\s*(\d+)\s*\))?$",
            RegexOptions.CultureInvariant);

        /// <summary>
        /// Describes a TwinCAT symbol as a read-only, observable WoT property with a binding form.
        /// A one-dimensional array of a non-string type becomes an array property.
        /// Returns false when the symbol's type has no binding mapping or its name is not a binding symbol name.
        /// </summary>
        public static bool TryCreateProperty(string symbolName, string typeName, long byteSize, out Property property)
        {
            property = null;

            if (TryParseArrayType(typeName, out string elementTypeName, out long elementCount))
            {
                return TryCreateArrayProperty(symbolName, elementTypeName, elementCount, byteSize, out property);
            }

            if (!AdsAddress.IsSymbolName(symbolName) || !TryMap(typeName, byteSize, out AdsDataType type, out int? length))
            {
                return false;
            }

            AdsDataTypes.SchemaBounds(type, out long? minimum, out long? maximum);
            property = new Property()
            {
                Type = AdsDataTypes.WotTypeOf(type),
                Minimum = minimum,
                Maximum = maximum,
                ReadOnly = true,
                Observable = true,
                OpcUaType = BuiltInMapToType(type),
                Forms = new object[1] { CreateForm(symbolName, type, length, null) }
            };

            return true;
        }

        /// <summary>
        /// Describes a one-dimensional TwinCAT array of <paramref name="elementCount"/> non-string elements as an
        /// array property with fixed minItems and maxItems; its form reads the whole array with adsv:elementCount.
        /// </summary>
        public static bool TryCreateArrayProperty(string symbolName, string elementTypeName, long elementCount, long byteSize, out Property property)
        {
            property = null;

            if (!AdsAddress.IsSymbolName(symbolName) || (elementCount <= 0) || (elementCount > int.MaxValue) || (byteSize <= 0) || (byteSize % elementCount != 0))
            {
                return false;
            }

            if (!TryMap(elementTypeName, byteSize / elementCount, out AdsDataType type, out _) || AdsDataTypes.IsString(type))
            {
                return false;
            }

            AdsDataTypes.SchemaBounds(type, out long? minimum, out long? maximum);
            property = new Property()
            {
                Type = TypeEnum.Array,
                Items = new ArrayItems() { Type = AdsDataTypes.WotTypeOf(type), Minimum = minimum, Maximum = maximum },
                MinItems = (int)elementCount,
                MaxItems = (int)elementCount,
                ReadOnly = true,
                Observable = true,
                Forms = new object[1] { CreateForm(symbolName, type, null, elementCount) }
            };

            return true;
        }

        /// <summary>
        /// Splits a one-dimensional array type such as "ARRAY [0..9] OF INT" into its element type and count.
        /// Multi-dimensional arrays ("ARRAY [0..1, 0..2] OF REAL") are not split.
        /// </summary>
        public static bool TryParseArrayType(string typeName, out string elementTypeName, out long elementCount)
        {
            elementTypeName = null;
            elementCount = 0;

            Match match = (typeName == null) ? null : s_arrayType.Match(typeName.Trim());
            if ((match == null) || !match.Success
                || !long.TryParse(match.Groups[1].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long lowerBound)
                || !long.TryParse(match.Groups[2].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long upperBound)
                || (upperBound < lowerBound))
            {
                return false;
            }

            elementTypeName = match.Groups[3].Value.Trim();
            elementCount = upperBound - lowerBound + 1;
            return true;
        }

        /// <summary>
        /// Maps a TwinCAT type name and its size in bytes to a binding data type. STRING(n) and WSTRING(n) also
        /// yield their declared length n. TIME_OF_DAY, DATE_AND_TIME and OTCID are mapped as TOD, DT and UDINT.
        /// Structures, enumerations, pointers, references and multi-dimensional arrays are not mapped.
        /// </summary>
        public static bool TryMap(string typeName, long byteSize, out AdsDataType type, out int? length)
        {
            type = AdsDataType.BOOL;
            length = null;

            string name = typeName?.Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(name) || (byteSize <= 0))
            {
                return false;
            }

            Match stringMatch = s_stringType.Match(name);
            if (stringMatch.Success)
            {
                type = (stringMatch.Groups[1].Value == "WSTRING") ? AdsDataType.WSTRING : AdsDataType.STRING;
                long declared;
                if (stringMatch.Groups[2].Success)
                {
                    if (!long.TryParse(stringMatch.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out declared) || (declared < 1) || (declared > int.MaxValue / 2 - 1))
                    {
                        return false;
                    }
                }
                else
                {
                    declared = AdsForm.DefaultStringLength;
                }

                if (AdsDataTypes.ByteSize(type, declared) != byteSize)
                {
                    return false;
                }

                length = (declared == AdsForm.DefaultStringLength) ? (int?)null : (int)declared;
                return true;
            }

            switch (name)
            {
                case "TIME_OF_DAY": name = "TOD"; break;
                case "DATE_AND_TIME": name = "DT"; break;
                case "OTCID": name = "UDINT"; break;
            }

            if (!AdsDataTypes.TryParse(name, out type) || AdsDataTypes.IsString(type))
            {
                return false;
            }

            return AdsDataTypes.ByteSize(type) == byteSize;
        }

        private static AdsForm CreateForm(string symbolName, AdsDataType type, int? length, long? elementCount)
        {
            return new AdsForm()
            {
                Href = AdsAddress.ToHref(symbolName),
                Op = new string[2] { AdsForm.ReadProperty, AdsForm.ObserveProperty },
                ContentType = AdsForm.OctetStream,
                Type = AdsDataTypes.ToTerm(type),
                Length = length,
                ElementCount = elementCount,
                PollingTime = AdsForm.DefaultPollingTime
            };
        }

        /// <summary>The uav:mapToType of a structure: the DataType the driver registers for it in the namespace of the asset.</summary>
        public static string MapToType(string assetName, string typeName)
        {
            return "nsu=http://opcfoundation.org/UA/" + assetName + "/;s=" + typeName + "Type";
        }

        /// <summary>
        /// The uav:mapToType of an elementary type: the OPC UA built-in DataType of the value the driver reads for it.
        /// Durations, times of day and dates are read as text, so they map to String.
        /// </summary>
        public static string BuiltInMapToType(AdsDataType type)
        {
            int id;
            switch (type)
            {
                case AdsDataType.BOOL: id = 1; break;
                case AdsDataType.SINT: id = 2; break;
                case AdsDataType.BYTE:
                case AdsDataType.USINT: id = 3; break;
                case AdsDataType.INT: id = 4; break;
                case AdsDataType.WORD:
                case AdsDataType.UINT: id = 5; break;
                case AdsDataType.DINT: id = 6; break;
                case AdsDataType.DWORD:
                case AdsDataType.UDINT: id = 7; break;
                case AdsDataType.LINT: id = 8; break;
                case AdsDataType.LWORD:
                case AdsDataType.ULINT: id = 9; break;
                case AdsDataType.REAL: id = 10; break;
                case AdsDataType.LREAL: id = 11; break;
                default: id = 12; break;
            }

            return "nsu=http://opcfoundation.org/UA/;i=" + id.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Describes a TwinCAT symbol whose type the data types resolve: an alias or enumeration of an elementary type
        /// as that type, a structure (or function block) as an object property with adsv:structureDefinition, and a
        /// one-dimensional array of either as an array property. Members the binding cannot describe, such as
        /// pointers, references, bit fields and multi-dimensional arrays, are left out of a structure definition and
        /// reported in <paramref name="skipped"/>; their bytes are kept when the structure is written.
        /// </summary>
        public static bool TryCreateProperty(
            string symbolName,
            string typeName,
            long byteSize,
            IDictionary<string, AdsDataTypeInfo> dataTypes,
            string assetName,
            out Property property,
            ICollection<string> skipped = null)
        {
            property = null;
            if (TryCreateProperty(symbolName, typeName, byteSize, out property))
            {
                return true;
            }

            if (!AdsAddress.IsSymbolName(symbolName) || (dataTypes == null) || (byteSize <= 0))
            {
                return false;
            }

            Dictionary<string, AdsStructureDefinition> definitions = new Dictionary<string, AdsStructureDefinition>(StringComparer.OrdinalIgnoreCase);
            Resolved resolved = Resolve(typeName, null, byteSize, dataTypes, definitions, skipped, symbolName, 1);
            if (resolved == null)
            {
                return false;
            }

            if (resolved.Structure == null)
            {
                return resolved.ElementCount.HasValue
                    ? TryCreateArrayProperty(symbolName, AdsDataTypes.ToTerm(resolved.Type).Substring(AdsForm.Prefix.Length + 1), resolved.ElementCount.Value, byteSize, out property)
                    : TryCreateProperty(symbolName, ElementaryName(resolved), byteSize, out property);
            }

            AdsForm form = new AdsForm()
            {
                Href = AdsAddress.ToHref(symbolName),
                Op = new string[2] { AdsForm.ReadProperty, AdsForm.ObserveProperty },
                ContentType = AdsForm.OctetStream,
                StructureDefinition = resolved.Structure,
                ElementCount = resolved.ElementCount,
                PollingTime = AdsForm.DefaultPollingTime
            };

            property = new Property()
            {
                Type = TypeEnum.Object,
                ReadOnly = true,
                Observable = true,
                OpcUaType = MapToType(assetName, resolved.Structure.TypeName),
                Forms = new object[1] { form }
            };

            if (resolved.ElementCount.HasValue)
            {
                property.Type = TypeEnum.Array;
                property.Items = new ArrayItems() { Type = TypeEnum.Object };
                property.MinItems = (int)resolved.ElementCount.Value;
                property.MaxItems = (int)resolved.ElementCount.Value;
            }

            return form.Validate() == null;
        }

        /// <summary>The type name TryMap maps to the resolved elementary type and string length.</summary>
        private static string ElementaryName(Resolved resolved)
        {
            string name = AdsDataTypes.ToTerm(resolved.Type).Substring(AdsForm.Prefix.Length + 1);
            return resolved.Length.HasValue ? string.Format(CultureInfo.InvariantCulture, "{0}({1})", name, resolved.Length.Value) : name;
        }

        /// <summary>
        /// A resolved TwinCAT type: an elementary type with its string length, or a structure definition, either
        /// optionally a one-dimensional array of <see cref="ElementCount"/> elements.
        /// </summary>
        private sealed class Resolved
        {
            public AdsDataType Type;

            public int? Length;

            public AdsStructureDefinition Structure;

            public long? ElementCount;
        }

        /// <summary>
        /// Resolves a type of <paramref name="byteSize"/> bytes: aliases and enumerations to their base type, arrays to
        /// their element type and count, and structures to a definition. Returns null when the binding cannot describe it.
        /// </summary>
        private static Resolved Resolve(
            string typeName,
            List<AdsArrayDimension> dimensions,
            long byteSize,
            IDictionary<string, AdsDataTypeInfo> dataTypes,
            Dictionary<string, AdsStructureDefinition> definitions,
            ICollection<string> skipped,
            string path,
            int depth)
        {
            string name = typeName?.Trim();
            if (string.IsNullOrEmpty(name) || (byteSize <= 0) || (depth > AdsStructureDefinition.MaxDepth))
            {
                return null;
            }

            long? elementCount = null;
            if ((dimensions != null) && (dimensions.Count > 0))
            {
                if (dimensions.Count > 1)
                {
                    return null;
                }

                elementCount = dimensions[0].Elements;
                if (TryParseArrayType(name, out string elementName, out long count))
                {
                    if (count != elementCount)
                    {
                        return null;
                    }

                    name = elementName;
                }
            }
            else if (TryParseArrayType(name, out string elementName, out long count))
            {
                elementCount = count;
                name = elementName;
            }

            if (elementCount.HasValue)
            {
                if ((elementCount.Value < 1) || (elementCount.Value > int.MaxValue) || (byteSize % elementCount.Value != 0))
                {
                    return null;
                }

                Resolved element = ResolveElement(name, byteSize / elementCount.Value, dataTypes, definitions, skipped, path, depth);
                if ((element == null) || ((element.Structure == null) && AdsDataTypes.IsString(element.Type)))
                {
                    return null;
                }

                element.ElementCount = elementCount;
                return element;
            }

            return ResolveElement(name, byteSize, dataTypes, definitions, skipped, path, depth);
        }

        private static Resolved ResolveElement(
            string typeName,
            long byteSize,
            IDictionary<string, AdsDataTypeInfo> dataTypes,
            Dictionary<string, AdsStructureDefinition> definitions,
            ICollection<string> skipped,
            string path,
            int depth)
        {
            string name = typeName;
            if (name.StartsWith("POINTER TO ", StringComparison.OrdinalIgnoreCase) || name.StartsWith("REFERENCE TO ", StringComparison.OrdinalIgnoreCase))
            {
                // the bytes of a pointer or reference are an address, not the value it refers to
                return null;
            }

            for (int alias = 0; alias < AdsStructureDefinition.MaxDepth; alias++)
            {
                if (TryMap(name, byteSize, out AdsDataType type, out int? length))
                {
                    return new Resolved() { Type = type, Length = length };
                }

                if ((dataTypes == null) || !dataTypes.TryGetValue(name, out AdsDataTypeInfo info) || info.IsPointer)
                {
                    return null;
                }

                if (info.SubItems.Count > 0)
                {
                    AdsStructureDefinition structure = CreateStructureDefinition(info, dataTypes, definitions, skipped, depth);
                    return ((structure != null) && (structure.ByteSize == byteSize)) ? new Resolved() { Structure = structure } : null;
                }

                if (info.ArrayDimensions.Count > 0)
                {
                    // an array data type; an array of arrays is not one-dimensional
                    return null;
                }

                if (string.IsNullOrWhiteSpace(info.TypeName) || string.Equals(info.TypeName.Trim(), name, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                // an alias or enumeration has the layout of its base type
                name = info.TypeName.Trim();
            }

            return null;
        }

        /// <summary>
        /// The structure definition of a TwinCAT structure or function block, with the members the binding describes.
        /// Returns null when no member can be described or the definition breaks a rule of the binding.
        /// </summary>
        private static AdsStructureDefinition CreateStructureDefinition(
            AdsDataTypeInfo info,
            IDictionary<string, AdsDataTypeInfo> dataTypes,
            Dictionary<string, AdsStructureDefinition> definitions,
            ICollection<string> skipped,
            int depth)
        {
            if (definitions.TryGetValue(info.Name, out AdsStructureDefinition known))
            {
                // null while the type is being defined, which a type that contains itself would need
                return known;
            }

            if ((info.Size <= 0) || (info.Size > int.MaxValue) || (depth > AdsStructureDefinition.MaxDepth))
            {
                return null;
            }

            definitions[info.Name] = null;
            AdsStructureDefinition definition = new AdsStructureDefinition()
            {
                TypeName = info.Name,
                ByteSize = info.Size,
                Fields = new List<AdsFieldDefinition>()
            };

            foreach (AdsDataTypeInfo member in info.SubItems)
            {
                string memberPath = info.Name + "." + member.Name;
                AdsFieldDefinition field = CreateField(member, dataTypes, definitions, skipped, memberPath, depth);
                if (field == null)
                {
                    skipped?.Add($"{memberPath} of type {member.TypeName}");
                    continue;
                }

                definition.Fields.Add(field);
            }

            if ((definition.Fields.Count == 0) || (definition.Validate() != null))
            {
                definitions.Remove(info.Name);
                return null;
            }

            definitions[info.Name] = definition;
            return definition;
        }

        private static AdsFieldDefinition CreateField(
            AdsDataTypeInfo member,
            IDictionary<string, AdsDataTypeInfo> dataTypes,
            Dictionary<string, AdsStructureDefinition> definitions,
            ICollection<string> skipped,
            string path,
            int depth)
        {
            if (member.IsPointer || member.HasNoByteOffset || ((member.Flags & AdsDataTypeInfo.ReferenceTo) != 0)
                || (member.Offset < 0) || (member.Offset > int.MaxValue) || !s_identifier.IsMatch(member.Name ?? string.Empty))
            {
                return null;
            }

            Resolved resolved = Resolve(member.TypeName, member.ArrayDimensions, member.Size, dataTypes, definitions, skipped, path, depth + 1);
            if (resolved == null)
            {
                return null;
            }

            AdsFieldDefinition field = new AdsFieldDefinition()
            {
                Name = member.Name,
                ByteOffset = member.Offset,
                ElementCount = resolved.ElementCount,
                Description = string.IsNullOrWhiteSpace(member.Comment) ? null : member.Comment.Trim()
            };

            if (resolved.Structure != null)
            {
                field.StructureDefinition = resolved.Structure;
            }
            else
            {
                field.Type = AdsDataTypes.ToTerm(resolved.Type);
                field.Length = resolved.Length;
            }

            return field;
        }

        private static readonly Regex s_identifier = new Regex(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant);
    }
}
