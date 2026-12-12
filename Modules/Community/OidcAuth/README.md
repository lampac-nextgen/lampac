# OidcAuth — вход в Lampa через OpenID Connect

Модуль добавляет авторизацию через любой OpenID Connect провайдер (Authelia, Authentik, Keycloak, Pocket ID и др.), сохраняя нативную модель доступа Lampac: единый `uid` (`lampac_unic_id`) в `users.json`, по которому синхронизируются закладки, история просмотра и timecode между всеми устройствами.

## Возможности

- **Вход по кнопке (редирект в IdP):** Authorization Code Flow + PKCE S256, `state`, `nonce`.
- **Локальная генерация QR-кода:** SVG генерируется прямо внутри Lampac (`GET /oidc/link/{code}/qr.svg`), без обращений к внешним сервисам вроде `api.qrserver.com`.
- **Подтверждение QR с уже авторизованного устройства:** если открыть QR на телефоне, где уже выполнен вход в Lampa, страница предложит подтвердить вход на ТВ в одно нажатие (`POST /oidc/link/{code}/approve`) без повторного прохождения IdP. Если телефон не авторизован в Lampa — произойдёт автоматический переход в OIDC IdP.
- **Гибкая аутентификация клиента (`clientAuthMethod`):** `auto`, `client_secret_basic`, `client_secret_post` и `none` (public client + PKCE).
- **Опциональная проверка подписи ID Token по JWKS (`verifyIdTokenSignature`):** поддержка `RS256/384/512`, `PS256/384/512`, `ES256/384/512` средствами .NET без внешних зависимостей, с автоматическим обновлением ключей при ротации `kid`.
- **Автопривязка существующего `lampac_unic_id` (`bindExistingUid`):** при первом входе через OIDC модуль сохраняет существующий `uid` устройства (если к нему ещё не привязан другой OIDC `sub` и он не в бане), чтобы не потерять накопленную историю просмотра и закладки.

## Как это работает

### 1. Вход в браузере / на том же устройстве

```
deny.js (кнопка «Войти через <name>»)
  → GET /oidc/login?uid=<lampac_unic_id>
  → 302 /authorize (Authorization Code + PKCE S256, state, nonce)
  → вход в IdP (Authelia / Authentik / Keycloak)
  → 302 /oidc/callback?code&state
  → POST /token (basic / post / none)
  → проверка ID Token (iss, aud, exp, nonce + опционально подпись JWKS)
  → GET /userinfo → sub → AccsdbUserSync → uid
  → 302 /?oidc=ok&uid=<uid>
deny.js сохраняет uid в Lampa.Storage('lampac_unic_id') и очищает URL
```

### 2. Вход на ТВ по QR-коду

```
ТВ: POST /oidc/link?uid=<tv_uid> → { link, url, qrUrl }
ТВ: отображает <img src="/oidc/link/{code}/qr.svg"> и опрашивает GET /oidc/link/{code}/status
Телефон сканирует QR → GET /oidc/link/{code}
  ├─ На телефоне уже есть валидный lampac_unic_id (allowDeviceApprove: true):
  │    └─ 1 клик «Подтвердить с этого устройства» → POST /oidc/link/{code}/approve
  │       → ТВ получает uid телефона (история синхронизируется)
  └─ Телефон не авторизован в Lampa (или выбран «Войти через <name>»):
       └─ /oidc/login?link={code} → IdP → /oidc/callback
          → ТВ получает uid пользователя (одноразовый код сразу удаляется)
```

## Настройка IdP

Общий Redirect URI: `https://<ваш-адрес-lampac>/oidc/callback`.

### Authelia

```yaml
identity_providers:
  oidc:
    clients:
      - client_id: lampac
        client_name: Lampa
        client_secret: '$pbkdf2-sha512$...' # или public: true без client_secret
        public: false
        authorization_policy: two_factor # или one_factor
        redirect_uris:
          - https://lampa.example.com/oidc/callback
        scopes:
          - openid
          - profile
          - email
        grant_types:
          - authorization_code
        response_types:
          - code
        token_endpoint_auth_method: client_secret_basic # или client_secret_post / none
        require_pkce: true
        pkce_challenge_method: S256
```

- `authority`: `https://auth.example.com`
- `clientAuthMethod`: `"auto"` (или явно `"client_secret_basic"` / `"client_secret_post"` / `"none"`).

### Authentik

1. **Applications → Providers → Create (OAuth2/OpenID Connect)**:
   - Client type: Confidential или Public (PKCE S256 используется всегда).
   - Redirect URI: `https://<ваш-адрес-lampac>/oidc/callback`.
   - Subject Mode: по умолчанию (хэшированный ID) или UUID (не используйте email/username).
   - Scopes: `openid`, `profile`, `email`.
