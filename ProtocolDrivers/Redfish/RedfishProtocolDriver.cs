namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections.Generic;
    using System.Net.Http;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// Protocol driver for DMTF Redfish (REST over HTTPS) used for out-of-band
    /// hardware management of servers, chassis and Baseboard Management Controllers
    /// (BMCs). Redfish is the management protocol acknowledged in O-PAS Part 7
    /// (Physical Platform) for surfacing Physical Platform (PP) attributes such
    /// as Secure Boot status (CRQ-P7-010), Clock Stability (CRQ-P7-005), Non-Volatile
    /// Storage (CRQ-P7-007/008) and Network Hardware (PP-F-004) into the O-PAS
    /// Connectivity Framework (OCF) via OPC UA.
    ///
    /// WoT Thing Descriptions consumed by this driver use the URI scheme
    /// <c>redfish://host[:port]</c> in <c>base</c>. The driver always
    /// negotiates HTTPS to the Redfish service (BMCs only expose HTTPS in any
    /// hardened deployment); authentication is read from the environment
    /// (REDFISH_USERNAME / REDFISH_PASSWORD) so credentials never appear in
    /// the Thing Description.
    ///
    /// Forms address Redfish resources by their service-root-relative path and
    /// optionally extract a single field via a JSON Pointer fragment, e.g.
    ///   "/redfish/v1/Systems/1#/PowerState"
    ///   "/redfish/v1/Managers/1#/DateTime"
    ///   "/redfish/v1/Systems/1/SecureBoot#/SecureBootEnable"
    /// Actions map to Redfish Action POSTs (e.g.
    ///   "/redfish/v1/Systems/1/Actions/ComputerSystem.Reset").
    /// </summary>
    public class RedfishProtocolDriver : IProtocolDriver
    {
        public string Scheme => "redfish";

        // Redfish is JSON-over-HTTP; reuse the W3C HTTP WoT binding template URI.
        public string WoTBindingUri => "https://www.w3.org/2011/http";

        public Task<IReadOnlyList<string>> DiscoverAsync(CancellationToken cancellationToken = default)
        {
            // Redfish discovery via SSDP (UPnP search target
            // urn:dmtf-org:service:redfish-rest:1) requires UDP multicast and
            // is out of scope of the in-process driver. Onboard a Redfish
            // service by providing its base URL explicitly.
            return Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        }

        public async Task<ThingDescription> BrowseAndGenerateTDAsync(string assetName, string assetEndpoint, CancellationToken cancellationToken = default)
        {
            ThingDescription td = new()
            {
                Context = ["https://www.w3.org/2022/wot/td/v1.1"],
                Id = ThingDescriptionId.FromAssetName(assetName),
                SecurityDefinitions = new() { NosecSc = new NosecSc() { Scheme = "nosec" } },
                Security = ["nosec_sc"],
                Type = ["Thing"],
                Name = assetName,
                Base = assetEndpoint,
                Title = assetName,
                Description = "Redfish managed asset (DMTF Redfish, mapped per O-PAS Part 7).",
                Properties = new Dictionary<string, Property>(),
                Actions = new Dictionary<string, TDAction>()
            };

            string httpsBase = NormalizeBase(assetEndpoint);

            using var client = new HttpClient
            {
                BaseAddress = new Uri(httpsBase.TrimEnd('/') + "/")
            };

            // Apply env-based auth so we can browse protected service roots.
            var asset = new RedfishAsset();
            asset.ApplyAuthFromEnvironment(client);

            // 1) Service root.
            JObject serviceRoot = await SafeGetJsonAsync(client, "redfish/v1/", cancellationToken).ConfigureAwait(false);
            if (serviceRoot == null)
            {
                return td;
            }

            // 2) Walk Systems collection and emit one Property per common O-PAS
            //    PP attribute exposed by the first System member.
            string systemsHref = serviceRoot["Systems"]?["@odata.id"]?.ToString();
            string firstSystemHref = await ResolveFirstMemberHrefAsync(client, systemsHref, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(firstSystemHref))
            {
                AddProperty(td, "PowerState", TypeEnum.String, TypeString.String, true, firstSystemHref + "#/PowerState");
                AddProperty(td, "BootProgress", TypeEnum.String, TypeString.String, true, firstSystemHref + "#/BootProgress/LastState");
                AddProperty(td, "ManufacturerName", TypeEnum.String, TypeString.String, true, firstSystemHref + "#/Manufacturer");
                AddProperty(td, "ModelName", TypeEnum.String, TypeString.String, true, firstSystemHref + "#/Model");
                AddProperty(td, "SerialNumber", TypeEnum.String, TypeString.String, true, firstSystemHref + "#/SerialNumber");
                AddProperty(td, "SecureBootEnable", TypeEnum.Boolean, TypeString.Boolean, true, firstSystemHref + "/SecureBoot#/SecureBootEnable");

                // Reset action (Redfish Actions live under the resource).
                td.Actions["Reset"] = new TDAction
                {
                    Input = new TDArguments
                    {
                        Type = TypeEnum.Object,
                        Properties = new Dictionary<string, Property>
                        {
                            ["ResetType"] = new Property { Type = TypeEnum.String }
                        }
                    },
                    Output = new TDArguments
                    {
                        Type = TypeEnum.Object,
                        Properties = new Dictionary<string, Property>
                        {
                            ["Result"] = new Property { Type = TypeEnum.String }
                        }
                    },
                    Forms =
                    [
                        new GenericForm
                        {
                            Href = firstSystemHref + "/Actions/ComputerSystem.Reset",
                            Op = [Op.Invokeaction],
                            Type = TypeString.String,
                            PollingTime = 0
                        }
                    ]
                };
            }

            // 3) Managers collection: clock and firmware version (PP-F-003).
            string managersHref = serviceRoot["Managers"]?["@odata.id"]?.ToString();
            string firstManagerHref = await ResolveFirstMemberHrefAsync(client, managersHref, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(firstManagerHref))
            {
                AddProperty(td, "ManagerFirmwareVersion", TypeEnum.String, TypeString.String, true, firstManagerHref + "#/FirmwareVersion");
                AddProperty(td, "ManagerDateTime", TypeEnum.String, TypeString.DateTime, true, firstManagerHref + "#/DateTime");
                AddProperty(td, "ManagerHealth", TypeEnum.String, TypeString.String, true, firstManagerHref + "#/Status/Health");
            }

            // 4) Chassis collection: overall hardware health.
            string chassisHref = serviceRoot["Chassis"]?["@odata.id"]?.ToString();
            string firstChassisHref = await ResolveFirstMemberHrefAsync(client, chassisHref, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(firstChassisHref))
            {
                AddProperty(td, "ChassisHealth", TypeEnum.String, TypeString.String, true, firstChassisHref + "#/Status/Health");
                AddProperty(td, "ChassisType", TypeEnum.String, TypeString.String, true, firstChassisHref + "#/ChassisType");
            }

            return td;
        }

        /// <summary>
        /// Reports the Manufacturer and Model of the first computer system and the firmware version of the
        /// first manager (the BMC), or the BIOS version of the system when there is no manager.
        /// </summary>
        public async Task<AssetIdentity> GetAssetIdentityAsync(string assetEndpoint, CancellationToken cancellationToken = default)
        {
            using var client = new HttpClient
            {
                BaseAddress = new Uri(NormalizeBase(assetEndpoint).TrimEnd('/') + "/")
            };

            new RedfishAsset().ApplyAuthFromEnvironment(client);

            JObject serviceRoot = await SafeGetJsonAsync(client, "redfish/v1/", cancellationToken).ConfigureAwait(false);
            if (serviceRoot == null)
            {
                return null;
            }

            JObject system = await GetFirstMemberAsync(client, serviceRoot["Systems"]?["@odata.id"]?.ToString(), cancellationToken).ConfigureAwait(false);
            JObject manager = await GetFirstMemberAsync(client, serviceRoot["Managers"]?["@odata.id"]?.ToString(), cancellationToken).ConfigureAwait(false);

            return AssetIdentity.Create(
                system?["Manufacturer"]?.ToString(),
                system?["Model"]?.ToString(),
                manager?["FirmwareVersion"]?.ToString() ?? system?["BiosVersion"]?.ToString());
        }

        private static async Task<JObject> GetFirstMemberAsync(HttpClient client, string collectionHref, CancellationToken cancellationToken)
        {
            string memberHref = await ResolveFirstMemberHrefAsync(client, collectionHref, cancellationToken).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(memberHref) ? null : await SafeGetJsonAsync(client, memberHref.TrimStart('/'), cancellationToken).ConfigureAwait(false);
        }

        public async Task<AssetConnection> CreateAndConnectAssetAsync(ThingDescription td, CancellationToken cancellationToken = default)
        {
            byte unitId = 1; // not used for Redfish

            Uri uri;
            try
            {
                uri = new Uri(td.Base);
            }
            catch (Exception)
            {
                throw new Exception("Expected Redfish endpoint in the format redfish://host[:port] or https://host[:port]!");
            }

            string scheme = uri.Scheme?.ToLowerInvariant();
            if (scheme != "redfish" && scheme != "https" && scheme != "http")
            {
                throw new Exception("Expected redfish, https or http scheme in the endpoint address!");
            }

            string normalized = NormalizeBase(td.Base);

            RedfishAsset asset = new();
            await asset.ConnectAsync(normalized, 0, cancellationToken).ConfigureAwait(false);

            return new AssetConnection(asset, unitId);
        }

        public AssetTag CreateTag(
            ThingDescription td,
            object form,
            string assetId,
            byte unitId,
            string variableId,
            string mappedUAExpandedNodeId,
            string mappedUAFieldPath)
        {
            GenericForm redfishForm = JsonConvert.DeserializeObject<GenericForm>(form.ToString());

            return new AssetTag()
            {
                Name = variableId,
                Address = redfishForm.Href,
                UnitID = unitId,
                Type = redfishForm.Type.ToString(),
                PollingInterval = (int)redfishForm.PollingTime,
                MappedUAExpandedNodeID = mappedUAExpandedNodeId,
                MappedUAFieldPath = mappedUAFieldPath
            };
        }

        // -----------------------------------------------------------------
        // Helpers
        // -----------------------------------------------------------------

        /// <summary>
        /// Normalize a Thing Description <c>base</c> value into a usable HTTP(S)
        /// base URL. The <c>redfish://</c> scheme always maps to HTTPS because
        /// Redfish-over-HTTP is explicitly discouraged by DMTF DSP0266 and
        /// would expose BMC credentials in the clear.
        /// </summary>
        public static string NormalizeBase(string assetEndpoint)
        {
            if (string.IsNullOrWhiteSpace(assetEndpoint))
            {
                throw new ArgumentException("Empty Redfish endpoint.", nameof(assetEndpoint));
            }

            var uri = new Uri(assetEndpoint);
            string httpScheme = uri.Scheme?.ToLowerInvariant() switch
            {
                "http" => "http",
                "https" => "https",
                "redfish" => "https",
                _ => "https"
            };

            string authority = uri.IsDefaultPort ? uri.Host : uri.Authority;
            return $"{httpScheme}://{authority}";
        }

        private static async Task<string> ResolveFirstMemberHrefAsync(HttpClient client, string collectionHref, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(collectionHref))
            {
                return null;
            }

            JObject collection = await SafeGetJsonAsync(client, collectionHref.TrimStart('/'), cancellationToken).ConfigureAwait(false);
            var members = collection?["Members"] as JArray;
            if (members == null || members.Count == 0)
            {
                return null;
            }

            return members[0]?["@odata.id"]?.ToString();
        }

        private static async Task<JObject> SafeGetJsonAsync(HttpClient client, string relativeUrl, CancellationToken cancellationToken)
        {
            try
            {
                using var response = await client.GetAsync(relativeUrl, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    return null;
                }

                string json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                return JObject.Parse(json);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                return null;
            }
        }

        private static void AddProperty(
            ThingDescription td,
            string name,
            TypeEnum wotType,
            TypeString xsdType,
            bool readOnly,
            string href)
        {
            if (td.Properties.ContainsKey(name))
            {
                return;
            }

            td.Properties[name] = new Property
            {
                Type = wotType,
                ReadOnly = readOnly,
                Observable = true,
                Forms =
                [
                    new GenericForm
                    {
                        Href = href,
                        Op = readOnly
                            ? [Op.Readproperty, Op.Observeproperty]
                            : [Op.Readproperty, Op.Observeproperty, Op.Writeproperty],
                        Type = xsdType,
                        PollingTime = 10000
                    }
                ]
            };
        }
    }
}
