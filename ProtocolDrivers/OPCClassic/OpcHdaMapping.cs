namespace Opc.Ua.Edge.Translator.ProtocolDrivers.OpcClassic
{
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Serilog;
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;

    /// <summary>The mapping of OPC HDA results, aggregates and edit types onto OPC UA, as the OPC HDA binding specifies.</summary>
    public static class OpcHdaMapping
    {
        public const int AttributeDataType = 1;
        public const int AttributeDescription = 2;
        public const int AttributeEngineeringUnits = 3;
        public const int AttributeStepped = 4;
        public const int AttributeArchiving = 5;
        public const int AttributeDeriveEquation = 6;
        public const int AttributeMinTimeInterval = 15;

        private static readonly KeyValuePair<string, int>[] s_aggregates =
        {
            new("Interpolative", 1),
            new("Total", 2),
            new("Average", 3),
            new("TimeAverage", 4),
            new("Count", 5),
            new("MinimumActualTime", 7),
            new("Minimum", 8),
            new("MaximumActualTime", 9),
            new("Maximum", 10),
            new("Start", 11),
            new("End", 12),
            new("Delta", 13),
            new("Range", 18),
            new("DurationGood", 19),
            new("DurationBad", 20),
            new("PercentGood", 21),
            new("PercentBad", 22),
            new("WorstQuality", 23),
            new("AnnotationCount", 24)
        };

        /// <summary>The browse names of the OPC UA aggregate functions the binding maps, with their OPC HDA identifiers.</summary>
        public static IReadOnlyList<KeyValuePair<string, int>> Aggregates => s_aggregates;

        /// <summary>The OPC HDA identifier of an OPC UA aggregate function; null for an aggregate the binding does not map.</summary>
        public static int? AggregateId(string aggregate)
        {
            foreach ((string name, int id) in s_aggregates)
            {
                if (string.Equals(name, aggregate, StringComparison.Ordinal))
                {
                    return id;
                }
            }

            return null;
        }

        /// <summary>The OPC UA aggregate functions of the aggregates a server lists by identifier.</summary>
        public static IReadOnlyCollection<string> AggregateNames(IEnumerable<int> serverAggregates)
        {
            HashSet<int> listed = new(serverAggregates ?? Array.Empty<int>());
            return s_aggregates.Where(aggregate => listed.Contains(aggregate.Value)).Select(aggregate => aggregate.Key).ToArray();
        }

        /// <summary>The OPC HDA edit type (OPCHDA_INSERT to OPCHDA_DELETE) of an OPC UA history update.</summary>
        public static int EditType(AssetHistoryUpdateType updateType) => updateType switch
        {
            AssetHistoryUpdateType.Insert => 1,
            AssetHistoryUpdateType.Replace => 2,
            _ => 3
        };

        /// <summary>The OPC UA HistoryUpdateType of an OPC HDA edit type.</summary>
        public static AssetHistoryEditType ToEditType(int editType) => editType switch
        {
            1 => AssetHistoryEditType.Insert,
            2 => AssetHistoryEditType.Replace,
            3 => AssetHistoryEditType.Update,
            _ => AssetHistoryEditType.Delete
        };

        /// <summary>
        /// Converts an OPC HDA result, given by the name of its ResultID (such as <c>E_DATAEXISTS</c>) or its HRESULT,
        /// into the OPC UA status code of a history service result.
        /// </summary>
        public static uint ToStatusCode(string resultName, int hresult, bool processedRead = false)
        {
            switch (resultName)
            {
                case "S_OK":
                case "S_MOREDATA":
                case "S_CURRENTVALUE":
                case "S_EXTRADATA":
                    return StatusCodes.Good.Code;
                case "S_NODATA":
                    return StatusCodes.GoodNoData.Code;
                case "S_INSERTED":
                    return StatusCodes.GoodEntryInserted.Code;
                case "S_REPLACED":
                    return StatusCodes.GoodEntryReplaced.Code;
                case "E_UNKNOWN_ITEM_NAME":
                case "E_UNKNOWNITEMID":
                    return StatusCodes.BadNodeIdUnknown.Code;
                case "E_INVALID_ITEM_NAME":
                case "E_INVALIDITEMID":
                    return StatusCodes.BadNodeIdInvalid.Code;
                case "E_INVALIDAGGREGATE":
                case "E_NOT_AVAIL":
                    return processedRead ? StatusCodes.BadAggregateNotSupported.Code : StatusCodes.BadHistoryOperationUnsupported.Code;
                case "E_INVALIDATTRID":
                case "E_UNKNOWNATTRID":
                    return StatusCodes.BadAttributeIdInvalid.Code;
                case "E_DATAEXISTS":
                    return StatusCodes.BadEntryExists.Code;
                case "E_NODATAEXISTS":
                    return StatusCodes.BadNoEntryExists.Code;
                case "E_INVALIDDATATYPE":
                case "E_BADTYPE":
                    return StatusCodes.BadTypeMismatch.Code;
                case "E_RANGE":
                    return StatusCodes.BadOutOfRange.Code;
                case "E_BADRIGHTS":
                case "E_READONLY":
                    return StatusCodes.BadNotWritable.Code;
                case "E_ACCESS_DENIED":
                    return StatusCodes.BadUserAccessDenied.Code;
            }

            return hresult switch
            {
                OpcClassicHResults.UnknownItemId => StatusCodes.BadNodeIdUnknown.Code,
                OpcClassicHResults.InvalidItemId => StatusCodes.BadNodeIdInvalid.Code,
                OpcClassicHResults.BadType or OpcClassicHResults.TypeMismatch => StatusCodes.BadTypeMismatch.Code,
                OpcClassicHResults.Range or OpcClassicHResults.Overflow => StatusCodes.BadOutOfRange.Code,
                OpcClassicHResults.BadRights => StatusCodes.BadNotWritable.Code,
                OpcClassicHResults.AccessDenied => StatusCodes.BadUserAccessDenied.Code,
                >= 0 => StatusCodes.Good.Code,
                _ => StatusCodes.BadUnexpectedError.Code
            };
        }

        /// <summary>Converts a value of an OPC HDA read into the value the host reports.</summary>
        public static AssetValue ToAssetValue(object value, DateTime timestamp, int quality)
        {
            uint status = OpcClassicQuality.HdaToStatusCode(quality);
            return new AssetValue(StatusCode.IsBad(status) ? null : OpcDaTypes.FromVariant(value), status, ToUtc(timestamp));
        }

        public static DateTime ToUtc(DateTime time) => time.Kind switch
        {
            DateTimeKind.Local => time.ToUniversalTime(),
            DateTimeKind.Unspecified => DateTime.SpecifyKind(time, DateTimeKind.Utc),
            _ => time
        };

        /// <summary>
        /// The capabilities of the history of an item: Historizing from its archiving attribute (5), Stepped (4) and
        /// Definition (6) from its attributes, and the aggregates, update capabilities and maximum number of values
        /// per call of the server.
        /// </summary>
        public static AssetHistoryCapabilities Capabilities(IReadOnlyDictionary<int, object> attributes, IReadOnlyCollection<string> aggregates, OpcHdaUpdateCapabilities update, uint maxReturnValues)
        {
            attributes ??= new Dictionary<int, object>();
            return new AssetHistoryCapabilities
            {
                Historizing = Flag(attributes, AttributeArchiving),
                Stepped = Flag(attributes, AttributeStepped),
                Definition = attributes.TryGetValue(AttributeDeriveEquation, out object equation) && equation is string text && text.Length > 0 ? text : null,
                ReadModified = true,
                ReadAtTime = true,
                Aggregates = aggregates ?? Array.Empty<string>(),
                Insert = update.HasFlag(OpcHdaUpdateCapabilities.Insert),
                Replace = update.HasFlag(OpcHdaUpdateCapabilities.Replace),
                InsertReplace = update.HasFlag(OpcHdaUpdateCapabilities.InsertReplace),
                DeleteRaw = update.HasFlag(OpcHdaUpdateCapabilities.DeleteRaw),
                DeleteAtTime = update.HasFlag(OpcHdaUpdateCapabilities.DeleteAtTime),
                MaxReturnValues = maxReturnValues
            };
        }

        /// <summary>The interval at which the host polls a tag: the update interval of an observed item, otherwise once a second.</summary>
        public static int PollingInterval(OpcHdaTagConfig config)
        {
            ArgumentNullException.ThrowIfNull(config);
            ulong interval = config.Observe && config.UpdateInterval is ulong update && update > 0 ? update : DefaultUpdateInterval;
            return (int)Math.Min(interval, int.MaxValue);
        }

        /// <summary>
        /// Describes an item as a read-only property from the current values of its attributes, as the binding suggests:
        /// the data type (1) gives the type, the description (2) and engineering units (3) the description and unit,
        /// and an item that is archiving (5) is observable with an update interval that is not shorter than its minimum
        /// time interval (15). Returns null when the data type is not a data type of the binding.
        /// </summary>
        public static Property DescribeItem(string itemId, IReadOnlyDictionary<int, object> attributes)
        {
            attributes ??= new Dictionary<int, object>();
            OpcDaDataType type = OpcDaTypes.R8;
            bool isArray = false;
            if (attributes.TryGetValue(AttributeDataType, out object dataType) && dataType != null)
            {
                int varType = Convert.ToInt32(dataType, CultureInfo.InvariantCulture);
                isArray = (varType & OpcDaTypes.VtArray) != 0;
                type = OpcDaTypes.FromVarType(varType & ~OpcDaTypes.VtArray);
                if (type == null)
                {
                    Log.Logger.Warning("OPC HDA item {ItemId} skipped: its data type {VarType} is not a data type of the OPC HDA binding.", itemId, varType);
                    return null;
                }
            }

            bool archiving = Flag(attributes, AttributeArchiving);
            JObject form = new() { ["href"] = OpcClassicUri.EncodeItemHref(itemId) };
            if (archiving)
            {
                ulong interval = DefaultUpdateInterval;
                if (attributes.TryGetValue(AttributeMinTimeInterval, out object minimum) && minimum != null)
                {
                    // the minimum time interval is a VT_CY of seconds
                    double milliseconds = Math.Ceiling(Convert.ToDouble(minimum, CultureInfo.InvariantCulture) * 1000);
                    if (milliseconds > interval)
                    {
                        interval = (ulong)Math.Min(milliseconds, uint.MaxValue);
                    }
                }

                form["op"] = new JArray(OpcClassicOps.ReadProperty, OpcClassicOps.ObserveProperty, OpcClassicOps.UnobserveProperty);
                form["opchdav:updateInterval"] = interval;
            }
            else
            {
                form["op"] = OpcClassicOps.ReadProperty;
            }

            return new Property
            {
                Type = isArray ? TypeEnum.Array : type.SchemaType,
                Items = isArray ? new ArrayItems { Type = type.SchemaType } : null,
                Description = Text(attributes, AttributeDescription),
                Unit = Text(attributes, AttributeEngineeringUnits),
                ReadOnly = true,
                Observable = archiving,
                OpcUaType = type == OpcDaTypes.UI8 ? Property.UInt64MapToType : null,
                Forms = [form]
            };
        }

        private const ulong DefaultUpdateInterval = 1000;

        private static string Text(IReadOnlyDictionary<int, object> attributes, int id) =>
            attributes.TryGetValue(id, out object value) && value is string text && !string.IsNullOrWhiteSpace(text) ? text : null;

        private static bool Flag(IReadOnlyDictionary<int, object> attributes, int id)
        {
            if (!attributes.TryGetValue(id, out object value) || value == null)
            {
                return false;
            }

            try
            {
                return Convert.ToBoolean(value, CultureInfo.InvariantCulture);
            }
            catch (Exception ex) when (ex is FormatException or InvalidCastException)
            {
                return false;
            }
        }
    }

    /// <summary>The update capabilities of an OPC HDA server (OPCHDA_UPDATECAPABILITIES of IOPCHDA_SyncUpdate::QueryCapabilities).</summary>
    [Flags]
    public enum OpcHdaUpdateCapabilities
    {
        None = 0,
        Insert = 1,
        Replace = 2,
        InsertReplace = 4,
        DeleteRaw = 8,
        DeleteAtTime = 16
    }

    /// <summary>HRESULT codes of the OPC Classic specifications that the bindings map.</summary>
    public static class OpcClassicHResults
    {
        public const int BadType = unchecked((int)0xC0040004);
        public const int BadRights = unchecked((int)0xC0040006);
        public const int UnknownItemId = unchecked((int)0xC0040007);
        public const int InvalidItemId = unchecked((int)0xC0040008);
        public const int UnknownPath = unchecked((int)0xC004000A);
        public const int Range = unchecked((int)0xC004000B);
        public const int UnsupportedRate = 0x0004000D;
        public const int Clamp = 0x0004000E;
        public const int InvalidPid = unchecked((int)0xC0040203);
        public const int DeadbandNotSupported = unchecked((int)0xC0040401);
        public const int InvalidArg = unchecked((int)0x80070057);
        public const int AccessDenied = unchecked((int)0x80070005);
        public const int TypeMismatch = unchecked((int)0x80020005);
        public const int Overflow = unchecked((int)0x8002000A);

        /// <summary>
        /// The OPC UA status code of an OPC DA item error: an unknown or invalid item ID or access path, a missing
        /// access right, or a value the server cannot convert or store.
        /// </summary>
        public static uint ToStatusCode(int hresult) => hresult switch
        {
            UnknownItemId => StatusCodes.BadNodeIdUnknown.Code,
            InvalidItemId => StatusCodes.BadNodeIdInvalid.Code,
            UnknownPath => StatusCodes.BadNodeIdUnknown.Code,
            BadRights => StatusCodes.BadNotWritable.Code,
            BadType or TypeMismatch => StatusCodes.BadTypeMismatch.Code,
            Range or Overflow => StatusCodes.BadOutOfRange.Code,
            InvalidPid => StatusCodes.BadAttributeIdInvalid.Code,
            DeadbandNotSupported => StatusCodes.BadMonitoredItemFilterUnsupported.Code,
            AccessDenied => StatusCodes.BadUserAccessDenied.Code,
            InvalidArg => StatusCodes.BadInvalidArgument.Code,
            >= 0 => StatusCodes.Good.Code,
            _ => StatusCodes.BadUnexpectedError.Code
        };
    }
}
