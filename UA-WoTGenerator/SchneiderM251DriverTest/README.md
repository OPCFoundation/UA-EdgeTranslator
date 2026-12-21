# Schneider Electric M251 Driver Test Project (EcoStruxure Machine Expert, TM251MESE)

This sample is a self-contained test rig for the
[`ModbusTCPProtocolDriver`](../../ProtocolDrivers/ModbusTCP/ModbusTCPProtocolDriver.cs)
and the Machine Expert path of the
[`SchneiderImporter`](../SchneiderImporter.cs) in this solution. It runs on a
Modicon **M251** (tested against a TM251MESE; the M241 and M262 work the same way) and
exercises **every elementary type the controller can serve over Modbus**:
`INT`, `UINT`, `WORD`, `DINT`, `UDINT`, `DWORD`, `REAL`, `TIME`, `DATE`, `TOD`, `DT`,
`LINT`, `ULINT`, `LWORD`, `LREAL` and `LTIME`, plus one- and two-dimensional arrays, structures
(with an enumeration, a `STRING`, a nested structure and an array member) and an array of structures.
UA-WoTGenerator turns each array into one array property and each structure into an object property whose
layout UA Edge Translator maps onto an OPC UA structure DataType created on the fly.
`BOOL`, `BYTE`, `SINT`, `USINT` and `STRING`, which the Modbus server cannot serve on their own,
are animated as well and mirrored into words; inside a structure they are read as they are.

The embedded Modbus TCP server of the M251 is always on, needs no configuration and serves the
`%MW` memory as holding registers on **unit ID 255** (holding register `i` is `%MWi`). All variables
of the test are therefore located on `%MW`, `%MD` and `%ML`.

All live variables change continuously, driven by these pattern generators:

| Pattern      | Period          | Variables                                                                                     |
|-------------:|:---------------:|-----------------------------------------------------------------------------------------------|
| Sine wave    | `Sine_Period_ms` (4 s) | `Sine_INT`, `SInt_Sine`, `Sine_DINT`, `Sine_REAL`, `Sine_LREAL`, `Wave_INT[0..7]` (45° apart) |
| Sine wave    | 1, 2, 4, 8 s    | `Wave_REAL[0..3]`                                                                             |
| Sawtooth     | 5 s             | `Saw_UINT`, `Byte_Saw`, `Saw_UDINT`, `Saw_LINT`                                               |
| Triangle     | 6 s             | `Triangle_INT`, `USInt_Triangle`                                                              |
| Square       | 2 s             | `Square_WORD` (`16#00FF` / `16#FF00`), `Flags_WORD` bit 0                                     |
| Walking bit  | 1.6 s / 6.4 s   | `Walking_Bit` (16 bits), `Pattern_LWORD` (64 bits), 100 ms per step                           |
| Random       | every cycle     | `Random_DWORD`, `Random_REAL` (xorshift32)                                                    |
| Marquee      | 250 ms per char | `Text_Chars[0..7]` (character codes of a scrolling `STRING`)                                  |
| Clock        | live            | `Clock_DT`, `Clock_DATE`, `Clock_TOD` (start at `Clock_Set_DT`)                               |
| Counters     | every cycle     | `Cycle_Count`, `Counter_ULINT`, `Uptime_TIME`, `Uptime_LTIME`                                 |
| Axes         | `Sine_Period_ms` | `Axes[0..2]` (sine/cosine, 120° apart, with a state machine), `Axis_Live` (follows `Axis_Command`) |
| Cell         | live            | `Cell` (alarm, integrated energy, copy of `Axis_Live`, temperatures 90° apart)                |
| Matrix       | 1 s             | `Matrix_INT[0..2, 0..3]` (row × 100 + column × 10 + seconds MOD 10)                          |