2. `authority`: `https://auth.example.com/application/o/<slug>/`.

### Keycloak

- Client type: OpenID Connect, Standard Flow = ON, PKCE Code Challenge Method = S256.
- Valid Redirect URIs: `https://<ваш-адрес-lampac>/oidc/callback`.
- `authority`: `https://keycloak.example.com/realms/<realm>`.

## Настройка Lampac (`init.conf`)

Пример лежит в `init.merge.example.json`:

```jsonc
{
  "OidcAuth": {
    "enable": true,
    "overrideDeny": true,
    "name": "Authelia",
    "authority": "https://auth.example.com",
    "publicUrl": "https://lampa.example.com",
    "clientId": "lampac",
    "clientSecret": "YOUR_SECRET",
    "clientAuthMethod": "auto",
    "scopes": "openid profile email",
    "verifyIdTokenSignature": true,
    "bindExistingUid": true,
    "allowDeviceApprove": true,
    "defaultGroup": 0,
    "defaultExpiresDays": 0,
    "unlinkedLog": true
  }
}
```

### Параметры конфигурации

| Параметр | По умолчанию | Описание |
| --- | --- | --- |
| `enable` | `false` | Включает модуль (при `overrideDeny: true` автоматически активирует `accsdb.enable`). |
| `overrideDeny` | `true` | Автоматически устанавливает экран входа в `plugins/override/deny.js` (с бэкапом старого файла в `deny.js.before-oidc`). |
| `name` | `"OIDC"` | Отображаемое имя провайдера на кнопках и экране подтверждения. |
| `authority` | `""` | Issuer / базовый URL OIDC-провайдера (без `/.well-known/openid-configuration`). |
| `publicUrl` | `""` | Внешний URL Lampac для `redirect_uri` и ссылок в QR. Если пусто — берётся из текущего запроса. |
| `clientId` | `""` | Идентификатор OIDC-клиента. |
| `clientSecret` | `""` | Секрет клиента. Оставьте пустым для public-клиента (PKCE). |
| `clientAuthMethod` | `"auto"` | Метод аутентификации на token endpoint: `auto`, `client_secret_basic`, `client_secret_post`, `none`. В режиме `auto` при пустом `clientSecret` используется `none`, иначе выбирается поддерживаемый метод из discovery (`client_secret_basic` в приоритете). |
| `scopes` | `"openid profile email"` | Запрашиваемые OIDC scopes. |
| `verifyIdTokenSignature` | `false` | Проверять криптографическую подпись `id_token` по ключам из `jwks_uri` (`RS256/384/512`, `PS256/384/512`, `ES256/384/512`). |
| `bindExistingUid` | `true` | При первом входе нового `sub` привязывать существующий `lampac_unic_id` с устройства (если он не забанен и ещё не связан с другим `oidc_sub`), сохраняя историю и закладки. |
| `allowDeviceApprove` | `true` | Разрешить подтверждение QR-кода одним нажатием с устройства, на котором уже выполнен вход в Lampa. При `false` QR всегда ведёт в OIDC IdP. |
| `defaultGroup` | `0` | Группа `AccsUser.group` для новых пользователей. |
| `defaultExpiresDays` | `0` | Срок действия в днях (`0` — бессрочно). |
| `unlinkedLog` | `true` | Писать созданные привязки в `logs/oidc/unlinked.log`. |

## Привязка существующих пользователей

1. **Автоматическая (`bindExistingUid: true`):**
   - Если `sub` уже есть в `users.json` — всегда возвращается привязанный `uid` (новое устройство получает ваш основной аккаунт).
   - Если `sub` входит впервые, а устройство передало валидный `lampac_unic_id` (`[a-z0-9]{6,64}`):
     - если запись с таким `id` уже есть в `users.json`, не забанена и ещё не имеет `oidc_sub` — `sub` дописывается в её `ids[]`;
     - если записи ещё не было (например, раньше `accsdb` был выключен, но закладки/timecode уже лежат в SQLite под этим `uid`) — создаётся запись с `id = <device_uid>`.
   - Если `device_uid` уже привязан к другому `oidc_sub` или забанен — генерируется новый случайный `uid` (перехват чужого `uid` исключён).
2. **Ручная:** впишите `sub` пользователя в массив `"ids": ["<sub>"]` нужной записи в `users.json`.

## Маршруты API

