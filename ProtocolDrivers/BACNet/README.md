# BACnet/IP

The BACnet driver implements the [W3C WoT BACnet binding](https://w3c.github.io/wot-binding-templates/bindings/protocols/bacnet/index.html) (vocabulary `https://example.org/bacnet`, prefix `bacv`, which a Thing Description declares in its `@context`). It reads, writes and observes the properties of the objects of a BACnet/IP device. It also reports the device's alarms and events as OPC UA conditions.

## Prerequisites

- BACnet/IP uses UDP. Run the translator natively, or in Docker with `--net=host`, so that the device can reach the translator's ports.
- Discovery (Who-Is/I-Am) listens on UDP port 47808 (`0xBAC0`). Set `BACNET_LOCAL_IP` to choose the interface it broadcasts on.
- Each connected device uses its own ephemeral UDP port on the interface of the device's subnet. Reads, writes, COV notifications and event notifications all use this port.

## Device URI

The `base` of a Thing Description names the BACnet/IP address of the device and its device instance:

```text
bacnet://<host>[:<port>]/<device-instance>
```

The port defaults to 47808. The device instance is from 0 to 4194302. Discovery returns URIs of this form.

## Forms

The `href` of a Form is a `bacnet` URI (ASHRAE 135 Annex Q.8) of an object property of the device, either absolute or relative to `base`:

```text
bacnet://<device>/<object-type>,<instance>[/<property>[/<index>]][?<query>]
bacnet://.this/<object-type>,<instance>[/<property>[/<index>]][?<query>]
./<object-type>,<instance>[/<property>[/<index>]][?<query>]
```

- **Object type and property:** each is a number or a BACnet identifier, for example `analog-value` or `priority-array`.
- **Omitted property:** the Form addresses `present-value` (85).
- **Index:** addresses one element of an array property. Index 0 is the array size.
- **Device:** an absolute `href` must name the device of `base`.
- **Path:** URI template expressions are not allowed in the path.

| Term | Meaning |
|---|---|
| `contentType` | Optional. If present it must be `application/octet-stream`. |
| `op` | `readproperty`, `writeproperty`, `observeproperty` and `unobserveproperty`. The default is read and write, or read only for a `readOnly` property. |
| `bacv:usesService` | `ReadProperty`, `WriteProperty`, `SubscribeCOV`, `AddListElement` or `RemoveListElement`, and for events and actions `GetEventInfo` or `AcknowledgeAlarm`. Without it, the operation decides. |
| `bacv:hasDataType` | The BACnet data type, with an `@type` of `bacv:Boolean`, `Unsigned`, `Signed`, `Real`, `Double`, `OctetString`, `String`, `BitString`, `Enumerated`, `Date`, `Time`, `ObjectIdentifier`, `WeekNDay`, `Sequence`, `SequenceOf`, `List`, `Choice` or `Null`. Constructed types take `bacv:hasMember` or `bacv:hasNamedMember`. `bacv:isISO8601`, `bacv:hasBinaryRepresentation` and `bacv:hasValueMap` shape the logical value. |

Without `bacv:hasDataType`, the application tags the device sends decide the value. A write then uses the type the device returned in the last read of that property.

### Query parameters

These query parameters may be literals or URI variables, for example `?commandPriority=8` or `{?commandPriority}`. A URI variable takes the `default` of its `uriVariables` definition, either on the property or at Thing level; without a default, the protocol default applies.

| Key | Applies to | Meaning |
|---|---|---|
| `commandPriority` | `writeproperty` with WriteProperty | The priority 1-16 of the command (6 is reserved for minimum on/off) |
| `relinquish` | `writeproperty` with WriteProperty | `true` writes Null, which relinquishes the command at that priority |
| `covIncrement` | `observeproperty` | Uses SubscribeCOVProperty with this COV increment instead of SubscribeCOV |

### Properties

- **Reading:** `readproperty` uses ReadProperty.
- **Writing:** `writeproperty` uses WriteProperty, or AddListElement/RemoveListElement for list properties.
- **Observing:** `observeproperty` subscribes with confirmed COV notifications. Subscriptions last 300 s and are renewed every 150 s. Each notification updates the OPC UA variable of every tag that reads the property as it arrives, without waiting for the next poll; polling at the tag's `pollingTime` only refreshes the last notified value.
- **Quality:** the status flags of a value set its OPC UA status:

  | Status flag | OPC UA status |
  |---|---|
  | fault | `BadDeviceFailure` |
  | out-of-service | `UncertainSubstituteValue` |
  | overridden | `GoodLocalOverride` |

  An observed property reports `BadWaitingForInitialData` until its first notification arrives.
- **Errors:** an unknown object or property reads as `BadNodeIdUnknown`.

When the asset is created, it rejects Forms that break a rule of the binding. Examples:

- an unknown service or data type;
- `writeproperty` on a `readOnly` property;
- a query key that does not apply to the operation;
- a command priority out of range;
- an `href` naming another device;
- the content of a File object, which needs Stream Access.

## Events and actions

Every Form of an event addresses the `recipient-list` (102) of a Notification Class object, for example `./notification-class,7/recipient-list`. The default ops are `subscribeevent` and `unsubscribeevent`.

**Subscribing:**
- The translator adds its own BACnet/IP address and port to the recipient list with AddListElement. The entry covers all days, all times and all transitions, with confirmed notifications.
- It first removes the stale entries it left on an earlier run.
- Unsubscribing removes the entry again.

**Event notifications:**
- They become OPC UA alarm conditions.
- Severity: the BACnet priority 0-255 maps onto 1000-1.
- Event time: in the device's time zone, which `utc-offset` and `daylight-savings-status` give.
- Event values: their fields are reported as condition attributes.
- Acknowledgement: acknowledging a condition sends AcknowledgeAlarm.

**Actions:** a Form that addresses the Device object and uses `bacv:usesService` provides one of these actions (op `invokeaction`):

| Service | Action |
|---|---|
| `GetEventInfo` | GetEventInformation, all pages. The output is a JSON array of the active events (`source`, `toState`, `time`, `prio`, `ackReq`, `message`, ...) and a flag for more events. |
| `AcknowledgeAlarm` | Acknowledges an event. Pass the inputs `source` (the object IRI), `toState` (`offnormal`, `fault` or `normal`), `eventTime`, and optionally `ackSource` and `ackTime`. Pass them positionally by the action's input schema, or as one JSON object. |

## Discovery and browsing

`DiscoverAssets` broadcasts Who-Is and lists the devices that answer within 10 s.

`BrowseAndGenerateTD` reads the device's `object-list`; if the device cannot send it in one piece, it reads the list element by element. It then describes:

- **Properties:** the `present-value` of every analog, binary, multi-state, integer, positive-integer, large-analog, character-string and accumulator object.
  - Binary values map to booleans.
  - Multi-state values map to the texts of their `state-text`.
  - Inputs and accumulators are read-only.
  - Objects that report COV are observable when the device supports SubscribeCOV.
- **Events:** one per Notification Class object.
- **Actions:** `GetCurrentEvents` and `AcknowledgeEvent`, if the device supports the services.

See [BACNet.td.jsonld](../../Samples/BACNet.td.jsonld).

## Limitations

- Only confirmed COV and event notifications are received; unconfirmed notifications are not supported.
- Segmented responses are not supported. The browse falls back to reading the `object-list` element by element, but other properties must fit into one APDU.
- Every event affordance of a Thing receives the events of all its Notification Classes.
- The recipient-list entries use the process identifier `0x5545`, which is shared by all translator instances.
