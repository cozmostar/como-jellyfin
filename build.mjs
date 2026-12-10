import { spawnSync } from 'node:child_process';
import { mkdirSync, copyFileSync, writeFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { join } from 'node:path';

const root = fileURLToPath(new URL('.', import.meta.url));
const url = new URL(process.env.COMO_URL);
const key = process.env.COMO_PUBLIC_KEY;
const development = process.env.COMO_DEVELOPMENT === 'true';
if ((!development && url.protocol !== 'https:') || !['http:', 'https:'].includes(url.protocol) || url.username || url.password || url.search || url.hash || !key || !/^[a-zA-Z0-9_.-]+$/.test(key)) throw new Error('COMO_URL und öffentlicher COMO_PUBLIC_KEY erforderlich. Niemals Service-Key verwenden.');
if (key.startsWith('sb_secret_')) throw new Error('Kein Secret-Key im Plugin erlaubt');
if (key.startsWith('ey')) {
  const claims = JSON.parse(Buffer.from(key.split('.')[1], 'base64url').toString());
  if (claims.role !== 'anon') throw new Error('Nur öffentlicher anon-Key erlaubt');
} else if (!key.startsWith('sb_publishable_')) throw new Error('Unbekannter öffentlicher Schlüsseltyp');
const run = (cmd, args) => {
  const result = spawnSync(cmd, args, { cwd: root, stdio: 'inherit' });
  if (result.status !== 0) process.exit(result.status ?? 1);
};
run(process.env.DOTNET ?? 'dotnet', ['publish', 'Como.Jellyfin.csproj', '-c', 'Release', '-o', 'artifacts/build',
  `-p:ComoUrl=${url.href}`, `-p:ComoPublicKey=${key}`, `-p:ComoDevelopment=${development}`]);
const target = join(root, 'artifacts', development ? 'COMO-local-QA' : 'COMO');
mkdirSync(target, { recursive: true });
copyFileSync(join(root, 'artifacts/build/Como.Jellyfin.dll'), join(target, 'Como.Jellyfin.dll'));
writeFileSync(join(target, 'meta.json'), JSON.stringify({ name: 'COMO', guid: '2af7fb4d-c781-4e54-a699-d79352d4a997', version: '0.7.1.0', targetAbi: '12.1.0.0', status: 'Active', description: development ? 'COMO – nur lokale QA' : 'Private Mediathek direkt mit COMO verbinden', owner: 'COMO' }, null, 2));
run('zip', ['-j', join(root, 'artifacts', development ? 'COMO-local-QA.zip' : 'COMO.zip'), join(target, 'Como.Jellyfin.dll'), join(target, 'meta.json')]);
console.log(development ? 'Lokales QA-Paket erstellt; nicht auf NAS installieren.' : 'COMO-Plugin-Paket erstellt.');
