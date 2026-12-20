namespace OCPPCentralSystem
{
    using global::OCPPCentralSystem.Models;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Serilog;
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Threading.Tasks;
    using static OCPPCentralSystem.WebsocketJsonMiddlewareOCPP;

    // Mandatory commands (charge point - i.e. the remote connected client - initiated):
    // Authorize
    // BootNotification
    // DataTransfer
    // Heartbeat
    // MeterValues
    // StartTransaction
    // StatusNotification
    // StopTransaction

    // Mandatory commands (central system - i.e. us! - initiated):
    // ChangeAvailability
    // ChangeConfiguration
    // ClearCache
    // GetConfiguration
    // RemoteStartTransaction
    // RemoteStopTransaction
    // Reset
    // UnlockConnector
    // SetChargingProfile

    public class OCPP16Processor
    {
        static private int _transactionNumber = 0;

        static public Task<string> ProcessRequestPayloadAsync(string cpId, string correlationId, string action, string payload)
        {
            string responsePayload = "{}";

            try
            {
                // switching based on OCPP action name
                switch (action)
                {
                    case "Authorize":

                        AuthorizeRequest authRequest = JsonConvert.DeserializeObject<AuthorizeRequest>(payload);

                        Log.Logger.Information("Authorization requested on chargepoint " + cpId + "  and badge ID " + authRequest.IdTag);

                        if (!OCPPCentralSystemAsset.ChargePoints.ContainsKey(cpId))
                        {
                            OCPPCentralSystemAsset.ChargePoints.TryAdd(cpId, new ChargePoint());
                            OCPPCentralSystemAsset.ChargePoints[cpId].ID = cpId;
                        }

                        // always authorize any badge
                        IdTagInfo info = new IdTagInfo
                        {
                            ExpiryDateSpecified = false,
                            Status = AuthorizationStatus.Accepted
                        };

                        responsePayload = JsonConvert.SerializeObject(new AuthorizeResponse()
                        {
                            IdTagInfo = info
                        });

                        break;

                    case "BootNotification":

                        BootNotificationRequest bootNotificationRequest = JsonConvert.DeserializeObject<BootNotificationRequest>(payload);

                        Log.Logger.Information("Charge point with identity: " + cpId + " booted!");

                        if (!OCPPCentralSystemAsset.ChargePoints.ContainsKey(cpId))
                        {
                            OCPPCentralSystemAsset.ChargePoints.TryAdd(cpId, new ChargePoint());
                            OCPPCentralSystemAsset.ChargePoints[cpId].ID = cpId;
                        }

                        OCPPCentralSystemAsset.ChargePoints[cpId].Identity = Opc.Ua.Edge.Translator.Models.AssetIdentity.Create(
                            bootNotificationRequest?.ChargePointVendor,
                            bootNotificationRequest?.ChargePointModel,
                            bootNotificationRequest?.FirmwareVersion);

                        responsePayload = JsonConvert.SerializeObject(new BootNotificationResponse()
                        {
                            Status = RegistrationStatus.Accepted,
                            CurrentTime = DateTime.UtcNow,
                            Interval = 60
                        });

                        break;

                    case "Heartbeat":

                        HeartbeatRequest heartbeatRequest = JsonConvert.DeserializeObject<HeartbeatRequest>(payload);

                        responsePayload = JsonConvert.SerializeObject(new HeartbeatResponse()
                        {
                            CurrentTime = DateTime.UtcNow
                        });

                        break;

                    case "MeterValues":

                        MeterValuesRequest meterValuesRequest = JsonConvert.DeserializeObject<MeterValuesRequest>(payload);

                        Log.Logger.Information("Meter values for connector ID " + meterValuesRequest.ConnectorId + " on chargepoint " + cpId + ":");

                        if (!OCPPCentralSystemAsset.ChargePoints.ContainsKey(cpId))
                        {
                            OCPPCentralSystemAsset.ChargePoints.TryAdd(cpId, new ChargePoint());
                            OCPPCentralSystemAsset.ChargePoints[cpId].ID = cpId;
                        }

                        if (!OCPPCentralSystemAsset.ChargePoints[cpId].Connectors.ContainsKey(meterValuesRequest.ConnectorId))
                        {
                            OCPPCentralSystemAsset.ChargePoints[cpId].Connectors.TryAdd(meterValuesRequest.ConnectorId, new Connector(meterValuesRequest.ConnectorId));
                        }

                        foreach (MeterValue meterValue in meterValuesRequest.MeterValue)
                        {
                            foreach (SampledValue sampledValue in meterValue.SampledValue)
                            {
                                Log.Logger.Information("Value: " + sampledValue.Value + " " + sampledValue.Unit.ToString());

                                if (int.TryParse(sampledValue.Value, out int parsedInt))
                                {
                                    MeterReading reading = new MeterReading();
                                    reading.MeterValue = parsedInt;

                                    if (sampledValue.UnitSpecified)
                                    {
                                        reading.MeterValueUnit = sampledValue.Unit.ToString();
                                    }

                                    reading.Timestamp = meterValue.Timestamp;
                                    OCPPCentralSystemAsset.ChargePoints[cpId].Connectors[meterValuesRequest.ConnectorId].MeterReadings.Add(reading);

                                    if (OCPPCentralSystemAsset.ChargePoints[cpId].Connectors[meterValuesRequest.ConnectorId].MeterReadings.Count > 10)
                                    {
                                        OCPPCentralSystemAsset.ChargePoints[cpId].Connectors[meterValuesRequest.ConnectorId].MeterReadings.RemoveAt(0);
                                    }
                                }
                            }
                        }

                        responsePayload = JsonConvert.SerializeObject(new MeterValuesResponse());

                        break;

                    case "StartTransaction":

                        StartTransactionRequest startTransactionRequest = JsonConvert.DeserializeObject<StartTransactionRequest>(payload);

                        Log.Logger.Information("Start transaction " + _transactionNumber.ToString() + " from " + startTransactionRequest.Timestamp + " on chargepoint " + cpId + " on connector " + startTransactionRequest.ConnectorId + " with badge ID " + startTransactionRequest.IdTag + " and meter reading at start " + startTransactionRequest.MeterStart);

                        if (!OCPPCentralSystemAsset.ChargePoints.ContainsKey(cpId))
                        {
                            OCPPCentralSystemAsset.ChargePoints.TryAdd(cpId, new ChargePoint());
                            OCPPCentralSystemAsset.ChargePoints[cpId].ID = cpId;
                        }

                        if (!OCPPCentralSystemAsset.ChargePoints[cpId].Connectors.ContainsKey(startTransactionRequest.ConnectorId))
                        {
                            OCPPCentralSystemAsset.ChargePoints[cpId].Connectors.TryAdd(startTransactionRequest.ConnectorId, new Connector(startTransactionRequest.ConnectorId));
                        }

                        _transactionNumber++;

                        ChargePointTransaction transaction = new()
                        {
                            ID = _transactionNumber,
                            BadgeID = startTransactionRequest.IdTag,
                            StartTime = startTransactionRequest.Timestamp,
                            MeterValueStart = startTransactionRequest.MeterStart
                        };

                        if (!OCPPCentralSystemAsset.ChargePoints[cpId].Connectors[startTransactionRequest.ConnectorId].CurrentTransactions.ContainsKey(_transactionNumber))
                        {
                            OCPPCentralSystemAsset.ChargePoints[cpId].Connectors[startTransactionRequest.ConnectorId].CurrentTransactions.TryAdd(_transactionNumber, transaction);
                        }

                        // housekeeping: Remove transactions that are older than 1 day
                        KeyValuePair<int, ChargePointTransaction>[] transactionsArray = OCPPCentralSystemAsset.ChargePoints[cpId].Connectors[startTransactionRequest.ConnectorId].CurrentTransactions.ToArray();
                        for (int i = 0; i < transactionsArray.Length; i++)
                        {
                            if ((transactionsArray[i].Value.StopTime != DateTime.MinValue) && (transactionsArray[i].Value.StopTime < DateTime.UtcNow.Subtract(TimeSpan.FromDays(1))))
                            {
                                OCPPCentralSystemAsset.ChargePoints[cpId].Connectors[startTransactionRequest.ConnectorId].CurrentTransactions.TryRemove(transactionsArray[i].Key, out _);
                            }
                        }

                        IdTagInfo taginfo = new IdTagInfo
                        {
                            ExpiryDateSpecified = false,
                            Status = AuthorizationStatus.Accepted
                        };

                        responsePayload = JsonConvert.SerializeObject(new StartTransactionResponse()
                        {
                            TransactionId = _transactionNumber,
                            IdTagInfo = taginfo
                        });

                        break;

                    case "StopTransaction":

                        StopTransactionRequest stopTransactionRequest = JsonConvert.DeserializeObject<StopTransactionRequest>(payload);

                        Log.Logger.Information("Stop transaction " + stopTransactionRequest.TransactionId.ToString() + " from " + stopTransactionRequest.Timestamp + " on chargepoint " + cpId + " with badge ID " + stopTransactionRequest.IdTag + " and meter reading at stop " + stopTransactionRequest.MeterStop);

                        if (!OCPPCentralSystemAsset.ChargePoints.ContainsKey(cpId))
                        {
                            OCPPCentralSystemAsset.ChargePoints.TryAdd(cpId, new ChargePoint());
                            OCPPCentralSystemAsset.ChargePoints[cpId].ID = cpId;
                        }

                        // find the transaction
                        KeyValuePair<int, Connector>[] connectorArray = OCPPCentralSystemAsset.ChargePoints[cpId].Connectors.ToArray();
                        for (int i = 0; i < connectorArray.Length; i++)
                        {
                            if (OCPPCentralSystemAsset.ChargePoints[cpId].Connectors[connectorArray[i].Key].CurrentTransactions.ContainsKey(stopTransactionRequest.TransactionId))
                            {
                                OCPPCentralSystemAsset.ChargePoints[cpId].Connectors[connectorArray[i].Key].CurrentTransactions[stopTransactionRequest.TransactionId].MeterValueFinish = stopTransactionRequest.MeterStop;
                                OCPPCentralSystemAsset.ChargePoints[cpId].Connectors[connectorArray[i].Key].CurrentTransactions[stopTransactionRequest.TransactionId].StopTime = stopTransactionRequest.Timestamp;
                                break;
                            }
                        }

                        IdTagInfo taginfo2 = new IdTagInfo
                        {
                            ExpiryDateSpecified = false,
                            Status = AuthorizationStatus.Accepted
                        };

                        responsePayload = JsonConvert.SerializeObject(new StopTransactionResponse()
                        {
                            IdTagInfo = taginfo2
                        });

                        break;

                    case "StatusNotification":

                        StatusNotificationRequest statusNotificationRequest = JsonConvert.DeserializeObject<StatusNotificationRequest>(payload);

                        Log.Logger.Information("Chargepoint " + cpId + " and connector " + statusNotificationRequest.ConnectorId + " status#: " + statusNotificationRequest.Status.ToString());

                        if (!OCPPCentralSystemAsset.ChargePoints.ContainsKey(cpId))
                        {
                            OCPPCentralSystemAsset.ChargePoints.TryAdd(cpId, new ChargePoint());
                            OCPPCentralSystemAsset.ChargePoints[cpId].ID = cpId;
                        }

                        if (!OCPPCentralSystemAsset.ChargePoints[cpId].Connectors.ContainsKey(statusNotificationRequest.ConnectorId))
                        {
                            OCPPCentralSystemAsset.ChargePoints[cpId].Connectors.TryAdd(statusNotificationRequest.ConnectorId, new Connector(statusNotificationRequest.ConnectorId));
                        }

                        OCPPCentralSystemAsset.ChargePoints[cpId].ID = cpId;
                        OCPPCentralSystemAsset.ChargePoints[cpId].Connectors[statusNotificationRequest.ConnectorId].Status = statusNotificationRequest.Status.ToString();

                        responsePayload = JsonConvert.SerializeObject(new StatusNotificationResponse());

                        break;

                    case "DataTransfer":

                        responsePayload = JsonConvert.SerializeObject(new DataTransferResponse()
                        {
                            Status = DataTransferStatus.Rejected
                        });

                        break;

                    // requests whose response has no fields
                    case "DiagnosticsStatusNotification":
                    case "FirmwareStatusNotification":

                        break;

                    default:

                        Log.Logger.Error($"Action {action} from chargepoint {cpId} is not implemented.");

                        return Task.FromResult(BuildCallError(correlationId, "NotImplemented", $"Action {action} is not implemented."));
                }

                return Task.FromResult(JsonConvert.SerializeObject(new JArray
                {
                    3, // messageTypeId for response
                    correlationId, // correlationId from request
                    JObject.Parse(responsePayload) // payload
                }));
            }
            catch (JsonException ex)
            {
                Log.Logger.Error("Exception: " + ex.Message);

                return Task.FromResult(BuildCallError(correlationId, "FormationViolation", ex.Message));
            }
            catch (Exception ex)
            {
                Log.Logger.Error("Exception: " + ex.Message);

                return Task.FromResult(BuildCallError(correlationId, "InternalError", ex.Message));
            }
        }

        /// <summary>
        /// Builds the OCPP 1.6 request for a central system command from its string inputs, which
        /// follow the charge point ID.
        /// </summary>
        /// <exception cref="ArgumentException">The command is not part of OCPP 1.6 or an input is invalid.</exception>
        public static OCPPRequest BuildCentralSystemRequest(string action, string[] arguments)
        {
            switch (action)
            {
                case "ChangeAvailability":

                    return new OCPPRequest(action, new JObject
                    {
                        ["connectorId"] = OCPPArguments.RequiredInt(arguments, 0, action, "ConnectorId"),
                        ["type"] = OCPPArguments.OneOf(OCPPArguments.Required(arguments, 1, action, "Type"), action, "Type", "Inoperative", "Operative")
                    });

                case "ChangeConfiguration":

                    return new OCPPRequest(action, new JObject
                    {
                        ["key"] = OCPPArguments.Required(arguments, 0, action, "Key"),
                        ["value"] = OCPPArguments.Optional(arguments, 1) ?? string.Empty
                    });

                case "ClearCache":

                    return new OCPPRequest(action, new JObject());

                case "GetConfiguration":

                    // without keys, the charge point reports all configuration keys
                    JObject getConfiguration = new();
                    JArray keys = new();
                    for (int i = 0; i < (arguments?.Length ?? 0); i++)
                    {
                        string key = OCPPArguments.Optional(arguments, i);
                        if (key != null)
                        {
                            keys.Add(key);
                        }
                    }

                    if (keys.Count > 0)
                    {
                        getConfiguration["key"] = keys;
                    }

                    return new OCPPRequest(action, getConfiguration);

                case "RemoteStartTransaction":

                    return new OCPPRequest(action, new JObject
                    {
                        ["idTag"] = OCPPArguments.Required(arguments, 0, action, "IdTag")
                    });

                case "RemoteStopTransaction":

                    return new OCPPRequest(action, new JObject
                    {
                        ["transactionId"] = OCPPArguments.RequiredInt(arguments, 0, action, "TransactionId")
                    });

                case "Reset":

                    string resetType = OCPPArguments.Optional(arguments, 0);

                    return new OCPPRequest(action, new JObject
                    {
                        ["type"] = (resetType == null) ? "Hard" : OCPPArguments.OneOf(resetType, action, "Type", "Hard", "Soft")
                    });

                case "UnlockConnector":

                    return new OCPPRequest(action, new JObject
                    {
                        ["connectorId"] = OCPPArguments.RequiredInt(arguments, 0, action, "ConnectorId")
                    });

                case "SetChargingProfile":

                    int connectorId = OCPPArguments.RequiredInt(arguments, 0, action, "ConnectorId");
                    JObject period = new()
                    {
                        ["startPeriod"] = 0,
                        ["limit"] = OCPPArguments.RequiredDecimal(arguments, 1, action, "Limit")
                    };

                    int? numberPhases = OCPPArguments.OptionalInt(arguments, 2, action, "NumberOfPhases");
                    if (numberPhases.HasValue)
                    {
                        period["numberPhases"] = numberPhases.Value;
                    }

                    // a ChargePointMaxProfile is only allowed on connector 0, which is the charge point itself
                    return new OCPPRequest(action, new JObject
                    {
                        ["connectorId"] = connectorId,
                        ["csChargingProfiles"] = new JObject
                        {
                            ["chargingProfileId"] = 1,
                            ["stackLevel"] = 1,
                            ["chargingProfilePurpose"] = (connectorId == 0) ? "ChargePointMaxProfile" : "TxDefaultProfile",
                            ["chargingProfileKind"] = "Absolute",
                            ["chargingSchedule"] = new JObject
                            {
                                ["startSchedule"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                                ["chargingRateUnit"] = "W",
                                ["chargingSchedulePeriod"] = new JArray { period }
                            }
                        }
                    });

                default:

                    throw new ArgumentException($"{action} is not a command of OCPP 1.6.");
            }
        }
    }
}
