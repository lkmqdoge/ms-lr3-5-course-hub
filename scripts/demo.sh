#!/usr/bin/env bash
# ============================================================================
# Живая демонстрация сценариев LR4 (предполагается, что стек уже запущен
# через docker compose up или run-local.sh).
#   Сценарий A: happy path покупки (сага через catalog + payment + learning)
#   Сценарий B: сбой оплаты -> CANCELLED
#   Сценарий C: 404 на неопубликованный курс
#   Сценарий D: возврат -> REFUNDED + отзыв доступа
# ============================================================================
set -u
GW=${GATEWAY_URL:-http://localhost:8080}
PAY=${PAYMENT_URL:-http://localhost:8083}
CATALOG=${CATALOG_URL:-http://localhost:8081}
BUS=${BUS_URL:-http://localhost:8090}
COURSE1=c1a7e5f2-3b64-4d0e-9a11-6f2d8b0c7e31
COURSE2=d2b8f6a3-4c75-4e1f-8b22-7a3e9c1d8f42
COURSE_DRAFT=e3c9a7b4-5d86-4f20-9c33-8b4f0d2e9a53

json() { node -e "let d='';process.stdin.on('data',c=>d+=c).on('end',()=>{try{const o=JSON.parse(d);console.log(eval('o.'+process.argv[1])??'')}catch(e){console.log('')}})" "$1"; }
lesson_ids() { curl -s $CATALOG/internal/v1/courses/$1 | node -e "let d='';process.stdin.on('data',c=>d+=c).on('end',()=>{const o=JSON.parse(d);o.modules.forEach(m=>m.lessons.forEach(l=>console.log(l.id)))})"; }

echo "=== 1. Каталог через Gateway (публично) ==="
curl -s -o /dev/null -w 'GET /api/v1/courses -> %{http_code}\n' $GW/api/v1/courses

echo "=== 2. /internal заблокирован Gateway ==="
curl -s -o /dev/null -w 'GET /internal/... -> %{http_code}\n' $GW/internal/v1/courses/$COURSE1

echo "=== 3. Happy path: покупка курса ==="
ENR=$(curl -s -X POST $GW/api/v1/enrollments -H 'Content-Type: application/json' -H 'X-User-Id: 5b0e8d3a-92c1-4f67-a8d4-3c7e1f2b9a06' -H 'Idempotency-Key: 9f0c1a2b-0000-4000-8000-000000000001' -d "{\"courseId\":\"$COURSE1\"}")
echo "$ENR"
EID=$(echo "$ENR" | json id)
PID=$(echo "$ENR" | json paymentUrl | sed 's|.*/||')
echo "enrollmentId=$EID paymentId=$PID"

echo "=== 4. Повтор с тем же Idempotency-Key -> то же зачисление ==="
ENR2=$(curl -s -X POST $GW/api/v1/enrollments -H 'Content-Type: application/json' -H 'X-User-Id: 5b0e8d3a-92c1-4f67-a8d4-3c7e1f2b9a06' -H 'Idempotency-Key: 9f0c1a2b-0000-4000-8000-000000000001' -d "{\"courseId\":\"$COURSE1\"}")
echo "same id: $([ "$(echo "$ENR2" | json id)" = "$EID" ] && echo yes || echo NO)"

echo "=== 5. Оплата (мок вебхука шлюза) -> ACTIVE ==="
curl -s -o /dev/null -w 'webhook CHARGE SUCCEEDED -> %{http_code}\n' -X POST $PAY/webhooks/payment-gateway -H 'Content-Type: application/json' -d "{\"gatewayTransactionId\":\"gw-tx-demo-1\",\"operation\":\"CHARGE\",\"status\":\"SUCCEEDED\",\"paymentId\":\"$PID\",\"amount\":4990,\"currency\":\"RUB\"}"
sleep 2
echo "Статус: $(curl -s $GW/api/v1/enrollments/$EID -H 'X-User-Id: 5b0e8d3a-92c1-4f67-a8d4-3c7e1f2b9a06' | json status)"

echo "=== 6. Обучение: уроки, прогресс, сертификат ==="
for lid in $(lesson_ids $COURSE1); do
  curl -s -o /dev/null -w "GET lesson $lid -> %{http_code}, " $GW/api/v1/my/courses/$COURSE1/lessons/$lid -H 'X-User-Id: 5b0e8d3a-92c1-4f67-a8d4-3c7e1f2b9a06'
  curl -s -o /dev/null -w "complete -> %{http_code}\n" -X POST $GW/api/v1/my/courses/$COURSE1/lessons/$lid/complete -H 'X-User-Id: 5b0e8d3a-92c1-4f67-a8d4-3c7e1f2b9a06'
done
echo "Прогресс:"; curl -s $GW/api/v1/my/courses/$COURSE1/progress -H 'X-User-Id: 5b0e8d3a-92c1-4f67-a8d4-3c7e1f2b9a06'; echo

echo "=== 7. Сбой: оплата отклонена -> CANCELLED ==="
ENR3=$(curl -s -X POST $GW/api/v1/enrollments -H 'Content-Type: application/json' -H 'X-User-Id: 6b0e8d3a-92c1-4f67-a8d4-3c7e1f2b9a07' -H 'Idempotency-Key: 9f0c1a2b-0000-4000-8000-000000000002' -d "{\"courseId\":\"$COURSE1\"}")
EID3=$(echo "$ENR3" | json id)
PID3=$(echo "$ENR3" | json paymentUrl | sed 's|.*/||')
curl -s -o /dev/null -w 'webhook CHARGE FAILED -> %{http_code}\n' -X POST $PAY/webhooks/payment-gateway -H 'Content-Type: application/json' -d "{\"gatewayTransactionId\":\"gw-tx-demo-2\",\"operation\":\"CHARGE\",\"status\":\"FAILED\",\"paymentId\":\"$PID3\",\"amount\":4990,\"currency\":\"RUB\"}"
sleep 2
echo "Статус student-2 (uuid ...a07): $(curl -s $GW/api/v1/enrollments/$EID3 -H 'X-User-Id: 6b0e8d3a-92c1-4f67-a8d4-3c7e1f2b9a07' | json status)"

echo "=== 8. Неопубликованный курс -> 404 ==="
curl -s -o /dev/null -w 'enroll draft -> %{http_code}\n' -X POST $GW/api/v1/enrollments -H 'Content-Type: application/json' -H 'X-User-Id: 7b0e8d3a-92c1-4f67-a8d4-3c7e1f2b9a08' -H 'Idempotency-Key: 9f0c1a2b-0000-4000-8000-000000000003' -d "{\"courseId\":\"$COURSE_DRAFT\"}"

echo "=== 9. Возврат -> REFUNDED + отзыв доступа ==="
ENR4=$(curl -s -X POST $GW/api/v1/enrollments -H 'Content-Type: application/json' -H 'X-User-Id: 8b0e8d3a-92c1-4f67-a8d4-3c7e1f2b9a09' -H 'Idempotency-Key: 9f0c1a2b-0000-4000-8000-000000000004' -d "{\"courseId\":\"$COURSE2\"}")
EID4=$(echo "$ENR4" | json id)
PID4=$(echo "$ENR4" | json paymentUrl | sed 's|.*/||')
curl -s -o /dev/null -w 'webhook success -> %{http_code}\n' -X POST $PAY/webhooks/payment-gateway -H 'Content-Type: application/json' -d "{\"gatewayTransactionId\":\"gw-tx-demo-3\",\"operation\":\"CHARGE\",\"status\":\"SUCCEEDED\",\"paymentId\":\"$PID4\",\"amount\":7990,\"currency\":\"RUB\"}"
sleep 2
echo "Активирован: $(curl -s $GW/api/v1/enrollments/$EID4 -H 'X-User-Id: 8b0e8d3a-92c1-4f67-a8d4-3c7e1f2b9a09' | json status)"
curl -s -o /dev/null -w 'refund -> %{http_code}\n' -X POST $GW/api/v1/enrollments/$EID4/refund -H 'X-User-Id: 8b0e8d3a-92c1-4f67-a8d4-3c7e1f2b9a09' -H 'Idempotency-Key: 9f0c1a2b-0000-4000-8000-000000000005' -H 'Content-Type: application/json' -d '{"reason":"Курс не подошёл"}'
sleep 2
echo "После возврата: $(curl -s $GW/api/v1/enrollments/$EID4 -H 'X-User-Id: 8b0e8d3a-92c1-4f67-a8d4-3c7e1f2b9a09' | json status)"
echo -n "Доступ student-4 (403 = отозван): "
curl -s -o /dev/null -w '%{http_code}\n' $GW/api/v1/my/courses/$COURSE2/progress -H 'X-User-Id: 8b0e8d3a-92c1-4f67-a8d4-3c7e1f2b9a09'

echo "=== 10. Письма notification-service ==="
curl -s ${NOTIFICATION_URL:-http://localhost:8086}/internal/v1/messages | node -e "let d='';process.stdin.on('data',c=>d+=c).on('end',()=>{JSON.parse(d).forEach(m=>console.log(m.template,'->',m.recipientId))})"

echo "=== 11. Брокер: события по топикам ==="
curl -s $BUS/events | node -e "let d='';process.stdin.on('data',c=>d+=c).on('end',()=>{const o=JSON.parse(d);Object.entries(o).forEach(([t,ms])=>console.log(t+': '+ms.map(m=>m.envelope.eventType).join(', ')))})"
echo -n "DLQ: "; curl -s $BUS/dlq
echo "=== DEMO DONE ==="
