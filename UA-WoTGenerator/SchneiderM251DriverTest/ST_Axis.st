// DUT ST_Axis - create it after E_AxisState: Application -> Add Object -> DUT..., name ST_Axis, then replace
// everything in its editor with this file.
// UA-WoTGenerator lays it out the way the controller stores it (every member aligned to its size, up to 8 bytes,
// a STRING(n) takes n + 1 bytes): 32 bytes (16 registers), mapped onto the OPC UA structure type ST_AxisType.
TYPE ST_Axis :
STRUCT
	Position    : REAL;             // Position in mm (byte 0)
	Velocity    : REAL;             // Velocity in mm/s (byte 4)
	Torque      : INT;              // Torque in 0.1 % of the rated torque (byte 8)
	Enabled     : BOOL;             // TRUE while the axis is enabled (byte 10)
	State       : E_AxisState;      // 0 Idle, 1 Running, 2 Fault (byte 12)
	Moves       : UDINT;            // Number of times the axis was enabled (byte 16)
	Name        : STRING(11);       // Name of the axis (bytes 20..31)
END_STRUCT
END_TYPE
