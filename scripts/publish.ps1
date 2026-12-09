# Сборка Quantum Book для этого ПК: публикует приложение в "C:\Quantum Book\app" и создаёт ярлык на рабочем столе.
# Нужен .NET 10 SDK (https://dotnet.microsoft.com/download/dotnet/10.0).
# Запуск из корня репозитория:  powershell -ExecutionPolicy Bypass -File scripts\publish.ps1
param(
    [string]$Target = "C:\Quantum Book\app",
    [switch]$NoShortcut
)

$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repo "src\QuantumBook.App\QuantumBook.App.csproj"

if (Get-Process -Name "QuantumBook" -ErrorAction SilentlyContinue) {
    Write-Host "Quantum Book сейчас запущен. Закройте окно, остановите запись (значок у часов, «Остановить запись») и запустите скрипт ещё раз." -ForegroundColor Yellow
    exit 1
}

Write-Host "Тесты..."
dotnet test --project (Join-Path $repo "tests\QuantumBook.Core.Tests\QuantumBook.Core.Tests.csproj") -c Release
if ($LASTEXITCODE -ne 0) { Write-Host "Тесты не прошли, сборка остановлена." -ForegroundColor Red; exit 1 }

Write-Host "Публикация в $Target ..."
dotnet publish $project -c Release -r win-x64 --self-contained -o $Target
if ($LASTEXITCODE -ne 0) { Write-Host "Публикация не удалась." -ForegroundColor Red; exit 1 }

$exe = Join-Path $Target "QuantumBook.exe"
if (-not $NoShortcut) {
    $desktop = [Environment]::GetFolderPath("Desktop")
    $shell = New-Object -ComObject WScript.Shell
    $link = $shell.CreateShortcut((Join-Path $desktop "Quantum Book.lnk"))
    $link.TargetPath = $exe
    $link.WorkingDirectory = $Target
    $link.IconLocation = "$exe,0"
    $link.Description = "Quantum Book"
    $link.Save()
    Write-Host "Ярлык «Quantum Book» создан на рабочем столе."
}

Write-Host "Готово: $exe" -ForegroundColor Green
