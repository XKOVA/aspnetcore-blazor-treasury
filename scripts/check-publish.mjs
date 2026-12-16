// Check the application and its portable debug symbols in the Release output.
// Never print matched bytes, which may contain a local username or directory.
import { readFileSync, readdirSync } from 'node:fs';
import { join, resolve } from 'node:path';

const dir = process.argv[2];
if (!dir) throw Error('Supply the dotnet publish output directory.');
const projects = readdirSync('src').filter((file) => file.endsWith('.csproj'));
if (projects.length !== 1) throw Error('Expected one web application.');
const app = projects[0].slice(0, -7);
const roots = [
  process.cwd(),
  resolve(dir),
  '/Users/',
  '/home/',
  '\\Users\\',
  '.blackbox',
];
const markers = roots
  .flatMap((root) => [
    root,
    root.replaceAll('\\', '/'),
    root.replaceAll('/', '\\'),
  ])
  .flatMap((root) => [Buffer.from(root), Buffer.from(root, 'utf16le')]);
for (const file of [
  app + '.dll',
  app + '.pdb',
  app + '.staticwebassets.endpoints.json',
  'wwwroot/guide.js',
  'wwwroot/guide.css',
  'wwwroot/guide-notices.txt',
]) {
  const bytes = readFileSync(join(dir, file));
  if (!bytes.length || markers.some((marker) => bytes.includes(marker)))
    throw Error('Review local paths or empty file in ' + file);
}
console.log(
  'Release application, symbols and guide assets passed path checks.',
);
