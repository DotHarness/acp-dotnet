param([string]$PackageOutputDirectory)

$ErrorActionPreference = 'Stop'
$root = Join-Path $PSScriptRoot '..'
Push-Location $root
try {
    dotnet build acp-dotnet.slnx -c Release --nologo -m:1 -nr:false -p:TreatWarningsAsErrors=true
    if ($LASTEXITCODE) { exit $LASTEXITCODE }
    dotnet test acp-dotnet.slnx -c Release --no-build --nologo -m:1 -nr:false
    if ($LASTEXITCODE) { exit $LASTEXITCODE }
    dotnet run --project tools/Acp.ProtocolGen -c Release --no-build -- check
    if ($LASTEXITCODE) { exit $LASTEXITCODE }

    npm --prefix tests/interop ci --ignore-scripts --no-audit --no-fund
    if ($LASTEXITCODE) { exit $LASTEXITCODE }
    $v1 = (Resolve-Path 'samples/Acp.Echo/bin/Release/net10.0/Acp.Echo.dll').Path
    $v2 = (Resolve-Path 'samples/Acp.Echo.V2/bin/Release/net10.0/Acp.Echo.V2.dll').Path
    foreach ($case in @(@('v1', $v1), @('v2', $v2), @('remote', $v2))) {
        node "tests/interop/$($case[0]).mjs" verify $case[1]
        if ($LASTEXITCODE) { exit $LASTEXITCODE }
    }
    & (Join-Path $PSScriptRoot 'verify-packages.ps1') -OutputDirectory $PackageOutputDirectory
    if ($LASTEXITCODE) { exit $LASTEXITCODE }
}
finally {
    Pop-Location
}
