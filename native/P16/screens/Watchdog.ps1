param([string]$TransactionId)
$ErrorActionPreference='Stop'
$mutex=$null;$owned=$false;$baseline=$null;$transaction=$null
try {
    . "$PSScriptRoot\Common.ps1"
    if($TransactionId -notmatch '^[a-f0-9]{32}$'){throw '屏幕事务标识无效。'}
    $transaction=Join-Path $nearData "switch-$TransactionId"
    # 与 ScreenDesk 和旧原厂兼容工具共用屏幕锁，整个保存与恢复期间都持有。
    $mutex=New-Object Threading.Mutex($false,'Local\ScreenDesk-P16-v1')
    try{$owned=$mutex.WaitOne(0)}catch [Threading.AbandonedMutexException]{$owned=$true}
    if(-not $owned){throw '另一项屏幕操作正在进行，请等待完成。'}
    Write-NearJson "$transaction.watch-ready" @{ready=$true}
    $until=[DateTime]::UtcNow.AddSeconds(20)
    while(-not(Test-Path -LiteralPath "$transaction.prepared")){
        if(Test-Path -LiteralPath "$transaction.revert"){throw '屏幕切换已取消，未修改显示配置。'}
        if([DateTime]::UtcNow -ge $until){throw '未收到恢复快照，未修改显示配置。'}
        Start-Sleep -Milliseconds 100
    }
    $baseline=Import-Clixml -LiteralPath "$transaction.xml"
    $database=Import-Clixml -LiteralPath "$transaction.database.xml"
    if($baseline.GetType().FullName -ne 'MartinGC94.DisplayConfig.API.DisplayConfig' -or $database.GetType().FullName -ne 'MartinGC94.DisplayConfig.API.DisplayConfig'){throw '屏幕恢复快照无效。'}
    Write-NearJson "$transaction.ready" @{ready=$true}
    $until=[DateTime]::UtcNow.AddSeconds(25)
    while(-not(Test-Path -LiteralPath "$transaction.commit-request")){
        if(Test-Path -LiteralPath "$transaction.revert"){throw '屏幕校验失败，正在恢复原组合。'}
        if([DateTime]::UtcNow -ge $until){throw '屏幕切换进程未完成验证，正在恢复原组合。'}
        Start-Sleep -Milliseconds 100
    }
    $desired=Import-Clixml -LiteralPath "$transaction.desired.xml"
    if($desired.GetType().FullName -ne 'MartinGC94.DisplayConfig.API.DisplayConfig'){throw '屏幕验证快照无效。'}
    # 无手动确认计时：收到后端验证结果即保存并回读开机数据库。
    $result=Confirm-NearTopology $desired $baseline $database {Test-Path -LiteralPath "$transaction.revert"} {Write-NearJson "$transaction.confirmed" @{confirmed=$true;persisted=$true}}
    if($result.ContainsKey('verification')){$result.Remove('verification')}
    Write-NearJson "$transaction.result" $result
    if(-not $result.persisted){exit 1}
}catch{
    if($transaction -and (Test-Path -LiteralPath "$transaction.confirmed")){exit 0}
    $message=$_.Exception.GetBaseException().Message
    $restored=$false
    if($baseline){
        try{
            Apply-NearTopology $baseline
            if(-not(Test-NearTopologyEqual $baseline (Read-Topology))){throw '恢复后的屏幕参数不一致。'}
            $restored=$true
        }catch{$message+=' '+$_.Exception.GetBaseException().Message}
    }
    # 切换进程靠这个结果文件得知失败原因；写不出时它仍会按超时处理。
    if($transaction){try{Write-NearJson "$transaction.result" @{persisted=$false;restored=$restored;error=$message}}catch{}}
    exit 1
}finally{
    if($owned){$mutex.ReleaseMutex()}
    if($mutex){$mutex.Dispose()}
}
