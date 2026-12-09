#Requires -Version 5.1
# ============================================================
# Обновление службы MPIC: публикация на машине разработки и
# доставка на сервер (SMB) + управление службой (WinRM).
#
# Принципы:
#   * удалённая папка НИКОГДА не очищается (robocopy /E, а не /MIR):
#     файлы состояния processed_letters.json, notification_state.json и
#     Megaplan\Token\* должны переживать обновление (см. DEPLOY.md);
#   * служба останавливается непосредственно перед копированием и
#     обязательно поднимается обратно, в том числе при ошибке;
#   * предыдущая локальная публикация сохраняется в publish_prev — откат
#     выполняется повторным запуском с -SkipPublish после возврата папки.
#
# Примеры:
#   .\updateMPIC.ps1                   # обычное обновление
#   .\updateMPIC.ps1 -DryRun           # только проверки, ничего не менять
#   .\updateMPIC.ps1 -SkipPublish      # залить уже готовую папку publish
#   .\updateMPIC.ps1 -SkipStopService  # скопировать, не трогая службу
#   .\updateMPIC.ps1 -Incremental      # не удалять publish перед сборкой
# ============================================================

[CmdletBinding()]
param(
    [switch]$Incremental,      # Не удалять локальную папку публикации перед сборкой
    [switch]$SkipPublish,      # Пропустить dotnet publish (использовать готовую папку)
    [switch]$SkipStopService,  # Не останавливать и не запускать службу
    [switch]$DryRun            # Только проверить окружение, ничего не менять
)

# ------------------------------------------------------------
# 1. ОСНОВНЫЕ ПЕРЕМЕННЫЕ (меняйте здесь)
# ------------------------------------------------------------

# --- Что публикуем ---
# Допустимые значения: "Solution" | "Project"
# Внимание: при "Solution" все проекты решения публикуются в один --output,
# для MPIC это лишний шум — используется "Project".
$PublishTarget      = "Project"

# --- Локальная машина ---
$ProjectPath        = $PSScriptRoot               # Корень репозитория (папка скрипта)
$SolutionName       = "MPIC.slnx"                 # Имя файла решения (если PublishTarget = "Solution")
$ProjectName        = "MPIC\MPIC.csproj"          # csproj ОТНОСИТЕЛЬНО $ProjectPath (если PublishTarget = "Project")
$PublishSubPath     = "publish"                   # Подпапка для публикации
$PrevPublishSubPath = "publish_prev"              # Копия предыдущей публикации (для отката)
$Configuration      = "Release"                   # Конфигурация сборки
$LogDir             = "C:\Temp"                   # Папка для логов

# --- Удалённая машина ---
$RemoteComputer     = "192.168.1.196"             # Имя/IP удалённой машины
$RemoteLocalPath    = "C:\MPIC"                   # Тот же путь, но локальный на удалённой машине
$ServiceName        = "MPIC"                      # Имя службы Windows

# --- Что нельзя трогать на сервере ---
# Каталоги: не копируются с машины разработки и не удаляются на сервере.
$ExcludeDirs        = @("Logs", "Megaplan\Token")
# Файлы: не перезаписываются на сервере, даже если случайно попали в publish.
$ExcludeFiles       = @("processed_letters.json", "processed_letters.json.tmp", "notification_state.json")
# Файлы состояния — только для отчёта после копирования (должны существовать после обновления).
$StateFiles         = @("processed_letters.json", "notification_state.json", "Megaplan\Token\token.json", "Megaplan\Token\token_exp_at.txt")

# --- Поведение ---
$StopServiceTimeout = 60                          # Секунд ожидания остановки службы
$StartServiceWait   = 15                          # Секунд ожидания запуска службы
$RobocopyThreads    = 16                          # Потоков robocopy

# ------------------------------------------------------------
# 2. ПРОИЗВОДНЫЕ ПЕРЕМЕННЫЕ (не меняйте без необходимости)
# ------------------------------------------------------------

$ErrorActionPreference = "Stop"
$Timestamp             = Get-Date -Format 'yyyyMMdd_HHmmss'
$script:LogFile        = Join-Path $LogDir "MPIC_Update_$Timestamp.log"
$script:LogReady       = $false
$script:ServiceStopped = $false