| Метод | Путь | Назначение |
| --- | --- | --- |
| `GET` | `/oidc/config` | Публичная конфигурация и статус установки `deny.js` |
| `GET` | `/oidc/login` | Старт Authorization Code + PKCE flow (`uid`, `returnUrl`, `link`) |
| `GET` | `/oidc/callback` | Завершение flow, валидация токена, привязка `sub → uid` |
| `POST` | `/oidc/link` | Создание одноразового 6-значного кода QR (TTL 10 мин), возвращает `{ link, url, qrUrl }` |
| `GET` | `/oidc/link/{code}/qr.svg` | Локально сгенерированный SVG QR-код |
| `GET` | `/oidc/link/{code}` | Страница подтверждения с устройства (или редирект в OIDC IdP) |
| `POST` | `/oidc/link/{code}/approve` | Подтверждение QR-кода с уже авторизованного устройства |
| `GET` | `/oidc/link/{code}/status` | Polling со стороны ТВ — отдаёт `uid` один раз и удаляет код |
| `GET` | `/oidc/status?uid=` | Проверка валидности `uid` и получение `label` |
| `GET` | `/oidc/logout` | RP-initiated logout (редирект на `end_session_endpoint`) |
| `GET` | `/oidc/admin/login?returnUrl=` | Старт OIDC PKCE-входа в админку (все `[Authorization]`-роуты) |
| `GET` | `/oidc/admin/status` | Состояние текущей админской OIDC-сессии (`authenticated`, `sub`, `email`, `name`, `expiresAt`) |
| `GET/POST` | `/oidc/admin/logout` | Завершение админской OIDC-сессии (отзыв `jti`, удаление cookie; `?idp=1` — logout в IdP) |
| `GET` | `/oidc/deny.js` | Исходный скрипт экрана входа для диагностики |

## Вход в админку через OIDC (`OidcAuth.admin`)

Модуль подключается к хуку ядра `EventListener.AdminAuthorize` и позволяет авторизовываться во всех защищённых `[Authorization]`-маршрутах Lampac (`/adminpanel`, `/weblog`, `/database-editor`, `/telemetry`, `/stats` и др.) по OIDC вместо root-пароля `accspasswd`.

```json
{
  "OidcAuth": {
    "enable": true,
    "overrideDeny": true,
    "name": "Authelia",
    "authority": "https://auth.example.com",
    "publicUrl": "https://lampa.example.com",
    "clientId": "lampac",
    "clientSecret": "...",
    "scopes": "openid profile email groups",
    "admin": {
      "enable": true,
      "disablePasswordLogin": false,
      "cookieName": "oidc_admin",
      "sessionHours": 24,
      "groupsClaim": "groups",
      "allowedGroups": ["admins"],
      "allowedEmails": ["admin@example.com"],
      "allowedSubjects": [],
      "allowedDomains": ["example.com"],
      "requireVerifiedEmail": true
    }
  }
}
```

- **Fail-closed:** если `admin.enable = true`, но все списки (`allowedGroups`, `allowedEmails`, `allowedSubjects`, `allowedDomains`) пусты, вход в админку запрещён всем.
- **Проверка прав:** оцениваются claims из `/userinfo` и payload `id_token`. `groupsClaim` поддерживает список через запятую (`"groups,roles"`) и вложенные пути (`"realm_access.roles"`). `allowedDomains` проверяет точное совпадение домена email после `@` (ведущий `@` необязателен); при `requireVerifiedEmail: true` (по умолчанию) для правил по email/домену требуется `email_verified: true`.
- **Сессия:** выдаётся `HttpOnly` cookie (`oidc_admin`), подписанная `HMAC-SHA256` с ключом `data/oidc/admin-session.key` (`0600`), с отзывом `jti` при `/oidc/admin/logout`.
- **Отключение пароля:** при `disablePasswordLogin: true` проверка cookie `accspasswd` отключается, форма пароля скрывается, а неавторизованные браузерные запросы к админке редиректятся сразу на `/oidc/admin/login?returnUrl=...`.
- **Только админка без клиентского `deny.js`:** установите `"enable": true`, `"overrideDeny": false`, `"admin": { "enable": true, ... }`.

## Безопасность

- PKCE S256 используется всегда; `state` — 32 байта CSPRNG, одноразовый, TTL 10 минут; `nonce`, `iss`, `aud`, `exp` проверяются в `id_token`.
- При `verifyIdTokenSignature: true` дополнительно проверяется подпись `id_token` по `jwks_uri` (с защитой от `alg: none` и поддержкой ротации ключей по `kid`).
- QR-код генерируется локально на сервере Lampac — одноразовый код не утекает во внешние сервисы.
- `POST /oidc/link/{code}/approve` принимает только действующий, незабаненный `uid` из `accsdb`.
- Обновление `users.json` синхронно обновляет кэш `CoreInit.conf.accsdb` под общей блокировкой, поэтому новый `uid` валиден сразу после редиректа.
- Rate limit `/oidc/*` задаётся через `limit_map` WAF (по умолчанию 10 req/s).
