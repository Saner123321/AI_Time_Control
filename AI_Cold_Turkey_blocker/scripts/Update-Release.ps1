#Requires -Version 5.1
[CmdletBinding()]
param([Parameter(Mandatory=$true)][ValidatePattern('^v[0-9]+\.[0-9]+\.[0-9]+$')][string]$Tag,[switch]$Elevated)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$ProgressPreference='SilentlyContinue'
$root=Split-Path -Parent $PSScriptRoot
$desktop=Join-Path $root 'App\Aict.Beta.Desktop.exe'
$winPs=Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
$result=Join-Path $root 'state\release-update-result.json'

if(-not $Elevated) {
    try {
        $child=Start-Process -FilePath $winPs -ArgumentList @('-NoProfile','-ExecutionPolicy','Bypass','-File',('"'+$PSCommandPath+'"'),'-Tag',$Tag,'-Elevated') -Verb RunAs -WindowStyle Hidden -Wait -PassThru
        if($child.ExitCode -ne 0) {
            if(Test-Path -LiteralPath $result){throw (Get-Content -LiteralPath $result -Raw -Encoding UTF8|ConvertFrom-Json).message}
            throw '更新未完成，请检查网络后重试。'
        }
    } catch {
        Add-Type -AssemblyName System.Windows.Forms
        $null=[Windows.Forms.MessageBox]::Show($_.Exception.Message,'专注计划 · 更新未完成')
    } finally {
        if(Test-Path -LiteralPath $desktop){Start-Process -FilePath $desktop -WorkingDirectory $root}
    }
    return
}

