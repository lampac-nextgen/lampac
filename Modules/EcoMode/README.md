# EcoMode — умное усыпление тяжёлых подсистем при простое

Модуль автоматически переводит в сон ресурсоёмкие дочерние процессы Lampac при простое и прозрачно пробуждает их по первому реальному запросу — без остановки самого контейнера и без холодного старта Lampac.

## Что усыпляет EcoMode

- **Chromium + Playwright** (`chromiumIdleMinutes`, по умолчанию 10 мин): закрывает браузер **и** Node-драйвер Playwright (освобождает ~300–450 МБ RAM), приостанавливает фоновый watchdog `CronBrowserDisconnected` и автоматически запускает Chromium при первом вызове `NewPageAsync()`.
- **Firefox / Camoufox** (`firefoxIdleMinutes`, по умолчанию 10 мин): аналогичное усыпление и ленивое пробуждение.
- **TorrServer** (`torrServerIdleMinutes`, по умолчанию 15 мин): останавливает дочерний процесс `TorrServer`, только если нет активных стримов/запросов (`ActiveRequests == 0`), и мгновенно (~300–500 мс) поднимает его при обращении к `/ts/*`. При `wakeTorrServerOnEcho: false` (по умолчанию) запросы `/ts/echo` обслуживаются кэшированным ответом без пробуждения TorrServer, чтобы обычный просмотр онлайн-источников не будил торрент-движок.
- **Сжатие кэша и GC** (`idleMinutes`, по умолчанию 15 мин): сжимает `IMemoryCache` и запускает компактную сборку мусора LOH + Gen2.
- **Расширяемость через `EventListener.EcoMode`:** сторонние модули могут сами подписаться на `EventListener.EcoMode` (`Status` / `Sleep` / `Wake`). Модули, не подписанные на событие (например, VPN-роутеры или Telegram-боты), не затрагиваются.

## Быстрый старт

1. Уберите `"EcoMode"` из `BaseModule.SkipModules` и установите `"enable": true` в `Modules/EcoMode/manifest.json` (или скопируйте модуль в `mods/EcoMode/`).
2. Добавьте секцию в `init.conf`:

```json
{
  "EcoMode": {
    "enable": true,
    "idleMinutes": 15,
    "chromiumIdleMinutes": 10,
    "firefoxIdleMinutes": 10,
    "torrServerIdleMinutes": 15,
    "wakeTorrServerOnEcho": false,
    "sleepOnStartup": true
  }
}
```

3. Откройте панель мониторинга и ручного управления: `http://<ваш-lampac>:9118/ecomode` (защищена стандартным `[Authorization]`).
