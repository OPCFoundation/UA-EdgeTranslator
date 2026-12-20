namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Newtonsoft.Json;
    using OCPPCentralSystem.Models;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Serilog;
    using System;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;

    public class OCPPProtocolDriver: IProtocolDriver
    {
        public const string BindingNamespace = "https://www.w3.org/2026/wot/ocpp";

        /// <summary>
        /// The form term that limits the time an action waits for the response of the charge point.
        /// </summary>
        public const string TimeoutTerm = "ocppv:timeout";

        public string Scheme => "ocpp";

        public string WoTBindingUri => BindingNamespace;

        private readonly OCPPCentralSystemAsset _ocppCentralSystem = new();

        public Task<IReadOnlyList<string>> DiscoverAsync(CancellationToken cancellationToken = default)
        {
            List<string> deviceList = new List<string>();
            try
            {
                // Discover all charge points
                foreach (var chargePoint in OCPPCentralSystemAsset.ChargePoints)
                {
                    deviceList.Add("ocpp://" + chargePoint.Key);
                }
            }
            catch (Exception ex)
            {
                Log.Logger.Error(ex, "Error during discovery of OCPP devices.");
            }

            return Task.FromResult<IReadOnlyList<string>>(deviceList);
        }

        public Task<ThingDescription> BrowseAndGenerateTDAsync(string assetName, string assetEndpoint, CancellationToken cancellationToken = default)
            => Task.FromResult(BrowseAndGenerateTD(assetName, assetEndpoint));

        /// <summary>
        /// Reports the vendor, model and firmware version the charge point sent in its last BootNotification,
        /// or null when it has not booted since the translator started.
        /// </summary>
        public Task<AssetIdentity> GetAssetIdentityAsync(string assetEndpoint, CancellationToken cancellationToken = default)
        {
            string[] address = assetEndpoint?.Split([':', '/']) ?? [];
            if ((address.Length != 4) || (address[0] != "ocpp"))
            {
                return Task.FromException<AssetIdentity>(new ArgumentException("Expected OCPP Gateway address in the format ocpp://assetname!", nameof(assetEndpoint)));
            }

            return Task.FromResult(OCPPCentralSystemAsset.ChargePoints.TryGetValue(address[3], out ChargePoint chargePoint) ? chargePoint.Identity : null);
        }

        private static ThingDescription BrowseAndGenerateTD(string assetName, string assetEndpoint)
        {
            string[] endpointParts = assetEndpoint.Split([':', '/']);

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
                Properties = new Dictionary<string, Property>(),
                Actions = new Dictionary<string, TDAction>()
            };

            // add actions
            td.Actions.Add("ChangeAvailability", new TDAction
            {
                Input = new TDArguments()
                {
                    Properties = new Dictionary<string, Property>() {
                        { "ChargePointId", new Property() { Type = TypeEnum.String } },
                        { "ConnectorId", new Property() { Type = TypeEnum.String } },
                        { "Type", new Property() { Type = TypeEnum.String } }
                    }
                }
            });
            td.Actions.Add("ChangeConfiguration", new TDAction
            {
                Input = new TDArguments()
                {
                    Properties = new Dictionary<string, Property>() {
                        { "ChargePointId", new Property() { Type = TypeEnum.String } },
                        { "Key", new Property() { Type = TypeEnum.String } },
                        { "Value", new Property() { Type = TypeEnum.String } }
                    }
                }
            });
            td.Actions.Add("ClearCache", new TDAction
            {
                Input = new TDArguments()
                {
                    Properties = new Dictionary<string, Property>() {
                        { "ChargePointId", new Property() { Type = TypeEnum.String } }
                    }
                }
            });
            td.Actions.Add("GetConfiguration", new TDAction
            {
                Input = new TDArguments()
                {
                    Properties = new Dictionary<string, Property>() {
                        { "ChargePointId", new Property() { Type = TypeEnum.String } },
                        { "Key", new Property() { Type = TypeEnum.String } }
                    }
                }
            });
            td.Actions.Add("RemoteStartTransaction", new TDAction
            {
                Input = new TDArguments()
                {
                    Properties = new Dictionary<string, Property>() {
                        { "ChargePointId", new Property() { Type = TypeEnum.String } },
                        { "IdTag", new Property() { Type = TypeEnum.String } }
                    }
                }
            });
            td.Actions.Add("GetTransactionStatusRequest", new TDAction
            {
                Input = new TDArguments()
                {
                    Properties = new Dictionary<string, Property>() {
                        { "ChargePointId", new Property() { Type = TypeEnum.String } },
                        { "TransactionId", new Property() { Type = TypeEnum.String } }
                    }
                }
            });
            td.Actions.Add("RemoteStopTransaction", new TDAction
            {
                Input = new TDArguments()
                {
                    Properties = new Dictionary<string, Property>() {
                        { "ChargePointId", new Property() { Type = TypeEnum.String } },
                        { "TransactionId", new Property() { Type = TypeEnum.String } }
                    }
                }
            });
            td.Actions.Add("Reset", new TDAction
            {
                Input = new TDArguments()
                {
                    Properties = new Dictionary<string, Property>() {
                        { "ChargePointId", new Property() { Type = TypeEnum.String } },
                        { "Type", new Property() { Type = TypeEnum.String } }
                    }
                }
            });
            td.Actions.Add("UnlockConnector", new TDAction
            {
                Input = new TDArguments()
                {
                    Properties = new Dictionary<string, Property>() {
                        { "ChargePointId", new Property() { Type = TypeEnum.String } },
                        { "ConnectorId", new Property() { Type = TypeEnum.String } }
                    }
                }
            });
            td.Actions.Add("SetChargingProfile", new TDAction
            {
                Input = new TDArguments()
                {
                    Properties = new Dictionary<string, Property>() {
                        { "ChargePointId", new Property() { Type = TypeEnum.String } },
                        { "ConnectorId", new Property() { Type = TypeEnum.String } },
                        { "Limit", new Property() { Type = TypeEnum.String } },
                        { "NumberOfPhases", new Property() { Type = TypeEnum.String } }
                    }
                }
            });
            td.Actions.Add("SetVariables", new TDAction
            {
                Input = new TDArguments()
                {
                    Properties = new Dictionary<string, Property>() {
                        { "ChargePointId", new Property() { Type = TypeEnum.String } },
                        { "AttributeType", new Property() { Type = TypeEnum.String } },
                        { "AttributeValue", new Property() { Type = TypeEnum.String } },
                        { "Component", new Property() { Type = TypeEnum.String } },
                        { "Variable", new Property() { Type = TypeEnum.String } }
                    }
                }
            });
            td.Actions.Add("GetVariables", new TDAction
            {
                Input = new TDArguments()
                {
                    Properties = new Dictionary<string, Property>() {
                        { "ChargePointId", new Property() { Type = TypeEnum.String } },
                        { "AttributeType", new Property() { Type = TypeEnum.String } },
                        { "Component", new Property() { Type = TypeEnum.String } },
                        { "Variable", new Property() { Type = TypeEnum.String } }
                    }
                }
            });

            // every action returns the payload of the response of the charge point as JSON text
            foreach (TDAction action in td.Actions.Values)
            {
                action.Input.Type = TypeEnum.Object;
                action.Output = new TDArguments()
                {
                    Type = TypeEnum.Object,
                    Properties = new Dictionary<string, Property>() {
                        { "Response", new Property() { Type = TypeEnum.String } }
                    }
                };
            }

            // add properties for the requested charge point
            if (OCPPCentralSystemAsset.ChargePoints.TryGetValue(endpointParts[3], out ChargePoint chargePoint))
            {
                foreach (Connector connector in chargePoint.Connectors.Values)
                {
                    td.Properties.Add("Connector" + connector.ID.ToString() + "Meter", new Property
                    {
                        Type = TypeEnum.Number,
                        ReadOnly = true,
                        Observable = true,
                        Forms = new object[] {
                            new GenericForm() {
                                Op = [Op.Readproperty, Op.Observeproperty],
                                Type = TypeString.Float,
                                Href = assetEndpoint + "?" + connector.ID.ToString()
                            }
                        }
                    });

                    td.Properties.Add("Connector" + connector.ID.ToString() + "Status", new Property
                    {
                        Type = TypeEnum.String,
                        ReadOnly = true,
                        Observable = true,
                        Forms = new object[] {
                            new GenericForm() {
                                Op = [Op.Readproperty, Op.Observeproperty],
                                Type = TypeString.String,
                                Href = assetEndpoint + "?" + connector.ID.ToString()
                            }
                        }
                    });
                }
            }

            return td;
        }

        public Task<AssetConnection> CreateAndConnectAssetAsync(ThingDescription td, CancellationToken cancellationToken = default)
        {
            byte unitId = 1;

            string[] address = td.Base.Split([':', '/']);
            if ((address.Length != 4) || (address[0] != "ocpp"))
            {
                throw new Exception("Expected OCPP Gateway address in the format ocpp://assetname!");
            }

            // in the case of OCPP, we don't check if we can reach the gateway as the gateway needs to contact us during onboarding
            return Task.FromResult(new AssetConnection(_ocppCentralSystem, unitId));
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
            GenericForm ocppForm = JsonConvert.DeserializeObject<GenericForm>(form.ToString());

            return new AssetTag()
            {
                Name = variableId,
                Address = ocppForm.Href,
                UnitID = unitId,
                Type = ocppForm.Type.ToString(),
                MappedUAExpandedNodeID = mappedUAExpandedNodeId,
                MappedUAFieldPath = mappedUAFieldPath
            };
        }
    }
}
