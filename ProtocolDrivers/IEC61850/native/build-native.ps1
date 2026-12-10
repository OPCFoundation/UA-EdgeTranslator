<#
.SYNOPSIS
	Rebuilds the native libiec61850 libraries shipped with the IEC 61850 protocol driver.

.DESCRIPTION
	Builds libiec61850 (GPLv3, https://github.com/mz-automation/libiec61850) from a pinned upstream
	tag inside Docker containers, so no local C toolchain is needed:

	  linux-x64, linux-arm64            GCC on Debian (glibc)
	  win-x64, win-x86, win-arm64       llvm-mingw (UCRT, no VC++ redistributable required)

	The libraries are written to ..\runtimes\<rid>\native, where the driver resolves them at runtime.
	Requires Docker with Linux containers.

.EXAMPLE
	pwsh ProtocolDrivers/IEC61850/native/build-native.ps1
#>
[CmdletBinding()]
param(
	[string] $Tag = 'v1.6.0',
	[string] $LinuxImage = 'debian:bookworm',
	[string] $MingwImage = 'mstorsjo/llvm-mingw:20261202'
)

$ErrorActionPreference = 'Stop'

$runtimes = Join-Path (Split-Path $PSScriptRoot -Parent) 'runtimes'
New-Item -ItemType Directory -Force $runtimes | Out-Null

foreach ($build in @(@{ Kind = 'linux'; Image = $LinuxImage }, @{ Kind = 'mingw'; Image = $MingwImage })) {
	Write-Host "Building libiec61850 $Tag ($($build.Kind)) in $($build.Image)"
	docker run --rm --platform linux/amd64 `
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
