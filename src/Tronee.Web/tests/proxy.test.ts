import assert from 'node:assert/strict';
import { once } from 'node:events';
import { mkdtemp, rm, writeFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import type { AddressInfo } from 'node:net';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { preview } from 'vite';

test('the Vite server proxies API paths and keeps browser routes local', async (t) => {
  const upstream = createServer((request, response) => {
    response.setHeader('Content-Type', 'application/json');
    response.end(JSON.stringify({ method: request.method, url: request.url }));
  });
  upstream.listen(0, '127.0.0.1');
  await once(upstream, 'listening');
  t.after(() => upstream.close());
  const { port } = upstream.address() as AddressInfo;

  const previous = process.env.TRONEE_API_PROXY_TARGET;
  process.env.TRONEE_API_PROXY_TARGET = `http://127.0.0.1:${port}`;
  t.after(() => {
    if (previous === undefined) delete process.env.TRONEE_API_PROXY_TARGET;
    else process.env.TRONEE_API_PROXY_TARGET = previous;
  });

  const outDir = await mkdtemp(join(tmpdir(), 'tronee-web-proxy-'));
  t.after(() => rm(outDir, { recursive: true, force: true }));
  await writeFile(join(outDir, 'index.html'), '<h1>Tronee</h1>');

  const web = await preview({
    logLevel: 'silent',
    build: { outDir },
    preview: { host: '127.0.0.1', port: 0 },
  });
  t.after(() => web.close());
  const { port: webPort } = web.httpServer.address() as AddressInfo;
  const request = (path: string, method = 'GET') =>
    fetch(`http://127.0.0.1:${webPort}${path}`, {
      method,
      headers: { Accept: 'text/html' },
    });

  for (const [method, path] of [
    ['GET', '/health/live'],
    ['POST', '/api/auth/refresh'],
    ['GET', '/api/notifications?workspace=tenant'],
    ['GET', '/api/properties?offset=0'],
    ['DELETE', '/api/properties/1/media/2'],
    ['GET', '/api/public/properties/1'],
    ['GET', '/api/admin/property-applications'],
    ['GET', '/api'],
  ] as const) {
    const response = await request(path, method);
    assert.deepEqual(await response.json(), { method, url: path });
  }

  for (const path of ['/thong-bao', '/apiary']) {
    const response = await request(path);
    assert.match(response.headers.get('Content-Type') ?? '', /^text\/html/);
    await response.text();
  }
});
