param([string]$PersistencePath=(Join-Path $PSScriptRoot '..\screens\Persistence.ps1'))
$ErrorActionPreference='Stop'
. ([scriptblock]::Create([IO.File]::ReadAllText((Resolve-Path $PersistencePath))))
$persistentSignatureFunction=(Get-Item Function:Get-NearPersistentSignatures).ScriptBlock
function Get-Signatures($config){return @{screen=[string]$config}}
function Get-NearPersistentSignatures($config){return (Get-Signatures $config)}
function Read-Topology {return $script:live}
function Read-NearSavedTopology {if($script:badReadback -and $script:stored -eq 'desired'){return 'wrong'};return $script:stored}
function Save-NearTopology($config){
    $script:saves+=,$config
    $script:stored=$config;$script:live=$config
    if($script:saveFails -and $config -eq 'desired'){throw 'Native save failed after partial write'}
    if($script:restoreFails -and $config -eq 'database'){throw 'Database restore failed'}
}
function Apply-NearTopology($config){$script:live=$config}
function Reset-Test {
    $script:live='desired';$script:stored='database';$script:saves=@();$script:commits=0
    $script:saveFails=$false;$script:badReadback=$false;$script:restoreFails=$false
}
function Assert-True($value,$message){if(-not $value){throw $message}}
$cancelled={$false};$commit={$script:commits++}
Reset-Test
$result=Confirm-NearTopology 'desired' 'baseline' 'database' $cancelled $commit
Assert-True ($result.confirmed -and $result.persisted -and $script:stored -eq 'desired' -and $script:commits -eq 1 -and $script:saves.Count -eq 1) 'Successful confirmation did not persist exactly once'
foreach($failure in 'save','readback','commit','cancel-during-save'){
    Reset-Test
    $script:saveFails=$failure -eq 'save';$script:badReadback=$failure -eq 'readback'
    $checkCancel=if($failure -eq 'cancel-during-save'){{return $script:stored -eq 'desired'}}else{$cancelled}
    $writeCommit=if($failure -eq 'commit'){{throw 'Durable acknowledgement failed'}}else{$commit}
    $result=Confirm-NearTopology 'desired' 'baseline' 'database' $checkCancel $writeCommit
    Assert-True (-not $result.confirmed -and -not $result.persisted -and $result.restored -and $result.savedRestored) "Rollback failed: $failure"
    Assert-True ($script:stored -eq 'database' -and $script:live -eq 'baseline' -and $script:commits -eq 0) "Live layout and boot database conflated: $failure"
}
Reset-Test
$script:live='externally-changed'
$result=Confirm-NearTopology 'desired' 'baseline' 'database' $cancelled $commit
Assert-True (-not $result.confirmed -and $script:saves.Count -eq 0 -and $script:stored -eq 'database') 'Changed live layout must not persist'
Reset-Test
$result=Confirm-NearTopology 'desired' 'baseline' 'database' {$true} $commit
Assert-True (-not $result.confirmed -and $script:saves.Count -eq 0) 'Cancelled confirmation must not persist'
Reset-Test
$script:saveFails=$true;$script:restoreFails=$true
$result=Confirm-NearTopology 'desired' 'baseline' 'database' $cancelled $commit
Assert-True (-not $result.savedRestored -and $result.restored -and $script:live -eq 'baseline') 'Database rollback failure must still restore the live baseline and report failure'
Set-Item Function:Get-NearPersistentSignatures $persistentSignatureFunction
function Get-NearTargetKey($path){return [string]$path.targetInfo.id}
function New-TestConfig($blanking,$refresh=60){
    return [pscustomobject]@{PathArray=@([pscustomobject]@{flags=1;sourceInfo=[pscustomobject]@{modeInfoIdx=0};targetInfo=[pscustomobject]@{id=3;modeInfoIdx=1;rotation=1;scaling=1;refreshRate=[pscustomobject]@{Numerator=$refresh;Denominator=1};scanlineOrdering=1}});ModeArray=@([pscustomobject]@{modeInfo=[pscustomobject]@{sourceMode=[pscustomobject]@{width=2560;height=1440;pixelFormat=4;position=[pscustomobject]@{x=0;y=0}}}},[pscustomobject]@{modeInfo=[pscustomobject]@{targetMode=[pscustomobject]@{targetVideoSignalInfo=[pscustomobject]@{activeSize=[pscustomobject]@{cx=2560;cy=1440};totalSize=[pscustomobject]@{cx=$blanking;cy=$blanking};pixelRate=$blanking}}}})}
}
Assert-True (Test-NearSavedTopologyEqual (New-TestConfig 2800) (New-TestConfig 0)) 'Database transport normalization rejected'
Assert-True (-not(Test-NearSavedTopologyEqual (New-TestConfig 2800 60) (New-TestConfig 0 50))) 'Refresh rate mismatch accepted'
$positionChange=New-TestConfig 0
$positionChange.ModeArray[0].modeInfo.sourceMode.position.x=100
Assert-True (-not(Test-NearSavedTopologyEqual (New-TestConfig 2800) $positionChange)) 'Display position mismatch accepted'
$aspect=New-TestConfig 0;$aspect.PathArray[0].targetInfo.scaling=4
Assert-True (Test-NearSavedTopologyEqual (New-TestConfig 2800) $aspect) 'Equivalent native-size scaling normalization rejected'
$smallIdentity=New-TestConfig 0;$smallIdentity.ModeArray[0].modeInfo.sourceMode.width=1920
$smallAspect=New-TestConfig 0;$smallAspect.ModeArray[0].modeInfo.sourceMode.width=1920;$smallAspect.PathArray[0].targetInfo.scaling=4
Assert-True (-not(Test-NearSavedTopologyEqual $smallIdentity $smallAspect)) 'Different non-native scaling transforms accepted'
foreach($rotation in 2,4){
    foreach($swapped in $false,$true){
        $identity=New-TestConfig 0;$fit=New-TestConfig 0
        foreach($config in $identity,$fit){
            $config.PathArray[0].targetInfo.rotation=$rotation
            if($swapped){$config.ModeArray[0].modeInfo.sourceMode.width=1440;$config.ModeArray[0].modeInfo.sourceMode.height=2560}
        }
        $fit.PathArray[0].targetInfo.scaling=4
        Assert-True (Test-NearSavedTopologyEqual $identity $fit) "Rotated native-size scaling rejected: rotation=$rotation swapped=$swapped"
        $fit.ModeArray[0].modeInfo.sourceMode.width=1280
        Assert-True (-not(Test-NearSavedTopologyEqual $identity $fit)) 'Rotated resolution mismatch accepted'
    }
}
'PASS: confirmed-only persistence, independent boot/live snapshots, partial save, readback failure, acknowledgement failure, cancellation and rollback failure.'
