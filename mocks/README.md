# Моки и заглушки (ЛР4)

Полная инфраструктура не поднимается: внешние системы заменены лёгкими
заглушками, которые ведут себя согласно контрактам из `api/*.yaml`.

## Что заменено моками

| Внешняя зависимость | Замена | Где |
|---|---|---|
| Kafka / RabbitMQ | **event-bus** — собственный in-memory брокер: `POST /publish`, `GET /events`, `GET /dlq`, `POST /subscriptions`; HTTP-подписчики, retry 5 попыток с нарастающим интервалом, DLQ на каждый топик | `services/event-bus` |
| Платёжный шлюз (эквайринг) | вебхук `POST /webhooks/payment-gateway` (имитация колбэка шлюза) и dev-эндпоинт `POST /internal/v1/payments/{id}/simulate` (`{"result":"success"\|"failure"}`) | `services/payment` |
| Object storage (MinIO/S3, presigned URL) | media-service отдаёт фиксированную ссылку `http://localhost:9000/certificates/{id}.pdf` без реального S3 | `services/media` |
| Keycloak (JWT) | Gateway принимает заголовки `X-User-Id` (uuid, = `sub` токена) и `X-User-Role`; проверка подписи JWT не выполняется | `services/gateway` |
| E-mail/SMS провайдер | notification-service только накапливает письма в памяти: `GET /internal/v1/messages` | `services/notification` |

## Соответствие контрактам

Моки соблюдают контракты: коды ответов, структуру событий
(`EventEnvelope` с `eventId`, `eventType`, `schemaVersion`, `correlationId`,
`occurredAt`, `payload`) и идемпотентность обработки (`eventId` каждого
сообщения запоминается подписчиком, дубли игнорируются).

## Альтернатива: WireMock

При желании payment-service можно вынести взаимодействие с реальным
HTTP-заглушкой шлюза (WireMock). Пример стаба для маппинга вебхука:

```json
{
  "request": { "method": "POST", "urlPath": "/gateway/callback" },
  "response": { "status": 200 }
}
```

В текущей реализации это не требуется: шлюз имитируется вебхуком и
`/simulate`-эндпоинтом внутри payment-service.
