using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

// Docker-Healthcheck: "dotnet MesseApi.dll --healthcheck" fragt /health ab (im Image gibt es kein curl)
if (args.Contains("--healthcheck"))
{
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
    try
    {
        var antwort = await http.GetAsync("http://localhost:8080/health");
        return antwort.IsSuccessStatusCode ? 0 : 1;
    }
    catch
    {
        return 1;
    }
}

var builder = WebApplication.CreateBuilder(args);

// 100 Kunden sind ca. 40 KB, größere Anfragen werden mit 413 abgelehnt
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 1_000_000);

var app = builder.Build();
var log = app.Logger;

// =====================================================================
// Datenbank: SQLite-Datei, in Docker auf dem Volume /data
// =====================================================================

var ordner = app.Configuration["DATEN_ORDNER"] ?? app.Environment.ContentRootPath;
var verbindung = new SqliteConnectionStringBuilder { DataSource = Path.Combine(ordner, "messe.db") }.ToString();
var schreibSperre = new SemaphoreSlim(1, 1); // Syncs mehrerer Stationen nacheinander schreiben

SqliteConnection Oeffnen()
{
    var db = new SqliteConnection(verbindung);
    db.Open();
    return db;
}

using (var db = Oeffnen())
{
    var befehl = db.CreateCommand();
    befehl.CommandText = """
        CREATE TABLE IF NOT EXISTS customers (
            id                 TEXT PRIMARY KEY,
            lastname           TEXT NOT NULL,
            prename            TEXT NOT NULL,
            street             TEXT NOT NULL,
            house_number       TEXT NOT NULL,
            zip_code           TEXT NOT NULL,
            city               TEXT NOT NULL,
            companyname        TEXT,
            coupon             TEXT NOT NULL UNIQUE,
            register_timestamp TEXT NOT NULL,
            station            TEXT NOT NULL,
            received_at        TEXT NOT NULL
        );
        """;
    befehl.ExecuteNonQuery();
}

List<KundeDb> KundenLesen(string bedingung = "", string? parameter = null)
{
    using var db = Oeffnen();
    var befehl = db.CreateCommand();
    befehl.CommandText = $"""
        SELECT id, lastname, prename, street, house_number, zip_code, city, companyname,
               coupon, register_timestamp, station, received_at
        FROM customers {bedingung} ORDER BY register_timestamp
        """;
    if (parameter is not null) befehl.Parameters.AddWithValue("$p", parameter);

    var liste = new List<KundeDb>();
    using var leser = befehl.ExecuteReader();
    while (leser.Read())
    {
        liste.Add(new KundeDb(leser.GetString(0), leser.GetString(1), leser.GetString(2),
            leser.GetString(3), leser.GetString(4), leser.GetString(5), leser.GetString(6),
            leser.IsDBNull(7) ? null : leser.GetString(7), leser.GetString(8),
            leser.GetString(9), leser.GetString(10), leser.GetString(11)));
    }
    return liste;
}

var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
var protokoll = new List<Aufruf>();

// =====================================================================
// Middleware
// =====================================================================

// Unerwartete Fehler: 500 mit kurzer Meldung statt leerem Body
app.UseExceptionHandler(fehler => fehler.Run(context =>
    context.Response.WriteAsJsonAsync(new { error = "Interner Serverfehler" })));

// Aufrufe für die Übersichtsseite mitschreiben, ohne Kundendaten
app.Use(async (context, next) =>
{
    await next();
    if (!context.Request.Path.StartsWithSegments("/customers")) return;

    lock (protokoll)
    {
        protokoll.Insert(0, new Aufruf(DateTime.UtcNow, context.Request.Method, context.Request.Path,
            context.Response.StatusCode, context.Items["info"] as string ?? ""));
        if (protokoll.Count > 50) protokoll.RemoveAt(50);
    }
});

// API-Schlüssel prüfen: Header "X-Api-Key" muss zur Umgebungsvariable API_KEY passen.
// Ohne API_KEY (lokal in Visual Studio) ist kein Schlüssel nötig.
var apiKey = app.Configuration["API_KEY"];

app.Use(async (context, next) =>
{
    var geschuetzt = context.Request.Path.StartsWithSegments("/customers")
                  || context.Request.Path.StartsWithSegments("/uebersicht");

    if (geschuetzt && !string.IsNullOrEmpty(apiKey)
        && !CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(context.Request.Headers["X-Api-Key"].ToString()),
            Encoding.UTF8.GetBytes(apiKey)))
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await context.Response.WriteAsJsonAsync(new { error = "API-Key fehlt oder ist falsch" });
        return;
    }

    await next();
});

app.UseDefaultFiles(); // Übersichtsseite wwwroot/index.html unter "/"
app.UseStaticFiles();

// =====================================================================
// POST /customers/sync  (Vertrag siehe Handoff)
// =====================================================================

