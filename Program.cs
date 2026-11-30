using MySqlConnector;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
// Learn more about configuring Swagger/OpenAPI at https://aka.ms/aspnetcore/swashbuckle
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var app = builder.Build();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

static string Env(string name, string fallback) => Environment.GetEnvironmentVariable(name) ?? fallback;

var connString = new MySqlConnectionStringBuilder
{
    Server   = Env("DB_HOST", "mysql"),
    Port     = uint.Parse(Env("DB_PORT", "3306")),
    Database = Env("DB_NAME", "weather"),
    UserID   = Env("DB_USER", "doodle"),
    Password = Env("DB_PASSWORD", "doodle"),
}.ConnectionString;
var shard = Env("SHARD", "na");
// % of requests that also run the deliberately slow "anomaly" query (full scan + correlated subquery).
var slowQueryPct = int.Parse(Env("SLOW_QUERY_PCT", "100"));  // mutable at runtime via /admin/config
// % of requests that hold a lock on forecast_requests for REPORT_LOCK_SECONDS, blocking other requests' INSERTs.
var reportLockPct = int.Parse(Env("REPORT_LOCK_PCT", "2"));  // mutable at runtime via /admin/config
var reportLockSeconds = int.Parse(Env("REPORT_LOCK_SECONDS", "30"));

// Runtime fault-injection knobs, driven by the demo UI. Not persisted.
app.MapGet("/admin/config", () => new Dictionary<string, int> { ["SLOW_QUERY_PCT"] = slowQueryPct, ["REPORT_LOCK_PCT"] = reportLockPct });
app.MapPost("/admin/config", (Dictionary<string, int> body) =>
{
    if (body.TryGetValue("SLOW_QUERY_PCT", out var s)) slowQueryPct = s;
    if (body.TryGetValue("REPORT_LOCK_PCT", out var l)) reportLockPct = l;
    return new Dictionary<string, int> { ["SLOW_QUERY_PCT"] = slowQueryPct, ["REPORT_LOCK_PCT"] = reportLockPct };
});

// Optional ?station=KSEA picks a station; ?slow=true forces the slow anomaly query.
app.MapGet("/weatherforecast", async (ILogger<Program> log, string? station, bool? slow) =>
{
    await using var conn = new MySqlConnection(connString);
    await conn.OpenAsync();

    // Pick a station (ORDER BY RAND() on purpose: a classic query-analysis talking point).
    int stationId; string code, city;
    await using (var cmd = new MySqlCommand(
        station is null
            ? "SELECT id, code, city FROM stations ORDER BY RAND() LIMIT 1"
            : "SELECT id, code, city FROM stations WHERE code = @code", conn))
    {
        if (station is not null) cmd.Parameters.AddWithValue("@code", station);
        await using var r = await cmd.ExecuteReaderAsync();
        if (!await r.ReadAsync()) return Results.NotFound($"unknown station {station}");
        (stationId, code, city) = (r.GetInt32(0), r.GetString(1), r.GetString(2));
    }

    // Most recent observation for that station.
    DateTime observedAt; decimal currentC; string summary;
    await using (var cmd = new MySqlCommand(
        "SELECT observed_at, temperature_c, summary FROM observations " +
        "WHERE station_id = @station ORDER BY observed_at DESC LIMIT 1", conn))
    {
        cmd.Parameters.AddWithValue("@station", stationId);
        await using var r = await cmd.ExecuteReaderAsync();
        await r.ReadAsync();
        (observedAt, currentC, summary) = (r.GetDateTime(0), r.GetDecimal(1), r.GetString(2));
    }

    // 24h high / low leading up to it.
    decimal lowC, highC;
    await using (var cmd = new MySqlCommand(
        "SELECT MIN(temperature_c), MAX(temperature_c) FROM observations " +
        "WHERE station_id = @station AND observed_at > TIMESTAMPADD(HOUR, -24, @observedAt)", conn))
    {
        cmd.Parameters.AddWithValue("@station", stationId);
        cmd.Parameters.AddWithValue("@observedAt", observedAt);
        await using var r = await cmd.ExecuteReaderAsync();
        await r.ReadAsync();
        (lowC, highC) = (r.GetDecimal(0), r.GetDecimal(1));
    }

    if (slow == true || Random.Shared.Next(100) < slowQueryPct)
    {
        await using var cmd = new MySqlCommand(
            "SELECT COUNT(*) FROM observations o1 " +
            "WHERE o1.station_id = @station " +
            "AND o1.temperature_c > (SELECT AVG(o2.temperature_c) + 5 FROM observations o2 WHERE o2.summary = o1.summary)", conn);
        cmd.Parameters.AddWithValue("@station", stationId);
        var anomalies = await cmd.ExecuteScalarAsync();
        log.LogWarning("[weather] ran slow anomaly scan for {Code}: {Anomalies} anomalies", code, anomalies);
    }

    if (Random.Shared.Next(100) < reportLockPct)
    {
        // Simulates a reporting job holding locks: locks the last hour of forecast_requests, including the gap
        // after the newest row under REPEATABLE READ, so every request's INSERT below waits until commit.
        log.LogWarning("[weather] holding report lock on forecast_requests for {Seconds}s", reportLockSeconds);
        await using var tx = await conn.BeginTransactionAsync();
        await using (var cmd = new MySqlCommand(
            "SELECT COUNT(*) FROM forecast_requests WHERE requested_at >= NOW(3) - INTERVAL 1 HOUR FOR UPDATE", conn, tx))
        {
            await cmd.ExecuteScalarAsync();
        }
        await using (var cmd = new MySqlCommand("SELECT SLEEP(@seconds)", conn, tx))
        {
            cmd.Parameters.AddWithValue("@seconds", reportLockSeconds);
            await cmd.ExecuteScalarAsync();
        }
        await tx.CommitAsync();
        log.LogWarning("[weather] released report lock");
    }

    // Tomorrow's "forecast" is today's reading with a bit of drift.
    var forecastC = (int)Math.Round(currentC) + Random.Shared.Next(-3, 4);

    await using (var cmd = new MySqlCommand(
        "INSERT INTO forecast_requests (service, shard, station_id, temperature_c, summary) " +
        "VALUES (@service, @shard, @station, @temp, @summary)", conn))
    {
        cmd.Parameters.AddWithValue("@service", "weather-dotnet");
        cmd.Parameters.AddWithValue("@shard", shard);
        cmd.Parameters.AddWithValue("@station", stationId);
        cmd.Parameters.AddWithValue("@temp", forecastC);
        cmd.Parameters.AddWithValue("@summary", summary);
        await cmd.ExecuteNonQueryAsync();
    }

    log.LogInformation("[weather] request served by weather (.NET): {Code} {City} {TempC}C {Summary}", code, city, forecastC, summary);
    return Results.Ok(new[]
    {
        new WeatherForecast(
            DateOnly.FromDateTime(DateTime.Now.AddDays(1)), forecastC, summary,
            code, city, observedAt, currentC, lowC, highC)
    });
})
.WithName("GetWeatherForecast")
.WithOpenApi();

app.Urls.Add("http://0.0.0.0:5100");
app.Run();

record WeatherForecast(
    DateOnly Date, int TemperatureC, string? Summary,
    string Station, string City, DateTime ObservedAt, decimal CurrentC, decimal Low24hC, decimal High24hC)
{
    public int TemperatureF => 32 + (int)(TemperatureC / 0.5556);
}
