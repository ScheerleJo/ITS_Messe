# 4.2.1 Architektur

## Überblick

Die Datenerfassung ist als **Client-Server-System mit Offline-Fähigkeit** aufgebaut. Auf jedem der drei Messe-Laptops läuft eine eigenständige Desktop-Anwendung, die Registrierungen zuerst in einer lokalen SQLite-Datenbank speichert. Sobald eine Internetverbindung besteht, überträgt die Anwendung die neuen Datensätze über eine REST-API an den zentralen Server der Firmenzentrale. Dort werden die Daten aller Laptops in einer gemeinsamen Datenbank zusammengeführt.

Durch diese Trennung funktioniert die Erfassung auch dann, wenn das Messenetz oder die Internetverbindung ausfällt. Es gehen keine Daten verloren, die Übertragung wird lediglich nachgeholt.

```text
 Messestand (Kunden-Netz, VLAN 20)            Heimnetz / Firmenzentrale
┌───────────────────────────────┐             ┌──────────────────────────────────┐
│ Laptop A   Laptop B  Laptop C │  HTTPS/JSON │ Reverse-Proxy-Server             │
│ WinForms-App + SQLite (lokal) │ ──────────► │ Nginx Proxy Manager              │
│ Status: local → remote        │  Internet   │ (Domain, TLS-Zertifikat)         │
└───────────────┬───────────────┘             └────────────────┬─────────────────┘
                │                                              │ HTTP, Port 5000
        Messe-Router                          ┌────────────────▼─────────────────┐
  (192.168.4.128/25, NAT)                     │ Docker-Host (mit Komodo)         │
                                              │ Container messe-api              │
                                              │ (ASP.NET Core, Port 8080 intern) │
                                              │ SQLite messe.db (Docker-Volume)  │
                                              └──────────────────────────────────┘
```

## Komponenten

### Client: Erfassungsanwendung (Messe-Laptops)

| Bestandteil | Umsetzung |
|---|---|
| Plattform | Windows-Desktop-Anwendung (WinForms), .NET Framework 4.8, C# 7.3 |
| Lokale Datenbank | SQLite (Paket `System.Data.SQLite.Core`) |
| Datenaustausch | JSON über `Newtonsoft.Json`, HTTP-Client mit 30 Sekunden Timeout |
| Konfiguration | Datei `.env` neben der Programmdatei: `STATION_CODE`, `API_KEY`, `API_DOMAIN`, `ADMIN_PASSWORD` |

Jeder Laptop („Station“) hat ein eindeutiges Kürzel, z. B. `A`. Jeder Kunde erhält beim Anlegen eine weltweit eindeutige ID (GUID) und einen Gutscheincode mit dem Stationskürzel als Präfix (z. B. `A-K7MP3XQ9`). Dadurch entstehen auch ohne Verbindung zum Server keine Überschneidungen zwischen den Laptops. Jeder Datensatz trägt lokal einen Status: `local` (noch nicht übertragen) oder `remote` (vom Server bestätigt).

### Server: Sync-API (Firmenzentrale)

| Bestandteil | Umsetzung |
|---|---|
| Plattform | ASP.NET Core Minimal API, .NET 10, C# |
| Webserver | Kestrel (in ASP.NET Core enthalten), Port 8080 im Container |
| Datenbank | SQLite (`Microsoft.Data.Sqlite`), Datei `messe.db` auf einem Docker-Volume |
| Betrieb | Docker-Container, beschrieben in `Dockerfile` und `docker-compose.yml` |
| Reverse Proxy | Nginx Proxy Manager auf einem eigenen Server: nimmt HTTPS-Anfragen für die Domain an und leitet sie über das Heimnetz an Port 5000 des Docker-Hosts weiter |
| Weboberfläche | Übersichtsseite mit Kundenliste, Protokoll der letzten Synchronisationen und CSV-Export |

