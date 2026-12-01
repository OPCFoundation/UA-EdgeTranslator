namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Net;

    /// <summary>
    /// Maps between the PI Web API (timed values, system digital states, summaries, HTTP results)
    /// and the OPC UA history model of <see cref="Interfaces.IHistoricalAsset"/>.
    /// </summary>
    public static class PIHistoryMapping
    {
        /// <summary>The OPC UA aggregate served by the PI Web API <c>interpolated</c> endpoint rather than a summary.</summary>
        public const string Interpolative = "Interpolative";

        /// <summary>The earliest time PI Web API accepts; used as the open end of a backward read.</summary>
        public const string Epoch = "1970-01-01T00:00:00Z";

        // OPC UA AggregateFunction browse name -> PI summaryType and calculationBasis.
        // Total is not offered: PI totals are scaled to per-day rates (or to the attribute's UOM),
        // which does not match the OPC UA time integral in seconds.
        private static readonly Dictionary<string, (string SummaryType, string CalculationBasis)> s_summaries = new(StringComparer.Ordinal)
        {
            ["Average"] = ("Average", "EventWeighted"),
            ["TimeAverage"] = ("Average", "TimeWeighted"),
            ["Minimum"] = ("Minimum", "EventWeighted"),
            ["Maximum"] = ("Maximum", "EventWeighted"),
            ["Range"] = ("Range", "EventWeighted"),
            ["Count"] = ("Count", "EventWeighted"),
            ["PercentGood"] = ("PercentGood", "TimeWeighted"),
            ["StandardDeviationSample"] = ("StdDev", "EventWeighted"),
            ["StandardDeviationPopulation"] = ("PopulationStdDev", "EventWeighted")
        };

        /// <summary>The OPC UA AggregateFunctions the PI Web API serves.</summary>
        public static IReadOnlyCollection<string> Aggregates { get; } = s_summaries.Keys.Append(Interpolative).ToArray();

        /// <summary>Returns the PI summary type and calculation basis of an OPC UA aggregate.</summary>
        public static bool TryGetSummary(string aggregate, out string summaryType, out string calculationBasis)
        {
            if (aggregate != null && s_summaries.TryGetValue(aggregate, out (string SummaryType, string CalculationBasis) summary))
            {
                summaryType = summary.SummaryType;
                calculationBasis = summary.CalculationBasis;
                return true;
            }

            summaryType = null;
            calculationBasis = null;
            return false;
        }

        /// <summary>Returns <paramref name="time"/> as UTC; an unspecified time is taken as UTC.</summary>
        public static DateTime ToUtc(DateTime time) => time.Kind switch
        {
            DateTimeKind.Local => time.ToUniversalTime(),
            DateTimeKind.Unspecified => DateTime.SpecifyKind(time, DateTimeKind.Utc),
            _ => time
        };

        /// <summary>Formats a time as the UTC ISO 8601 string PI Web API expects; unspecified times are taken as UTC.</summary>
        public static string FormatTime(DateTime time) =>
            ToUtc(time).ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);

        /// <summary>Parses a PI Web API timestamp as UTC.</summary>
        public static DateTime ParseTime(string time) =>
            DateTime.Parse(time, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

        /// <summary>Formats an interval as PI time interval syntax in seconds, for example <c>90s</c> or <c>0.5s</c>.</summary>
        public static string FormatInterval(TimeSpan interval) =>
            ((double)interval.Ticks / TimeSpan.TicksPerSecond).ToString("0.#######", CultureInfo.InvariantCulture) + "s";

        /// <summary>Parses PI Web API JSON without turning ISO strings into local DateTime values.</summary>
        public static JToken Parse(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            using var reader = new JsonTextReader(new StringReader(json))
            {
                DateParseHandling = DateParseHandling.None,
                FloatParseHandling = FloatParseHandling.Double
            };

            return JToken.ReadFrom(reader);
        }

        /// <summary>Returns true when <paramref name="value"/> is a PI system digital state such as "No Data".</summary>
        public static bool IsSystemState(JToken value, out string name)
        {
            name = null;
            if (value is not JObject state || state["IsSystem"]?.Type != JTokenType.Boolean || !state.Value<bool>("IsSystem"))
            {
                return false;
            }

            name = state["Name"]?.ToString();
            return true;
        }

        /// <summary>Returns the OPC UA status code of a PI timed value from its Good and Questionable flags and digital state.</summary>
        public static uint QualityOf(JToken timedValue)
        {
            JToken value = timedValue?["Value"];
            if (IsSystemState(value, out string stateName))
            {
                return SystemStateStatus(stateName);
            }

            if (timedValue?["Good"]?.Type == JTokenType.Boolean && !timedValue.Value<bool>("Good"))
            {
                return value is JObject state ? SystemStateStatus(state["Name"]?.ToString()) : StatusCodes.Bad.Code;
            }

            if (timedValue?["Questionable"]?.Type == JTokenType.Boolean && timedValue.Value<bool>("Questionable"))
            {
                return StatusCodes.Uncertain.Code;
            }

            return StatusCodes.Good.Code;
        }

        /// <summary>Maps the name of a PI system digital state to an OPC UA status code.</summary>
        public static uint SystemStateStatus(string stateName)
        {
            switch ((stateName ?? string.Empty).Trim().ToLowerInvariant())
            {
                case "no data":
                case "pt created":
                case "arc off-line":
                    return StatusCodes.BadNoData.Code;
                case "shutdown":
                case "intf shut":
                case "scan off":
                case "out of serv":
                case "out of service":
                    return StatusCodes.BadOutOfService.Code;
                case "i/o timeout":
                case "comm fail":
                    return StatusCodes.BadNoCommunication.Code;
                case "configure":
                    return StatusCodes.BadConfigurationError.Code;
                case "under range":
                case "over range":
                    return StatusCodes.BadOutOfRange.Code;
                default:
                    return StatusCodes.Bad.Code;
            }
        }

        /// <summary>Converts a PI timed value into an <see cref="AssetValue"/> typed as the tag.</summary>
        public static AssetValue ToAssetValue(JToken timedValue, string type)
        {
            if (timedValue is not JObject item)
            {
                return new AssetValue(ConvertValue(timedValue, type));
            }

            DateTime? timestamp = item["Timestamp"]?.Type == JTokenType.String ? ParseTime(item.Value<string>("Timestamp")) : null;
            uint status = QualityOf(item);
            JToken value = item["Value"];
            if (StatusCode.IsBad(status) && value is JObject)
            {
                // A system state such as "No Data" or "Comm Fail" carries no process value.
                return new AssetValue(null, status, timestamp);
            }

            try
            {
                return new AssetValue(ConvertValue(value, type), status, timestamp);
            }
            catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
            {
                return new AssetValue(null, StatusCodes.BadTypeMismatch.Code, timestamp);
            }
        }

        /// <summary>
        /// Converts a PI value into the CLR type of a TD type name (<c>Float</c>, <c>Double</c>, <c>Integer</c>, ...),
        /// always with the invariant culture. A digital state converts to its name for <c>String</c>, else to its code.
        /// </summary>
        public static object ConvertValue(JToken value, string type)
        {
            if (value == null || value.Type == JTokenType.Null)
            {
                return null;
            }

            if (value is JObject state)
            {
                return type == "String" ? state["Name"]?.ToString() : ConvertValue(state["Value"], type);
            }

            if (value is not JValue scalar)
            {
                return value.ToString(Formatting.None);
            }

            object raw = scalar.Value;
            CultureInfo invariant = CultureInfo.InvariantCulture;
            return type switch
            {
                "Float" => Convert.ToSingle(raw, invariant),
                "Double" => Convert.ToDouble(raw, invariant),
                "Boolean" => ToBoolean(raw),
                "Byte" => Convert.ToByte(raw, invariant),
                "Short" => Convert.ToInt16(raw, invariant),
                "UnsignedShort" => Convert.ToUInt16(raw, invariant),
                "Integer" => Convert.ToInt32(raw, invariant),
                "Long" => Convert.ToInt64(raw, invariant),
                "UnsignedLong" => Convert.ToUInt64(raw, invariant),
                "DateTime" => raw is string text ? ParseTime(text) : Convert.ToDateTime(raw, invariant),
                "String" => raw as string ?? Convert.ToString(raw, invariant),
                _ => raw
            };
        }

        /// <summary>Converts a value into the JSON PI Web API expects in a timed value, independent of the current culture.</summary>
        public static JToken ToPiValue(object value) => value switch
        {
            null => JValue.CreateNull(),
            JToken token => token,
            DateTime time => new JValue(FormatTime(time)),
            _ => JToken.FromObject(value)
        };

        /// <summary>Builds the body of a PI Web API value update.</summary>
        public static JObject ToTimedValue(string timestamp, object value, bool questionable = false)
        {
            var timedValue = new JObject
            {
                ["Timestamp"] = timestamp,
                ["Value"] = ToPiValue(value)
            };

            if (questionable)
            {
                timedValue["Questionable"] = true;
            }

            return timedValue;
        }

        /// <summary>Maps the HTTP status of a PI Web API response to an OPC UA status code.</summary>
        public static uint ToStatusCode(HttpStatusCode status)
        {
            int code = (int)status;
            if (code is >= 200 and < 300 && status != HttpStatusCode.MultiStatus)
            {
                return StatusCodes.Good.Code;
            }

            return status switch
            {
                HttpStatusCode.BadRequest => StatusCodes.BadInvalidArgument.Code,
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => StatusCodes.BadUserAccessDenied.Code,
                HttpStatusCode.NotFound => StatusCodes.BadNodeIdUnknown.Code,
                HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => StatusCodes.BadTimeout.Code,
                HttpStatusCode.Conflict => StatusCodes.BadNotSupported.Code,
                HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable => StatusCodes.BadNoCommunication.Code,
                _ => StatusCodes.BadUnexpectedError.Code
            };
        }

        private static bool ToBoolean(object raw) => raw switch
        {
            bool flag => flag,
            string text when text.Trim() == "1" => true,
            string text when text.Trim() == "0" => false,
            string text => bool.Parse(text.Trim()),
            _ => Convert.ToDouble(raw, CultureInfo.InvariantCulture) != 0
        };
    }
}
