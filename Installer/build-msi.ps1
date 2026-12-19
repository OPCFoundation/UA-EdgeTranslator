<#
.SYNOPSIS
Builds the Windows MSI of UA Edge Translator.

.DESCRIPTION
Publishes the server self-contained for the given platform, stages the protocol drivers
and builds Installer\UAEdgeTranslator.Installer.wixproj. The drivers either come from
-DriversDir (the driver pack built by .github/workflows/driver-pack.yml, including its
signed allow-list) or, without -DriversDir, are published locally from source (unsigned,
so the driver allow-list is not enforced). The x64 MSI leaves out the 32-bit OPC Classic
drivers (OPC DA/AE/HDA), which only load in the x86 MSI. The Matter driver is the build for
its Windows target framework, which commissions over the Windows Bluetooth LE stack.

.PARAMETER Platform
x64 (default) or x86.

.PARAMETER DriversDir
Folder holding one folder per driver, named <name> or driverpack-<name> (the driver pack
artifacts), and optionally drivers.allowlist.json and drivers.allowlist.sigstore.json,
directly or in a drivers-allowlist folder. An msidriver-<name> folder (the Windows build of a
driver, which is not part of the Linux driver pack image) takes precedence over <name>.

.PARAMETER BuildNumber
Fourth version field of the server, the drivers and the MSI (CI passes the run number).

.PARAMETER OutputDir
Folder the MSI is written to (default Installer\bin).

.EXAMPLE
.\Installer\build-msi.ps1 -Platform x86
#>
[CmdletBinding()]
param(
	[ValidateSet('x64', 'x86')]
	[string] $Platform = 'x64',
	[string] $DriversDir,
	[int] $BuildNumber = 0,
	[string] $OutputDir
)

$ErrorActionPreference = 'Stop'
if (-not $OutputDir) {
	$OutputDir = Join-Path $PSScriptRoot 'bin'
}
$OutputDir = [System.IO.Path]::GetFullPath([System.IO.Path]::Combine((Get-Location).Path, $OutputDir))
$root = Split-Path $PSScriptRoot -Parent
$stage = Join-Path $PSScriptRoot "obj\stage\$Platform"
$serverStage = Join-Path $stage 'server'
$driversStage = Join-Path $stage 'drivers'

# Same drivers as the driver pack (.github/workflows/driver-pack.yml).
$portableDrivers = [ordered]@{
	bacnet     = 'BACNet\BACNetDriver.csproj'
	beckhoff   = 'Beckhoff\Beckhoff.csproj'
	iec61850   = 'IEC61850\IEC61850.csproj'
	knx        = 'KNX\KNX.csproj'
	lorawan    = 'LoRaWAN\LoRaWAN.csproj'
	matter     = 'Matter\Matter.csproj'
	mitsubishi = 'Mitsubishi\Mitsubishi.csproj'
	modbusrtu  = 'ModbusRTU\ModbusRTU.csproj'
	modbustcp  = 'ModbusTCP\ModbusTCP.csproj'
	ocpp       = 'OCPP\OCPP.csproj'
	opcua      = 'OPCUA\OPCUA.csproj'
	rockwell   = 'Rockwell\Rockwell.csproj'
	siemens    = 'Siemens\Siemens.csproj'
	http       = 'HTTPClient\HTTPClient.csproj'
	avevapi    = 'AvevaPI\PIClient.csproj'
	redfish    = 'Redfish\Redfish.csproj'
	snmp       = 'SNMP\SNMP.csproj'
}

# Drivers with a Windows-specific build, published for this target framework instead of net11.0.
$windowsTargetFrameworks = @{
	matter = 'net11.0-windows10.0.26100.0'
}

# OPC Classic drivers are 32-bit COM clients and only load in the 32-bit server.
$x86Drivers = [ordered]@{
	opcda  = 'OPCDA\OPCDA.csproj'
	opcae  = 'OPCAE\OPCAE.csproj'
	opchda = 'OPCHDA\OPCHDA.csproj'
}

function Invoke-Dotnet {
	& dotnet @args
	if ($LASTEXITCODE -ne 0) {
		throw "dotnet $($args -join ' ') failed with exit code $LASTEXITCODE."
	}
}