Der Container der API gibt nur Port 5000 im Heimnetz frei. Aus dem Internet ist er ausschließlich über den Reverse Proxy erreichbar, der auch das TLS-Zertifikat (Let's Encrypt) verwaltet. Am Router wird nur der Reverse Proxy freigegeben, nicht der Docker-Host.

### Netzwerk

Die Laptops befinden sich im Kunden-Netz (VLAN 20, 192.168.4.160/29, Gateway 192.168.4.161). Die Anfragen an die API laufen über den Messe-Router ins Internet und von dort per HTTPS an die Domain der Firmenzentrale. Ein VPN ist für die Datenübertragung nicht notwendig, da die Verbindung durch TLS verschlüsselt und durch den API-Key geschützt ist.

## Schnittstelle (REST-API)

| Methode | Pfad | Zweck | Schutz |
|---|---|---|---|
| POST | `/customers/sync` | Bis zu 100 Kunden übertragen | API-Key |
| GET | `/customers` | Alle Kunden exportieren (JSON, mit `?format=csv` als CSV) | API-Key |
| GET | `/customers/coupon/{code}` | Gutscheincode prüfen | API-Key |
| GET | `/health` | Erreichbarkeit prüfen (Docker-Healthcheck) | keiner |

Der API-Key wird im HTTP-Header `X-Api-Key` mitgeschickt.

Beispiel für eine Synchronisation:

```json
POST /customers/sync
{
  "station": "A",
  "customers": [
    { "id": "3f2b8c1e-6a4d-4e2b-9c1a-7d5e8f9a0b12", "lastname": "Muster", "prename": "Max",
      "street": "Hauptstr.", "houseNumber": "12a", "zipCode": "01067", "city": "Dresden",
      "companyId": "F-1001", "companyname": "Muster GmbH", "coupon": "A-K7MP3XQ9",
      "registerTimestamp": "2026-12-08T15:31:00Z",
      "productGroups": [ { "id": 1, "name": "Hardware" }, { "id": 4, "name": "IT-Sicherheit" } ] }
  ]
}

Antwort 200 OK:
{ "acceptedIds": ["3f2b8c1e-6a4d-4e2b-9c1a-7d5e8f9a0b12"], "rejected": [] }
```

Fehlerfälle: `401` bei fehlendem oder falschem API-Key, `400` bei ungültigem JSON oder mehr als 100 Kunden, `413` bei zu großen Anfragen, `5xx` bei Serverfehlern. Jede Fehlerantwort enthält eine kurze Meldung, die der Client anzeigt.

## Ablauf der Synchronisation

1. Der Kunde registriert sich am Laptop. Der Datensatz wird mit Status `local` in der lokalen SQLite-Datenbank gespeichert.
2. Beim Synchronisieren liest der Client bis zu 100 Datensätze mit Status `local`, die ältesten zuerst.
3. Er sendet sie in einem einzigen POST-Request an `/customers/sync`.
4. Der Server prüft jeden Datensatz einzeln. Jeder gültige Kunde wird zusammen mit seinen Produktinteressen gespeichert, entweder vollständig oder gar nicht. Erst nach dem Speichern antwortet der Server mit der Liste der angenommenen IDs.
5. Der Client setzt nur diese IDs auf `remote`. Alle anderen bleiben `local` und werden beim nächsten Versuch erneut gesendet.
6. Die Schritte 2 bis 5 wiederholen sich, bis keine Datensätze mit Status `local` mehr vorhanden sind.

**Idempotenz:** Geht die Antwort des Servers unterwegs verloren, sendet der Client dieselben Kunden erneut. Der Server erkennt die bereits gespeicherte ID, legt keinen zweiten Datensatz an und bestätigt die ID trotzdem. Dadurch ist die Übertragung beliebig oft wiederholbar, ohne Duplikate zu erzeugen.

**Teilerfolg:** Ist ein Datensatz ungültig (z. B. Pflichtfeld leer), wird nur dieser abgelehnt. Die übrigen Datensätze desselben Requests werden gespeichert.

## Datenhaltung auf dem Server

Die Server-Datenbank folgt dem Relationenmodell des Clients. Ein Kunde kann sich für mehrere Produktgruppen interessieren, eine Produktgruppe für viele Kunden. Diese n:m-Beziehung wird über die Zwischentabelle `kunden_interesse` abgebildet.

```text
kunden (1) ───< kunden_interesse >─── (1) produktgruppen
```

**kunden**(<u>kunden_id</u>, nachname, vorname, strasse, hausnummer, plz, ort, firmen_id, firmenname, gutscheincode, registriert_am, station, received_at)

**produktgruppen**(<u>produktgruppen_id</u>, bezeichnung)

**kunden_interesse**(<u>↑kunden_id</u>, <u>↑produktgruppen_id</u>)

Tabelle `kunden`:

| Spalte | Typ | Bemerkung |
|---|---|---|
| `kunden_id` | TEXT | Primärschlüssel (GUID vom Client) |
| `nachname`, `vorname` | TEXT | Pflicht |
| `strasse`, `hausnummer`, `plz`, `ort` | TEXT | Pflicht; PLZ als Text, damit führende Nullen erhalten bleiben |
| `firmen_id`, `firmenname` | TEXT | optional, nur bei Firmenvertretern |
| `gutscheincode` | TEXT | Pflicht, **UNIQUE** |
| `registriert_am` | TEXT | Zeitpunkt der Registrierung, UTC im ISO-8601-Format |
| `station` | TEXT | Kürzel des Laptops, von dem der Kunde stammt |
| `received_at` | TEXT | Zeitpunkt des Eingangs beim Server, UTC |

Tabelle `produktgruppen`:

| Spalte | Typ | Bemerkung |
|---|---|---|
| `produktgruppen_id` | INTEGER | Primärschlüssel, ohne Autoincrement: die IDs sind auf allen Clients fest vergeben |
| `bezeichnung` | TEXT | z. B. Hardware, Software, Netzwerktechnik, IT-Sicherheit, Cloud-Lösungen, IT-Service & Support |

Die sechs bekannten Produktgruppen legt der Server beim ersten Start an. Sendet ein Client eine unbekannte Produktgruppe, legt der Server sie mit der übermittelten ID und Bezeichnung selbst an.

Tabelle `kunden_interesse`:

| Spalte | Typ | Bemerkung |
|---|---|---|
| `kunden_id` | TEXT | Fremdschlüssel auf `kunden`, Teil des Primärschlüssels |
| `produktgruppen_id` | INTEGER | Fremdschlüssel auf `produktgruppen`, Teil des Primärschlüssels |

Die Datenbankdatei liegt auf einem Docker-Volume und bleibt bei Neustarts und Updates des Containers erhalten.

## Sicherheit und Datenschutz

| Maßnahme | Umsetzung |
|---|---|
| Transportverschlüsselung | HTTPS mit TLS 1.2 oder höher über den Reverse Proxy, Zertifikat von Let's Encrypt |
| Authentifizierung | Gemeinsamer API-Key im Header `X-Api-Key`, Vergleich in konstanter Zeit (Schutz vor Timing-Angriffen) |
| Konfiguration | API-Key als Umgebungsvariable, nicht im Quellcode |
| Angriffsfläche | API nur im Heimnetz auf Port 5000 erreichbar, aus dem Internet nur über den Reverse Proxy; Container läuft ohne Root-Rechte |
| Eingabeprüfung | Pflichtfelder, Feldlängen, GUID- und Datumsformat; höchstens 100 Kunden und 1 MB pro Request |
| SQL-Injection | Ausschließlich parametrisierte SQL-Befehle |
| DSGVO | Im Server-Log stehen nur IDs, Stationen und Anzahlen, keine personenbezogenen Daten |

## Betrieb

Der Server wird als Docker-Compose-Stack betrieben. Das Image wird in zwei Stufen gebaut: Zuerst wird die Anwendung mit dem .NET SDK kompiliert, danach wird nur das Ergebnis in ein schlankes Laufzeit-Image kopiert. Docker prüft den Zustand des Containers regelmäßig über den Endpunkt `/health`. Die Bereitstellung erfolgt mit Komodo, das den Stack aus dem Git-Repository baut und startet.

Für die Auswertung nach der Messe können alle Kunden über die Übersichtsseite als CSV-Datei exportiert werden.
