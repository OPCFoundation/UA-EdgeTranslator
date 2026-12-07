namespace Opc.Ua.Edge.Translator.Suggestions
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Text.RegularExpressions;

    /// <summary>A kind of asset, recognised by its vocabulary, and the words its companion models use.</summary>
    /// <param name="Name">Shown to the user, e.g. "energy meter".</param>
    /// <param name="Triggers">Canonical tokens that identify the kind of asset.</param>
    /// <param name="ModelHints">Tokens found in the namespace URIs of companion models for it.</param>
    public sealed record AssetCategory(string Name, IReadOnlyList<string> Triggers, IReadOnlyList<string> ModelHints);

    /// <summary>
    /// The text analysis behind projection suggestions: splits names such as
    /// "VoltageL1-N", "AcPeDataType" or "http://opcfoundation.org/UA/PNEM/" into canonical
    /// tokens (synonyms, units and electrical phases folded together), so a WoT property
    /// can be compared with the fields of OPC UA types and with companion model URIs.
    /// </summary>
    public static class ProjectionVocabulary
    {
        private static readonly Regex s_separators = new(@"[^\p{L}\p{N}]+", RegexOptions.Compiled);

        // Splits camelCase and PascalCase ("VoltageL1" -> "Voltage", "L1"; "PACType" -> "PAC", "Type").
        private static readonly Regex s_camelCase = new(@"(?<=\p{Ll})(?=\p{Lu})|(?<=\p{Lu})(?=\p{Lu}\p{Ll})", RegexOptions.Compiled);

        private static readonly Regex s_phase = new(@"^(?:l(?<p>[1-3])|line(?<p>[1-3])|ph(?<p>[1-3abc])|phase(?<p>[1-3abc]))$", RegexOptions.Compiled);

        // ISA-5.1 instrument tags of process plants: "FT101", "PIC-201", "LT_301A" (measured
        // variable, function, loop number). Letters that are often something else ("AI01" is an
        // analog input, "PS01" a power supply) are left out.
        private static readonly Regex s_instrumentTag = new(@"^(?<v>[ftlp])(?:t|i|ic|ir|irc|cv|v|e|y)(?<n>\d{2,}[a-z]?)?$", RegexOptions.Compiled);

        private static readonly Regex s_loopNumber = new(@"^\d{2,}[a-z]?$", RegexOptions.Compiled);

        private static readonly Dictionary<string, string> s_synonyms = new(StringComparer.Ordinal)
        {
            ["temp"] = "temperature", ["tmp"] = "temperature", ["temperatur"] = "temperature",
            ["hum"] = "humidity", ["humid"] = "humidity", ["rh"] = "humidity",
            ["volt"] = "voltage", ["volts"] = "voltage",
            ["curr"] = "current", ["amp"] = "current", ["amps"] = "current", ["ampere"] = "current", ["amperes"] = "current",
            ["pwr"] = "power", ["watt"] = "power", ["watts"] = "power", ["kw"] = "power",
            ["kwh"] = "energy", ["wh"] = "energy",
            ["freq"] = "frequency", ["hz"] = "frequency",
            ["press"] = "pressure", ["pres"] = "pressure",
            ["spd"] = "speed", ["rpm"] = "speed", ["velocity"] = "speed",
            ["pos"] = "position",
            ["lvl"] = "level",
            ["cnt"] = "count", ["counter"] = "count", ["parts"] = "count",
            ["scrap"] = "defective", ["reject"] = "defective", ["rejected"] = "defective", ["defect"] = "defective", ["bad"] = "defective",
            ["stat"] = "status", ["state"] = "status",
            ["err"] = "error", ["fault"] = "error",
            ["alm"] = "alarm",
            ["sp"] = "setpoint", ["setpt"] = "setpoint",
            ["ver"] = "version",
            ["mfr"] = "manufacturer", ["vendor"] = "manufacturer", ["manuf"] = "manufacturer",
            ["sn"] = "serial", ["serialno"] = "serial",
            ["lux"] = "illuminance", ["brightness"] = "illuminance",
            ["pf"] = "powerfactor",
            ["rfid"] = "rfid",
            ["evse"] = "charging",
            ["thermostat"] = "hvac",
        };

        private static readonly HashSet<string> s_stopWords = new(StringComparer.Ordinal)
        {
            "value", "val", "the", "of", "an", "and", "or", "for", "to", "in", "on", "at", "by", "with",
            "data", "type", "get", "set", "is", "act", "actual", "present", "property", "variable", "var",
            "main", "gvl", "global", "http", "https", "www", "org", "com", "net", "ua", "opcfoundation", "urn",
            "thing", "tm", "model", "description", "info",
        };

        private static readonly Dictionary<string, string> s_units = new(StringComparer.Ordinal)
        {
            ["v"] = "voltage", ["mv"] = "voltage", ["kv"] = "voltage",
            ["a"] = "current", ["ma"] = "current", ["ka"] = "current",
            ["w"] = "power", ["kw"] = "power", ["mw"] = "power", ["va"] = "power", ["kva"] = "power", ["var"] = "power", ["kvar"] = "power",
            ["wh"] = "energy", ["kwh"] = "energy", ["mwh"] = "energy",
            ["hz"] = "frequency",
            ["°c"] = "temperature", ["degc"] = "temperature", ["cel"] = "temperature", ["k"] = "temperature", ["°f"] = "temperature",
            ["degf"] = "temperature", ["celsius"] = "temperature", ["fahrenheit"] = "temperature", ["kelvin"] = "temperature",
            ["%rh"] = "humidity",
            ["pa"] = "pressure", ["kpa"] = "pressure", ["hpa"] = "pressure", ["bar"] = "pressure", ["mbar"] = "pressure", ["psi"] = "pressure",
            ["rpm"] = "speed", ["1/min"] = "speed", ["m/s"] = "speed",
            ["lx"] = "illuminance", ["lux"] = "illuminance",
            ["ppm"] = "concentration",
            ["l/min"] = "flow", ["m3/h"] = "flow", ["m³/h"] = "flow",
            ["nm"] = "torque",
            ["kg"] = "weight", ["g"] = "weight",
        };

        // Companion model acronyms, so "http://opcfoundation.org/UA/PNEM/" also reads as an energy model.
        private static readonly Dictionary<string, string[]> s_modelAcronyms = new(StringComparer.Ordinal)
        {
            ["pnem"] = ["energy", "power", "voltage", "current", "measurement", "electrical", "meter"],
            ["energy"] = ["energy", "power", "meter"],
            ["di"] = ["device"],
            ["ia"] = ["industrial", "automation"],
            ["padim"] = ["process", "automation", "device", "measurement", "transmitter", "sensor", "instrument"],
            ["lads"] = ["laboratory", "analytical", "device"],
            ["plcopen"] = ["plc", "controller"],
            ["autoid"] = ["rfid", "identification", "reader"],
            ["isa95"] = ["manufacturing", "production"],
            ["packml"] = ["packaging", "machine", "production"],
            ["machinetool"] = ["machine", "tool", "cnc", "spindle"],
            ["machinery"] = ["machine"],
            ["robotics"] = ["robot"],
            ["pumps"] = ["pump", "flow"],
            ["powertrain"] = ["motor", "drive", "torque", "speed"],
            ["cnc"] = ["cnc", "machine", "tool"],
            ["iolink"] = ["sensor", "iolink"],
            ["mtconnect"] = ["machine", "tool"],
            ["scales"] = ["scale", "weight"],
            ["weihenstephan"] = ["food", "beverage", "packaging", "machine", "production"],
            ["bacnet"] = ["building", "hvac"],
            ["building"] = ["building", "hvac"],
            ["evcharging"] = ["charging"],
            ["ocpp"] = ["charging"],
        };

        // Words that are not the same but name the same thing in a field: a PLC's "FAULT_Code"
        // is a companion model's "AlarmCode", a recipe identifies the product being made.
        private static readonly string[][] s_related =
        [
            ["error", "alarm"],
            ["recipe", "product"],
        ];

        // Words that only say a field identifies or numbers something: "Recipe_ID" sharing just
        // "id" with a counter's "ID" says little about either.
        private static readonly HashSet<string> s_weakTokens = new(StringComparer.Ordinal) { "id", "name", "number", "index", "nr" };

        /// <summary>Kinds of assets the suggestion recognises, most specific first.</summary>
        public static IReadOnlyList<AssetCategory> Categories { get; } =
        [
            new("energy meter", ["voltage", "current", "power", "energy", "frequency", "powerfactor", "meter"], ["pnem", "energy", "power", "measurement", "electrical", "meter"]),
            new("charging station", ["charging", "connector", "ocpp", "charger"], ["charging", "ev", "ocpp"]),
            new("motor or drive", ["speed", "torque", "motor", "drive", "inverter"], ["powertrain", "drive", "motor", "machinery"]),
            new("pump", ["pump", "flow"], ["pumps", "pump"]),
            new("PLC or controller", ["plc", "cpu", "task", "program", "twincat", "runtime", "controller"], ["plcopen", "plc", "ia", "di"]),
            new("robot", ["robot", "joint", "gripper"], ["robotics", "robot"]),
            new("machine tool", ["spindle", "cnc", "feed", "tool"], ["machinetool", "cnc", "machinery"]),
            new("packaging machine", ["packaging", "package", "packer", "wrapper", "palletizer", "depalletizer", "shrink", "labeler", "filler", "capper", "cartoner", "carton", "bottle"], ["packml", "packaging", "weihenstephan", "machine"]),
            new("food and beverage production", ["food", "beverage", "mixer", "oven", "depositor", "batch", "recipe", "cip", "brew", "bake", "dough", "pasteurizer", "chocolate"], ["weihenstephan", "food", "beverage", "packml", "packaging"]),
            new("chemical, oil or gas process plant", ["chemical", "petrochemical", "oil", "gas", "refinery", "reactor", "distillation", "column", "separator", "wellhead", "pipeline", "compressor", "vessel", "tank", "process", "instrument", "transmitter", "analyzer", "level", "flare"], ["padim", "process", "automation", "transmitter", "instrument", "measurement"]),
            new("HVAC or building device", ["setpoint", "fan", "valve", "damper", "hvac", "heating", "cooling"], ["building", "bacnet", "hvac"]),
            new("lighting", ["lamp", "light", "dimmer", "illuminance"], ["lighting", "building"]),
            new("scale", ["weight", "scale", "weighing"], ["scales", "weighing"]),
            new("RFID or identification device", ["rfid", "barcode", "reader"], ["autoid", "rfid"]),
            new("environmental sensor", ["temperature", "humidity", "co2", "pressure", "illuminance", "concentration", "sensor"], ["sensor", "measurement", "padim", "di", "environment"]),
        ];

        /// <summary>
        /// Splits <paramref name="text"/> into canonical lower-case tokens: separators and
        /// camelCase boundaries split, synonyms fold ("temp" -> "temperature"), stop words
        /// and single letters drop, and electrical phases normalise ("L1", "PhaseA" -> "phase1";
        /// "L1-L2" -> "phase12").
        /// </summary>
        public static List<string> Tokenize(string text)
        {
            List<string> tokens = [];
            if (string.IsNullOrWhiteSpace(text))
            {
                return tokens;
            }

            List<string> raw = [];
            foreach (string part in s_separators.Split(text))
            {
                if (part.Length == 0)
                {
                    continue;
                }

                foreach (string piece in s_camelCase.Split(part))
                {
                    if (piece.Length > 0)
                    {
                        raw.Add(piece.ToLowerInvariant());
                    }
                }
            }

            List<char> phases = [];
            for (int i = 0; i < raw.Count; i++)
            {
                string token = raw[i];

                if (token is "phase" or "ph" or "line" && i + 1 < raw.Count && TryPhase(raw[i + 1], out char next))
                {
                    phases.Add(next);
                    i++;
                    continue;
                }

                Match phase = s_phase.Match(token);
                if (phase.Success && TryPhase(phase.Groups["p"].Value, out char index))
                {
                    phases.Add(index);
                    continue;
                }

                // "FT101" or "FT-101": a flow instrument; a bare "FT" may be feet, so it needs its loop number.
                Match instrument = s_instrumentTag.Match(token);
                if (instrument.Success && (instrument.Groups["n"].Success || (i + 1 < raw.Count && s_loopNumber.IsMatch(raw[i + 1]))))
                {
                    tokens.Add(instrument.Groups["v"].Value switch
                    {
                        "f" => "flow",
                        "t" => "temperature",
                        "l" => "level",
                        _ => "pressure"
                    });
                    tokens.Add("instrument");
                    if (!instrument.Groups["n"].Success)
                    {
                        i++;
                    }

                    continue;
                }

                string canonical = Canonical(token);
                if (canonical == "factor" && tokens.Count > 0 && tokens[^1] == "power")
                {
                    tokens[^1] = "powerfactor";
                    continue;
                }

                if (canonical != null)
                {
                    tokens.Add(canonical);
                }
            }

            // One phase is a phase quantity; two are a line-to-line quantity, which matches
            // neither of its phases.
            List<char> distinct = phases.Distinct().ToList();
            if (distinct.Count == 1)
            {
                tokens.Add("phase" + distinct[0]);
            }
            else if (distinct.Count > 1)
            {
                tokens.Add("phase" + new string(distinct.OrderBy(c => c).ToArray()));
            }

            return tokens;
        }

        /// <summary>
        /// Tokens of a field or variable name. A field named by a single phase letter or number
        /// (the "A", "B", "C" of a three-phase structure) is that phase; placeholder brackets
        /// such as "&lt;MeasurementValue&gt;" are ignored.
        /// </summary>
        public static List<string> TokenizeField(string name)
        {
            string trimmed = (name ?? string.Empty).Trim().Trim('<', '>');
            if (trimmed.Length == 1 && TryPhase(trimmed.ToLowerInvariant(), out char phase))
            {
                return ["phase" + phase];
            }

            // "A_b", "B_c", "C_a": the line-to-line fields of a three-phase structure.
            string[] parts = s_separators.Split(trimmed);
            if (parts.Length == 2 && parts.All(p => p.Length == 1))
            {
                List<char> pair = [];
                foreach (string part in parts)
                {
                    if (TryPhase(part.ToLowerInvariant(), out char index))
                    {
                        pair.Add(index);
                    }
                }

                if (pair.Count == 2 && pair[0] != pair[1])
                {
                    return ["phase" + new string(pair.OrderBy(c => c).ToArray())];
                }
            }

            // "WSAlarmCode": the Weihenstephan Standards prefix their variables with "WS".
            List<string> tokens = Tokenize(trimmed);
            if (tokens.Count > 1 && tokens[0] == "ws")
            {
                tokens.RemoveAt(0);
            }

            return tokens;
        }

        /// <summary>True when two different tokens name the same thing in a field, e.g. "error" and "alarm".</summary>
        public static bool AreRelated(string a, string b)
            => !string.Equals(a, b, StringComparison.Ordinal)
            && s_related.Any(group => group.Contains(a, StringComparer.Ordinal) && group.Contains(b, StringComparer.Ordinal));

        /// <summary>True for a token that only identifies or numbers something, e.g. "id".</summary>
        public static bool IsWeak(string token) => token != null && s_weakTokens.Contains(token);

        /// <summary>The quantity a unit measures ("kWh" -> "energy"), or null when unknown.</summary>
        public static string UnitQuantity(string unit)
        {
            if (string.IsNullOrWhiteSpace(unit))
            {
                return null;
            }

            string key = unit.Trim().ToLowerInvariant();
            foreach (string prefix in new[] { "unit:", "om:", "qudt:" })
            {
                if (key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    key = key[prefix.Length..];
                }
            }

            return s_units.TryGetValue(key, out string quantity) ? quantity
                : s_synonyms.TryGetValue(key, out string synonym) ? synonym
                : null;
        }

        /// <summary>
        /// Tokens of a companion model namespace URI, with the meaning of well-known acronyms:
        /// "http://opcfoundation.org/UA/PNEM/" yields "pnem", "energy", "power", ...
        /// </summary>
        public static HashSet<string> ModelTokens(string namespaceUri)
        {
            HashSet<string> tokens = new(StringComparer.Ordinal);
            if (string.IsNullOrWhiteSpace(namespaceUri))
            {
                return tokens;
            }

            string text = namespaceUri;
            if (Uri.TryCreate(namespaceUri, UriKind.Absolute, out Uri uri) && !string.IsNullOrEmpty(uri.Host))
            {
                // The path names the model; the host is mostly the publisher.
                text = uri.AbsolutePath + " " + (uri.Host.Contains("opcfoundation", StringComparison.OrdinalIgnoreCase) ? string.Empty : uri.Host);
            }

            List<string> words = Tokenize(text);

            // "MachineTool", "PlcOpen" and "AutoID" are split by Tokenize; join adjacent pairs
            // too so the acronym table also recognises them.
            int count = words.Count;
            for (int i = 0; i + 1 < count; i++)
            {
                words.Add(words[i] + words[i + 1]);
            }

            foreach (string word in words)
            {
                tokens.Add(word);
                if (s_modelAcronyms.TryGetValue(word, out string[] meaning))
                {
                    tokens.UnionWith(meaning);
                }
            }

            return tokens;
        }

        /// <summary>
        /// How well a property's WoT type fits an OPC UA data type, between 0 and 1. An
        /// unknown side counts as a fit.
        /// </summary>
        public static double TypeCompatibility(string wotType, string dataType)
        {
            if (string.IsNullOrEmpty(wotType) || string.IsNullOrEmpty(dataType))
            {
                return 1.0;
            }

            bool structured = dataType.StartsWith("nsu=", StringComparison.Ordinal) || dataType.StartsWith("ns=", StringComparison.Ordinal);
            bool isFloat = dataType is "Float" or "Double" or "Decimal" or "Number" or "Duration";
            bool isInteger = dataType is "Int16" or "Int32" or "Int64" or "UInt16" or "UInt32" or "UInt64" or "Byte" or "SByte" or "Integer" or "UInteger";
            bool isBoolean = dataType == "Boolean";
            bool isText = dataType is "String" or "LocalizedText" or "ByteString" or "DateTime" or "UtcTime" or "QualifiedName" or "Guid";

            return wotType switch
            {
                "number" => isFloat || isInteger ? 1.0 : isBoolean ? 0.3 : isText ? 0.4 : structured ? 0.6 : 0.8,
                "integer" => isInteger ? 1.0 : isFloat ? 0.85 : isBoolean ? 0.5 : isText ? 0.4 : structured ? 0.6 : 0.8,
                "boolean" => isBoolean ? 1.0 : isInteger ? 0.6 : 0.3,
                "string" => isText ? 1.0 : isFloat || isInteger ? 0.4 : isBoolean ? 0.3 : structured ? 0.6 : 0.8,
                "object" => structured ? 1.0 : 0.5,
                _ => 0.9
            };
        }

        private static string Canonical(string token)
        {
            if (token.Length < 2 && !char.IsDigit(token[0]))
            {
                return null;
            }

            if (s_synonyms.TryGetValue(token, out string synonym))
            {
                return synonym;
            }

            // Crude plural folding: "voltages" -> "voltage", but not "status" or "axis".
            if (token.Length > 4 && token.EndsWith('s') && !token.EndsWith("ss", StringComparison.Ordinal)
                && !token.EndsWith("us", StringComparison.Ordinal) && !token.EndsWith("is", StringComparison.Ordinal))
            {
                token = token[..^1];
                if (s_synonyms.TryGetValue(token, out synonym))
                {
                    return synonym;
                }
            }

            return s_stopWords.Contains(token) || token.All(char.IsDigit) ? null : token;
        }

        private static bool TryPhase(string token, out char phase)
        {
            phase = token switch
            {
                "1" or "a" => '1',
                "2" or "b" => '2',
                "3" or "c" => '3',
                _ => '\0'
            };

            return phase != '\0';
        }
    }
}
