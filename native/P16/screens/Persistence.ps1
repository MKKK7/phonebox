function Read-NearSavedTopology { [MartinGC94.DisplayConfig.API.DisplayConfig]::GetConfig(4) }
function Save-NearTopology($config) { [StrictTopology]::Persist($config) }
function Apply-NearTopology($config) { [StrictTopology]::Apply($config) }
function Get-NearTargetKey($path) { [StrictTopology]::Key($path) }
function Get-NearPersistentSignatures($config) {
    $result=@{}
    foreach($path in $config.PathArray){
        if(([int]$path.flags -band 1) -eq 0){continue}
        $source=$config.ModeArray[$path.sourceInfo.modeInfoIdx].modeInfo.sourceMode
        $target=$config.ModeArray[$path.targetInfo.modeInfoIdx].modeInfo.targetMode
        $width=$target.targetVideoSignalInfo.activeSize.cx;$height=$target.targetVideoSignalInfo.activeSize.cy
        # Drivers may report source dimensions in panel or desktop orientation.
        # Preserve rotation in the signature; accept either native-size mapping
        # for quarter-turn outputs when comparing equivalent scaling enums.
        $nativeSize=($source.width -eq $width -and $source.height -eq $height)
        if([int]$path.targetInfo.rotation -in 2,4){$nativeSize=$nativeSize -or ($source.width -eq $height -and $source.height -eq $width)}
        $scaling=[int]$path.targetInfo.scaling
        # Windows may persist ASPECTRATIO_CENTEREDMAX (4) for live IDENTITY (1).
        # At identical source/output pixel dimensions, identity, centering,
        # stretch and aspect-fit are the same transform. Custom scaling is not.
        if($width -gt 0 -and $height -gt 0 -and $nativeSize -and $scaling -in 1,2,3,4){$scaling=1}
        # The Windows database can omit transport blanking/total-size fields.
        # Compare saved display intent, not reconstructed wire timing metadata.
        $result[(Get-NearTargetKey $path)]=([ordered]@{Source=$source;ActiveSize=$target.targetVideoSignalInfo.activeSize;Rotation=$path.targetInfo.rotation;Scaling=$scaling;Refresh=$path.targetInfo.refreshRate;Scanline=$path.targetInfo.scanlineOrdering}|ConvertTo-Json -Depth 12 -Compress)
    }
    return $result
}
function Test-NearSavedTopologyEqual($left,$right) {
    $a=Get-NearPersistentSignatures $left;$b=Get-NearPersistentSignatures $right
    if($a.Count -ne $b.Count){return $false}
    foreach($key in $a.Keys){if($a[$key] -ne $b[$key]){return $false}}
    return $true
}
function Test-NearTopologyEqual($left,$right) {
    $a=Get-Signatures $left;$b=Get-Signatures $right
    if($a.Count -ne $b.Count){return $false}
    foreach($key in $a.Keys){if($a[$key] -ne $b[$key]){return $false}}
    return $true
}
function Confirm-NearTopology($desired,$baseline,$database,[scriptblock]$cancelled,[scriptblock]$commit) {
    $attempted=$false;$verification=$null
    try {
        if(& $cancelled){throw '确认已取消。'}
        if(-not(Test-NearTopologyEqual $desired (Read-Topology))){throw '当前显示状态已改变，未保存开机配置。'}
        $attempted=$true
        Save-NearTopology $desired
        if(-not(Test-NearTopologyEqual $desired (Read-Topology))){throw '保存后当前显示参数核对失败。'}
        $readback=Read-NearSavedTopology
        if(-not(Test-NearSavedTopologyEqual $desired $readback)){
            $verification=@{expected=(Get-NearPersistentSignatures $desired);actual=(Get-NearPersistentSignatures $readback)}
            throw 'Windows 开机显示配置核对失败。'
        }
        if(& $cancelled){throw '保存期间确认已取消。'}
        & $commit
        return @{confirmed=$true;persisted=$true}
    } catch {
        $errorText=$_.Exception.GetBaseException().Message
        $savedRestored=$true;$restored=$true
        # A failed native save can partially update the database. Restore the
        # previous database first, then reapply the previous live layout without
        # saving it: those two snapshots can legitimately be different.
        if($attempted){
            try {
                Save-NearTopology $database
                if(-not(Test-NearSavedTopologyEqual $database (Read-NearSavedTopology))){throw '开机配置恢复核对失败。'}
            } catch {$savedRestored=$false;$errorText+=' '+$_.Exception.GetBaseException().Message}
        }
        try {
            Apply-NearTopology $baseline
            if(-not(Test-NearTopologyEqual $baseline (Read-Topology))){throw '原屏幕组合恢复核对失败。'}
        } catch {$restored=$false;$errorText+=' '+$_.Exception.GetBaseException().Message}
        $result=@{confirmed=$false;persisted=$false;restored=$restored;savedRestored=$savedRestored;error=$errorText}
        if($verification){$result.verification=$verification}
        return $result
    }
}