# Join-Path склеивает строки, поэтому абсолютный $PublishSubPath нужно проверять отдельно
function Resolve-LocalPath {
    param([string]$Base, [string]$Child)
    if ([IO.Path]::IsPathRooted($Child)) { return [IO.Path]::GetFullPath($Child) }
    return [IO.Path]::GetFullPath((Join-Path $Base $Child))
}

$PublishPath     = Resolve-LocalPath $ProjectPath $PublishSubPath
$PrevPublishPath = Resolve-LocalPath $ProjectPath $PrevPublishSubPath
$RobocopyLog     = Join-Path $LogDir "MPIC_Robocopy_$Timestamp.log"

# Локальный путь на сервере -> UNC-путь административного ресурса (C:\MPIC -> \\host\C$\MPIC)
if ($RemoteLocalPath -notmatch '^[A-Za-z]:\\') {
    throw "RemoteLocalPath должен быть абсолютным путём вида 'C:\MPIC', получено: '$RemoteLocalPath'"
}
$RemoteSharePath = '\\{0}\{1}${2}' -f $RemoteComputer, $RemoteLocalPath.Substring(0, 1), $RemoteLocalPath.Substring(2)

# Что именно передавать в dotnet publish
switch ($PublishTarget) {
    "Solution" {
        $PublishInput       = Resolve-LocalPath $ProjectPath $SolutionName
        $PublishDescription = "решение '$SolutionName'"
    }
    "Project" {
        $PublishInput       = Resolve-LocalPath $ProjectPath $ProjectName
        $PublishDescription = "проект '$ProjectName'"
    }
    default {
        throw "Недопустимое значение PublishTarget='$PublishTarget'. Ожидается 'Solution' или 'Project'."
    }
}

# ------------------------------------------------------------
# 3. ФУНКЦИИ
# ------------------------------------------------------------

function Write-Log {
    param(
        [string]$Message,
        [string]$Level = "INFO"
    )
    $ts       = Get-Date -Format "yyyy-MM-dd HH:mm:ss"
    $logEntry = "[$ts] [$Level] $Message"

    switch ($Level) {
        "ERROR" { Write-Host $logEntry -ForegroundColor Red }
        "WARN"  { Write-Host $logEntry -ForegroundColor Yellow }
        "OK"    { Write-Host $logEntry -ForegroundColor Green }
        default { Write-Host $logEntry }
    }

    if (-not $script:LogReady) {
        try {
            if (-not (Test-Path -LiteralPath $LogDir)) {
                New-Item -ItemType Directory -Path $LogDir -Force | Out-Null
            }
            $script:LogReady = $true
        } catch {
            # Папка логов недоступна — пишем рядом со скриптом
            $script:LogFile  = Join-Path $PWD.Path "MPIC_Update_$Timestamp.log"
            $script:LogReady = $true
            Write-Host "НЕ УДАЛОСЬ СОЗДАТЬ '$LogDir', лог: $($script:LogFile)" -ForegroundColor Yellow
        }
    }

    try {
        Add-Content -LiteralPath $script:LogFile -Value $logEntry -Encoding UTF8 -ErrorAction Stop
    } catch {
        Write-Host "НЕ УДАЛОСЬ ЗАПИСАТЬ В ЛОГ: $logEntry" -ForegroundColor Red
    }
}

function Invoke-RemoteScript {
    param(
        [scriptblock]$ScriptBlock,
        [object[]]$ArgumentList = @()
    )
    Invoke-Command -ComputerName $RemoteComputer -ScriptBlock $ScriptBlock -ArgumentList $ArgumentList -ErrorAction Stop
}

