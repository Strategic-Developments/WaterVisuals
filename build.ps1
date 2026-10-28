param(
    [string]$GameBin = 'C:\Program Files (x86)\Steam\steamapps\common\SpaceEngineers\Bin64',
    [switch]$Test,
    [switch]$TestInterim,
    [string]$PulsarDirectory = (Join-Path $env:APPDATA 'Pulsar'),
    # Scripts of the stock Water Mod (Workshop 2200451495) and of the published SmartWater fork (3824869788); the tests
    # check the plugin's bindings and its bridge-or-stock dispatch against them
    [string]$StockModScripts = (Join-Path $GameBin '..\..\..\workshop\content\244850\2200451495\Data\Scripts\Water'),
    [string]$SmartWaterScripts = (Join-Path $GameBin '..\..\..\workshop\content\244850\3824869788\Data\Scripts\Water')
)
$ErrorActionPreference = 'Stop'
$compiler = 'C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\Roslyn\csc.exe'
$pluginRoot = $PSScriptRoot
$outputRoot = Join-Path $pluginRoot 'bin'
New-Item -ItemType Directory -Path $outputRoot -Force | Out-Null
$framework = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
$references = @('mscorlib.dll','System.dll','System.Core.dll','System.Xml.dll','netstandard.dll',
    'System.Runtime.dll','System.Runtime.InteropServices.dll','System.IO.dll','System.Collections.dll') | ForEach-Object { Join-Path $framework $_ }
$references += @('VRage.dll','VRage.Library.dll','VRage.Math.dll','VRage.Game.dll','VRage.Render.dll',
    'VRage.Render11.dll','Sandbox.Common.dll','Sandbox.Game.dll','HavokWrapper.dll',
    'SharpDX.dll','SharpDX.Direct3D11.dll','SharpDX.DXGI.dll','SharpDX.D3DCompiler.dll') | ForEach-Object { Join-Path $GameBin $_ }
