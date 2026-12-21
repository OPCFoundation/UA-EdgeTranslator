// SR_Main - IMPLEMENTATION PART: replace everything in the lower (implementation) pane of the SR_Main editor with
// this file. The variables go into the upper (declaration) pane, from SR_Main_Declaration.st.

// ---- Time base ----------------------------------------------------------------------------------------------
tNow := TIME();
udiNowMs := TIME_TO_UDINT(tNow);
IF NOT xInitialized THEN
	udiLastMs := udiNowMs;
	dtLastClockSet := Clock_Set_DT;
	udiClockBaseMs := udiNowMs;
	xInitialized := TRUE;
END_IF

xFrozen := Control_Word.0;
udiDeltaMs := 0;
IF NOT xFrozen THEN
	// UDINT arithmetic also handles the wrap of TIME() after 49.7 days.
	udiDeltaMs := udiNowMs - udiLastMs;
	udiWaveMs := udiWaveMs + udiDeltaMs;
END_IF
udiLastMs := udiNowMs;

IF Control_Word.1 THEN
	Cycle_Count := 0;
	Counter_ULINT := 0;
	Cell.Energy_kWh := 0.0;
	Axis_Live.Moves := 0;
	Control_Word.1 := FALSE;
END_IF

// ---- Wave shapes --------------------------------------------------------------------------------------------
udiPeriod := MAX(UINT_TO_UDINT(Sine_Period_ms), 100);
lrPhase := 2.0 * LR_PI * UDINT_TO_LREAL(udiWaveMs MOD udiPeriod) / UDINT_TO_LREAL(udiPeriod);
lrSine := SIN(lrPhase);
lrSaw := UDINT_TO_LREAL(udiWaveMs MOD 5000) / 5000.0;
lrT := UDINT_TO_LREAL(udiWaveMs MOD 6000) / 6000.0;
lrTriangle := 1.0 - 4.0 * ABS(lrT - 0.5);
xSquare := ((udiWaveMs MOD 2000) < 1000) XOR Control_Word.2;
xSinePositive := lrSine > 0.0;
xHeartbeat := (udiNowMs MOD 1000) < 500;

