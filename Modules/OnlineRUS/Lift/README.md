# Lift (Lampac)

Онлайн-источник **Lift** для Lampac (серверная часть, без отдельного плагина Lampa).
Порт Go-реализации `alpac_source/internal/litesrc/lift.go` на C#-модуль Lampac.

## Маршруты

| Маршрут | Назначение |
| --- | --- |
| `/lite/lift` | фильм / сериал: `kinopoisk_id`, `imdb_id`, `orid`, `s`, `rjson`, `checksearch` |
| `/lite/lift-search` | поиск по каталогу Lift (`SimilarTpl`, поиск в Lampa) |
| `/lift-dash/<token>/manifest.mpd` | прокси DASH-манифеста с переписанными `BaseURL` |
| `/lift-dash/<token>/<path>` | прокси сегментов DASH (UA/Origin/Referer CDN) |

## Как работает

1. Поток берётся из плеера **zenithjs**: `https://api.zenithjs.ws/embed/{kp|imdb|movie}/<id>?host=lift.com`.
   Embed отдаёт `hls`/`dash` (фильм) или массив `seasons` (сериал) — разбирается теми же
   приёмами, что и Collaps.
2. Если нет `kinopoisk_id`/`imdb_id`, источник ищет внутренний id Lift через
   `POST /search` каталога и открывает `/embed/movie/<id>`.
3. API-хост Lift определяется по цепочке: `apihost` из конфига → `primaryhosts` →
   `borov.sourcecraft.site/domains/domains.txt` → GitHub Gist. Кэш 30 минут.
4. CDN `interkh.com` привязан к User-Agent: один и тот же Android-UA отправляется
   и при запросе embed, и при проксировании потока (`headers_stream`).
5. HLS-лестница Lift упирается в **720p** (а часто в 530p/360p), поэтому основным
   потоком выбран **DASH**: в MPD есть 1080p и 2160p, а также все аудиодорожки.
   Lampac проксирует MPD и сегменты через `/lift-dash/...`, потому что CDN
   `interkh.com` отдаёт их только с Android-UA.
6. Бейдж checksearch и `maxquality` считаются по максимальному качеству HLS+DASH
   (ширина учитывается для анаморфных 1920×800). `dash` по умолчанию `true`.

## Конфиг (необязательно)

Секция `Lift` в `init.conf` переопределяет значения по умолчанию:

```json
{
  "Lift": {
    "enable": true,
    "displayindex": 560,
    "embedhost": "https://api.zenithjs.ws",
    "consumerhost": "lift.com",
    "embedreferer": "https://lift3.ws",
    "primaryhosts": ["https://lateremb.ws", "https://embandr.ws"],
    "sourcecraft": "https://borov.sourcecraft.site/domains/domains.txt",
    "gistid": "39683e108576be2ef26947055217a29c",
    "login": "lift1",
    "passwd": "lift1",
    "qualitys": true,
    "dash": true,
    "streamproxy": true
  }
}
```

`login`/`passwd` — HTTP Basic для каталога Lift (по умолчанию `lift1:lift1`).

## Проверено на lampac.art (24.11.2026)

- `/lite/events` → `Lift`, `show: true`, `rch: true`, index 560.
- Фильм Oppenheimer (orid 61885): `checksearch` → `2160p`, `maxquality` `2160p`;
  качества `2160p` (DASH) + `720p`/`360p` (HLS fallback).
- DASH-манифест через `/lift-dash/...` → 200, `BaseURL` переписаны на Lampac.
- Сегмент 1080p через прокси → 200, `ffprobe` показывает **1920×1080 VP9**;
  Range-запрос → 206. Анонимный доступ к `/lift-dash/` работает.
- Сериал KP 464963: 8 сезонов; эпизод отдаётся DASH-манифестом (2160p).
- `/lite/lift-search?title=Матрица` → 20 результатов.
- HLS-прокси (fallback): master.m3u8 → variant.m3u8 → сегмент `.ts`, субтитры `.vtt`.

## Файлы

- `Controller.cs` — маршруты, кэш, checksearch.
- `Services/Invoke.cs` — embed, разбор HLS/DASH/сезонов, качества, поиск, резолвер API-хоста.
- `Services/DashProxy.cs` — прокси MPD/сегментов, переписывание `BaseURL`, Range, CORS.
- `Model.cs` — модели embed и поиска.
- `ModInit.cs` — регистрация `IModuleOnline`/`IModuleOnlineSpider`, конфиг по умолчанию.
- `ModuleConf.cs` — настройки источника.
