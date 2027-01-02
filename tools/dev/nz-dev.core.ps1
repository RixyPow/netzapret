# Библиотека чистых функций переключателя Prod <-> Fork для NetZapret.
# Совместима со встроенным Windows PowerShell 5.1; без зашитых локальных путей.

Set-StrictMode -Version Latest

function Get-NetZapretProcessNames {
    # Полный список процессов, которые удерживают файлы в build\, драйверы WinDivert/Wintun или порты.
    return @('NetZapret', 'NetZapret.App', 'sing-box', 'winws2', 'dnscrypt-proxy', 'tg-ws-proxy')
}

function Get-CanonicalPath {
    param([Parameter(Mandatory = $true)][string]$Path)
    return [System.IO.Path]::GetFullPath($Path).TrimEnd('\')
}

function Get-PropSafe {
    param(
        [object]$Obj,
        [string]$Name,
        [object]$Default = $null
    )
    if ($null -eq $Obj) { return $Default }
    $p = $Obj.PSObject.Properties[$Name]
    if ($null -eq $p) { return $Default }
    return $p.Value
}

function Test-CanonicalSameOrNested {
    param(
        [Parameter(Mandatory = $true)][string]$PathA,
        [Parameter(Mandatory = $true)][string]$PathB
    )
    $a = Get-CanonicalPath $PathA
    $b = Get-CanonicalPath $PathB
    if ($a.Equals($b, [System.StringComparison]::OrdinalIgnoreCase)) {
        return $true
    }
    if ($a.StartsWith($b + '\', [System.StringComparison]::OrdinalIgnoreCase)) {
        return $true
    }
    if ($b.StartsWith($a + '\', [System.StringComparison]::OrdinalIgnoreCase)) {
        return $true
    }
    return $false
}

function Assert-DistinctRoots {
    param(
        [Parameter(Mandatory = $true)][string]$ProdPath,
        [Parameter(Mandatory = $true)][string]$ForkPath
    )
    if (Test-CanonicalSameOrNested -PathA $ProdPath -PathB $ForkPath) {
        throw "Сработала защита от самокопирования: Prod ('$ProdPath') и корень форка ('$ForkPath') совпадают или вложены друг в друга."
    }
}

function Write-Utf8NoBomJson {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][object]$Data
    )
    $parent = Split-Path -Path $Path -Parent
    if ($parent -and -not (Test-Path -LiteralPath $parent)) {
        New-Item -ItemType Directory -Path $parent -Force | Out-Null
    }
    $json = $Data | ConvertTo-Json -Depth 10
    # Пишем через временный файл и атомарную подмену, чтобы фоновый сторож не прочитал полузаписанный JSON.
    $tmp = $Path + '.' + [guid]::NewGuid().ToString('N').Substring(0, 8) + '.tmp'
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    try {
        [System.IO.File]::WriteAllText($tmp, $json, $utf8NoBom)
        Move-Item -LiteralPath $tmp -Destination $Path -Force
    }
    finally {
        if (Test-Path -LiteralPath $tmp) {
            Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue
        }
    }
}

function Read-JsonSafe {
    param([Parameter(Mandatory = $true)][string]$Path)
    if (-not (Test-Path -LiteralPath $Path)) {
        return $null
    }
    # Супервизор обновляет supervisor.state.json атомарной подменой; короткий повтор переживает гонку чтения.
    for ($attempt = 0; $attempt -lt 4; $attempt++) {
        try {
            $raw = [System.IO.File]::ReadAllText($Path, [System.Text.Encoding]::UTF8)
            return ($raw | ConvertFrom-Json)
        }
        catch {
            if ($attempt -lt 3) {
                Start-Sleep -Milliseconds 30
            }
        }
    }
    return $null
}

function Resolve-DotNetExe {
    $cmd = Get-Command 'dotnet' -ErrorAction SilentlyContinue
    if ($cmd -and -not [string]::IsNullOrWhiteSpace($cmd.Source)) {
        return $cmd.Source
    }
    $fallback = Join-Path (Join-Path $env:ProgramFiles 'dotnet') 'dotnet.exe'
    if (Test-Path -LiteralPath $fallback -PathType Leaf) {
        return $fallback
    }
    throw 'Не найден .NET SDK (dotnet.exe). Установите .NET 10 SDK x64 и повторите попытку.'
}

function Get-RepoVersion {
    param([Parameter(Mandatory = $true)][string]$ForkPath)
    $propsPath = Join-Path $ForkPath 'Directory.Build.props'
    if (-not (Test-Path -LiteralPath $propsPath -PathType Leaf)) {
        return ''
    }
    try {
        [xml]$xml = [System.IO.File]::ReadAllText($propsPath, [System.Text.Encoding]::UTF8)
        $nodes = $xml.SelectNodes('//PropertyGroup/Version')
        if ($nodes -and $nodes.Count -gt 0) {
            return ([string]$nodes[0].InnerText).Trim()
        }
    }
    catch {
    }
    return ''
}

function Get-ExeProductVersion {
    param([Parameter(Mandatory = $true)][string]$ExePath)
    if (-not (Test-Path -LiteralPath $ExePath -PathType Leaf)) {
        return $null
    }
    try {
        $info = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($ExePath)
        $ver = [string]$info.ProductVersion
        if (-not [string]::IsNullOrWhiteSpace($ver)) {
            # Убираем суффикс коммита (+sha), который добавляет SDK при сборке.
            $plusIdx = $ver.IndexOf('+')
            if ($plusIdx -gt 0) {
                $ver = $ver.Substring(0, $plusIdx)
            }
            return $ver.Trim()
        }
        if (-not [string]::IsNullOrWhiteSpace($info.FileVersion)) {
            return ([string]$info.FileVersion).Trim()
        }
    }
    catch {
    }
    return $null
}

function Update-BuildNumber {
    param(
        [Parameter(Mandatory = $true)][string]$BuildDir,
        [string]$RepoVersion = ''
    )
    if (-not (Test-Path -LiteralPath $BuildDir)) {
        New-Item -ItemType Directory -Path $BuildDir -Force | Out-Null
    }
    $counterPath = Join-Path $BuildDir 'build-number.txt'
    $versionPath = Join-Path $BuildDir 'build-version.txt'
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)

    $prevVersion = ''
    if (Test-Path -LiteralPath $versionPath -PathType Leaf) {
        $prevVersion = ([System.IO.File]::ReadAllText($versionPath, [System.Text.Encoding]::UTF8)).Trim()
    }

    $wasReset = $false
    $num = 1
    if (-not [string]::IsNullOrWhiteSpace($RepoVersion) -and -not [string]::IsNullOrWhiteSpace($prevVersion) -and ($prevVersion -ne $RepoVersion)) {
        # При росте версии в Directory.Build.props счётчик начинается заново с #1, иначе тянется от прошлой ветки/версии.
        $num = 1
        $wasReset = $true
    }
    elseif (Test-Path -LiteralPath $counterPath -PathType Leaf) {
        $rawNum = ([System.IO.File]::ReadAllText($counterPath, [System.Text.Encoding]::UTF8)).Trim()
        $parsed = 0
        if ([int]::TryParse($rawNum, [ref]$parsed) -and $parsed -ge 0) {
            $num = $parsed + 1
        }
    }

    [System.IO.File]::WriteAllText($counterPath, ([string]$num), $utf8NoBom)
    if (-not [string]::IsNullOrWhiteSpace($RepoVersion)) {
        [System.IO.File]::WriteAllText($versionPath, $RepoVersion, $utf8NoBom)
    }

    return [pscustomobject]@{
        Number  = $num
        Version = $RepoVersion
        Reset   = $wasReset
    }
}

function Resolve-ForkRoot {
    param(
        [Parameter(Mandatory = $true)][string]$ScriptDir,
        [string]$ExplicitForkRoot = ''
    )
    $candidates = New-Object System.Collections.Generic.List[string]
    if (-not [string]::IsNullOrWhiteSpace($ExplicitForkRoot)) {
        $candidates.Add($ExplicitForkRoot)
    }
    else {
        # Скрипт штатно живёт в tools\dev\ (два уровня ниже корня), но умеет находить корень и при внешнем вызове.
        $parent1 = Split-Path -Path $ScriptDir -Parent
        if ($parent1) {
            $parent2 = Split-Path -Path $parent1 -Parent
            if ($parent2) {
                $candidates.Add($parent2)
            }
            $candidates.Add($parent1)
            $candidates.Add((Join-Path $parent1 'netzapret'))
        }
    }

    foreach ($cand in $candidates) {
        if ([string]::IsNullOrWhiteSpace($cand)) { continue }
        $marker = Join-Path (Join-Path $cand 'config') 'rules.yaml'
        $sln = Join-Path $cand 'NetZapret.sln'
        if ((Test-Path -LiteralPath $marker -PathType Leaf) -and (Test-Path -LiteralPath $sln -PathType Leaf)) {
            return (Get-CanonicalPath $cand)
        }
    }

    throw 'Не удалось найти корень репозитория NetZapret (ожидаются NetZapret.sln и config\rules.yaml). Передайте -ForkRoot явно.'
}

function Resolve-StateFile {
    param(
        [Parameter(Mandatory = $true)][string]$ScriptDir,
        [string]$ExplicitStateFile = ''
    )
    if (-not [string]::IsNullOrWhiteSpace($ExplicitStateFile)) {
        return (Get-CanonicalPath $ExplicitStateFile)
    }
    # Храним состояние вне рабочей копии, чтобы никогда не мусорить в репозитории.
    $localApp = Join-Path $env:LOCALAPPDATA 'NetZapret-Dev'
    return (Join-Path $localApp 'nz-dev.lock.json')
}