function Test-RemoteEnvironment {
    Write-Log "Проверка доступности '$RemoteSharePath'..."
    if (-not (Test-Path -LiteralPath $RemoteSharePath)) {
        throw "Недоступен UNC-путь '$RemoteSharePath'. Проверьте: узел $RemoteComputer в сети, административный ресурс 'C$' открыт, у текущего пользователя есть права на сервере."
    }
    Write-Log "  UNC-путь доступен" "OK"

    if ($SkipStopService) {
        Write-Log "  SkipStopService: проверки WinRM и службы пропущены" "WARN"
        return
    }

    Write-Log "Проверка WinRM и службы '$ServiceName' на $RemoteComputer..."
    $remote = Invoke-RemoteScript -ScriptBlock {
        param($AppPath, $ServiceName)
        $svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
        [pscustomobject]@{
            Machine   = $env:COMPUTERNAME
            AppPathOk = Test-Path -LiteralPath $AppPath
            Service   = if ($svc) { $svc.Status.ToString() } else { 'NOTFOUND' }
        }
    } -ArgumentList @($RemoteLocalPath, $ServiceName)

    $dirState = if ($remote.AppPathOk) { "есть" } else { "НЕТ" }
    Write-Log "  Узел: $($remote.Machine); каталог '$RemoteLocalPath': $dirState; служба: $($remote.Service)"

    if (-not $remote.AppPathOk) { throw "На сервере нет каталога '$RemoteLocalPath'" }
    if ($remote.Service -eq 'NOTFOUND') { throw "На сервере нет службы '$ServiceName'" }
    if ($remote.Service -match 'Pending') { throw "Служба '$ServiceName' в состоянии $($remote.Service) — дождитесь завершения операции и повторите" }
}

function Stop-RemoteService {
    Write-Log "Остановка службы '$ServiceName' на $RemoteComputer..."
    $result = Invoke-RemoteScript -ScriptBlock {
        param($ServiceName, $Timeout)
        $svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
        if (-not $svc) { return "NOTFOUND" }
        if ($svc.Status -eq 'Stopped') { return "ALREADY_STOPPED" }
        try {
            Stop-Service -Name $ServiceName -Force -NoWait
        } catch {
            return "ERROR: $($_.Exception.Message)"
        }
        $waited = 0
        while ($waited -lt $Timeout) {
            Start-Sleep -Seconds 1
            $waited++
            $svc = Get-Service -Name $ServiceName
            if ($svc.Status -eq 'Stopped') { return "STOPPED" }
        }
        return "TIMEOUT:$($svc.Status)"
    } -ArgumentList @($ServiceName, $StopServiceTimeout)

    Write-Log "  Результат остановки: $result"
    return $result
}

function Start-RemoteService {
    Write-Log "Запуск службы '$ServiceName' на $RemoteComputer..."
    $result = Invoke-RemoteScript -ScriptBlock {
        param($ServiceName, $Timeout, $AppPath)
        $svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
        if (-not $svc) { return [pscustomobject]@{ Status = 'NOTFOUND'; LogFile = ''; LogExists = $false } }

        try {
            if ($svc.Status -ne 'Running') { Start-Service -Name $ServiceName }
        } catch {
            return [pscustomobject]@{ Status = "ERROR: $($_.Exception.Message)"; LogFile = ''; LogExists = $false }
        }

        $waited = 0
        while ($waited -lt $Timeout) {
            Start-Sleep -Seconds 1
            $waited++
            $svc = Get-Service -Name $ServiceName
            if ($svc.Status -eq 'Running') { break }
            if ($svc.Status -eq 'Stopped') {
                # Хост мог стартовать и сразу упасть
                return [pscustomobject]@{ Status = 'STOPPED_AFTER_START'; LogFile = ''; LogExists = $false }
            }
        }

        if ($svc.Status -ne 'Running') {
            return [pscustomobject]@{ Status = "TIMEOUT:$($svc.Status)"; LogFile = ''; LogExists = $false }
        }

        # Даём сервису время на первый цикл и проверяем, что файловый лог пишется
        Start-Sleep -Seconds 5
        $svc = Get-Service -Name $ServiceName
        $appLog = Join-Path (Join-Path $AppPath 'Logs') ("app_" + (Get-Date -Format 'yyyyMMdd') + ".log")
        return [pscustomobject]@{
            Status    = $svc.Status.ToString()
            LogFile   = $appLog
            LogExists = Test-Path -LiteralPath $appLog
        }
    } -ArgumentList @($ServiceName, $StartServiceWait, $RemoteLocalPath)

    Write-Log "  Статус службы после запуска: $($result.Status)"
    return $result
}

# ------------------------------------------------------------
# 4. ОСНОВНОЙ СЦЕНАРИЙ
# ------------------------------------------------------------

