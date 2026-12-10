import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { copyFileSync, mkdirSync, readFileSync, statSync, writeFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { join } from 'node:path';

const root = fileURLToPath(new URL('.', import.meta.url));
const base = new URL(process.argv[2]);
assert(base.protocol === 'https:' && !base.username && !base.password && !base.search && !base.hash, 'Öffentliche HTTPS-Repository-Adresse erforderlich');
assert(base.pathname.endsWith('/'), 'Repository-Adresse muss mit / enden');
const zip = join(root, 'artifacts/COMO.zip');
const entries = execFileSync('unzip', ['-Z1', zip], { encoding: 'utf8' }).trim().split('\n').sort();
assert.deepEqual(entries, ['Como.Jellyfin.dll', 'meta.json'], 'Nur DLL und Metadaten veröffentlichen');
const meta = JSON.parse(execFileSync('unzip', ['-p', zip, 'meta.json'], { encoding: 'utf8' }));
assert.equal(meta.guid, '2af7fb4d-c781-4e54-a699-d79352d4a997');
assert.equal(meta.name, 'COMO');
assert(!/QA|local/i.test(meta.description), 'QA-Pakete nicht veröffentlichen');
assert(/^\d+\.\d+\.\d+\.\d+$/.test(meta.version) && /^\d+\.\d+\.\d+\.\d+$/.test(meta.targetAbi));
const checksum = createHash('md5').update(readFileSync(zip)).digest('hex'); // Jellyfin-Paketformat verlangt MD5.
const name = `COMO-${meta.version}.zip`;
const output = join(root, 'artifacts/repository');
mkdirSync(output, { recursive: true });
copyFileSync(zip, join(output, name));
writeFileSync(join(output, 'manifest.json'), JSON.stringify([{
  guid: meta.guid, name: meta.name, owner: 'COMO', category: 'General',
  overview: 'Private Mediathek und Wiedergaben direkt mit COMO verbinden',
  description: 'Jellyfin direkt mit COMO koppeln. Getrennte Synchronisierungsoptionen, Bibliotheksausschlüsse und privater Wiedergabeverlauf. Kein Trakt-Konto erforderlich. Quellcode (GPLv3): https://github.com/cozmostar/como-jellyfin',
  versions: [{ version: meta.version, targetAbi: meta.targetAbi, sourceUrl: new URL(name, base).href,
    checksum, timestamp: statSync(zip).mtime.toISOString(), changelog: meta.version === '0.7.1.0'
      ? 'Verbindet COMO mit dem neuen Server. Bestehende Kopplungen und Synchronisierungsoptionen bleiben erhalten.'
      : meta.version === '0.7.0.0'
      ? 'Auf dem Fernseher abspielen: COMO-Web und -App starten Filme und Folgen auf einer laufenden Jellyfin-App (z. B. Android TV). Benötigt die COMO-Backendmigration media_remote_play (ohne sie läuft der Sync unverändert weiter).'
      : meta.version === '0.6.0.0'
      ? 'Meldet die Server-Adresse an COMO: Web und App öffnen Titel direkt in Jellyfin, ohne Eintragen auf jedem Gerät. Benötigt die COMO-Backendmigration vom 01.10.2026 (ohne sie läuft der Sync unverändert weiter).'
      : meta.version === '0.4.0.0'
      ? 'Reine Mediathek und Tracking: keine Dienstanmeldung, keine Medienanfragen. Bestehende COMO-Kopplung und Sync-Optionen bleiben erhalten.'
      : meta.version === '0.3.0.0'
      ? 'Native bestätigte Medienanfragen, geschützte Admin-Einstellungen und Statusabgleich ohne Doppelversand. Benötigt die COMO-Backendmigration vom 29.09.2026.'
      : 'Getrennte Sync-Richtungen, Bibliotheksausschlüsse, Bestandsoptionen und Verbindungsverwaltung.' }],
}], null, 2) + '\n');
writeFileSync(join(output, '_headers'), '/*\n  X-Content-Type-Options: nosniff\n/manifest.json\n  Cache-Control: public, max-age=300\n/*.zip\n  Cache-Control: public, max-age=86400\n');
console.log(`Repository erstellt: ${new URL('manifest.json', base)} (${meta.version})`);