function Resolve-ProdExePath {
    param([Parameter(Mandatory = $true)][string]$ProdPath)
    $direct = Join-Path $ProdPath 'NetZapret.exe'
    if (Test-Path -LiteralPath $direct -PathType Leaf) {
        return $direct
    }
    $inBuild = Join-Path (Join-Path $ProdPath 'build') 'NetZapret.exe'
    if (Test-Path -LiteralPath $inBuild -PathType Leaf) {
        return $inBuild
    }
    return $direct
}

function Resolve-ProdEnginesDir {
    param([Parameter(Mandatory = $true)][string]$ProdPath)
    $direct = Join-Path $ProdPath 'engines'
    if (Test-Path -LiteralPath $direct -PathType Container) {
        return $direct
    }
    $inBuild = Join-Path (Join-Path $ProdPath 'build') 'engines'
    if (Test-Path -LiteralPath $inBuild -PathType Container) {
        return $inBuild
    }
    return $direct
}

function Resolve-InstallRootCandidate {
    param([string]$Dir)
    if ([string]::IsNullOrWhiteSpace($Dir)) { return $null }
    $trimmed = $Dir.Trim().Trim('"')
    # Сетевые UNC-пути исключаем: драйверы WinDivert/Wintun и самообновление с ними не работают.
    if ($trimmed.StartsWith('\\')) { return $null }
    if (-not (Test-Path -LiteralPath $trimmed -PathType Container)) { return $null }

    $directExe = Join-Path $trimmed 'NetZapret.exe'
    $buildExe = Join-Path (Join-Path $trimmed 'build') 'NetZapret.exe'
    $rules = Join-Path (Join-Path $trimmed 'config') 'rules.yaml'
    if ((Test-Path -LiteralPath $rules -PathType Leaf) -and
        ((Test-Path -LiteralPath $directExe -PathType Leaf) -or (Test-Path -LiteralPath $buildExe -PathType Leaf))) {
        return $trimmed
    }

    # Если передали подпапку build\ от репозитория (где лежит NetZapret.exe, а config\ этажом выше), поднимаемся к корню.
    if (Test-Path -LiteralPath $directExe -PathType Leaf) {
        $parent = Split-Path -Path $trimmed -Parent
        if (-not [string]::IsNullOrWhiteSpace($parent) -and (Test-Path -LiteralPath $parent -PathType Container)) {
            $parentRules = Join-Path (Join-Path $parent 'config') 'rules.yaml'
            $parentBuildExe = Join-Path (Join-Path $parent 'build') 'NetZapret.exe'
            if ((Test-Path -LiteralPath $parentRules -PathType Leaf) -and (Test-Path -LiteralPath $parentBuildExe -PathType Leaf)) {
                return $parent
            }
        }
    }

    return $null
}

function Test-InstallRoot {
    param(
        [string]$Dir,
        [Parameter(Mandatory = $true)][string]$ForkPath
    )
    $resolved = Resolve-InstallRootCandidate -Dir $Dir
    if ([string]::IsNullOrWhiteSpace($resolved)) { return $false }
    if (Test-CanonicalSameOrNested -PathA $resolved -PathB $ForkPath) {
        return $false
    }
    return $true
}

