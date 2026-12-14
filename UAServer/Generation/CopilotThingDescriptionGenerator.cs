namespace Opc.Ua.Edge.Translator.Generation
{
    using Microsoft.Copilot;
    using Microsoft.Extensions.AI;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Suggestions;
    using Serilog;
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Runtime.CompilerServices;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>The outcome of generating a Thing Description; Model is the model(s) the GitHub Copilot agent ran on, as reported by the Copilot runtime.</summary>
    public sealed record ThingDescriptionGenerationResult(bool Succeeded, string Json, int DataPointCount, string Summary, string Error, string Model = null)
    {
        public static ThingDescriptionGenerationResult Failed(string error) => new(false, null, 0, null, error);
    }

    /// <summary>Generates the Thing Description of an asset its protocol driver cannot browse.</summary>
    public interface IThingDescriptionGenerator
    {
        /// <summary>True when the generator can run; otherwise <paramref name="reason"/> says why not.</summary>
        bool IsAvailable(out string reason);

        /// <summary>Generates the Thing Description for <paramref name="request"/>, checked with <paramref name="driver"/>.</summary>
        Task<ThingDescriptionGenerationResult> GenerateAsync(ThingDescriptionRequest request, IProtocolDriver driver, IProgress<string> progress, CancellationToken cancellationToken);
    }

    /// <summary>
    /// Generates the Thing Description of a fixed-function asset from its make and model with a
    /// GitHub Copilot agent (GitHub Copilot SDK), following the LLM prompt of the README
    /// ("Generating a Thing Description for a Fixed-Function Asset", option B). The agent writes the
    /// data points from what it knows of the vendor's documentation and works through
    /// <see cref="ThingDescriptionAgentTools"/>, which check every form with the protocol driver.
    /// It needs the same configuration as the projection agent: COPILOT_GITHUB_TOKEN, the Copilot
    /// CLI (COPILOT_CLI_PATH or copilot on the PATH) and optionally COPILOT_MODEL.
    /// </summary>
    public sealed class CopilotThingDescriptionGenerator : IThingDescriptionGenerator
    {
        private const int MaxToolTurns = 20;

        private static readonly TimeSpan s_timeout = TimeSpan.FromMinutes(5);

        internal const string SystemPrompt =
            "You are an industrial connectivity engineer. You write W3C WoT 1.1 Thing Descriptions for the OPC Foundation UA Edge Translator, for fixed-function assets (power meters, drives, gateways, sensors, controllers, building automation devices) " +
            "whose protocol cannot list their data points, from what you know of the asset's user or communication manual: its register, object, group address or payload map, with data types, units and scaling factors.\n" +
            "Work only with the tools. Steps:\n" +
            "1. Call get_binding_example and follow its @context prefixes, form layout and binding terms exactly.\n" +
            "2. Write the Thing Description: \"@context\" [\"https://www.w3.org/2022/wot/td/v1.1\", {the binding prefixes of the example}], \"@type\" [\"Thing\"], " +
            "\"securityDefinitions\" {\"nosec_sc\": {\"scheme\": \"nosec\"}} and \"security\" [\"nosec_sc\"] unless the example uses another scheme, \"title\" the product name, and a \"description\" naming the manual you used. name, id and base are set for you. " +
            "For each data point of the manual's table emit one entry under \"properties\" with type (number, integer, boolean or string), unit when known, readOnly, observable true, a short description, and one form whose binding terms match the example. " +
            "Use the original names from the manual as property keys, replacing spaces with underscores. Do not add uav:mapToNodeId, uav:mapToType or uav:mapByFieldPath: projections onto OPC UA types are made later.\n" +
            "3. Call submit_thing_description with the complete JSON document. If it is rejected, fix every problem and submit the complete document again until it is accepted.\n" +
            "Rules:\n" +
            "- Do not invent data points that are not in the manual. If a value is unclear, omit the data point rather than guessing. Prefer the most important measurements, status and configuration values, at most 60 data points.\n" +
            "- If you do not know this asset well enough to list its data points, call report_unknown_device instead of guessing.\n" +
            "Binding notes:\n" +
            "- modbus+tcp and modbus+rtu: href \"<address>?quantity=<number of 16-bit registers>\", where address is the 0-based register address sent on the wire (register 40001 or 30001 is address 0, 40101 is 100); " +
            "modv:entity HoldingRegister, InputRegister, Coil or DiscreteInput; modv:type xsd:short or xsd:unsignedShort (16-bit, quantity=1), xsd:integer, xsd:unsignedInt or xsd:float (32-bit, quantity=2), xsd:long, xsd:unsignedLong or xsd:double (64-bit, quantity=4), xsd:boolean or xsd:string; " +
            "the quantity must match the type width. Manuals often call 32-bit values long or unsigned long: use xsd:integer or xsd:unsignedInt for those, and xsd:long or xsd:unsignedLong only for 64-bit values of 4 registers; " +
            "modv:mostSignificantByte and modv:mostSignificantWord for the byte and word order (big endian ABCD: both true; word swapped CDAB: modv:mostSignificantByte true, modv:mostSignificantWord false); modv:pollingTime in ms; modv:multiplier when the manual gives a scaling factor.\n" +
            "- http: href is the path relative to base, type an xsd: data type, pollingTime in ms.\n" +
            "- knx: href is a group address main/middle/sub, knxv:dpt the datapoint type (e.g. 1.001, 5.001, 9.001), knxv:statusAddress for the status group address, knxv:pollingTime. Group addresses are assigned in the ETS project, not by the device: " +
            "use the device's communication objects with the group addresses of the manual's application example, and say in your summary that they must be replaced with those of the ETS project.\n" +
            "- mcp (Mitsubishi MELSEC MC protocol): href \"./<device><number>:<type>\" (e.g. ./D100:REAL, ./M0:BOOL), mcpv:type, contentType application/octet-stream, mcpv:pollingTime. " +
            "The data of a programmable controller depends on its program: describe only the documented system data (special relays and registers for operating state, errors and clock) and say in your summary that program data must be added.\n" +
            "- lorawan: describe the uplink readings as \"events\" whose data schema has the value type, each with an uplink form decoding the payload: lorav:byteOffset, lorav:byteLength, lorav:wireType, lorav:endian, lorav:divisor or lorav:multiplier, lorav:bitmask; follow the vendor's payload decoder.\n" +
            "- matter: href is the attribute id of the cluster, type an xsd: data type, pollingTime in ms.\n" +
            "Finish with one short sentence naming the asset and the manual its data point map comes from.";

        public bool IsAvailable(out string reason)
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(CopilotProjectionAgent.TokenVariable)))
            {
                reason = $"Set {CopilotProjectionAgent.TokenVariable} to let a GitHub Copilot agent generate Thing Descriptions.";
                return false;
            }

            if (CopilotProjectionAgent.ResolveCliPath() is null)
            {
                reason = $"The GitHub Copilot CLI was not found; install it or set {CopilotProjectionAgent.CliPathVariable}.";
                return false;
            }

            reason = null;
            return true;
        }

        public async Task<ThingDescriptionGenerationResult> GenerateAsync(ThingDescriptionRequest request, IProtocolDriver driver, IProgress<string> progress, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(driver);

            string cliPath = CopilotProjectionAgent.ResolveCliPath() ?? throw new InvalidOperationException("The GitHub Copilot CLI was not found.");

            // A throwaway runtime data home per run, as for the projection agent.
            string baseDirectory = Path.Combine(Path.GetTempPath(), "ua-edge-translator-copilot", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(baseDirectory);
            try
            {
                return await RunAgentAsync(request, driver, progress, cliPath, baseDirectory, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    Directory.Delete(baseDirectory, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Logger.Debug(ex, "Could not delete the GitHub Copilot runtime directory {Directory}.", baseDirectory);
                }
            }
        }

        private static async Task<ThingDescriptionGenerationResult> RunAgentAsync(ThingDescriptionRequest request, IProtocolDriver driver, IProgress<string> progress, string cliPath, string baseDirectory, CancellationToken cancellationToken)
        {
            ThingDescriptionAgentTools tools = new(request, driver, progress);

            List<AIFunctionDeclaration> functions =
            [
                AIFunctionFactory.Create(tools.GetBindingExampleAsync, "get_binding_example"),
                AIFunctionFactory.Create(tools.SubmitThingDescriptionAsync, "submit_thing_description"),
                AIFunctionFactory.Create(tools.ReportUnknownDeviceAsync, "report_unknown_device")
            ];

            progress?.Report("Starting the GitHub Copilot agent\u2026");
            CopilotClient client = new(new CopilotClientOptions
            {
                Mode = CopilotClientMode.Empty,
                Runtime = RuntimeConnection.ForSpawnedStdio(cliPath, baseDirectory: baseDirectory),
                GitHub = new ClientGitHubOptions { Token = Environment.GetEnvironmentVariable(CopilotProjectionAgent.TokenVariable) }
            });
            await using ConfiguredAsyncDisposable clientScope = client.ConfigureAwait(false);
            await client.StartAsync().ConfigureAwait(false);

            string model = CopilotModelTracker.RequestedModel();
            var session = await client.CreateSessionAsync(new CreateSessionOptions
            {
                Model = model,
                SystemMessage = new SystemMessageConfig { Mode = SystemMessageMode.Replace, Content = SystemPrompt },
                Tools = new SessionToolOptions
                {
                    Definitions = functions,
                    AvailableTools = functions.Select(f => f.Name).ToList()
                },
                Permissions = new SessionPermissionOptions { OnRequest = PermissionHandler.ApproveAll }
            }).ConfigureAwait(false);
            await using ConfiguredAsyncDisposable sessionScope = session.ConfigureAwait(false);
            using CopilotModelTracker modelTracker = await CopilotModelTracker.AttachAsync(session, model, cancellationToken).ConfigureAwait(false);

            progress?.Report($"The GitHub Copilot agent ({modelTracker.SessionModel ?? "default model"}) is writing the Thing Description of the {request.Product}\u2026");
            var reply = await session.SendAndWaitAsync(
                new MessageOptions
                {
                    Prompt = BuildPrompt(request, driver),
                    MaxToolTurns = MaxToolTurns
                },
                s_timeout,
                cancellationToken).ConfigureAwait(false);
            modelTracker.Complete();
            string usedModel = modelTracker.Model;

            string summary = reply?.Data?.Content?.Trim();
            if (tools.AcceptedJson != null)
            {
                return new ThingDescriptionGenerationResult(true, tools.AcceptedJson, tools.DataPointCount, string.IsNullOrEmpty(summary) ? null : summary, null, usedModel);
            }

            if (tools.UnknownDeviceReason != null)
            {
                return ThingDescriptionGenerationResult.Failed("GitHub Copilot does not know this asset well enough: " + tools.UnknownDeviceReason) with { Model = usedModel };
            }

            if (tools.LastErrors.Count > 0)
            {
                return ThingDescriptionGenerationResult.Failed("GitHub Copilot did not produce a valid Thing Description. Its last attempt had these problems: " + string.Join(" ", tools.LastErrors.Take(5))) with { Model = usedModel };
            }

            return ThingDescriptionGenerationResult.Failed("GitHub Copilot did not submit a Thing Description" + (string.IsNullOrEmpty(summary) ? "." : ": " + summary)) with { Model = usedModel };
        }

        /// <summary>The user prompt for <paramref name="request"/>.</summary>
        internal static string BuildPrompt(ThingDescriptionRequest request, IProtocolDriver driver)
        {
            string revision = string.IsNullOrWhiteSpace(request.Revision) ? "the current firmware" : "firmware/revision " + request.Revision.Trim();
            return $"Generate the WoT Thing Description of the {request.Manufacturer?.Trim()} {request.Model?.Trim()} ({revision}) for the {driver.Scheme} binding. " +
                $"Asset name: {request.AssetName}. Endpoint: {request.Endpoint}.";
        }
    }
}
