// DUT ST_Cell - create it after ST_Axis: Application -> Add Object -> DUT..., name ST_Cell, then replace
// everything in its editor with this file.
// 56 bytes (28 registers), aligned to 8 bytes by Energy_kWh, mapped onto the OPC UA structure type ST_CellType.
TYPE ST_Cell :
STRUCT
	Alarm        : BOOL;                 // TRUE while Random_REAL is above 0.95 (byte 0)
	Energy_kWh   : LREAL;                // Sine_REAL in kW integrated over time (byte 8)
	Axis         : ST_Axis;              // Copy of Axis_Live (bytes 16..47)
	Temperatures : ARRAY[0..3] OF INT;   // Zone temperatures in 0.1 degrees Celsius, 90 degrees apart (bytes 48..55)
END_STRUCT
END_TYPE
