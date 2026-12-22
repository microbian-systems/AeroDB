import assert from 'node:assert/strict';
import { existsSync, readFileSync, readdirSync, statSync } from 'node:fs';
import { join, sep } from 'node:path';
import { fileURLToPath } from 'node:url';

const dist = fileURLToPath(new URL('../docs/dist/', import.meta.url));
const site = new URL('https://microbian-systems.github.io/AeroDB/');
const read = file => readFileSync(join(dist, file), 'utf8');
assert(!existsSync(join(dist, 'CNAME')), 'Project Pages must use the default host');
assert.match(read('index.html'), /href="\/AeroDB\/api\/"/);
assert.match(read('api/index.html'), /href="generated\/AeroDB\.Sable\.html"/);
assert.match(read('api/generated/AeroDB.Sable.DocumentSession.html'), /DocumentSession/);
assert.match(read('api/generated/AeroDB.TickerQ.html'), /AeroDB\.TickerQ/);

// Check the assembled Pages artifact so missing copies and broken base paths fail CI.
const files = readdirSync(dist, { recursive: true }).filter(file => file.endsWith('.html'));
const missing = new Set();
for (const file of files) {
  const page = new URL(file.split(sep).join('/'), site);
  for (const [tag, value] of read(file).matchAll(/<(?:a|img|script|link)\s[^>]*?\b(?:href|src)="([^"]+)"/gi)) {
    // Starlight emits a canonical URL for 404.html even though it is a fallback.
    if (file === '404.html' && tag.includes('rel="canonical"')) continue;
    const url = new URL(value, page);
    if (url.origin !== site.origin) continue;
    const path = decodeURIComponent(url.pathname);
    const asset = join(dist, path.slice(site.pathname.length));
    if (!path.startsWith(site.pathname) ||
        !(statSync(asset, { throwIfNoEntry: false })?.isFile() || existsSync(join(asset, 'index.html')))) {
      missing.add(path);
    }
  }
}
assert.deepEqual([...missing], [], 'Missing documentation links or assets');

const index = JSON.parse(read('llms-index.json'));
for (const { file } of index.documentation) {
  assert(read(file).startsWith('# AeroDB v' + index.version + ' '), file);
}
assert.match(read('aerodb-llms-api.txt'), /^### AeroDB\.Sable$/m);
assert.match(read('aerodb-llms-api.txt'), /^### AeroDB\.TickerQ$/m);
assert.match(read('aerodb-llms-examples.txt'), /^## examples\/timeseries$/m);
console.log('Verified %d HTML pages and %d text exports.', files.length, index.documentation.length);
