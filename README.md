# ITS_Messe – Sync-Webserver

Zentraler Server für die Messe-Datenerfassung: nimmt Kundendaten der Messe-Laptops per REST-API entgegen (`POST /customers/sync`) und speichert sie in SQLite.

- [MesseApi](MesseApi): ASP.NET Core (.NET 10), Docker-Compose-Stack hinter Nginx Proxy Manager
- [Doku/Architektur.md](Doku/Architektur.md): Architektur für die Projektdokumentation

## Starten

1. `MesseApi/.env.example` nach `MesseApi/.env` kopieren und `API_KEY` sowie `PROXY_NETZWERK` eintragen
2. Im Ordner `MesseApi`: `docker compose up -d --build`
3. Im Nginx Proxy Manager einen Proxy Host auf `messe-api`, Port `8080` anlegen

Lokal ohne Docker: `MesseApi/MesseApi.csproj` in Visual Studio öffnen und F5 drücken (http://localhost:5000, ohne API-Key).
