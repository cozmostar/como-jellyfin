# COMO für Jellyfin

Jellyfin-Plugin, das einen Jellyfin-Server mit [COMO](https://comotv.app) koppelt:
Nutzer und Bibliotheken auswählen, einen kurzlebigen Code in der COMO-App bestätigen,
fertig. Danach meldet das Plugin Bestand, Gesehen-Status und Wiedergaben an COMO.
Der Rückweg (COMO → Jellyfin) ist aus, bis du ihn im Plugin **und** in der COMO-App
einschaltest.

*Jellyfin plugin that pairs a Jellyfin server with COMO. Source for the plugin
published in the COMO Jellyfin repository. Licensed under GPLv3.*

## Installieren

Jellyfin → Dashboard → Plugins → Repositorien → Neues Repository:

- Name: `COMO`
- URL: `https://como-jellyfin-repository.sebastianfranke83.workers.dev/manifest.json`

Dann COMO im Katalog installieren und Jellyfin neu starten.

## Bauen

.NET 10 SDK, Jellyfin 12.1.

```sh
COMO_URL=https://api.comotv.app COMO_PUBLIC_KEY=<öffentlicher anon-Key> node build.mjs
```

Der Build bettet nur die öffentliche Adresse und den öffentlichen anon-Key ein und
verweigert Service- oder Secret-Keys. Ergebnis: `artifacts/COMO.zip` (DLL und
`meta.json`). Prüfungen: `dotnet run --project Checks/Checks.csproj`.

## Quellcode und veröffentlichte Versionen

Jede im COMO-Repository veröffentlichte Version wird aus dem Stand mit dem
gleichnamigen Tag gebaut (z. B. `v0.7.1.0`).

## Lizenz

GNU General Public License v3.0, siehe [LICENSE](LICENSE). Jellyfin ist eine Marke
des Jellyfin-Projekts; dieses Plugin ist kein offizielles Jellyfin-Projekt.
Fehler und Sicherheitsmeldungen: como@comotv.app
