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

// 100 Kunden sind ca. 50 KB, größere Anfragen werden mit 413 abgelehnt
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 1_000_000);

var app = builder.Build();
var log = app.Logger;

// =====================================================================
// Datenbank: SQLite-Datei, in Docker auf dem Volume /data
// =====================================================================

var ordner = app.Configuration["DATEN_ORDNER"] ?? app.Environment.ContentRootPath;
var verbindung = new SqliteConnectionStringBuilder
{
    DataSource = Path.Combine(ordner, "messe.db"),
    ForeignKeys = true // Fremdschlüssel in kunden_interesse prüfen
}.ToString();
var schreibSperre = new SemaphoreSlim(1, 1); // Syncs mehrerer Stationen nacheinander schreiben

SqliteConnection Oeffnen()
{
    var db = new SqliteConnection(verbindung);
    db.Open();
    return db;
}

void Ausfuehren(SqliteConnection db, string sql, params (string Name, object? Wert)[] parameter)
{
    var befehl = db.CreateCommand();
    befehl.CommandText = sql;
    foreach (var (name, wert) in parameter) befehl.Parameters.AddWithValue(name, wert ?? DBNull.Value);
    befehl.ExecuteNonQuery();
}

using (var db = Oeffnen())
using (var tx = db.BeginTransaction())
{
    Ausfuehren(db, """
        CREATE TABLE IF NOT EXISTS kunden (
            kunden_id      TEXT PRIMARY KEY,
            nachname       TEXT NOT NULL,
            vorname        TEXT NOT NULL,
            strasse        TEXT NOT NULL,
            hausnummer     TEXT NOT NULL,
            plz            TEXT NOT NULL,
            ort            TEXT NOT NULL,
            firmen_id      TEXT,
            firmenname     TEXT,
            gutscheincode  TEXT NOT NULL UNIQUE,
            registriert_am TEXT NOT NULL,
            station        TEXT NOT NULL,
            received_at    TEXT NOT NULL
        );

        -- ID kommt vom Client, daher kein AUTOINCREMENT
        CREATE TABLE IF NOT EXISTS produktgruppen (
            produktgruppen_id INTEGER PRIMARY KEY,
            bezeichnung       TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS kunden_interesse (
            kunden_id         TEXT    NOT NULL REFERENCES kunden (kunden_id),
            produktgruppen_id INTEGER NOT NULL REFERENCES produktgruppen (produktgruppen_id),
            PRIMARY KEY (kunden_id, produktgruppen_id)
        );

        -- Auf allen Clients fest vergebene Produktgruppen
        INSERT OR IGNORE INTO produktgruppen (produktgruppen_id, bezeichnung) VALUES
            (1, 'Hardware'), (2, 'Software'), (3, 'Netzwerktechnik'),
            (4, 'IT-Sicherheit'), (5, 'Cloud-Lösungen'), (6, 'IT-Service & Support');
        """);

    // Einmalige Übernahme aus der alten Tabelle "customers" (Version vor dem Handoff-Update)
    var alt = db.CreateCommand();
    alt.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'customers'";
    if ((long)alt.ExecuteScalar()! > 0)
    {
        Ausfuehren(db, """
            INSERT OR IGNORE INTO kunden
            SELECT id, lastname, prename, street, house_number, zip_code, city, NULL, companyname,
                   coupon, register_timestamp, station, received_at
            FROM customers;
            DROP TABLE customers;
            """);
        log.LogInformation("Alte Tabelle customers in kunden übernommen");
    }

    tx.Commit();
}

