# GitOps Microservice Example

## Weather forecast (MS Example) to show  dotnet


`GET /weatherforecast` reads a random station's latest observation from MySQL,
logs the request to `forecast_requests`, and returns a forecast. It needs the
`weather` database (see `supreme-doodle/k8s/base/mysql/initdb.sql`), configured
via `DB_HOST`/`DB_PORT`/`DB_NAME`/`DB_USER`/`DB_PASSWORD`. `SLOW_QUERY_PCT`
(default 100) sets the % of requests that also run a deliberately slow query.
`REPORT_LOCK_PCT` (default 2) sets the % of requests that lock `forecast_requests`
for `REPORT_LOCK_SECONDS` (default 30), blocking other requests' inserts.
