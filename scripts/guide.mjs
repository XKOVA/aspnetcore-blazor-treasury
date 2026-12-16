import { build } from 'esbuild';
import { readFileSync, writeFileSync } from 'node:fs';

// Package the preview guide locally. Require a notice for every shipped library.
const result = await build({
  entryPoints: ['guide/index.jsx'],
  outfile: 'src/wwwroot/guide.js',
  bundle: true,
  minify: true,
  metafile: true,
  target: 'es2022',
  define: { 'process.env.NODE_ENV': '"production"' },
});
const names = new Set(
  Object.keys(result.metafile.inputs)
    .map((file) => file.match(/^node_modules\/((?:@[^/]+\/)?[^/]+)/)?.[1])
    .filter(Boolean),
);
const notices = [...names].sort().map((name) => {
  const dir = 'node_modules/' + name;
  const pkg = JSON.parse(readFileSync(dir + '/package.json', 'utf8'));
  if (pkg.license !== 'MIT') throw Error('Review license for ' + name);
  return (
    name + ' ' + pkg.version + '\n' + readFileSync(dir + '/LICENSE', 'utf8')
  );
});
if (!names.has('@tourkit/react') || !names.has('react-dom'))
  throw Error('Missing tour runtime');
writeFileSync('src/wwwroot/guide-notices.txt', notices.join('\n\n'));
