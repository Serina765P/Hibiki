<#
.SYNOPSIS
    一键允许 LAN-Speaker 通过 Windows Defender 防火墙（支持重复运行与一键删除）。

.DESCRIPTION
    本脚本为 LAN-Speaker 的 Windows 11 发送端（LAN-Speaker.exe）配置 Windows Defender 防火墙规则：
      * 端口规则（入站 + 出站，共 6 条）：TCP 47821（控制通道）、UDP 47820（设备发现）、UDP 47822（音频通道）；
      * 程序规则（入站 + 出站，共 2 条）：为检测到的 LAN-Speaker.exe 放行全部协议流量，
        用于覆盖音乐模式 NACK 重传所需的临时 UDP 源端口回传（PC 的音频 UDP 套接字绑定临时端口）。

    默认只对「专用 (Private)」和「域 (Domain)」网络配置文件生效，不会修改「公用 (Public)」网络。
    脚本可以安全地重复运行：每次都会先删除同名旧规则再重新创建，最终结果保持一致；
    只管理名称完全等于本脚本规则名的防火墙规则，不会关闭防火墙，也不会改动其他任何规则。
    若当前不是管理员，脚本会通过 UAC 自提升（Start-Process -Verb RunAs）后在新的管理员窗口中继续执行。

.PARAMETER Profile
    规则适用的网络配置文件。可选值：Private、Domain、Public、Any（不区分大小写，可用逗号或空格分隔多个）。
    默认值：Private, Domain（适用于家庭/办公可信局域网）。
    示例：-Profile Private；-Profile Private,Domain,Public；-Profile Any。

.PARAMETER ExePath
    可选。LAN-Speaker.exe 的完整路径（也支持相对当前目录的相对路径）。
    省略时脚本会自动在以下位置查找最近修改的 LAN-Speaker.exe：
      脚本所在目录、仓库根目录、pc-sender/publish/win-x64、pc-sender 常见 bin 输出目录、
      当前目录、用户「下载 (Downloads)」目录（含最多 3 层子目录）以及桌面。

.PARAMETER Remove
    删除本脚本创建的全部规则（端口规则 + 程序规则），不创建任何新规则。

.PARAMETER PauseOnExit
    内部使用：脚本自提升（或由父进程传入）时，在结束前等待用户按回车，便于查看输出。
    直接以管理员身份在终端中运行时无需此参数。

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\scripts\allow-firewall.ps1
    以默认配置（Private, Domain）添加规则；非管理员会自动请求 UAC 提权。

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\scripts\allow-firewall.ps1 -ExePath "D:\Tools\LAN-Speaker\LAN-Speaker.exe"
    显式指定 LAN-Speaker.exe 路径并添加程序规则。

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\scripts\allow-firewall.ps1 -Profile Private,Public
    允许在「专用」和「公用」网络配置文件上放行（仅建议在完全可信的网络中使用）。

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\scripts\allow-firewall.ps1 -Remove
    删除由本脚本创建的全部 LAN-Speaker 防火墙规则。

.NOTES
    运行环境：Windows 11（Windows 10 亦可），Windows PowerShell 5.1 或 PowerShell 7+，需要管理员权限。
    依赖系统自带的 NetSecurity 模块（Get-NetFirewallRule / New-NetFirewallRule / Remove-NetFirewallRule）。
    LAN-Speaker 协议为局域网明文传输，不含认证与加密，请仅在可信局域网中使用；本脚本不会关闭防火墙。