## 1. Files in this folder
```
SchneiderM251DriverTest/
├── README.md               ← this document
├── E_AxisState.st          ← DUT: the enumeration of the axis states
├── ST_Axis.st              ← DUT: the structure of an axis
├── ST_Cell.st              ← DUT: the structure of a cell, which nests an ST_Axis
├── GVL_EdgeTranslator.st   ← global variable list with the Modbus image (all located variables)
├── SR_Main_Declaration.st  ← the variables of the program SR_Main (upper pane of its editor)
├── SR_Main_Implementation.st ← the code of SR_Main, called by the MAST task, that animates them (lower pane)
└── M251_EdgeTranslator.xml ← reference PLCopen XML export of all of them, as Machine Expert writes it
```

Machine Expert projects (`*.project`) are binary, so the program is kept as Structured Text that you paste
into your project. `M251_EdgeTranslator.xml` lets you try UA-WoTGenerator without Machine Expert and compare
its Thing Model with the one generated from your own export.

## 2. Memory map and type coverage
Machine Expert (CODESYS) counts `%MD` in double words and `%ML` in long words, so `%MDi` starts at
holding register `2i` and `%MLi` at `4i`. Machine Expert only accepts structures (and arrays of them) and the
types `DATE`, `TOD` and `DT` on `%ML` addresses; a `DATE`, `TOD` or `DT` keeps its 32-bit value in the first two
registers of its `%ML`. The M251 stores the low word of a 32- or 64-bit value first
(CDAB), which the generated forms declare with `modv:mostSignificantWord: false`.

**Setpoints** (in the retained area `%MW0`..`%MW999`; written by UA Edge Translator):

| Variable         | Type    | Address | Registers | Effect of a write                                                         |
|------------------|---------|---------|-----------|----------------------------------------------------------------------------|
| `Amplitude`      | `INT`   | `%MW0`  | 0         | Amplitude of `Sine_INT`, `Triangle_INT` and `Wave_INT` (default 1000)       |
| `Sine_Period_ms` | `UINT`  | `%MW1`  | 1         | Period of the sine waves in ms (default 4000, at least 100)                 |
| `Control_Word`   | `WORD`  | `%MW2`  | 2         | Bit 0 freezes the waves, bit 1 resets the counters and clears itself, bit 2 inverts the square wave |
| `Echo_In`        | `INT`   | `%MW3`  | 3         | Appears negated in `Echo_Out`                                              |
| `Offset_DINT`    | `DINT`  | `%MD2`  | 4..5      | Added to `Sine_DINT`                                                       |
| `Gain_REAL`      | `REAL`  | `%MD3`  | 6..7      | Scales `Sine_REAL` and `Sine_LREAL` (default 1.0)                          |
| `Setpoint_LREAL` | `LREAL` | `%ML2`  | 8..11     | Appears doubled in `Echo_LREAL`                                            |
| `Clock_Set_DT`   | `DT`    | `%ML3`  | 12..13    | Restarts the simulated clock at this date and time (14..15 unused)          |
| `Axis_Command`   | `ST_Axis` | `%ML4` | 16..31   | `Axis_Live` follows its `Enabled`, `Velocity` and `Name`; above 1000 mm/s it goes to `Fault` |

**Live values** (outside the retained area, from `%MW1000`):