function Assert-Protected([string]$Path) {
    if((Get-Item -LiteralPath $Path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint){throw "拒绝重解析路径 $Path"}
    $acl=Get-Acl -LiteralPath $Path
    if($acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -notin @('S-1-5-18','S-1-5-32-544')){throw "安装文件所有者无效 $Path"}
    $write=[Security.AccessControl.FileSystemRights]::Write -bor [Security.AccessControl.FileSystemRights]::Delete -bor [Security.AccessControl.FileSystemRights]::ChangePermissions -bor [Security.AccessControl.FileSystemRights]::TakeOwnership -bor [Security.AccessControl.FileSystemRights]::DeleteSubdirectoriesAndFiles
    foreach($rule in $acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])){
        if($rule.AccessControlType -eq 'Allow' -and $rule.IdentityReference.Value -notin @('S-1-5-18','S-1-5-32-544') -and ($rule.FileSystemRights -band $write)){
            throw "安装文件可由普通账户写入 $Path"
        }
    }
}
function Set-Owner([string]$Path) {
    $acl=Get-Acl -LiteralPath $Path
    $acl.SetOwner([Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))
    Set-Acl -LiteralPath $Path -AclObject $acl
}
function New-ProtectedDirectory([string]$Path) {
    if(-not(Test-Path -LiteralPath $Path)){$null=New-Item -ItemType Directory -Path $Path;Set-Owner $Path}
    Assert-Protected $Path
}
function Read-Json([string]$Path){Get-Content -LiteralPath $Path -Raw -Encoding UTF8|ConvertFrom-Json}
function Hash([string]$Path){(Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()}
function Is-PayloadPath([string]$Relative) {
    if($Relative -cin @('README.md','集中测试清单.md','开始使用.txt','BetaBridge.exe','MovedTarget.exe','专注计划.exe','管理员恢复工具.exe','MANIFEST.json','SHA256SUMS.txt','scripts/Install-Beta.ps1','scripts/Update-Release.ps1')){return $true}
    return $Relative -cmatch '^(Service|Agent|Viewer|App|Extension|Targets|Sources)/([\p{L}\p{N}_+.-]+/)*[\p{L}\p{N}_+.-]+$' -and
        $Relative -notmatch '(^|/)\.{1,2}(/|$)|[. ](/|$)|(^|/)(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|/|$)|\.(sqlite|pdb|log)(/|$)'
}
function Resolve-Payload([string]$Base,[string]$Relative,[switch]$CreateParents) {
    if(-not(Is-PayloadPath $Relative)){throw "安装路径超出范围 $Relative"}
    $path=$Base
    $parts=$Relative.Split('/')
    for($i=0;$i -lt $parts.Length-1;$i++){
        $path=Join-Path $path $parts[$i]
        if($CreateParents){New-ProtectedDirectory $path}
        elseif(Test-Path -LiteralPath $path){Assert-Protected $path}
    }
    $path=Join-Path $path $parts[-1]
    if(Test-Path -LiteralPath $path){Assert-Protected $path}
    return $path
}
function Copy-Product([string]$Source,[string]$Destination){
    Copy-Item -LiteralPath $Source -Destination $Destination -Force
    Set-Owner $Destination
    Assert-Protected $Destination
}
function Stop-Owned([string]$Name,[string]$Path){
    foreach($process in @(Get-Process -Name $Name -ErrorAction SilentlyContinue)){
        try{
            if(-not $process.HasExited -and $process.MainModule.FileName -ieq $Path){
                $process.Kill()
                if(-not $process.WaitForExit(10000)){throw "无法停止 $Name"}
            }
        }catch [InvalidOperationException]{if(-not $process.HasExited){throw}}
        finally{$process.Dispose()}
    }
}

$mutex=$null
$locked=$false
$authorized=$false
$started=$false
$stopped=$false
$agentPaused=$false
$hostPaused=$false
$changed=[Collections.Generic.List[string]]::new()
$exitCode=1
try {
    $identity=[Security.Principal.WindowsIdentity]::GetCurrent()
    if(-not ([Security.Principal.WindowsPrincipal]::new($identity)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) -or -not [Environment]::Is64BitProcess){throw '更新需要 Windows 管理员确认。'}
    $id=Split-Path -Leaf $root
    $common=[Environment]::GetFolderPath([Environment+SpecialFolder]::CommonApplicationData)
    if($id -cnotmatch '^AICT-Beta-[a-f0-9]{32}$' -or (Split-Path -Parent $root) -ine $common){throw '更新必须从已安装的专注计划启动。'}
    foreach($path in @($root,$PSScriptRoot,$PSCommandPath,(Join-Path $root 'config.json'),(Join-Path $root 'state'),(Join-Path $root 'MANIFEST.json'))){Assert-Protected $path}
    $runId=$id.Substring(10)
    $config=Read-Json (Join-Path $root 'config.json')
    if($config.runId -cne $runId -or -not $config.hostTrial){throw '此安装无法通过公开版本更新。'}
    $mutex=[Threading.Mutex]::new($false,"Global\AICT-ReleaseUpdate-$runId")
    try{$locked=$mutex.WaitOne(0)}catch [Threading.AbandonedMutexException]{$locked=$true}
    if(-not $locked){throw '另一项更新正在进行。'}
    if(Test-Path -LiteralPath $result){Assert-Protected $result}
    $authorized=$true
    if(Test-Path -LiteralPath (Join-Path $root 'state\cleanup-result.json')){throw '这套安装已经进入恢复或卸载，请先从程序完成该操作。'}
    $current=Read-Json (Join-Path $root 'MANIFEST.json')
    if([Version]($Tag.Substring(1)) -le [Version]$current.version){throw '当前版本已经是最新版本。'}
    $arch=(Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager\Environment' -Name PROCESSOR_ARCHITECTURE).PROCESSOR_ARCHITECTURE
    $runtime=switch($arch){'AMD64'{'x64'} 'ARM64'{'arm64'} default{throw "不支持的处理器 $arch"}}
    if($current.PSObject.Properties['architecture'] -and $current.architecture -cne $runtime){throw '当前系统架构与已安装版本不一致。'}
    $name="AICT-full-win-$runtime.zip"
    $headers=@{'User-Agent'='AICT release updater';'Accept'='application/vnd.github+json'}
    [Net.ServicePointManager]::SecurityProtocol=[Net.SecurityProtocolType]::Tls12
    try{
        $release=Invoke-RestMethod -Uri 'https://api.github.com/repos/Saner123321/AI_Time_Control/releases/latest' -Headers $headers -TimeoutSec 25
    }catch [Net.WebException]{
        if($null -eq $_.Exception.Response -or [int]$_.Exception.Response.StatusCode -notin @(403,404,429)){throw}
        $release=Invoke-RestMethod -Uri 'https://github.com/Saner123321/AI_Time_Control/releases/latest/download/AICT-release.json' -Headers $headers -TimeoutSec 25
    }
    if($release.tag_name -cne $Tag -or $release.prerelease -or $release.draft){throw 'GitHub 上的正式版本已变化，请重新检查。'}
    $assets=@($release.assets|Where-Object {$_.name -ceq $name})
    $url="https://github.com/Saner123321/AI_Time_Control/releases/download/$Tag/$name"
    if($assets.Count -ne 1){throw 'GitHub 未发布适用于这台电脑的安装包。'}
    $asset=$assets[0]
    if($asset.browser_download_url -cne $url -or $asset.digest -cnotmatch '^sha256:[a-f0-9]{64}$' -or $asset.size -le 0 -or $asset.size -gt 1500MB){throw 'GitHub 安装包的校验信息无效。'}

    $updates=Join-Path $root 'state\updates'
    New-ProtectedDirectory $updates
    $work=Join-Path $updates ('release-'+$Tag+'-'+[Guid]::NewGuid().ToString('N'))
    New-ProtectedDirectory $work
    $archive=Join-Path $work $name
    Invoke-WebRequest -Uri $url -Headers $headers -UseBasicParsing -OutFile $archive -TimeoutSec 900
    if((Get-Item -LiteralPath $archive).Length -ne $asset.size -or (Hash $archive) -cne $asset.digest.Substring(7)){throw '下载文件与 GitHub 发布的 SHA-256 不一致。'}
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $staging=Join-Path $work 'payload'
    $backup=Join-Path $work 'previous'
    New-ProtectedDirectory $staging
    New-ProtectedDirectory $backup
    $zip=[IO.Compression.ZipFile]::OpenRead($archive)
    try {
        $expected=[Collections.Generic.Dictionary[string,string]]::new([StringComparer]::OrdinalIgnoreCase)
        $entries=[Collections.Generic.Dictionary[string,IO.Compression.ZipArchiveEntry]]::new([StringComparer]::OrdinalIgnoreCase)
        $size=0L
        foreach($entry in $zip.Entries){
            if($entries.Count -ge 10000 -or -not(Is-PayloadPath $entry.FullName)){throw '压缩包内包含不受支持的文件。'}
            $entries.Add($entry.FullName,$entry)
            $size+=$entry.Length
            if($size -gt 2500MB){throw '安装包解压大小超出限制。'}
        }
        if(-not $entries.ContainsKey('MANIFEST.json') -or $entries['MANIFEST.json'].Length -gt 4MB){throw '安装包缺少有效清单。'}
        $reader=[IO.StreamReader]::new($entries['MANIFEST.json'].Open(),[Text.Encoding]::UTF8)
        try{$next=$reader.ReadToEnd()|ConvertFrom-Json}finally{$reader.Dispose()}
        if($next.kind -cne 'AICT_INTEGRATED_BETA_V1' -or $next.distribution -cne 'FULL_FIRST_INSTALL' -or $next.version -cne $Tag.Substring(1) -or $next.architecture -cne $runtime -or $next.vmware_only -or $next.includes_user_data){throw '安装包类型、版本或架构不匹配。'}
        foreach($file in $next.files.PSObject.Properties){
            if(-not(Is-PayloadPath $file.Name) -or $file.Name -in @('MANIFEST.json','SHA256SUMS.txt') -or $file.Value -cnotmatch '^[a-f0-9]{64}$' -or -not $entries.ContainsKey($file.Name)){throw '安装清单中的文件记录无效。'}
            $expected.Add($file.Name,$file.Value)
        }
        if($entries.Count -ne $expected.Count+2 -or -not $entries.ContainsKey('SHA256SUMS.txt')){throw '压缩包与安装清单不一致。'}
        foreach($required in @('Service/Aict.Beta.Service.exe','Agent/Aict.Beta.Agent.exe','Viewer/Aict.Beta.Viewer.exe','App/Aict.Beta.Desktop.exe','Extension/manifest.json','scripts/Install-Beta.ps1','scripts/Update-Release.ps1')){
            if(-not $expected.ContainsKey($required)){throw "安装包缺少 $required"}
        }
        foreach($entry in $entries.Values){
            $path=Resolve-Payload $staging $entry.FullName -CreateParents
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry,$path,$false)
            Set-Owner $path
            if($expected.ContainsKey($entry.FullName) -and (Hash $path) -cne $expected[$entry.FullName]){throw "文件校验失败 $($entry.FullName)"}
        }
    } finally {$zip.Dispose()}
    Remove-Item -LiteralPath $archive -Force

    $nameOfService='AICT-Beta-'+$runId
    $nameOfAgent='AICT-Beta-Agent-'+$runId
    $agentExe=Join-Path $root 'Agent\Aict.Beta.Agent.exe'
    $service=Get-CimInstance Win32_Service -Filter "Name='$nameOfService'"
    $expectedService='"'+(Join-Path $root 'Service\Aict.Beta.Service.exe')+'" --vm-beta'
    if($null -eq $service -or $service.PathName -ine $expectedService -or $service.State -ne 'Running'){throw '已安装服务状态异常，暂未更新。'}
    $agent=Get-ScheduledTask -TaskName $nameOfAgent
    if(@($agent.Actions).Count -ne 1 -or $agent.Actions[0].Execute -ine $agentExe -or $agent.Actions[0].Arguments -cne '--session-agent' -or $agent.State -eq 'Disabled'){throw '已安装采集组件状态异常，暂未更新。'}
    $hostPath=Join-Path $root 'native-host.json'
    Assert-Protected $hostPath
    $native=Read-Json $hostPath
    if($native.name -cne 'com.aict.beta' -or $native.path -ine $agentExe){throw '浏览器保护桥接配置已变化，暂未更新。'}
    $metadata=@('SHA256SUMS.txt','MANIFEST.json')
    $newFiles=@($expected.Keys)+$metadata
    $oldFiles=@($current.files.PSObject.Properties.Name)+$metadata
    $plan=@(($oldFiles+$newFiles)|Where-Object {$_ -notin $metadata}|Sort-Object -Unique)+$metadata
    foreach($file in $plan){
        $from=Resolve-Payload $root $file
        if(Test-Path -LiteralPath $from){Copy-Product $from (Resolve-Payload $backup $file -CreateParents)}
    }
    Copy-Product $hostPath (Join-Path $backup 'native-host.json')
    foreach($process in @(Get-CimInstance Win32_Process -Filter "Name='Aict.Beta.Desktop.exe'")){
        if($process.ExecutablePath -ieq $desktop){throw '请关闭专注计划窗口后重试。'}
    }
    $stopped=$true
    Stop-Service -Name $nameOfService
    (Get-Service -Name $nameOfService).WaitForStatus('Stopped',[TimeSpan]::FromSeconds(45))
    $hostPaused=$true
    $native.path=Join-Path $updates ([Guid]::NewGuid().ToString('N')+'.exe')
    [IO.File]::WriteAllText($hostPath,($native|ConvertTo-Json -Depth 8),[Text.UTF8Encoding]::new($false))
    $agentPaused=$true
    $null=Disable-ScheduledTask -TaskName $nameOfAgent
    Stop-ScheduledTask -TaskName $nameOfAgent
    Stop-Owned 'Aict.Beta.Agent' $agentExe
    Stop-Owned 'Aict.Beta.Viewer' (Join-Path $root 'Viewer\Aict.Beta.Viewer.exe')

    foreach($file in $plan){
        $to=Resolve-Payload $root $file -CreateParents
        $from=Resolve-Payload $staging $file
        $changed.Add($file)
        if(Test-Path -LiteralPath $from){
            Copy-Product $from $to
            if((Hash $to) -cne (Hash $from)){throw "安装后回读校验失败 $file"}
        }elseif(Test-Path -LiteralPath $to){Remove-Item -LiteralPath $to -Force}
    }
    Copy-Product (Join-Path $backup 'native-host.json') $hostPath
    $hostPaused=$false
    $null=Enable-ScheduledTask -TaskName $nameOfAgent
    $deploymentUtc=[DateTime]::UtcNow
    $started=$true
    Start-Service -Name $nameOfService
    Start-ScheduledTask -TaskName $nameOfAgent
    $statusPath=Join-Path $root 'state\status.json'
    $watch=[Diagnostics.Stopwatch]::StartNew()
    while($watch.Elapsed.TotalSeconds -lt 75){
        if((Test-Path -LiteralPath $statusPath) -and (Get-Item -LiteralPath $statusPath).LastWriteTimeUtc -ge $deploymentUtc){
            try {
                $status=(Read-Json $statusPath).status
                if($status.storageHealthy -and $status.telemetryConnected -and $status.execution.confirmed){$exitCode=0;break}
            }catch{}
        }
        Start-Sleep -Milliseconds 500
    }
    if($exitCode -ne 0){throw '程序已替换，后台没有在预期时间内通过健康检查。'}
    $message="已更新至 $Tag。"
} catch {
    $message=$_.Exception.Message
    if(-not $started){
        try {
            if($hostPaused){Copy-Product (Join-Path $backup 'native-host.json') $hostPath}
            foreach($file in $changed){
                $old=Resolve-Payload $backup $file
                $to=Resolve-Payload $root $file -CreateParents
                if(Test-Path -LiteralPath $old){Copy-Product $old $to}
                elseif(Test-Path -LiteralPath $to){Remove-Item -LiteralPath $to -Force}
            }
            if($stopped){Start-Service -Name $nameOfService}
            if($agentPaused){$null=Enable-ScheduledTask -TaskName $nameOfAgent;Start-ScheduledTask -TaskName $nameOfAgent}
        }catch{$message+=" 恢复旧版本时失败。"+$_.Exception.Message}
    } else {$message+=" 原程序备份在 $backup。"}
} finally {
    if($authorized){
        try{
            [IO.File]::WriteAllText($result,(@{tag=$Tag;completed=($exitCode -eq 0);message=$message}|ConvertTo-Json),[Text.UTF8Encoding]::new($false))
            Set-Owner $result
        }catch{}
    }
    if($locked){$mutex.ReleaseMutex()}
    if($null -ne $mutex){$mutex.Dispose()}
}
exit $exitCode
