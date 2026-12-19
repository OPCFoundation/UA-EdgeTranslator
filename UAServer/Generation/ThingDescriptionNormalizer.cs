namespace Opc.Ua.Edge.Translator.Generation
{
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections.Generic;
    using System.Linq;

    /// <summary>What a Thing Description is generated for.</summary>
    public sealed record ThingDescriptionRequest(string AssetName, string Endpoint, string Manufacturer, string Model, string Revision = null)
    {
        /// <summary>Manufacturer, model and revision, e.g. "Siemens SENTRON PAC4200 V3.2".</summary>
        public string Product => string.Join(" ", new[] { Manufacturer, Model, Revision }.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()));
    }

    /// <summary>
    /// Normalizes a generated Thing Description for the asset it is generated for and checks
    /// every form with the protocol driver that will onboard it.
    /// </summary>
    public static class ThingDescriptionNormalizer
    {
        public const string TdContext = "https://www.w3.org/2022/wot/td/v1.1";

        private const string ThingModelType = "tm:ThingModel";
        private const string ProjectionPrefix = "uav:";
        private const string CompanionNamespacePrefix = "http://opcfoundation.org/UA/";
        private const int MaxErrors = 25;

        private static readonly string[] s_headerKeys = ["@context", "id", "securityDefinitions", "security", "@type", "name", "base", "title", "description"];

        /// <summary>
        /// Sets the name, id and base of <paramref name="td"/> for <paramref name="request"/>, makes it a
        /// Thing Description rather than a Thing Model, adds the binding prefixes of
        /// <paramref name="example"/> to its @context and defaults its title and security.
        /// Projection terms are removed: projections are made later, on the OPC UA Mappings page.
        /// Returns the normalized document, with its header terms first.
        /// </summary>
        public static JObject Normalize(JObject td, ThingDescriptionRequest request, JObject example)
        {
            ArgumentNullException.ThrowIfNull(td);
            ArgumentNullException.ThrowIfNull(request);

            RemoveProjections(td);

            td["name"] = request.AssetName;
            td["id"] = ThingDescriptionId.FromAssetName(request.AssetName);
            td["base"] = BaseFor(request.Endpoint, example?["base"]?.Type == JTokenType.String ? (string)example["base"] : null);

            if (td["title"]?.Type != JTokenType.String || string.IsNullOrWhiteSpace((string)td["title"]))
            {
                td["title"] = string.IsNullOrEmpty(request.Product) ? request.AssetName : request.Product;
            }

            List<string> types = Strings(td["@type"]).Where(t => !string.Equals(t, ThingModelType, StringComparison.Ordinal)).ToList();
            td["@type"] = new JArray(types.Count == 0 ? ["Thing"] : types.ToArray());

            if (td["securityDefinitions"] is not JObject definitions || !definitions.HasValues)
            {
                td["securityDefinitions"] = new JObject { ["nosec_sc"] = new JObject { ["scheme"] = "nosec" } };
                td["security"] = new JArray("nosec_sc");
            }
            else if (!Strings(td["security"]).Any())
            {
                td["security"] = new JArray(definitions.Properties().First().Name);
            }

            JObject prefixes = new();
            foreach (JObject entries in Contexts(example).Concat(Contexts(td)).OfType<JObject>())
            {
                foreach (JProperty entry in entries.Properties())
                {
                    // The example's binding prefixes win over the agent's own.
                    if (prefixes[entry.Name] == null)
                    {
                        prefixes[entry.Name] = entry.Value.DeepClone();
                    }
                }
            }

            td["@context"] = prefixes.HasValues ? new JArray(TdContext, prefixes) : new JArray(TdContext);

            JObject ordered = new();
            foreach (string key in s_headerKeys)
            {
                if (td[key] != null)
                {
                    ordered[key] = td[key].DeepClone();
                }
            }

            foreach (JProperty rest in td.Properties().Where(p => !s_headerKeys.Contains(p.Name, StringComparer.Ordinal)))
            {
                ordered[rest.Name] = rest.Value.DeepClone();
            }

            return ordered;
        }

        /// <summary>
        /// Removes the projection terms (uav:mapToNodeId, uav:mapToType, uav:mapByFieldPath) and the
        /// companion-specification namespaces they need from <paramref name="td"/>.
        /// </summary>
        public static void RemoveProjections(JObject td)
        {
            ArgumentNullException.ThrowIfNull(td);

            foreach (JProperty projection in td.Descendants().OfType<JProperty>().Where(p => p.Name.StartsWith(ProjectionPrefix, StringComparison.Ordinal)).ToList())
            {
                projection.Remove();
            }

            if (td["@context"] is JArray context)
            {
                foreach (JObject entries in context.OfType<JObject>().ToList())
                {
                    foreach (JProperty entry in entries.Properties()
                        .Where(p => p.Value.Type == JTokenType.String && ((string)p.Value).StartsWith(CompanionNamespacePrefix, StringComparison.OrdinalIgnoreCase))
                        .ToList())
                    {
                        entry.Remove();
                    }

                    if (!entries.HasValues)
                    {
                        entries.Remove();
                    }
                }
            }
        }

        /// <summary>
        /// Checks that <paramref name="td"/> is a Thing Description <paramref name="driver"/> can
        /// onboard: it parses, has no {{placeholders}}, has at least one property or event with a
        /// form, and the driver accepts every form. Returns the problems, empty when there are none.
        /// </summary>
        public static IReadOnlyList<string> Validate(JObject td, IProtocolDriver driver, out ThingDescription parsed)
        {
            ArgumentNullException.ThrowIfNull(td);
            ArgumentNullException.ThrowIfNull(driver);

            parsed = null;
            List<string> errors = new();

            if (td.ToString(Formatting.None).Contains("{{", StringComparison.Ordinal))
            {
                errors.Add("Replace every {{placeholder}} with a real value.");
            }

            try
            {
                parsed = td.ToObject<ThingDescription>();
            }
            catch (JsonException ex)
            {
                errors.Add("It is not a valid Thing Description: " + ex.Message);
                return errors;
            }

            if (parsed == null)
            {
                errors.Add("It is not a valid Thing Description.");
                return errors;
            }

            int dataPoints = 0;
            foreach (KeyValuePair<string, Property> property in parsed.Properties ?? new())
            {
                if (property.Value?.Forms == null || property.Value.Forms.Length == 0)
                {
                    if (property.Value?.Const == null)
                    {
                        errors.Add($"Property '{property.Key}' has neither a form nor a const value.");
                    }

                    continue;
                }

                dataPoints++;
                CheckForms(parsed, driver, "Property", property.Key, property.Value.Forms, createTag: true, errors);
            }

            foreach (KeyValuePair<string, TDEvent> tdEvent in parsed.Events ?? new())
            {
                if (tdEvent.Value?.Forms == null || tdEvent.Value.Forms.Length == 0)
                {
                    errors.Add($"Event '{tdEvent.Key}' has no form.");
                    continue;
                }

                dataPoints++;
                CheckForms(parsed, driver, "Event", tdEvent.Key, tdEvent.Value.Forms, createTag: true, errors);
            }

            foreach (KeyValuePair<string, TDAction> action in parsed.Actions ?? new())
            {
                if (action.Value?.Forms == null || action.Value.Forms.Length == 0)
                {
                    errors.Add($"Action '{action.Key}' has no form.");
                    continue;
                }

                CheckForms(parsed, driver, "Action", action.Key, action.Value.Forms, createTag: false, errors);
            }

            if (dataPoints == 0)
            {
                errors.Add("Add at least one property with a form (for LoRaWAN, an event with an uplink form).");
            }

            if (errors.Count > MaxErrors)
            {
                int more = errors.Count - MaxErrors;
                errors.RemoveRange(MaxErrors, more);
                errors.Add($"... and {more} more problem(s).");
            }

            return errors;
        }

        /// <summary>The number of properties and events with forms in <paramref name="td"/>.</summary>
        public static int CountDataPoints(ThingDescription td) =>
            (td?.Properties?.Count(p => p.Value?.Forms?.Length > 0) ?? 0) + (td?.Events?.Count(e => e.Value?.Forms?.Length > 0) ?? 0);

        private static void CheckForms(ThingDescription td, IProtocolDriver driver, string kind, string name, object[] forms, bool createTag, List<string> errors)
        {
            foreach (object form in forms)
            {
                if (form is not JObject formObject)
                {
                    errors.Add($"{kind} '{name}': a form must be a JSON object.");
                    continue;
                }

                if (formObject["href"]?.Type != JTokenType.String || string.IsNullOrWhiteSpace((string)formObject["href"]))
                {
                    errors.Add($"{kind} '{name}': a form has no href.");
                    continue;
                }

                if (!createTag)
                {
                    continue;
                }

                try
                {
                    driver.CreateTag(td, form, td.Name, 1, name, null, null);
                }
                catch (Exception ex)
                {
                    errors.Add($"{kind} '{name}': the {driver.Scheme} driver rejects its form: {ex.Message}");
                }
            }
        }

        private static string BaseFor(string endpoint, string exampleBase)
        {
            string trimmed = endpoint?.Trim() ?? string.Empty;
            return exampleBase != null && exampleBase.EndsWith('/') && !trimmed.EndsWith('/') ? trimmed + "/" : trimmed;
        }

        private static IEnumerable<string> Strings(JToken token) => token switch
        {
            JValue value when value.Type == JTokenType.String => [(string)value],
            JArray array => array.Where(t => t.Type == JTokenType.String).Select(t => (string)t),
            _ => []
        };

        private static IEnumerable<JToken> Contexts(JObject td) => td?["@context"] switch
        {
            JArray array => array,
            JObject entries => [entries],
            _ => []
        };
    }
}