| Type                   | Variable                       | Address           | Registers  | Importer maps to                      |
|------------------------|--------------------------------|-------------------|------------|---------------------------------------|
| `INT`                  | `Sine_INT`, `Triangle_INT`     | `%MW1000`, `%MW1003` | 1000, 1003 | `xsd:short`                        |
| `UINT`                 | `Saw_UINT`                     | `%MW1001`         | 1001       | `xsd:unsignedShort`                   |
| `WORD`                 | `Square_WORD`                  | `%MW1002`         | 1002       | `xsd:unsignedShort`                   |
| `BOOL` ×5 in a `WORD`  | `Flags_WORD`                   | `%MW1004`         | 1004       | `xsd:unsignedShort`                   |
| `WORD`                 | `Walking_Bit`                  | `%MW1005`         | 1005       | `xsd:unsignedShort`                   |
| `BYTE` as `INT`        | `Byte_Saw`                     | `%MW1006`         | 1006       | `xsd:short`                           |
| `SINT` as `INT`        | `SInt_Sine`                    | `%MW1007`         | 1007       | `xsd:short`                           |
| `USINT` as `INT`       | `USInt_Triangle`               | `%MW1008`         | 1008       | `xsd:short`                           |
| `INT`                  | `Echo_Out`                     | `%MW1009`         | 1009       | `xsd:short`                           |
| `STRING` as `ARRAY[0..7] OF INT` | `Text_Chars`         | `%MW1010`         | 1010..1017 | array of 8 `xsd:short`                |
| `ARRAY[0..7] OF INT`   | `Wave_INT`                     | `%MW1020`         | 1020..1027 | array of 8 `xsd:short`                |
| `ARRAY[0..3] OF REAL`  | `Wave_REAL`                    | `%MD514`          | 1028..1035 | array of 4 `xsd:float`                |
| `DINT`                 | `Sine_DINT`                    | `%MD518`          | 1036..1037 | `xsd:integer`                         |
| `UDINT`                | `Saw_UDINT`, `Cycle_Count`     | `%MD519`, `%MD524` | 1038, 1048 | `xsd:unsignedInt`                    |
| `DWORD`                | `Random_DWORD`                 | `%MD520`          | 1040..1041 | `xsd:unsignedInt`                     |
| `REAL`                 | `Sine_REAL`, `Random_REAL`     | `%MD521`, `%MD522` | 1042, 1044 | `xsd:float`                          |
| `TIME`                 | `Uptime_TIME`                  | `%MD523`          | 1046..1047 | `xsd:unsignedInt`, milliseconds       |
| `LREAL`                | `Sine_LREAL`, `Echo_LREAL`     | `%ML264`, `%ML269` | 1056, 1076 | `xsd:double`                         |
| `LINT`                 | `Saw_LINT`                     | `%ML265`          | 1060..1063 | `xsd:long`                            |
| `ULINT`                | `Counter_ULINT`                | `%ML266`          | 1064..1067 | `xsd:unsignedLong`                    |
| `LWORD`                | `Pattern_LWORD`                | `%ML267`          | 1068..1071 | `xsd:unsignedLong`                    |
| `LTIME`                | `Uptime_LTIME`                 | `%ML268`          | 1072..1075 | `xsd:unsignedLong`, nanoseconds       |
| `ST_Axis`              | `Axis_Live`                    | `%ML270`          | 1080..1095 | structure `ST_Axis`                   |
| `ST_Cell`              | `Cell`                         | `%ML274`          | 1096..1123 | structure `ST_Cell` (nests `ST_Axis`) |
| `ARRAY[0..2] OF ST_Axis` | `Axes`                       | `%ML281`          | 1124..1171 | array of 3 `ST_Axis`                  |
| `ARRAY[0..2, 0..3] OF INT` | `Matrix_INT`               | `%MW1172`         | 1172..1183 | array of 12 `xsd:short`, row by row   |
| `DATE`                 | `Clock_DATE`                   | `%ML296`          | 1184..1185 | `xsd:unsignedInt`, seconds since 1970-01-01 |
| `TOD`                  | `Clock_TOD`                    | `%ML297`          | 1188..1189 | `xsd:unsignedInt`, milliseconds since midnight |
| `DT`                   | `Clock_DT`                     | `%ML298`          | 1192..1193 | `xsd:unsignedInt`, seconds since 1970-01-01 00:00:00 |

**Structures** (`ST_Axis.st`, `ST_Cell.st`). The controller aligns every member to its size, up to 8 bytes, pads a
structure to a multiple of its largest alignment and stores a `STRING(n)` in n + 1 bytes; the importer lays the
members out the same way and writes the byte offsets into a `modv:structureDefinition`:

| `ST_Axis` member | Type          | Byte | | `ST_Cell` member | Type                 | Byte   |
|------------------|---------------|------|-|------------------|----------------------|--------|
| `Position`       | `REAL`        | 0    | | `Alarm`          | `BOOL`               | 0      |
| `Velocity`       | `REAL`        | 4    | | `Energy_kWh`     | `LREAL`              | 8      |
| `Torque`         | `INT`         | 8    | | `Axis`           | `ST_Axis`            | 16..47 |
| `Enabled`        | `BOOL`        | 10   | | `Temperatures`   | `ARRAY[0..3] OF INT` | 48..55 |
| `State`          | `E_AxisState` (`INT`) | 12 | |                |                      |        |
| `Moves`          | `UDINT`       | 16   | |                  |                      |        |
| `Name`           | `STRING(11)`  | 20..31 | |                |                      |        |