app.MapPost("/customers/sync", async (HttpContext context) =>
{
    SyncAnfrage? anfrage;
    try
    {
        anfrage = await JsonSerializer.DeserializeAsync<SyncAnfrage>(context.Request.Body, json);
    }
    catch (JsonException)
    {
        return Fehler(400, "Body ist kein gültiges JSON oder hat die falsche Struktur");
    }
    catch (BadHttpRequestException)
    {
        return Fehler(413, "Request ist zu groß");
    }

    if (anfrage is null || string.IsNullOrWhiteSpace(anfrage.Station) || anfrage.Station.Length > 20)
        return Fehler(400, "Feld 'station' fehlt oder ist ungültig");
    if (anfrage.Customers is null || anfrage.Customers.Count == 0)
        return Fehler(400, "Feld 'customers' fehlt oder ist leer");
    if (anfrage.Customers.Count > 100)
        return Fehler(400, $"Höchstens 100 Kunden pro Request erlaubt, gesendet: {anfrage.Customers.Count}");

    var station = anfrage.Station.Trim();
    var abgelehnt = new List<Ablehnung>();
    var kandidaten = new List<(string GesendeteId, KundeDb Kunde)>();

    foreach (var c in anfrage.Customers)
    {
        var grund = Pruefen(c, station, out var kunde);
        if (grund is null) kandidaten.Add((c!.Id!, kunde!));
        else abgelehnt.Add(new Ablehnung(c?.Id, grund));
    }

    var gespeichert = new List<string>();
    await schreibSperre.WaitAsync();
    try
    {
        using var db = Oeffnen();
        using var tx = db.BeginTransaction();

        foreach (var (gesendeteId, k) in kandidaten)
        {
            // Idempotenz: schon vorhandene IDs nicht neu anlegen, aber bestätigen
            var pruefung = db.CreateCommand();
            pruefung.CommandText = "SELECT 1 FROM customers WHERE id = $id";
            pruefung.Parameters.AddWithValue("$id", k.Id);
            if (pruefung.ExecuteScalar() is not null)
            {
                if (!gespeichert.Contains(gesendeteId)) gespeichert.Add(gesendeteId);
                continue;
            }

            var einfuegen = db.CreateCommand();
            einfuegen.CommandText = """
                INSERT INTO customers (id, lastname, prename, street, house_number, zip_code, city,
                                       companyname, coupon, register_timestamp, station, received_at)
                VALUES ($id, $lastname, $prename, $street, $houseNumber, $zipCode, $city,
                        $companyname, $coupon, $registerTimestamp, $station, $receivedAt)
                """;
            einfuegen.Parameters.AddWithValue("$id", k.Id);
            einfuegen.Parameters.AddWithValue("$lastname", k.Lastname);
            einfuegen.Parameters.AddWithValue("$prename", k.Prename);
            einfuegen.Parameters.AddWithValue("$street", k.Street);
            einfuegen.Parameters.AddWithValue("$houseNumber", k.HouseNumber);
            einfuegen.Parameters.AddWithValue("$zipCode", k.ZipCode);
            einfuegen.Parameters.AddWithValue("$city", k.City);
            einfuegen.Parameters.AddWithValue("$companyname", (object?)k.Companyname ?? DBNull.Value);
            einfuegen.Parameters.AddWithValue("$coupon", k.Coupon);
            einfuegen.Parameters.AddWithValue("$registerTimestamp", k.RegisterTimestamp);
            einfuegen.Parameters.AddWithValue("$station", k.Station);
            einfuegen.Parameters.AddWithValue("$receivedAt", k.ReceivedAt);

            try
            {
                einfuegen.ExecuteNonQuery();
                gespeichert.Add(gesendeteId);
            }
            catch (SqliteException e) when (e.SqliteErrorCode == 19) // UNIQUE: Coupon gehört schon zu anderer ID
            {
                abgelehnt.Add(new Ablehnung(gesendeteId, "Coupon ist bereits einem anderen Kunden zugeordnet"));
            }
        }

        tx.Commit(); // erst danach dürfen IDs als angenommen gemeldet werden
    }
    finally
    {
        schreibSperre.Release();
    }

    foreach (var a in abgelehnt)
        log.LogWarning("Station {Station}: Kunde {Id} abgelehnt: {Grund}", station, a.Id ?? "(ohne ID)", a.Reason);
    log.LogInformation("Sync Station {Station}: {Empfangen} empfangen, {Angenommen} angenommen, {Abgelehnt} abgelehnt",
        station, anfrage.Customers.Count, gespeichert.Count, abgelehnt.Count);
    context.Items["info"] = $"Station {station}: {anfrage.Customers.Count} empfangen, " +
                            $"{gespeichert.Count} angenommen, {abgelehnt.Count} abgelehnt";

    return Results.Ok(new { acceptedIds = gespeichert, rejected = abgelehnt });

    IResult Fehler(int status, string meldung)
    {
        context.Items["info"] = meldung;
        return Results.Json(new { error = meldung }, statusCode: status);
    }
});

