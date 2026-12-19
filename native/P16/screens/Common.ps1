$ErrorActionPreference='Stop'
$OutputEncoding=New-Object Text.UTF8Encoding($false)
[Console]::OutputEncoding=$OutputEncoding
$bios=Get-ItemProperty -LiteralPath 'HKLM:\HARDWARE\DESCRIPTION\System\BIOS'
$maker=[string]$bios.SystemManufacturer
$model=([string]$bios.SystemProductName).Trim()
if($maker -ine 'COLORFUL' -or $model -ine 'P16 Pro IXA1'){throw '屏幕接口仅支持已核验的 COLORFUL P16 Pro IXA1。'}
Add-Type -Path "$PSScriptRoot\vendor\DisplayConfig.dll"
Update-TypeData -PrependPath "$PSScriptRoot\vendor\DisplayConfigType.ps1xml"
Add-Type -Path "$PSScriptRoot\StrictTopology.dll"
$nearData=Join-Path $env:LOCALAPPDATA 'PhoneBox\Fangcun\P16\screens'
$null=New-Item -ItemType Directory -Path "$nearData\modes" -Force
function Read-Topology { [MartinGC94.DisplayConfig.API.DisplayConfig]::GetConfig(1) }
. "$PSScriptRoot\Persistence.ps1"
function Get-Signatures($config) {
    $result=@{}
    foreach($p in $config.PathArray){
        if(([int]$p.flags -band 1) -eq 0){continue}
        $s=$config.ModeArray[$p.sourceInfo.modeInfoIdx].modeInfo.sourceMode
        $t=$config.ModeArray[$p.targetInfo.modeInfoIdx].modeInfo.targetMode
        $result[[StrictTopology]::Key($p)]=(@{Source=$s;Target=$t;Rotation=$p.targetInfo.rotation;Scaling=$p.targetInfo.scaling;Refresh=$p.targetInfo.refreshRate;Scanline=$p.targetInfo.scanlineOrdering}|ConvertTo-Json -Depth 12 -Compress)
    }
    return $result
}
function Write-NearTopologySnapshot($path,$config){
    if($config.GetType().FullName -ne 'MartinGC94.DisplayConfig.API.DisplayConfig' -or $null -eq $config.AvailablePathNames -or $null -eq $config.AvailablePathIndexes){throw '显示快照缺少序列化元数据。'}
    $config|Export-Clixml -LiteralPath $path
    if((Import-Clixml -LiteralPath $path).GetType().FullName -ne 'MartinGC94.DisplayConfig.API.DisplayConfig'){throw '显示快照还原核对失败。'}
}
function Write-NearJson($path,$value){
    $temporary="$path.tmp"
    [IO.File]::WriteAllText($temporary,($value|ConvertTo-Json -Depth 12 -Compress),(New-Object Text.UTF8Encoding($false)))
    # Windows PowerShell 5.1 coerces $null to an empty string for this overload.
    # File.Replace requires a true null backup path, otherwise every update of
    # an existing pending.json fails after the display has already switched.
    if(Test-Path -LiteralPath $path){[IO.File]::Replace($temporary,$path,[System.Management.Automation.Language.NullString]::Value)}else{[IO.File]::Move($temporary,$path)}
}
# Stable monitor identity. The model codes are the only supported displays.
function Get-NearDeviceNumber($devicePath) {
    if(-not $devicePath){return 0}
    if($devicePath -match 'BOE0D55'){return 1}
    if($devicePath -match 'SKY0012'){return 2}
    if($devicePath -match 'EXK1948'){return 3}
    return 0
}
# Map every display target key of a snapshot to its monitor number.
function New-NearDeviceKeyMap($config) {
    $result=@{}
    if(-not $config -or $null -eq $config.AvailablePathNames -or $null -eq $config.PathArray){return $result}
    for($i=0;$i -lt $config.AvailablePathNames.Length;$i++){
        $number=Get-NearDeviceNumber $config.AvailablePathNames[$i].monitorDevicePath
        if(-not $number){continue}
        try{$candidate=$config.PathArray[$config.AvailablePathIndexes[$i]]}catch{continue}
        $result[[StrictTopology]::Key($candidate)]=$number
    }
    return $result
}
# Monitor numbers that are actually enabled in a snapshot.
function Get-NearActiveNumbers($config,$keyMap) {
    $numbers=@()
    if(-not $config -or $null -eq $config.PathArray){return $numbers}
    foreach($path in $config.PathArray){
        if(([int]$path.flags -band 1) -eq 0){continue}
        $key=[StrictTopology]::Key($path)
        if($keyMap.ContainsKey($key)){$numbers+=,[int]$keyMap[$key]}
    }
    return @($numbers|Sort-Object -Unique)
}
function Read-NearDisplays {
    $config=Read-Topology;$map=@{};$active=@();$cache=@{};$known=@();$screens=@()
    foreach($n in 1..3){if(Test-Path "$nearData\modes\$n.xml"){try{$cache[$n]=Import-Clixml "$nearData\modes\$n.xml"}catch{}}}
    for($i=0;$i -lt $config.AvailablePathNames.Length;$i++){
        $name=$config.AvailablePathNames[$i];$number=Get-NearDeviceNumber $name.monitorDevicePath
        if(-not $number){continue};if($map.ContainsKey($number)){throw '识别到重复型号，已拒绝绑定屏幕。'}
        $map[$number]=$name.monitorDevicePath
        $candidate=$config.PathArray[$config.AvailablePathIndexes[$i]]
        $paths=@($config.PathArray|Where-Object{[StrictTopology]::Key($_) -eq [StrictTopology]::Key($candidate) -and ([int]$_.flags -band 1)})
        if($paths.Count){$active+=,$number;$known+=@($paths|ForEach-Object{[StrictTopology]::Key($_)});$cache[$number]=$config;$config|Export-Clixml "$nearData\modes\$number.xml"}
    }
    $unknown=@($config.PathArray|Where-Object{([int]$_.flags -band 1) -and [StrictTopology]::Key($_) -notin $known})
    # The recorded boot topology can disagree with the live one, for example
    # when a monitor stayed off after the screen went dark. Read it separately
    # so the UI and the switch logic can both work with the difference.
    $recorded=@();$recordError=''
    try{
        $database=Read-NearSavedTopology
        if($database -and $null -ne $database.AvailablePathNames -and $null -ne $database.PathArray){
            $recorded=@(Get-NearActiveNumbers $database (New-NearDeviceKeyMap $database))
        }
    }catch{$recordError='无法读取开机显示记录。'}
    $mismatch=($recorded.Count -gt 0 -and (($recorded -join '') -ne (@($active|Sort-Object) -join '')))
    foreach($n in 1..3){$screens+=@{number=$n;connected=$map.ContainsKey($n);active=($n -in $active);cached=$cache.ContainsKey($n);recorded=($n -in $recorded)}}
    return @{config=$config;map=$map;active=@($active|Sort-Object);cache=$cache;unknown=$unknown;screens=$screens;recorded=@($recorded);mismatch=$mismatch;recordError=$recordError}
}