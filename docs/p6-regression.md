# P6. Квитанция относится к другому уведомлению

Вызов `POST /v1/notifications` передаёт ключ события
`11111111-1111-4111-8111-111111111111`. Fake возвращает HTTP 202,
`Content-Type: application/json; charset=utf-8`, непустой `X-Request-Id` и тело

```json
{"accepted":true,"notificationId":"22222222-2222-4222-8222-222222222222"}
```

```gherkin
Feature: Подтверждение приёма уведомления о брони
  Scenario: Шлюз прислал квитанцию для другого события
    Given в очереди есть уведомление о подтверждённой брони
    And fake отвечает 202 с корректными заголовками и accepted=true
    When адаптер получает notificationId, отличный от Idempotency-Key
    Then он возвращает InvalidReceipt
    And уведомление не считается принятым шлюзом
```

## Воспроизведение

На .NET SDK 8.0.408 выполнена одна и та же проверка до и после добавления
`|| received != item.Id` в условие отказа в файле
[NotificationAdapter.cs](../src/ResourceBooking.Api/Notifications/NotificationAdapter.cs).
Для воспроизведения в отдельной копии без локальных правок уберите только эту часть условия,
запустите тест, верните сравнение и повторите тест. Сначала выполните
`dotnet restore tests/ResourceBooking.Notifications.Tests`.

```sh
dotnet test tests/ResourceBooking.Notifications.Tests --filter FullyQualifiedName~Receipt_for_another_notification_is_rejected --no-restore -m:1 --disable-build-servers
```

До исправления адаптер проверял только формат UUID. Фрагмент вывода, код выхода 1.

```text
   Assert.Equal() Failure: Values differ
Expected: InvalidReceipt
Actual:   Accepted
Failed!  - Failed:     1, Passed:     0, Skipped:     0, Total:     1, Duration: < 1 ms - ResourceBooking.Notifications.Tests.dll (net8.0)
```

После исправления [тест](../tests/ResourceBooking.Notifications.Tests/ContractTests.cs)
получил InvalidReceipt. Фрагмент вывода, код выхода 0.

```text
Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: < 1 ms - ResourceBooking.Notifications.Tests.dll (net8.0)
```
