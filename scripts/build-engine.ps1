<#
.SYNOPSIS
	Builds just the managed s&box assemblies the language server loads, from an sbox-public checkout.

.DESCRIPTION
	Skips everything the full Setup does that the server does not need: no native binaries, .NET runtime
	download, shaders or content. Generates the managed interop bindings, then builds Sandbox.Engine and
	the projects it references into <checkout>/game/bin/managed.

	Writes managed=, breen= and roslyn= to $env:GITHUB_OUTPUT when it is set.

.EXAMPLE
	./scripts/build-engine.ps1 -Source ../sbox-public
	node test/lsp-smoke.mjs ../sbox-public/game/bin/managed
#>
param(
	[Parameter( Mandatory )] [string] $Source
)

$ErrorActionPreference = 'Stop'
$Source = (Resolve-Path $Source).Path
$engine = Join-Path $Source 'engine'
$engineProject = Join-Path $engine 'Sandbox.Engine/Sandbox.Engine.csproj'
if ( -not (Test-Path $engineProject) ) { throw "$Source is not an sbox-public checkout (no engine/Sandbox.Engine)." }

function Invoke-Dotnet {
	& dotnet @args
	if ( $LASTEXITCODE -ne 0 ) { throw "dotnet $($args[0]) failed with exit code $LASTEXITCODE." }
}

# 1. Managed interop bindings. The generator is a library the full build calls; call it the same way
#    with skipNative, from a throwaway file-based app.
$generator = Join-Path ([IO.Path]::GetTempPath()) "sbox-bindings-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Force $generator | Out-Null
try {
	$interopProject = Join-Path $engine 'Tools/InteropGen/InteropGen.csproj'
	@"
#:project $interopProject
Directory.SetCurrentDirectory( args[0] );
return Facepunch.InteropGen.Program.ProcessManifest( "engine", skipNative: true ) ? 0 : 1;
"@ | Set-Content (Join-Path $generator 'gen-bindings.cs')
	Write-Host '::group::Interop bindings'
	Invoke-Dotnet run (Join-Path $generator 'gen-bindings.cs') -- $Source
	Write-Host '::endgroup::'
}
finally {
	Remove-Item -Recurse -Force $generator -ErrorAction SilentlyContinue
}

# 2. System.Speech is referenced from engine/ThirdParty, which the public artifacts download fills.
#    Compiling only needs its reference assembly, which NuGet has.
$speech = Join-Path $engine 'ThirdParty/System.Speech.dll'
if ( -not (Test-Path $speech) ) {
	$package = Join-Path ([IO.Path]::GetTempPath()) "system.speech-$([Guid]::NewGuid().ToString('N')).zip"
	try {
		Invoke-WebRequest 'https://api.nuget.org/v3-flatcontainer/system.speech/11.0.1/system.speech.11.0.1.nupkg' -OutFile $package
		Add-Type -AssemblyName System.IO.Compression.FileSystem
		$zip = [IO.Compression.ZipFile]::OpenRead( $package )
		try { [IO.Compression.ZipFileExtensions]::ExtractToFile( $zip.GetEntry( 'lib/net11.0/System.Speech.dll' ), $speech ) }
		finally { $zip.Dispose() }
	}
	finally {
		Remove-Item -Force $package -ErrorAction SilentlyContinue
	}
}

# 3. The engine and what it references.
Write-Host '::group::Sandbox.Engine'
Invoke-Dotnet build $engineProject -c Release --nologo -v q '-clp:ErrorsOnly'
Write-Host '::endgroup::'

$managed = Join-Path $Source 'game/bin/managed'
foreach ( $name in 'Breen', 'Sandbox.System', 'Sandbox.Reflection', 'Sandbox.Engine', 'Microsoft.CodeAnalysis.CSharp' ) {
	if ( -not (Test-Path (Join-Path $managed "$name.dll")) ) { throw "The build did not produce $name.dll in $managed." }
}

# The package versions the engine compiles against, so the server can be built against the same ones.
[xml] $csproj = Get-Content $engineProject
$references = $csproj.Project.ItemGroup.PackageReference
$breen = ($references | Where-Object Include -eq 'Facepunch.Breen').Version
$roslyn = ($references | Where-Object Include -eq 'Microsoft.CodeAnalysis.CSharp').Version

Write-Host "Engine assemblies: $managed (Breen $breen, Roslyn $roslyn)"
if ( $env:GITHUB_OUTPUT ) {
	"managed=$managed", "breen=$breen", "roslyn=$roslyn" | Add-Content $env:GITHUB_OUTPUT
}