#>
#Requires -Version 5.1
[CmdletBinding()]
param(
    [string[]]$Profile = @('Private', 'Domain'),
    [string]$ExePath,
    [switch]$Remove,
    [switch]$PauseOnExit
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:ScriptDirectory = $PSScriptRoot
$script:ScriptFilePath = $PSCommandPath
$script:ExePathProvided = $PSBoundParameters.ContainsKey('ExePath')

# ============================================================================
# 常量与规则定义
# ============================================================================
$script:LanSpeakerRuleGroup = 'LAN-Speaker'
$script:ProgramInboundRuleName = 'LAN-Speaker - Program Inbound (LAN-Speaker.exe)'
$script:ProgramOutboundRuleName = 'LAN-Speaker - Program Outbound (LAN-Speaker.exe)'

$script:PortRuleDefinitions = @(
    [pscustomobject]@{
        DisplayName = 'LAN-Speaker - TCP 47821 Inbound'
        Direction   = 'Inbound'
        Protocol    = 'TCP'
        PortSide    = 'LocalPort'
        Port        = 47821
        Description = 'LAN-Speaker 控制通道：允许入站 TCP 47821（NDJSON 控制信令）'
    },
    [pscustomobject]@{
        DisplayName = 'LAN-Speaker - UDP 47820 Inbound'
        Direction   = 'Inbound'
        Protocol    = 'UDP'
        PortSide    = 'LocalPort'
        Port        = 47820
        Description = 'LAN-Speaker 设备发现：允许入站 UDP 47820'
    },
    [pscustomobject]@{
        DisplayName = 'LAN-Speaker - UDP 47822 Inbound'
        Direction   = 'Inbound'
        Protocol    = 'UDP'
        PortSide    = 'LocalPort'
        Port        = 47822
        Description = 'LAN-Speaker 音频通道：允许入站 UDP 47822'
    },
    [pscustomobject]@{
        DisplayName = 'LAN-Speaker - TCP 47821 Outbound'
        Direction   = 'Outbound'
        Protocol    = 'TCP'
        PortSide    = 'RemotePort'
        Port        = 47821
        Description = 'LAN-Speaker 控制通道：允许出站 TCP 47821（连接 Android 接收端）'
    },
    [pscustomobject]@{
        DisplayName = 'LAN-Speaker - UDP 47820 Outbound'
        Direction   = 'Outbound'
        Protocol    = 'UDP'
        PortSide    = 'RemotePort'
        Port        = 47820
        Description = 'LAN-Speaker 设备发现：允许出站 UDP 47820（发送广播发现请求）'
    },
    [pscustomobject]@{
        DisplayName = 'LAN-Speaker - UDP 47822 Outbound'
        Direction   = 'Outbound'
        Protocol    = 'UDP'
        PortSide    = 'RemotePort'
        Port        = 47822
        Description = 'LAN-Speaker 音频通道：允许出站 UDP 47822（发送 PCM 音频与 NACK 重传）'
    }
)

# 本脚本管理的全部规则显示名（删除 / 幂等清理时使用，顺序固定）
$script:AllRuleDisplayNames = @(
    'LAN-Speaker - TCP 47821 Inbound',
    'LAN-Speaker - UDP 47820 Inbound',
    'LAN-Speaker - UDP 47822 Inbound',
    'LAN-Speaker - TCP 47821 Outbound',
    'LAN-Speaker - UDP 47820 Outbound',
    'LAN-Speaker - UDP 47822 Outbound',
    $script:ProgramInboundRuleName,
    $script:ProgramOutboundRuleName
)

# ============================================================================
# 输出辅助函数
# ============================================================================
function Write-Section {
    param([string]$Text)
    Write-Host ''
    Write-Host '============================================================' -ForegroundColor DarkCyan
    Write-Host " $Text" -ForegroundColor Cyan
    Write-Host '============================================================' -ForegroundColor DarkCyan
}

function Write-Info {
    param([string]$Message)
    Write-Host "[信息] $Message" -ForegroundColor Gray
}

function Write-Ok {
    param([string]$Message)
    Write-Host "[成功] $Message" -ForegroundColor Green
}

function Write-Warn {
    param([string]$Message)
    Write-Host "[提示] $Message" -ForegroundColor Yellow
}

function Write-Err {
    param([string]$Message)
    Write-Host "[错误] $Message" -ForegroundColor Red
}

function Get-DirectionText {
    param([string]$Direction)
    if ($Direction -ieq 'Outbound') { return '出站' }
    return '入站'
}

# ============================================================================
# 权限与参数处理
# ============================================================================
function Test-IsAdministrator {
    try {
        $identity = [System.Security.Principal.WindowsIdentity]::GetCurrent()
        $principal = New-Object System.Security.Principal.WindowsPrincipal($identity)
        return $principal.IsInRole([System.Security.Principal.WindowsBuiltInRole]::Administrator)
    } catch {
        return $false
    }
}

function Get-NormalizedProfiles {
    param([string[]]$InputProfile)

    $canonical = @{
        'private' = 'Private'
        'domain'  = 'Domain'
        'public'  = 'Public'
        'any'     = 'Any'
    }

    if ($null -eq $InputProfile -or @($InputProfile).Count -eq 0) {
        throw '未指定网络配置文件（-Profile）。默认应为 Private, Domain；请检查调用方式。'
    }

    $ordered = @()
    foreach ($entry in $InputProfile) {
        if ($null -eq $entry) { continue }
        foreach ($rawToken in ([string]$entry -split '[,;\s]+')) {
            $token = $rawToken.Trim()
            if ($token.Length -eq 0) { continue }
            $key = $token.ToLowerInvariant()
            if (-not $canonical.ContainsKey($key)) {
                throw "无效的网络配置文件「$token」。可选值：Private、Domain、Public、Any（可用逗号分隔多个）。"
            }
            $value = $canonical[$key]
            if ($ordered -notcontains $value) {
                $ordered += $value
            }
        }
    }

    if ($ordered.Count -eq 0) {
        throw '至少需要指定一个网络配置文件（-Profile），可选值：Private、Domain、Public、Any。'
    }
    if ($ordered -contains 'Any') {
        if ($ordered.Count -gt 1) {
            throw '「Any」不能与其他网络配置文件同时使用；请只写 -Profile Any，或分别指定 Private、Domain、Public。'
        }
        return @('Any')
    }
    return $ordered
}

function Get-ProfileDisplayText {
    param([string[]]$Profiles)
    if ($Profiles -contains 'Any') {
        return 'Any（域、专用、公用全部网络配置文件）'
    }
    return ($Profiles -join ', ')
}

function Resolve-ExplicitExecutable {
    param([string]$Path)

    if ([string]::IsNullOrWhiteSpace($Path)) {
        throw '指定的 -ExePath 为空。请提供 LAN-Speaker.exe 的完整路径，或省略 -ExePath 让脚本自动查找。'
    }

    $resolvedPath = $null
    try {
        $resolvedPath = (Resolve-Path -LiteralPath $Path -ErrorAction Stop).ProviderPath
    } catch {
        throw "找不到 -ExePath 指定的文件：$Path"
    }
    if (-not (Test-Path -LiteralPath $resolvedPath -PathType Leaf)) {
        throw "-ExePath 不是有效的文件：$Path"
    }
    if ([System.IO.Path]::GetExtension($resolvedPath) -ine '.exe') {
        throw "-ExePath 必须指向 .exe 可执行文件：$resolvedPath"
    }
    return $resolvedPath
}

function ConvertTo-ArgumentToken {
    param([string]$Value)
    if ($null -eq $Value) { return '""' }
    if ($Value -match '[\s"]') {
        return '"' + ($Value -replace '"', '\"') + '"'
    }
    return $Value
}

# ============================================================================
# 自动定位 LAN-Speaker.exe
# ============================================================================
function Find-LanSpeakerExecutable {
    param([string]$ScriptDirectory)

    $candidateList = @()

    # 1) 脚本所在目录（scripts/）与仓库常见输出位置
    if (-not [string]::IsNullOrWhiteSpace($ScriptDirectory)) {
        $candidateList += (Join-Path $ScriptDirectory 'LAN-Speaker.exe')
        $repoRoot = Split-Path -Parent $ScriptDirectory
        if (-not [string]::IsNullOrWhiteSpace($repoRoot)) {
            $candidateList += (Join-Path $repoRoot 'LAN-Speaker.exe')
            $candidateList += (Join-Path $repoRoot 'pc-sender\publish\win-x64\LAN-Speaker.exe')
            $candidateList += (Join-Path $repoRoot 'pc-sender\LAN-Speaker\bin\Release\net8.0-windows\LAN-Speaker.exe')
            $candidateList += (Join-Path $repoRoot 'pc-sender\LAN-Speaker\bin\Release\net8.0-windows\win-x64\LAN-Speaker.exe')
            $candidateList += (Join-Path $repoRoot 'pc-sender\LAN-Speaker\bin\Release\net8.0-windows\win-x64\publish\LAN-Speaker.exe')
            $candidateList += (Join-Path $repoRoot 'pc-sender\LAN-Speaker\bin\Debug\net8.0-windows\LAN-Speaker.exe')
        }
    }

    # 2) 当前工作目录
    try {
        $currentDirectory = (Get-Location).Path
        if (-not [string]::IsNullOrWhiteSpace($currentDirectory)) {
            $candidateList += (Join-Path $currentDirectory 'LAN-Speaker.exe')
            $candidateList += (Join-Path $currentDirectory 'publish\win-x64\LAN-Speaker.exe')
            $candidateList += (Join-Path $currentDirectory 'pc-sender\publish\win-x64\LAN-Speaker.exe')
        }
    } catch {
        # 当前目录不可用时忽略
    }

    # 3) 用户下载目录（Actions 产物解压后的常见位置）与桌面
    try {
        $userProfile = [Environment]::GetFolderPath([Environment+SpecialFolder]::UserProfile)
        if (-not [string]::IsNullOrWhiteSpace($userProfile)) {
            foreach ($folderName in @('Downloads', 'Desktop')) {
                $folder = Join-Path $userProfile $folderName
                if (-not (Test-Path -LiteralPath $folder -PathType Container)) { continue }
                $candidateList += (Join-Path $folder 'LAN-Speaker.exe')
                $candidateList += (Join-Path $folder 'LAN-Speaker-win-x64\LAN-Speaker.exe')
                $candidateList += (Join-Path $folder 'LAN-Speaker-win-x64 (1)\LAN-Speaker.exe')
            }

            $downloads = Join-Path $userProfile 'Downloads'
            if (Test-Path -LiteralPath $downloads -PathType Container) {
                try {
                    $searchResults = @(Get-ChildItem -LiteralPath $downloads -Filter 'LAN-Speaker.exe' -File -Recurse -Depth 3 -ErrorAction SilentlyContinue)
                    foreach ($item in $searchResults) {
                        $candidateList += $item.FullName
                    }
                } catch {
                    # 下载目录中部分子目录无访问权限时忽略
                }
            }
        }
    } catch {
        # 无法读取用户目录时忽略
    }

    # 去重、确认文件存在且文件名确实为 LAN-Speaker.exe
    $seen = @{}
    $found = @()
    foreach ($candidate in $candidateList) {
        if ([string]::IsNullOrWhiteSpace($candidate)) { continue }
        $key = $candidate.ToLowerInvariant()
        if ($seen.ContainsKey($key)) { continue }
        $seen[$key] = $true
        try {
            if (-not (Test-Path -LiteralPath $candidate -PathType Leaf)) { continue }
            $file = Get-Item -LiteralPath $candidate -ErrorAction Stop
            if ($file.Name -ieq 'LAN-Speaker.exe') {
                $found += $file
            }
        } catch {
            # 单个候选路径不可访问时忽略
        }
    }
    return $found
}

function Resolve-TargetExecutable {
    param(
        [string]$ScriptDirectory,
        [string]$ExplicitPath
    )

    if (-not [string]::IsNullOrWhiteSpace($ExplicitPath)) {
        return [pscustomobject]@{
            Path       = $ExplicitPath
            Source     = 'explicit'
            Candidates = @($ExplicitPath)
        }
    }

    $found = @(Find-LanSpeakerExecutable -ScriptDirectory $ScriptDirectory)
    if ($found.Count -eq 0) {
        return [pscustomobject]@{
            Path       = $null
            Source     = 'none'
            Candidates = @()
        }
    }

    # 存在多个候选时选择最近修改的一个（通常是刚下载或刚构建的版本）
    $sorted = @($found | Sort-Object -Property LastWriteTimeUtc -Descending)
    $selected = $sorted[0]
    return [pscustomobject]@{
        Path       = $selected.FullName
        Source     = 'auto'
        Candidates = @($sorted | ForEach-Object { $_.FullName })
    }
}

# ============================================================================
# 防火墙规则操作
# ============================================================================
function Remove-LanSpeakerRules {
    param([string[]]$DisplayNames)

    $removedRules = @()
    foreach ($displayName in $DisplayNames) {
        $pattern = [System.Management.Automation.WildcardPattern]::Escape($displayName)
        $existingRules = @(Get-NetFirewallRule -PolicyStore PersistentStore -DisplayName $pattern -ErrorAction SilentlyContinue)
        foreach ($rule in $existingRules) {
            Remove-NetFirewallRule -Name $rule.Name -PolicyStore PersistentStore -Confirm:$false -ErrorAction Stop
            $removedRules += $rule.DisplayName
        }
    }
    return $removedRules
}

function New-LanSpeakerRules {
    param(
        [string[]]$Profiles,
        [string]$ExecutablePath
    )

    $profileArgument = @($Profiles)
    $createdRuleNames = @()
    $createdPortCount = 0
    $createdProgramCount = 0

    try {
        Write-Host ''
        Write-Host '端口规则（固定端口，入站 + 出站）：' -ForegroundColor Cyan
        $totalPortRules = @($script:PortRuleDefinitions).Count
        $index = 0
        foreach ($definition in $script:PortRuleDefinitions) {
            $index++
            $parameters = @{
                DisplayName = $definition.DisplayName
                Direction   = $definition.Direction
                Action      = 'Allow'
                Protocol    = $definition.Protocol
                Profile     = $profileArgument
                Enabled     = 'True'
                Group       = $script:LanSpeakerRuleGroup
                Description = $definition.Description
                Confirm     = $false
                ErrorAction = 'Stop'
            }
            $parameters[$definition.PortSide] = [string]$definition.Port
            try {
                $null = New-NetFirewallRule @parameters
            } catch {
                throw "创建端口规则「$($definition.DisplayName)」失败：$($_.Exception.Message)"
            }
            $createdRuleNames += $definition.DisplayName
            $createdPortCount++
            $portLabel = if ($definition.PortSide -eq 'LocalPort') { '本地端口' } else { '远程端口' }
            Write-Host ("  [{0}/{1}] 已创建：{2}（{3}，{4}，{5} {6}）" -f $index, $totalPortRules, $definition.DisplayName, (Get-DirectionText -Direction $definition.Direction), $definition.Protocol, $portLabel, $definition.Port) -ForegroundColor Green
        }

        if (-not [string]::IsNullOrWhiteSpace($ExecutablePath)) {
            Write-Host ''
            Write-Host '程序规则（放行 LAN-Speaker.exe 的全部协议流量，覆盖 NACK 回传使用的临时 UDP 端口）：' -ForegroundColor Cyan
            $programDefinitions = @(
                [pscustomobject]@{
                    DisplayName = $script:ProgramInboundRuleName
                    Direction   = 'Inbound'
                    Description = 'LAN-Speaker 程序入站放行：允许局域网内主机向 LAN-Speaker.exe 回传数据（含音乐模式 NACK 与临时 UDP 端口）'
                },
                [pscustomobject]@{
                    DisplayName = $script:ProgramOutboundRuleName
                    Direction   = 'Outbound'
                    Description = 'LAN-Speaker 程序出站放行：允许 LAN-Speaker.exe 发起发现、控制、音频与 NACK 重传流量'
                }
            )
            $programIndex = 0
            foreach ($programDefinition in $programDefinitions) {
                $programIndex++
                $parameters = @{
                    DisplayName = $programDefinition.DisplayName
                    Direction   = $programDefinition.Direction
                    Action      = 'Allow'
                    Protocol    = 'Any'
                    Program     = $ExecutablePath
                    Profile     = $profileArgument
                    Enabled     = 'True'
                    Group       = $script:LanSpeakerRuleGroup
                    Description = $programDefinition.Description
                    Confirm     = $false
                    ErrorAction = 'Stop'
                }
                try {
                    $null = New-NetFirewallRule @parameters
                } catch {
                    throw "创建程序规则「$($programDefinition.DisplayName)」失败：$($_.Exception.Message)"
                }
                $createdRuleNames += $programDefinition.DisplayName
                $createdProgramCount++
                Write-Host ("  [{0}/2] 已创建：{1}（{2}，程序：{3}）" -f $programIndex, $programDefinition.DisplayName, (Get-DirectionText -Direction $programDefinition.Direction), $ExecutablePath) -ForegroundColor Green
            }
        }
    } catch {
        $failureMessage = $_.Exception.Message
        if ($createdRuleNames.Count -gt 0) {
            Write-Host ''
            Write-Warn "创建规则失败，正在回滚本次已创建的 $($createdRuleNames.Count) 条规则..."
            foreach ($name in $createdRuleNames) {
                try {
                    $pattern = [System.Management.Automation.WildcardPattern]::Escape($name)
                    $staleRules = @(Get-NetFirewallRule -PolicyStore PersistentStore -DisplayName $pattern -ErrorAction SilentlyContinue)
                    foreach ($staleRule in $staleRules) {
                        Remove-NetFirewallRule -Name $staleRule.Name -PolicyStore PersistentStore -Confirm:$false -ErrorAction SilentlyContinue
                    }
                } catch {
                    # 回滚时的单条失败不覆盖原始错误
                }
            }
        }
        throw $failureMessage
    }

    return [pscustomobject]@{
        PortCount    = $createdPortCount
        ProgramCount = $createdProgramCount
        TotalCount   = $createdPortCount + $createdProgramCount
        ExePath      = $ExecutablePath
    }
}

# ============================================================================
# 自提升（非管理员时通过 UAC 以管理员身份重新运行本脚本）
# ============================================================================
function Start-ElevatedSelf {
    param(
        [string[]]$Profiles,
        [string]$ResolvedExePath,
        [bool]$RemoveRules
    )

    $scriptPath = $script:ScriptFilePath
    if ([string]::IsNullOrWhiteSpace($scriptPath)) {
        Write-Err '无法确定当前脚本路径，无法自动请求管理员权限。请以管理员身份打开 PowerShell 后直接运行本脚本。'
        return 1
    }

    $elevationExe = $null
    try {
        if (-not [string]::IsNullOrWhiteSpace($env:SystemRoot)) {
            $candidateHost = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
            if (Test-Path -LiteralPath $candidateHost -PathType Leaf) {
                $elevationExe = $candidateHost
            }
        }
    } catch {
        $elevationExe = $null
    }
    if ($null -eq $elevationExe) {
        try {
            $elevationExe = (Get-Process -Id $PID).Path
        } catch {
            $elevationExe = 'powershell.exe'
        }
    }

    $argumentTokens = @(
        '-NoProfile',
        '-ExecutionPolicy', 'Bypass',
        '-File', (ConvertTo-ArgumentToken -Value $scriptPath),
        '-Profile', (ConvertTo-ArgumentToken -Value ($Profiles -join ','))
    )
    if ($RemoveRules) {
        $argumentTokens += '-Remove'
    }
    if (-not [string]::IsNullOrWhiteSpace($ResolvedExePath)) {
        $argumentTokens += @('-ExePath', (ConvertTo-ArgumentToken -Value $ResolvedExePath))
    }
    $argumentTokens += '-PauseOnExit'
    $argumentLine = $argumentTokens -join ' '

    $workingDirectory = $null
    try {
        $workingDirectory = (Get-Location).Path
    } catch {
        $workingDirectory = $null
    }

    Write-Host ''
    Write-Host '当前不是管理员身份，正在请求管理员权限（请在弹出的 UAC 窗口中选择「是」）...' -ForegroundColor Yellow

    $process = $null
    try {
        $startParameters = @{
            FilePath     = $elevationExe
            Verb         = 'RunAs'
            ArgumentList = $argumentLine
            PassThru     = $true
            ErrorAction  = 'Stop'
        }
        if (-not [string]::IsNullOrWhiteSpace($workingDirectory)) {
            $startParameters['WorkingDirectory'] = $workingDirectory
        }
        $process = Start-Process @startParameters
    } catch {
        Write-Host ''
        Write-Err '未获得管理员权限，未对防火墙规则做任何修改。'
        Write-Host "        原因：$($_.Exception.Message)" -ForegroundColor DarkGray
        Write-Host '        请确认在 UAC 提示中选择了「是」，或以管理员身份重新运行本脚本。' -ForegroundColor Yellow
        return 1
    }

    if ($null -eq $process) {
        Write-Host ''
        Write-Warn '已请求管理员权限，但无法跟踪管理员窗口的退出状态。请在管理员窗口中查看执行结果。'
        return 0
    }

    try {
        $process.WaitForExit()
    } catch {
        Write-Host ''
        Write-Warn "无法等待管理员窗口结束：$($_.Exception.Message)。请在管理员窗口中查看执行结果。"
        return 0
    }

    $exitCode = 0
    $hasExitCode = $true
    try {
        $exitCode = [int]$process.ExitCode
    } catch {
        $hasExitCode = $false
    }

    Write-Host ''
    if ($hasExitCode -and $exitCode -eq 0) {
        Write-Ok '管理员窗口中的防火墙配置已成功完成。'
    } elseif ($hasExitCode -and ($exitCode -eq 1 -or $exitCode -eq 2)) {
        Write-Err "管理员窗口中的防火墙配置未成功完成（退出码 $exitCode），请查看管理员窗口中的错误信息。"
    } else {
        Write-Warn "管理员窗口已结束（退出码 $exitCode），请以管理员窗口中的输出为准。"
    }
    return $exitCode
}

# ============================================================================
# 主流程
# ============================================================================
function Invoke-LanSpeakerFirewallSetup {
    param(
        [string[]]$ProfileInput,
        [string]$ExePathInput,
        [bool]$ExePathProvided,
        [bool]$RemoveRules
    )

    # --- 1. 参数校验（在请求 UAC 之前完成，避免无效提权） ---
    try {
        $profiles = @(Get-NormalizedProfiles -InputProfile $ProfileInput)
    } catch {
        Write-Host ''
        Write-Err $_.Exception.Message
        Write-Host '        用法示例：powershell -ExecutionPolicy Bypass -File .\scripts\allow-firewall.ps1 -Profile Private,Domain' -ForegroundColor DarkGray
        return 2
    }

    $explicitExe = $null
    if ($ExePathProvided) {
        try {
            $explicitExe = Resolve-ExplicitExecutable -Path $ExePathInput
        } catch {
            Write-Host ''
            Write-Err $_.Exception.Message
            Write-Host '        省略 -ExePath 时脚本会自动查找 LAN-Speaker.exe；也可以提供 LAN-Speaker.exe 的完整路径。' -ForegroundColor DarkGray
            return 2
        }
    }

    # --- 2. 管理员检查：非管理员则通过 UAC 自提升 ---
    if (-not (Test-IsAdministrator)) {
        return (Start-ElevatedSelf -Profiles $profiles -ResolvedExePath $explicitExe -RemoveRules $RemoveRules)
    }

    Write-Section -Text 'LAN-Speaker 防火墙一键配置'
    Write-Info "网络配置文件：$(Get-ProfileDisplayText -Profiles $profiles)"
    Write-Info "规则分组：$($script:LanSpeakerRuleGroup)"

    # --- 3. 运行环境检查 ---
    foreach ($commandName in @('Get-NetFirewallRule', 'New-NetFirewallRule', 'Remove-NetFirewallRule')) {
        if (-not (Get-Command -Name $commandName -ErrorAction SilentlyContinue)) {
            Write-Err "当前 PowerShell 缺少 $commandName 命令（NetSecurity 模块）。请在 Windows 11 自带的 Windows PowerShell 5.1 中运行本脚本。"
            return 1
        }
    }

    $firewallService = Get-Service -Name 'MpsSvc' -ErrorAction SilentlyContinue
    if ($null -eq $firewallService) {
        Write-Err '未找到 Windows Defender 防火墙服务（MpsSvc），无法配置防火墙规则。'
        return 1
    }
    if ($firewallService.Status -ne 'Running') {
        Write-Err "Windows Defender 防火墙服务（MpsSvc）当前未运行（状态：$($firewallService.Status)），规则不会生效。请先在「Windows 安全中心 > 防火墙和网络保护」中启用防火墙，然后重新运行本脚本。"
        return 1
    }

    # --- 4. 删除模式 ---
    if ($RemoveRules) {
        Write-Host ''
        Write-Host '正在删除由本脚本创建的 LAN-Speaker 防火墙规则...' -ForegroundColor Cyan
        try {
            $removedRules = @(Remove-LanSpeakerRules -DisplayNames $script:AllRuleDisplayNames)
        } catch {
            Write-Err "删除规则失败：$($_.Exception.Message)"
            Write-Host '        请确认当前窗口以管理员身份运行，并检查 Windows Defender 防火墙服务是否正常。' -ForegroundColor DarkGray
            return 1
        }
        if ($removedRules.Count -eq 0) {
            Write-Info '未发现由本脚本创建的 LAN-Speaker 防火墙规则，无需删除。'
            Write-Host ''
            Write-Ok '完成：未改动任何防火墙规则。'
        } else {
            foreach ($name in $removedRules) {
                Write-Host "  - 已删除：$name" -ForegroundColor Green
            }
            Write-Host ''
            Write-Ok "完成：已删除 $($removedRules.Count) 条 LAN-Speaker 防火墙规则，未改动其他任何规则。"
        }
        return 0
    }

    # --- 5. 定位 LAN-Speaker.exe ---
    Write-Host ''
    Write-Host '正在定位 LAN-Speaker.exe...' -ForegroundColor Cyan
    $target = Resolve-TargetExecutable -ScriptDirectory $script:ScriptDirectory -ExplicitPath $explicitExe
    if ($null -eq $target.Path) {
        Write-Warn '未自动找到 LAN-Speaker.exe，本次只创建端口规则。'
        Write-Host '        程序级规则用于覆盖音乐模式 NACK 回传使用的临时 UDP 端口；建议先下载或构建 LAN-Speaker.exe，' -ForegroundColor Yellow
        Write-Host '        再重新运行本脚本，或使用 -ExePath 指定 LAN-Speaker.exe 的完整路径。' -ForegroundColor Yellow
    } elseif ($target.Source -eq 'explicit') {
        Write-Info "使用 -ExePath 指定的程序：$($target.Path)"
        $exeLeafName = Split-Path -Leaf $target.Path
        if ($exeLeafName -ine 'LAN-Speaker.exe') {
            Write-Warn "指定的文件名是「$exeLeafName」，并非 LAN-Speaker.exe；程序规则仍会按该文件放行。"
        }
    } else {
        Write-Info "已定位到 LAN-Speaker.exe：$($target.Path)"
        if (@($target.Candidates).Count -gt 1) {
            Write-Warn "检测到 $(@($target.Candidates).Count) 个 LAN-Speaker.exe，已选择最近修改的一个；如需指定其他位置，请使用 -ExePath。"
        }
    }

    # --- 6. 清理同名旧规则（幂等：先删后建） ---
    Write-Host ''
    Write-Host '正在清理同名旧规则（保证可重复运行）...' -ForegroundColor Cyan
    try {
        $removedExisting = @(Remove-LanSpeakerRules -DisplayNames $script:AllRuleDisplayNames)
    } catch {
        Write-Err "清理同名旧规则失败：$($_.Exception.Message)"
        Write-Host '        请确认当前窗口以管理员身份运行，并检查 Windows Defender 防火墙服务是否正常。' -ForegroundColor DarkGray
        return 1
    }
    if ($removedExisting.Count -eq 0) {
        Write-Info '未发现同名旧规则。'
    } else {
        Write-Info "已清理 $($removedExisting.Count) 条同名旧规则。"
    }

    # --- 7. 创建新规则 ---
    try {
        $summary = New-LanSpeakerRules -Profiles $profiles -ExecutablePath $target.Path
    } catch {
        Write-Host ''
        Write-Err $_.Exception.Message
        Write-Host '        本次新建的规则已尝试回滚；请修复问题后重新运行本脚本。' -ForegroundColor DarkGray
        return 1
    }

    # --- 8. 结果汇总 ---
    Write-Host ''
    Write-Host '------------------------------------------------------------' -ForegroundColor DarkGray
    Write-Ok "完成：共创建 $($summary.TotalCount) 条规则（端口规则 $($summary.PortCount) 条，程序规则 $($summary.ProgramCount) 条）。"
    Write-Host "        网络配置文件：$(Get-ProfileDisplayText -Profiles $profiles)" -ForegroundColor Gray
    Write-Host "        规则分组：$($script:LanSpeakerRuleGroup)（可在「高级安全 Windows Defender 防火墙」中查看）" -ForegroundColor Gray
    Write-Host '        提示：' -ForegroundColor Gray
    Write-Host '          - 如需删除本脚本创建的规则，请重新运行本脚本并加上 -Remove 参数。' -ForegroundColor Gray
    Write-Host '          - 若之后移动了 LAN-Speaker.exe，请重新运行本脚本以更新程序规则。' -ForegroundColor Gray
    Write-Host '          - 本脚本不会关闭防火墙，也不会修改其他任何防火墙规则。' -ForegroundColor Gray
    if ($summary.ProgramCount -eq 0) {
        Write-Warn '本次未创建程序级规则：请下载或构建 LAN-Speaker.exe 后重新运行本脚本，或使用 -ExePath 指定路径。'
    }
    return 0
}

# ============================================================================
# 脚本入口
# ============================================================================
$script:ExitCode = 1
try {
    $script:ExitCode = Invoke-LanSpeakerFirewallSetup -ProfileInput $Profile -ExePathInput $ExePath -ExePathProvided $script:ExePathProvided -RemoveRules ([bool]$Remove)
} catch {
    Write-Host ''
    Write-Err "执行失败：$($_.Exception.Message)"
    Write-Host '        请确认当前窗口以管理员身份运行、Windows Defender 防火墙服务正常后重试。' -ForegroundColor DarkGray
    $script:ExitCode = 1
}

if ($PauseOnExit) {
    Write-Host ''
    try {
        Read-Host '按 Enter 键关闭此窗口' | Out-Null
    } catch {
        # 非交互式宿主无法读取输入时直接结束
    }
}

exit $script:ExitCode