try {
    Write-Log "=============================================="
    Write-Log "Начало обновления сервиса '$ServiceName'"
    Write-Log "Лог-файл: $script:LogFile"
    Write-Log "Цель публикации: $PublishDescription"
    Write-Log "Путь публикации: $PublishInput"
    Write-Log "Публикация: $PublishPath"
    Write-Log "Предыдущая публикация: $PrevPublishPath"
    Write-Log "Сервер: $RemoteComputer, каталог: $RemoteLocalPath"
    Write-Log "Копирование: $RemoteSharePath (без очистки, /E)"
    Write-Log "Incremental: $Incremental | SkipPublish: $SkipPublish | SkipStopService: $SkipStopService | DryRun: $DryRun"
    Write-Log "=============================================="

    # --- Предполётные проверки (до любых изменений) ---
    if (-not $SkipPublish) {
        if (-not (Test-Path -LiteralPath $ProjectPath)) { throw "Директория проекта не найдена: $ProjectPath" }
        if (-not (Test-Path -LiteralPath $PublishInput)) { throw "Файл для публикации не найден: $PublishInput" }
    } elseif (-not (Test-Path -LiteralPath $PublishPath)) {
        throw "SkipPublish указан, но папка публикации не найдена: $PublishPath"
    }

    Test-RemoteEnvironment

    if ($DryRun) {
        Write-Log "DryRun: изменения не вносятся." "WARN"
        $plan = if ($SkipPublish) { "пропуск (используется $PublishPath)" } else { "dotnet publish $PublishInput -c $Configuration -o $PublishPath" }
        Write-Log "  план: $plan"
        Write-Log "  план: robocopy $PublishPath -> $RemoteSharePath /E /XD $($ExcludeDirs -join ' ') /XF $($ExcludeFiles -join ' ')"
        Write-Log "  план: остановка службы '$ServiceName' -> копирование -> запуск службы"
        exit 0
    }

    # --- Публикация ---
    if (-not $SkipPublish) {
        if (-not $Incremental) {
            if (Test-Path -LiteralPath $PublishPath) {
                if (Test-Path -LiteralPath $PrevPublishPath) {
                    Remove-Item -LiteralPath $PrevPublishPath -Recurse -Force
                }
                Move-Item -LiteralPath $PublishPath -Destination $PrevPublishPath
                Write-Log "Предыдущая публикация сохранена: $PrevPublishPath" "OK"
            }
        } else {
            Write-Log "Incremental: папка публикации не очищается, старые файлы могут остаться" "WARN"
        }

        Write-Log "Запуск dotnet publish для $PublishDescription..."
        & dotnet publish $PublishInput --configuration $Configuration --output $PublishPath
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish завершился с кодом $LASTEXITCODE" }
        Write-Log "dotnet publish выполнен успешно" "OK"
    } else {
        Write-Log "SkipPublish: используем существующую папку публикации" "WARN"
    }

    if (-not (Test-Path -LiteralPath $PublishPath)) { throw "Папка публикации не найдена: $PublishPath" }
    if (-not (Test-Path -LiteralPath (Join-Path $PublishPath 'MPIC.exe'))) {
        throw "В папке публикации нет MPIC.exe — похоже, опубликован не тот проект"
    }

    $srcDll = Get-Item -LiteralPath (Join-Path $PublishPath 'MPIC.dll')
    $fileCount = (Get-ChildItem -Path $PublishPath -Recurse -File).Count
    Write-Log "Файлов в папке публикации: $fileCount, MPIC.dll: $($srcDll.Length) байт, $($srcDll.LastWriteTime)"
    if ($fileCount -eq 0) { throw "Папка публикации пуста" }

    # --- Остановка службы (только перед копированием) ---
    if (-not $SkipStopService) {
        $stopResult = Stop-RemoteService
        if ($stopResult -notin @('STOPPED', 'ALREADY_STOPPED')) {
            throw "Служба '$ServiceName' не остановлена ($stopResult) — копирование отменено"
        }
        $script:ServiceStopped = $true
    } else {
        Write-Log "SkipStopService: служба не останавливается, файлы могут быть заняты" "WARN"
    }

    # --- Копирование (без удаления на сервере) ---
    Write-Log "Копирование файлов в '$RemoteSharePath'..."
    $robocopyArgs = @(
        $PublishPath,
        $RemoteSharePath.TrimEnd('\'),
        "/E",
        "/R:2", "/W:2",
        "/MT:$RobocopyThreads",
        "/NFL", "/NDL", "/NJH", "/NJS", "/NP",
        "/XD"
    )
    # Исключения задаются абсолютными путями к источнику: /XD по имени не
    # защищает вложенные каталоги (Megaplan\Token) от копирования.
    $robocopyArgs += @($ExcludeDirs | ForEach-Object { Join-Path $PublishPath $_ })
    $robocopyArgs += "/XF"
    $robocopyArgs += $ExcludeFiles
    $robocopyArgs += "/LOG:$RobocopyLog"

    & robocopy @robocopyArgs | Out-Null
    $rc = $LASTEXITCODE
    # robocopy: 0-7 — успех, >=8 — ошибка
    if ($rc -ge 8) {
        if (Test-Path -LiteralPath $RobocopyLog) {
            Get-Content -LiteralPath $RobocopyLog |
                Where-Object { $_ -match 'ОШИБКА|ERROR|0x[0-9A-Fa-f]{8}' } |
                Select-Object -First 20 |
                ForEach-Object { Write-Log "  $_" "ERROR" }
        }
        throw "robocopy завершился с кодом $rc (полный лог: $RobocopyLog)"
    }
    Write-Log "Копирование завершено (robocopy exit code: $rc, лог: $RobocopyLog)" "OK"

    # --- Проверка, что на сервере действительно новая сборка ---
    $dstDll = Get-Item -LiteralPath (Join-Path $RemoteSharePath 'MPIC.dll') -ErrorAction SilentlyContinue
    if (-not $dstDll) { throw "После копирования на сервере нет MPIC.dll ($RemoteSharePath)" }
    if ($dstDll.Length -ne $srcDll.Length) {
        throw "Размер MPIC.dll на сервере ($($dstDll.Length)) не совпадает с локальным ($($srcDll.Length))"
    }
    Write-Log "MPIC.dll на сервере совпадает по размеру ($($dstDll.Length) байт, $($dstDll.LastWriteTime))" "OK"

    # --- Отчёт по файлам состояния ---
    $stateReport = foreach ($rel in $StateFiles) {
        $exists = Test-Path -LiteralPath (Join-Path $RemoteSharePath $rel)
        "$rel=$(if ($exists) { 'есть' } else { 'нет' })"
    }
    Write-Log "Состояние: $($stateReport -join '; ')"
    if (-not (Test-Path -LiteralPath (Join-Path $RemoteSharePath 'processed_letters.json'))) {
        Write-Log "  processed_letters.json отсутствует — сервис создаст его заново (история не догоняется)" "WARN"
    }

    # --- Запуск службы ---
    if (-not $SkipStopService) {
        $start = Start-RemoteService
        if ($start.Status -ne 'Running') {
            throw "Служба '$ServiceName' не запустилась: $($start.Status). Смотрите Event Viewer и Logs на сервере."
        }
        Write-Log "Служба успешно запущена" "OK"
        if ($start.LogExists) {
            Write-Log "Файловый лог пишется: $($start.LogFile)" "OK"
        } else {
            Write-Log "Файловый лог ещё не создан: $($start.LogFile) — проверьте вручную через минуту" "WARN"
        }
    } else {
        Write-Log "SkipStopService: служба не запускается" "WARN"
    }

    Write-Log "=============================================="
    Write-Log "Обновление завершено успешно" "OK"
    exit 0
}
catch {
    Write-Log "ОШИБКА: $($_.Exception.Message)" "ERROR"
    Write-Log "Стек: $($_.ScriptStackTrace)" "ERROR"

    if ($script:ServiceStopped) {
        try {
            $start = Start-RemoteService
            if ($start.Status -eq 'Running') {
                Write-Log "  Служба поднята обратно: $($start.Status)" "OK"
            } else {
                Write-Log "  Служба всё ещё не работает: $($start.Status)" "ERROR"
            }
        } catch {
            Write-Log "  Не удалось перезапустить службу: $($_.Exception.Message)" "ERROR"
        }
        if (Test-Path -LiteralPath $PrevPublishPath) {
            Write-Log "  Откат: верните локально '$PrevPublishPath' в '$PublishPath' и повторите с -SkipPublish" "WARN"
        }
    }

    Write-Log "Скрипт завершился с ошибкой. Лог: $($script:LogFile)" "ERROR"
    exit 1
}
