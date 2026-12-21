// SR_Main - the M251 driver test for UA Edge Translator, called by the MAST task.
//
// DECLARATION PART: replace everything in the upper (declaration) pane of the SR_Main editor with this file.
// The code goes into the lower (implementation) pane, from SR_Main_Implementation.st.
//
// Animates every variable of GVL_EdgeTranslator with sine, sawtooth, square and triangle waves, a walking bit,
// a pseudo-random number, a scrolling text, a simulated clock, counters, moving axes in structures and a
// two-dimensional array, and echoes the setpoints that
// UA Edge Translator writes. The waves run on their own pattern time, which stops while bit 0 of Control_Word
// is set, so frozen values can be compared with what the OPC UA client reads.
PROGRAM SR_Main
VAR CONSTANT
	LR_PI           : LREAL := 3.14159265358979;
	aWavePeriods    : ARRAY[0..3] OF UDINT := [1000, 2000, 4000, 8000]; // Periods of Wave_REAL, in ms
END_VAR
VAR
	tNow            : TIME;                         // TIME() since the controller started
	udiNowMs        : UDINT;                        // tNow in ms
	udiLastMs       : UDINT;                        // udiNowMs of the previous cycle
	udiWaveMs       : UDINT;                        // Pattern time in ms; stops while Control_Word.0 is set
	udiDeltaMs      : UDINT;                        // Pattern time since the previous cycle, in ms
	xInitialized    : BOOL;
	udiPeriod       : UDINT;                        // Sine_Period_ms, at least 100 ms
	lrPhase         : LREAL;                        // 0..2 pi with period udiPeriod
	lrSine          : LREAL;                        // -1..1 with period udiPeriod
	lrSaw           : LREAL;                        // 0..1 in 5 s
	lrTriangle      : LREAL;                        // -1..1 in 6 s
	lrT             : LREAL;
	lrAxisPhase     : LREAL;                        // Phase of Axes[i], 120 degrees apart

	// Types the Modbus binding does not read directly; they are mirrored into words of GVL_EdgeTranslator.
	xSquare         : BOOL;
	xSinePositive   : BOOL;
	xHeartbeat      : BOOL;
	xFrozen         : BOOL;
	xClockSet       : BOOL;                         // TRUE for 5 s after Clock_Set_DT was written
	byByte          : BYTE;
	siSInt          : SINT;
	usiUSInt        : USINT;
	sText           : STRING(40) := 'UA EDGE TRANSLATOR ON MODICON M251 *** ';

	dwRandom        : DWORD := 16#2545F491;         // xorshift32 state; must never be 0
	dtLastClockSet  : DT;
	udiClockBaseMs  : UDINT;                        // udiNowMs when Clock_Set_DT was last written
	udiClockMs      : UDINT;                        // ms since Clock_Set_DT was last written
	iLen            : INT;
	iScroll         : INT;
	i               : INT;
	j               : INT;
END_VAR