A structure is stored byte by byte, its first byte in the low byte of its first register, which the forms
declare with `modv:mostSignificantByte: true` and `modv:mostSignificantWord: false`, like the 32- and 64-bit
values. So, unlike a single `STRING`, the `Name` inside a structure reads as text.

`Flags_WORD` packs `BOOL`s, because the M251 serves no coils for `%M` and the importer reads whole registers:
bit 0 is the square wave, bit 1 is set while the sine is positive, bit 2 is a 1 Hz heartbeat that keeps running
while the waves are frozen, bit 3 is set while they are frozen, and bit 4 is set for 5 s after the program
started or `Clock_Set_DT` was written. `Square_WORD` alternates between 255 and 65280, so a swapped byte order
shows up at once. `Text_Chars` holds character codes (85 is `U`, 65 is `A`, ...).

## 3. Add the program to your Machine Expert project
Prerequisites: EcoStruxure Machine Expert V2.x, a project with the TM251MESE whose MAST task calls `SR_Main`
(the default of a new M251 project), and a PC on the same subnet as the controller (192.168.178.x).

1. Add the data types first, one DUT per file and in this order, because each one uses the one before:
   `E_AxisState.st`, `ST_Axis.st`, `ST_Cell.st`. For each: right-click **Application** → **Add Object** →
   **DUT…**, enter the file name without `.st` as its name (it must equal the name after `TYPE`), click **Add**,
   then select everything in the DUT editor (**Ctrl+A**) and replace it with the whole file. A DUT holds exactly
   one `TYPE`; pasting several into one DUT leaves the others unknown (`C0077: Unknown type: 'ST_Axis'`).
2. In the **Devices** tree, right-click **Application** → **Add Object** → **Global Variable List…**,
   name it `GVL_EdgeTranslator` and click **Add**.
3. Open it and replace its content with the whole of `GVL_EdgeTranslator.st` (the comments may stay).
4. Open `SR_Main`. Its editor has two panes:
   - the **declaration** pane (top, `PROGRAM SR_Main VAR END_VAR`): select all of it (**Ctrl+A**) and replace it
	 with the whole of `SR_Main_Declaration.st`;
   - the **implementation** pane (bottom, empty): click into it, select all and paste the whole of
	 `SR_Main_Implementation.st`.

   Errors such as `C0006: ',', AT or ':' expected instead of ':='` or `C0135: This code is not supported in
   declaration part` mean that code landed in the declaration pane.
5. Check **Application → Task Configuration → MAST**: `SR_Main` must be in its list of POUs
   (the default cyclic interval of 20 ms is fine).
6. **Build → Build** (F11). The message window must show 0 errors. The warning that the POU `CheckBounds` for
   implicit checks is missing can be ignored, or cleared with right-click **Application** → **Add Object** →
   **POU for implicit checks…** → check **Bounds checking** (`CheckBounds`) → **Add**.

The `%MW` memory is mapped without any device configuration. If you changed the Ethernet security settings
of the controller, check that the Modbus server is still enabled in the **Ethernet_1** configuration of
**MyController**.

## 4. Download to the PLC and start it
1. The downloaded application carries the IP settings of the controller, which replace the address you set
   with **Process communication settings**. So first double-click **Ethernet_1** under **MyController** in the
   **Devices** tree and set **IP address by configuration** → **Fixed IP address**: `192.168.178.5`, subnet mask
   `255.255.255.0`, the gateway of your network (for example `192.168.178.1`). Otherwise the controller takes
   the project's default address (DHCP, BOOTP or another fixed address) after the download, and the
   **Controller selection** lists it a second time under that address. Build again (F11).
