# CourseHub: микросервисная платформа онлайн-курсов

[![CI](https://github.com/lkmqdoge/ms-lr3-5-course-hub/actions/workflows/ci.yml/badge.svg)](https://github.com/lkmqdoge/ms-lr3-5-course-hub/actions/workflows/ci.yml)
[![CD](https://github.com/lkmqdoge/ms-lr3-5-course-hub/actions/workflows/cd.yml/badge.svg)](https://github.com/lkmqdoge/ms-lr3-5-course-hub/actions/workflows/cd.yml)

Лабораторная работа №3. Декомпозиция и проектирование микросервисной системы.
Лабораторная работа №4. Реализация микросервисов (см. [раздел 8](#8-лабораторная-работа-4-реализация-микросервисов)).
Лабораторная работа №5. CI/CD (см. [раздел 9](#9-лабораторная-работа-5-cicd) и [docs/cicd.md](docs/cicd.md)).

## Содержание

1. [Предметная область, акторы, сценарии](#1-предметная-область-акторы-сценарии)
2. [Доменные события и ограниченные контексты](#2-доменные-события-и-ограниченные-контексты)
3. [Карточки сервисов и отвергнутые варианты](#3-карточки-сервисов-и-отвергнутые-варианты)
4. [Выбранное ПО](#4-выбранное-по)
5. [Схемы взаимодействий](#5-схемы-взаимодействий)
6. [Перечень событий](#6-перечень-событий)
7. [Контракты API](#7-контракты-api)
8. [Лабораторная работа №4: реализация микросервисов](#8-лабораторная-работа-4-реализация-микросервисов)
9. [Лабораторная работа №5: CI/CD](#9-лабораторная-работа-5-cicd)

---

## 1. Предметная область, акторы, сценарии

### Описание

CourseHub — платформа, где авторы публикуют видеокурсы с тестами и практическими заданиями, а студенты покупают курсы и проходят их в своём темпе. Система принимает оплату, выдаёт доступ к материалам, отслеживает прогресс, проверяет знания и выдаёт сертификат после прохождения. Пользователи платформы: студенты, авторы курсов и администраторы.

### Акторы

| Актор | Тип | Роль |
|---|---|---|
| Студент | пользователь | ищет и покупает курсы, учится, сдаёт тесты и задания |
| Автор | пользователь | создаёт и публикует курсы, проверяет работы студентов |
| Администратор | пользователь | модерирует курсы, обрабатывает спорные возвраты |
| Платёжный шлюз | внешняя система | принимает оплату, проводит возвраты |
| Почтовый провайдер | внешняя система | доставляет письма |

### Пользовательские сценарии

1. Как студент, я хочу искать курсы по теме и фильтрам, чтобы выбрать подходящий.
2. Как студент, я хочу купить курс, чтобы получить к нему доступ.
3. Как студент, я хочу смотреть уроки и продолжать с места остановки, чтобы учиться в своём темпе.
4. Как студент, я хочу проходить тесты и сдавать задания, чтобы подтвердить знания.
5. Как студент, я хочу получить сертификат, чтобы показать его работодателю.
6. Как студент, я хочу вернуть деньги в течение 14 дней, если курс не подошёл.
7. Как автор, я хочу загрузить видео и опубликовать курс, чтобы продавать его.
8. Как автор, я хочу проверять работы студентов, чтобы давать обратную связь.

---

## 2. Доменные события и ограниченные контексты

### Доменные события

КурсСоздан, ВидеоЗагружено, ВидеоОбработано, КурсОпубликован, КурсСнятСПродажи, ЗачислениеСоздано, ОплатаПрошла, ОплатаОтклонена, ЗачислениеАктивировано, ЗачислениеИстекло, ВозвратЗапрошен, ВозвратВыполнен, ДоступОтозван, УрокЗавершён, ТестСдан, ЗаданиеОтправлено, ЗаданиеПроверено, КурсПройден, СертификатВыдан.

### Ограниченные контексты и глоссарии

| Контекст | Термины в этом контексте |
|---|---|
| Каталог | **Курс**: витрина (описание, автор, цена, теги, структура модулей и уроков). **Публикация**: курс виден и продаётся. **Категория**: тематическая группа курсов |
| Зачисление | **Зачисление**: право студента на курс, его статус и цена на момент покупки. **Окно возврата**: 14 дней с момента активации. **Запрос возврата** |
| Платежи | **Платёж**: сумма, статус и ссылка на оплату. **Возврат**. **Транзакция шлюза**: идентификатор операции во внешней системе |
| Обучение | **Курс**: список уроков, доступных студенту. **Прогресс**: набор завершённых уроков. **Сертификат**: документ о прохождении |
| Проверка знаний | **Тест**: набор вопросов с проходным баллом. **Попытка**: ответы и баллы. **Работа**: файл студента и оценка автора |
| Медиа | **Ресурс**: исходный файл. **Рендиция**: вариант видео в 360p/720p/1080p. **Подписанная ссылка**: временный адрес для просмотра |
| Уведомления | **Сообщение**: канал, шаблон, статус доставки |

Слово «Курс» означает разное в Каталоге (витрина с ценой) и в Обучении (набор уроков с прогрессом), поэтому единой сущности «Курс» на всю систему нет.

---

## 3. Карточки сервисов и отвергнутые варианты

Всего 7 бизнес-сервисов. Авторизацию выполняет Keycloak, собственного сервиса пользователей нет.

### catalog-service

| Поле | Значение |
|---|---|
| Ответственность | Витрина курсов, структура, цены, публикация, поиск |
| Владеет данными | Курс, Модуль, Урок (метаданные), Категория |
| Предоставляет | `GET /api/v1/courses`, `GET /internal/v1/courses/{id}`; события `course.published`, `course.unpublished` |
| Зависит от | Подписан на `media.ready` |
| НФТ | Чтений в 100 раз больше, чем записей; задержка до 200 мс |
| Обоснование границы | Масштабируется и кэшируется отдельно; другая частота изменений, чем у остальных |

### enrollment-service

| Поле | Значение |
|---|---|
| Ответственность | Покупка курса и право на него, оркестратор саги покупки и возврата |
| Владеет данными | Зачисление, ЗапросВозврата |
| Предоставляет | `POST /api/v1/enrollments`, `POST /api/v1/enrollments/{id}/refund`; события `enrollment.activated`, `enrollment.revoked` |
| Зависит от | catalog (sync), payment (sync), подписан на `payment.*` |
| НФТ | Критичен: деньги и доступ |
| Обоснование границы | Собственная машина состояний и правила возврата, которые меняются чаще платёжной интеграции |

### payment-service

| Поле | Значение |
|---|---|
| Ответственность | Платежи и возвраты через внешний шлюз |
| Владеет данными | Платёж, Возврат |
| Предоставляет | `POST /internal/v1/payments`, вебхук шлюза; события `payment.completed`, `payment.failed`, `payment.refunded` |
| Зависит от | Платёжный шлюз; подписан на команды `payment.refund.requested`, `payment.cancel.requested` |
| НФТ | Критичен, нужен аудит |
| Обоснование границы | Внешняя интеграция, строгий аудит, отдельный контур безопасности |

### learning-service

| Поле | Значение |
|---|---|
| Ответственность | Прохождение курса, прогресс, сертификаты |
| Владеет данными | Доступ, Прогресс, Сертификат |
| Предоставляет | `GET /api/v1/my/courses/{id}/lessons/{lessonId}`, `POST /api/v1/my/courses/{id}/lessons/{lessonId}/complete`; события `lesson.completed`, `course.completed` |
| Зависит от | media (sync); подписан на `enrollment.*`, `course.published`, `assessment.passed` |
| НФТ | Самая высокая нагрузка на запись, пики по вечерам |
| Обоснование границы | Частые мелкие записи прогресса требуют отдельного хранилища и масштабирования |

### assessment-service

| Поле | Значение |
|---|---|
| Ответственность | Тесты, попытки, приём и проверка практических работ |
| Владеет данными | Тест, Попытка, Работа |
| Предоставляет | `POST /api/v1/tests/{id}/attempts`, `POST /api/v1/submissions`; события `assessment.passed`, `submission.graded` |
| Зависит от | Подписан на `course.published` |
| НФТ | Пики перед дедлайнами, загрузка файлов |
| Обоснование границы | Другой профиль нагрузки и другая роль пользователя (автор проверяет), логика оценивания растёт независимо |

### media-service

| Поле | Значение |
|---|---|
| Ответственность | Загрузка, транскодирование и выдача видео |
| Владеет данными | Ресурс, Рендиция |
| Предоставляет | `POST /api/v1/media`, `GET /internal/v1/media/{id}/playback-url`; событие `media.ready` |
| Зависит от | Ни от кого |
| НФТ | Тяжёлые фоновые задачи, большие файлы |
| Обоснование границы | Ресурсоёмкая обработка, масштабируется воркерами независимо |

### notification-service

| Поле | Значение |
|---|---|
| Ответственность | Письма и push-уведомления |
| Владеет данными | ИсторияОтправок |
| Предоставляет | Внешнего API нет |
| Зависит от | Подписан на `enrollment.activated`, `payment.failed`, `course.completed`, `submission.graded` |
| НФТ | Некритичен, допускает задержку |
| Обоснование границы | Его сбой не должен ломать покупку и обучение |

### Отвергнутые варианты разбиения

- **Объединить enrollment и payment.** Отказались: платёжная интеграция требует отдельного аудита и своего контура безопасности, а правила доступа меняются чаще правил оплаты.
- **Выделить certificate-service.** Отказались: у него один эндпоинт, выдача жёстко привязана к прогрессу, получился бы сервис без собственной логики.
- **Слить assessment в learning.** Отказались: разные профили нагрузки и роли пользователей, логика проверки работ будет расти отдельно.
- **Выделить user-profile-service.** Отказались: идентификацию ведёт Keycloak, остальное сводится к «сервису на таблицу».

---

## 4. Выбранное ПО

| Компонент | Кто использует | Обоснование |
|---|---|---|
| PostgreSQL (отдельная БД на сервис) | catalog, enrollment, payment, assessment | Транзакции и связи. Для enrollment и payment нужна строгая согласованность, для assessment ещё и связи тест → вопрос → попытка |
| MongoDB | learning, notification | Прогресс удобно хранить документом «студент + курс» с массивом завершённых уроков и обновлять одной операцией. У сообщений разная структура по шаблонам |
| Redis | catalog, API Gateway | Кэш карточек курсов (чтений в 100 раз больше) и счётчики rate limiting |
| OpenSearch | catalog | Полнотекстовый поиск с фильтрами по категории, цене, уровню и рейтингу. Индекс строится из событий каталога |
| MinIO | media, assessment, learning | Видео и рендиции, файлы студентов, PDF-сертификаты. Выдача по подписанным ссылкам с TTL |
| Apache Kafka | все сервисы, кроме notification как издателя | События читают несколько независимых подписчиков (`enrollment.activated` нужен learning и notification). Ключ `enrollmentId` сохраняет порядок событий одного зачисления |
| Spring Cloud Gateway (или Kong, Traefik) | вход клиента | Маршрутизация, проверка JWT, rate limiting, блокировка `/internal/**` снаружи |
| Keycloak | Gateway | OAuth 2.0 / OIDC, роли `student`, `author`, `admin` без собственной реализации |

RabbitMQ не используем: отдельный брокер ради нескольких команд избыточен, а команды (`payment.refund.requested`) передаются в тех же кластерах Kafka отдельными топиками.

---

## 5. Схемы взаимодействий

### 5.1. Архитектурная схема

Сплошные стрелки — синхронные вызовы, пунктир — события через Kafka. Диаграммы в формате Mermaid, их можно импортировать в draw.io (Arrange → Insert → Advanced → Mermaid) и экспортировать в `docs/architecture.png`.

```mermaid
flowchart LR
  C[Web / Mobile] --> GW[API Gateway]
  GW -.->|JWT| KC[Keycloak]
  GW -->|GET /api/v1/courses| CAT[catalog-service]
  GW -->|POST /api/v1/enrollments| ENR[enrollment-service]
  GW -->|GET /api/v1/my/courses/...| LRN[learning-service]
  GW -->|POST /api/v1/tests/.../attempts| ASM[assessment-service]
  GW -->|POST /api/v1/media| MED[media-service]
  ENR -->|GET /internal/v1/courses/id| CAT
  ENR -->|POST /internal/v1/payments| PAY[payment-service]
  LRN -->|GET /internal/v1/media/id/playback-url| MED
  PAY --> PGW[(Платёжный шлюз)]
  CAT --- DB1[(PostgreSQL + Redis + OpenSearch)]
  ENR --- DB2[(PostgreSQL)]
  PAY --- DB3[(PostgreSQL)]
  LRN --- DB4[(MongoDB + MinIO)]
  ASM --- DB5[(PostgreSQL + MinIO)]
  MED --- DB6[(MinIO)]
  NTF[notification-service] --- DB7[(MongoDB)]
  PAY -.->|payments: payment.completed / failed| K{{Kafka}}
  ENR -.->|enrollments: enrollment.activated / revoked| K
  MED -.->|media: media.ready| K
  CAT -.->|courses: course.published| K
  ASM -.->|assessments: assessment.passed| K
  LRN -.->|learning: course.completed| K
  K -.-> ENR
  K -.-> LRN
  K -.-> CAT
  K -.-> PAY
  K -.-> NTF
  NTF --> MAIL[(Почтовый провайдер)]
```

### 5.2. Таблица взаимодействий

| № | Инициатор → получатель | Тип | Эндпоинт или событие | Назначение |
|---|---|---|---|---|
| 1 | клиент → catalog | sync | `GET /api/v1/courses` | поиск и список курсов |
| 2 | клиент → enrollment | sync | `POST /api/v1/enrollments` | начать покупку |
| 3 | enrollment → catalog | sync | `GET /internal/v1/courses/{id}` | проверить публикацию и цену |
| 4 | enrollment → payment | sync | `POST /internal/v1/payments` | создать платёж, получить ссылку |
| 5 | learning → media | sync | `GET /internal/v1/media/{id}/playback-url` | подписанная ссылка на видео |
| 6 | payment → enrollment | async | `payment.completed`, `payment.failed` | активировать или отменить зачисление |
| 7 | enrollment → learning, notification | async | `enrollment.activated` | выдать доступ, отправить письмо |
| 8 | enrollment → payment | async | `payment.refund.requested` (команда) | выполнить возврат |
| 9 | payment → enrollment | async | `payment.refunded` | завершить возврат |
| 10 | enrollment → learning | async | `enrollment.revoked` | отозвать доступ |
| 11 | media → catalog | async | `media.ready` | урок можно публиковать |
| 12 | catalog → learning, assessment | async | `course.published` | копия структуры курса |
| 13 | assessment → learning | async | `assessment.passed` | засчитать тест |
| 14 | learning → notification | async | `course.completed` | уведомить о выданном сертификате |

Каждый сервис, публикующий события, использует **transactional outbox**: событие записывается в ту же транзакцию БД, что и изменение данных, а затем отдельный процесс отправляет его в Kafka. Так не бывает ситуации «данные сохранены, а событие потеряно».

### 5.3. Сага покупки: успешный путь

Enrollment выступает оркестратором. Сценарий затрагивает enrollment, payment, learning и notification.

```mermaid
sequenceDiagram
  actor S as Студент
  participant GW as Gateway
  participant E as enrollment
  participant CAT as catalog
  participant P as payment
  participant K as Kafka
  participant L as learning
  participant N as notification
  S->>GW: POST /api/v1/enrollments (Idempotency-Key)
  GW->>E: запрос + JWT
  E->>CAT: GET /internal/v1/courses/{id}
  CAT-->>E: цена, published=true
  E->>E: Зачисление PENDING_PAYMENT
  E->>P: POST /internal/v1/payments (Idempotency-Key = enrollmentId)
  P-->>E: paymentUrl
  E-->>S: 201 + paymentUrl
  S->>P: оплата через шлюз
  P-)K: payment.completed
  K-)E: payment.completed
  E->>E: Зачисление ACTIVE
  E-)K: enrollment.activated
  K-)L: создать доступ и прогресс
  K-)N: письмо «Добро пожаловать на курс»
```

### 5.4. Сага покупки: сбои и компенсации

```mermaid
sequenceDiagram
  participant E as enrollment
  participant P as payment
  participant K as Kafka
  participant L as learning
  Note over E,P: Сбой 1: оплата отклонена
  P-)K: payment.failed
  K-)E: payment.failed
  E->>E: PENDING_PAYMENT → CANCELLED
  Note over E,P: Сбой 2: не оплатил за 30 минут
  E->>E: фоновая задача: → EXPIRED
  E-)K: payment.cancel.requested
  K-)P: закрыть платёжную сессию
  Note over E,P: Сбой 3: оплата пришла после EXPIRED
  P-)K: payment.completed
  K-)E: payment.completed
  E->>E: статус EXPIRED, доступ не выдаём
  E-)K: payment.refund.requested
  K-)P: выполнить возврат
  Note over E,L: Сбой 4: learning недоступен
  E-)K: enrollment.activated
  K--)L: сообщение ждёт в топике, learning догонит после восстановления
```

### 5.5. Поведение системы при сбое на каждом шаге

| Шаг и сбой | Поведение |
|---|---|
| catalog недоступен при создании зачисления | Таймаут 2 с, одна повторная попытка, затем circuit breaker и ответ `503`. Зачисление не создаётся, компенсировать нечего |
| payment не ответил на создание платежа | Зачисление остаётся `PENDING_PAYMENT`. Повтор с `Idempotency-Key = enrollmentId` не создаст второй платёж. Если за 30 минут не удалось, зачисление уходит в `EXPIRED` |
| Платёж отклонён | `payment.failed` → `CANCELLED`, студент получает письмо |
| Оплата пришла после истечения | Доступ не выдаётся, enrollment отправляет команду возврата |
| learning недоступен после оплаты | Деньги и статус `ACTIVE` уже зафиксированы, доступ появится после восстановления (согласованность в конечном счёте). До этого студент видит «доступ оформляется» |
| notification недоступен | На покупку не влияет, письмо уйдёт после восстановления, необработанные сообщения попадают в DLQ |
| Дубль события | Каждый подписчик хранит обработанные `eventId` и игнорирует повтор |
| Возврат в течение 14 дней | `REFUND_PENDING` → команда в payment → `payment.refunded` → `REFUNDED` → `enrollment.revoked` → learning отзывает доступ |

### 5.6. Статусы зачисления

```mermaid
stateDiagram-v2
  [*] --> PENDING_PAYMENT
  PENDING_PAYMENT --> ACTIVE: payment.completed
  PENDING_PAYMENT --> CANCELLED: payment.failed
  PENDING_PAYMENT --> EXPIRED: таймаут 30 минут
  ACTIVE --> REFUND_PENDING: запрос возврата в течение 14 дней
  REFUND_PENDING --> REFUNDED: payment.refunded
  REFUND_PENDING --> ACTIVE: возврат отклонён
```

---

## 6. Перечень событий

Общая структура сообщения: `eventId`, `eventType`, `schemaVersion`, `correlationId`, `occurredAt`, `payload`. Схемы лежат в разделе `components/schemas` OpenAPI-файла издателя.

| Событие | Топик | Ключ | Издатель | Подписчики | Схема |
|---|---|---|---|---|---|
| `course.published`, `course.unpublished` | `courses` | `courseId` | catalog | learning, assessment | [catalog-service.yaml](api/catalog-service.yaml) |
| `media.ready` | `media` | `mediaId` | media | catalog | [media-service.yaml](api/media-service.yaml) |
| `payment.completed`, `payment.failed`, `payment.refunded` | `payments` | `enrollmentId` | payment | enrollment; notification (для `payment.failed`) | [payment-service.yaml](api/payment-service.yaml) |
| `payment.refund.requested`, `payment.cancel.requested` (команды) | `payment-commands` | `enrollmentId` | enrollment | payment | [enrollment-service.yaml](api/enrollment-service.yaml) |
| `enrollment.activated`, `enrollment.revoked` | `enrollments` | `enrollmentId` | enrollment | learning, notification | [enrollment-service.yaml](api/enrollment-service.yaml) |
| `assessment.passed`, `submission.graded` | `assessments` | `studentId` | assessment | learning; notification (для `submission.graded`) | [assessment-service.yaml](api/assessment-service.yaml) |
| `lesson.completed`, `course.completed` | `learning` | `studentId` | learning | notification | [learning-service.yaml](api/learning-service.yaml) |

Правила для всех обработчиков: идемпотентность по `eventId`, повторная доставка с экспоненциальной задержкой, после исчерпания попыток сообщение уходит в DLQ (`<топик>.dlq`).

### Пример события `enrollment.activated`

Топик `enrollments`, ключ `enrollmentId`.

```json
{
  "eventId": "7d2f0a91-4c3e-4b8a-a6d5-1e9c3b7f2a10",
  "eventType": "enrollment.activated",
  "schemaVersion": 1,
  "correlationId": "e41b9c20-5f7a-4d3e-8b12-0a6c9d4e7f55",
  "occurredAt": "2026-12-15T10:21:07Z",
  "payload": {
    "enrollmentId": "e41b9c20-5f7a-4d3e-8b12-0a6c9d4e7f55",
    "studentId": "5b0e8d3a-92c1-4f67-a8d4-3c7e1f2b9a06",
    "courseId": "c1a7e5f2-3b64-4d0e-9a11-6f2d8b0c7e31",
    "activatedAt": "2026-12-15T10:21:07Z"
  }
}
```

---

## 7. Контракты API

Единая модель ошибок (RFC 9457, `application/problem+json`) используется во всех сервисах. Внутренние эндпоинты помечены тегом `internal` и недоступны снаружи через Gateway. Операции создания зачисления и платежа принимают заголовок `Idempotency-Key`, списки поддерживают пагинацию `page`/`size`.

| Сервис | Файл |
|---|---|
| catalog-service | [api/catalog-service.yaml](api/catalog-service.yaml) |
| enrollment-service | [api/enrollment-service.yaml](api/enrollment-service.yaml) |
| payment-service | [api/payment-service.yaml](api/payment-service.yaml) |
| learning-service | [api/learning-service.yaml](api/learning-service.yaml) |
| assessment-service | [api/assessment-service.yaml](api/assessment-service.yaml) |
| media-service | [api/media-service.yaml](api/media-service.yaml) |
| notification-service | [api/notification-service.yaml](api/notification-service.yaml) (только схемы собственных событий, внешнего API нет) |

### Образец: фрагмент `enrollment-service.yaml`

```yaml
openapi: 3.1.0
info:
  title: enrollment-service
  version: 1.0.0
paths:
  /api/v1/enrollments:
    post:
      tags: [public]
      summary: Начать покупку курса
      parameters:
        - in: header
          name: Idempotency-Key
          required: true
          schema: { type: string, format: uuid }
      requestBody:
        required: true
        content:
          application/json:
            schema: { $ref: '#/components/schemas/CreateEnrollmentRequest' }
            example: { courseId: 'c1a7e5f2-3b64-4d0e-9a11-6f2d8b0c7e31' }
      responses:
        '201':
          description: Зачисление создано, ожидает оплаты
          content:
            application/json:
              schema: { $ref: '#/components/schemas/Enrollment' }
        '404':
          description: Курс не найден или не опубликован
          content:
            application/problem+json:
              schema: { $ref: '#/components/schemas/Problem' }
        '409':
          description: Курс уже куплен
          content:
            application/problem+json:
              schema: { $ref: '#/components/schemas/Problem' }
    get:
      tags: [public]
      summary: Мои зачисления
      parameters:
        - { in: query, name: page, schema: { type: integer, minimum: 0, default: 0 } }
        - { in: query, name: size, schema: { type: integer, minimum: 1, maximum: 100, default: 20 } }
      responses:
        '200':
          description: Страница зачислений
          content:
            application/json:
              schema: { $ref: '#/components/schemas/EnrollmentPage' }
components:
  schemas:
    CreateEnrollmentRequest:
      type: object
      required: [courseId]
      properties:
        courseId: { type: string, format: uuid }
    Enrollment:
      type: object
      required: [id, courseId, status, expiresAt]
      properties:
        id: { type: string, format: uuid }
        courseId: { type: string, format: uuid }
        status:
          type: string
          enum: [PENDING_PAYMENT, ACTIVE, CANCELLED, EXPIRED, REFUND_PENDING, REFUNDED]
        price: { type: number }
        currency: { type: string, example: RUB }
        paymentUrl: { type: string, format: uri }
        expiresAt: { type: string, format: date-time }
    EnrollmentPage:
      type: object
      properties:
        items:
          type: array
          items: { $ref: '#/components/schemas/Enrollment' }
        page: { type: integer }
        size: { type: integer }
        total: { type: integer }
    Problem:
      type: object
      required: [type, title, status]
      properties:
        type: { type: string, format: uri }
        title: { type: string }
        status: { type: integer }
        detail: { type: string }
        traceId: { type: string }
```

---

## Структура репозитория

```
project/
├── README.md
├── docs/
│   ├── architecture.drawio
│   ├── architecture.png
│   ├── sequence-*.png
│   └── demo-scenarios.md      (ЛР4: описание проверенных сценариев)
├── api/
│   ├── catalog-service.yaml
│   ├── enrollment-service.yaml
│   ├── payment-service.yaml
│   ├── learning-service.yaml
│   ├── assessment-service.yaml
│   ├── media-service.yaml
│   └── notification-service.yaml
├── services/                   (ЛР4: исходный код сервисов и тестов)
├── mocks/                      (ЛР4: описание моков и заглушек)
├── postman/                    (ЛР4: коллекция для демонстрации)
├── scripts/demo.sh             (ЛР4: автоматический прогон сценариев)
├── Dockerfile
└── docker-compose.yml
```

---

## 8. Лабораторная работа 4: реализация микросервисов

### 8.1. Выбор стека

Основной язык — **C# / ASP.NET Core (Minimal API), .NET 10**:

- Minimal API позволяет описать HTTP-контракт лаконично и типобезопасно, без контроллеров;
- встроенный DI, `IHttpClientFactory`, логирование и конфигурация покрывают потребности сервисов без лишних зависимостей;
- `System.Text.Json` + RFC 9457 Problem Details — единая сериализация и модель ошибок «из коробки»;
- один стек упрощает запуск и проверку, при этом каждый сервис — отдельный процесс со своим хранилищем (границы микросервисов соблюдены).

Хранилища: **SQLite** (Microsoft.Data.Sqlite) для enrollment и payment — состояние саги и денег
должно переживать перезапуск; **in-memory** для catalog, learning, media, notification.
Брокер сообщений — собственный **event-bus** (in-memory мок в стиле Kafka: топики, ключи
партиционирования, HTTP-подписчики, retry, DLQ).

### 8.2. Реализованные сервисы

| Сервис | Порт | Хранилище | Синхронное | Асинхронное |
|---|---|---|---|---|
| **gateway** | 8088→8080 | — | маршрутизация, мок-JWT, блокировка `/internal/**` | — |
| **catalog** | 8081 | in-memory | `GET /api/v1/courses`, `GET /internal/v1/courses/{id}` | потребляет `media.ready` |
| **enrollment** | 8082 | SQLite | **оркестратор саги**: catalog (проверка/цена) → payment (создание) | потребляет `payment.*`, TTL-истечение, возвраты |
| **payment** | 8083 | SQLite | `POST /internal/v1/payments` (Idempotency-Key), вебхук шлюза | потребляет `payment_commands`, публикует `payment.*` |
| **learning** | 8084 | in-memory | `GET /internal/v1/media/{id}/playback-url` (media) | потребляет `enrollment.*`, `course.published`, `lesson/course.completed` |
| **media** | 8085 | in-memory | — | фоновое «транскодирование» → `media.ready` |
| **notification** | 8086 | in-memory | `GET /internal/v1/messages` (отладка) | потребляет все события → письма |
| **event-bus** | 8090 | in-memory | — | мок-брокер: `/publish`, `/events`, `/dlq`, retry 5×, DLQ |

assessment-service не реализован (не входит в минимальные 4 сервиса); его сценарий
покрыт заглушкой `testsPassed` в learning.

Синхронных взаимодействий — 3+: enrollment→catalog, enrollment→payment, learning→media.
Асинхронных — 2+: все события через event-bus (публикация через outbox-паттерн,
идемпотентное потребление по `eventId`).

### 8.3. Что через моки, а что реально

| Реально | Мок |
|---|---|
| 6 бизнес-сервисов, gateway, их хранилища, сага, outbox, retry | брокер (event-bus in-memory вместо Kafka) |
| идемпотентность (Idempotency-Key + SQLite), Problem Details, TTL-истечение | платёжный шлюз (вебхук + `/simulate`) |
| потребление событий с дедупликацией | object storage (фиктивный presigned URL) |
| unit- и интеграционные тесты (16, `dotnet test`) | Keycloak (заголовки X-User-Id/X-User-Role вместо JWT) |

### 8.4. Запуск

```bash
# Вариант 1 — Docker Compose (рекомендуется):
docker compose up --build
# Gateway: http://localhost:8088, брокер: http://localhost:8090

# Демо всех сценариев:
GATEWAY_URL=http://localhost:8088 bash scripts/demo.sh

# Вариант 2 — локально без Docker (по сервису):
dotnet run --project services/event-bus/CourseHub.EventBus
dotnet run --project services/catalog/CourseHub.Catalog
dotnet run --project services/enrollment/CourseHub.Enrollment   # и т.д.

# Тесты:
dotnet test services/tests/CourseHub.Tests/CourseHub.Tests.csproj
```

Порты service discovery берутся из `appsettings.json` каждого сервиса и
переопределяются переменными окружения в `docker-compose.yml` (имена контейнеров
в docker-сети). Пример демонстрации через Postman: `postman/CourseHub.postman_collection.json`.

### 8.5. Сценарии

Описание проверенных сценариев (happy path, сбой оплаты → CANCELLED,
черновик → 404, возврат → REFUNDED с отзывом доступа) — в
[docs/demo-scenarios.md](docs/demo-scenarios.md). Сага покупки соответствует
разделу 5.3–5.5: компенсации — `CANCELLED` при отказе оплаты, `EXPIRED` +
`payment.cancel.requested` по TTL, `REFUND_PENDING → REFUNDED` + отзыв доступа
learning при возврате.

---

## 9. Лабораторная работа 5: CI/CD

CI/CD реализован на GitHub Actions — пайплайны описаны в
`.github/workflows/` (конфигурация версионируется вместе с кодом), подробное
описание — в [docs/cicd.md](docs/cicd.md).

**Статус пайплайнов** (бейджи в начале README):
[CI](https://github.com/lkmqdoge/ms-lr3-5-course-hub/actions/workflows/ci.yml) —
build + test + docker build; [CD](https://github.com/lkmqdoge/ms-lr3-5-course-hub/actions/workflows/cd.yml) —
публикация образов + smoke-деплой.

### Что делает пайплайн на каждом этапе

| Этап | Workflow | Джобы | Что происходит |
|---|---|---|---|
| Build | CI и CD | `build-test` | `dotnet restore` → `dotnet build -c Release` (кэш NuGet) |
| Test | CI и CD | `build-test` | `dotnet test` — 16 unit/интеграционных тестов, TRX-отчёт в артефактах; падение теста блокирует всё дальнейшее |
| Package | CI | `docker-build` | матрица из 8 сервисов: `docker build` каждого образа (кэш слоёв Buildx/GHA) |
| Publish | CD | `publish` | матрица из 8 сервисов: `docker push` в GitHub Container Registry (`ghcr.io/lkmqdoge/ms-lr3-5-course-hub/<service>:sha-…, :latest`) |
| Deploy (smoke) | CD | `smoke-deploy` | `docker compose up` всего стека на раннере, ожидание healthcheck'ов, прогон `scripts/demo.sh`, затем `compose down -v` |

Запуск: CI — автоматически на каждый push в `main` и на каждый Pull Request;
CD — на каждый push в `main` (после зелёного build+test). Секретов в коде нет:
публикация в GHCR идёт под встроенным `secrets.GITHUB_TOKEN`.

### Как проверить работу пайплайна

* **Удалённо**: вкладка [Actions](https://github.com/lkmqdoge/ms-lr3-5-course-hub/actions)
  — логи успешных прогонов (CI на PR/push, CD после merge в `main`); для
  неуспешного прогона достаточно закоммитить падающий тест — пайплайн
  остановится на этапе Test и не пропустит сборку образов в реестр.
* **Локально** (те же шаги, что выполняет CI):
  ```bash
  dotnet restore CourseHub.slnx
  dotnet build CourseHub.slnx -c Release
  dotnet test services/tests/CourseHub.Tests/CourseHub.Tests.csproj
  # сборка образа одного сервиса (то же, что docker-build matrix):
  docker build --build-arg SERVICE_DIR=catalog --build-arg PROJECT=CourseHub.Catalog .
  # smoke-деплой (то же, что job smoke-deploy):
  docker compose up -d --build && GATEWAY_URL=http://localhost:8088 bash scripts/demo.sh && docker compose down -v
  ```