$harmony = Join-Path $PulsarDirectory 'Libraries\Legacy\0Harmony.dll'
$references += $harmony
foreach ($reference in $references) { if (!(Test-Path -LiteralPath $reference)) { throw "Missing reference: $reference" } }
$files = @(Get-ChildItem -LiteralPath $pluginRoot -Filter '*.cs' | ForEach-Object { $_.FullName })
# The sealed-compartment flood fill is the SmartWater scripts' own code, compiled in for worlds running the stock mod
foreach ($modSource in @('Components\SealedVolume.cs', 'Utils\PressurizationUtils.cs', 'Utils\FastNoiseLite.cs')) {
    $modSourcePath = [IO.Path]::GetFullPath((Join-Path $pluginRoot (Join-Path '..\..\Data\Scripts\Water\Water' $modSource)))
    if (!(Test-Path -LiteralPath $modSourcePath)) { throw "Missing Water Mod source: $modSourcePath" }
    $files += $modSourcePath
}
$argsList = @('-nologo','-langversion:latest','-noconfig','-nostdlib','-optimize+','-platform:x64','-warn:4')
$argsList += $references | ForEach-Object { '-r:' + $_ }
& $compiler @argsList '-target:library' "-out:$outputRoot\WaterVisuals.dll" @files
if ($LASTEXITCODE -ne 0) { throw 'Plugin compilation failed' }
Copy-Item -LiteralPath $harmony -Destination (Join-Path $outputRoot '0Harmony.dll') -Force
New-Item -ItemType Directory -Path (Join-Path $outputRoot 'Shaders') -Force | Out-Null
Get-ChildItem -LiteralPath (Join-Path $pluginRoot 'Shaders') -File | Copy-Item -Destination (Join-Path $outputRoot 'Shaders') -Force
Copy-Item -LiteralPath (Join-Path $pluginRoot 'LICENSE.FastNoiseLite.txt') -Destination $outputRoot -Force
Copy-Item -LiteralPath (Join-Path $pluginRoot 'LICENSE.Harmony.txt') -Destination $outputRoot -Force
if ($Test -or $TestInterim) {
    $modRsp = [IO.Path]::GetFullPath((Join-Path $pluginRoot '..\..\build-check\csc.rsp'))
    foreach ($modBuild in @(@{ Scripts = $StockModScripts; Dll = 'StockWaterMod.dll'; Name = 'Stock Water Mod' },
                            @{ Scripts = $SmartWaterScripts; Dll = 'SmartWaterMod.dll'; Name = 'SmartWater' })) {
        $modDll = Join-Path $outputRoot $modBuild.Dll
        if (Test-Path -LiteralPath $modDll) { Remove-Item -LiteralPath $modDll }
        if ((Test-Path -LiteralPath $modBuild.Scripts) -and (Test-Path -LiteralPath $modRsp)) {
            # The same references the mod compile check uses; quotes stripped so PowerShell passes each path as one argument
            $modReferences = @(Get-Content -LiteralPath $modRsp | Where-Object { $_ -like '-r:*' } | ForEach-Object { '-r:' + $_.Substring(3).Trim('"') })
            $modRecurse = '-recurse:' + (Join-Path ([IO.Path]::GetFullPath($modBuild.Scripts)) '*.cs')
            $modLog = Join-Path $outputRoot ($modBuild.Dll + '.log')
            & $compiler -nologo -target:library -langversion:latest -noconfig -nostdlib -warn:0 @modReferences "-out:$modDll" $modRecurse |
                Set-Content -LiteralPath $modLog
            if ($LASTEXITCODE -ne 0) { throw "$($modBuild.Name) script compilation failed; see $modLog" }
        }
        else { Write-Output "$($modBuild.Name) scripts not found at $($modBuild.Scripts); its binding check will be skipped" }
    }
    $testFiles = @(Get-ChildItem -LiteralPath (Join-Path $pluginRoot 'Tests') -Filter '*.cs' | ForEach-Object { $_.FullName })
    $cpuNoise = Join-Path $pluginRoot '..\..\Data\Scripts\Water\Water\Utils\FastNoiseLite.cs'
    & $compiler @argsList '-target:exe' "-out:$outputRoot\WaterVisuals.Tests.exe" "-r:$framework\System.Drawing.dll" @files @testFiles
    if ($LASTEXITCODE -ne 0) { throw 'Test compilation failed' }
    & "$outputRoot\WaterVisuals.Tests.exe" $GameBin $pluginRoot | Tee-Object -FilePath (Join-Path $outputRoot 'validation.txt')
    if ($LASTEXITCODE -ne 0) { throw 'Renderer validation failed' }
    if ($TestInterim) {
        $interimTests = Join-Path $outputRoot 'Interim'
        New-Item -ItemType Directory -Path $interimTests -Force | Out-Null
        if (Test-Path -LiteralPath (Join-Path $interimTests '0Harmony.dll')) {
            throw 'The Interim test directory must not contain a private Harmony DLL.'
        }
        Copy-Item -LiteralPath "$outputRoot\WaterVisuals.Tests.exe" -Destination $interimTests -Force
        & dotnet exec --runtimeconfig (Join-Path $PulsarDirectory 'Interim.runtimeconfig.json') `
            (Join-Path $interimTests 'WaterVisuals.Tests.exe') --interim $GameBin $pluginRoot $PulsarDirectory |
            Tee-Object -FilePath (Join-Path $outputRoot 'validation-interim.txt')
        if ($LASTEXITCODE -ne 0) { throw 'Interim .NET 10 renderer validation failed' }
    }
}
$packageRoot = Join-Path $pluginRoot 'package\WaterVisuals'
$packageShaders = Join-Path $packageRoot 'Shaders'
New-Item -ItemType Directory -Path $packageShaders -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $outputRoot 'WaterVisuals.dll') -Destination (Join-Path $packageRoot 'plugin.dll') -Force
$oldPackagedHarmony = Join-Path $packageRoot '0Harmony.dll'
if (Test-Path -LiteralPath $oldPackagedHarmony) { Remove-Item -LiteralPath $oldPackagedHarmony }
foreach ($name in @('plugin.xml', 'README.md', 'LICENSE.FastNoiseLite.txt', 'LICENSE.Harmony.txt')) {
    Copy-Item -LiteralPath (Join-Path $pluginRoot $name) -Destination $packageRoot -Force
}
Get-ChildItem -LiteralPath (Join-Path $pluginRoot 'Shaders') -File | Copy-Item -Destination $packageShaders -Force
$rendererHash = (Get-FileHash -LiteralPath (Join-Path $GameBin 'VRage.Render11.dll') -Algorithm SHA256).Hash
$pluginHash = (Get-FileHash -LiteralPath (Join-Path $packageRoot 'plugin.dll') -Algorithm SHA256).Hash
@("Built UTC: $([DateTime]::UtcNow.ToString('o'))", "Game renderer SHA256: $rendererHash", "Plugin SHA256: $pluginHash",
    "Harmony: supplied by Pulsar; compile reference $([Reflection.AssemblyName]::GetAssemblyName($harmony).Version)") |
    Set-Content -LiteralPath (Join-Path $packageRoot 'build-info.txt') -Encoding UTF8
Compress-Archive -LiteralPath $packageRoot -DestinationPath (Join-Path $pluginRoot 'WaterVisuals-local.zip') -Force
Write-Output "Built $outputRoot\WaterVisuals.dll"
Write-Output "Packaged $(Join-Path $pluginRoot 'WaterVisuals-local.zip')"
