# Лабораторная работа №5: CI/CD пайплайны (GitHub Actions)

Пайплайны реализованы на **GitHub Actions** — нативной CI/CD-платформе GitHub,
где живёт репозиторий. Она выбрана потому, что:

* не требует отдельного сервера (раннеры предоставляются GitHub бесплатно для
  публичных репозиториев);
* конфигурация лежит в самом репозитории (`.github/workflows/*.yml`) и
  версионируется вместе с кодом;
* встроенный `GITHUB_TOKEN` и GitHub Container Registry (GHCR) позволяют
  настроить публикацию образов без создания и хранения каких-либо внешних
  ключей;
* есть готовые кэши (NuGet, слои Docker через Buildx + Actions Cache).

## Состав пайплайнов

| Файл | Триггер | Что делает |
|---|---|---|
| [.github/workflows/ci.yml](../.github/workflows/ci.yml) | push в `main`, все Pull Request'ы | build + test + docker build (без публикации) |
| [.github/workflows/cd.yml](../.github/workflows/cd.yml) | push в `main` | build + test + публикация образов в GHCR + smoke-деплой |

## CI: этапы

### 1. Build & Test (job `build-test`)

* `actions/setup-dotnet` — .NET 10 SDK.
* `actions/cache` — кэш NuGet-пакетов (`~/.nuget/packages`), ключ считается
  по хэшу всех `*.csproj`; при повторных прогонах restore почти мгновенный.
* `dotnet restore CourseHub.slnx` → `dotnet build -c Release`.
* `dotnet test services/tests/CourseHub.Tests/...` — 16 unit- и
  интеграционных тестов; результаты (TRX) выгружаются как артефакт
  `test-results`.
* Падение любого теста падает джобу и блокирует `docker-build`.

### 2. Docker build (job `docker-build`, матрица)

Матрица `strategy.matrix` гоняет **8 сервисов** (event-bus, catalog,
enrollment, learning, media, notification, payment, gateway) параллельно:

* `docker/build-push-action@v6` с `push: false` — проверяем, что образ каждого
  сервиса собирается;
* используется универсальный [Dockerfile](../Dockerfile) с
  `--build-arg SERVICE_DIR=... --build-arg PROJECT=...`;
* кэш слоёв Docker: `cache-from/cache-to: type=gha,scope=<service>` — каждый
  сервис имеет свой скоуп кэша, пересобираются только изменившиеся слои.

## CD: этапы (push в main)

### 1. Build & Test

Тот же гейт качества, что в CI: образы не публикуются, пока тесты зелёные.

### 2. Publish → GHCR (job `publish`, матрица)

* Логин в GHCR: `docker/login-action@v3` с `username: github.actor` и
  `password: secrets.GITHUB_TOKEN` — **встроенный** токен раннера, он не
  хранится в репозитории и выдаётся автоматически на время прогона
  (см. раздел «Безопасность»).
* `docker/metadata-action@v5` формирует теги: `latest` и `sha-<commit>`.
* Каждый сервис публикуется как
  `ghcr.io/lkmqdoge/ms-lr3-5-course-hub/<service>:sha-…, :latest`.

### 3. Smoke-deploy (job `smoke-deploy`) — «staging» на раннере

В качестве тестового окружения используется сам раннер + Docker Compose:

1. `docker compose up -d --build` — поднимается весь стек (event-bus, 8
   сервисов, gateway).
2. Ожидание healthcheck'ов: цикл `docker compose ps --format json | jq` до
   состояния «все healthy» (таймаут ~5 минут, иначе job падает с логами).
3. `bash scripts/demo.sh` — прогон демо-сценариев LR4 через Gateway
   (happy path покупки, сбой оплаты → CANCELLED, 404 на черновик, возврат →
   REFUNDED). Успешный демо-скрипт = работоспособный деплой.
4. При падении — выгрузка `docker compose logs`; в конце —
   `docker compose down -v` (окружение «уничтожается», раннер чистый).

## Безопасность и секреты

* Ни один ключ/токен не хранится в коде репозитория.
* Публикация в GHCR использует `secrets.GITHUB_TOKEN` — специальный
  автоматически генерируемый GitHub токен, живущий только в рамках прогона и
  имеющий право `packages: write` (задано в `permissions:` workflow).
* Если бы использовался внешний реестр (Docker Hub, Nexus), токены задавались
  бы в *Settings → Secrets and variables → Actions* и подставлялись как
  `${{ secrets.<NAME> }}` — в логах GitHub маскирует их значения.

## Кэширование

| Что | Как | Эффект |
|---|---|---|
| NuGet-пакеты | `actions/cache` по `~/.nuget/packages`, ключ — хэш `*.csproj` | restore без сети при неизменных зависимостях |
| Слои Docker | Buildx `type=gha` с отдельным scope на сервис | пересборка только изменённых слоёв |
| Повторные прогоны PR | `concurrency: cancel-in-progress` | отменяются устаревшие прогоны одной ветки |

## Как проверить работу пайплайна

1. **Локальная проверка** (то же, что делает CI):
   ```bash
   dotnet restore CourseHub.slnx
   dotnet build CourseHub.slnx -c Release
   dotnet test services/tests/CourseHub.Tests/CourseHub.Tests.csproj
   docker build --build-arg SERVICE_DIR=catalog --build-arg PROJECT=CourseHub.Catalog -t coursehub/catalog:local .
   ```
   (Наличие act / nektos/act не требуется; конфигурация YAML синтаксически
   проверяется GitHub при пуше.)

2. **Удалённый прогон**: открыть
   `https://github.com/lkmqdoge/ms-lr3-5-course-hub/actions` —
   workflow **CI** выполняется на каждом PR и push, workflow **CD** — на
   каждом push в `main`. Статус-бейджи — в начале [README](../README.md).

3. **Успешный прогон**: зелёные джобы `Build & Test`, `Docker build <service>`
   (8 шт.), затем в CD — `Publish <service> -> GHCR` и `Smoke deploy`; в
   Packages репозитория появляются 8 образов
   `ghcr.io/lkmqdoge/ms-lr3-5-course-hub/<service>`.

4. **Неуспешный прогон**: достаточно закоммитить падающий тест (например,
   заменить ожидаемый код ответа `200` на `400` в любом тесте
   `services/tests/CourseHub.Tests/`). Пайплайн:
   * падает на этапе **Test** (job красный, в Summary виден упавший тест из
     TRX-отчёта);
   * джобы `docker-build` / `publish` не запускаются (`needs:`), битые образы
     в реестр не попадают — регресс заблокирован до исправления.

## Возможные улучшения

* Скачивание опубликованных образов в `smoke-deploy` вместо локальной
  пересборки (проверка «того, что опубликовали»).
* Ретенция/подписание образов (cosign), сканирование Trivy.
* Реальный staging-стенд: деплой по SSH / в Kubernetes (образы уже в GHCR,
  достаточно `image:` в compose-манифесте).
