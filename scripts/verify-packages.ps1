param([string]$OutputDirectory)

$ErrorActionPreference = 'Stop'
$root = Join-Path $PSScriptRoot '..'
$scratch = [IO.Directory]::CreateTempSubdirectory('acp-package-check-')
try {
    $feed = Join-Path $scratch.FullName 'feed'
    New-Item -ItemType Directory $feed | Out-Null
    $references = foreach ($name in 'DotHarness.Acp', 'DotHarness.Acp.Experimental', 'DotHarness.Acp.Registry', 'DotHarness.Acp.Transports.Remote') {
        $project = Join-Path $root "src/$name/$name.csproj"
        dotnet pack $project -c Release --no-build --nologo -p:TreatWarningsAsErrors=true -o $feed | Out-Host
        if ($LASTEXITCODE) { exit $LASTEXITCODE }
        $version = dotnet msbuild $project -nologo -getProperty:PackageVersion
        if ($LASTEXITCODE) { exit $LASTEXITCODE }
        "    <PackageReference Include=`"$name`" Version=`"[$version]`" />"
    }

    $consumer = Join-Path $scratch.FullName 'Consumer.csproj'
    Set-Content -LiteralPath $consumer -Encoding utf8 @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
$($references -join "`n")
  </ItemGroup>
</Project>
"@
    Set-Content -LiteralPath (Join-Path $scratch.FullName 'Program.cs') -Encoding utf8 @'
using System.Text.Json;
using System.Text;
using DotHarness.Acp.Registry;
using DotHarness.Acp.Transports.Remote;
using V1 = DotHarness.Acp.V1;
using V2 = DotHarness.Acp.V2;

var v1 = JsonSerializer.Deserialize("""{"protocolVersion":1}""", V1.V1AcpJsonContext.Default.InitializeRequest);
var v2 = JsonSerializer.Deserialize("""{"messageId":"ack"}""", V2.V2AcpJsonContext.Default.PromptResponse);
await using var stream = new MemoryStream(Encoding.UTF8.GetBytes("""{"version":"1.0.0","agents":[]}"""));
var registry = await RegistryReader.ReadIndexAsync(stream);
var options = new AcpRemoteOptions();

if (v1?.ProtocolVersion.Value != 1 || v2?.MessageId.Value != "ack" || registry is null || options.AllowHttp11)
    throw new InvalidOperationException("Package contract differs from the checked SDK.");
Console.WriteLine("All four isolated NuGet packages loaded and exercised.");
'@
    dotnet restore $consumer --source $feed --packages (Join-Path $scratch.FullName 'packages')
    if ($LASTEXITCODE) { exit $LASTEXITCODE }
    dotnet run --project $consumer -c Release --no-restore
    if ($LASTEXITCODE) { exit $LASTEXITCODE }

    if ($OutputDirectory) {
        $destination = New-Item -ItemType Directory -Path $OutputDirectory -Force
        Get-ChildItem -LiteralPath $feed -Filter '*.nupkg' -File | Copy-Item -Destination $destination.FullName
    }
}
finally {
    $scratch.Delete($true)
}
