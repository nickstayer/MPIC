# Деплой MPIC на сервер (Windows)

## Состав релиза

Приложение публикуется как **framework-dependent** (runtime .NET должен быть установлен на сервере отдельно).

Файлы состояния, которые **не заменяются** при обновлении и должны переживать деплой:

| Файл | Назначение |
|---|---|
| `processed_letters.json` | состояние мониторинга: водяной знак UID по ящикам и записи о письмах |
| `notification_state.json` | состояние уведомлений о сбоях монитора (троттлинг) |
| `Megaplan/Token/token.json`, `token_exp_at.txt` | кэш токена API Мегаплана |
| `Logs/app_YYYYMMDD.log` | файловые логи |

Все они создаются рядом с `MPIC.exe`, т.к. служба стартует с рабочей директорией = папке приложения (настраивается в `Program.cs`).

## 1. Требования к серверу

- Windows 10/11 или Windows Server 2016+;
- **.NET Runtime 10.0** (x64) — только рантайм, SDK не нужен:
  https://dotnet.microsoft.com/download/dotnet/10.0 (`SDK -> .NET Runtime`).
  Проверка: `dotnet --list-runtimes` должен показывать `Microsoft.NETCore.App 10.x`.
- Сетевой доступ: IMAP (993) к Яндексу, SMTP (465) для уведомлений, HTTPS к API Мегаплана.

## 2. Сборка и публикация (на машине разработки)

```powershell
# из корня репозитория C:\Git\MPIC
dotnet publish .\MPIC\MPIC.csproj -c Release -o .\publish
```

В `.\publish` появится `MPIC.exe` со всеми DLL, `appsettings.json` и ресурсами `Megaplan/Mapping`.

При обычном обновлении этот шаг выполняется автоматически скриптом `updateMPIC.ps1` (см. §4).

## 3. Первичная установка службы

Скопируйте содержимое `.\publish` на сервер в `C:\MPIC\` (именно этот путь использует `updateMPIC.ps1`).

Задайте секреты через переменные окружения машины (пароли не хранятся в `appsettings.json`):

```powershell
[Environment]::SetEnvironmentVariable('MPIC__Username',        '<логин_мегаплан>', 'Machine')
[Environment]::SetEnvironmentVariable('MPIC__Password',        '<пароль_мегаплан>', 'Machine')
[Environment]::SetEnvironmentVariable('MPIC__BaseApUrl',       'https://api.megaplan.ru/api3/', 'Machine')
[Environment]::SetEnvironmentVariable('MPIC__MonitoredMailboxes__0__Password', '<пароль_ящика_1>', 'Machine')
[Environment]::SetEnvironmentVariable('MPIC__MonitoredMailboxes__1__Password', '<пароль_ящика_2>', 'Machine')
[Environment]::SetEnvironmentVariable('MPIC__NotificationSettings__SenderPassword', '<пароль_smtp>', 'Machine')
```

(После добавления переменных перезапустите консоль/службу, чтобы они подхватились.)

Создайте службу Windows (от администратора):

```powershell
New-Service -Name 'MPIC' `
  -BinaryPathName 'C:\MPIC\MPIC.exe' `
  -DisplayName 'MPIC - Mail-CRM Integration Checker' `
  -StartupType Automatic
Start-Service MPIC
```

## 4. Обновление существующей службы

Обновление выполняет скрипт `updateMPIC.ps1` из корня репозитория (на машине разработки, от имени
учётной записи, у которой есть права администратора на сервере):

```powershell
.\updateMPIC.ps1 -DryRun   # только проверки: сервер, WinRM, каталог, служба
.\updateMPIC.ps1           # публикация -> остановка службы -> копирование -> запуск
```

Что делает скрипт:

1. проверяет UNC-путь `\\<сервер>\C$\MPIC`, WinRM, наличие каталога и службы — до любых изменений;
2. публикует проект в `.\publish`, предыдущую сборку сохраняет в `.\publish_prev`;
3. останавливает службу; если она не остановилась (таймаут 60 с) — копирование отменяется;
4. копирует файлы **без очистки удалённой папки** (`robocopy /E`), поэтому `processed_letters.json`,
   `notification_state.json`, `Megaplan\Token\*` и `Logs\` остаются на месте;
5. сверяет размер `MPIC.dll` на сервере, запускает службу и проверяет, что пишется `Logs\app_ГГГГММДД.log`;
   при сбое служба поднимается обратно из `catch`.

Требования к машине разработки: доступ к административному ресурсу `C$` сервера и WinRM
(`Invoke-Command -ComputerName <сервер>` должен выполняться под текущей учётной записью без запроса пароля).
Логи скрипта: `C:\Temp\MPIC_Update_*.log`, подробный лог robocopy — `C:\Temp\MPIC_Robocopy_*.log`.

Параметры:

| Параметр | Назначение |
|---|---|
| `-DryRun` | только предполётные проверки, ничего не меняется |
| `-SkipPublish` | залить уже собранную папку `publish` без `dotnet publish` |
| `-SkipStopService` | скопировать файлы, не останавливая и не запуская службу |
| `-Incremental` | не удалять `publish` перед сборкой (старые файлы могут остаться) |

Откат: вернуть локально содержимое `publish_prev` в `publish` и повторить запуск с `-SkipPublish`.

Ручное обновление (если скрипт недоступен): остановить службу, скопировать содержимое `.\publish`
**поверх** файлов в `C:\MPIC`, запустить службу. Файлы состояния при этом удалять нельзя.

## 5. Проверка после деплоя

1. Служба запущена: `Get-Service MPIC`.
2. Лог пишется: `C:\MPIC\Logs\app_ГГГГММДД.log`.
3. Первый цикл: в логе появляются строки `--- Начало цикла проверки ---` и по каждому ящику — либо
   `Ящик ...: новых писем нет.`, либо `... новых писем к проверке N`, а затем `Вердикты: сделка найдена X ...`
   и `Отчёт отправлен: писем без сделки N`.
4. Создан файл состояния `C:\MPIC\processed_letters.json` с полями `version`, `uid_validity`,
   `last_seen_uid` и `letters`.
5. После обновления с прежней версии первый цикл только фиксирует точку отсчёта: письма, пришедшие до
   запуска новой версии, не проверяются (история не догоняется).

## 6. Диагностика

- Служба не стартует → журнал событий Windows (`Get-EventLog -LogName Application -Source MPIC -Newest 20` или просмотр Application), ошибки хоста .NET попадают туда.
- Ошибки подключения → проверьте пароли в переменных окружения и доступность `imap.yandex.ru:993`.
- Отчёт не приходит, хотя письма без сделок есть → ищите в логе `Сбой монитора MPIC` и `Отчёт не отправлен`; письмо о сбое монитора отправляется не чаще одного раза в `MonitorErrorThrottleHours`.
- В отчёте лишние письма (рассылки, роботы) → добавьте отправителя в `IgnoredSenders` или его домен в `IgnoredDomains`.
- Резервное сопоставление по «Сути» не срабатывает → в логе есть предупреждение `Ни у одной сделки в выборке нет «Сути»`; проверьте, что API Мегаплана отдаёт поле `description`.
- Нужно перепроверить письмо принудительно → остановить службу, удалить запись письма (или файл целиком) из `processed_letters.json`, запустить службу.
