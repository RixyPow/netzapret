# Переключатель Prod <-> Fork для разработчиков NetZapret с автооткатом и фоновым сторожем.
# Совместим со встроенным Windows PowerShell 5.1; MCP-мод необязателен.

[CmdletBinding()]
param(
    [ValidateSet('menu', 'status', 'check', 'fork', 'prod', 'watchdog', 'stop-watchdog', 'reset-config')]
    [string]$Target = 'menu',

    [ValidateSet('Release', 'Debug')]
    [string]$Configuration = 'Release',

    [ValidateSet('tray', 'window')]
    [string]$Mode = 'tray',

    [ValidateSet('wpf', 'avalonia')]
    [string]$Ui = 'wpf',

    [string]$ProdDir = '',
    [string]$ForkRoot = '',
    [string]$StateFile = '',
    [string]$InitialAction = '',
    [int]$WatchdogMinutes = -1,
    [int]$WatchPid = 0,
    [string]$OpId = '',
    [switch]$SaveProdDir,
    [switch]$NoBuild,
    [switch]$NoSyncConfig,
    [switch]$IncludeMods,
    [switch]$NoRollback,
    [switch]$Force,
    [switch]$DryRun,
    [switch]$Interactive
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Включаем UTF-8 только при перенаправленном выводе (pipe/IDE), чтобы в conhost не ломался шрифт окна.
try {
    if ([Console]::IsOutputRedirected) {
        [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
    }
}
catch {
}

. (Join-Path $PSScriptRoot 'nz-dev.core.ps1')

function Test-IsAdministrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Build-PowerShellArgList {
    param(
        [Parameter(Mandatory = $true)][string]$ScriptPath,
        [Parameter(Mandatory = $true)][hashtable]$ParamMap
    )
    $argParts = New-Object System.Collections.Generic.List[string]
    $argParts.Add('-NoProfile')
    $argParts.Add('-ExecutionPolicy')
    $argParts.Add('Bypass')
    $argParts.Add('-File')
    $argParts.Add('"' + $ScriptPath + '"')

    foreach ($kv in $ParamMap.GetEnumerator()) {
        $key = '-' + $kv.Key
        $val = $kv.Value
        if ($val -is [System.Management.Automation.SwitchParameter]) {
            if ($val.IsPresent) {
                $argParts.Add($key)
            }
        }
        elseif ($val -is [bool]) {
            if ($val) {
                $argParts.Add($key)
            }
        }
        else {
            $strVal = ([string]$val).TrimEnd('\').Replace('"', '\"')
            $argParts.Add($key)
            $argParts.Add('"' + $strVal + '"')
        }
    }
    return ($argParts -join ' ')
}

function Invoke-ElevatedAction {
    param(
        [Parameter(Mandatory = $true)][string]$ScriptPath,
        [Parameter(Mandatory = $true)][hashtable]$ParamMap,
        [switch]$Detached
    )
    $argLine = Build-PowerShellArgList -ScriptPath $ScriptPath -ParamMap $ParamMap
    Write-Host 'Запрос прав администратора (UAC)...' -ForegroundColor Yellow
    try {
        $cwd = (Get-Location).Path
        if ($Detached) {
            Start-Process -FilePath 'powershell.exe' -ArgumentList $argLine -WorkingDirectory $cwd -Verb RunAs | Out-Null
            return 0
        }
        $proc = Start-Process -FilePath 'powershell.exe' -ArgumentList $argLine -WorkingDirectory $cwd -Verb RunAs -Wait -PassThru
        if ($proc -and $null -ne $proc.ExitCode) {
            return [int]$proc.ExitCode
        }
        return 0
    }
    catch {
        Write-Warning ('Повышение прав отменено или не удалось: ' + $_.Exception.Message)
        return 2
    }
}

function Ensure-Elevated {
    param(
        [Parameter(Mandatory = $true)][string]$ScriptPath,
        [Parameter(Mandatory = $true)][hashtable]$BoundParams,
        [Parameter(Mandatory = $true)][string]$TargetValue
    )
    if (Test-IsAdministrator) {
        return
    }
    $map = @{}
    foreach ($kv in $BoundParams.GetEnumerator()) {
        $map[$kv.Key] = $kv.Value
    }
    if (-not $map.ContainsKey('Target')) {
        $map['Target'] = $TargetValue
    }
    $isInteractive = ($map.ContainsKey('Interactive') -and [bool]$map['Interactive'])
    $code = Invoke-ElevatedAction -ScriptPath $ScriptPath -ParamMap $map -Detached:$isInteractive
    exit $code
}

function Exit-WithInteractivePause {
    param(
        [int]$Code = 0,
        [switch]$IsInteractive
    )
    if ($IsInteractive) {
        if ($Code -ne 0) {
            Write-Host ''
            Write-Host ("[ОШИБКА] Выполнение завершено с кодом {0}." -f $Code) -ForegroundColor Red
            Read-Host 'Нажмите Enter для закрытия окна' | Out-Null
        }
        else {
            Start-Sleep -Seconds 3
        }
    }
    exit $Code
}

function Get-GitSummary {
    param([Parameter(Mandatory = $true)][string]$RepoPath)
    $branch = ''
    $commit = ''
    $porcelain = @()
    try {
        $branch = ((& git -C $RepoPath rev-parse --abbrev-ref HEAD 2>$null) -join '').Trim()
        $commit = ((& git -C $RepoPath rev-parse --short HEAD 2>$null) -join '').Trim()
        $porcelain = @(& git -C $RepoPath status --porcelain 2>$null | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    }
    catch {
    }
    return [pscustomobject]@{
        Branch    = $branch
        Commit    = $commit
        Porcelain = $porcelain
    }
}

function Get-ForkExePath {
    param(
        [Parameter(Mandatory = $true)][string]$ForkPath,
        [ValidateSet('wpf', 'avalonia')][string]$UiKind = 'wpf'
    )
    $exeName = if ($UiKind -eq 'avalonia') { 'NetZapret.App.exe' } else { 'NetZapret.exe' }
    return (Join-Path (Join-Path $ForkPath 'build') $exeName)
}

function Get-ForkUiOutDir {
    param(
        [Parameter(Mandatory = $true)][string]$ForkPath,
        [Parameter(Mandatory = $true)][string]$Config,
        [ValidateSet('wpf', 'avalonia')][string]$UiKind = 'wpf'
    )
    if ($UiKind -eq 'avalonia') {
        return (Join-Path (Join-Path (Join-Path (Join-Path $ForkPath 'gui') 'NetZapret.App') 'bin') (Join-Path $Config 'net10.0'))
    }
    return (Join-Path (Join-Path (Join-Path (Join-Path $ForkPath 'gui') 'NetZapret.Gui') 'bin') (Join-Path $Config 'net10.0-windows'))
}

function Invoke-ForkBuild {
    param(
        [Parameter(Mandatory = $true)][string]$ForkPath,
        [Parameter(Mandatory = $true)][string]$Config,
        [ValidateSet('wpf', 'avalonia')][string]$UiKind = 'wpf'
    )
    $dotnet = Resolve-DotNetExe
    Write-Host ("[1/5] Сборка ядра и nz ({0}), пока Prod остаётся в сети..." -f $Config)
    & $dotnet build (Join-Path $ForkPath 'NetZapret.sln') -c $Config --nologo -v minimal
    if ($LASTEXITCODE -ne 0) {
        throw "Сборка ядра завершилась с ошибкой (код $LASTEXITCODE). Prod не останавливался."
    }

    if ($UiKind -eq 'avalonia') {
        Write-Host ("[1/5] Сборка окна Avalonia — NetZapret.App ({0})..." -f $Config)
        & $dotnet build (Join-Path (Join-Path $ForkPath 'gui') 'NetZapret.App.sln') -c $Config --nologo -v minimal
    }
    else {
        Write-Host ("[1/5] Сборка окна GUI ({0})..." -f $Config)
        & $dotnet build (Join-Path (Join-Path $ForkPath 'gui') 'NetZapret.Gui.sln') -c $Config --nologo -v minimal
    }
    if ($LASTEXITCODE -ne 0) {
        throw "Сборка GUI ($UiKind) завершилась с ошибкой (код $LASTEXITCODE). Prod не останавливался."
    }
}

function Deploy-ForkBinaries {
    param(
        [Parameter(Mandatory = $true)][string]$ForkPath,
        [Parameter(Mandatory = $true)][string]$Config,
        [ValidateSet('wpf', 'avalonia')][string]$UiKind = 'wpf'
    )
    $nzOut = Join-Path (Join-Path (Join-Path (Join-Path $ForkPath 'tools') 'nz') 'bin') (Join-Path $Config 'net10.0')
    $guiOut = Get-ForkUiOutDir -ForkPath $ForkPath -Config $Config -UiKind $UiKind
    $targetDir = Join-Path $ForkPath 'build'

    if (-not (Test-Path -LiteralPath $guiOut)) {
        throw "Собранный GUI ($UiKind) не найден в '$guiOut'. Запустите переключение без -NoBuild."
    }
    if (Test-Path -LiteralPath $nzOut) {
        Invoke-RobocopyChecked -Source $nzOut -Destination $targetDir | Out-Null
    }
    Invoke-RobocopyChecked -Source $guiOut -Destination $targetDir | Out-Null

    $repoVer = Get-RepoVersion -ForkPath $ForkPath
    return (Update-BuildNumber -BuildDir $targetDir -RepoVersion $repoVer)
}

function Stop-NetZapretInstance {
    param(
        [Parameter(Mandatory = $true)][string]$ProdPath,
        [Parameter(Mandatory = $true)][string]$ForkPath,
        [switch]$ForceStop
    )
    $watchNames = Get-NetZapretProcessNames

    $prodExe = Resolve-ProdExePath -ProdPath $ProdPath
    $prodState = Join-Path (Join-Path $ProdPath 'runtime') 'supervisor.state.json'
    $forkExe = Join-Path (Join-Path $ForkPath 'build') 'NetZapret.exe'
    $forkAvaloniaExe = Join-Path (Join-Path $ForkPath 'build') 'NetZapret.App.exe'
    $forkState = Join-Path (Join-Path $ForkPath 'runtime') 'supervisor.state.json'

    $anyRunning = @(Get-Process -Name $watchNames -ErrorAction SilentlyContinue)
    if ($anyRunning.Count -eq 0 -and -not (Test-Path -LiteralPath $prodState) -and -not (Test-Path -LiteralPath $forkState)) {
        return
    }

    Write-Host 'Штатная остановка запущенного NetZapret (--quit)...'

    # Определяем реально активный экземпляр, чтобы не дёргать sc stop Monkey дважды поверх живого winws2
    # (повторная остановка драйвера провоцирует залипание в STOP_PENDING / код 433 и код 2 под Riot Vanguard).
    $forkActive = Test-SupervisorStateAlive -StateObj (Read-JsonSafe -Path $forkState)
    $prodActive = Test-SupervisorStateAlive -StateObj (Read-JsonSafe -Path $prodState)

    $forkCanon = Get-CanonicalPath $forkExe
    $forkAvaloniaCanon = Get-CanonicalPath $forkAvaloniaExe
    $prodCanon = Get-CanonicalPath $prodExe
    foreach ($np in @(Get-Process -Name 'NetZapret', 'NetZapret.App' -ErrorAction SilentlyContinue)) {
        try {
            if (-not [string]::IsNullOrEmpty($np.Path)) {
                $npCanon = Get-CanonicalPath $np.Path
                if ($npCanon.Equals($forkCanon, [System.StringComparison]::OrdinalIgnoreCase)) {
                    $forkActive = $true
                }
                elseif ($npCanon.Equals($forkAvaloniaCanon, [System.StringComparison]::OrdinalIgnoreCase)) {
                    $forkActive = $true
                    $forkExe = $forkAvaloniaExe
                }
                elseif ($npCanon.Equals($prodCanon, [System.StringComparison]::OrdinalIgnoreCase)) {
                    $prodActive = $true
                }
            }
        }
        catch {
        }
    }

    if (-not (Test-Path -LiteralPath $forkExe -PathType Leaf) -and (Test-Path -LiteralPath $forkAvaloniaExe -PathType Leaf)) {
        $forkExe = $forkAvaloniaExe
    }

    $prodSpec = @{ Exe = $prodExe; WorkDir = $ProdPath; Detected = $prodActive }
    $forkSpec = @{ Exe = $forkExe; WorkDir = $ForkPath; Detected = $forkActive }

    if ($forkActive -and (-not $prodActive)) {
        $primary = $forkSpec
        $secondary = $prodSpec
    }
    elseif ($prodActive -and (-not $forkActive)) {
        $primary = $prodSpec
        $secondary = $forkSpec
    }
    elseif ((-not $forkActive) -and (-not $prodActive) -and (Test-Path -LiteralPath $forkState) -and (-not (Test-Path -LiteralPath $prodState))) {
        $primary = $forkSpec
        $secondary = $prodSpec
    }
    else {
        $primary = $prodSpec
        $secondary = $forkSpec
    }

    if (Test-Path -LiteralPath $primary.Exe -PathType Leaf) {
        try {
            $p = Start-Process -FilePath $primary.Exe -ArgumentList '--quit' -WorkingDirectory $primary.WorkDir -PassThru -ErrorAction SilentlyContinue
            if ($p) { [void]$p.WaitForExit(12000) }
        }
        catch {
        }
    }

    # Если второй экземпляр не был обнаружен, даём первому короткое окно на выгрузку дочерних движков перед резервным --quit.
    if (-not $secondary.Detected) {
        $graceDeadline = (Get-Date).AddSeconds(5)
        while ((Get-Date) -lt $graceDeadline) {
            if (@(Get-Process -Name $watchNames -ErrorAction SilentlyContinue).Count -eq 0) {
                break
            }
            Start-Sleep -Milliseconds 250
        }
    }

    $still = @(Get-Process -Name $watchNames -ErrorAction SilentlyContinue)
    if ((Test-Path -LiteralPath $secondary.Exe -PathType Leaf) -and ($still.Count -gt 0 -or $secondary.Detected)) {
        try {
            $p2 = Start-Process -FilePath $secondary.Exe -ArgumentList '--quit' -WorkingDirectory $secondary.WorkDir -PassThru -ErrorAction SilentlyContinue
            if ($p2) { [void]$p2.WaitForExit(12000) }
        }
        catch {
        }
    }

    $deadline = (Get-Date).AddSeconds(15)
    while ((Get-Date) -lt $deadline) {
        $alive = @(Get-Process -Name $watchNames -ErrorAction SilentlyContinue)
        if ($alive.Count -eq 0) {
            break
        }
        Start-Sleep -Milliseconds 500
    }

    $lingering = @(Get-Process -Name $watchNames -ErrorAction SilentlyContinue)
    if ($lingering.Count -gt 0) {
        if ($ForceStop) {
            Write-Warning ('Принудительное завершение оставшихся процессов: ' + (($lingering | ForEach-Object { $_.ProcessName + ':' + $_.Id }) -join ', '))
            foreach ($lp in $lingering) {
                Stop-Process -Id $lp.Id -Force -ErrorAction SilentlyContinue
            }
            Start-Sleep -Milliseconds 1000
            if (Test-Path -LiteralPath $forkState) { Remove-Item -LiteralPath $forkState -Force -ErrorAction SilentlyContinue }
            if (Test-Path -LiteralPath $prodState) { Remove-Item -LiteralPath $prodState -Force -ErrorAction SilentlyContinue }
        }
        else {
            $desc = ($lingering | ForEach-Object { $_.ProcessName + ' (PID ' + $_.Id + ')' }) -join ', '
            throw "Процессы NetZapret не завершились после --quit: $desc. Повторите с ключом -Force или закройте программу из трея."
        }
    }

    # Пауза для корректной выгрузки драйверов WinDivert и Wintun перед стартом другой копии.
    Start-Sleep -Milliseconds 1500
}

function Start-NetZapretInstance {
    param(
        [Parameter(Mandatory = $true)][string]$ExePath,
        [Parameter(Mandatory = $true)][string]$WorkingDir
    )
    if (-not (Test-Path -LiteralPath $ExePath -PathType Leaf)) {
        throw "Исполняемый файл не найден: $ExePath"
    }
    return (Start-Process -FilePath $ExePath -ArgumentList '--tray' -WorkingDirectory $WorkingDir -PassThru)
}

function Show-NetZapretWindow {
    param(
        [Parameter(Mandatory = $true)][string]$ExePath,
        [Parameter(Mandatory = $true)][string]$WorkingDir
    )
    if (Test-Path -LiteralPath $ExePath -PathType Leaf) {
        Start-Process -FilePath $ExePath -WorkingDirectory $WorkingDir | Out-Null
    }
}

function Wait-InstanceReady {
    param(
        [Parameter(Mandatory = $true)][string]$InstallRoot,
        [Parameter(Mandatory = $true)][string]$ExePath,
        [int]$ExpectedGuiPid = 0,
        [Parameter(Mandatory = $true)][datetime]$LaunchedAt,
        [int]$TimeoutSeconds = 35
    )
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    $last = $null
    $deadSince = $null
    $isRedirected = $false
    try { $isRedirected = [Console]::IsOutputRedirected } catch {}

    try {
        while ((Get-Date) -lt $deadline) {
            $health = Get-InstanceHealth -InstallRoot $InstallRoot -ExePath $ExePath -ExpectedGuiPid $ExpectedGuiPid -LaunchedAt $LaunchedAt -IncludeMcp
            $last = $health

            if (-not $isRedirected) {
                $elapsed = [int][Math]::Max(0, ((Get-Date) - $LaunchedAt).TotalSeconds)
                $stage = if ($health.SupervisorAlive) {
                    'supervisor активен'
                }
                elseif ($health.GuiAlive -and (-not $health.HasConfig)) {
                    'GUI жив, первый запуск'
                }
                elseif ($health.GuiAlive) {
                    'GUI жив, ждём supervisor...'
                }
                else {
                    'запуск процесса...'
                }
                $line = ("  Ожидание готовности ({0}/{1} с): {2}" -f $elapsed, $TimeoutSeconds, $stage)
                Write-Host ("`r" + $line.PadRight(76)) -NoNewline -ForegroundColor DarkGray
            }

            if ($health.Healthy) {
                if ($health.HealthSource -eq 'first-run-gui') {
                    # При чистом первом запуске убеждаемся, что окно не упало в первые 4 секунды после старта.
                    if (((Get-Date) - $LaunchedAt).TotalSeconds -ge 4) {
                        return $health
                    }
                }
                else {
                    return $health
                }
            }

            # Если запущенный процесс уже умер и не оставил живого окна/супервизора, не ждём лишние полминуты.
            $anyFromInstall = $health.GuiAlive -or $health.SupervisorAlive
            if (-not $anyFromInstall -and (((Get-Date) - $LaunchedAt).TotalSeconds -ge 4)) {
                if ($null -eq $deadSince) {
                    $deadSince = Get-Date
                }
                elseif (((Get-Date) - $deadSince).TotalSeconds -ge 3) {
                    return $last
                }
            }
            else {
                $deadSince = $null
            }

            Start-Sleep -Milliseconds 1000
        }
        return $last
    }
    finally {
        if (-not $isRedirected) {
            Write-Host ("`r" + (' ' * 76) + "`r") -NoNewline
        }
    }
}

function Save-CrashLogTail {
    param(
        [Parameter(Mandatory = $true)][string]$ForkPath,
        [Parameter(Mandatory = $true)][string]$StatePath,
        [int]$Lines = 40
    )
    $supLog = Join-Path (Join-Path $ForkPath 'runtime') 'supervisor.log'
    if (-not (Test-Path -LiteralPath $supLog -PathType Leaf)) {
        return $null
    }
    $tail = @(Get-Content -LiteralPath $supLog -Tail $Lines -Encoding UTF8 -ErrorAction SilentlyContinue)
    $outPath = Join-Path (Split-Path -Path $StatePath -Parent) 'nz-dev-crash.log'
    $header = "=== Снимок журнала сбоя: $(Get-Date -Format 'o') ==="
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($outPath, ($header + "`r`n" + ($tail -join "`r`n")), $utf8NoBom)
    return [pscustomobject]@{
        Path  = $outPath
        Lines = $tail
    }
}

function Invoke-Rollback {
    param(
        [Parameter(Mandatory = $true)][string]$ProdPath,
        [Parameter(Mandatory = $true)][string]$ForkPath,
        [Parameter(Mandatory = $true)][string]$StatePath,
        [Parameter(Mandatory = $true)][string]$OpIdValue,
        [Parameter(Mandatory = $true)][string]$Reason
    )
    Write-Warning "Запуск форка не удался ($Reason). Откат на Prod..."
    $savedCrash = Save-CrashLogTail -ForkPath $ForkPath -StatePath $StatePath -Lines 25
    if ($savedCrash -and $savedCrash.Lines.Count -gt 0) {
        Write-Host '--- Последние строки supervisor.log форка ---'
        $savedCrash.Lines | ForEach-Object { Write-Host ('  ' + $_) }
        Write-Host ("  Лог сбоя сохранён: {0}" -f $savedCrash.Path) -ForegroundColor Yellow
    }

    Stop-NetZapretInstance -ProdPath $ProdPath -ForkPath $ForkPath -ForceStop
    $prodExe = Resolve-ProdExePath -ProdPath $ProdPath
    $startedAt = Get-Date
    $prodProc = Start-NetZapretInstance -ExePath $prodExe -WorkingDir $ProdPath
    $prodHealth = Wait-InstanceReady -InstallRoot $ProdPath -ExePath $prodExe -ExpectedGuiPid $prodProc.Id -LaunchedAt $startedAt -TimeoutSeconds 35

    $recovered = ($prodHealth -and $prodHealth.Healthy)
    Write-Utf8NoBomJson -Path $StatePath -Data @{
        state       = 'rolled_back'
        active      = 'prod'
        opId        = $OpIdValue
        pid         = $prodProc.Id
        version     = if ($prodHealth) { $prodHealth.Version } else { $null }
        reason      = $Reason
        recovered   = $recovered
        completedAt = (Get-Date -Format 'o')
    }
    if ($recovered) {
        Write-Host ("[ОТКАТ ОК] Prod восстановлен (v{0})." -f $prodHealth.Version) -ForegroundColor Green
    }
    else {
        Write-Warning 'Prod запущен при откате, но не подтвердил готовность за 35 с.'
    }
}

function Test-WatchdogProcessAlive {
    param([int]$ProcessId)
    if ($ProcessId -le 0) {
        return $false
    }
    $proc = Get-Process -Id $ProcessId -ErrorAction SilentlyContinue
    if (-not $proc -or $proc.ProcessName -ine 'powershell') {
        return $false
    }
    try {
        $cim = Get-CimInstance Win32_Process -Filter ('ProcessId = ' + $ProcessId) -ErrorAction SilentlyContinue
        return ($null -ne $cim -and ([string]$cim.CommandLine -match '-Target\s+watchdog'))
    }
    catch {
        return $false
    }
}

function Stop-OldWatchdog {
    param([Parameter(Mandatory = $true)][string]$StatePath)
    $stObj = Read-JsonSafe -Path $StatePath
    $wdPid = [int](Get-PropSafe $stObj 'watchdogPid' 0)
    if (-not (Test-WatchdogProcessAlive -ProcessId $wdPid)) {
        return $false
    }
    Stop-Process -Id $wdPid -Force -ErrorAction SilentlyContinue
    return $true
}

function Start-ForkWatchdog {
    param(
        [Parameter(Mandatory = $true)][string]$ScriptPath,
        [Parameter(Mandatory = $true)][string]$ProdPath,
        [Parameter(Mandatory = $true)][string]$ForkPath,
        [Parameter(Mandatory = $true)][string]$StatePath,
        [Parameter(Mandatory = $true)][int]$ForkPid,
        [Parameter(Mandatory = $true)][string]$OpIdValue,
        [int]$Minutes,
        [ValidateSet('wpf', 'avalonia')][string]$UiKind = 'wpf'
    )
    if ($Minutes -eq 0) {
        return 0
    }
    $argsList = @(
        '-NoProfile',
        '-ExecutionPolicy', 'Bypass',
        '-WindowStyle', 'Hidden',
        '-File', ('"' + $ScriptPath + '"'),
        '-Target', 'watchdog',
        '-Ui', $UiKind,
        '-ProdDir', ('"' + $ProdPath + '"'),
        '-ForkRoot', ('"' + $ForkPath + '"'),
        '-StateFile', ('"' + $StatePath + '"'),
        '-WatchPid', $ForkPid,
        '-OpId', ('"' + $OpIdValue + '"'),
        '-WatchdogMinutes', $Minutes
    ) -join ' '

    $wdProc = Start-Process -FilePath 'powershell.exe' -ArgumentList $argsList -WindowStyle Hidden -PassThru
    if ($wdProc) {
        return [int]$wdProc.Id
    }
    return 0
}

function Invoke-WatchdogLoop {
    param(
        [Parameter(Mandatory = $true)][string]$ProdPath,
        [Parameter(Mandatory = $true)][string]$ForkPath,
        [Parameter(Mandatory = $true)][string]$StatePath,
        [Parameter(Mandatory = $true)][int]$ExpectedPid,
        [Parameter(Mandatory = $true)][string]$ExpectedOpId,
        [int]$Minutes,
        [ValidateSet('wpf', 'avalonia')][string]$UiKind = 'wpf'
    )
    $hasDeadline = ($Minutes -gt 0)
    $deadline = if ($hasDeadline) { (Get-Date).AddMinutes($Minutes) } else { [datetime]::MaxValue }
    $failCount = 0
    $forkExe = Get-ForkExePath -ForkPath $ForkPath -UiKind $UiKind
    $supLog = Join-Path (Join-Path $ForkPath 'runtime') 'supervisor.log'
    $baselineLogLength = 0L
    if (Test-Path -LiteralPath $supLog -PathType Leaf) {
        try { $baselineLogLength = (Get-Item -LiteralPath $supLog).Length } catch {}
    }

    while ((-not $hasDeadline) -or ((Get-Date) -lt $deadline)) {
        Start-Sleep -Seconds 5

        $stObj = Read-JsonSafe -Path $StatePath
        if (-not $stObj) { return }
        if ([string](Get-PropSafe $stObj 'opId' '') -ne $ExpectedOpId) { return }
        if ([string](Get-PropSafe $stObj 'active' '') -ne 'fork') { return }
        if ([string](Get-PropSafe $stObj 'state' '') -ne 'ready') { return }

        # Нативная проверка через supervisor.state.json и процесс окна (переживает перезапуск движков).
        $health = Get-InstanceHealth -InstallRoot $ForkPath -ExePath $forkExe -ExpectedGuiPid $ExpectedPid
        # Если окно живо, а supervisor.state.json штатно удалён — пользователь сам нажал «Остановить» в GUI.
        if ($health.Healthy -or ($health.GuiAlive -and (-not $health.StateFileExists))) {
            $failCount = 0
            continue
        }

        $failCount++
        if ($failCount -lt 3) {
            continue
        }

        # Повторная сверка opId перед восстановлением исключает гонку с ручным переключением.
        $recheck = Read-JsonSafe -Path $StatePath
        if (-not $recheck -or ([string](Get-PropSafe $recheck 'opId' '') -ne $ExpectedOpId) -or ([string](Get-PropSafe $recheck 'state' '') -ne 'ready')) {
            return
        }

        # Штатный выход (из трея или --quit) удаляет runtime\supervisor.state.json и закрывает NetZapret.exe.
        # При аварийном падении супервизора файл состояния остаётся на диске с мёртвым PID.
        $anyNetZapret = @(Get-Process -Name 'NetZapret', 'NetZapret.App' -ErrorAction SilentlyContinue).Count -gt 0
        $cleanQuit = ((-not $anyNetZapret) -and (-not $health.StateFileExists))

        if (-not $cleanQuit -and (Test-Path -LiteralPath $supLog -PathType Leaf)) {
            # Страховка по ключу --quit в хвосте лога на случай задержки удаления state-файла.
            try {
                $fs = New-Object System.IO.FileStream($supLog, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
                try {
                    if ($fs.Length -gt $baselineLogLength) {
                        [void]$fs.Seek($baselineLogLength, [System.IO.SeekOrigin]::Begin)
                        $sr = New-Object System.IO.StreamReader($fs, [System.Text.Encoding]::UTF8)
                        try {
                            if ($sr.ReadToEnd() -match '--quit') {
                                $cleanQuit = $true
                            }
                        }
                        finally {
                            $sr.Dispose()
                        }
                    }
                }
                finally {
                    $fs.Dispose()
                }
            }
            catch {
            }
        }

        if ($cleanQuit) {
            Write-Utf8NoBomJson -Path $StatePath -Data @{
                state       = 'stopped_cleanly'
                active      = 'none'
                opId        = $ExpectedOpId
                completedAt = (Get-Date -Format 'o')
            }
            return
        }

        Save-CrashLogTail -ForkPath $ForkPath -StatePath $StatePath -Lines 40 | Out-Null
        Write-Utf8NoBomJson -Path $StatePath -Data @{
            state     = 'crash_recovering'
            active    = 'fork'
            opId      = $ExpectedOpId
            failedAt  = (Get-Date -Format 'o')
            guiAlive  = $health.GuiAlive
            supAlive  = $health.SupervisorAlive
        }

        try {
            Stop-NetZapretInstance -ProdPath $ProdPath -ForkPath $ForkPath -ForceStop
            $prodExe = Resolve-ProdExePath -ProdPath $ProdPath
            $startedAt = Get-Date
            $prodProc = Start-NetZapretInstance -ExePath $prodExe -WorkingDir $ProdPath
            $prodHealth = Wait-InstanceReady -InstallRoot $ProdPath -ExePath $prodExe -ExpectedGuiPid $prodProc.Id -LaunchedAt $startedAt -TimeoutSeconds 35
            Write-Utf8NoBomJson -Path $StatePath -Data @{
                state       = 'crash_recovered'
                active      = 'prod'
                opId        = $ExpectedOpId
                pid         = $prodProc.Id
                version     = if ($prodHealth) { $prodHealth.Version } else { $null }
                recovered   = [bool]($prodHealth -and $prodHealth.Healthy)
                recoveredAt = (Get-Date -Format 'o')
            }
        }
        catch {
            Write-Utf8NoBomJson -Path $StatePath -Data @{
                state       = 'crash_recovery_failed'
                active      = 'unknown'
                opId        = $ExpectedOpId
                error       = $_.Exception.Message
                recoveredAt = (Get-Date -Format 'o')
            }
        }
        return
    }
}

function Get-SwitcherSnapshot {
    param(
        [Parameter(Mandatory = $true)][string]$ForkPath,
        [Parameter(Mandatory = $true)][string]$StatePath,
        [Parameter(Mandatory = $true)][string]$LocalCfgPath,
        [string]$ExplicitProdDir = '',
        [switch]$DoSaveProdDir
    )
    $git = Get-GitSummary -RepoPath $ForkPath
    $repoVer = Get-RepoVersion -ForkPath $ForkPath
    $buildNumPath = Join-Path (Join-Path $ForkPath 'build') 'build-number.txt'
    $buildNum = if (Test-Path -LiteralPath $buildNumPath -PathType Leaf) { ([System.IO.File]::ReadAllText($buildNumPath, [System.Text.Encoding]::UTF8)).Trim() } else { '' }

    $prodInfo = $null
    $prodErr = $null
    try {
        $prodInfo = Resolve-ProdRoot -ExplicitProdDir $ExplicitProdDir -ForkPath $ForkPath -LocalConfigPath $LocalCfgPath -SaveProdDir:$DoSaveProdDir
    }
    catch {
        $prodErr = $_.Exception.Message
    }

    $stateObj = Read-JsonSafe -Path $StatePath
    $wdPid = [int](Get-PropSafe $stateObj 'watchdogPid' 0)
    $wdAlive = Test-WatchdogProcessAlive -ProcessId $wdPid

    $forkWpfExe = Get-ForkExePath -ForkPath $ForkPath -UiKind 'wpf'
    $forkAvaloniaExe = Get-ForkExePath -ForkPath $ForkPath -UiKind 'avalonia'
    $forkHealth = Get-InstanceHealth -InstallRoot $ForkPath -ExePath $forkWpfExe -IncludeMcp
    if (-not $forkHealth.GuiAlive -and (Test-Path -LiteralPath $forkAvaloniaExe -PathType Leaf)) {
        $avHealth = Get-InstanceHealth -InstallRoot $ForkPath -ExePath $forkAvaloniaExe -IncludeMcp
        if ($avHealth.GuiAlive -or $avHealth.SupervisorAlive) {
            $forkHealth = $avHealth
        }
    }
    $prodHealth = $null
    if ($prodInfo) {
        $prodExe = Resolve-ProdExePath -ProdPath $prodInfo.Path
        $prodHealth = Get-InstanceHealth -InstallRoot $prodInfo.Path -ExePath $prodExe -IncludeMcp
    }

    $activeKind = 'stopped'
    $activeHealth = $null
    if ($forkHealth.SupervisorAlive -or $forkHealth.GuiAlive) {
        $activeKind = 'fork'
        $activeHealth = $forkHealth
    }
    elseif ($prodHealth -and ($prodHealth.SupervisorAlive -or $prodHealth.GuiAlive)) {
        $activeKind = 'prod'
        $activeHealth = $prodHealth
    }
    elseif (@(Get-Process -Name 'NetZapret', 'NetZapret.App' -ErrorAction SilentlyContinue).Count -gt 0) {
        # Без прав администратора путь чужого процесса может быть скрыт — опираемся на lock-файл.
        $lockActive = [string](Get-PropSafe $stateObj 'active' '')
        if ($lockActive -eq 'fork') {
            $activeKind = 'fork'
            $activeHealth = $forkHealth
        }
        elseif ($lockActive -eq 'prod') {
            $activeKind = 'prod'
            $activeHealth = $prodHealth
        }
        else {
            $activeKind = 'running'
        }
    }

    return [pscustomobject]@{
        ForkPath     = $ForkPath
        StatePath    = $StatePath
        Git          = $git
        RepoVersion  = $repoVer
        BuildNumber  = $buildNum
        ProdInfo     = $prodInfo
        ProdError    = $prodErr
        StateObj     = $stateObj
        WatchdogPid  = $wdPid
        WatchdogUp   = $wdAlive
        ActiveKind   = $activeKind
        ActiveHealth = $activeHealth
        ForkHealth   = $forkHealth
        ProdHealth   = $prodHealth
    }
}

function Write-StatusSummary {
    param([Parameter(Mandatory = $true)][object]$Snap)

    Write-Host '============================================================' -ForegroundColor DarkCyan
    Write-Host '  NetZapret Dev Switcher  (Prod <-> Fork)' -ForegroundColor Cyan
    Write-Host '============================================================' -ForegroundColor DarkCyan

    $activeLabel = 'Остановлен'
    $activeColor = 'DarkGray'
    if ($Snap.ActiveKind -eq 'fork') {
        $verText = if ($Snap.ActiveHealth -and $Snap.ActiveHealth.Version) { 'v' + $Snap.ActiveHealth.Version } elseif ($Snap.RepoVersion) { 'v' + $Snap.RepoVersion } else { '' }
        $bnText = if ($Snap.BuildNumber) { " (#$($Snap.BuildNumber))" } else { '' }
        $activeLabel = "FORK $verText$bnText".Trim()
        $activeColor = 'Green'
    }
    elseif ($Snap.ActiveKind -eq 'prod') {
        $verText = if ($Snap.ActiveHealth -and $Snap.ActiveHealth.Version) { 'v' + $Snap.ActiveHealth.Version } else { '' }
        $activeLabel = "PROD $verText".Trim()
        $activeColor = 'Yellow'
    }
    elseif ($Snap.ActiveKind -eq 'running') {
        $activeLabel = 'Запущен (экземпляр не определён без прав администратора)'
        $activeColor = 'Yellow'
    }

    Write-Host '  Активно  : ' -NoNewline
    Write-Host $activeLabel -ForegroundColor $activeColor

    $bnInfo = if ($Snap.BuildNumber) { ", сборка #$($Snap.BuildNumber)" } else { '' }
    $verInfo = if ($Snap.RepoVersion) { "v$($Snap.RepoVersion)" } else { '?' }
    Write-Host ("  Репо     : {0} @ {1} ({2}{3}, изменений в git: {4})" -f $Snap.Git.Branch, $Snap.Git.Commit, $verInfo, $bnInfo, $Snap.Git.Porcelain.Count)
    Write-Host ("  Папка    : {0}" -f $Snap.ForkPath) -ForegroundColor DarkGray

    if ($Snap.ProdInfo) {
        Write-Host ("  Prod     : {0} ({1})" -f $Snap.ProdInfo.Path, $Snap.ProdInfo.Source)
    }
    else {
        Write-Host '  Prod     : НЕ НАЙДЕН (укажите путь в меню или через -ProdDir)' -ForegroundColor Red
    }

    if ($Snap.ActiveHealth -and @($Snap.ActiveHealth.Services).Count -gt 0) {
        Write-Host ("  Движки   : {0}" -f ($Snap.ActiveHealth.Services -join '; '))
    }
    elseif ($Snap.ActiveKind -ne 'stopped') {
        Write-Host '  Движки   : остановлены или запускаются' -ForegroundColor DarkGray
    }

    # MCP показываем только если мод реально установлен в активной (или продовой) папке.
    $mcp = $null
    if ($Snap.ActiveHealth -and $Snap.ActiveHealth.Mcp -and $Snap.ActiveHealth.Mcp.Installed) {
        $mcp = $Snap.ActiveHealth.Mcp
    }
    elseif ($Snap.ProdHealth -and $Snap.ProdHealth.Mcp -and $Snap.ProdHealth.Mcp.Installed) {
        $mcp = $Snap.ProdHealth.Mcp
    }
    if ($mcp) {
        if ($mcp.Reachable) {
            $modePart = if ($mcp.Mode) { " | режим: $($mcp.Mode)" } else { '' }
            Write-Host ("  MCP      : работает (127.0.0.1:{0}{1})" -f $mcp.Port, $modePart) -ForegroundColor DarkGreen
        }
        elseif (-not $mcp.Enabled) {
            Write-Host '  MCP      : установлен, выключен (не требуется)' -ForegroundColor DarkGray
        }
        else {
            Write-Host ("  MCP      : не отвечает на 127.0.0.1:{0} (необязательно)" -f $mcp.Port) -ForegroundColor DarkGray
        }
    }

    if ($Snap.WatchdogUp) {
        Write-Host ("  Сторож   : активен (PID {0}, автовозврат на Prod при падении форка)" -f $Snap.WatchdogPid) -ForegroundColor Green
    }
    else {
        Write-Host '  Сторож   : выключен' -ForegroundColor DarkGray
    }

    $lastState = [string](Get-PropSafe $Snap.StateObj 'state' '')
    if ($lastState -in @('rolled_back', 'crash_recovered', 'build_failed', 'failed', 'crash_recovery_failed')) {
        $reason = [string](Get-PropSafe $Snap.StateObj 'reason' (Get-PropSafe $Snap.StateObj 'error' ''))
        Write-Host ("  Событие  : {0}{1}" -f $lastState, $(if ($reason) { " ($reason)" } else { '' })) -ForegroundColor Yellow
        if ($lastState -in @('rolled_back', 'crash_recovered', 'crash_recovery_failed') -and $Snap.StatePath) {
            $crashLog = Join-Path (Split-Path -Path $Snap.StatePath -Parent) 'nz-dev-crash.log'
            if (Test-Path -LiteralPath $crashLog -PathType Leaf) {
                Write-Host ("  Лог сбоя : {0}" -f $crashLog) -ForegroundColor DarkYellow
            }
        }
    }
}

function Invoke-SwitchToFork {
    param(
        [Parameter(Mandatory = $true)][string]$ProdPath,
        [Parameter(Mandatory = $true)][string]$ForkPath,
        [Parameter(Mandatory = $true)][string]$StatePath,
        [Parameter(Mandatory = $true)][string]$ScriptPath,
        [Parameter(Mandatory = $true)][string]$Config,
        [Parameter(Mandatory = $true)][string]$LaunchMode,
        [int]$WdMinutes,
        [ValidateSet('wpf', 'avalonia')][string]$UiKind = 'wpf',
        [switch]$SkipBuild,
        [switch]$SkipSyncConfig,
        [switch]$SkipRollback,
        [switch]$ForceStop
    )
    $newOpId = [guid]::NewGuid().ToString('N').Substring(0, 12)
    $gitBefore = Get-GitSummary -RepoPath $ForkPath

    Write-Utf8NoBomJson -Path $StatePath -Data @{
        state     = 'building'
        active    = 'prod'
        target    = 'fork'
        ui        = $UiKind
        opId      = $newOpId
        branch    = $gitBefore.Branch
        commit    = $gitBefore.Commit
        startedAt = (Get-Date -Format 'o')
    }

    if (-not $SkipBuild) {
        try {
            Invoke-ForkBuild -ForkPath $ForkPath -Config $Config -UiKind $UiKind
        }
        catch {
            Write-Utf8NoBomJson -Path $StatePath -Data @{
                state       = 'build_failed'
                active      = 'prod'
                opId        = $newOpId
                error       = $_.Exception.Message
                completedAt = (Get-Date -Format 'o')
            }
            throw
        }
    }

    Stop-OldWatchdog -StatePath $StatePath | Out-Null

    Write-Utf8NoBomJson -Path $StatePath -Data @{
        state     = 'switching'
        active    = 'transition'
        target    = 'fork'
        ui        = $UiKind
        opId      = $newOpId
        branch    = $gitBefore.Branch
        commit    = $gitBefore.Commit
        startedAt = (Get-Date -Format 'o')
    }

    Write-Host '[2/5] Остановка активного NetZapret...'
    Stop-NetZapretInstance -ProdPath $ProdPath -ForkPath $ForkPath -ForceStop:$ForceStop

    Write-Host ("[3/5] Выкладка форка ({0}) в build\ и синхронизация ассетов/настроек..." -f $UiKind)
    $guiOutCheck = Get-ForkUiOutDir -ForkPath $ForkPath -Config $Config -UiKind $UiKind
    $existingBuildExe = Get-ForkExePath -ForkPath $ForkPath -UiKind $UiKind
    $buildReset = $false
    if ($SkipBuild -and (-not (Test-Path -LiteralPath $guiOutCheck)) -and (Test-Path -LiteralPath $existingBuildExe)) {
        $bnPath = Join-Path (Join-Path $ForkPath 'build') 'build-number.txt'
        $buildNum = if (Test-Path -LiteralPath $bnPath -PathType Leaf) { ([System.IO.File]::ReadAllText($bnPath, [System.Text.Encoding]::UTF8)).Trim() } else { '0' }
        Write-Host ("Используется уже собранный {0} (-NoBuild)." -f $existingBuildExe)
    }
    else {
        $bnRes = Deploy-ForkBinaries -ForkPath $ForkPath -Config $Config -UiKind $UiKind
        $buildNum = $bnRes.Number
        $buildReset = $bnRes.Reset
    }
    if ($buildReset) {
        Write-Host ("Версия в Directory.Build.props обновилась — счётчик build-number.txt сброшен в #{0}." -f $buildNum) -ForegroundColor Cyan
    }

    Sync-ProdToFork -ProdPath $ProdPath -ForkPath $ForkPath -NoSyncConfig:$SkipSyncConfig | Out-Null

    $gitAfter = Get-GitSummary -RepoPath $ForkPath
    $newDirty = @($gitAfter.Porcelain | Where-Object { $gitBefore.Porcelain -notcontains $_ })
    if ($newDirty.Count -gt 0) {
        Write-Warning ('После синхронизации появились неожиданные файлы в git status: ' + ($newDirty -join '; '))
    }

    Write-Host ("[4/5] Запуск форка NetZapret ({0}, --tray)..." -f $UiKind)
    $forkExe = Get-ForkExePath -ForkPath $ForkPath -UiKind $UiKind
    $startedAt = Get-Date
    $forkProc = Start-NetZapretInstance -ExePath $forkExe -WorkingDir $ForkPath

    Write-Host '[5/5] Проверка готовности форка (супервизор / окно)...'
    $ready = Wait-InstanceReady -InstallRoot $ForkPath -ExePath $forkExe -ExpectedGuiPid $forkProc.Id -LaunchedAt $startedAt -TimeoutSeconds 35
    if (-not ($ready -and $ready.Healthy)) {
        $reason = 'Таймаут ожидания запуска форка (35 с)'
        if (-not $SkipRollback) {
            Invoke-Rollback -ProdPath $ProdPath -ForkPath $ForkPath -StatePath $StatePath -OpIdValue $newOpId -Reason $reason
        }
        else {
            Write-Utf8NoBomJson -Path $StatePath -Data @{
                state       = 'failed'
                active      = 'unknown'
                opId        = $newOpId
                reason      = $reason
                completedAt = (Get-Date -Format 'o')
            }
        }
        throw "Форк не запустился: $reason"
    }

    if ($LaunchMode -eq 'window') {
        Show-NetZapretWindow -ExePath $forkExe -WorkingDir $ForkPath
    }

    $wdPid = Start-ForkWatchdog -ScriptPath $ScriptPath -ProdPath $ProdPath -ForkPath $ForkPath -StatePath $StatePath -ForkPid $forkProc.Id -OpIdValue $newOpId -Minutes $WdMinutes -UiKind $UiKind
    Write-Utf8NoBomJson -Path $StatePath -Data @{
        state           = 'ready'
        active          = 'fork'
        ui              = $UiKind
        opId            = $newOpId
        pid             = $forkProc.Id
        watchdogPid     = $wdPid
        branch          = $gitBefore.Branch
        commit          = $gitBefore.Commit
        configuration   = $Config
        buildNumber     = $buildNum
        version         = $ready.Version
        mode            = $LaunchMode
        healthSource    = $ready.HealthSource
        watchdogMinutes = $WdMinutes
        completedAt     = (Get-Date -Format 'o')
    }

    $wdDesc = if ($WdMinutes -lt 0) { "активен (PID $wdPid)" } elseif ($WdMinutes -eq 0) { 'выключен' } else { "${WdMinutes} мин (PID $wdPid)" }
    Write-Host ("[ГОТОВО] Активен FORK ({0}) v{1} (#{2}, {3}@{4}, {5}) | Режим: {6} | Проверка: {7} | Сторож: {8}" -f $UiKind, $ready.Version, $buildNum, $gitBefore.Branch, $gitBefore.Commit, $Config, $LaunchMode, $ready.HealthSource, $wdDesc) -ForegroundColor Green
}

function Invoke-SwitchToProd {
    param(
        [Parameter(Mandatory = $true)][string]$ProdPath,
        [Parameter(Mandatory = $true)][string]$ForkPath,
        [Parameter(Mandatory = $true)][string]$StatePath,
        [Parameter(Mandatory = $true)][string]$LaunchMode,
        [switch]$ForceStop
    )
    $newOpId = [guid]::NewGuid().ToString('N').Substring(0, 12)
    Stop-OldWatchdog -StatePath $StatePath | Out-Null

    Write-Utf8NoBomJson -Path $StatePath -Data @{
        state     = 'switching'
        active    = 'transition'
        target    = 'prod'
        opId      = $newOpId
        startedAt = (Get-Date -Format 'o')
    }

    Write-Host '[1/3] Остановка форка NetZapret...'
    Stop-NetZapretInstance -ProdPath $ProdPath -ForkPath $ForkPath -ForceStop:$ForceStop

    Write-Host '[2/3] Запуск Prod NetZapret (--tray, настройки Prod не трогаются)...'
    $prodExe = Resolve-ProdExePath -ProdPath $ProdPath
    $startedAt = Get-Date
    $prodProc = Start-NetZapretInstance -ExePath $prodExe -WorkingDir $ProdPath

    Write-Host '[3/3] Проверка готовности Prod...'
    $ready = Wait-InstanceReady -InstallRoot $ProdPath -ExePath $prodExe -ExpectedGuiPid $prodProc.Id -LaunchedAt $startedAt -TimeoutSeconds 35
    if (-not ($ready -and $ready.Healthy)) {
        $reason = 'Таймаут ожидания запуска Prod (35 с)'
        Write-Utf8NoBomJson -Path $StatePath -Data @{
            state       = 'prod_start_failed'
            active      = 'unknown'
            opId        = $newOpId
            reason      = $reason
            completedAt = (Get-Date -Format 'o')
        }
        throw "Prod не подтвердил готовность за 35 с."
    }

    if ($LaunchMode -eq 'window') {
        Show-NetZapretWindow -ExePath $prodExe -WorkingDir $ProdPath
    }

    Write-Utf8NoBomJson -Path $StatePath -Data @{
        state        = 'ready'
        active       = 'prod'
        opId         = $newOpId
        pid          = $prodProc.Id
        version      = $ready.Version
        mode         = $LaunchMode
        healthSource = $ready.HealthSource
        completedAt  = (Get-Date -Format 'o')
    }

    Write-Host ("[ГОТОВО] Активен PROD v{0} | Режим: {1} | Проверка: {2}" -f $ready.Version, $LaunchMode, $ready.HealthSource) -ForegroundColor Green
}

function Invoke-DotNetTestWithProgress {
    param(
        [Parameter(Mandatory = $true)][string]$DotNetExe,
        [Parameter(Mandatory = $true)][string[]]$TestArgs,
        [string]$LogPath = ''
    )
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $passed = 0
    $failed = 0
    $skipped = 0
    $allLines = New-Object System.Collections.Generic.List[string]
    $failures = New-Object System.Collections.Generic.List[object]
    $currentFailure = $null
    $inErrorMsg = $false
    $isRedirected = $false
    try { $isRedirected = [Console]::IsOutputRedirected } catch {}

    # Включаем verbosity=normal в консольном логгере, чтобы получать каждую завершённую строку теста в реальном времени.
    $fullArgs = @($TestArgs) + @('--logger', 'console;verbosity=normal')
    $lastDraw = [datetime]::MinValue

    if (-not $isRedirected) {
        Write-Host '  Запуск и поиск тестов...' -NoNewline -ForegroundColor DarkGray
    }

    # Принудительная английская локаль для dotnet test даёт чистый ASCII (Passed/Failed/Skipped),
    # который не бьётся в CP866 conhost при пайпе в Windows PowerShell 5.1.
    $prevDotNetLang = $env:DOTNET_CLI_UI_LANGUAGE
    $prevVsLang = $env:VSLANG
    $env:DOTNET_CLI_UI_LANGUAGE = 'en'
    $env:VSLANG = '1033'

    # В PowerShell 5.1 при ErrorActionPreference=Stop любая строка из stderr через 2>&1 бросает исключение и обрывает пайп.
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $rc = 0
    try {
        & $DotNetExe @fullArgs 2>&1 | ForEach-Object {
            $line = if ($_ -is [System.Management.Automation.ErrorRecord]) { [string]$_.Exception.Message } else { [string]$_ }
            $allLines.Add($line)

            $changed = $false
            if ($line -match '^\s*(Passed|Пройден)\s+') {
                $passed++
                $changed = $true
                $currentFailure = $null
                $inErrorMsg = $false
            }
            elseif ($line -match '^\s*(Failed|Не пройден|Сбой)\s+(.+)$') {
                $failed++
                $changed = $true
                $name = $Matches[2].Trim()
                $currentFailure = [pscustomobject]@{
                    Name       = $name
                    ErrorLines = (New-Object System.Collections.Generic.List[string])
                }
                $failures.Add($currentFailure)
                $inErrorMsg = $false
                if (-not $isRedirected) {
                    Write-Host ("`r" + (' ' * 78) + "`r") -NoNewline
                }
                Write-Host ("  [FAIL] {0}" -f $name) -ForegroundColor Red
            }
            elseif ($line -match '^\s*(Skipped|Пропущен)\s+') {
                $skipped++
                $changed = $true
                $currentFailure = $null
                $inErrorMsg = $false
            }
            elseif ($null -ne $currentFailure) {
                if ($line -match '^\s*(Error Message|Сообщение об ошибке):\s*$') {
                    $inErrorMsg = $true
                }
                elseif ($line -match '^\s*(Stack Trace|Трассировка стека):\s*$' -or $line -match '^\s*Standard Output Messages:\s*$') {
                    $inErrorMsg = $false
                    $currentFailure = $null
                }
                elseif ($inErrorMsg) {
                    $currentFailure.ErrorLines.Add($line.TrimEnd())
                }
            }

            if (-not $isRedirected) {
                $now = Get-Date
                $elapsedDrawMs = ($now - $lastDraw).TotalMilliseconds
                if (($changed -and $elapsedDrawMs -ge 150) -or ($elapsedDrawMs -ge 1000)) {
                    $total = $passed + $failed + $skipped
                    $sec = [int]$sw.Elapsed.TotalSeconds
                    $msg = if ($total -gt 0) {
                        ("  Прогресс: {0} (пройдено: {1}, ошибок: {2}, пропущено: {3}) | {4} с" -f $total, $passed, $failed, $skipped, $sec)
                    }
                    else {
                        ("  Запуск и поиск тестов... ({0} с)" -f $sec)
                    }
                    Write-Host ("`r" + $msg.PadRight(78)) -NoNewline -ForegroundColor DarkGray
                    $lastDraw = $now
                }
            }
        }
        $rc = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $prevEap
        if ($null -eq $prevDotNetLang) { Remove-Item Env:DOTNET_CLI_UI_LANGUAGE -ErrorAction SilentlyContinue } else { $env:DOTNET_CLI_UI_LANGUAGE = $prevDotNetLang }
        if ($null -eq $prevVsLang)     { Remove-Item Env:VSLANG -ErrorAction SilentlyContinue } else { $env:VSLANG = $prevVsLang }
    }

    $sw.Stop()
    $total = $passed + $failed + $skipped
    if (-not $isRedirected) {
        Write-Host ("`r" + (' ' * 78) + "`r") -NoNewline
    }
    $elapsedText = ('{0:N1} с' -f $sw.Elapsed.TotalSeconds)
    $summary = if ($total -gt 0) {
        "пройдено: $passed, ошибок: $failed, пропущено: $skipped ($elapsedText)"
    }
    else {
        if ($rc -eq 0) { "пройдено ($elapsedText)" } else { "код выхода $rc ($elapsedText)" }
    }
    Write-Host ("  Итог: {0}" -f $summary) -ForegroundColor $(if ($rc -eq 0) { 'DarkGreen' } else { 'Red' })

    $savedLogPath = ''
    if ($rc -ne 0) {
        if (-not [string]::IsNullOrWhiteSpace($LogPath)) {
            try {
                $logParent = Split-Path -Path $LogPath -Parent
                if ($logParent -and -not (Test-Path -LiteralPath $logParent)) {
                    New-Item -ItemType Directory -Path $logParent -Force | Out-Null
                }
                $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
                [System.IO.File]::WriteAllText($LogPath, ($allLines -join "`r`n"), $utf8NoBom)
                $savedLogPath = $LogPath
            }
            catch {
            }
        }

        if ($failures.Count -gt 0) {
            $maxShown = [Math]::Min(5, $failures.Count)
            for ($fi = 0; $fi -lt $maxShown; $fi++) {
                $fObj = $failures[$fi]
                $errTrimmed = @($fObj.ErrorLines | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
                if ($errTrimmed.Count -gt 0) {
                    Write-Host ("  --- Причина: {0} ---" -f $fObj.Name) -ForegroundColor DarkRed
                    if ($errTrimmed.Count -le 8) {
                        foreach ($el in $errTrimmed) {
                            Write-Host ('    ' + $el.Trim()) -ForegroundColor Gray
                        }
                    }
                    else {
                        # Показываем начало и хвост сообщения: в длинных диагностических выводах (например winws2) сама ошибка часто в самом конце.
                        for ($hi = 0; $hi -lt 3; $hi++) {
                            Write-Host ('    ' + $errTrimmed[$hi].Trim()) -ForegroundColor Gray
                        }
                        $omitted = $errTrimmed.Count - 8
                        Write-Host ("    ... (пропущено строк: {0}, полный вывод в логе) ..." -f $omitted) -ForegroundColor DarkGray
                        for ($ti = $errTrimmed.Count - 5; $ti -lt $errTrimmed.Count; $ti++) {
                            Write-Host ('    ' + $errTrimmed[$ti].Trim()) -ForegroundColor Gray
                        }
                    }
                }
            }
            if ($failures.Count -gt $maxShown) {
                Write-Host ("  ... и ещё упавших тестов: {0} (см. полный лог)." -f ($failures.Count - $maxShown)) -ForegroundColor DarkYellow
            }
        }
        else {
            # Если ни один тест не успел запуститься (ошибка сборки, discovery или падение test host) — показываем хвост вывода.
            $nonEmpty = @($allLines | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
            if ($nonEmpty.Count -gt 0) {
                $startIdx = [Math]::Max(0, $nonEmpty.Count - 25)
                Write-Host '  --- Последние строки вывода dotnet test ---' -ForegroundColor DarkRed
                for ($li = $startIdx; $li -lt $nonEmpty.Count; $li++) {
                    Write-Host ('    ' + $nonEmpty[$li].TrimEnd()) -ForegroundColor Gray
                }
            }
        }

        if (-not [string]::IsNullOrWhiteSpace($savedLogPath)) {
            Write-Host ("  Полный лог: {0}" -f $savedLogPath) -ForegroundColor Yellow
        }
    }

    return [pscustomobject]@{
        ExitCode    = $rc
        Passed      = $passed
        Failed      = $failed
        Skipped     = $skipped
        FailedNames = @($failures | ForEach-Object { $_.Name })
        ElapsedSec  = $sw.Elapsed.TotalSeconds
        Detail      = $summary
        LogPath     = $savedLogPath
    }
}

function Invoke-PrePrCheck {
    param(
        [Parameter(Mandatory = $true)][string]$ForkPath,
        [string]$StatePath = '',
        [string]$ProdPath = ''
    )

    $dotnet = Resolve-DotNetExe
    $results = New-Object System.Collections.Generic.List[object]
    $savedLogs = New-Object System.Collections.Generic.List[string]
    $logDir = if (-not [string]::IsNullOrWhiteSpace($StatePath)) {
        Split-Path -Path $StatePath -Parent
    }
    else {
        Join-Path $env:LOCALAPPDATA 'NetZapret-Dev'
    }

    Write-Host '============================================================' -ForegroundColor DarkCyan
    Write-Host '  Проверка ветки перед PR (1-в-1 с CI + гигиена диффа)' -ForegroundColor Cyan
    Write-Host '============================================================' -ForegroundColor DarkCyan
    Write-Host ''

    $coreBuildOk = $false
    $guiBuildOk = $false
    $appBuildOk = $false
    $appSlnPath = Join-Path (Join-Path $ForkPath 'gui') 'NetZapret.App.sln'
    $hasAppSln = Test-Path -LiteralPath $appSlnPath -PathType Leaf
    $totalSteps = if ($hasAppSln) { 8 } else { 6 }

    $buildSteps = @(
        @{ Index = 1; Key = 'core'; Name = 'Сборка ядра (Release -warnaserror)'; Args = @('build', (Join-Path $ForkPath 'NetZapret.sln'), '-c', 'Release', '-warnaserror', '--nologo', '-v', 'minimal') },
        @{ Index = 2; Key = 'gui';  Name = 'Сборка GUI WPF (Release -warnaserror)';  Args = @('build', (Join-Path (Join-Path (Join-Path $ForkPath 'gui') 'NetZapret.Gui') 'NetZapret.Gui.csproj'), '-c', 'Release', '-warnaserror', '--nologo', '-v', 'minimal') }
    )
    if ($hasAppSln) {
        $buildSteps += @{ Index = 3; Key = 'app'; Name = 'Сборка Avalonia App (Release -warnaserror)'; Args = @('build', $appSlnPath, '-c', 'Release', '-warnaserror', '--nologo', '-v', 'minimal') }
    }

    foreach ($step in $buildSteps) {
        Write-Host ("[{0}/{1}] {2}..." -f $step.Index, $totalSteps, $step.Name) -ForegroundColor Cyan
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        & $dotnet @($step.Args) | Out-Host
        $rc = $LASTEXITCODE
        $sw.Stop()
        $ok = ($rc -eq 0)
        if ($step.Key -eq 'core') { $coreBuildOk = $ok }
        if ($step.Key -eq 'gui')  { $guiBuildOk = $ok }
        if ($step.Key -eq 'app')  { $appBuildOk = $ok }
        $secText = ('{0:N1} с' -f $sw.Elapsed.TotalSeconds)
        $results.Add([pscustomobject]@{ Name = $step.Name; Ok = $ok; Skipped = $false; Detail = if ($ok) { "пройдено ($secText)" } else { "код выхода $rc ($secText)" } })
        Write-Host ''
    }

    $nextIdx = $buildSteps.Count + 1
    $testSteps = @(
        @{
            Index   = $nextIdx
            Name    = 'Тесты ядра (NetZapret.sln)'
            CanRun  = $coreBuildOk
            SkipMsg = 'пропущено: сборка ядра не прошла'
            LogFile = 'last-check-core-tests.log'
            Args    = @('test', (Join-Path $ForkPath 'NetZapret.sln'), '-c', 'Release', '--no-build', '--nologo')
        },
        @{
            Index   = $nextIdx + 1
            Name    = 'Тесты GUI WPF (gui\NetZapret.Gui.sln)'
            CanRun  = $guiBuildOk
            SkipMsg = 'пропущено: сборка GUI не прошла'
            LogFile = 'last-check-gui-tests.log'
            Args    = @('test', (Join-Path (Join-Path $ForkPath 'gui') 'NetZapret.Gui.sln'), '-c', 'Release', '--nologo')
        }
    )
    if ($hasAppSln) {
        $testSteps += @{
            Index   = $nextIdx + 2
            Name    = 'Тесты Avalonia App (gui\NetZapret.App.sln)'
            CanRun  = $appBuildOk
            SkipMsg = 'пропущено: сборка Avalonia App не прошла'
            LogFile = 'last-check-app-tests.log'
            Args    = @('test', $appSlnPath, '-c', 'Release', '--no-build', '--nologo')
        }
    }
    $testSteps += @{
        Index   = $totalSteps - 1
        Name    = 'Веб-установщик (installer\NetZapret.Installer.sln)'
        CanRun  = $true
        SkipMsg = ''
        LogFile = 'last-check-installer-tests.log'
        Args    = @('test', (Join-Path (Join-Path $ForkPath 'installer') 'NetZapret.Installer.sln'), '-c', 'Release', '-warnaserror', '--nologo')
    }

    foreach ($tStep in $testSteps) {
        Write-Host ("[{0}/{1}] {2}..." -f $tStep.Index, $totalSteps, $tStep.Name) -ForegroundColor Cyan
        if (-not $tStep.CanRun) {
            Write-Host ("  [ПРОПУСК] {0}" -f $tStep.SkipMsg) -ForegroundColor DarkYellow
            $results.Add([pscustomobject]@{ Name = $tStep.Name; Ok = $false; Skipped = $true; Detail = $tStep.SkipMsg })
            Write-Host ''
            continue
        }
        $tr = Invoke-DotNetTestWithProgress -DotNetExe $dotnet -TestArgs $tStep.Args -LogPath (Join-Path $logDir $tStep.LogFile)
        if (-not [string]::IsNullOrWhiteSpace($tr.LogPath)) {
            $savedLogs.Add($tr.LogPath)
        }
        $results.Add([pscustomobject]@{ Name = $tStep.Name; Ok = ($tr.ExitCode -eq 0); Skipped = $false; Detail = $tr.Detail })
        Write-Host ''
    }

    Write-Host ("[{0}/{0}] Гигиена git (секреты, .cmd) и аудит диффа..." -f $totalSteps) -ForegroundColor Cyan
    $hygiene = Test-GitSecretsHygiene -ForkPath $ForkPath
    $audit = Invoke-PrDiffAudit -ForkPath $ForkPath -ProdPath $ProdPath
    $gitProblems = New-Object System.Collections.Generic.List[string]
    if (-not $hygiene.Clean) {
        $gitProblems.Add('личные файлы: ' + ($hygiene.FlaggedFiles -join ', '))
    }
    foreach ($bi in @($audit.BlockingIssues)) {
        $gitProblems.Add('.cmd: ' + $bi)
    }

    if ($gitProblems.Count -eq 0) {
        $results.Add([pscustomobject]@{ Name = 'Гигиена git и .cmd'; Ok = $true; Skipped = $false; Detail = 'чисто' })
    }
    else {
        $results.Add([pscustomobject]@{ Name = 'Гигиена git и .cmd'; Ok = $false; Skipped = $false; Detail = ($gitProblems -join '; ') })
    }

    foreach ($w in @($audit.Warnings)) {
        Write-Host ("  [ВНИМАНИЕ] {0}" -f $w) -ForegroundColor Yellow
    }
    foreach ($a in @($audit.Advisories)) {
        Write-Host ("  [СОВЕТ]    {0}" -f $a) -ForegroundColor DarkCyan
    }

    Write-Host ''
    Write-Host '--- Итог проверки перед PR ---' -ForegroundColor DarkCyan
    $failedCount = 0
    foreach ($r in $results) {
        if ($r.Ok) {
            Write-Host ("  [ОК]      {0} — {1}" -f $r.Name, $r.Detail) -ForegroundColor Green
        }
        elseif ($r.Skipped) {
            $failedCount++
            Write-Host ("  [ПРОПУСК] {0} — {1}" -f $r.Name, $r.Detail) -ForegroundColor DarkYellow
        }
        else {
            $failedCount++
            Write-Host ("  [ОШИБКА]  {0} — {1}" -f $r.Name, $r.Detail) -ForegroundColor Red
        }
    }
    Write-Host ("  Ветка: {0} | Изменённых файлов в ветке/рабочей копии: {1}" -f $(if ($audit.Branch) { $audit.Branch } else { '?' }), $audit.ChangedFilesCount) -ForegroundColor DarkGray
    if ($savedLogs.Count -gt 0) {
        Write-Host '  Полные логи ошибок:' -ForegroundColor Yellow
        foreach ($lp in $savedLogs) {
            Write-Host ("    {0}" -f $lp) -ForegroundColor Yellow
        }
    }
    Write-Host ''

    if ($failedCount -eq 0) {
        Write-Host '[ГОТОВО] Все проверки перед PR (CI + гигиена) пройдены.' -ForegroundColor Green
        return 0
    }
    Write-Host ("[ВНИМАНИЕ] Не пройдено проверок: {0}. Разберите ошибки выше перед отправкой PR." -f $failedCount) -ForegroundColor Red
    return 1
}

function Invoke-MenuAction {
    param(
        [Parameter(Mandatory = $true)][string]$ScriptPath,
        [Parameter(Mandatory = $true)][string]$MenuChoice,
        [Parameter(Mandatory = $true)][hashtable]$ActionParams,
        [switch]$NeedsAdmin
    )
    if ($NeedsAdmin -and (-not (Test-IsAdministrator))) {
        # Передаём управление одному повышенному окну меню и закрываем текущее, чтобы не плодить два окна и не ждать -Wait.
        $handoff = @{
            Target        = 'menu'
            InitialAction = $MenuChoice
            Configuration = $Configuration
            Ui            = $Ui
            ForkRoot      = [string]$ActionParams['ForkRoot']
            StateFile     = [string]$ActionParams['StateFile']
        }
        if ($ActionParams.ContainsKey('ProdDir') -and -not [string]::IsNullOrWhiteSpace([string]$ActionParams['ProdDir'])) {
            $handoff['ProdDir'] = [string]$ActionParams['ProdDir']
        }
        $code = Invoke-ElevatedAction -ScriptPath $ScriptPath -ParamMap $handoff -Detached
        if ($code -eq 0) {
            exit 0
        }
        Write-Host 'Повышение прав отменено.' -ForegroundColor Yellow
        Read-Host 'Нажмите Enter для возврата в меню' | Out-Null
        return
    }

    try {
        $t = [string]$ActionParams['Target']
        $forkP = [string]$ActionParams['ForkRoot']
        $stateP = [string]$ActionParams['StateFile']
        $localP = Join-Path (Split-Path -Path $stateP -Parent) 'nz-dev.local.json'
        $expProd = if ($ActionParams.ContainsKey('ProdDir')) { [string]$ActionParams['ProdDir'] } else { '' }

        if ($t -eq 'fork') {
            $prodRes = Resolve-ProdRoot -ExplicitProdDir $expProd -ForkPath $forkP -LocalConfigPath $localP
            Assert-DistinctRoots -ProdPath $prodRes.Path -ForkPath $forkP
            Invoke-SwitchToFork `
                -ProdPath $prodRes.Path `
                -ForkPath $forkP `
                -StatePath $stateP `
                -ScriptPath $ScriptPath `
                -Config ([string]$ActionParams['Configuration']) `
                -LaunchMode ([string]$ActionParams['Mode']) `
                -WdMinutes $WatchdogMinutes `
                -UiKind $Ui `
                -SkipBuild:$NoBuild `
                -SkipSyncConfig:([bool]$ActionParams['NoSyncConfig']) `
                -SkipRollback:$NoRollback `
                -ForceStop:$Force
        }
        elseif ($t -eq 'prod') {
            $prodRes = Resolve-ProdRoot -ExplicitProdDir $expProd -ForkPath $forkP -LocalConfigPath $localP
            Assert-DistinctRoots -ProdPath $prodRes.Path -ForkPath $forkP
            Invoke-SwitchToProd `
                -ProdPath $prodRes.Path `
                -ForkPath $forkP `
                -StatePath $stateP `
                -LaunchMode ([string]$ActionParams['Mode']) `
                -ForceStop:$Force
        }
    }
    catch {
        Write-Host ('[ОШИБКА] ' + $_.Exception.Message) -ForegroundColor Red
    }

    Write-Host ''
    Read-Host 'Нажмите Enter для возврата в меню' | Out-Null
}

function Invoke-InteractiveMenu {
    param(
        [Parameter(Mandatory = $true)][string]$ScriptPath,
        [Parameter(Mandatory = $true)][string]$ForkPath,
        [Parameter(Mandatory = $true)][string]$StatePath,
        [Parameter(Mandatory = $true)][string]$LocalCfgPath,
        [string]$InitialProdDir = '',
        [string]$PendingAction = ''
    )
    $currentProdOverride = $InitialProdDir
    $queuedChoice = $PendingAction

    while ($true) {
        try { Clear-Host } catch {}
        $snap = Get-SwitcherSnapshot -ForkPath $ForkPath -StatePath $StatePath -LocalCfgPath $LocalCfgPath -ExplicitProdDir $currentProdOverride
        Write-StatusSummary -Snap $snap

        if (-not [string]::IsNullOrWhiteSpace($queuedChoice)) {
            $choice = $queuedChoice
            $queuedChoice = ''
            Write-Host ''
            Write-Host ("Выполняется выбранный пункт [{0}]..." -f $choice) -ForegroundColor Cyan
            Write-Host ''
        }
        else {
            Write-Host ''
            Write-Host '  -- Живая проверка ветки ----------------------------------' -ForegroundColor DarkCyan
            Write-Host '  1. Запустить FORK с окном    (сборка + копия настроек Prod)'
            Write-Host '  2. Запустить FORK в трее     (сборка + копия настроек Prod)'
            Write-Host '  3. Запустить FORK как есть   (сборка без переноса настроек Prod)'
            Write-Host '  4. Вернуться на PROD         (настройки Prod не меняются)'
            Write-Host ''
            Write-Host '  -- Тесты и качество PR -----------------------------------' -ForegroundColor DarkCyan
            Write-Host '  5. Проверка перед PR         (-warnaserror, тесты, секреты в git)'
            Write-Host '  6. Очистить конфиги FORK     (только удаляет файлы, без запуска)'
            Write-Host ''
            Write-Host '  -- Сервис ------------------------------------------------' -ForegroundColor DarkCyan
            Write-Host '  7. Остановить фонового сторожа'
            Write-Host '  8. Указать папку Prod вручную'
            Write-Host '  9. Обновить статус'
            Write-Host '  0. Выход'
            Write-Host '------------------------------------------------------------' -ForegroundColor DarkGray
            Write-Host '  Личные конфиги Prod копируются только в gitignored-папки форка.' -ForegroundColor DarkGray
            Write-Host ''

            $choice = (Read-Host 'Выберите действие [0-9]').Trim()
            Write-Host ''
        }

        switch ($choice) {
            '1' {
                $p = @{ Target = 'fork'; Mode = 'window'; Configuration = $Configuration; ForkRoot = $ForkPath; StateFile = $StatePath; NoSyncConfig = $false }
                if ($currentProdOverride) { $p['ProdDir'] = $currentProdOverride }
                Invoke-MenuAction -ScriptPath $ScriptPath -MenuChoice '1' -ActionParams $p -NeedsAdmin
            }
            '2' {
                $p = @{ Target = 'fork'; Mode = 'tray'; Configuration = $Configuration; ForkRoot = $ForkPath; StateFile = $StatePath; NoSyncConfig = $false }
                if ($currentProdOverride) { $p['ProdDir'] = $currentProdOverride }
                Invoke-MenuAction -ScriptPath $ScriptPath -MenuChoice '2' -ActionParams $p -NeedsAdmin
            }
            '3' {
                $p = @{ Target = 'fork'; Mode = 'window'; Configuration = $Configuration; ForkRoot = $ForkPath; StateFile = $StatePath; NoSyncConfig = $true }
                if ($currentProdOverride) { $p['ProdDir'] = $currentProdOverride }
                Invoke-MenuAction -ScriptPath $ScriptPath -MenuChoice '3' -ActionParams $p -NeedsAdmin
            }
            '4' {
                $p = @{ Target = 'prod'; Mode = 'tray'; ForkRoot = $ForkPath; StateFile = $StatePath }
                if ($currentProdOverride) { $p['ProdDir'] = $currentProdOverride }
                Invoke-MenuAction -ScriptPath $ScriptPath -MenuChoice '4' -ActionParams $p -NeedsAdmin
            }
            '5' {
                try {
                    $prodForCheck = if ($snap.ProdInfo) { $snap.ProdInfo.Path } else { '' }
                    [void](Invoke-PrePrCheck -ForkPath $ForkPath -StatePath $StatePath -ProdPath $prodForCheck)
                }
                catch {
                    Write-Host ('[ОШИБКА] ' + $_.Exception.Message) -ForegroundColor Red
                }
                Read-Host 'Нажмите Enter для возврата в меню' | Out-Null
            }
            '6' {
                if ($snap.ActiveKind -eq 'fork') {
                    Write-Host 'Сначала вернитесь на Prod (пункт 4), чтобы не сбрасывать конфиг работающего форка.' -ForegroundColor Yellow
                    Read-Host 'Нажмите Enter для возврата в меню' | Out-Null
                    continue
                }
                $confirm = (Read-Host 'Удалить личные gitignored-конфиги в папке форка? Prod не трогается [y/N]').Trim()
                if ($confirm -iin @('y', 'yes', 'д', 'да')) {
                    $withMods = (Read-Host 'Удалить также установленные моды и пользовательские темы форка? [y/N]').Trim()
                    $incMods = ($withMods -iin @('y', 'yes', 'д', 'да'))
                    try {
                        $res = Reset-ForkConfig -ForkPath $ForkPath -IncludeMods:$incMods
                        Write-Host ("[ГОТОВО] Удалено файлов: {0}, папок: {1} (Prod не затронут)." -f $res.RemovedFiles.Count, $res.RemovedDirs.Count) -ForegroundColor Green
                    }
                    catch {
                        Write-Host ('[ОШИБКА] ' + $_.Exception.Message) -ForegroundColor Red
                    }
                    Read-Host 'Нажмите Enter для возврата в меню' | Out-Null
                }
            }
            '7' {
                $stopped = Stop-OldWatchdog -StatePath $StatePath
                if ($stopped) {
                    Write-Host '[ГОТОВО] Фоновый сторож остановлен.' -ForegroundColor Green
                }
                else {
                    Write-Host '[ИНФО] Активный сторож не найден.' -ForegroundColor DarkGray
                }
                Read-Host 'Нажмите Enter для возврата в меню' | Out-Null
            }
            '8' {
                $inputPath = (Read-Host 'Введите путь к установленному Prod NetZapret (можно перетащить папку сюда)').Trim().Trim('"')
                if (-not [string]::IsNullOrWhiteSpace($inputPath)) {
                    try {
                        $res = Resolve-ProdRoot -ExplicitProdDir $inputPath -ForkPath $ForkPath -LocalConfigPath $LocalCfgPath -SaveProdDir
                        $currentProdOverride = $res.Path
                        Write-Host ("[ГОТОВО] Путь к Prod сохранён: {0}" -f $res.Path) -ForegroundColor Green
                    }
                    catch {
                        Write-Host ('[ОШИБКА] ' + $_.Exception.Message) -ForegroundColor Red
                    }
                    Read-Host 'Нажмите Enter для возврата в меню' | Out-Null
                }
            }
            '9' {
                continue
            }
            '0' {
                return
            }
            'q' {
                return
            }
            default {
                Write-Host 'Неизвестный пункт. Введите цифру от 0 до 9.' -ForegroundColor Yellow
                Start-Sleep -Milliseconds 900
            }
        }
    }
}

# --- Главная точка входа ---

$resolvedFork = Resolve-ForkRoot -ScriptDir $PSScriptRoot -ExplicitForkRoot $ForkRoot
$resolvedState = Resolve-StateFile -ScriptDir $PSScriptRoot -ExplicitStateFile $StateFile
$localCfgPath = Join-Path (Split-Path -Path $resolvedState -Parent) 'nz-dev.local.json'

if ($Target -eq 'menu') {
    Invoke-InteractiveMenu -ScriptPath $PSCommandPath -ForkPath $resolvedFork -StatePath $resolvedState -LocalCfgPath $localCfgPath -InitialProdDir $ProdDir -PendingAction $InitialAction
    exit 0
}

if ($Target -eq 'watchdog') {
    $prodInfo = Resolve-ProdRoot -ExplicitProdDir $ProdDir -ForkPath $resolvedFork -LocalConfigPath $localCfgPath
    Invoke-WatchdogLoop -ProdPath $prodInfo.Path -ForkPath $resolvedFork -StatePath $resolvedState -ExpectedPid $WatchPid -ExpectedOpId $OpId -Minutes $WatchdogMinutes -UiKind $Ui
    exit 0
}

if ($Target -eq 'stop-watchdog') {
    $stopped = Stop-OldWatchdog -StatePath $resolvedState
    if ($stopped) {
        Write-Host '[ГОТОВО] Фоновый сторож остановлен.'
    }
    else {
        Write-Host '[ИНФО] Активный фоновый сторож не найден.'
    }
    Exit-WithInteractivePause -Code 0 -IsInteractive:$Interactive
}

if ($Target -eq 'reset-config') {
    try {
        $stObj = Read-JsonSafe -Path $resolvedState
        $forkActive = ($stObj -and ([string](Get-PropSafe $stObj 'active' '') -eq 'fork') -and ([string](Get-PropSafe $stObj 'state' '') -eq 'ready'))
        if ($forkActive -and (-not $DryRun) -and (-not $Force)) {
            throw 'Сейчас активен форк NetZapret. Сначала вернитесь на Prod (-Target prod) или передайте -Force.'
        }

        $res = Reset-ForkConfig -ForkPath $resolvedFork -IncludeMods:$IncludeMods -DryRun:$DryRun
        $prefix = if ($DryRun) { '[ПРОБА] Будет удалено' } else { '[ГОТОВО] Удалено' }
        Write-Host ("{0}: файлов — {1}, папок — {2} (IncludeMods={3}, Prod не затронут)." -f $prefix, $res.RemovedFiles.Count, $res.RemovedDirs.Count, $res.IncludeMods)
        foreach ($rf in $res.RemovedFiles) { Write-Host ('  - ' + $rf) }
        foreach ($rd in $res.RemovedDirs)  { Write-Host ('  - ' + $rd + '\') }
        $gitCheck = Get-GitSummary -RepoPath $resolvedFork
        Write-Host ("Статус git форка: {0} изменённых/неотслеживаемых" -f $gitCheck.Porcelain.Count)
        Exit-WithInteractivePause -Code 0 -IsInteractive:$Interactive
    }
    catch {
        Write-Host ('[ОШИБКА] ' + $_.Exception.Message) -ForegroundColor Red
        Exit-WithInteractivePause -Code 1 -IsInteractive:$Interactive
    }
}

if ($Target -eq 'status') {
    $snap = Get-SwitcherSnapshot -ForkPath $resolvedFork -StatePath $resolvedState -LocalCfgPath $localCfgPath -ExplicitProdDir $ProdDir -DoSaveProdDir:$SaveProdDir
    Write-StatusSummary -Snap $snap
    exit 0
}

if ($Target -eq 'check') {
    try {
        $prodForCheck = ''
        try {
            $pInfo = Resolve-ProdRoot -ExplicitProdDir $ProdDir -ForkPath $resolvedFork -LocalConfigPath $localCfgPath
            if ($pInfo) { $prodForCheck = $pInfo.Path }
        }
        catch {
        }
        $checkCode = Invoke-PrePrCheck -ForkPath $resolvedFork -StatePath $resolvedState -ProdPath $prodForCheck
        Exit-WithInteractivePause -Code $checkCode -IsInteractive:$Interactive
    }
    catch {
        Write-Host ('[ОШИБКА] ' + $_.Exception.Message) -ForegroundColor Red
        Exit-WithInteractivePause -Code 1 -IsInteractive:$Interactive
    }
}

# Мутирующие цели: fork / prod
$prodResolved = Resolve-ProdRoot -ExplicitProdDir $ProdDir -ForkPath $resolvedFork -LocalConfigPath $localCfgPath -SaveProdDir:$SaveProdDir
Assert-DistinctRoots -ProdPath $prodResolved.Path -ForkPath $resolvedFork

if ($DryRun) {
    Write-Host ("[ПРОБА] Target={0} Ui={1} Configuration={2} Mode={3} WatchdogMinutes={4}" -f $Target, $Ui, $Configuration, $Mode, $WatchdogMinutes)
    Write-Host ("[ПРОБА] Prod={0} ({1})" -f $prodResolved.Path, $prodResolved.Source)
    Write-Host ("[ПРОБА] Fork={0}" -f $resolvedFork)
    Write-Host ("[ПРОБА] ForkExe={0}" -f (Get-ForkExePath -ForkPath $resolvedFork -UiKind $Ui))
    Write-Host ("[ПРОБА] StateFile={0}" -f $resolvedState)
    if ($Target -eq 'fork') {
        Sync-ProdToFork -ProdPath $prodResolved.Path -ForkPath $resolvedFork -NoSyncConfig:$NoSyncConfig -DryRun | Out-Null
    }
    else {
        Write-Host ('[ПРОБА] Будет остановлен форк и запущен {0} --tray без изменения конфигов Prod.' -f (Resolve-ProdExePath -ProdPath $prodResolved.Path))
    }
    $gitNow = Get-GitSummary -RepoPath $resolvedFork
    Write-Host ("[ПРОБА] Изменений в git форка: {0}" -f $gitNow.Porcelain.Count)
    exit 0
}

Ensure-Elevated -ScriptPath $PSCommandPath -BoundParams $PSBoundParameters -TargetValue $Target

try {
    if ($Target -eq 'fork') {
        Invoke-SwitchToFork `
            -ProdPath $prodResolved.Path `
            -ForkPath $resolvedFork `
            -StatePath $resolvedState `
            -ScriptPath $PSCommandPath `
            -Config $Configuration `
            -LaunchMode $Mode `
            -WdMinutes $WatchdogMinutes `
            -UiKind $Ui `
            -SkipBuild:$NoBuild `
            -SkipSyncConfig:$NoSyncConfig `
            -SkipRollback:$NoRollback `
            -ForceStop:$Force
        Exit-WithInteractivePause -Code 0 -IsInteractive:$Interactive
    }

    if ($Target -eq 'prod') {
        Invoke-SwitchToProd `
            -ProdPath $prodResolved.Path `
            -ForkPath $resolvedFork `
            -StatePath $resolvedState `
            -LaunchMode $Mode `
            -ForceStop:$Force
        Exit-WithInteractivePause -Code 0 -IsInteractive:$Interactive
    }
}
catch {
    Write-Host ('[ОШИБКА] ' + $_.Exception.Message) -ForegroundColor Red
    Exit-WithInteractivePause -Code 1 -IsInteractive:$Interactive
}
