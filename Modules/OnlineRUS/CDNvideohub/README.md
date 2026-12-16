# CDNvideohub

Онлайн-источник **VideoHUB**. API: `https://plapi.cdnvideohub.com`, `streamproxy: true`.

## Интерфейс и настройки

`IModuleLoaded`, `IModuleOnline`. Источник доступен при `kinopoisk_id > 0`.

Секция `CDNvideohub` в `init.conf` (`CDNvideohubSettings`, наследует `OnlinesSettings`).
По умолчанию: `displayindex = 540`, HTTP/2, `rch_access = apk,cors`, `stream_access = apk,cors`.
Заголовки API: Accept application/json, Origin https://lostfilm5.org, Referer https://lostfilm5.org/.
Заголовки HLS сохранены отдельно. Подпись качества — `~ 1080p`.

Параметр `pub` (по умолчанию `270`) можно переопределить в `init.conf`:

```json
{
  "CDNvideohub": {
    "pub": 270
  }
}
```

При изменении `pub` убедитесь, что настроены соответствующие разрешённые заголовки API. Ключи кэша учитывают `host` и `pub`.

## API и воспроизведение

1. Каталог: `/api/v1/player/sv/playlist?pub={pub}&aggr=kp&id={kinopoisk_id}&inct=true`.
2. При запросе воспроизведения заново запрашивается плейлист с использованием того же HTTP-транспорта, чтобы получить свежий `vt` и проверить `vkId`.
3. Видео: `/api/v1/player/sv/video/{vkId}?vt={vt}`.
4. Ответ JSON: `status`, `sources.hlsUrl`. Ссылка передаётся в штатный `HostStreamProxy`.

Каталог кэшируется 4 часа без токена; HLS — 2 минуты по IP-контексту и идентификаторам.
Токен не передаётся клиенту и не сохраняется в ссылках выдачи. Старые ссылки без `kinopoisk_id` используют прежний запрос без токена; для нового API потребуется обновить выдачу.

## Маршруты

| Маршрут | Назначение |
|---|---|
| `lite/cdnvideohub` | Фильмы, сезоны, озвучки и серии |
| `lite/cdnvideohub/video.m3u8` | Получение HLS (vkId, kinopoisk_id, title, play) |

Динамическая загрузка: `Controller.cs`, `Model.cs`, `ModInit.cs`.
