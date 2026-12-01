# OPC Classic Historical Data Access

The OPCHDA driver implements the [W3C WoT OPC HDA binding](https://w3c.github.io/wot-binding-templates/bindings/protocols/opchda/index.html) (vocabulary `https://www.w3.org/2026/wot/opchda`, prefix `opchdav`, which a Thing Description declares in its `@context`). It exposes the items of a local OPC HDA 1.20 historian as OPC UA variables, and the variables support the OPC UA history services.

## Prerequisites

- Run the native `win-x86` translator build. Containers and remote DCOM hosts are unsupported.
- Run the historian and the translator on the same Windows machine: the binding uses local COM only.
- Install the 32-bit OPC Foundation Classic Core Components redistributable, which registers OpcEnum and the proxy/stub DLLs.
- The historian must be a local (out-of-process) COM server. A server that registers only an `InprocServer32` DLL cannot be activated, for example the Siemens `SiemensOPC.CmnHDAServer.1`.
- Keep the complete published `drivers\opchda` directory. It contains `OpcComRcw.dll`, `OpcNetApi.dll` and `OpcNetApi.Com.dll`.

## Server URI

The `base` of a Thing Description is the server URI:

```text
opchda://localhost/<ProgID>/
opchda://localhost/<CLSID>/
```

The host is always `localhost`, and the trailing slash is required. The binding has no URI form from before the binding.

## Forms

The `href` of a Form is the item ID relative to the server URI. It is a single, percent-encoded path segment, for example `Plant1.Unit3.Reactor%2FTemperature`. An `href` of `./` addresses the server object, whose `readproperty` Form reads the historian status: `state`, `currentTime`, `startTime`, `version`, `maxReturnValues`, `statusString` and `vendorInfo`. In OPC UA this is a value of the structured DataType `OpcHdaServerStatusType`.

Every property with an `opchda` Form must be `readOnly`. The binding defines no `writeproperty`: history is changed through OPC UA HistoryUpdate.

| Term | Meaning |
|---|---|
| `opchdav:updateInterval` | The update interval in ms of `observeproperty` (required with it) |
| `opchdav:timeout` | The timeout of an operation in ms |

The Form operations map as follows:

- `readproperty` reads the most recently historized value with `ReadRaw`, using an unspecified start time, the end time `NOW`, one value and no bounds.
- `observeproperty` advises the item with `AdviseRaw` at the update interval. The host polls the variable at that interval and reports the latest value the historian delivered. A historian that cannot advise the item is read at the update interval instead.

## OPC UA history

Each item variable is `Historizing` while the historian archives the item (attribute 5). Its `HistoricalDataConfiguration` reports:

- `Stepped` (attribute 4) and `Definition` (attribute 6);
- the aggregates the historian lists;
- the update capabilities that `IOPCHDA_SyncUpdate::QueryCapabilities` reports.

The OPC UA history services map onto the synchronous methods of the historian:

| OPC UA | OPC HDA |
|---|---|
| ReadRawModifiedDetails (raw) | `ReadRaw`, honouring `returnBounds` and the maximum values per call; a continuation point resumes after the last returned timestamp |
| ReadRawModifiedDetails (modified) | `ReadModified`, with the edit type as `HistoryModifiedData` |
| ReadProcessedDetails | `ReadProcessed` with the aggregate of the binding's table (`Interpolative`, `Total`, `Average`, `TimeAverage`, `Count`, `Minimum`, `Maximum`, `Start`, `End`, `Delta`, `Range`, `DurationGood`, `PercentGood`, `WorstQuality`, …); other aggregates return `BadAggregateNotSupported` |
| ReadAtTimeDetails | `ReadAtTime` |
| UpdateDataDetails | `Insert`, `Replace` or `InsertReplace` |
| DeleteRawModifiedDetails | `DeleteRaw` |
| DeleteAtTimeDetails | `DeleteAtTime` |

OPC HDA qualities are mapped onto OPC UA status codes. `NoBound`, `NoData`, `DataLost` and `Conversion` become `BadBoundNotFound`, `BadNoData`, `BadDataLost` and `BadTypeMismatch`, and the raw, calculated, interpolated, partial and extra-data flags become historian bits. Annotations are not supported.

## Discovery and browsing

`DiscoverAssets` lists the OPC HDA servers that OpcEnum enumerates on the local computer. `BrowseAndGenerateTD` browses the historian (up to 10000 items) and describes every item as a `readOnly` property:

- the data type (attribute 1) gives the type;
- the description (2) and engineering units (3) give `description` and `unit`;
- an item that archives (5) is observable, with an update interval no shorter than its minimum time interval (15) and at least 1000 ms.

Items whose data type the binding does not define are skipped.

See [OPC HDA Historian.td.jsonld](../../Samples/OPC%20HDA%20Historian.td.jsonld).
