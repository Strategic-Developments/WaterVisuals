[CmdletBinding(SupportsShouldProcess)]
param([string]$PluginDirectory)
$ErrorActionPreference = 'Stop'
$waterPackage = Join-Path $PSScriptRoot 'package\WaterVisuals'
if (!$PluginDirectory) {
    $PluginDirectory = Join-Path $env:APPDATA 'Pulsar\Legacy\Local\WaterVisuals'
    if (Test-Path -LiteralPath (Join-Path $PluginDirectory 'WaterVisuals\plugin.xml')) {
        $PluginDirectory = Join-Path $PluginDirectory 'WaterVisuals'
    }
}
$PluginDirectory = [IO.Path]::GetFullPath($PluginDirectory)
[xml]$waterMetadata = Get-Content -LiteralPath (Join-Path $PluginDirectory 'plugin.xml')
if ($waterMetadata.PluginData.Id -ne 'WaterMod.WaterVisuals.Local.V1') { throw 'Target is not the installed Water Visuals plugin.' }
foreach ($waterRequired in @('plugin.dll','plugin.xml','Shaders\Ocean.hlsl','Shaders\Noise.hlsli','Shaders\HullEffects.hlsl')) {
    if (!(Test-Path -LiteralPath (Join-Path $waterPackage $waterRequired))) { throw "Package is incomplete: $waterRequired. Run build.ps1 first." }
}
if (!$PSCmdlet.ShouldProcess($PluginDirectory, 'Back up and update the existing Water Visuals plugin')) { return }
$waterTargetDll = Join-Path $PluginDirectory 'plugin.dll'
$waterOldHarmony = Join-Path $PluginDirectory '0Harmony.dll'
try {
    $waterLockCheck = [IO.File]::Open($waterTargetDll, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    $waterLockCheck.Dispose()
    if (Test-Path -LiteralPath $waterOldHarmony) {
        $waterLockCheck = [IO.File]::Open($waterOldHarmony, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
        $waterLockCheck.Dispose()
    }
} catch { throw 'Close Space Engineers before deploying; the installed plugin DLL is still in use. No files were changed.' }

$waterConfigPath = Join-Path $PluginDirectory 'WaterVisuals.cfg'
$waterConfig = $null
if (Test-Path -LiteralPath $waterConfigPath) {
    [xml]$waterConfig = Get-Content -LiteralPath $waterConfigPath
    if (!$waterConfig.Config) { throw 'Existing WaterVisuals.cfg is invalid. No files were changed.' }
    # Settings added since the file was first written appear with their defaults (keep in step with Config.cs)
    $waterDefaults = [ordered]@{ ScatteringStrength='0.12'; TintSaturation='0.45'; ShorelineDepth='1.25'; ShorelineWidth='2.4'; ParticleExtinction='0.035';
        AtmosphereOnWater='true'; AtmosphereStart='1000'; AtmosphereRamp='1000';
        EarlyWaterPass='true'; EarlyWaterDistance='1000'; EarlyWaterDepthBias='-10000'; EarlyWaterDepthCopy='false';
        SealedCompartments='true'; SealedRange='500'; HullEffects='true'; HullEffectRange='450'; MaxEffectGrids='4'; WakeStrength='1'; SprayStrength='1' }
    foreach ($waterKey in $waterDefaults.Keys) {
        if (!$waterConfig.Config.SelectSingleNode($waterKey)) {
            $waterNode = $waterConfig.CreateElement($waterKey)
            $waterNode.InnerText = $waterDefaults[$waterKey]
            [void]$waterConfig.Config.AppendChild($waterNode)
        }
    }
}
$waterBackupRoot = Join-Path $PSScriptRoot 'install-backups'
New-Item -ItemType Directory -Path $waterBackupRoot -Force | Out-Null
$waterBackup = Join-Path $waterBackupRoot ('WaterVisuals-before-update-' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff') + '.zip')
Compress-Archive -LiteralPath $PluginDirectory -DestinationPath $waterBackup
try { Copy-Item -LiteralPath (Join-Path $waterPackage 'plugin.dll') -Destination $waterTargetDll -Force }
catch { throw "Could not replace plugin.dll. Close Space Engineers completely and retry. Shaders and configuration were not changed. Backup: $waterBackup. $($_.Exception.Message)" }
if (Test-Path -LiteralPath $waterOldHarmony) { Remove-Item -LiteralPath $waterOldHarmony }
foreach ($waterFile in Get-ChildItem -LiteralPath $waterPackage -File | Where-Object { $_.Name -ne 'plugin.dll' }) {
    Copy-Item -LiteralPath $waterFile.FullName -Destination (Join-Path $PluginDirectory $waterFile.Name) -Force
}
foreach ($waterFile in Get-ChildItem -LiteralPath (Join-Path $waterPackage 'Shaders') -File) {
    Copy-Item -LiteralPath $waterFile.FullName -Destination (Join-Path $PluginDirectory ('Shaders\' + $waterFile.Name)) -Force
}
if ($waterConfig) { $waterConfig.Save($waterConfigPath) }
foreach ($waterRequired in @('plugin.dll','plugin.xml','Shaders\Ocean.hlsl','Shaders\Noise.hlsli','Shaders\HullEffects.hlsl')) {
    if ((Get-FileHash -LiteralPath (Join-Path $waterPackage $waterRequired)).Hash -ne
        (Get-FileHash -LiteralPath (Join-Path $PluginDirectory $waterRequired)).Hash) { throw "Verification failed: $waterRequired" }
}
Write-Output "Updated and verified: $PluginDirectory"
Write-Output "Previous plugin and configuration: $waterBackup"
