# Quantum Book

Личная аналитическая платформа order flow для криптовалют (Windows, C# / .NET 10 + Avalonia).
Функциональный аналог ATAS для крипты с собственными доработками. Только для личного использования ADK.

Документы проекта — в папке `docs/`: план этапов `docs/ROADMAP.md`, решения `docs/DECISIONS.md`,
текущий этап `docs/stages/`. Данные на ПК — `C:\Quantum Book\data`.

## Структура
```text
QuantumBook.sln
src/QuantumBook.Core/          логика без интерфейса: профиль владельца, пароль, попытки, автоблокировка, настройки
src/QuantumBook.App/           приложение Avalonia (окна входа, подготовка, главное окно)
tests/QuantumBook.Core.Tests/  тесты xUnit
scripts/publish.ps1            сборка в C:\Quantum Book\app и ярлык на рабочем столе
.github/workflows/ci.yml       сборка, тесты и готовая сборка для Windows на каждый PR
```

## Как поставить на ПК
**Без инструментов разработчика.** Откройте PR или последний запуск в разделе Actions репозитория, скачайте
архив `QuantumBook-win-x64`, распакуйте его в `C:\Quantum Book\app` и запустите `QuantumBook.exe`.

**С .NET 10 SDK.** Из корня репозитория:
```powershell
powershell -ExecutionPolicy Bypass -File scripts\publish.ps1
```
Скрипт прогонит тесты, опубликует приложение в `C:\Quantum Book\app` и создаст ярлык «Quantum Book».

## Для разработки
```powershell
dotnet build QuantumBook.sln
dotnet test --project tests/QuantumBook.Core.Tests/QuantumBook.Core.Tests.csproj
dotnet run --project src/QuantumBook.App
```
Корневую папку можно сменить переменной окружения `QUANTUM_BOOK_HOME` (например, для проверки на чистом профиле:
`$env:QUANTUM_BOOK_HOME = "D:\QB-test"`). Путь к рыночным данным задаётся при первом запуске и хранится в
`workspace\settings.json`.
