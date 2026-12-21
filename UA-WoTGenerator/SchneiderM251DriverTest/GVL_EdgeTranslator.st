// GVL_EdgeTranslator - the Modbus image of the M251 driver test for UA Edge Translator.
//
// Every variable is located in the %MW memory that the embedded Modbus TCP server of the M241/M251/M262
// serves on unit ID 255 (holding register i = %MWi). CODESYS counts %MD in double words and %ML in long words,
// so %MDi starts at %MW(2*i) and %MLi at %MW(4*i). Nothing overlaps.
//
//   %MW0    .. %MW31     setpoints written by UA Edge Translator (retained: %MW0..%MW999 survive a power cycle)
//   %MW1000 .. %MW1027   16-bit live values, character codes and the INT array
//   %MW1028 .. %MW1049   32-bit live values (%MD514 .. %MD524) and the REAL array
//   %MW1056 .. %MW1079   64-bit live values (%ML264 .. %ML269)
//   %MW1080 .. %MW1183   structures, an array of structures and a two-dimensional array (types in the DUTs ST_Axis and ST_Cell)
//   %MW1184 .. %MW1195   date and time values (%ML296 .. %ML298)
//
// Machine Expert only accepts structures and DATE, TOD and DT on %ML addresses, which start every 8 bytes
// (%MW divisible by 4). A DATE, TOD or DT keeps its value in the first two words of its %ML.
//
// The comment on a declaration becomes the description of its property in the generated Thing Model.
VAR_GLOBAL
	// ---- Setpoints (write these from an OPC UA client) --------------------------------------------------------
	Amplitude       AT %MW0    : INT := 1000;                       // Amplitude of Sine_INT, Triangle_INT and Wave_INT
	Sine_Period_ms  AT %MW1    : UINT := 4000;                      // Period of the sine waves, in ms (at least 100)
	Control_Word    AT %MW2    : WORD := 0;                         // Bit 0 freezes the waves, bit 1 resets the counters (self-clearing), bit 2 inverts the square wave
	Echo_In         AT %MW3    : INT := 0;                          // Echoed negated into Echo_Out
	Offset_DINT     AT %MD2    : DINT := 0;                         // Added to Sine_DINT (%MW4..%MW5)
	Gain_REAL       AT %MD3    : REAL := 1.0;                       // Scales Sine_REAL and Sine_LREAL (%MW6..%MW7)
	Setpoint_LREAL  AT %ML2    : LREAL := 0.0;                      // Echoed doubled into Echo_LREAL (%MW8..%MW11)
	Clock_Set_DT    AT %ML3    : DT := DT#2026-01-01-00:00:00;      // Start of the simulated clock; write the current date and time to set it (%MW12..%MW13)
	Axis_Command    AT %ML4    : ST_Axis := (Velocity := 10.0, Name := 'Axis X'); // Axis_Live follows Enabled, Velocity and Name; Fault above 1000 mm/s (%MW16..%MW31)

	// ---- 16-bit live values -------------------------------------------------------------------------------------
	Sine_INT        AT %MW1000 : INT;                               // Sine wave, +/- Amplitude
	Saw_UINT        AT %MW1001 : UINT;                              // Sawtooth, 0..65535 in 5 s
	Square_WORD     AT %MW1002 : WORD;                              // Square wave, 16#00FF and 16#FF00 every second; shows the byte order
	Triangle_INT    AT %MW1003 : INT;                               // Triangle wave, +/- Amplitude in 6 s
	Flags_WORD      AT %MW1004 : WORD;                              // BOOLs packed into a word: bit 0 square, bit 1 sine positive, bit 2 heartbeat 1 Hz, bit 3 frozen, bit 4 clock set in the last 5 s
	Walking_Bit     AT %MW1005 : WORD;                              // One bit walks from bit 0 to bit 15, 100 ms per step
	Byte_Saw        AT %MW1006 : INT;                               // BYTE sawtooth 0..255, mirrored into a word
	SInt_Sine       AT %MW1007 : INT;                               // SINT sine wave -127..127, mirrored into a word
	USInt_Triangle  AT %MW1008 : INT;                               // USINT triangle wave 0..255, mirrored into a word
	Echo_Out        AT %MW1009 : INT;                               // Negated Echo_In
	Text_Chars      AT %MW1010 : ARRAY[0..7] OF INT;                // Character codes of a STRING marquee, one character per word, scrolling every 250 ms
	Wave_INT        AT %MW1020 : ARRAY[0..7] OF INT;                // Sine waves phase-shifted by 45 degrees each, +/- Amplitude

	// ---- 32-bit live values (low word first) --------------------------------------------------------------------
	Wave_REAL       AT %MD514  : ARRAY[0..3] OF REAL;               // Sine waves with periods of 1, 2, 4 and 8 s, +/- 1.0 (%MW1028..%MW1035)
	Sine_DINT       AT %MD518  : DINT;                              // Sine wave, +/- 1000000, plus Offset_DINT (%MW1036..%MW1037)
	Saw_UDINT       AT %MD519  : UDINT;                             // Sawtooth, 0..4000000000 in 5 s (%MW1038..%MW1039)
	Random_DWORD    AT %MD520  : DWORD;                             // xorshift32 pseudo-random number, new every cycle (%MW1040..%MW1041)
	Sine_REAL       AT %MD521  : REAL;                              // Sine wave, +/- 100.0 times Gain_REAL (%MW1042..%MW1043)
	Random_REAL     AT %MD522  : REAL;                              // Random_DWORD scaled to 0.0..1.0 (%MW1044..%MW1045)
	Uptime_TIME     AT %MD523  : TIME;                              // TIME() since the controller started (%MW1046..%MW1047)
	Cycle_Count     AT %MD524  : UDINT;                             // MAST cycles since the last reset (%MW1048..%MW1049)

	// ---- 64-bit live values (lowest word first) -----------------------------------------------------------------
	Sine_LREAL      AT %ML264  : LREAL;                             // Sine wave, +/- 1.0 times Gain_REAL (%MW1056..%MW1059)
	Saw_LINT        AT %ML265  : LINT;                              // Sawtooth, -1E15..+1E15 in 5 s (%MW1060..%MW1063)
	Counter_ULINT   AT %ML266  : ULINT;                             // Adds 16#1_0000_0001 every cycle, so both 32-bit halves count (%MW1064..%MW1067)
	Pattern_LWORD   AT %ML267  : LWORD;                             // 16#8000_0000_0000_0001 rotated left by one bit every 100 ms (%MW1068..%MW1071)
	Uptime_LTIME    AT %ML268  : LTIME;                             // Uptime_TIME as LTIME, in ns (%MW1072..%MW1075)
	Echo_LREAL      AT %ML269  : LREAL;                             // Setpoint_LREAL times 2 (%MW1076..%MW1079)

	// ---- Structures and arrays (lowest word first, like the elementary values) --------------------------------
	Axis_Live       AT %ML270  : ST_Axis;                           // Axis that moves at Axis_Command.Velocity while Axis_Command.Enabled is set (%MW1080..%MW1095)
	Cell            AT %ML274  : ST_Cell;                           // Nested structure with an LREAL, a copy of Axis_Live and an INT array (%MW1096..%MW1123)
	Axes            AT %ML281  : ARRAY[0..2] OF ST_Axis;            // Three axes on sine waves 120 degrees apart (%MW1124..%MW1171)
	Matrix_INT      AT %MW1172 : ARRAY[0..2, 0..3] OF INT;          // Row * 100 + column * 10 + seconds MOD 10 (%MW1172..%MW1183)

	// ---- Date and time values (each on its own %ML, as Machine Expert requires; value in the first two words) ----
	Clock_DATE      AT %ML296  : DATE;                              // Date of the simulated clock (%MW1184..%MW1185)
	Clock_TOD       AT %ML297  : TOD;                               // Time of day of the simulated clock (%MW1188..%MW1189)
	Clock_DT        AT %ML298  : DT;                                // Simulated clock: Clock_Set_DT plus the time since it was written (%MW1192..%MW1193)
END_VAR