2. Double-click **MyController** in the **Devices** tree and open the **Controller selection** tab.
   Machine Expert scans the network and lists the controllers it finds. Select the TM251MESE at
   **192.168.178.5** and click **Set active path** (or double-click the row; it turns bold). Click **Refresh**
   if it is missing; if it is not listed at all, set the connection mode to the IP address and enter
   `192.168.178.5`. Some firmware versions ask you to log in to the device with a user name and password the
   first time, and to change the default password.
3. **Online → Login** (Ctrl+F8), not **Multiple Download**. Machine Expert reports that the application does
   not exist on the controller or differs from it; confirm the **download**.
4. **Online → Start** (F5). The controller LED **RUN** turns steady green.
5. Open `GVL_EdgeTranslator` while logged in: the values in the **Value** column change continuously.
6. To keep the program after a power cycle, use **Online → Create boot application** while logged in
   (Machine Expert usually creates it on download already).
7. **Online → Logout** when you are done; the controller keeps running.

Downloading the application initializes the setpoints to their initial values. After that, they are kept in
the retained `%MW0`..`%MW999` area, so values written from UA Edge Translator survive a power cycle.

## 5. Export the variables for UA-WoTGenerator
1. In Machine Expert, select **Application** in the **Devices** tree.
2. **Project → Export PLCopenXML…**, keep the selected objects checked and save the file, for example as
   `M251_EdgeTranslator.xml`.

Only located variables reach the Thing Model, and the importer needs the declarations of their data types, so
export `GVL_EdgeTranslator` together with `E_AxisState`, `ST_Axis` and `ST_Cell` (or the whole application); the
variables of `SR_Main` are only counted as unlocated. Without the DUTs, the structure variables are skipped.

