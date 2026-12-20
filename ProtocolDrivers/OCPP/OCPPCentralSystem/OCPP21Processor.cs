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
    using System.Threading;
    using System.Threading.Tasks;
    using static OCPPCentralSystem.WebsocketJsonMiddlewareOCPP;

    // Mandatory commands (charge point - i.e. the remote connected client - initiated):
    // Authorize
    // BootNotification
    // DataTransfer
    // Heartbeat
    // MeterValues
    // TransactionEvent
    // NotifyEvent
    // NotifyMonitoring
    // NotifyReport
    // StatusNotification

    // Mandatory commands (central system - i.e. us! - initiated):
    // SetVariables
    // GetVariables
    // ChangeAvailability
    // ClearCache
    // RemoteStartTransaction
    // GetTransactionStatus
    // RemoteStopTransaction
    // Reset
    // SetChargingProfile
    // UnlockConnector
    // LogStatusNotification

    public class OCPP21Processor
    {
        static public Task<string> ProcessRequestPayloadAsync(string cpId, string correlationId, string action, string payload)
        {
            string responsePayload = "{}";

            try
            {
                // switching based on OCPP action name
                switch (action)
                {
                    case "Authorize":

                        AuthorizeRequest21 authRequest = JsonConvert.DeserializeObject<AuthorizeRequest21>(payload);

                        Log.Logger.Information("Authorization requested on chargepoint " + cpId + "  and badge ID " + authRequest.IdToken.IdToken);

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

                        BootNotificationRequest21 bootNotificationRequest = JsonConvert.DeserializeObject<BootNotificationRequest21>(payload);

                        Log.Logger.Information("Charge point with identity: " + cpId + " booted!");

                        if (!OCPPCentralSystemAsset.ChargePoints.ContainsKey(cpId))
                        {
                            OCPPCentralSystemAsset.ChargePoints.TryAdd(cpId, new ChargePoint());
                            OCPPCentralSystemAsset.ChargePoints[cpId].ID = cpId;
                        }

                        OCPPCentralSystemAsset.ChargePoints[cpId].Identity = Opc.Ua.Edge.Translator.Models.AssetIdentity.Create(
                            bootNotificationRequest?.ChargingStation?.VendorName,
                            bootNotificationRequest?.ChargingStation?.Model,
                            bootNotificationRequest?.ChargingStation?.FirmwareVersion);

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

                        MeterValuesRequest21 meterValuesRequest = JsonConvert.DeserializeObject<MeterValuesRequest21>(payload);

                        Log.Logger.Information("Meter values for connector ID " + meterValuesRequest.EvseId + " on chargepoint " + cpId + ":");

                        if (!OCPPCentralSystemAsset.ChargePoints.ContainsKey(cpId))
                        {
                            OCPPCentralSystemAsset.ChargePoints.TryAdd(cpId, new ChargePoint());
                            OCPPCentralSystemAsset.ChargePoints[cpId].ID = cpId;
                        }

                        if (!OCPPCentralSystemAsset.ChargePoints[cpId].Connectors.ContainsKey(meterValuesRequest.EvseId))
                        {
                            OCPPCentralSystemAsset.ChargePoints[cpId].Connectors.TryAdd(meterValuesRequest.EvseId, new Connector(meterValuesRequest.EvseId));
                        }

                        foreach (MeterValue21 meterValue in meterValuesRequest.MeterValue)
                        {
                            foreach (SampledValue21 sampledValue in meterValue.SampledValue)
                            {
                                Log.Logger.Information("Value: " + sampledValue.Value + " " + sampledValue.UnitOfMeasure?.Unit?.ToString());

                                MeterReading reading = new MeterReading();
                                reading.MeterValue = (int)sampledValue.Value;

                                if (!string.IsNullOrEmpty(sampledValue.UnitOfMeasure?.Unit))
                                {
                                    reading.MeterValueUnit = sampledValue.UnitOfMeasure?.Unit?.ToString();
                                }

                                reading.Timestamp = meterValue.Timestamp;
                                OCPPCentralSystemAsset.ChargePoints[cpId].Connectors[meterValuesRequest.EvseId].MeterReadings.Add(reading);

                                if (OCPPCentralSystemAsset.ChargePoints[cpId].Connectors[meterValuesRequest.EvseId].MeterReadings.Count > 10)
                                {
                                    OCPPCentralSystemAsset.ChargePoints[cpId].Connectors[meterValuesRequest.EvseId].MeterReadings.RemoveAt(0);
                                }
                            }
                        }

                        responsePayload = JsonConvert.SerializeObject(new MeterValuesResponse());

                        break;

                    case "TransactionEvent":

                        TransactionEventRequest transactionEventRequest = JsonConvert.DeserializeObject<TransactionEventRequest>(payload);

                        Log.Logger.Information("Transaction from " + transactionEventRequest.Timestamp + " on chargepoint " + cpId + " with badge ID " + transactionEventRequest.IdToken.IdToken);

                        if (!OCPPCentralSystemAsset.ChargePoints.ContainsKey(cpId))
                        {
                            OCPPCentralSystemAsset.ChargePoints.TryAdd(cpId, new ChargePoint());
                            OCPPCentralSystemAsset.ChargePoints[cpId].ID = cpId;
                        }

                        if (!OCPPCentralSystemAsset.ChargePoints[cpId].Connectors.ContainsKey(transactionEventRequest.Evse.ConnectorId))
                        {
                            OCPPCentralSystemAsset.ChargePoints[cpId].Connectors.TryAdd(transactionEventRequest.Evse.ConnectorId, new Connector(transactionEventRequest.Evse.ConnectorId));
                        }

                        ChargePointTransaction transaction = new()
                        {
                            ID = transactionEventRequest.IdToken.IdToken.GetHashCode(),
                            BadgeID = transactionEventRequest.TransactionInfo.TransactionId,
                            StartTime = transactionEventRequest.Timestamp,
                            MeterValueStart = transactionEventRequest.TransactionInfo.TimeSpentCharging
                        };

                        if (!OCPPCentralSystemAsset.ChargePoints[cpId].Connectors[transactionEventRequest.Evse.ConnectorId].CurrentTransactions.ContainsKey(transactionEventRequest.TransactionInfo.TransactionId.GetHashCode()))
                        {
                            OCPPCentralSystemAsset.ChargePoints[cpId].Connectors[transactionEventRequest.Evse.ConnectorId].CurrentTransactions.TryAdd(transactionEventRequest.TransactionInfo.TransactionId.GetHashCode(), transaction);
                        }

                        // housekeeping: Remove transactions that are older than 1 day
                        KeyValuePair<int, ChargePointTransaction>[] transactionsArray = OCPPCentralSystemAsset.ChargePoints[cpId].Connectors[transactionEventRequest.Evse.ConnectorId].CurrentTransactions.ToArray();
                        for (int i = 0; i < transactionsArray.Length; i++)
                        {
                            if ((transactionsArray[i].Value.StopTime != DateTime.MinValue) && (transactionsArray[i].Value.StopTime < DateTime.UtcNow.Subtract(TimeSpan.FromDays(1))))
                            {
                                OCPPCentralSystemAsset.ChargePoints[cpId].Connectors[transactionEventRequest.Evse.ConnectorId].CurrentTransactions.TryRemove(transactionsArray[i].Key, out _);
                            }
                        }

                        IdTagInfo taginfo = new IdTagInfo
                        {
                            ExpiryDateSpecified = false,
                            Status = AuthorizationStatus.Accepted
                        };

                        responsePayload = JsonConvert.SerializeObject(new TransactionEventResponse()
                        {
                            IdTokenInfo = new IdTokenInfo
                            {
                                Status = AuthorizationStatus.Accepted
                            }
                        });

                        break;

                    case "NotifyEvent":

                            NotifyEventRequest notifyEventRequest = JsonConvert.DeserializeObject<NotifyEventRequest>(payload);

                            Log.Logger.Information("Event notification on chargepoint " + cpId);

                            if (!OCPPCentralSystemAsset.ChargePoints.ContainsKey(cpId))
                            {
                                OCPPCentralSystemAsset.ChargePoints.TryAdd(cpId, new ChargePoint());
                                OCPPCentralSystemAsset.ChargePoints[cpId].ID = cpId;
                            }

                            foreach (var eventData in notifyEventRequest.EventData)
                            {
                                Log.Logger.Information("Event Data: " + eventData.ToString());
                            }

                            responsePayload = JsonConvert.SerializeObject(new NotifyEventResponse());

                            break;

                    case "NotifyMonitoringReport":

                        NotifyMonitoringReportRequest notifyMonitoringReportRequest = JsonConvert.DeserializeObject<NotifyMonitoringReportRequest>(payload);

                        Log.Logger.Information("Monitoring report on chargepoint " + cpId);

                        if (!OCPPCentralSystemAsset.ChargePoints.ContainsKey(cpId))
                        {
                            OCPPCentralSystemAsset.ChargePoints.TryAdd(cpId, new ChargePoint());
                            OCPPCentralSystemAsset.ChargePoints[cpId].ID = cpId;
                        }

                        responsePayload = JsonConvert.SerializeObject(new NotifyMonitoringReportResponse());

                        break;

                    case "NotifyReport":

                        NotifyReportRequest notifyReportRequest = JsonConvert.DeserializeObject<NotifyReportRequest>(payload);

                        Log.Logger.Information("Report notification on chargepoint " + cpId + ": " + notifyReportRequest.ReportData.ToString());

                        if (!OCPPCentralSystemAsset.ChargePoints.ContainsKey(cpId))
                        {
                            OCPPCentralSystemAsset.ChargePoints.TryAdd(cpId, new ChargePoint());
                            OCPPCentralSystemAsset.ChargePoints[cpId].ID = cpId;
                        }

                        responsePayload = JsonConvert.SerializeObject(new NotifyReportResponse());

                        break;

                    case "StatusNotification":

                        StatusNotificationRequest21 statusNotificationRequest = JsonConvert.DeserializeObject<StatusNotificationRequest21>(payload);

                        Log.Logger.Information("Chargepoint " + cpId + " and connector " + statusNotificationRequest.ConnectorId + " status#: " + statusNotificationRequest.ConnectorStatus.ToString());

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
                        OCPPCentralSystemAsset.ChargePoints[cpId].Connectors[statusNotificationRequest.ConnectorId].Status = statusNotificationRequest.ConnectorStatus.ToString();

                        responsePayload = JsonConvert.SerializeObject(new StatusNotificationResponse());

                        break;

                    case "DataTransfer":

                        responsePayload = JsonConvert.SerializeObject(new DataTransferResponse21()
                        {
                            Status = DataTransferStatus.Rejected
                        });

                        break;

                    // requests whose response has no fields
                    case "FirmwareStatusNotification":
                    case "LogStatusNotification":
                    case "SecurityEventNotification":
                    case "NotifyCustomerInformation":
                    case "NotifyDisplayMessages":
                    case "ReportChargingProfiles":
                    case "NotifyChargingLimit":
                    case "ClearedChargingLimit":
                    case "PublishFirmwareStatusNotification":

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

                return Task.FromResult(BuildCallError(correlationId, "FormatViolation", ex.Message));
            }
            catch (Exception ex)
            {
                Log.Logger.Error("Exception: " + ex.Message);

                return Task.FromResult(BuildCallError(correlationId, "InternalError", ex.Message));
            }
        }

        private static int _remoteStartId = 0;

        /// <summary>
        /// Builds the OCPP 2.0.1 / 2.1 request for a central system command from its string inputs,
        /// which follow the charge point ID. The command names of OCPP 1.6 that the generated Thing
        /// Description offers map to their OCPP 2.x successors, and a connector number is an EVSE ID.
        /// </summary>
        /// <exception cref="ArgumentException">The command has no OCPP 2.x equivalent or an input is invalid.</exception>
        public static OCPPRequest BuildCentralSystemRequest(string action, string[] arguments)
        {
            switch (action)
            {
                case "SetVariables":

                    JObject setVariableData = new()
                    {
                        ["attributeValue"] = OCPPArguments.Optional(arguments, 1) ?? string.Empty,
                        ["component"] = new JObject { ["name"] = OCPPArguments.Required(arguments, 2, action, "Component") },
                        ["variable"] = new JObject { ["name"] = OCPPArguments.Required(arguments, 3, action, "Variable") }
                    };

                    AddAttributeType(setVariableData, arguments, action);

                    return new OCPPRequest(action, new JObject { ["setVariableData"] = new JArray { setVariableData } });

                case "GetVariables":

                    JObject getVariableData = new()
                    {
                        ["component"] = new JObject { ["name"] = OCPPArguments.Required(arguments, 1, action, "Component") },
                        ["variable"] = new JObject { ["name"] = OCPPArguments.Required(arguments, 2, action, "Variable") }
                    };

                    AddAttributeType(getVariableData, arguments, action);

                    return new OCPPRequest(action, new JObject { ["getVariableData"] = new JArray { getVariableData } });

                case "ChangeAvailability":

                    int availabilityEvseId = OCPPArguments.RequiredInt(arguments, 0, action, "ConnectorId");
                    JObject changeAvailability = new()
                    {
                        ["operationalStatus"] = OCPPArguments.OneOf(OCPPArguments.Required(arguments, 1, action, "Type"), action, "Type", "Inoperative", "Operative")
                    };

                    // without an EVSE, the request applies to the whole charging station
                    if (availabilityEvseId > 0)
                    {
                        changeAvailability["evse"] = new JObject { ["id"] = availabilityEvseId };
                    }

                    return new OCPPRequest(action, changeAvailability);

                case "ClearCache":

                    return new OCPPRequest(action, new JObject());

                case "RemoteStartTransaction":
                case "RequestStartTransaction":

                    return new OCPPRequest("RequestStartTransaction", new JObject
                    {
                        ["idToken"] = new JObject
                        {
                            ["idToken"] = OCPPArguments.Required(arguments, 0, action, "IdTag"),
                            ["type"] = "Central"
                        },
                        ["remoteStartId"] = Interlocked.Increment(ref _remoteStartId)
                    });

                case "GetTransactionStatusRequest":
                case "GetTransactionStatus":

                    // without a transaction, the charging station reports whether messages are queued
                    JObject getTransactionStatus = new();
                    string transactionId = OCPPArguments.Optional(arguments, 0);
                    if (transactionId != null)
                    {
                        getTransactionStatus["transactionId"] = transactionId;
                    }

                    return new OCPPRequest("GetTransactionStatus", getTransactionStatus);

                case "RemoteStopTransaction":
                case "RequestStopTransaction":

                    return new OCPPRequest("RequestStopTransaction", new JObject
                    {
                        ["transactionId"] = OCPPArguments.Required(arguments, 0, action, "TransactionId")
                    });

                case "Reset":

                    string resetType = OCPPArguments.Optional(arguments, 0);
                    resetType = (resetType == null) ? "Immediate" : OCPPArguments.OneOf(resetType, action, "Type", "Immediate", "OnIdle", "Hard", "Soft");

                    return new OCPPRequest(action, new JObject
                    {
                        // the OCPP 1.6 values map to their OCPP 2.x equivalents
                        ["type"] = resetType switch { "Hard" => "Immediate", "Soft" => "OnIdle", _ => resetType }
                    });

                case "SetChargingProfile":

                    int evseId = OCPPArguments.RequiredInt(arguments, 0, action, "ConnectorId");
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

                    // a ChargingStationMaxProfile is only allowed on EVSE 0, which is the charging station itself
                    return new OCPPRequest(action, new JObject
                    {
                        ["evseId"] = evseId,
                        ["chargingProfile"] = new JObject
                        {
                            ["id"] = 1,
                            ["stackLevel"] = 0,
                            ["chargingProfilePurpose"] = (evseId == 0) ? "ChargingStationMaxProfile" : "TxDefaultProfile",
                            ["chargingProfileKind"] = "Absolute",
                            ["chargingSchedule"] = new JArray
                            {
                                new JObject
                                {
                                    ["id"] = 1,
                                    ["startSchedule"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                                    ["chargingRateUnit"] = "W",
                                    ["chargingSchedulePeriod"] = new JArray { period }
                                }
                            }
                        }
                    });

                case "UnlockConnector":

                    // the connector number of the Thing Description is the EVSE ID; its first connector is unlocked
                    return new OCPPRequest(action, new JObject
                    {
                        ["evseId"] = OCPPArguments.RequiredInt(arguments, 0, action, "ConnectorId"),
                        ["connectorId"] = 1
                    });

                case "ChangeConfiguration":
                case "GetConfiguration":

                    throw new ArgumentException($"{action} is not a command of OCPP 2.x; use SetVariables or GetVariables.");

                default:

                    throw new ArgumentException($"{action} is not a command of OCPP 2.x.");
            }
        }

        private static void AddAttributeType(JObject variableData, string[] arguments, string action)
        {
            string attributeType = OCPPArguments.Optional(arguments, 0);
            if (attributeType != null)
            {
                variableData["attributeType"] = OCPPArguments.OneOf(attributeType, action, "AttributeType", "Actual", "Target", "MinSet", "MaxSet");
            }
        }
    }
}
