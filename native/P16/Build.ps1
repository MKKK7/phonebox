param([string]$OutputDirectory=(Join-Path $PSScriptRoot 'build\Fangcun\P16'))
$ErrorActionPreference='Stop'
$repository=Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$csc=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if(-not(Test-Path -LiteralPath $csc)){throw '缺少 Windows .NET Framework 4.x C# 编译器。'}
$core=Join-Path $repository 'agent\PhoneBox.Agent\Fangcun\P16Core.cs'
if(-not(Test-Path -LiteralPath $core)){throw '缺少 P16 原厂组合规划模块。'}
$destination=[IO.Path]::GetFullPath($OutputDirectory)
# 只清理本次构建的输出目录，避免旧产物残留；目录必须位于 native/P16 之下。
$buildRoot=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'build'))
if($destination.StartsWith($buildRoot,[StringComparison]::OrdinalIgnoreCase) -and (Test-Path -LiteralPath $destination)){
    Remove-Item -LiteralPath $destination -Recurse -Force
}
$null=New-Item -ItemType Directory -Path $destination -Force
$null=New-Item -ItemType Directory -Path (Join-Path $destination 'screens\vendor') -Force
$bridge=Join-Path $destination 'PhoneBox.P16.exe'
& $csc /nologo /optimize+ /platform:x64 /codepage:65001 /target:exe "/out:$bridge" /r:System.dll /r:System.Core.dll /r:System.ServiceProcess.dll /r:System.Web.Extensions.dll $core (Join-Path $PSScriptRoot 'Aeris\VendorDevice.cs') (Join-Path $PSScriptRoot 'Aeris\BridgeProgram.cs')
if($LASTEXITCODE -ne 0){throw 'P16 原厂辅助程序编译失败。'}
$topology=Join-Path $destination 'screens\StrictTopology.dll'
& $csc /nologo /optimize+ /platform:x64 /codepage:65001 /target:library "/out:$topology" /r:System.dll /r:System.Core.dll "/r:$PSScriptRoot\screens\vendor\DisplayConfig.dll" "/r:$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\netstandard.dll" (Join-Path $PSScriptRoot 'screens\StrictTopology.cs')
if($LASTEXITCODE -ne 0){throw 'P16 显示拓扑模块编译失败。'}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Aeris\PhoneBox.P16.exe.config') -Destination $destination
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Aeris\LICENSE') -Destination (Join-Path $destination 'Aeris-LICENSE')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'screens\vendor\LICENSE') -Destination (Join-Path $destination 'DisplayConfig-LICENSE')
foreach($file in 'Common.ps1','Persistence.ps1','ScreenCommand.ps1','Watchdog.ps1'){
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot "screens\$file") -Destination (Join-Path $destination "screens\$file")
}
foreach($file in 'DisplayConfig.dll','DisplayConfigType.ps1xml','LICENSE'){
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot "screens\vendor\$file") -Destination (Join-Path $destination "screens\vendor\$file")
}
Write-Output "P16 辅助模块已构建到 $destination；仅编译及复制开源组件，未调用硬件。"