## 6. Generate the Thing Model
Build the generator once (see [Building the UA-WoTGenerator Tool](../../README.md#building-the-ua-wotgenerator-tool)):
```powershell
cd <repo-root>
dotnet build UA-WoTGenerator\UA-WoTGenerator.csproj -c Release /p:Platform=x64
```
Copy your export (or the reference `M251_EdgeTranslator.xml` from this folder) to
`UA-WoTGenerator\bin\x64\Release\net11.0` and run the tool there:
```powershell
cd <repo-root>\UA-WoTGenerator\bin\x64\Release\net11.0
.\UA-WoTGenerator.exe
```
The console reports
```
Schneider Machine Expert: 42 properties, 0 variables skipped, 32 unlocated variables ignored.
```
and the tool writes `M251_EdgeTranslator.tm.jsonld` next to the export. Its `base` is
`modbus+tcp://{{address}}:{{port}}/255`. Each located variable becomes a writable, observable property
polled every second; an array becomes one property of `type: array` that reads all its elements in one
request (`modv:elementCount`), and a structure one property of `type: object` whose form carries its layout.
The comment of each declaration becomes the description of its property, for example:
```json
"Clock_DT": {
  "type": "integer",
  "description": "Simulated clock: Clock_Set_DT plus the time since it was written (%MW1192..%MW1193) (DATE_AND_TIME, in seconds since 1970-01-01 00:00:00)",
  "readOnly": false,
  "observable": true,
  "minimum": 0,
  "maximum": 4294967295,
  "forms": [
	{
	  "href": "1192?quantity=2",
	  "op": [ "readproperty", "writeproperty", "observeproperty" ],
	  "modv:type": "xsd:unsignedInt",
	  "modv:entity": "HoldingRegister",
	  "modv:mostSignificantByte": true,
	  "modv:mostSignificantWord": false,
	  "modv:pollingTime": 1000
	}
  ]
}
```
A structure lists its members with their byte offsets (shortened here):
```json
"Axis_Command": {
  "type": "object",
  "description": "Axis_Live follows Enabled, Velocity and Name; Fault above 1000 mm/s (%MW16..%MW31)",
  "forms": [
	{
	  "href": "16?quantity=16",
	  "modv:entity": "HoldingRegister",
	  "modv:structureDefinition": {
		"modv:typeName": "ST_Axis",
		"modv:byteSize": 32,
		"modv:fields": [
		  { "modv:name": "Position", "modv:type": "xsd:float", "modv:byteOffset": 0, "description": "Position in mm (byte 0)" },
		  { "modv:name": "Enabled", "modv:type": "xsd:boolean", "modv:byteOffset": 10, "description": "TRUE while the axis is enabled (byte 10)" },
		  { "modv:name": "Name", "modv:type": "xsd:string", "modv:byteOffset": 20, "modv:length": 12, "description": "Name of the axis (bytes 20..31)" }
		]
	  },
	  "modv:mostSignificantByte": true,
	  "modv:mostSignificantWord": false,
	  "modv:pollingTime": 1000
	}
  ]
}
```

## 7. Load the Thing Model into UA Edge Translator
Open the dashboard's **WoT Files** page, click **Import WoT File** and pick `M251_EdgeTranslator.tm.jsonld`.
The **Create Thing Description** dialog asks for the placeholders: enter `192.168.178.5` for `address`,
`502` for `port`, and a name such as `M251`, then click **Create & Import**. Alternatively, replace
`{{address}}`, `{{port}}` and `{{name}}` by hand and upload the file through the OPC UA File API under the
asset node, or copy it into `settings/`.

Connect any OPC UA client: there is one variable per property, and the values follow the patterns of
section 2. The asset's namespace gets the structure DataTypes `ST_AxisType` and `ST_CellType` (with
`ST_CellType.Axis` of type `ST_AxisType` and `Temperatures` an `Int16` array), so `Axis_Command`, `Axis_Live`
and `Cell` are structure values and `Axes` an array of `ST_AxisType`; `Wave_INT`, `Wave_REAL`, `Text_Chars` and
`Matrix_INT` are arrays.

## 8. Test the write path
Write the setpoints from the OPC UA client and watch the live values react:

| Write                                   | Expected result                                                          |
|-----------------------------------------|---------------------------------------------------------------------------|
| `Amplitude` = 5000                      | `Sine_INT`, `Triangle_INT` and `Wave_INT` swing between -5000 and 5000 |
| `Sine_Period_ms` = 10000                | The sine waves slow down to a 10 s period                                |
| `Control_Word` = 1                      | All waves freeze; `Flags_WORD` bit 3 is set, the heartbeat (bit 2) keeps blinking |
| `Control_Word` = 2                      | `Cycle_Count` and `Counter_ULINT` restart at 0; `Control_Word` returns to 0 |
| `Control_Word` = 4                      | `Square_WORD` and `Flags_WORD` bit 0 are inverted                        |
| `Echo_In` = 1234                        | `Echo_Out` = -1234                                                       |
| `Offset_DINT` = 5000000                 | `Sine_DINT` swings between 4000000 and 6000000                           |
| `Gain_REAL` = 2.5                       | `Sine_REAL` swings between -250 and 250, `Sine_LREAL` between -2.5 and 2.5 |
| `Setpoint_LREAL` = 3.14159              | `Echo_LREAL` = 6.28318                                                   |
| `Clock_Set_DT` = seconds since 1970     | `Clock_DT`, `Clock_DATE` and `Clock_TOD` restart at that time; `Flags_WORD` bit 4 is set for 5 s |
| `Axis_Command.Enabled` = true           | `Axis_Live` goes to `Running` (1), its `Position` grows by `Velocity` mm/s and `Moves` counts up |
| `Axis_Command.Velocity` = 2000          | `Axis_Live.State` goes to `Fault` (2) until the velocity is 1000 mm/s or less again |
| `Axis_Command.Name` = `Spindle`         | `Axis_Live.Name` and `Cell.Axis.Name` read `Spindle`                      |

A write of a structure reads its registers first and writes them back with the changed members, so writing a
single field of `Axis_Command` keeps the others. The `Name` takes at most 11 characters.

The controller has no time zone, so write the local time as if it were UTC, for example
`[DateTimeOffset]::new((Get-Date).Ticks, [TimeSpan]::Zero).ToUnixTimeSeconds()` in PowerShell.

## 9. Notes
- **Unit ID 255.** The M251 serves its `%MW` memory on unit ID 255; the other unit IDs reach the exchange
  area of a **Modbus TCP Slave Device**, if one is configured. UA-WoTGenerator writes unit ID 255 into the
  `base` of every Machine Expert Thing Model.
- **No coils.** The M251 serves `%MW` holding registers only (`%I`/`%Q` through function codes 1 and 2), so
  `BOOL`s, `%MX` bits and bytes have to be packed into words, as `Flags_WORD` does.
- **Word consistency.** The Modbus server answers between two MAST cycles, but only a single register is
  guaranteed to be consistent; a 32- or 64-bit value that changes every cycle (`Random_DWORD`, `Counter_ULINT`)
  can occasionally be read half old and half new.
- **Strings.** The controller stores the first character of a `STRING` in the low byte of a register, which the
  Modbus binding of a single value reads the other way round, so `Text_Chars` publishes one character code per
  word. Inside a structure, the layout states the byte order, and a `STRING` member reads as text.
- **Structure consistency.** A structure (up to 123 registers) is read and written with one request each, so its
  members are consistent with each other, unlike separate variables. Larger structures are skipped; locate their
  members as separate variables. Arrays of elementary values that exceed one request are expanded into one
  property per element, up to 256 elements.
- **Retained memory.** `%MW0`..`%MW999` keep their values over a power cycle, `%MW1000`..`%MW59999` start at 0.

## 10. Troubleshooting checklist
| Symptom                                                     | Likely cause / fix                                                                 |
|-------------------------------------------------------------|-------------------------------------------------------------------------------------|
| Machine Expert does not list the controller                 | The PC is not on the 192.168.178.x subnet, or a firewall blocks the discovery. Check the PC's IP address; the controller also accepts a USB connection. |
| Login reports `The device in the project does not match the device you are trying to connect to` (e.g. `Version in project=5.5.14.29, in target=4.0.6.26`) | The controller runs older firmware than the device in the project. Answer **Yes** to open the **Controller Assistant**, choose **Update firmware** and write the version of the project (do not power off during the update). The update erases the application and may reset the IP settings; firmware 5.x then asks for the user `Administrator` / `Administrator` and a new password. Alternatively, right-click **MyController** → **Update Device…** and select the device version of the controller, if it is installed. |
| Build error `C0077: Unknown type` or `C0046: Identifier not defined` | `GVL_EdgeTranslator` is missing, or its content was pasted into the wrong part of the editor. For `Unknown type: 'ST_Axis'` (or `ST_Cell`, `E_AxisState`): the DUT of that name is missing, is named differently from its `TYPE`, or shares one DUT with another `TYPE`; create one DUT per file (section 3, step 1). |
| Build error about overlapping addresses                     | Another object of the project uses `%MW0`..`%MW31` or `%MW1000`..`%MW1195`. Move it, or shift the addresses here and regenerate the Thing Model. |
| Build error `Bad declaration, use '%ML' for '…' variable`   | A structure, an array of structures, a `DATE`, a `TOD` or a `DT` is located on `%MW` or `%MD`; locate it on `%ML` (the GVL here already does). |
| Build errors `C0006` or `C0135` in the declaration of `SR_Main` | The code of `SR_Main_Implementation.st` was pasted into the declaration pane; see section 3, step 4. |
| All reads fail with a timeout                               | The controller is not reachable on port 502, or the Modbus server is disabled in the Ethernet security settings. |
| Reads succeed but the values differ from the online view    | The `base` uses another unit ID than 255 and reaches a Modbus TCP Slave Device exchange area instead of the memory. |
| 32-bit and 64-bit values are garbage, 16-bit values are fine | The word order was changed; the forms must keep `modv:mostSignificantWord: false`. |
| UA-WoTGenerator reports skipped variables                   | A variable is unlocated, located on `%MX`/`%MB`/`%I`/`%Q`, or of an unsupported type; the console names each one. |
| `Axis_Command`, `Cell` or `Axes` skipped as "derived data type" | The export lacks the DUTs; export them together with `GVL_EdgeTranslator`. |
