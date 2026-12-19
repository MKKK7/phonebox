param(
    [ValidateSet('status','apply','restore')][string]$Action='status',
    [ValidateSet('23','3','123')][string]$Group='23',
    [string]$TransactionId
)
$ErrorActionPreference='Stop'
$transaction=$null
try {
    . "$PSScriptRoot\Common.ps1"
    if($Action -ne 'status'){
        if($TransactionId -notmatch '^[a-f0-9]{32}$'){throw '屏幕事务标识无效。'}
        $transaction=Join-Path $nearData "switch-$TransactionId"
        # 恢复进程由 PhoneBox 以独立进程启动；请求被取消时仍继续完成保存或恢复。
        $until=[DateTime]::UtcNow.AddSeconds(10)
        while(-not(Test-Path -LiteralPath "$transaction.watch-ready")){
            if(Test-Path -LiteralPath "$transaction.result"){
                $failure=Get-Content -LiteralPath "$transaction.result" -Raw -Encoding UTF8|ConvertFrom-Json
                throw ("恢复看门狗未接手屏幕操作："+$failure.error)
            }
            if([DateTime]::UtcNow -ge $until){throw '恢复看门狗未就绪，未切换屏幕。'}
            Start-Sleep -Milliseconds 100
        }
    }
    $state=Read-NearDisplays
    $info=@{available=($state.unknown.Count -eq 0);active=($state.active -join '');recorded=($state.recorded -join '');screens=@($state.screens);warning=$(if($state.unknown.Count){'存在未识别的启用屏幕，已禁止切换。'}elseif($state.recordError){$state.recordError}else{$null})}
    if($Action -eq 'status'){$info|ConvertTo-Json -Depth 8 -Compress;exit 0}
    if($state.unknown.Count){throw $info.warning}
    $database=Read-NearSavedTopology
    $intent=@($state.config)+@($state.cache.Values)
    if($Action -eq 'restore'){
        $previous=Join-Path $nearData 'previous.xml'
        if(-not(Test-Path -LiteralPath $previous)){throw '没有可恢复的上次屏幕组合。'}
        $saved=Import-Clixml -LiteralPath $previous
        if($saved.GetType().FullName -ne 'MartinGC94.DisplayConfig.API.DisplayConfig'){throw '上次屏幕组合快照无效。'}
        $requested=@(Get-NearActiveNumbers $saved (New-NearDeviceKeyMap $saved))
        # 恢复时以旧快照作为几何意图，路由仍取当前 Windows 配置。
        $intent=@($saved,$state.config)+@($state.cache.Values)
    }else{$requested=@($Group.ToCharArray()|ForEach-Object{[int]$_.ToString()})}
    if(-not $requested.Count){throw '恢复目标中没有可识别的屏幕。'}
    $devices=@()
    foreach($n in $requested){
        if(-not $state.map.ContainsKey($n)){throw "屏幕 $n 未连接，未执行不完整组合。"}
        $devices+=,$state.map[$n]
    }
    $same=(($state.active -join '') -eq ($requested -join '')) -and $Action -ne 'restore'
    if($same){$desired=$state.config}else{
        $plan=[StrictTopology]::PlanWithIntent($state.config,$intent,$devices)
        if($plan.SkippedDevices.Count){throw 'Windows 无法路由所有目标屏幕，未切换。'}
        $desired=$plan.Config
        [StrictTopology]::Validate($desired)
    }
    Write-NearTopologySnapshot "$transaction.xml" $state.config
    Write-NearTopologySnapshot "$transaction.database.xml" $database
    Write-NearJson "$transaction.prepared" @{ready=$true}
    $until=[DateTime]::UtcNow.AddSeconds(8)
    while(-not(Test-Path -LiteralPath "$transaction.ready")){
        if([DateTime]::UtcNow -ge $until){throw '恢复快照未就绪，未切换屏幕。'}
        Start-Sleep -Milliseconds 100
    }
    if(-not $same){[StrictTopology]::Apply($desired)}
    $actual=Read-Topology
    $numbers=@(Get-NearActiveNumbers $actual (New-NearDeviceKeyMap $actual))
    if(($numbers -join '') -ne ($requested -join '')){throw '实际启用屏幕与目标组合不一致，已请求恢复。'}
    if(-not(Test-NearTopologyEqual $desired $actual)){throw '显示参数回读不一致，已请求恢复。'}
    # previous.xml 记录可恢复的布局：切换时是切换前的布局，恢复后是刚恢复的布局，使恢复可重复执行。
    Write-NearTopologySnapshot (Join-Path $nearData 'previous.xml') $(if($Action -eq 'restore'){$actual}else{$state.config})
    # 同组合也进入保存流程，补齐 Windows 的开机配置。
    Write-NearTopologySnapshot "$transaction.desired.xml" $actual
    Write-NearJson "$transaction.commit-request" @{automatic=$true}
    $until=[DateTime]::UtcNow.AddSeconds(25)
    while(-not(Test-Path -LiteralPath "$transaction.result")){
        if(Test-Path -LiteralPath "$transaction.confirmed"){@{ok=$true;persisted=$true}|ConvertTo-Json -Compress;exit 0}
        if([DateTime]::UtcNow -ge $until){throw '保存屏幕配置超时；看门狗继续处理，请刷新状态。'}
        Start-Sleep -Milliseconds 100
    }
    $result=Get-Content -LiteralPath "$transaction.result" -Raw -Encoding UTF8|ConvertFrom-Json
    if(-not $result.persisted){throw $result.error}
    @{ok=$true;persisted=$true}|ConvertTo-Json -Compress
}catch{
    if($transaction -and -not(Test-Path -LiteralPath "$transaction.confirmed")){
        try{Write-NearJson "$transaction.revert" @{cancel=$true}}catch{}
    }
    @{ok=$false;error=$_.Exception.GetBaseException().Message}|ConvertTo-Json -Compress
    exit 1
}
