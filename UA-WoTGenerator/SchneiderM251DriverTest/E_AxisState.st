// DUT E_AxisState - create it first: Application -> Add Object -> DUT..., name E_AxisState, then replace
// everything in its editor with this file. ST_Axis uses it.
{attribute 'qualified_only'}
{attribute 'strict'}
TYPE E_AxisState :
(
	Idle    := 0,
	Running := 1,
	Fault   := 2
) INT;
END_TYPE
