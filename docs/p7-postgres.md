# Проверка переноса и восстановления PostgreSQL

Из корня выполните `python tests/p7.py`. Требуются Python 3.10+ и Docker Compose.
[Сценарий](../tests/p7.py) проверяет сначала запуск с пустым томом, затем перенос.
Он назначает случайное имя проекта и порт, работает со своей копией исходников и удаляет свои тома.
Ниже разобраны команды внутри этого сценария. Не восстанавливайте дамп поверх рабочей базы.

## Два экземпляра

`legacy` — PostgreSQL 15 со схемой P6, `db` — PostgreSQL 16 с новым томом.
На этапе переноса префикс `dc` в примере Bash обозначает Compose в том же изолированном проекте.
Функция `migrate()` выполняет SQL миграций 001 и 002, регистрирует обе версии и создаёт
синтетическую подтверждённую бронь на следующую неделю, две записи истории, ключ повтора
и запись в очереди. Никакие пользовательские документы не используются.

```bash
dc() { docker compose -f compose.yaml -f tests/compose.p7.yaml "$@"; }
dc up -d --wait legacy db
# Здесь migrate() загружает схему P6 и тестовую Job через psql.
dc exec -T legacy psql -U bookings -c 'SELECT id FROM bookings'
dc exec -T legacy pg_dump -U bookings --no-owner --no-acl bookings |
  dc exec -T db psql -X -v ON_ERROR_STOP=1 -U bookings
dc stop legacy
python start.py
dc exec -T db psql -U bookings -c 'SELECT version FROM schema_versions ORDER BY version'
```

Скрипт передаёт дамп байтами и проверяет код возврата каждой команды. При запуске приложение
пропускает уже зарегистрированные миграции и выполняет 003. У старой брони
`creation_request_id` остаётся NULL. ID запроса создания до P7 неизвестен.
Сценарий формирует временный JWT владельца и запрашивает `GET /api/bookings/{id}`.
Сверяются HTTP 200, UUID, состояние `confirmed`, начало интервала и число записей истории.
После возврата БД повторный GET должен дать тот же объект.

## Отказ БД после запуска

На собственном локальном стенде с тестовыми данными команды можно повторить вручную.
Для проверки процесса сравните все три поля inspect на каждом шаге.

```bash
probe() {
  curl -i http://127.0.0.1:8080/health/ready
  curl -i http://127.0.0.1:8080/health/live
  docker inspect -f '{{.Id}} {{.State.StartedAt}} {{.RestartCount}}' "$(docker compose ps -q api)"
}
probe
docker compose stop db
probe
docker compose start db
# Дождитесь готовности PostgreSQL и повторите проверку.
probe
```

Ожидаются пары ready/live 200/200, 503/200, 200/200 при неизменных ID контейнера,
StartedAt и RestartCount. Автоматический тест сохраняет фактические ответы в `p7-results.md`.