List<KundeExport> KundenLesen(string bedingung = "", string? parameter = null)
{
    using var db = Oeffnen();

    var befehl = db.CreateCommand();
    befehl.CommandText = $"""
        SELECT kunden_id, nachname, vorname, strasse, hausnummer, plz, ort, firmen_id, firmenname,
               gutscheincode, registriert_am, station, received_at
        FROM kunden {bedingung} ORDER BY registriert_am
        """;
    if (parameter is not null) befehl.Parameters.AddWithValue("$p", parameter);

    var kunden = new List<KundeExport>();
    using (var leser = befehl.ExecuteReader())
    {
        string? Text(int i) => leser.IsDBNull(i) ? null : leser.GetString(i);
        while (leser.Read())
        {
            kunden.Add(new KundeExport(Text(0)!, Text(1)!, Text(2)!, Text(3)!, Text(4)!, Text(5)!, Text(6)!,
                Text(7), Text(8), Text(9)!, Text(10)!, Text(11)!, Text(12)!, new List<Produktgruppe>()));
        }
    }

    // Interessen dazuladen
    var interessen = db.CreateCommand();
    interessen.CommandText = """
        SELECT ki.kunden_id, p.produktgruppen_id, p.bezeichnung
        FROM kunden_interesse ki JOIN produktgruppen p ON p.produktgruppen_id = ki.produktgruppen_id
        ORDER BY p.produktgruppen_id
        """;
    var nachId = kunden.ToDictionary(k => k.Id);
    using (var leser = interessen.ExecuteReader())
    {
        while (leser.Read())
        {
            if (nachId.TryGetValue(leser.GetString(0), out var kunde))
                kunde.ProductGroups.Add(new Produktgruppe(leser.GetInt32(1), leser.GetString(2)));
        }
    }
    return kunden;
}

