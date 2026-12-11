namespace Opc.Ua.Edge.Translator.Generation
{
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections.Generic;
    using System.ComponentModel;
    using System.Linq;
    using System.Threading.Tasks;

    /// <summary>
    /// The tools of the GitHub Copilot agent that generates a Thing Description: it reads the
    /// example of the asset's protocol binding and submits Thing Descriptions, which are
    /// normalized and checked with the protocol driver until one is accepted.
    /// </summary>
    public sealed class ThingDescriptionAgentTools
    {
        private readonly ThingDescriptionRequest _request;
        private readonly IProtocolDriver _driver;
        private readonly IProgress<string> _progress;
        private readonly JObject _example;

        public ThingDescriptionAgentTools(ThingDescriptionRequest request, IProtocolDriver driver, IProgress<string> progress = null)
        {
            _request = request ?? throw new ArgumentNullException(nameof(request));
            _driver = driver ?? throw new ArgumentNullException(nameof(driver));
            _progress = progress;
            _example = BindingExamples.Get(driver.Scheme);
        }

        /// <summary>The accepted Thing Description, indented; null until one is accepted.</summary>
        public string AcceptedJson { get; private set; }

        /// <summary>The number of properties and events with forms in the accepted Thing Description.</summary>
        public int DataPointCount { get; private set; }

        /// <summary>Why the agent could not describe the asset, when it said so.</summary>
        public string UnknownDeviceReason { get; private set; }

        /// <summary>The problems with the last rejected submission.</summary>
        public IReadOnlyList<string> LastErrors { get; private set; } = [];

        public int Submissions { get; private set; }

        [Description("Returns an example Thing Description of the protocol binding the asset uses, and the base URI the asset will get. Follow the example's @context prefixes, form layout and binding terms exactly.")]
        public Task<string> GetBindingExampleAsync()
        {
            _progress?.Report($"Reading the {_driver.Scheme} binding example\u2026");

            string baseUri = ThingDescriptionNormalizer.Normalize(new JObject(), _request, _example)["base"]?.ToString();
            if (_example == null)
            {
                return Task.FromResult($"The asset's base is {baseUri}. There is no example for the {_driver.Scheme} binding: give each property one form with href (relative to base), op, type (an xsd: data type) and pollingTime (ms).");
            }

            return Task.FromResult($"The asset's base is {baseUri}; hrefs are relative to it. Example of the {_driver.Scheme} binding (cut down to a few affordances):\n{_example.ToString(Formatting.Indented)}");
        }

        [Description("Submits the complete Thing Description as one JSON document. name, id and base are set for you. Every form is checked with the protocol driver. Returns 'Accepted', or the problems to fix before submitting the complete document again.")]
        public Task<string> SubmitThingDescriptionAsync(
            [Description("The complete Thing Description JSON document.")] string thingDescription)
        {
            Submissions++;
            _progress?.Report(Submissions == 1 ? "Checking the Thing Description\u2026" : $"Checking the corrected Thing Description (attempt {Submissions})\u2026");

            JObject td;
            try
            {
                td = JObject.Parse(thingDescription ?? string.Empty);
            }
            catch (JsonException ex)
            {
                LastErrors = ["It is not a JSON object: " + ex.Message];
                return Task.FromResult("Rejected. " + LastErrors[0]);
            }

            JObject normalized = ThingDescriptionNormalizer.Normalize(td, _request, _example);
            IReadOnlyList<string> errors = ThingDescriptionNormalizer.Validate(normalized, _driver, out ThingDescription parsed);
            if (errors.Count > 0)
            {
                LastErrors = errors;
                _progress?.Report($"The Thing Description has {errors.Count} problem(s); the agent is fixing them\u2026");
                return Task.FromResult("Rejected. Fix these problems and submit the complete document again:\n- " + string.Join("\n- ", errors));
            }

            LastErrors = [];
            AcceptedJson = normalized.ToString(Formatting.Indented);
            DataPointCount = ThingDescriptionNormalizer.CountDataPoints(parsed);
            int actions = parsed.Actions?.Count ?? 0;
            _progress?.Report($"Accepted a Thing Description with {DataPointCount} data point(s).");

            return Task.FromResult($"Accepted with {DataPointCount} data point(s) and {actions} action(s). Finish with one short sentence naming the asset and where its data point map comes from.");
        }

        [Description("Reports that you do not know the asset well enough to describe its data points without guessing, e.g. because the manufacturer or model is unknown to you.")]
        public Task<string> ReportUnknownDeviceAsync(
            [Description("What you do not know, in one sentence.")] string reason)
        {
            UnknownDeviceReason = string.IsNullOrWhiteSpace(reason) ? "The agent does not know this asset." : reason.Trim();
            return Task.FromResult("Noted. Stop here.");
        }
    }
}
