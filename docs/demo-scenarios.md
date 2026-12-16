# Демонстрационные сценарии (ЛР4)

Проверено на полностью Docker-окружении (`docker compose up --build`).
Все команды выполняются с `GATEWAY_URL=http://localhost:8088 bash scripts/demo.sh` —
скрипт прогоняет все сценарии автоматически. Ниже — что именно проверяет каждый
шаг и на что смотреть.

## Что реализовано реально, а что замокано

| Компонент | Статус | Пояснение |
|---|---|---|
| catalog, enrollment, payment, learning, media, notification | **реальные сервисы** | C# / ASP.NET Core Minimal API, каждые со своим хранилищем (SQLite у enrollment/payment, in-memory у остальных) |
| API Gateway | **реальный** | маршрутизация по префиксам, мок-JWT (X-User-Id/X-User-Role), блокировка `/internal/**` и `/consume` |
| event-bus | **мок брокера** | собственный in-memory брокер в стиле Kafka: топики, ключи партиционирования, HTTP-подписчики, retry (5 попыток), DLQ |
| Платёжный шлюз | **мок** | вебхук `POST /webhooks/payment-gateway` + dev-эндпоинт `POST /internal/v1/payments/{id}/simulate` |
| Object storage (MinIO/S3) | **мок** | media-service отдаёт фиксированный presigned-URL вида `http://localhost:9000/...` |
| Keycloak (JWT) | **мок** | Gateway принимает заголовки `X-User-Id` (uuid = sub) и `X-User-Role` вместо валидации JWT |

## Сценарий A. Happy path — покупка и прохождение курса

Сквозной сценарий затрагивает 5 сервисов: `enrollment → catalog → payment → learning → notification`
(плюс `event-bus` между всеми).

1. **Создание зачисления** — `POST /api/v1/enrollments` с `Idempotency-Key`.
   Сага синхронно запрашивает курс у catalog (`GET /internal/v1/courses/{id}`,
   проверка публикации + цена) и создаёт платёж в payment
   (`POST /internal/v1/payments`, `Idempotency-Key = enrollmentId`).
   Ответ: `PENDING_PAYMENT` + `paymentUrl`.
2. **Идемпотентность** — повтор того же запроса с тем же `Idempotency-Key`
   возвращает **то же** зачисление (новая строка не создаётся, catalog вызывается один раз).
3. **Оплата** — мок-вебхук шлюза `CHARGE SUCCEEDED`. payment публикует
   `payment.completed` (дубли вебхуков по `gatewayTransactionId` отбрасываются),
   enrollment переходит в `ACTIVE`, публикует `enrollment.activated`.
4. **Доступ к обучению** — learning получает `enrollment.activated`, создаёт доступ
   и копирует структуру курса. Уроки завершаются идемпотентно
   (`lesson.completed` публикуется один раз), при 100 % прогресса выдаётся
   сертификат и публикуется `course.completed`.
5. **Уведомления** — notification собирает письма: `WELCOME_TO_COURSE`,
   `CERTIFICATE_ISSUED` (`GET /internal/v1/messages`).

Ожидаемый результат: `ACTIVE` → 4 урока → `completed: true` + сертификат, DLQ пуста.

## Сценарий B. Сбой оплаты → компенсация (отмена)

1. Студент 2 создаёт зачисление на тот же курс → `PENDING_PAYMENT`.
2. Вебхук шлюза `CHARGE FAILED` → payment публикует `payment.failed`.
3. enrollment обрабатывает событие: статус `CANCELLED`, письмо `PAYMENT_FAILED`
   у notification. Компенсация не требует действий в других сервисах —
   платёж не был завершён, доступ не выдавался.

## Сценарий C. Защита от покупки неопубликованного курса

`POST /api/v1/enrollments` с courseId черновика (DRAFT) → catalog возвращает 404,
зачисление **не создаётся** (клиент получает `404`, сага не начинается).

## Сценарий D. Возврат средств → компенсирующие действия

1. Студент 4 покупает COURSE2, оплачивает → `ACTIVE`, доступ в learning выдан.
2. `POST /api/v1/enrollments/{id}/refund` (в окне 14 дней) → enrollment
   `REFUND_PENDING` и публикует команду `payment.refund.requested`
   (топик `payment_commands`).
3. payment выполняет возврат (мок шлюза), публикует `payment.refunded`.
4. enrollment `REFUNDED` + `enrollment.revoked`; learning **отзывает доступ**
   (прогресс курса отдаёт `403`), notification отправляет `PAYMENT_REFUNDED`.

Компенсации в этой саге: отзыв доступа (learning) и фактический возврат денег
(payment). Обе — следствие одной компенсирующей транзакции.

## Дополнительные проверки

- **Gateway**: `/internal/**` и `/consume` снаружи → `403`; публичный GET каталога
  работает без заголовков; всё остальное требует `X-User-Id` (мок JWT).
- **Единая модель ошибок**: все сервисы возвращают Problem Details
  (`application/problem+json`, RFC 9457) с `type`, `title`, `status`, `detail`.
- **Истечение брони** (фоновая задача enrollment): неоплаченное зачисление по
  истечении TTL переходит в `EXPIRED`, payment получает `payment.cancel.requested`
  (в демо не показано — TTL 30 минут, проверено unit-тестами).
- **DLQ**: после всех сценариев пуста — ни одно сообщение не «потерялось».

## Запуск

```bash
docker compose up --build          # стек из 8 сервисов
GATEWAY_URL=http://localhost:8088 bash scripts/demo.sh   # все сценарии
# или в Postman: postman/CourseHub.postman_collection.json
```