// ---- 16-bit values ------------------------------------------------------------------------------------------
Sine_INT := LREAL_TO_INT(lrSine * INT_TO_LREAL(Amplitude));
Saw_UINT := LREAL_TO_UINT(lrSaw * 65535.0);
Square_WORD := SEL(xSquare, WORD#16#FF00, WORD#16#00FF);
Triangle_INT := LREAL_TO_INT(lrTriangle * INT_TO_LREAL(Amplitude));
Walking_Bit := SHL(WORD#1, UDINT_TO_INT((udiWaveMs / 100) MOD 16));

byByte := LREAL_TO_BYTE(lrSaw * 255.0);
siSInt := LREAL_TO_SINT(lrSine * 127.0);
usiUSInt := LREAL_TO_USINT((lrTriangle + 1.0) * 127.5);
Byte_Saw := BYTE_TO_INT(byByte);
SInt_Sine := SINT_TO_INT(siSInt);
USInt_Triangle := USINT_TO_INT(usiUSInt);

Echo_Out := -Echo_In;

Flags_WORD.0 := xSquare;
Flags_WORD.1 := xSinePositive;
Flags_WORD.2 := xHeartbeat;
Flags_WORD.3 := xFrozen;
Flags_WORD.4 := xClockSet;

// A STRING keeps its first character in the low byte of a word, which the Modbus binding reads the other way
// round, so the marquee is published one character code per word.
iLen := LEN(sText);
iScroll := UDINT_TO_INT((udiWaveMs / 250) MOD INT_TO_UDINT(iLen));
FOR i := 0 TO 7 DO
	Text_Chars[i] := BYTE_TO_INT(sText[(iScroll + i) MOD iLen]);
END_FOR

FOR i := 0 TO 7 DO
	Wave_INT[i] := LREAL_TO_INT(SIN(lrPhase + INT_TO_LREAL(i) * LR_PI / 4.0) * INT_TO_LREAL(Amplitude));
END_FOR

// ---- 32-bit values ------------------------------------------------------------------------------------------
FOR i := 0 TO 3 DO
	Wave_REAL[i] := LREAL_TO_REAL(SIN(2.0 * LR_PI * UDINT_TO_LREAL(udiWaveMs MOD aWavePeriods[i]) / UDINT_TO_LREAL(aWavePeriods[i])));
END_FOR

Sine_DINT := LREAL_TO_DINT(lrSine * 1.0E6) + Offset_DINT;
Saw_UDINT := LREAL_TO_UDINT(lrSaw * 4.0E9);

dwRandom := dwRandom XOR SHL(dwRandom, 13);
dwRandom := dwRandom XOR SHR(dwRandom, 17);
dwRandom := dwRandom XOR SHL(dwRandom, 5);
Random_DWORD := dwRandom;
Random_REAL := LREAL_TO_REAL(DWORD_TO_LREAL(dwRandom) / 4294967295.0);

Sine_REAL := LREAL_TO_REAL(lrSine * 100.0 * REAL_TO_LREAL(Gain_REAL));
Uptime_TIME := tNow;

// The simulated clock restarts from Clock_Set_DT whenever a client writes it.
IF Clock_Set_DT <> dtLastClockSet THEN
	dtLastClockSet := Clock_Set_DT;
	udiClockBaseMs := udiNowMs;
END_IF
udiClockMs := udiNowMs - udiClockBaseMs;
xClockSet := udiClockMs < 5000;
Clock_DT := UDINT_TO_DT(DT_TO_UDINT(Clock_Set_DT) + udiClockMs / 1000);
Clock_DATE := DT_TO_DATE(Clock_DT);
Clock_TOD := UDINT_TO_TOD(TOD_TO_UDINT(DT_TO_TOD(Clock_DT)) + udiClockMs MOD 1000);

Cycle_Count := Cycle_Count + 1;

// ---- 64-bit values ------------------------------------------------------------------------------------------
Sine_LREAL := lrSine * REAL_TO_LREAL(Gain_REAL);
Saw_LINT := LREAL_TO_LINT((lrSaw * 2.0 - 1.0) * 1.0E15);
Counter_ULINT := Counter_ULINT + ULINT#16#1_0000_0001;
Pattern_LWORD := ROL(LWORD#16#8000_0000_0000_0001, UDINT_TO_INT((udiWaveMs / 100) MOD 64));
Uptime_LTIME := TIME_TO_LTIME(tNow);
Echo_LREAL := Setpoint_LREAL * 2.0;

// ---- Structures and arrays ----------------------------------------------------------------------------------
// Axis_Live follows Axis_Command, which UA Edge Translator writes as a whole structure.
IF Axis_Command.Enabled AND NOT Axis_Live.Enabled THEN
	Axis_Live.Moves := Axis_Live.Moves + 1;
END_IF
Axis_Live.Enabled := Axis_Command.Enabled;
IF Axis_Live.Enabled THEN
	Axis_Live.Velocity := Axis_Command.Velocity;
	Axis_Live.Position := Axis_Live.Position + Axis_Live.Velocity * UDINT_TO_REAL(udiDeltaMs) / 1000.0;
	Axis_Live.Torque := LREAL_TO_INT(lrSine * 1000.0);
ELSE
	Axis_Live.Velocity := 0.0;
	Axis_Live.Torque := 0;
END_IF
IF ABS(Axis_Command.Velocity) > 1000.0 THEN
	Axis_Live.State := E_AxisState.Fault;
ELSIF Axis_Live.Enabled THEN
	Axis_Live.State := E_AxisState.Running;
ELSE
	Axis_Live.State := E_AxisState.Idle;
END_IF
Axis_Live.Name := Axis_Command.Name;

FOR i := 0 TO 2 DO
	lrAxisPhase := lrPhase + INT_TO_LREAL(i) * 2.0 * LR_PI / 3.0;
	Axes[i].Position := LREAL_TO_REAL(SIN(lrAxisPhase) * 100.0 * INT_TO_LREAL(i + 1));
	Axes[i].Velocity := LREAL_TO_REAL(COS(lrAxisPhase) * 100.0 * INT_TO_LREAL(i + 1));
	Axes[i].Torque := LREAL_TO_INT(lrTriangle * 1000.0) * (i + 1);
	Axes[i].Enabled := xSquare XOR (i MOD 2 = 1);
	CASE (udiWaveMs / 2000 + INT_TO_UDINT(i)) MOD 3 OF
		0: Axes[i].State := E_AxisState.Idle;
		1: Axes[i].State := E_AxisState.Running;
	ELSE
		Axes[i].State := E_AxisState.Fault;
	END_CASE
	Axes[i].Moves := Cycle_Count / 100 + INT_TO_UDINT(i);
	Axes[i].Name := CONCAT('AXIS_', INT_TO_STRING(i));
END_FOR

Cell.Alarm := Random_REAL > 0.95;
Cell.Energy_kWh := Cell.Energy_kWh + ABS(REAL_TO_LREAL(Sine_REAL)) * UDINT_TO_LREAL(udiDeltaMs) / 3.6E6;
Cell.Axis := Axis_Live;
FOR j := 0 TO 3 DO
	Cell.Temperatures[j] := 2000 + LREAL_TO_INT(500.0 * SIN(lrPhase + INT_TO_LREAL(j) * LR_PI / 2.0));
END_FOR

// The tens digit is the column and the hundreds digit the row, so the row-by-row order of the elements shows.
FOR i := 0 TO 2 DO
	FOR j := 0 TO 3 DO
		Matrix_INT[i, j] := i * 100 + j * 10 + UDINT_TO_INT((udiWaveMs / 1000) MOD 10);
	END_FOR
END_FOR
