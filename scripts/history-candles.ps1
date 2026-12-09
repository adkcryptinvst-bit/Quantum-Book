# Тестовая история свечей для разработки графика (решение ADK 2026-12-09): Binance и Bybit, USDT-перпетуалы,
# год назад от текущего месяца, интервалы 3m, 15m, 1h, 4h, 1d, 1w. Только публичные данные, без ключей.
# Кладёт исходные файлы бирж в "C:\Quantum Book\data\history\{биржа}\linear_perp\{СИМВОЛ}\candles\{интервал}\";
# в хранилище (market.db) их переносит программа позже (этапы 1Б и 4Б). Запущенную программу и её запись не трогает.
#
#   Binance: месячные и дневные архивы data.binance.vision как есть (ZIP с CSV), каждый сверяется с .CHECKSUM (SHA-256);
#            недельных архивов за последние годы у Binance нет — 1w берётся из REST (/fapi/v1/klines) в CSV.
#   Bybit:   архивов свечей нет — REST /v5/market/kline, CSV по месяцам: open_time,open,high,low,close,volume,turnover.
#            Текущий месяц пишется в файл *.partial.csv и докачивается при следующем запуске.
#
# Повторный запуск докачивает только недостающее. Ответы 403/418/429 не обходим: ждём Retry-After.
# Запуск:  powershell -ExecutionPolicy Bypass -File history-candles.ps1 [-Coins BTC,ETH] [-Months 12] [-Venues binance,bybit]
param(
    [string]$Coins = "BTC,ETH,SOL,INJ,HYPE,NEAR,LINK,ZEC,DOT,ARB",
    [string]$Intervals = "3m,15m,1h,4h,1d,1w",
    [string]$Venues = "binance,bybit",
    [int]$Months = 12,
    [string]$Root = "C:\Quantum Book",
    # Адреса бирж (меняются только для проверки скрипта).
    [string]$BinanceData = "https://data.binance.vision",
    [string]$BinanceApi = "https://fapi.binance.com",
    [string]$BybitApi = "https://api.bybit.com"
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$Invariant = [Globalization.CultureInfo]::InvariantCulture
$Utf8 = New-Object Text.UTF8Encoding $false
$Epoch = New-Object DateTime 1970, 1, 1, 0, 0, 0, ([DateTimeKind]::Utc)
$UserAgent = @{ "User-Agent" = "QuantumBook-History" }

$IntervalMinutes = @{ "3m" = 3; "15m" = 15; "1h" = 60; "4h" = 240; "1d" = 1440; "1w" = 10080 }
$BybitInterval = @{ "3m" = "3"; "15m" = "15"; "1h" = "60"; "4h" = "240"; "1d" = "D"; "1w" = "W" }

function ToMs([DateTime]$time) { return [int64]($time - $Epoch).TotalMilliseconds }
function FromMs([int64]$ms) { return $Epoch.AddMilliseconds($ms) }
function Month([DateTime]$time) { return $time.ToString("yyyy-MM", $Invariant) }
function Day([DateTime]$time) { return $time.ToString("yyyy-MM-dd", $Invariant) }

# Период: с первого числа месяца, который был $Months месяцев назад, по вчерашний день UTC включительно.
$today = [DateTime]::UtcNow.Date
$cutoff = $today                                   # исключительная граница: свечи, закрытые до полуночи UTC
$cutoffMs = ToMs $cutoff
$from = (New-Object DateTime $today.Year, $today.Month, 1, 0, 0, 0, ([DateTimeKind]::Utc)).AddMonths(-$Months)
$currentMonth = New-Object DateTime $today.Year, $today.Month, 1, 0, 0, 0, ([DateTimeKind]::Utc)

$coinList = @($Coins -split '[,; ]+' | Where-Object { $_ } | ForEach-Object { $_.Trim().ToUpperInvariant() })
$intervalList = @($Intervals -split '[,; ]+' | Where-Object { $_ } | ForEach-Object { $_.Trim() })
$venueList = @($Venues -split '[,; ]+' | Where-Object { $_ } | ForEach-Object { $_.Trim().ToLowerInvariant() })
foreach ($interval in $intervalList) {
    if (-not $IntervalMinutes.ContainsKey($interval)) { Write-Host "Неизвестный интервал $interval (можно: 3m 15m 1h 4h 1d 1w)." -ForegroundColor Red; exit 1 }
}
foreach ($venue in $venueList) {
    if ($venue -notin @("binance", "bybit")) { Write-Host "Неизвестная биржа $venue (можно: binance, bybit)." -ForegroundColor Red; exit 1 }
}

$history = Join-Path $Root "data\history"
$logs = Join-Path $Root "logs"
New-Item -ItemType Directory -Force -Path $history, $logs | Out-Null
$log = Join-Path $logs ("history-candles-{0}.log" -f [DateTime]::UtcNow.ToString("yyyy-MM-dd_HHmmss", $Invariant))

function Log([string]$text, [string]$color = "") {
    $line = "{0}  {1}" -f [DateTime]::UtcNow.ToString("HH:mm:ss", $Invariant), $text
    [IO.File]::AppendAllText($log, $line + "`r`n", $Utf8)
    if ($color) { Write-Host $line -ForegroundColor $color } else { Write-Host $line }
}

function StatusOf($exception) {
    try { if ($exception.Response) { return [int]$exception.Response.StatusCode } } catch { }
    return 0
}

function RetryAfterOf($exception) {
    $value = $null
    try { $value = $exception.Response.Headers["Retry-After"] } catch { }                      # Windows PowerShell 5.1
    if (-not $value) { try { $value = $exception.Response.Headers.RetryAfter.Delta.TotalSeconds } catch { } }   # PowerShell 7
    try { if ($value) { return [Math]::Max(1, [int][double]$value) } } catch { }
    return 30
}

# Запрос с ожиданием при 403/418/429 (лимит биржи) и коротким повтором при сбое сети. 404 → $null.
function Fetch([string]$uri, [string]$outFile = "") {
    for ($attempt = 1; $attempt -le 6; $attempt++) {
        try {
            if ($outFile) {
                Invoke-WebRequest -Uri $uri -OutFile $outFile -UseBasicParsing -Headers $UserAgent -TimeoutSec 120 | Out-Null
                return $true
            }
            return Invoke-RestMethod -Uri $uri -Headers $UserAgent -TimeoutSec 60
        } catch {
            $status = StatusOf $_.Exception
            if ($status -eq 404) { return $null }
            if ($status -in @(403, 418, 429)) {
                $wait = RetryAfterOf $_.Exception
                Log ("Биржа ответила {0}: ждём {1} с, как она просит ({2})" -f $status, $wait, $uri) "Yellow"
                Start-Sleep -Seconds $wait
                continue
            }
            if ($attempt -eq 6) { throw }
            Log ("Сбой запроса ({0}), повтор через {1} с: {2}" -f $_.Exception.Message, (5 * $attempt), $uri) "Yellow"
            Start-Sleep -Seconds (5 * $attempt)
        }
    }
    throw "запрос не удался: $uri"
}

$summary = New-Object System.Collections.Generic.List[string]

# ---------- Binance: архивы data.binance.vision ----------

function BinanceArchive([string]$symbol, [string]$interval, [string]$kind, [string]$stamp, [string]$folder) {
    $name = "$symbol-$interval-$stamp.zip"
    $target = Join-Path $folder $name
    $uri = "$BinanceData/data/futures/um/$kind/klines/$symbol/$interval/$name"
    $checksumFile = Join-Path $folder ".$name.CHECKSUM"
    try {
        if ($null -eq (Fetch "$uri.CHECKSUM" $checksumFile)) { return "missing" }
        $expected = ((Get-Content -Path $checksumFile -Raw).Trim() -split '\s+')[0].ToLowerInvariant()
    } finally {
        if (Test-Path $checksumFile) { Remove-Item -Force $checksumFile }
    }

    if ((Test-Path $target) -and (Get-FileHash -Path $target -Algorithm SHA256).Hash.ToLowerInvariant() -eq $expected) { return "kept" }
    $part = "$target.part"
    try {
        if ($null -eq (Fetch $uri $part)) { return "missing" }
        $actual = (Get-FileHash -Path $part -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -ne $expected) { throw "контрольная сумма не совпала: $name" }
        Move-Item -Force -Path $part -Destination $target
        return "new"
    } finally {
        if (Test-Path $part) { Remove-Item -Force $part }
    }
}

function BinanceWeekly([string]$symbol, [string]$folder) {
    # Недельных архивов за последние годы нет: берём закрытые недельные свечи из REST в формате архива.
    $uri = "$BinanceApi/fapi/v1/klines?symbol=$symbol&interval=1w&startTime=$(ToMs $from)&limit=200"
    $rows = Fetch $uri
    if ($null -eq $rows) { return 0 }
    $lines = New-Object System.Collections.Generic.List[string]
    $lines.Add("open_time,open,high,low,close,volume,close_time,quote_volume,count,taker_buy_volume,taker_buy_quote_volume,ignore")
    foreach ($row in $rows) {
        if ([int64]$row[6] -ge $cutoffMs) { continue }   # неделя ещё не закрыта
        $lines.Add((@($row) | ForEach-Object { [string]::Format($Invariant, "{0}", $_) }) -join ",")
    }
    $target = Join-Path $folder "$symbol-1w.csv"
    [IO.File]::WriteAllLines("$target.part", $lines, $Utf8)
    Move-Item -Force -Path "$target.part" -Destination $target
    return $lines.Count - 1
}

function Binance([string]$symbol) {
    foreach ($interval in $intervalList) {
        $folder = Join-Path $history "binance\linear_perp\$symbol\candles\$interval"
        New-Item -ItemType Directory -Force -Path $folder | Out-Null
        if ($interval -eq "1w") {
            $count = BinanceWeekly $symbol $folder
            $line = "binance  {0,-10} {1,-4} закрытых недель: {2}" -f $symbol, $interval, $count
            $summary.Add($line)
            Log $line
            continue
        }

        $new = 0; $kept = 0; $missing = New-Object System.Collections.Generic.List[string]
        for ($month = $from; $month -lt $currentMonth; $month = $month.AddMonths(1)) {
            $result = BinanceArchive $symbol $interval "monthly" (Month $month) $folder
            if ($result -eq "new") { $new++ } elseif ($result -eq "kept") { $kept++ } else { $missing.Add((Month $month)) }
        }
        # Текущий месяц — дневными архивами (публикуются около 07:00–09:00 UTC следующего дня).
        for ($day = $currentMonth; $day -lt $cutoff; $day = $day.AddDays(1)) {
            $result = BinanceArchive $symbol $interval "daily" (Day $day) $folder
            if ($result -eq "new") { $new++ } elseif ($result -eq "kept") { $kept++ } else { $missing.Add((Day $day)) }
        }
        $line = "binance  {0,-10} {1,-4} новых файлов: {2}, уже были: {3}" -f $symbol, $interval, $new, $kept
        if ($missing.Count -gt 0) { $line += "; нет у биржи: " + ($missing -join " ") }
        $summary.Add($line)
        Log $line
    }
}

# ---------- Bybit: REST /v5/market/kline ----------

function BybitMonth([string]$symbol, [string]$interval, [DateTime]$month, [string]$folder) {
    $stepMs = [int64]$IntervalMinutes[$interval] * 60000
    $startMs = ToMs $month
    $endMs = [Math]::Min((ToMs $month.AddMonths(1)), $cutoffMs) - 1
    $rows = @{}
    $s = $startMs
    while ($s -le $endMs) {
        $e = [Math]::Min($s + (1000 * $stepMs) - 1, $endMs)   # окно не больше 1000 свечей — ответ без обрезки
        $uri = "$BybitApi/v5/market/kline?category=linear&symbol=$symbol&interval=$($BybitInterval[$interval])&start=$s&end=$e&limit=1000"
        $answer = Fetch $uri
        if ($null -eq $answer) { throw "Bybit не отвечает на $uri" }
        if ($answer.retCode -eq 10006) { Log "Bybit: слишком часто, ждём 10 с" "Yellow"; Start-Sleep -Seconds 10; continue }
        if ($answer.retCode -ne 0) { return @{ Error = "Bybit: $($answer.retMsg) (код $($answer.retCode))" } }
        foreach ($row in $answer.result.list) {
            $open = [int64]$row[0]
            if ($open + $stepMs -gt $cutoffMs) { continue }   # свеча ещё не закрыта к полуночи UTC
            $rows[$open] = (@($row) -join ",")
        }
        $s = $e + 1
        Start-Sleep -Milliseconds 120
    }

    $opens = @($rows.Keys | Sort-Object)
    $gaps = 0
    for ($i = 1; $i -lt $opens.Count; $i++) {
        if ($interval -ne "1w" -and $opens[$i] - $opens[$i - 1] -ne $stepMs) { $gaps++ }
    }
    # Месяц закрыт, когда закрыта и последняя его свеча (недельная, начатая в конце месяца, кончается позже).
    $complete = (ToMs $month.AddMonths(1)) + $(if ($interval -eq "1w") { 7 * 86400000 } else { 0 }) -le $cutoffMs
    $name = "$symbol-$interval-$(Month $month)"
    $target = Join-Path $folder ($(if ($complete) { "$name.csv" } else { "$name.partial.csv" }))
    $lines = New-Object System.Collections.Generic.List[string]
    $lines.Add("open_time,open,high,low,close,volume,turnover")
    foreach ($open in $opens) { $lines.Add($rows[$open]) }
    [IO.File]::WriteAllLines("$target.part", $lines, $Utf8)
    Move-Item -Force -Path "$target.part" -Destination $target
    if ($complete) {
        $partial = Join-Path $folder "$name.partial.csv"
        if (Test-Path $partial) { Remove-Item -Force $partial }
    }
    return @{ Rows = $opens.Count; Gaps = $gaps }
}

function Bybit([string]$symbol) {
    foreach ($interval in $intervalList) {
        $folder = Join-Path $history "bybit\linear_perp\$symbol\candles\$interval"
        New-Item -ItemType Directory -Force -Path $folder | Out-Null
        $rows = 0; $kept = 0; $gaps = 0; $problem = $null
        for ($month = $from; $month -lt $cutoff; $month = $month.AddMonths(1)) {
            $done = Join-Path $folder "$symbol-$interval-$(Month $month).csv"
            if (Test-Path $done) { $kept++; continue }      # закрытый месяц уже скачан целиком
            $result = BybitMonth $symbol $interval $month $folder
            if ($result.Error) { $problem = $result.Error; break }
            $rows += $result.Rows; $gaps += $result.Gaps
        }
        $line = "bybit    {0,-10} {1,-4} свечей скачано: {2}, месяцев уже было: {3}" -f $symbol, $interval, $rows, $kept
        if ($gaps -gt 0) { $line += "; разрывов в ряду: $gaps" }
        if ($problem) { $line += "; ОСТАНОВЛЕНО: $problem" }
        $summary.Add($line)
        Log $line
    }
}

# ---------- Запуск ----------

Log ("Свечи {0} … {1} (UTC), монеты: {2}; интервалы: {3}; биржи: {4}" -f (Day $from), (Day $cutoff.AddDays(-1)), ($coinList -join " "), ($intervalList -join " "), ($venueList -join " "))
Log "Папка: $history"
$started = Get-Date
foreach ($coin in $coinList) {
    $symbol = if ($coin.EndsWith("USDT")) { $coin } else { "${coin}USDT" }
    foreach ($venue in $venueList) {
        try {
            if ($venue -eq "binance") { Binance $symbol } else { Bybit $symbol }
        } catch {
            $line = "{0,-8} {1,-10} ОШИБКА: {2}" -f $venue, $symbol, $_.Exception.Message
            $summary.Add($line)
            Log $line "Red"
        }
    }
}

$bytes = (Get-ChildItem -Path $history -Recurse -File | Measure-Object -Property Length -Sum).Sum
Log ("Готово за {0:N0} мин. В папке истории {1:N1} МБ. Журнал: {2}" -f ((Get-Date) - $started).TotalMinutes, ($bytes / 1MB), $log) "Green"
Write-Host ""
Write-Host "Итог:"
$summary | ForEach-Object { Write-Host "  $_" }