var json = new JsonSerializerOptions(JsonSerializerDefaults.Web); // unbekannte Felder werden ignoriert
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
    var kandidaten = new List<(string GesendeteId, KundeNeu Kunde)>();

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
            pruefung.CommandText = "SELECT 1 FROM kunden WHERE kunden_id = $id";
            pruefung.Parameters.AddWithValue("$id", k.Id);
            if (pruefung.ExecuteScalar() is not null)
            {
                if (!gespeichert.Contains(gesendeteId)) gespeichert.Add(gesendeteId);
                continue;
            }

            // Kunde und Interessen gemeinsam: scheitert ein Teil, wird nur dieser Kunde zurückgerollt
            tx.Save("kunde");
            try
            {
                Ausfuehren(db, """
                    INSERT INTO kunden (kunden_id, nachname, vorname, strasse, hausnummer, plz, ort,
                                        firmen_id, firmenname, gutscheincode, registriert_am, station, received_at)
                    VALUES ($id, $nachname, $vorname, $strasse, $hausnummer, $plz, $ort,
                            $firmenId, $firmenname, $gutscheincode, $registriertAm, $station, $receivedAt)
                    """,
                    ("$id", k.Id), ("$nachname", k.Lastname), ("$vorname", k.Prename), ("$strasse", k.Street),
                    ("$hausnummer", k.HouseNumber), ("$plz", k.ZipCode), ("$ort", k.City),
                    ("$firmenId", k.CompanyId), ("$firmenname", k.Companyname), ("$gutscheincode", k.Coupon),
                    ("$registriertAm", k.RegisterTimestamp), ("$station", station),
                    ("$receivedAt", DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'")));

                foreach (var (gruppenId, name) in k.ProductGroups)
                {
                    // Unbekannte Produktgruppen anlegen, bekannte mit dem gesendeten Namen aktualisieren
                    if (name is not null)
                        Ausfuehren(db, """
                            INSERT INTO produktgruppen (produktgruppen_id, bezeichnung) VALUES ($gid, $name)
                            ON CONFLICT (produktgruppen_id) DO UPDATE SET bezeichnung = excluded.bezeichnung
                            """, ("$gid", gruppenId), ("$name", name));
                    else
                        Ausfuehren(db, """
                            INSERT OR IGNORE INTO produktgruppen (produktgruppen_id, bezeichnung) VALUES ($gid, $name)
                            """, ("$gid", gruppenId), ("$name", $"Produktgruppe {gruppenId}"));

                    Ausfuehren(db, """
                        INSERT OR IGNORE INTO kunden_interesse (kunden_id, produktgruppen_id) VALUES ($id, $gid)
                        """, ("$id", k.Id), ("$gid", gruppenId));
                }

                tx.Release("kunde");
                gespeichert.Add(gesendeteId);
            }
            catch (SqliteException e) when (e.SqliteErrorCode == 19) // UNIQUE: Gutscheincode gehört zu anderer ID
            {
                tx.Rollback("kunde");
                tx.Release("kunde");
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
static string? Pruefen(KundeSync? c, string station, out KundeNeu? kunde)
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
    if (c.CompanyId?.Length > 100) return "Feld 'companyId' ist zu lang";

    if (!DateTime.TryParse(c.RegisterTimestamp, CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var zeitpunkt))
        return "registerTimestamp ist kein gültiges Datum";

    // Produktgruppen: laut Vertrag als Objekte { id, name }, zur Sicherheit auch als reine ID-Liste
    var gruppen = new Dictionary<int, string?>();
    foreach (var g in c.ProductGroups ?? new())
    {
        if (g?.Id is not > 0) return "productGroups enthält einen Eintrag ohne gültige id";
        if (g.Name?.Length > 100) return "Name einer Produktgruppe ist zu lang";
        gruppen[g.Id.Value] = string.IsNullOrWhiteSpace(g.Name) ? null : g.Name.Trim();
    }
    foreach (var gid in c.ProductGroupIds ?? new())
    {
        if (gid <= 0) return "productGroupIds enthält eine ungültige id";
        gruppen.TryAdd(gid, null);
    }
    if (gruppen.Count > 50) return "Zu viele Produktgruppen";

    static string? Leer(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    kunde = new KundeNeu(
        id.ToString(), c.Lastname!.Trim(), c.Prename!.Trim(), c.Street!.Trim(), c.HouseNumber!.Trim(),
        c.ZipCode!.Trim(), c.City!.Trim(), Leer(c.CompanyId), Leer(c.Companyname), c.Coupon!.Trim(),
        zeitpunkt.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'"),
        gruppen.Select(g => (g.Key, g.Value)).ToList());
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
    befehl.CommandText = "SELECT COUNT(*) FROM kunden";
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
    csv.AppendLine("id;lastname;prename;street;houseNumber;zipCode;city;companyId;companyname;" +
                   "productGroups;coupon;registerTimestamp;station;receivedAt");
    foreach (var k in kunden)
    {
        var gruppen = string.Join(", ", k.ProductGroups.Select(g => g.Name));
        csv.AppendLine(string.Join(';', new[] { k.Id, k.Lastname, k.Prename, k.Street, k.HouseNumber,
            k.ZipCode, k.City, k.CompanyId, k.Companyname, gruppen, k.Coupon, k.RegisterTimestamp,
            k.Station, k.ReceivedAt }.Select(Csv)));
    }
    return Results.File(Encoding.UTF8.GetBytes(csv.ToString()), "text/csv; charset=utf-8", "kunden.csv");
});

// Gutschein prüfen, z. B. bei der Einlösung am Stand
app.MapGet("/customers/coupon/{code}", (string code) =>
{
    var treffer = KundenLesen("WHERE gutscheincode = $p", code.Trim());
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

// Wie vom Client gesendet. Texte als string, damit ein fehlerhafter Datensatz
// nur diesen einen Kunden betrifft und nicht den ganzen Request.
record SyncAnfrage(string? Station, List<KundeSync?>? Customers);

record KundeSync(
    string? Id, string? Lastname, string? Prename, string? Street, string? HouseNumber,
    string? ZipCode, string? City, string? CompanyId, string? Companyname, string? Coupon,
    string? RegisterTimestamp, List<ProduktgruppeSync?>? ProductGroups, List<int>? ProductGroupIds);

record ProduktgruppeSync(int? Id, string? Name);

// Geprüfter Kunde, bereit zum Speichern (Produktgruppen: id, Name oder null)
record KundeNeu(
    string Id, string Lastname, string Prename, string Street, string HouseNumber,
    string ZipCode, string City, string? CompanyId, string? Companyname, string Coupon,
    string RegisterTimestamp, List<(int Id, string? Name)> ProductGroups);

// Ausgabe für Export, Gutscheinprüfung und Übersichtsseite
record KundeExport(
    string Id, string Lastname, string Prename, string Street, string HouseNumber,
    string ZipCode, string City, string? CompanyId, string? Companyname, string Coupon,
    string RegisterTimestamp, string Station, string ReceivedAt, List<Produktgruppe> ProductGroups);

record Produktgruppe(int Id, string Name);

record Ablehnung(string? Id, string Reason);

record Aufruf(DateTime Zeit, string Methode, string Pfad, int Status, string Info);
