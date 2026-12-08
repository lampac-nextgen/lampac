# IntroSkip (Experimental)

Экспериментальный модуль для автоматического поиска и пропуска опенингов (OP), эндингов (ED) и рекапов (recap) в аниме и сериалах. Работает как со встроенным плеером Lampa (`segments.skip`), так и с внешними плеерами (VLC, ExoPlayer, Kodi, Apple TV) за счёт бесшовной вырезки интервалов из потока.

## Как это работает

1. **Детекция (оба источника опциональны и комбинируются):**
   - **AniSkip API** (`useAniSkip`) — мгновенно (<100 мс) получает тайминги `op`, `ed`, `recap` по `TMDB/IMDB → MAL ID` (через `arm.haglund.dev`). Работает сразу на 1-й серии.
   - **Аудио-фингерпринт между соседними сериями** (`useAudioFingerprint`) — вытягивает через `ffmpeg` только первые `openingScanSeconds` и последние `endingScanSeconds` у текущей и соседней серии (`E` vs `E+1`/`E-1`), строит 24-полосные спектральные векторы (8 kHz mono, SIMD, чистый C# с проверкой временного контраста против ложных срабатываний) и находит совпадающий опенинг и эндинг. Работает для любых сериалов и аниме, даже если их нет в AniSkip или у озвучки смещены тайминги.
2. **Пропуск / вырезка (настраивается через `mode`, `cutHls`/`cutMp4` и `transitionStyle`):**
   - **По умолчанию (`mode: "markers"`, `cutHls: false`, `cutMp4: false`)** — безопасный режим без модификации видеопотока: модуль подмешивает найденные интервалы в `segments.skip` у `EpisodeTpl`/`VideoTpl` для нативной кнопки «Пропустить заставку» в Lampa.
   - **Серверная вырезка (`mode: "both"` или `"cut"` + явное включение `cutHls: true` / `cutMp4: true`)** — включается только явно и по умолчанию защищена флагом `cutOnlyAudioVerified: true`: вырезаются **только** интервалы, подтверждённые аудио-отпечатком на **этом же файле** (совпадение `mediaId` и длительности потока в пределах ±1,5 с). Интервалы из AniSkip и от провайдеров при `cutOnlyAudioVerified: true` не вырезаются, а отдаются только как маркеры `segments.skip`.
   - **HLS (`.m3u8`, `cutHls: true`)** — без перекодирования серии: вырезает `.ts`-сегменты внутри подтверждённых интервалов (консервативно с запасом `boundaryPaddingSeconds`, чтобы не задеть диалоги) и вставляет стандартный `#EXT-X-DISCONTINUITY` (RFC 8216), корректно сохраняя `#EXT-X-KEY`.
   - **Стиль перехода (`transitionStyle`) при вырезке HLS:**
     - `blur` — вставляет короткую (2с) заблюренную 4× ускоренную перемотку фрагмента из середины пропускаемого OP/ED без звука с полупрозрачным оверлеем `⏭` сверху (кэшируется в `bumperCacheDir`, при первом запуске не блокирует старт и при необходимости временно подставляет `card`).
     - `card` — вставляет 2с тёмную заглушку с оверлеем `⏭` (генерируется 1 раз и кэшируется навсегда, почти 0 CPU).
     - `hard` — грубый мгновенный стык без вставки (0 CPU, 0 диска).
   - **MP4/MKV (`cutMp4: true`)** — опциональная нарезка по ближайшим ключевым кадрам (I-frames) через `ffmpeg -c copy` + `-movflags +faststart` в локальный кэш (`mp4CacheDir`) с отдачей по HTTP `HEAD` + `Range`/`206`.
3. **Опциональный переключатель прямо на странице выбора серии в Lampa (`/introskip.js`, флаг `showUiToggle`):**
   - Добавляет кнопку `Интро ⏭` (автопропуск включён) / `Интро ▶` (кнопка пропуска в плеере) прямо в верхнюю панель фильтров (`.torrent-filter`) рядом с Балансером/Фильтром/Поиском.
   - Использует нативный параметр Lampa `player_segments_skip` (`'auto'` / `'user'`) и синхронизирует его с сервером для текущего устройства (`uid`):
     - `Интро ⏭` (`auto`): проксируемый поток вырезается на сервере (с выбранным `transitionStyle`), а для непроксируемых потоков работает автопропуск Lampa;
     - `Интро ▶` (`user`): сервер отдаёт полное видео без вырезки, а нативный плеер Lampa **не** проматывает сам, но показывает кнопку «Пропустить заставку».
   - Все остальные параметры (`showUiToggle`, `mode`, `transitionStyle`, OP/ED/recap) задаются в `init.conf` или в админ-панели `/introskip`.

## Пример конфигурации (`init.conf`)

### Безопасный режим по умолчанию (только маркеры `segments.skip`)

```json
"IntroSkip": {
  "enable": true,
  "showUiToggle": true,
  "mode": "markers",
  "injectSkipMarkers": true,
  "useAniSkip": true,
  "useAudioFingerprint": true
}
```

### Явное включение серверной вырезки (только по аудио-отпечатку этого же файла)

```json
"IntroSkip": {
  "enable": true,
  "showUiToggle": true,
  "mode": "both",
  "transitionStyle": "blur",
  "transitionDurationSeconds": 2.0,
  "cutHls": true,
  "cutMp4": false,
  "cutOnlyAudioVerified": true,
  "mp4CacheDir": "cache/introskip",
  "mp4CacheMaxGb": 10,
  "mp4CacheRetentionHours": 24,
  "bumperCacheDir": "cache/introskip/bumpers",
  "bumperCacheMaxMb": 256,
  "injectSkipMarkers": true,
  "skipOpening": true,
  "skipEnding": true,
  "skipRecap": true,
  "leavePostCredits": true,
  "boundaryPaddingSeconds": 1.5,
  "waitOnFirstPlay": true,
  "waitTimeoutSeconds": 18,
  "preAnalyzeOnSeasonOpen": true,
  "preAnalyzeNextEpisodes": 2,
  "useAniSkip": true,
  "useAudioFingerprint": true,
  "preferAudioOverAniSkip": false,
  "openingScanSeconds": 300,
  "endingScanSeconds": 300,
  "minMatchSeconds": 15,
  "maxMatchSeconds": 150,
  "maxConcurrentJobs": 2
}
```

### Подключение переключателя на странице выбора серий в Lampa

Добавьте плагин `/introskip.js` в `LampaWeb.customPlugins` в `init.conf` (или вручную в расширениях Lampa):

```json
"LampaWeb": {
  "customPlugins": [
    {
      "url": "{localhost}/introskip.js",
      "status": 1,
      "name": "IntroSkip"
    }
  ]
}
```

### Варианты конфигурации

- **Грубый стык без генерации вставок (0 CPU):**
  `"transitionStyle": "hard"`
- **Лёгкая заглушка с иконкой `⏭` (генерируется 1 раз):**
  `"transitionStyle": "card", "transitionDurationSeconds": 2.0`
- **Заблюренная перемотка + иконка `⏭`:**
  `"transitionStyle": "blur", "transitionDurationSeconds": 2.0, "bumperCacheMaxMb": 256`
- **Только кнопка пропуска в Lampa (без модификации видеопотока):**
  `"mode": "markers", "cutHls": false, "cutMp4": false, "injectSkipMarkers": true`
- **Без ожидания на 1-й серии (мгновенный старт, фоновый анализ для следующих):**
  `"waitOnFirstPlay": false, "preAnalyzeOnSeasonOpen": true, "preAnalyzeNextEpisodes": 2`
- **Только аудио-фингерпринт (приоритет при нестандартных озвучках со вставками):**
  `"useAniSkip": true, "useAudioFingerprint": true, "preferAudioOverAniSkip": true`
- **Без записи MP4 на диск (резать только HLS):**
  `"cutHls": true, "cutMp4": false`

## Веб-панель

Доступна по адресу `/introskip` (требует авторизацию администратора):
- переключение режима и всех флагов на лету (сохраняются в `data/introskip/overrides.json`);
- просмотр активных задач анализа и кэшированных интервалов по сериям;
- отключение пропуска для конкретной серии, повторный анализ и очистка кэша.
