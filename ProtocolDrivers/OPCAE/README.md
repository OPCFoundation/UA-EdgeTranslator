# OPC Classic Alarms & Events

The OPCAE driver implements the [W3C WoT OPC A&E binding](https://w3c.github.io/wot-binding-templates/bindings/protocols/opcae/index.html) (vocabulary `https://www.w3.org/2026/wot/opcae`, prefix `opcaev`, which a Thing Description declares in its `@context`). It projects the events and conditions of a local OPC A&E 1.0 or 1.10 server into the translator's OPC UA address space as OPC UA events and Alarms & Conditions. OPC UA Acknowledge, Enable, Disable and ConditionRefresh are passed to the A&E server.

## Prerequisites

- Run the native `win-x86` translator build. Containers and remote DCOM hosts are unsupported.
- Run the A&E server and the translator on the same Windows machine: the binding uses local COM only.
- Install the 32-bit OPC Foundation Classic Core Components redistributable.
- The server must be a local (out-of-process) COM server; a server that only registers an `InprocServer32` DLL cannot be activated.
- Keep the complete published `drivers\opcae` directory. It contains the required official OPC Foundation managed assemblies: `OpcComRcw.dll`, `OpcNetApi.dll`, and `OpcNetApi.Com.dll`.

## Server URI

The `base` of a Thing Description is the server URI `opcae://localhost/<ProgID>/` or `opcae://localhost/<CLSID>/`, for example `opcae://localhost/Matrikon.OPC.Simulation.1/`. The host is always `localhost` and the trailing slash is required.

## Events

Each Form of an event (op `subscribeevent`/`unsubscribeevent`) is an event subscription. Its `href` is `./` for all sources, or a percent-encoded source name, which restricts the subscription to that source. The optional terms are:

| Term | Meaning |
|---|---|
| `opcaev:eventTypes` | Any of `simple`, `tracking` and `condition` (default all) |
| `opcaev:categories` | Event category IDs |
| `opcaev:lowSeverity`, `opcaev:highSeverity` | Severity range 1-1000 (defaults 1 and 1000) |
| `opcaev:areas` | Process area names, which may contain wildcards |
| `opcaev:sources` | Source names, which may contain wildcards (not together with a source `href`) |
| `opcaev:bufferTime` | Requested buffer time in ms (default 0) |
| `opcaev:maxSize` | Maximum events per callback (default 0, no limit) |
| `opcaev:keepAlive` | Keep-alive time in ms (A&E 1.10) |
| `opcaev:returnedAttributes` | Vendor attributes, per `opcaev:category`, to return as `opcaev:attributeIds` |
| `opcaev:refresh` | Refresh the conditions after subscribing (default false) |
| `opcaev:timeout` | Timeout of an operation in ms |

A filter is set only when needed. A subscription that needs a filter the server does not support fails instead of delivering events that the Form excludes.

Each event is reported as the OPC UA event type selected from its event type, category and condition:

- condition events of the recommended categories become `ExclusiveLevelAlarmType`, `NonExclusiveLevelAlarmType`, `NonExclusiveDeviationAlarmType`, `OffNormalAlarmType`, `TripAlarmType`, `DiscreteAlarmType` or `AlarmConditionType`;
- tracking events become `AuditEventType`;
- simple events become `DeviceFailureEventType`, `SystemEventType` or `BaseEventType`.

The event's fields carry the event notification of the binding: `EventId`, `SourceName`, `Time`, `Message`, `Severity`, the condition states, `LimitState` or the limit states, `Quality`, `Retain` and `Comment`, plus the returned attributes. Its `EventId` encodes the source, the condition, the active time and the cookie, so OPC UA Acknowledge is sent to the A&E server as `AckCondition`. Enable and Disable become `EnableConditionBySource`/`DisableConditionBySource`, and ConditionRefresh refreshes the subscriptions.

## Server status

A property whose Form has the `href` `./` and the op `readproperty` reads the server status: `state`, `startTime`, `currentTime`, `lastUpdateTime`, `version` and `vendorInfo`. In OPC UA this is a value of the structured DataType `OpcAeServerStatusType`. The property must be `readOnly`.

## Thing Descriptions written before the binding

Thing Descriptions with a `base` of `opc.ae://<host>/<ProgID>` and the event-Form members `categories`, `areas`, `sources`, `eventTypes` (bit mask), `lowSeverity`, `highSeverity`, `bufferTime`, `maxEvents`, `keepAlive` and `refreshOnConnect` are still accepted and mapped onto the binding, with their former defaults.

## Browsing

`BrowseAndGenerateTD` describes the server with a `ServerStatus` property and one `Alarms` event for all events of the server. The event refreshes its conditions and returns the vendor attributes of every category. OPC A&E servers are not listed by `DiscoverAssets`, so the server URI must be given.

Copy [Matrikon OPC A&E Simulation Server.td.jsonld](../../Samples/Matrikon%20OPC%20A%26E%20Simulation%20Server.td.jsonld) into the deployment's `settings` directory and restart the translator. In an OPC UA client such as UAExpert, create an event monitored item on the asset's object and select fields such as SourceName, ConditionName, Severity, Message, Time, ActiveState, AckedState, EnabledState and Retain.

Some servers, including Matrikon Simulation Server, return `E_FAIL` for the condition refresh. The driver logs this as a warning and continues receiving new live events.