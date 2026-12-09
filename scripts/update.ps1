# Установка сборки Quantum Book из выпусков GitHub в "C:\Quantum Book\app\versions\<тег>" без ручного скачивания архива.
# Работающую копию не трогает: ярлык «Quantum Book» переключается на новую версию, она откроется при следующем запуске.
# Запуск:  powershell -ExecutionPolicy Bypass -File update.ps1 [-Channel main|prN]
#   -Channel main  — рабочие сборки (по умолчанию);  -Channel pr8 — тестовые сборки PR #8.
param(
    [string]$Channel = "main",
    [string]$Root = "C:\Quantum Book",
    [string]$Repo = "adkcryptinvst-bit/Quantum-Book"
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

if ($Channel -notmatch '^(main|pr[0-9]{1,6})$') {
    Write-Host "Канал должен быть main или prN (например pr8)." -ForegroundColor Red
    exit 1
}

$headers = @{ "User-Agent" = "QuantumBook-Updater"; "Accept" = "application/vnd.github+json" }
Write-Host "Ищу сборки канала $Channel ..."
$releases = Invoke-RestMethod -Uri "https://api.github.com/repos/$Repo/releases?per_page=100" -Headers $headers
$pattern = "^build-([0-9]+)-$Channel$"
$best = $releases |
    Where-Object { -not $_.draft -and $_.tag_name -match $pattern } |
    Sort-Object { [int]($_.tag_name -replace '^build-([0-9]+)-.*$', '$1') } -Descending |
    Select-Object -First 1
if (-not $best) {
    Write-Host "Сборок канала $Channel нет." -ForegroundColor Yellow
    exit 1
}

$tag = $best.tag_name
$versions = Join-Path $Root "app\versions"
$target = Join-Path $versions $tag
$exe = Join-Path $target "QuantumBook.exe"

if (Test-Path $exe) {
    Write-Host "Сборка $tag уже скачана."
} else {
    $zipAsset = $best.assets | Where-Object { $_.name -eq "QuantumBook-win-x64.zip" } | Select-Object -First 1
    $shaAsset = $best.assets | Where-Object { $_.name -eq "QuantumBook-win-x64.zip.sha256" } | Select-Object -First 1
    if (-not $zipAsset -or -not $shaAsset) {
        Write-Host "В выпуске $tag нет архива или контрольной суммы." -ForegroundColor Red
        exit 1
    }

    New-Item -ItemType Directory -Force -Path $versions | Out-Null
    $zip = Join-Path $versions ".download-$tag.zip"
    $sha = Join-Path $versions ".download-$tag.sha256"
    $tmp = Join-Path $versions ".tmp-$tag"
    try {
        Write-Host ("Скачиваю {0} ({1:N0} МБ) ..." -f $tag, ($zipAsset.size / 1MB))
        Invoke-WebRequest -Uri $shaAsset.browser_download_url -OutFile $sha -UseBasicParsing -Headers @{ "User-Agent" = "QuantumBook-Updater" }
        Invoke-WebRequest -Uri $zipAsset.browser_download_url -OutFile $zip -UseBasicParsing -Headers @{ "User-Agent" = "QuantumBook-Updater" }
        $expected = ((Get-Content -Path $sha -Raw).Trim() -split '\s+')[0].ToLowerInvariant()
        $actual = (Get-FileHash -Path $zip -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($expected -ne $actual) {
            Write-Host "Контрольная сумма не совпала — архив испорчен при скачивании. Ничего не установлено." -ForegroundColor Red
            exit 1
        }

        if (Test-Path $tmp) { Remove-Item -Recurse -Force $tmp }
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [IO.Compression.ZipFile]::ExtractToDirectory($zip, $tmp)
        if (-not (Test-Path (Join-Path $tmp "QuantumBook.exe"))) {
            Write-Host "В архиве нет QuantumBook.exe. Ничего не установлено." -ForegroundColor Red
            exit 1
        }
        Move-Item -Path $tmp -Destination $target
    } finally {
        foreach ($path in @($zip, $sha)) { if (Test-Path $path) { Remove-Item -Force $path } }
        if (Test-Path $tmp) { Remove-Item -Recurse -Force $tmp }
    }
}

# Ярлыки и канал обновлений: это делает сама новая версия, без окон и не мешая работающей копии.
$activate = Start-Process -FilePath $exe -ArgumentList @("--activate", "--channel", $Channel) -Wait -PassThru
if ($activate.ExitCode -ne 0) {
    Write-Host "Сборка $tag скачана в $target, но ярлык не обновлён (код $($activate.ExitCode))." -ForegroundColor Yellow
    exit 1
}

Write-Host "Готово: $tag в $target. Ярлык «Quantum Book» на рабочем столе указывает на неё." -ForegroundColor Green
if (Get-Process -Name "QuantumBook" -ErrorAction SilentlyContinue) {
    Write-Host "Запущенная копия продолжает работу и запись. Окно откроется в новой версии при следующем запуске; запись обновится кнопкой «Обновить запись» в Диагностике или после перезагрузки Windows."
}
