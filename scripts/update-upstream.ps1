$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or !$env:GITHUB_REPOSITORY -or !$env:ACP_UPDATE_BASE -or !$env:GH_TOKEN) {
    throw 'Run this script from the schema update workflow. Use the sync command for local updates.'
}

$root = Split-Path -Parent $PSScriptRoot
$temporary = [IO.Directory]::CreateTempSubdirectory('acp-schema-review-')
Push-Location $root
try {
    $status = @(git status --porcelain)
    if ($LASTEXITCODE -ne 0 -or $status.Count) { throw 'The update workflow requires a clean checkout.' }

    $baseline = Join-Path $temporary.FullName 'generated'
    Copy-Item -LiteralPath generated -Destination $baseline -Recurse
    dotnet build tools/Acp.ProtocolGen/Acp.ProtocolGen.csproj --configuration Release --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Could not build the protocol generator.' }

    $generator = 'tools/Acp.ProtocolGen/bin/Release/net10.0/Acp.ProtocolGen.dll'
    $sync = @('sync')
    if ($env:ACP_UPDATE_V2) { $sync += @('--v2', $env:ACP_UPDATE_V2) }
    dotnet $generator @sync
    if ($LASTEXITCODE -ne 0) { throw 'Schema synchronization failed.' }

    $paths = @('upstream/schema.lock.json', 'upstream/v1', 'upstream/v2', 'generated')
    $status = @(git status --porcelain -- @paths)
    if ($LASTEXITCODE -ne 0) { throw 'Could not inspect the schema update.' }
    if (!$status.Count) {
        Write-Output 'The selected upstream schemas are already pinned.'
        return
    }

    dotnet $generator check
    if ($LASTEXITCODE -ne 0) { throw 'Candidate output is not reproducible.' }
    $diff = @(dotnet $generator diff --against $baseline)
    if ($LASTEXITCODE -ne 0) { throw 'Could not compare protocol and .NET source changes.' }

    git diff --check -- upstream/schema.lock.json generated
    if ($LASTEXITCODE -ne 0) { throw 'The lock or generated files have whitespace errors.' }

    $hash = (Get-FileHash -LiteralPath upstream/schema.lock.json -Algorithm SHA256).Hash.ToLowerInvariant()
    $branch = "automation/acp-schema-$($hash.Substring(0, 12))"
    $existing = @(gh pr list --repo $env:GITHUB_REPOSITORY --head $branch --base $env:ACP_UPDATE_BASE --state open --json url --jq '.[].url')
    if ($LASTEXITCODE -ne 0) { throw 'Could not check for an existing update PR.' }
    if ($existing.Count) {
        Write-Output $existing
        return
    }

    $body = Join-Path $temporary.FullName 'review.md'
    $report = @(
        'Updates the pinned official ACP release assets and regenerates all four profiles.'
        'The isolated candidate compiled, and the regeneration check passed.'
        'Review the method and type changes and any .NET API changes before merging. Review pinned regression expectations if the upstream contract changes.'
        ''
        '### Protocol and .NET source changes'
        '~~~text'
    ) + @($diff | Select-Object -First 120) + @('~~~')
    if ($diff.Count -gt 120) { $report += 'Report excerpt. Run the generator diff against the base output for the full list.' }
    $report | Set-Content -LiteralPath $body -Encoding utf8

    git switch -c $branch
    if ($LASTEXITCODE -ne 0) { throw 'Could not create the review branch.' }
    git add -- @paths
    if ($LASTEXITCODE -ne 0) { throw 'Could not stage the generated update.' }
    git -c user.name='github-actions[bot]' -c user.email='41898282+github-actions[bot]@users.noreply.github.com' commit -m 'Update pinned ACP schemas'
    if ($LASTEXITCODE -ne 0) { throw 'Could not commit the schema update.' }
    git push origin "HEAD:refs/heads/$branch"
    if ($LASTEXITCODE -ne 0) { throw 'Could not push the review branch.' }
    gh pr create --repo $env:GITHUB_REPOSITORY --base $env:ACP_UPDATE_BASE --head $branch --draft --title 'Update pinned ACP schemas' --body-file $body
    if ($LASTEXITCODE -ne 0) { throw 'Could not create the draft review PR.' }
}
finally {
    Pop-Location
    $temporary.Delete($true)
}