function Resolve-ProdRoot {
    param(
        [string]$ExplicitProdDir = '',
        [Parameter(Mandatory = $true)][string]$ForkPath,
        [Parameter(Mandatory = $true)][string]$LocalConfigPath,
        [switch]$SaveProdDir
    )
    $probed = New-Object System.Collections.Generic.List[string]
    $foundPath = $null
    $foundSource = $null

    $script:lastResolvedCandidate = $null
    function Try-Candidate([string]$candDir, [string]$sourceLabel) {
        $script:lastResolvedCandidate = $null
        if ([string]::IsNullOrWhiteSpace($candDir)) { return $false }
        $expanded = [Environment]::ExpandEnvironmentVariables($candDir.Trim().Trim('"'))
        $probed.Add("${sourceLabel}: $expanded")
        $norm = Resolve-InstallRootCandidate -Dir $expanded
        if (-not [string]::IsNullOrWhiteSpace($norm) -and (-not (Test-CanonicalSameOrNested -PathA $norm -PathB $ForkPath))) {
            $script:lastResolvedCandidate = Get-CanonicalPath $norm
            return $true
        }
        return $false
    }

    # 1. Явный параметр командной строки
    if (-not [string]::IsNullOrWhiteSpace($ExplicitProdDir)) {
        $expExplicit = [Environment]::ExpandEnvironmentVariables($ExplicitProdDir.Trim().Trim('"'))
        if (Test-CanonicalSameOrNested -PathA $expExplicit -PathB $ForkPath) {
            throw "Сработала защита от самокопирования: указанный -ProdDir ('$expExplicit') совпадает с корнем форка ('$ForkPath') или вложен в него."
        }
        if (Try-Candidate $ExplicitProdDir 'параметр -ProdDir') {
            $foundPath = $script:lastResolvedCandidate
            $foundSource = 'параметр -ProdDir'
        }
        else {
            throw "Указанный -ProdDir '$expExplicit' не похож на установку NetZapret (нужны NetZapret.exe или build\NetZapret.exe и config\rules.yaml)."
        }
    }

    # 2. Переменная окружения NZ_PROD_DIR
    if (-not $foundPath -and -not [string]::IsNullOrWhiteSpace($env:NZ_PROD_DIR)) {
        if (Try-Candidate $env:NZ_PROD_DIR 'переменная NZ_PROD_DIR') {
            $foundPath = $script:lastResolvedCandidate
            $foundSource = 'переменная NZ_PROD_DIR'
        }
    }

    # 3. Сохранённый локальный конфиг в %LOCALAPPDATA%\NetZapret-Dev\
    if (-not $foundPath -and (Test-Path -LiteralPath $LocalConfigPath -PathType Leaf)) {
        $localCfg = Read-JsonSafe -Path $LocalConfigPath
        $saved = [string](Get-PropSafe $localCfg 'prodDir' '')
        if (-not [string]::IsNullOrWhiteSpace($saved)) {
            if (Try-Candidate $saved 'сохранённый путь') {
                $foundPath = $script:lastResolvedCandidate
                $foundSource = 'сохранённый путь'
            }
        }
    }

    # 4. Реестр установленных программ (установщик NetZapret-Setup.exe)
    if (-not $foundPath) {
        $regRoots = @(
            'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*',
            'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*',
            'HKLM:\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*'
        )
        foreach ($regRoot in $regRoots) {
            if ($foundPath) { break }
            $items = Get-ItemProperty -Path $regRoot -ErrorAction SilentlyContinue | Where-Object {
                $_.PSObject.Properties['DisplayName'] -and ([string]$_.DisplayName -like '*NetZapret*')
            }
            foreach ($item in $items) {
                $loc = [string](Get-PropSafe $item 'InstallLocation' '')
                if (-not [string]::IsNullOrWhiteSpace($loc)) {
                    if (Try-Candidate $loc 'реестр Uninstall') {
                        $foundPath = $script:lastResolvedCandidate
                        $foundSource = 'реестр Uninstall'
                        break
                    }
                }
                $iconRaw = [string](Get-PropSafe $item 'DisplayIcon' '')
                if (-not [string]::IsNullOrWhiteSpace($iconRaw)) {
                    $iconClean = $iconRaw.Split(',')[0].Trim().Trim('"')
                    $iconDir = Split-Path -Path $iconClean -Parent
                    if ($iconDir -and (Try-Candidate $iconDir 'реестр DisplayIcon')) {
                        $foundPath = $script:lastResolvedCandidate
                        $foundSource = 'реестр DisplayIcon'
                        break
                    }
                }
            }
        }
    }

    # 5. Планировщик задач Windows (находит автозапуск независимо от имени задачи)
    if (-not $foundPath -and (Get-Command Get-ScheduledTask -ErrorAction SilentlyContinue)) {
        try {
            $tasks = Get-ScheduledTask -ErrorAction SilentlyContinue
            foreach ($t in $tasks) {
                if ($foundPath) { break }
                if (-not $t.Actions) { continue }
                foreach ($act in $t.Actions) {
                    $execRaw = [string](Get-PropSafe $act 'Execute' '')
                    if ([string]::IsNullOrWhiteSpace($execRaw)) { continue }
                    $execExp = [Environment]::ExpandEnvironmentVariables($execRaw.Trim().Trim('"'))
                    if ([System.IO.Path]::GetFileName($execExp) -ieq 'NetZapret.exe') {
                        $taskDir = Split-Path -Path $execExp -Parent
                        if (Try-Candidate $taskDir ('Планировщик: ' + $t.TaskName)) {
                            $foundPath = $script:lastResolvedCandidate
                            $foundSource = 'Планировщик: ' + $t.TaskName
                            break
                        }
                    }
                }
            }
        }
        catch {
            $probed.Add('Планировщик: ошибка опроса')
        }
    }

    # 6. Ярлыки на Рабочем столе и в меню «Пуск» (учитывает перенос папок OneDrive)
    if (-not $foundPath) {
        $lnkDirs = @(
            @(
                [Environment]::GetFolderPath('Desktop'),
                [Environment]::GetFolderPath('Programs'),
                [Environment]::GetFolderPath('CommonPrograms')
            ) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) -and (Test-Path -LiteralPath $_) }
        )

        if ($lnkDirs.Count -gt 0) {
            $wsh = $null
            try {
                $wsh = New-Object -ComObject WScript.Shell
                foreach ($ld in $lnkDirs) {
                    if ($foundPath) { break }
                    $links = Get-ChildItem -LiteralPath $ld -Filter '*NetZapret*.lnk' -Recurse -ErrorAction SilentlyContinue
                    foreach ($lnk in $links) {
                        try {
                            $sc = $wsh.CreateShortcut($lnk.FullName)
                            if (-not [string]::IsNullOrWhiteSpace($sc.WorkingDirectory)) {
                                if (Try-Candidate $sc.WorkingDirectory ('ярлык ' + $lnk.Name)) {
                                    $foundPath = $script:lastResolvedCandidate
                                    $foundSource = 'ярлык ' + $lnk.Name
                                    break
                                }
                            }
                            if (-not [string]::IsNullOrWhiteSpace($sc.TargetPath)) {
                                $tDir = Split-Path -Path ([Environment]::ExpandEnvironmentVariables($sc.TargetPath)) -Parent
                                if ($tDir -and (Try-Candidate $tDir ('ярлык ' + $lnk.Name))) {
                                    $foundPath = $script:lastResolvedCandidate
                                    $foundSource = 'ярлык ' + $lnk.Name
                                    break
                                }
                            }
                        }
                        catch {
                            continue
                        }
                    }
                }
            }
            catch {
                $probed.Add('ярлыки: ошибка COM')
            }
            finally {
                if ($wsh) {
                    [void][System.Runtime.InteropServices.Marshal]::ReleaseComObject($wsh)
                }
            }
        }
    }

    # 7. Текущий запущенный процесс NetZapret (доступен, если права позволяют прочитать путь)
    if (-not $foundPath) {
        $procs = Get-Process -Name 'NetZapret' -ErrorAction SilentlyContinue
        foreach ($p in $procs) {
            if (-not [string]::IsNullOrEmpty($p.Path)) {
                $pDir = Split-Path -Path $p.Path -Parent
                if (Try-Candidate $pDir 'запущенный процесс') {
                    $foundPath = $script:lastResolvedCandidate
                    $foundSource = 'запущенный процесс'
                    break
                }
            }
        }
    }

    # 8. Стандартные папки установки
    if (-not $foundPath) {
        $stdPaths = @(
            (Join-Path $env:LOCALAPPDATA 'NetZapret'),
            (Join-Path $env:ProgramFiles 'NetZapret'),
            'C:\NetZapret'
        )
        foreach ($sp in $stdPaths) {
            if (Try-Candidate $sp 'стандартный путь') {
                $foundPath = $script:lastResolvedCandidate
                $foundSource = 'стандартный путь'
                break
            }
        }
    }

    # 9. Основной репозиторий git-worktree (когда форк открыт в боковом worktree, а боевой экземпляр работает из build\ основного репо)
    if (-not $foundPath) {
        try {
            $gitCmd = Get-Command 'git' -ErrorAction SilentlyContinue
            if ($gitCmd) {
                $commonGit = ((& $gitCmd.Source -C $ForkPath rev-parse --git-common-dir 2>$null) | Out-String).Trim()
                if (-not [string]::IsNullOrWhiteSpace($commonGit)) {
                    $commonFull = if ([System.IO.Path]::IsPathRooted($commonGit)) { $commonGit } else { Join-Path $ForkPath $commonGit }
                    $commonCanon = Get-CanonicalPath $commonFull
                    $mainRepo = Split-Path -Path $commonCanon -Parent
                    if (-not [string]::IsNullOrWhiteSpace($mainRepo) -and (Try-Candidate $mainRepo 'основной репозиторий git (build\)')) {
                        $foundPath = $script:lastResolvedCandidate
                        $foundSource = 'основной репозиторий git (build\)'
                    }
                }
            }
        }
        catch {
        }
    }

    if (-not $foundPath) {
        $summary = if ($probed.Count -gt 0) { $probed -join "`n  - " } else { '(нет кандидатов)' }
        throw "Не удалось автоматически найти установленный Prod NetZapret.`nПроверено:`n  - $summary`nУкажите папку через меню или ключом: -ProdDir `"C:\путь\к\NetZapret`" -SaveProdDir"
    }

    Assert-DistinctRoots -ProdPath $foundPath -ForkPath $ForkPath

    if ($SaveProdDir) {
        Write-Utf8NoBomJson -Path $LocalConfigPath -Data @{ prodDir = $foundPath }
    }

    return [pscustomobject]@{
        Path   = $foundPath
        Source = $foundSource
        Probed = $probed.ToArray()
    }
}

function Test-SupervisorStateAlive {
    param([object]$StateObj)
    if ($null -eq $StateObj) {
        return $false
    }
    $supPid = [int](Get-PropSafe $StateObj 'SupervisorProcessId' 0)
    if ($supPid -le 0) {
        return $false
    }
    $proc = Get-Process -Id $supPid -ErrorAction SilentlyContinue
    if (-not $proc -or $proc.HasExited) {
        return $false
    }
    # Имя процесса должно совпадать с NetZapret или NetZapret.App, чтобы переиспользованный ОС PID другого процесса не дал ложный «жив».
    if ($proc.ProcessName -ine 'NetZapret' -and $proc.ProcessName -ine 'NetZapret.App') {
        return $false
    }
    # Повторяем проверку SupervisorState.IsSupervisorAlive() из C#: если процесс стартовал позже снимка, PID переиспользован.
    $refText = [string](Get-PropSafe $StateObj 'UpdatedAt' '')
    if ([string]::IsNullOrWhiteSpace($refText)) {
        $refText = [string](Get-PropSafe $StateObj 'StartedAt' '')
    }
    if (-not [string]::IsNullOrWhiteSpace($refText)) {
        try {
            $refDto = [datetimeoffset]::Parse($refText)
            $procStartUtc = $proc.StartTime.ToUniversalTime()
            if ($procStartUtc -gt $refDto.UtcDateTime.AddSeconds(5)) {
                return $false
            }
        }
        catch {
            # Без прав администратора доступ к StartTime elevated-процесса запрещён — в этом случае доверяем ProcessName + PID.
        }
    }
    return $true
}

function Invoke-McpGetStatus {
    param(
        [Parameter(Mandatory = $true)][string]$InstallRoot,
        [int]$TimeoutSeconds = 2
    )
    $mcpDir = Join-Path (Join-Path $InstallRoot 'mods') 'mcp'
    $settingsPath = Join-Path (Join-Path $mcpDir 'data') 'mcp-settings.json'
    if (-not (Test-Path -LiteralPath $settingsPath -PathType Leaf)) {
        return [pscustomobject]@{
            Installed       = $false
            Enabled         = $false
            Reachable       = $false
            Port            = 21095
            Version         = $null
            Mode            = $null
            SupervisorAlive = $false
            EnginesStarting = $false
            Services        = @()
            Error           = $null
        }
    }

    $cfg = Read-JsonSafe -Path $settingsPath
    $port = 21095
    $token = ''
    $enabled = $false
    if ($cfg) {
        if ($cfg.PSObject.Properties['Port'] -and $cfg.Port) { $port = [int]$cfg.Port }
        if ($cfg.PSObject.Properties['AuthToken'] -and $cfg.AuthToken) { $token = [string]$cfg.AuthToken }
        if ($cfg.PSObject.Properties['Enabled']) { $enabled = [bool]$cfg.Enabled }
    }

    if ((-not $enabled) -or [string]::IsNullOrWhiteSpace($token)) {
        return [pscustomobject]@{
            Installed       = $true
            Enabled         = $enabled
            Reachable       = $false
            Port            = $port
            Version         = $null
            Mode            = $null
            SupervisorAlive = $false
            EnginesStarting = $false
            Services        = @()
            Error           = $null
        }
    }

    $url = "http://127.0.0.1:$port/mcp"
    $payload = '{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"get_status","arguments":{}}}'
    $bytes = [System.Text.Encoding]::UTF8.GetBytes($payload)

    try {
        $req = [System.Net.HttpWebRequest]::Create($url)
        $req.Method = 'POST'
        $req.Proxy = $null
        $req.ContentType = 'application/json'
        $req.Timeout = $TimeoutSeconds * 1000
        $req.ReadWriteTimeout = $TimeoutSeconds * 1000
        $req.Headers.Add('Authorization', "Bearer $token")
        $req.ContentLength = $bytes.Length

        $reqStream = $req.GetRequestStream()
        try {
            $reqStream.Write($bytes, 0, $bytes.Length)
        }
        finally {
            $reqStream.Dispose()
        }

        $resp = $req.GetResponse()
        try {
            $reader = New-Object System.IO.StreamReader($resp.GetResponseStream(), [System.Text.Encoding]::UTF8)
            try {
                $body = $reader.ReadToEnd()
            }
            finally {
                $reader.Dispose()
            }
        }
        finally {
            $resp.Dispose()
        }

        $rpc = $body | ConvertFrom-Json
        $contentArr = @($rpc.result.content)
        if ($contentArr.Count -eq 0 -or -not $contentArr[0].PSObject.Properties['text']) {
            return [pscustomobject]@{
                Installed       = $true
                Enabled         = $true
                Reachable       = $true
                Port            = $port
                Version         = $null
                Mode            = $null
                SupervisorAlive = $false
                EnginesStarting = $false
                Services        = @()
                Error           = 'Пустой ответ MCP'
            }
        }

        $st = ([string]$contentArr[0].text) | ConvertFrom-Json
        $svcNames = @()
        $rawServices = Get-PropSafe $st 'services' $null
        if ($rawServices) {
            foreach ($s in @($rawServices)) {
                $sName = [string](Get-PropSafe $s 'name' 'unknown')
                $sStat = [string](Get-PropSafe $s 'status' '')
                if ([string]::IsNullOrWhiteSpace($sStat)) {
                    $svcNames += $sName
                }
                else {
                    $svcNames += ("{0} ({1})" -f $sName, $sStat)
                }
            }
        }

        return [pscustomobject]@{
            Installed       = $true
            Enabled         = $true
            Reachable       = $true
            Port            = $port
            Version         = Get-PropSafe $st 'version' $null
            Mode            = Get-PropSafe $st 'mode' $null
            SupervisorAlive = [bool](Get-PropSafe $st 'supervisorAlive' $false)
            EnginesStarting = [bool](Get-PropSafe $st 'enginesStarting' $false)
            Services        = $svcNames
            Error           = $null
        }
    }
    catch {
        return [pscustomobject]@{
            Installed       = $true
            Enabled         = $true
            Reachable       = $false
            Port            = $port
            Version         = $null
            Mode            = $null
            SupervisorAlive = $false
            EnginesStarting = $false
            Services        = @()
            Error           = $_.Exception.Message
        }
    }
}

function Get-InstanceHealth {
    param(
        [Parameter(Mandatory = $true)][string]$InstallRoot,
        [Parameter(Mandatory = $true)][string]$ExePath,
        [int]$ExpectedGuiPid = 0,
        [Nullable[datetime]]$LaunchedAt = $null,
        [switch]$IncludeMcp
    )
    $statePath = Join-Path (Join-Path $InstallRoot 'runtime') 'supervisor.state.json'
    $stateExists = Test-Path -LiteralPath $statePath -PathType Leaf
    $stateObj = if ($stateExists) { Read-JsonSafe -Path $statePath } else { $null }

    $supPid = [int](Get-PropSafe $stateObj 'SupervisorProcessId' 0)
    $supAlive = Test-SupervisorStateAlive -StateObj $stateObj

    $stateFresh = $true
    if ($null -ne $LaunchedAt -and $supAlive) {
        $tsText = [string](Get-PropSafe $stateObj 'UpdatedAt' '')
        if ([string]::IsNullOrWhiteSpace($tsText)) {
            $tsText = [string](Get-PropSafe $stateObj 'StartedAt' '')
        }
        if (-not [string]::IsNullOrWhiteSpace($tsText)) {
            try {
                $dto = [datetimeoffset]::Parse($tsText)
                if ($dto.UtcDateTime -lt $LaunchedAt.Value.ToUniversalTime().AddSeconds(-2)) {
                    $stateFresh = $false
                }
            }
            catch {
            }
        }
    }

    $services = @()
    $rawSvcs = Get-PropSafe $stateObj 'Services' $null
    if ($rawSvcs) {
        foreach ($sv in @($rawSvcs)) {
            $name = [string](Get-PropSafe $sv 'Name' '')
            if ([string]::IsNullOrWhiteSpace($name)) { continue }
            $svPid = [int](Get-PropSafe $sv 'ProcessId' 0)
            $svAlive = ($svPid -gt 0 -and $null -ne (Get-Process -Id $svPid -ErrorAction SilentlyContinue))
            $services += if ($svAlive) { "$name (работает)" } else { "$name (остановлен)" }
        }
    }

    $guiAlive = $false
    if ($ExpectedGuiPid -gt 0) {
        $gp = Get-Process -Id $ExpectedGuiPid -ErrorAction SilentlyContinue
        $guiAlive = ($null -ne $gp -and (-not $gp.HasExited) -and ($gp.ProcessName -ieq 'NetZapret' -or $gp.ProcessName -ieq 'NetZapret.App'))
    }
    if (-not $guiAlive) {
        # Резервная проверка по пути exe переживает самоперезапуск окна (например, после обновления мода).
        $expectedCanon = Get-CanonicalPath $ExePath
        foreach ($p in @(Get-Process -Name 'NetZapret', 'NetZapret.App' -ErrorAction SilentlyContinue)) {
            if (-not [string]::IsNullOrEmpty($p.Path)) {
                if ((Get-CanonicalPath $p.Path).Equals($expectedCanon, [System.StringComparison]::OrdinalIgnoreCase)) {
                    $guiAlive = $true
                    break
                }
            }
        }
    }

    $hasConfig = Test-Path -LiteralPath (Join-Path (Join-Path $InstallRoot 'config') 'netzapret.json') -PathType Leaf
    $version = Get-ExeProductVersion -ExePath $ExePath

    $mcp = $null
    if ($IncludeMcp) {
        $mcp = Invoke-McpGetStatus -InstallRoot $InstallRoot -TimeoutSeconds 2
        if ($mcp.Reachable -and -not [string]::IsNullOrWhiteSpace($mcp.Version)) {
            $version = $mcp.Version
        }
        if ($mcp.Reachable -and @($mcp.Services).Count -gt 0 -and $services.Count -eq 0) {
            $services = @($mcp.Services)
        }
    }

    # Источник правды: живой нативный супервизор; MCP лишь дополняет, но никогда не блокирует запуск.
    $healthy = $false
    $healthSource = 'none'
    if ($supAlive -and $stateFresh) {
        $healthy = $true
        $healthSource = 'supervisor'
    }
    elseif ($mcp -and $mcp.Reachable -and $mcp.SupervisorAlive -and (-not $mcp.EnginesStarting)) {
        $healthy = $true
        $healthSource = 'mcp'
    }
    elseif ((-not $hasConfig) -and $guiAlive) {
        # Первый запуск после сброса конфигов: мастер ещё не запускал движки, но само окно живо.
        $healthy = $true
        $healthSource = 'first-run-gui'
    }

    return [pscustomobject]@{
        Healthy         = $healthy
        HealthSource    = $healthSource
        SupervisorAlive = $supAlive
        SupervisorPid   = $supPid
        StateFileExists = $stateExists
        GuiAlive        = $guiAlive
        HasConfig       = $hasConfig
        Version         = $version
        Services        = $services
        Mcp             = $mcp
    }
}

function Invoke-RobocopyChecked {
    param(
        [Parameter(Mandatory = $true)][string]$Source,
        [Parameter(Mandatory = $true)][string]$Destination,
        [string[]]$ExtraArgs = @('/E', '/COPY:DAT', '/DCOPY:DAT', '/XJ', '/R:2', '/W:1', '/NJH', '/NJS', '/NP', '/NDL', '/NFL')
    )
    if (-not (Test-Path -LiteralPath $Destination)) {
        New-Item -ItemType Directory -Path $Destination -Force | Out-Null
    }
    & robocopy $Source $Destination @ExtraArgs | Out-Null
    $rc = $LASTEXITCODE
    if ($rc -ge 8) {
        throw "Ошибка robocopy (код $rc): '$Source' -> '$Destination'"
    }
    return $rc
}

function Resolve-NewerEngineExe {
    param(
        [string]$ForkExe,
        [string]$ProdExe
    )
    $hasFork = (-not [string]::IsNullOrWhiteSpace($ForkExe)) -and (Test-Path -LiteralPath $ForkExe -PathType Leaf)
    $hasProd = (-not [string]::IsNullOrWhiteSpace($ProdExe)) -and (Test-Path -LiteralPath $ProdExe -PathType Leaf)

    if ($hasFork -and $hasProd) {
        $fTime = (Get-Item -LiteralPath $ForkExe).LastWriteTimeUtc
        $pTime = (Get-Item -LiteralPath $ProdExe).LastWriteTimeUtc
        # Сторонние движки не отслеживаются в git: если в tools\ лежит устаревшая копия, берём свежую из Prod.
        if ($pTime -gt $fTime) {
            return [pscustomobject]@{ Path = $ProdExe; Source = 'prod-newer' }
        }
        return [pscustomobject]@{ Path = $ForkExe; Source = 'fork' }
    }
    if ($hasFork) {
        return [pscustomobject]@{ Path = $ForkExe; Source = 'fork' }
    }
    if ($hasProd) {
        return [pscustomobject]@{ Path = $ProdExe; Source = 'prod-fallback' }
    }
    return [pscustomobject]@{ Path = $null; Source = 'missing' }
}

function Find-ToolExeInFork {
    param(
        [Parameter(Mandatory = $true)][string]$ForkPath,
        [Parameter(Mandatory = $true)][string]$ExeName
    )
    $toolsDir = Join-Path $ForkPath 'tools'
    if (-not (Test-Path -LiteralPath $toolsDir -PathType Container)) {
        return $null
    }
    $found = @(Get-ChildItem -LiteralPath $toolsDir -Filter $ExeName -File -Recurse -ErrorAction SilentlyContinue | Sort-Object FullName)
    if ($found.Count -eq 0) {
        return $null
    }
    # Как в build.cmd: берём последний найденный путь, чтобы при нескольких версиях совпадал порядок.
    return $found[$found.Count - 1].FullName
}

function Get-TrackedThemeNames {
    param([Parameter(Mandatory = $true)][string]$ForkPath)

    $tracked = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    try {
        $lines = @(& git -C $ForkPath ls-files -- themes/ 2>$null)
        if ($LASTEXITCODE -eq 0 -and $lines.Count -gt 0) {
            foreach ($line in $lines) {
                $norm = ([string]$line).Replace('\', '/')
                if ($norm -match '^themes/([^/]+)/') {
                    [void]$tracked.Add($Matches[1])
                }
            }
        }
    }
    catch {
    }

    if ($tracked.Count -eq 0) {
        foreach ($name in @('dark', 'light', 'grey', 'tinted', 'violet', 'ocean', 'coffee', 'rose', 'cream', 'sloyka1', 'sloyka2', 'sloyka3', 'blissfield', 'fish')) {
            [void]$tracked.Add($name)
        }
    }

    return ,$tracked
}

function Get-SyncManifest {
    param(
        [Parameter(Mandatory = $true)][string]$ProdPath,
        [Parameter(Mandatory = $true)][string]$ForkPath
    )
    $prodCfg = Join-Path $ProdPath 'config'
    $forkCfg = Join-Path $ForkPath 'config'

    # Белый список строго соответствует netzapret/.gitignore — отслеживаемые git файлы не затрагиваются.
    $cfgFileNames = @(
        'netzapret.json',
        'subscriptions.json',
        'subscription.cache.json',
        'warp.json',
        'rules.user.yaml',
        'dns.user.json',
        'mods.json',
        'preset-order.json'
    )
    $cfgFiles = @()
    foreach ($name in $cfgFileNames) {
        $src = Join-Path $prodCfg $name
        if (Test-Path -LiteralPath $src -PathType Leaf) {
            $cfgFiles += [pscustomobject]@{ Name = $name; Source = $src; Destination = (Join-Path $forkCfg $name) }
        }
    }

    $cfgDirNames = @('subscriptions', 'profiles', 'lists\own')
    $cfgDirs = @()
    foreach ($rel in $cfgDirNames) {
        $src = Join-Path $prodCfg $rel
        if (Test-Path -LiteralPath $src -PathType Container) {
            $cfgDirs += [pscustomobject]@{ Name = $rel; Source = $src; Destination = (Join-Path $forkCfg $rel) }
        }
    }

    $modDirs = @()
    $prodMods = Join-Path $ProdPath 'mods'
    $forkMods = Join-Path $ForkPath 'mods'
    if (Test-Path -LiteralPath $prodMods -PathType Container) {
        $children = @(Get-ChildItem -LiteralPath $prodMods -Directory -ErrorAction SilentlyContinue)
        foreach ($ch in $children) {
            $modDirs += [pscustomobject]@{
                Name        = $ch.Name
                Source      = $ch.FullName
                Destination = (Join-Path $forkMods $ch.Name)
            }
        }
    }

    # Переносим только пользовательские темы, не трогая встроенные из git.
    $themeDirs = @()
    $trackedThemes = Get-TrackedThemeNames -ForkPath $ForkPath
    $prodThemes = Join-Path $ProdPath 'themes'
    $forkThemes = Join-Path $ForkPath 'themes'
    if (Test-Path -LiteralPath $prodThemes -PathType Container) {
        $themeChildren = @(Get-ChildItem -LiteralPath $prodThemes -Directory -ErrorAction SilentlyContinue)
        foreach ($tc in $themeChildren) {
            if (-not $trackedThemes.Contains($tc.Name)) {
                $themeDirs += [pscustomobject]@{
                    Name        = $tc.Name
                    Source      = $tc.FullName
                    Destination = (Join-Path $forkThemes $tc.Name)
                }
            }
        }
    }

    # Только безопасные пользовательские кэши и история; живые state/lock/log прода не переносим.
    $prodRuntime = Join-Path $ProdPath 'runtime'
    $forkRuntime = Join-Path $ForkPath 'runtime'
    $runtimeFileNames = @(
        'server-health.json',
        'speed-history.json',
        'exit-history.json',
        'resolver-verdicts.json',
        'dns-provider-addresses.json',
        'tg-proxy-tune.json',
        'subscription-usage.json',
        'subscription-reminders.json',
        'subscription-agents.json'
    )
    $runtimeFiles = @()
    foreach ($rfName in $runtimeFileNames) {
        $src = Join-Path $prodRuntime $rfName
        if (Test-Path -LiteralPath $src -PathType Leaf) {
            $runtimeFiles += [pscustomobject]@{ Name = $rfName; Source = $src; Destination = (Join-Path $forkRuntime $rfName) }
        }
    }

    $runtimeDirNames = @('icons', 'subscriptions')
    $runtimeDirs = @()
    foreach ($rdName in $runtimeDirNames) {
        $src = Join-Path $prodRuntime $rdName
        if (Test-Path -LiteralPath $src -PathType Container) {
            $runtimeDirs += [pscustomobject]@{ Name = $rdName; Source = $src; Destination = (Join-Path $forkRuntime $rdName) }
        }
    }

    $forkBuild = Join-Path $ForkPath 'build'
    $forkEngines = Join-Path $forkBuild 'engines'
    $forkZapret = Join-Path $forkEngines 'zapret'
    $forkPresetsSrc = Join-Path $ForkPath 'presets'
    $forkPresetsDst = Join-Path $forkBuild 'presets'

    # Пользовательские пресеты из Prod (которых нет в репозитории) кладём в build\presets\, не загрязняя presets\ в git.
    $customPresets = @()
    $seenCustomPresets = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($prodPresets in @((Join-Path $ProdPath 'presets'), (Join-Path (Join-Path $ProdPath 'build') 'presets'))) {
        if (-not (Test-Path -LiteralPath $prodPresets -PathType Container)) { continue }
        $prodPresetFiles = @(Get-ChildItem -LiteralPath $prodPresets -Filter '*.txt' -File -ErrorAction SilentlyContinue)
        foreach ($pf in $prodPresetFiles) {
            $inForkRepo = Join-Path $forkPresetsSrc $pf.Name
            if ((-not (Test-Path -LiteralPath $inForkRepo -PathType Leaf)) -and $seenCustomPresets.Add($pf.Name)) {
                $customPresets += [pscustomobject]@{
                    Name        = $pf.Name
                    Source      = $pf.FullName
                    Destination = (Join-Path $forkPresetsDst $pf.Name)
                }
            }
        }
    }

    $vendorZapret = Join-Path (Join-Path $ForkPath 'vendor') 'zapret-gui'
    $hasVendorZapret = Test-Path -LiteralPath (Join-Path $vendorZapret 'lists') -PathType Container

    $prodEngines = Resolve-ProdEnginesDir -ProdPath $ProdPath
    $forkSingBox = Find-ToolExeInFork -ForkPath $ForkPath -ExeName 'sing-box.exe'
    $forkTgWs = Find-ToolExeInFork -ForkPath $ForkPath -ExeName 'tg-ws-proxy.exe'
    $forkDnsCrypt = Find-ToolExeInFork -ForkPath $ForkPath -ExeName 'dnscrypt-proxy.exe'
    $forkWinws2 = Find-ToolExeInFork -ForkPath $ForkPath -ExeName 'winws2.exe'

    $selSingBox = Resolve-NewerEngineExe -ForkExe $forkSingBox -ProdExe (Join-Path (Join-Path $prodEngines 'sing-box') 'sing-box.exe')
    $selTgWs = Resolve-NewerEngineExe -ForkExe $forkTgWs -ProdExe (Join-Path (Join-Path $prodEngines 'tg-ws-proxy') 'tg-ws-proxy.exe')
    $selDnsCrypt = Resolve-NewerEngineExe -ForkExe $forkDnsCrypt -ProdExe (Join-Path (Join-Path $prodEngines 'dnscrypt') 'dnscrypt-proxy.exe')
    $selWinws2 = Resolve-NewerEngineExe -ForkExe $forkWinws2 -ProdExe (Join-Path (Join-Path (Join-Path $prodEngines 'zapret') 'exe') 'winws2.exe')

    return [pscustomobject]@{
        ConfigFiles     = $cfgFiles
        ConfigDirs      = $cfgDirs
        ModDirs         = $modDirs
        ThemeDirs       = $themeDirs
        RuntimeFiles    = $runtimeFiles
        RuntimeDirs     = $runtimeDirs
        CustomPresets   = $customPresets
        ProdEnginesSrc  = $prodEngines
        EnginesDst      = $forkEngines
        VendorZapret    = $vendorZapret
        HasVendorZapret = $hasVendorZapret
        SingBoxPick     = $selSingBox
        TgWsPick        = $selTgWs
        DnsCryptPick    = $selDnsCrypt
        Winws2Pick      = $selWinws2
        PresetsSrc      = $forkPresetsSrc
        PresetsDst      = $forkPresetsDst
        ListsSrc        = (Join-Path $forkCfg 'lists')
        ListsDst        = (Join-Path $forkZapret 'lists')
        BlobsSrc        = (Join-Path $forkCfg 'blobs')
        BlobsDst        = (Join-Path $forkZapret 'bin')
        LuaSrc          = (Join-Path $forkCfg 'lua')
        LuaDst          = (Join-Path $forkZapret 'lua')
        DnsCryptSrc     = (Join-Path $forkCfg 'dnscrypt')
        DnsCryptDst     = (Join-Path $forkEngines 'dnscrypt')
    }
}

function Format-EnginePick {
    param([Parameter(Mandatory = $true)][object]$Pick)
    switch ($Pick.Source) {
        'fork'          { return "из tools\ форка ($($Pick.Path))" }
        'prod-newer'    { return 'из Prod (новее, чем в tools\ форка)' }
        'prod-fallback' { return 'из Prod (в tools\ форка нет)' }
        default         { return 'не найден' }
    }
}

function Sync-ProdToFork {
    param(
        [Parameter(Mandatory = $true)][string]$ProdPath,
        [Parameter(Mandatory = $true)][string]$ForkPath,
        [switch]$NoSyncConfig,
        [switch]$DryRun
    )
    Assert-DistinctRoots -ProdPath $ProdPath -ForkPath $ForkPath
    $m = Get-SyncManifest -ProdPath $ProdPath -ForkPath $ForkPath

    if ($DryRun) {
        Write-Host '[ПРОБА] План синхронизации (данные ветки из форка, движки — более свежие из tools\ или Prod):'
        Write-Host ("  sing-box : {0}" -f (Format-EnginePick $m.SingBoxPick))
        Write-Host ("  tg-ws    : {0}" -f (Format-EnginePick $m.TgWsPick))
        Write-Host ("  dnscrypt : {0}" -f (Format-EnginePick $m.DnsCryptPick))
        Write-Host ("  zapret   : {0}" -f $(if ($m.HasVendorZapret) { 'из vendor\zapret-gui форка' } else { 'из Prod\engines\zapret' }))
        Write-Host ("  winws2   : {0}" -f (Format-EnginePick $m.Winws2Pick))
        Write-Host '  Оверлеи  : presets\*.txt, nz-lists, nz-blobs, nz-lua, config\dnscrypt -> build\'
        if (-not $NoSyncConfig) {
            Write-Host ("  Конфиги  : {0}" -f (($m.ConfigFiles | ForEach-Object { $_.Name }) -join ', '))
            if (@($m.ConfigDirs).Count -gt 0) {
                Write-Host ("  Папки    : {0}" -f (($m.ConfigDirs | ForEach-Object { $_.Name }) -join ', '))
            }
            if (@($m.ModDirs).Count -gt 0) {
                Write-Host ("  Моды     : {0}" -f (($m.ModDirs | ForEach-Object { $_.Name }) -join ', '))
            }
            if (@($m.ThemeDirs).Count -gt 0) {
                Write-Host ("  Темы     : {0} (встроенные не трогаются)" -f (($m.ThemeDirs | ForEach-Object { $_.Name }) -join ', '))
            }
            if (@($m.CustomPresets).Count -gt 0) {
                Write-Host ("  Пресеты  : {0} -> build\presets\" -f (($m.CustomPresets | ForEach-Object { $_.Name }) -join ', '))
            }
            $rtParts = @()
            if (@($m.RuntimeFiles).Count -gt 0) { $rtParts += ($m.RuntimeFiles | ForEach-Object { $_.Name }) }
            if (@($m.RuntimeDirs).Count -gt 0)  { $rtParts += ($m.RuntimeDirs  | ForEach-Object { $_.Name + '\' }) }
            if ($rtParts.Count -gt 0) {
                Write-Host ("  Кэши     : {0}" -f ($rtParts -join ', '))
            }
        }
        else {
            Write-Host '  Конфиги  : пропущены (-NoSyncConfig)'
        }
        return $m
    }

    # 1. Движки: выбираем более свежий бинарник между tools\ форка и Prod\engines\, чтобы старая копия в tools\ не ломала запуск.
    $forkToolsCanon = Get-CanonicalPath (Join-Path $ForkPath 'tools')
    $forkRootCanon = Get-CanonicalPath $ForkPath
    $prodEnginesCanon = Get-CanonicalPath $m.ProdEnginesSrc
    $engineSpecs = @(
        @{ Pick = $m.SingBoxPick;  Sub = 'sing-box' },
        @{ Pick = $m.TgWsPick;     Sub = 'tg-ws-proxy' },
        @{ Pick = $m.DnsCryptPick; Sub = 'dnscrypt' }
    )
    foreach ($es in $engineSpecs) {
        if ($es.Pick.Path) {
            $dst = Join-Path $m.EnginesDst $es.Sub
            $srcDir = Split-Path -Path $es.Pick.Path -Parent
            $srcDirCanon = Get-CanonicalPath $srcDir
            if ($srcDirCanon.Equals($forkToolsCanon, [System.StringComparison]::OrdinalIgnoreCase) -or
                $srcDirCanon.Equals($forkRootCanon, [System.StringComparison]::OrdinalIgnoreCase) -or
                $srcDirCanon.Equals($prodEnginesCanon, [System.StringComparison]::OrdinalIgnoreCase)) {
                # Защита от бинарника, положенного прямо в корень tools\: копируем только exe, а не всю папку tools\.
                if (-not (Test-Path -LiteralPath $dst)) {
                    New-Item -ItemType Directory -Path $dst -Force | Out-Null
                }
                Copy-Item -LiteralPath $es.Pick.Path -Destination (Join-Path $dst (Split-Path -Path $es.Pick.Path -Leaf)) -Force
            }
            else {
                Invoke-RobocopyChecked -Source $srcDir -Destination $dst | Out-Null
            }
        }
    }

    # 2. База Zapret: vendor\zapret-gui текущей ветки имеет приоритет над продом, чтобы проверять правки в lua/lists/system ветки.
    $zapretDst = Join-Path $m.EnginesDst 'zapret'
    if ($m.HasVendorZapret) {
        foreach ($sub in @('exe', 'lists', 'lua', 'bin', 'windivert.filter', 'system')) {
            $vSub = Join-Path $m.VendorZapret $sub
            if (Test-Path -LiteralPath $vSub -PathType Container) {
                Invoke-RobocopyChecked -Source $vSub -Destination (Join-Path $zapretDst $sub) -ExtraArgs @(
                    '/MIR', '/COPY:DAT', '/DCOPY:DAT', '/XJ', '/R:2', '/W:1', '/NJH', '/NJS', '/NP', '/NDL', '/NFL'
                ) | Out-Null
            }
        }
    }
    else {
        $prodZapret = Join-Path $m.ProdEnginesSrc 'zapret'
        if (Test-Path -LiteralPath $prodZapret -PathType Container) {
            Invoke-RobocopyChecked -Source $prodZapret -Destination $zapretDst -ExtraArgs @(
                '/E', '/COPY:DAT', '/DCOPY:DAT', '/XJ', '/XD', 'presets',
                '/R:2', '/W:1', '/NJH', '/NJS', '/NP', '/NDL', '/NFL'
            ) | Out-Null
        }
    }

    # winws2.exe не входит в vendor\zapret-gui: берём более свежий между tools\ форка и Prod\engines\zapret\exe\.
    $winwsDstDir = Join-Path $zapretDst 'exe'
    $winwsSrc = $m.Winws2Pick.Path
    if ($winwsSrc) {
        if (-not (Test-Path -LiteralPath $winwsDstDir)) {
            New-Item -ItemType Directory -Path $winwsDstDir -Force | Out-Null
        }
        Copy-Item -LiteralPath $winwsSrc -Destination (Join-Path $winwsDstDir 'winws2.exe') -Force
        $cygwin = Join-Path (Split-Path -Path $winwsSrc -Parent) 'cygwin1.dll'
        if (Test-Path -LiteralPath $cygwin -PathType Leaf) {
            Copy-Item -LiteralPath $cygwin -Destination (Join-Path $winwsDstDir 'cygwin1.dll') -Force
        }
    }

    # 3. Оверлеи репозитория (presets + nz-* списки/блобы/lua + списки dnscrypt) поверх build\.
    if (Test-Path -LiteralPath $m.PresetsSrc -PathType Container) {
        Invoke-RobocopyChecked -Source $m.PresetsSrc -Destination $m.PresetsDst -ExtraArgs @(
            '*.txt', '/COPY:DAT', '/DCOPY:DAT', '/R:2', '/W:1', '/NJH', '/NJS', '/NP', '/NDL', '/NFL'
        ) | Out-Null
    }
    $staleZapretPresets = Join-Path $zapretDst 'presets'
    if (Test-Path -LiteralPath $staleZapretPresets) {
        Remove-Item -LiteralPath $staleZapretPresets -Recurse -Force -ErrorAction SilentlyContinue
    }

    $overlaySpecs = @(
        @{ Src = $m.ListsSrc; Dst = $m.ListsDst; Filter = '*.txt' },
        @{ Src = $m.BlobsSrc; Dst = $m.BlobsDst; Filter = '*.bin' },
        @{ Src = $m.LuaSrc;   Dst = $m.LuaDst;   Filter = '*.lua' }
    )
    foreach ($ov in $overlaySpecs) {
        if (Test-Path -LiteralPath $ov.Src -PathType Container) {
            if (-not (Test-Path -LiteralPath $ov.Dst)) {
                New-Item -ItemType Directory -Path $ov.Dst -Force | Out-Null
            }
            $files = Get-ChildItem -LiteralPath $ov.Src -Filter $ov.Filter -File -ErrorAction SilentlyContinue
            foreach ($f in $files) {
                Copy-Item -LiteralPath $f.FullName -Destination (Join-Path $ov.Dst ('nz-' + $f.Name)) -Force
            }
        }
    }

    if ((Test-Path -LiteralPath $m.DnsCryptSrc -PathType Container) -and (Test-Path -LiteralPath $m.DnsCryptDst -PathType Container)) {
        Invoke-RobocopyChecked -Source $m.DnsCryptSrc -Destination $m.DnsCryptDst -ExtraArgs @(
            '/COPY:DAT', '/DCOPY:DAT', '/R:2', '/W:1', '/NJH', '/NJS', '/NP', '/NDL', '/NFL'
        ) | Out-Null
    }

    # 4. Перенос личных конфигов, модов, пользовательских тем и безопасных кэшей (1-в-1, без изменения Prod).
    if (-not $NoSyncConfig) {
        foreach ($cf in $m.ConfigFiles) {
            Copy-Item -LiteralPath $cf.Source -Destination $cf.Destination -Force
        }
        foreach ($cd in $m.ConfigDirs) {
            Invoke-RobocopyChecked -Source $cd.Source -Destination $cd.Destination -ExtraArgs @(
                '/E', '/COPY:DAT', '/DCOPY:DAT', '/XJ', '/XF', '*.tmp', '*.log', '*.lock', '*-wal', '*-shm',
                '/R:2', '/W:1', '/NJH', '/NJS', '/NP', '/NDL', '/NFL'
            ) | Out-Null
        }
        foreach ($md in $m.ModDirs) {
            Invoke-RobocopyChecked -Source $md.Source -Destination $md.Destination -ExtraArgs @(
                '/E', '/COPY:DAT', '/DCOPY:DAT', '/XJ', '/XF', '*.tmp', '*.log', '*.lock',
                '/R:2', '/W:1', '/NJH', '/NJS', '/NP', '/NDL', '/NFL'
            ) | Out-Null
        }
        foreach ($td in $m.ThemeDirs) {
            Invoke-RobocopyChecked -Source $td.Source -Destination $td.Destination -ExtraArgs @(
                '/MIR', '/COPY:DAT', '/DCOPY:DAT', '/XJ', '/XF', '*.tmp', '*.log', '*.lock',
                '/R:2', '/W:1', '/NJH', '/NJS', '/NP', '/NDL', '/NFL'
            ) | Out-Null
        }
        foreach ($cp in $m.CustomPresets) {
            $cpParent = Split-Path -Path $cp.Destination -Parent
            if ($cpParent -and -not (Test-Path -LiteralPath $cpParent)) {
                New-Item -ItemType Directory -Path $cpParent -Force | Out-Null
            }
            Copy-Item -LiteralPath $cp.Source -Destination $cp.Destination -Force
        }
        $forkRuntimeDir = Join-Path $ForkPath 'runtime'
        if ((@($m.RuntimeFiles).Count -gt 0 -or @($m.RuntimeDirs).Count -gt 0) -and (-not (Test-Path -LiteralPath $forkRuntimeDir))) {
            New-Item -ItemType Directory -Path $forkRuntimeDir -Force | Out-Null
        }
        foreach ($rf in $m.RuntimeFiles) {
            Copy-Item -LiteralPath $rf.Source -Destination $rf.Destination -Force
        }
        foreach ($rd in $m.RuntimeDirs) {
            Invoke-RobocopyChecked -Source $rd.Source -Destination $rd.Destination -ExtraArgs @(
                '/E', '/COPY:DAT', '/DCOPY:DAT', '/XJ', '/XF', '*.tmp', '*.log', '*.lock',
                '/R:2', '/W:1', '/NJH', '/NJS', '/NP', '/NDL', '/NFL'
            ) | Out-Null
        }
    }

    # Снимаем оставшийся от аварийного завершения предохранитель модов, чтобы чистая сборка не ушла в --no-mods.
    $crashLock = Join-Path (Join-Path $ForkPath 'runtime') 'mods-loading.lock'
    if (Test-Path -LiteralPath $crashLock -PathType Leaf) {
        Remove-Item -LiteralPath $crashLock -Force -ErrorAction SilentlyContinue
    }

    return $m
}

function Reset-ForkConfig {
    param(
        [Parameter(Mandatory = $true)][string]$ForkPath,
        [switch]$IncludeMods,
        [switch]$DryRun
    )
    $forkCfg = Join-Path $ForkPath 'config'
    $forkMods = Join-Path $ForkPath 'mods'

    # Удаляем строго gitignored личные файлы; базовые конфиги репозитория (rules.yaml, catalog.yaml и т.д.) не трогаем.
    $fileTargets = @(
        'netzapret.json',
        'subscriptions.json',
        'subscription.cache.json',
        'warp.json',
        'rules.user.yaml',
        'dns.user.json',
        'dns.user.json.broken',
        'preset-order.json'
    )
    if ($IncludeMods) {
        $fileTargets += 'mods.json'
    }

    $dirTargets = @(
        (Join-Path $forkCfg 'subscriptions'),
        (Join-Path $forkCfg 'profiles'),
        (Join-Path (Join-Path $forkCfg 'lists') 'own')
    )
    if ($IncludeMods -and (Test-Path -LiteralPath $forkMods -PathType Container)) {
        $modDirs = @(Get-ChildItem -LiteralPath $forkMods -Directory -ErrorAction SilentlyContinue)
        foreach ($md in $modDirs) {
            $dirTargets += $md.FullName
        }
    }
    $forkThemes = Join-Path $ForkPath 'themes'
    if ($IncludeMods -and (Test-Path -LiteralPath $forkThemes -PathType Container)) {
        $trackedThemes = Get-TrackedThemeNames -ForkPath $ForkPath
        $themeDirs = @(Get-ChildItem -LiteralPath $forkThemes -Directory -ErrorAction SilentlyContinue)
        foreach ($td in $themeDirs) {
            if (-not $trackedThemes.Contains($td.Name)) {
                $dirTargets += $td.FullName
            }
        }
    }

    $removedFiles = New-Object System.Collections.Generic.List[string]
    $removedDirs = New-Object System.Collections.Generic.List[string]

    foreach ($name in $fileTargets) {
        $full = Join-Path $forkCfg $name
        if (Test-Path -LiteralPath $full -PathType Leaf) {
            if (-not $DryRun) {
                Remove-Item -LiteralPath $full -Force
            }
            $removedFiles.Add($full)
        }
    }

    foreach ($d in $dirTargets) {
        if (Test-Path -LiteralPath $d -PathType Container) {
            if (-not $DryRun) {
                Remove-Item -LiteralPath $d -Recurse -Force
            }
            $removedDirs.Add($d)
        }
    }

    $crashLock = Join-Path (Join-Path $ForkPath 'runtime') 'mods-loading.lock'
    if (Test-Path -LiteralPath $crashLock -PathType Leaf) {
        if (-not $DryRun) {
            Remove-Item -LiteralPath $crashLock -Force -ErrorAction SilentlyContinue
        }
        $removedFiles.Add($crashLock)
    }

    return [pscustomobject]@{
        DryRun       = [bool]$DryRun
        IncludeMods  = [bool]$IncludeMods
        RemovedFiles = $removedFiles.ToArray()
        RemovedDirs  = $removedDirs.ToArray()
    }
}

function Test-GitSecretsHygiene {
    param([Parameter(Mandatory = $true)][string]$ForkPath)

    $flagged = New-Object System.Collections.Generic.List[string]
    $lines = New-Object System.Collections.Generic.HashSet[string] ([System.StringComparer]::OrdinalIgnoreCase)

    try {
        foreach ($line in @(& git -c core.quotepath=false -C $ForkPath status --porcelain -uall 2>$null)) {
            if ([string]::IsNullOrWhiteSpace($line) -or $line.Length -lt 4) { continue }
            $pathPart = $line.Substring(3).Trim().Trim('"').Replace('\', '/')
            if ($pathPart -match ' -> (.+)$') {
                $pathPart = $Matches[1].Trim().Trim('"')
            }
            [void]$lines.Add($pathPart)
        }
        foreach ($staged in @(& git -c core.quotepath=false -C $ForkPath diff --cached --name-only 2>$null)) {
            if (-not [string]::IsNullOrWhiteSpace($staged)) {
                [void]$lines.Add(([string]$staged).Trim().Replace('\', '/'))
            }
        }
        # Проверяем и уже закоммиченные в ветке файлы, чтобы случайный секрет в раннем коммите не прошёл мимо check.
        $null = & git -C $ForkPath rev-parse --verify master 2>$null
        if ($LASTEXITCODE -eq 0) {
            foreach ($committed in @(& git -c core.quotepath=false -C $ForkPath diff --name-only master...HEAD 2>$null)) {
                if (-not [string]::IsNullOrWhiteSpace($committed)) {
                    [void]$lines.Add(([string]$committed).Trim().Replace('\', '/'))
                }
            }
        }
    }
    catch {
    }

    # Совпадает со списком личных файлов из CONTRIBUTING.md и pack.cmd.
    $secretPatterns = @(
        '^config/netzapret\.json$',
        '^config/subscriptions\.json$',
        '^config/subscription\.cache\.json$',
        '^config/subscriptions(/|$)',
        '^config/profiles(/|$)',
        '^config/warp\.json$',
        '^config/rules\.user\.yaml$',
        '^config/dns\.user\.json(\.broken)?$',
        '^config/lists/own(/|$)',
        '^config/mods\.json$',
        '^config/codeberg\.token$',
        '^config/.*\.bak$',
        '^AGENTS\.md$',
        '^CLAUDE\.md$',
        '^\.claude/rules(/|$)',
        '^runtime(/|$)',
        '^reports(/|$)',
        '^mods/(?!catalog\.json$|README\.md$).+'
    )

    foreach ($p in $lines) {
        foreach ($rx in $secretPatterns) {
            if ($p -match $rx) {
                $flagged.Add($p)
                break
            }
        }
    }

    return [pscustomobject]@{
        Clean        = ($flagged.Count -eq 0)
        FlaggedFiles = $flagged.ToArray()
    }
}

function Test-CmdFileFormat {
    param([Parameter(Mandatory = $true)][string]$FilePath)

    $issues = New-Object System.Collections.Generic.List[string]
    if (-not (Test-Path -LiteralPath $FilePath -PathType Leaf)) {
        return $issues.ToArray()
    }
    $bytes = [System.IO.File]::ReadAllBytes($FilePath)
    $hasNonAscii = $false
    $hasBareLf = $false
    for ($i = 0; $i -lt $bytes.Length; $i++) {
        $b = $bytes[$i]
        if ($b -ge 0x80) {
            $hasNonAscii = $true
        }
        if ($b -eq 0x0A -and ($i -eq 0 -or $bytes[$i - 1] -ne 0x0D)) {
            $hasBareLf = $true
        }
        if ($hasNonAscii -and $hasBareLf) {
            break
        }
    }
    if ($hasNonAscii) { $issues.Add('не-ASCII символы') }
    if ($hasBareLf)   { $issues.Add('LF вместо CRLF') }
    return $issues.ToArray()
}

function Invoke-PrDiffAudit {
    param(
        [Parameter(Mandatory = $true)][string]$ForkPath,
        [string]$ProdPath = ''
    )

    $blocking = New-Object System.Collections.Generic.List[string]
    $warnings = New-Object System.Collections.Generic.List[string]
    $advisories = New-Object System.Collections.Generic.List[string]
    $changedSet = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)

    $branch = ''
    $hasMaster = $false
    try {
        $branch = ((& git -C $ForkPath rev-parse --abbrev-ref HEAD 2>$null) -join '').Trim()
        $null = & git -C $ForkPath rev-parse --verify master 2>$null
        $hasMaster = ($LASTEXITCODE -eq 0)

        foreach ($line in @(& git -c core.quotepath=false -C $ForkPath status --porcelain -uall 2>$null)) {
            if ([string]::IsNullOrWhiteSpace($line) -or $line.Length -lt 4) { continue }
            $pathPart = $line.Substring(3).Trim().Trim('"').Replace('\', '/')
            if ($pathPart -match ' -> (.+)$') {
                $pathPart = $Matches[1].Trim().Trim('"')
            }
            if ($pathPart.EndsWith('/')) {
                # Неотслеживаемая папка целиком — раскрываем файлы внутри, чтобы проверить .cmd.
                $dirFull = Join-Path $ForkPath ($pathPart.Replace('/', '\'))
                if (Test-Path -LiteralPath $dirFull -PathType Container) {
                    foreach ($f in @(Get-ChildItem -LiteralPath $dirFull -File -Recurse -ErrorAction SilentlyContinue)) {
                        $rel = $f.FullName.Substring($ForkPath.Length).TrimStart('\').Replace('\', '/')
                        [void]$changedSet.Add($rel)
                    }
                }
            }
            else {
                [void]$changedSet.Add($pathPart)
            }
        }
        foreach ($staged in @(& git -c core.quotepath=false -C $ForkPath diff --cached --name-only 2>$null)) {
            if (-not [string]::IsNullOrWhiteSpace($staged)) {
                [void]$changedSet.Add(([string]$staged).Trim().Replace('\', '/'))
            }
        }
        if ($hasMaster) {
            foreach ($committed in @(& git -c core.quotepath=false -C $ForkPath diff --name-only master...HEAD 2>$null)) {
                if (-not [string]::IsNullOrWhiteSpace($committed)) {
                    [void]$changedSet.Add(([string]$committed).Trim().Replace('\', '/'))
                }
            }
        }
    }
    catch {
    }

    # 1. Блокирующая проверка .cmd (ASCII + CRLF): с LF cmd.exe теряет метки и исполняет обрывки строк.
    foreach ($relPath in $changedSet) {
        if ($relPath -match '\.cmd$') {
            $fullCmd = Join-Path $ForkPath ($relPath.Replace('/', '\'))
            $cmdIssues = @(Test-CmdFileFormat -FilePath $fullCmd)
            if ($cmdIssues.Count -gt 0) {
                $blocking.Add("$relPath ($($cmdIssues -join ', '))")
            }
        }
    }

    # 2. Просмотр добавленных строк диффа на опасные системные вызовы, ключи в коде и разрастание логики в GUI.
    $diffLines = New-Object System.Collections.Generic.List[string]
    try {
        foreach ($dl in @(& git -c core.quotepath=false -C $ForkPath diff HEAD --unified=0 2>$null)) {
            $diffLines.Add([string]$dl)
        }
        if ($hasMaster) {
            foreach ($dl in @(& git -c core.quotepath=false -C $ForkPath diff master...HEAD --unified=0 2>$null)) {
                $diffLines.Add([string]$dl)
            }
        }
    }
    catch {
    }

    $curFile = ''
    $sysModFiles = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    $keyUriFiles = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    $guiAddedCodeLines = 0

    foreach ($dl in $diffLines) {
        if ($dl -match '^\+\+\+ b/(.+)$') {
            $curFile = $Matches[1].Trim().Replace('\', '/')
            continue
        }
        if (-not $dl.StartsWith('+') -or $dl.StartsWith('+++')) {
            continue
        }
        $added = $dl.Substring(1)

        if ($curFile -match '^(src|gui)/' -and $curFile -notmatch '(Tests|Test)\.cs$' -and $curFile -notmatch '^gui/NetZapret\.Gui\.Tests/') {
            if ($added -match '(?i)\b(Set-MpPreference|DisableRealtimeMonitoring|Set-DnsClientServerAddress)\b|netsh\s+interface\s+ip\s+set\s+dns') {
                [void]$sysModFiles.Add($curFile)
            }
        }

        if ($curFile -notmatch '^(tests|docs)/' -and $curFile -notmatch '\.md$' -and $curFile -notmatch '^gui/NetZapret\.Gui\.Tests/') {
            if ($added -match '(?i)\b(vless|vmess|trojan|hysteria2|tuic)://[^\s''"`<>]{12,}') {
                [void]$keyUriFiles.Add($curFile)
            }
        }

        if ($curFile -match '^gui/NetZapret\.Gui/.*\.cs$') {
            if (-not [string]::IsNullOrWhiteSpace($added) -and (-not ($added.Trim().StartsWith('//')))) {
                $guiAddedCodeLines++
            }
        }
    }

    if ($sysModFiles.Count -gt 0) {
        $warnings.Add('В диффе найдены вызовы смены DNS/Defender (' + (($sysModFiles | Sort-Object) -join ', ') + ') — сверьтесь с правилом безопасности в CONTRIBUTING.md.')
    }
    if ($keyUriFiles.Count -gt 0) {
        $warnings.Add('В диффе найдены ссылки протоколов vless/vmess/trojan/hysteria2 (' + (($keyUriFiles | Sort-Object) -join ', ') + ') — убедитесь, что это не реальные ключи.')
    }

    # 3. Устаревшие движки в tools\ относительно Prod: живой форк берёт свежие из Prod, а dotnet test — из tools\.
    if (-not [string]::IsNullOrWhiteSpace($ProdPath) -and (Test-Path -LiteralPath $ProdPath -PathType Container)) {
        try {
            $m = Get-SyncManifest -ProdPath $ProdPath -ForkPath $ForkPath
            $staleEngines = New-Object System.Collections.Generic.List[string]
            foreach ($ep in @(
                @{ Name = 'winws2.exe';         Pick = $m.Winws2Pick },
                @{ Name = 'sing-box.exe';       Pick = $m.SingBoxPick },
                @{ Name = 'tg-ws-proxy.exe';    Pick = $m.TgWsPick },
                @{ Name = 'dnscrypt-proxy.exe'; Pick = $m.DnsCryptPick }
            )) {
                if ($ep.Pick -and $ep.Pick.Source -eq 'prod-newer') {
                    $staleEngines.Add($ep.Name)
                }
            }
            if ($staleEngines.Count -gt 0) {
                $warnings.Add('В tools\ форка лежат движки старше Prod (' + ($staleEngines -join ', ') + ') — тесты могут падать на старом бинарнике, хотя живой форк подхватывает свежий из Prod.')
            }
        }
        catch {
        }
    }

    # 4. Мягкие напоминания по правилам PR.
    if ($branch -ieq 'master' -or $branch -ieq 'main') {
        $advisories.Add("Текущая ветка '$branch' — для PR лучше работать в отдельной ветке (feat/... или fix/...).")
    }
    $touchedPresets = @($changedSet | Where-Object { $_ -match '^presets/.+\.txt$' })
    if ($touchedPresets.Count -gt 0) {
        $advisories.Add('Затронуты пресеты (' + ($touchedPresets -join ', ') + ') — не переписывайте комментарии с историей замеров внутри секций.')
    }
    $touchedSrc = @($changedSet | Where-Object { $_ -match '^src/' })
    if ($guiAddedCodeLines -ge 50 -and $touchedSrc.Count -eq 0) {
        $advisories.Add("Добавлено $guiAddedCodeLines строк C# в gui/ без правок в src/ — проверьте, что переиспользуемая логика вынесена в src/.")
    }

    return [pscustomobject]@{
        Branch            = $branch
        ChangedFilesCount = $changedSet.Count
        BlockingIssues    = $blocking.ToArray()
        Warnings          = $warnings.ToArray()
        Advisories        = $advisories.ToArray()
    }
}
