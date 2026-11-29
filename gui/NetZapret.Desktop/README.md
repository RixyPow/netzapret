# NetZapret Desktop

Общий экран Avalonia показывает сводное состояние, VPN и десинк. Кнопки запуска и остановки используют штатное управление движками. Окно работает от обычного пользователя и обновляет состояние каждые две секунды.

## Linux

Установите [Linux-службу](../../src/NetZapret.Linux/README.md) с актуальным юнитом `Type=notify`. Для ранее установленного юнита замените файл и выполните `systemctl daemon-reload`. Служба передаёт состояние готовности через systemd. Доступ к закрытому каталогу службы окну не требуется. Права на запуск и остановку проверяет systemd и политика Polkit вашей системы.

```bash
dotnet run --project gui/NetZapret.Desktop -c Release
```

## Windows

Нужна рабочая установка Windows-версии NetZapret с `NetZapret.exe` и настроенным профилем. При распаковке общего окна в отдельную папку передайте расположение Windows-версии.

```powershell
.\NetZapret.Desktop.exe --windows-install "C:\NetZapret"
```

При запуске из подкаталога Windows-установки окно находит её автоматически. Для запуска и остановки вызываются `NetZapret.exe --start` и `NetZapret.exe --stop` с обычным запросом UAC. Состояние читается без запроса UAC.

## Сборка и тесты

```bash
dotnet publish gui/NetZapret.Desktop -c Release -r linux-x64 --self-contained true
dotnet publish gui/NetZapret.Desktop -c Release -r win-x64 --self-contained true
dotnet test tests/NetZapret.Desktop.Tests -c Release
```

Эта версия общего окна управляет подготовленными профилями. Настройки движков, подписки и редактор маршрутов всё ещё задаются в текущем приложении Windows или в конфигурации Linux-службы.