# Returns the processes a PE file can be loaded into: AnyCPU, x86, x64, arm64 or other
# (null for files that are not PE images).
function Get-PeArchitecture([string] $Path) {
	$bytes = [System.IO.File]::ReadAllBytes($Path)
	if ($bytes.Length -lt 0x40 -or $bytes[0] -ne 0x4D -or $bytes[1] -ne 0x5A) {
		return $null
	}
	$pe = [BitConverter]::ToInt32($bytes, 0x3C)
	if ($pe -le 0 -or $pe + 24 -ge $bytes.Length -or [BitConverter]::ToUInt32($bytes, $pe) -ne 0x4550) {
		return $null
	}
	$machine = [BitConverter]::ToUInt16($bytes, $pe + 4)
	$sections = [BitConverter]::ToUInt16($bytes, $pe + 6)
	$optionalHeaderSize = [BitConverter]::ToUInt16($bytes, $pe + 20)
	$pe32Plus = [BitConverter]::ToUInt16($bytes, $pe + 24) -eq 0x20B
	$dataDirectories = $pe + 24 + $(if ($pe32Plus) { 112 } else { 96 })
	$cliHeaderRva = [BitConverter]::ToUInt32($bytes, $dataDirectories + 14 * 8)

	$corFlags = $null
	if ($cliHeaderRva -ne 0) {
		$sectionTable = $pe + 24 + $optionalHeaderSize
		for ($i = 0; $i -lt $sections; $i++) {
			$section = $sectionTable + $i * 40
			$virtualSize = [BitConverter]::ToUInt32($bytes, $section + 8)
			$virtualAddress = [BitConverter]::ToUInt32($bytes, $section + 12)
			if ($cliHeaderRva -ge $virtualAddress -and $cliHeaderRva -lt $virtualAddress + $virtualSize) {
				$rawData = [BitConverter]::ToUInt32($bytes, $section + 20)
				$corFlags = [BitConverter]::ToUInt32($bytes, $rawData + $cliHeaderRva - $virtualAddress + 16)
				break
			}
		}
	}

	switch ($machine) {
		0x014C {
			# IL-only assemblies without 32BITREQUIRED (or with 32BITPREFERRED) are AnyCPU.
			if ($null -ne $corFlags -and ($corFlags -band 0x1) -and (-not ($corFlags -band 0x2) -or ($corFlags -band 0x20000))) {
				return 'AnyCPU'
			}
			return 'x86'
		}
		0x8664 { return 'x64' }
		0xAA64 { return 'arm64' }
		default { return 'other' }
	}
}

