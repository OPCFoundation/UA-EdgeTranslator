# OPC Classic Data Access

The OPCDA driver implements the [W3C WoT OPC DA binding](https://w3c.github.io/wot-binding-templates/bindings/protocols/opcda/index.html) (vocabulary `https://www.w3.org/2026/wot/opcda`, prefix `opcdav`, which a Thing Description declares in its `@context`). It reads, writes and observes the items of a local OPC DA 1.0, 2.0 or 3.0 server.

## Prerequisites

- Run the native `win-x86` translator build. Containers and remote DCOM hosts are unsupported.
- Run the OPC DA server and the translator on the same Windows machine: the binding uses local COM only.
- Install the 32-bit OPC Foundation Classic Core Components redistributable, which registers OpcEnum and the proxy/stub DLLs.
- The server must be a local (out-of-process) COM server. A server that registers only an `InprocServer32` DLL cannot be activated.
- Keep the complete published `drivers\opcda` directory.

## Server URI

The `base` of a Thing Description is the server URI:

```text
opcda://localhost/<ProgID>/
opcda://localhost/<CLSID>/
```

The host is always `localhost`, and the trailing slash is required. The server is named by its ProgID, for example `Matrikon.OPC.Simulation.1`, or by its CLSID with or without braces. A URI has no port, user information, query or fragment.

## Forms

The `href` of a Form is the item ID relative to the server URI. It is a single path segment in which `/`, `?`, `#`, `%` and spaces are percent-encoded, for example `Bucket%20Brigade.Real8`. An `href` of `./` addresses the server object, whose Form reads the server status: `state`, `startTime`, `currentTime`, `lastUpdateTime`, `groupCount`, `bandWidth`, `version` and `vendorInfo`. In OPC UA this is a value of the structured DataType `OpcDaServerStatusType`.

| Term | Meaning |
|---|---|
| `opcdav:type` | The requested data type: `VT_BOOL`, `VT_I1`, `VT_UI1`, `VT_I2`, `VT_UI2`, `VT_I4`, `VT_UI4`, `VT_I8`, `VT_UI8`, `VT_R4`, `VT_R8`, `VT_CY`, `VT_DATE` or `VT_BSTR` (compact or expanded IRI). Without it, the canonical data type of the item is used. |
| `opcdav:array` | Requests `VT_ARRAY` of `opcdav:type`, on a property of type `array` |
| `opcdav:accessPath` | The access path of the item |
| `opcdav:maxAge` | The maximum age in ms of a value read from the cache (OPC DA 3.0); `0` reads from the device |
| `opcdav:updateRate` | The update rate in ms of the group of an observed item (default 1000) |
| `opcdav:deadband` | The percent deadband (0-100) of an observed analog item |
| `opcdav:propertyId` | Reads an item property instead of the item value (readproperty only) |
| `opcdav:timeout` | The timeout of an operation in ms |

`readproperty` reads the item through an inactive group. `writeproperty` writes the value, converted to `opcdav:type`; a value outside that type's range is rejected rather than truncated. `observeproperty` adds the item to an active group for each update rate and deadband, and the host reports the latest data change notification. `VT_DATE` values are RFC 3339 date-times in the time zone that item property 108 reports, and `VT_CY` values are numbers. OPC DA qualities are mapped onto OPC UA status codes, including the limit bits.

Forms that break a rule of the binding are rejected when the asset is created. Examples are an unknown data type, `writeproperty` on a `readOnly` property, an `array` property without `opcdav:array`, or a server-object Form with `writeproperty`.

## Thing Descriptions written before the binding

Thing Descriptions with a `base` of `opc.da://<host>/<ProgID>`, verbatim item IDs as `href`, an `xsd:` `type` and `pollingTime` are still accepted and mapped onto the binding. The host must be local.

## Discovery and browsing

`DiscoverAssets` lists the OPC DA servers that OpcEnum enumerates on the local computer. `BrowseAndGenerateTD` browses the server and describes every item whose canonical data type the binding defines:

- item property 1 gives the type;
- item property 5 gives readOnly;
- item property 6 gives the update rate.

It also adds a `ServerStatus` property.

See [Matrikon OPC DA Simulation Server.td.jsonld](../../Samples/Matrikon%20OPC%20DA%20Simulation%20Server.td.jsonld).