// Prüft einen Datensatz. Gibt den Ablehnungsgrund zurück oder null, wenn alles passt.
static string? Pruefen(KundeSync? c, string station, out KundeDb? kunde)
{
    kunde = null;
    if (c is null) return "Eintrag ist leer";
    if (!Guid.TryParse(c.Id, out var id)) return "id fehlt oder ist keine GUID";

    var pflicht = new (string Name, string? Wert)[]
    {
        ("lastname", c.Lastname), ("prename", c.Prename), ("street", c.Street),
        ("houseNumber", c.HouseNumber), ("zipCode", c.ZipCode), ("city", c.City),
        ("coupon", c.Coupon), ("registerTimestamp", c.RegisterTimestamp)
    };
    foreach (var (name, wert) in pflicht)
    {
        if (string.IsNullOrWhiteSpace(wert)) return $"Pflichtfeld '{name}' fehlt";
        if (wert.Length > 200) return $"Feld '{name}' ist zu lang";
    }
    if (c.Companyname?.Length > 200) return "Feld 'companyname' ist zu lang";

    if (!DateTime.TryParse(c.RegisterTimestamp, CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var zeitpunkt))
        return "registerTimestamp ist kein gültiges Datum";

    kunde = new KundeDb(
        id.ToString(), c.Lastname!.Trim(), c.Prename!.Trim(), c.Street!.Trim(), c.HouseNumber!.Trim(),
        c.ZipCode!.Trim(), c.City!.Trim(),
        string.IsNullOrWhiteSpace(c.Companyname) ? null : c.Companyname.Trim(),
        c.Coupon!.Trim(), zeitpunkt.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'"),
        station, DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'"));
    return null;
}

// =====================================================================
// Weitere Endpunkte
// =====================================================================

// Healthcheck ohne Auth: prüft auch, ob die Datenbank lesbar ist
app.MapGet("/health", () =>
{
    using var db = Oeffnen();
    var befehl = db.CreateCommand();
    befehl.CommandText = "SELECT COUNT(*) FROM customers";
    befehl.ExecuteScalar();
    return Results.Ok(new { status = "ok" });
});

// Export aller Kunden für die Auswertung: JSON, oder CSV mit ?format=csv
app.MapGet("/customers", (string? format) =>
{
    var kunden = KundenLesen();
    if (format != "csv") return Results.Ok(kunden);

    // Semikolon und BOM, damit Excel (deutsch) Spalten und Umlaute richtig erkennt
    var csv = new StringBuilder("﻿");
    csv.AppendLine("id;lastname;prename;street;houseNumber;zipCode;city;companyname;coupon;registerTimestamp;station;receivedAt");
    foreach (var k in kunden)
    {
        csv.AppendLine(string.Join(';', new[] { k.Id, k.Lastname, k.Prename, k.Street, k.HouseNumber,
            k.ZipCode, k.City, k.Companyname, k.Coupon, k.RegisterTimestamp, k.Station, k.ReceivedAt }.Select(Csv)));
    }
    return Results.File(Encoding.UTF8.GetBytes(csv.ToString()), "text/csv; charset=utf-8", "kunden.csv");
});

// Gutschein prüfen, z. B. bei der Einlösung am Stand
app.MapGet("/customers/coupon/{code}", (string code) =>
{
    var treffer = KundenLesen("WHERE coupon = $p", code.Trim());
    return treffer.Count == 0
        ? Results.NotFound(new { error = "Gutscheincode unbekannt" })
        : Results.Ok(treffer[0]);
});

// Daten für die Übersichtsseite
app.MapGet("/uebersicht", () =>
{
    lock (protokoll) return Results.Ok(new { kunden = KundenLesen(), protokoll = protokoll.ToList() });
});

app.Run();
return 0;

// Feld für CSV maskieren; führende = + - @ entschärfen, damit Excel keine Formeln ausführt
static string Csv(string? wert)
{
    if (wert is null) return "";
    if (wert.Length > 0 && "=+-@\t\r".Contains(wert[0])) wert = "'" + wert;
    return "\"" + wert.Replace("\"", "\"\"") + "\"";
}

// =====================================================================
// Datenmodelle
// =====================================================================

// Wie vom Client gesendet. Alles als Text, damit ein fehlerhafter Datensatz
// nur diesen einen Kunden betrifft und nicht den ganzen Request.
record SyncAnfrage(string? Station, List<KundeSync?>? Customers);

record KundeSync(
    string? Id, string? Lastname, string? Prename, string? Street, string? HouseNumber,
    string? ZipCode, string? City, string? Companyname, string? Coupon, string? RegisterTimestamp);

// Wie in der Datenbank gespeichert
record KundeDb(
    string Id, string Lastname, string Prename, string Street, string HouseNumber,
    string ZipCode, string City, string? Companyname, string Coupon, string RegisterTimestamp,
    string Station, string ReceivedAt);

record Ablehnung(string? Id, string Reason);

record Aufruf(DateTime Zeit, string Methode, string Pfad, int Status, string Info);
