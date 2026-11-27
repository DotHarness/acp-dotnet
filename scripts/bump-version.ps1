[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory, Position = 0)]
    [ValidatePattern('\A(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\z')]
    [string]$Version,

    [ValidateRange(1, [int]::MaxValue)]
    [int]$PreviewNumber = 1
)

$ErrorActionPreference = 'Stop'
$path = Join-Path $PSScriptRoot '../src/Directory.Build.props'
$properties = [xml]::new()
$properties.PreserveWhitespace = $true
$properties.Load($path)
$group = $properties.SelectSingleNode('/Project/PropertyGroup[VersionPrefix and AcpPreviewSuffix]')
$previewSuffix = "preview.$PreviewNumber"

if ($group.VersionPrefix -ceq $Version -and $group.AcpPreviewSuffix -ceq $previewSuffix) {
    return
}

if ($PSCmdlet.ShouldProcess($path, "Set package versions to $Version and $Version-$previewSuffix")) {
    $group.VersionPrefix = $Version
    $group.AcpPreviewSuffix = $previewSuffix
    $properties.Save($path)
    Write-Output "Stable: $Version. Preview: $Version-$previewSuffix."
}
