<#
.SYNOPSIS
	Rebuilds the native libiec61850 libraries shipped with the IEC 61850 protocol driver.

.DESCRIPTION
	Builds libiec61850 (GPLv3, https://github.com/mz-automation/libiec61850) from a pinned upstream
	tag inside Linux containers, so no local C toolchain is needed:

	  linux-x64, linux-arm64            GCC on Debian (glibc)
	  win-x64, win-x86, win-arm64       llvm-mingw (UCRT, no VC++ redistributable required)

	The libraries are written to ..\runtimes\<rid>\native, where the driver resolves them at runtime.
	Requires the WSL container CLI (wslc, WSL 2.9.3 or later) or Docker with Linux containers.

.PARAMETER ContainerCli
	The container CLI to use: wslc or docker. By default wslc is used when it is installed on an x64
	host, and docker otherwise. The toolchain images must run as linux/amd64, which wslc cannot select
	on ARM64 hosts.

.EXAMPLE
	pwsh ProtocolDrivers/IEC61850/native/build-native.ps1

.EXAMPLE
	pwsh ProtocolDrivers/IEC61850/native/build-native.ps1 -ContainerCli docker
#>
[CmdletBinding()]
param(
	[string] $Tag = 'v1.6.0',
	[string] $LinuxImage = 'debian:bookworm',
	[string] $MingwImage = 'mstorsjo/llvm-mingw:20261202',
	[ValidateSet('wslc', 'docker')]
	[string] $ContainerCli
)

$ErrorActionPreference = 'Stop'

$isX64 = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq 'X64'
if (-not $ContainerCli) {
	$ContainerCli = if ($isX64 -and (Get-Command wslc -ErrorAction SilentlyContinue)) { 'wslc' } else { 'docker' }
}
if ($ContainerCli -eq 'wslc' -and -not $isX64) {
	throw 'wslc cannot run the linux/amd64 toolchain images on this host. Use -ContainerCli docker.'
}

# wslc has no --platform option and always uses the architecture of the host.
$platform = if ($ContainerCli -eq 'docker') { @('--platform', 'linux/amd64') } else { @() }

$runtimes = Join-Path (Split-Path $PSScriptRoot -Parent) 'runtimes'
New-Item -ItemType Directory -Force $runtimes | Out-Null

foreach ($build in @(@{ Kind = 'linux'; Image = $LinuxImage }, @{ Kind = 'mingw'; Image = $MingwImage })) {
	Write-Host "Building libiec61850 $Tag ($($build.Kind)) in $($build.Image) with $ContainerCli"
	& $ContainerCli run --rm @platform `
		-v "${PSScriptRoot}:/scripts:ro" `
		-v "${runtimes}:/out" `
		$build.Image sh /scripts/build-native.sh $build.Kind $Tag /out
	if ($LASTEXITCODE -ne 0) {
		throw "Native build '$($build.Kind)' failed with exit code $LASTEXITCODE."
	}
}

Get-ChildItem $runtimes -Recurse -File | ForEach-Object {
	'{0,-50} {1,10:N0} bytes' -f $_.FullName.Substring($runtimes.Length + 1), $_.Length
}