# A 64-bit process cannot load x86-only assemblies or 32-bit native DLLs, and vice versa.
# RID-specific assets below runtimes\ are picked per process architecture at run time.
function Assert-PayloadArchitecture([string] $Folder, [string] $Platform) {
	$incompatible = foreach ($file in Get-ChildItem -Path $Folder -Recurse -File -Include *.dll, *.exe) {
		$relativePath = $file.FullName.Substring($Folder.Length + 1)
		if ($relativePath -match '(^|\\)runtimes\\') {
			continue
		}
		$architecture = Get-PeArchitecture $file.FullName
		if ($architecture -and $architecture -ne 'AnyCPU' -and $architecture -ne $Platform) {
			"$relativePath ($architecture)"
		}
	}
	if ($incompatible) {
		throw "These binaries cannot be loaded by the $Platform server:`n  $($incompatible -join "`n  ")"
	}
}

if (Test-Path $stage) {
	Remove-Item -Recurse -Force $stage
}
New-Item -ItemType Directory -Force -Path $serverStage, $driversStage | Out-Null

Write-Host "Publishing the server (self-contained, win-$Platform)..."
Invoke-Dotnet publish (Join-Path $root 'UAServer\UAEdgeTranslator.csproj') `
	-c Release -f net11.0 -r "win-$Platform" --self-contained true `
	"-p:Platform=$Platform" "-p:BuildNumber=$BuildNumber" -o $serverStage

# A local publish copies runtime data left behind by a previous run of the server (the SDK
# includes *.json below the project folder), e.g. the Matter fabric root key in pki\fabric.
foreach ($runtimeDir in 'pki', 'settings', 'logs', 'nodesets', 'drivers') {
	$path = Join-Path $serverStage $runtimeDir
	if (Test-Path $path) {
		Write-Host "Removing runtime data folder $runtimeDir from the server payload."
		Remove-Item -Recurse -Force $path
	}
}

if ($DriversDir) {
	Write-Host "Staging the drivers from $DriversDir..."
	$strayFiles = @(Get-ChildItem -File -Path (Join-Path $DriversDir '*') -Include *.dll, *.exe -Name)
	if ($strayFiles) {
		throw "$DriversDir contains driver files outside of a driver folder ($($strayFiles[0]), ...); was a single artifact extracted without its msidriver-<name> or driverpack-<name> folder?"
	}
	$driverDirs = [ordered]@{}
	foreach ($dir in Get-ChildItem -Directory -Path $DriversDir | Sort-Object Name) {
		if ($dir.Name -eq 'drivers-allowlist' -or $dir.Name -like 'msidriver-*') {
			continue
		}
		$driverDirs[($dir.Name -replace '^driverpack-', '')] = $dir
	}
	foreach ($dir in Get-ChildItem -Directory -Path $DriversDir -Filter 'msidriver-*') {
		$driverDirs[($dir.Name -replace '^msidriver-', '')] = $dir
	}

	foreach ($driver in $driverDirs.GetEnumerator()) {
		if ($Platform -ne 'x86' -and $x86Drivers.Contains($driver.Key)) {
			Write-Host "  skipping $($driver.Key) (x86 only)"
			continue
		}

		Copy-Item -Recurse -Path $driver.Value.FullName -Destination (Join-Path $driversStage $driver.Key)
		Write-Host "  $($driver.Key) (from $($driver.Value.Name))"
	}

	$allowList = @{}
	foreach ($file in 'drivers.allowlist.json', 'drivers.allowlist.sigstore.json') {
		$source = @((Join-Path $DriversDir $file), (Join-Path $DriversDir "drivers-allowlist\$file")) |
			Where-Object { Test-Path $_ } | Select-Object -First 1
		if ($source) {
			Copy-Item -Path $source -Destination $driversStage
			$allowList[$file] = $source
		}
	}

	# The loader refuses every driver when the manifest is present without a valid bundle.
	if ($allowList.Count -eq 1) {
		throw "Found only $($allowList.Keys) in $DriversDir; the driver allow-list needs both drivers.allowlist.json and drivers.allowlist.sigstore.json."
	}
	if ($allowList.Count -eq 0) {
		Write-Warning 'No driver allow-list found: the installed server will load the drivers without allow-list enforcement.'
	}
}
else {
	Write-Host 'Publishing the drivers from source (unsigned, no driver allow-list)...'
	foreach ($driver in $portableDrivers.GetEnumerator()) {
		$project = Join-Path $root "ProtocolDrivers\$($driver.Value)"
		$framework = if ($windowsTargetFrameworks.Contains($driver.Key)) { $windowsTargetFrameworks[$driver.Key] } else { 'net11.0' }
		# The drivers set PlatformTarget=x64, which the driver pack overrides with AnyCPU so
		# they load into the x86 and the x64 server. PlatformTarget is not an input of the
		# incremental compile, so an x64 assembly from an earlier local build would be reused.
		$intermediate = Join-Path (Split-Path $project -Parent) "obj\Release\$framework"
		if (Test-Path $intermediate) {
			Remove-Item -Recurse -Force $intermediate
		}
		Invoke-Dotnet publish $project `
			-c Release -f $framework -p:PlatformTarget=AnyCPU "-p:BuildNumber=$BuildNumber" `
			-o (Join-Path $driversStage $driver.Key)
	}

	if ($Platform -eq 'x86') {
		foreach ($driver in $x86Drivers.GetEnumerator()) {
			Invoke-Dotnet publish (Join-Path $root "ProtocolDrivers\$($driver.Value)") `
				-c Release -f net11.0-windows -r win-x86 -p:Platform=x86 "-p:BuildNumber=$BuildNumber" `
				-o (Join-Path $driversStage $driver.Key)
		}
	}
}

Write-Host "Checking that the server and every driver load in the $Platform process..."
Assert-PayloadArchitecture $serverStage $Platform
Assert-PayloadArchitecture $driversStage $Platform

# The IEC61850 driver loads its native libiec61850 from runtimes\win-<platform>\native.
$iec61850Native = Join-Path $driversStage "iec61850\runtimes\win-$Platform\native\iec61850.dll"
if (Test-Path $iec61850Native) {
	$architecture = Get-PeArchitecture $iec61850Native
	if ($architecture -ne $Platform) {
		throw "$iec61850Native is built for $architecture, not $Platform."
	}
}
elseif (Test-Path (Join-Path $driversStage 'iec61850')) {
	throw "The IEC61850 driver has no native library for win-$Platform ($iec61850Native)."
}

# The net11.0 build of the Matter driver only has the Linux (BlueZ) Bluetooth LE stack.
$matterStage = Join-Path $driversStage 'matter'
if ((Test-Path $matterStage) -and -not (Test-Path (Join-Path $matterStage 'Microsoft.Windows.SDK.NET.dll'))) {
	throw "The Matter driver in $matterStage is not the Windows build ($($windowsTargetFrameworks['matter'])); with -DriversDir, provide it as msidriver-matter."
}

Write-Host "Building the $Platform MSI..."
Invoke-Dotnet build (Join-Path $PSScriptRoot 'UAEdgeTranslator.Installer.wixproj') `
	-c Release "-p:Platform=$Platform" "-p:BuildNumber=$BuildNumber" `
	"-p:ServerDir=$serverStage" "-p:DriversDir=$driversStage" -o $OutputDir

$msi = Get-ChildItem -Path $OutputDir -Filter "UAEdgeTranslator-*-$Platform.msi" |
	Sort-Object LastWriteTime -Descending | Select-Object -First 1
Write-Host "Built $($msi.FullName)"
