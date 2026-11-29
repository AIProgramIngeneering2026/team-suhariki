$ErrorActionPreference = 'Stop'
Push-Location (Join-Path $PSScriptRoot '..')
# Unique Compose project. Only this run's temporary volume is removed.
$name = 'p4test' + [guid]::NewGuid().ToString('N')
$previous = @($env:DB_PASSWORD,$env:JWT_SECRET,$env:API_PORT)
$env:DB_PASSWORD = [guid]::NewGuid().ToString('N')
$env:JWT_SECRET = [guid]::NewGuid().ToString('N')
$env:API_PORT = '0'
$standalone = Get-Command docker-compose -ErrorAction SilentlyContinue
function Compose {
    if ($standalone) { & $standalone -p $name -f compose.yaml -f tests/compose.test.yaml @args }
    else { docker compose -p $name -f compose.yaml -f tests/compose.test.yaml @args }
    if ($LASTEXITCODE -ne 0) { throw "Docker Compose завершился с кодом $LASTEXITCODE" }
}
function Install-TestSql($file) {
    $sql = Get-Content -Raw -Encoding utf8 $file
    if ($standalone) { $sql | & $standalone -p $name exec -T db psql -v ON_ERROR_STOP=1 -U bookings }
    else { $sql | docker compose -p $name exec -T db psql -v ON_ERROR_STOP=1 -U bookings }
    if ($LASTEXITCODE) { throw "Ошибка выполнения SQL из $file" }
}
try {
    Compose build api api-tests
    Compose run --rm core-tests
    Compose up -d api
    Compose run --rm api-tests ready
    Install-TestSql tests/history-failure.sql
    if ($LASTEXITCODE) { throw "Не удалось установить тестовый триггер" }
    Compose run --rm api-tests
    Compose restart api
    Compose run --rm api-tests restart
    Install-TestSql tests/assert-p4.sql
    if ($LASTEXITCODE) { throw "Проверка истории или миграции не прошла" }
} finally {
    try { Compose down -v } finally {
        $env:DB_PASSWORD,$env:JWT_SECRET,$env:API_PORT = $previous
        Pop-Location
    }
}


