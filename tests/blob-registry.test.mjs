import assert from 'node:assert/strict';
import { spawn, spawnSync } from 'node:child_process';
import { once } from 'node:events';
import { mkdtemp, rm } from 'node:fs/promises';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { after, before, test } from 'node:test';
import { fileURLToPath } from 'node:url';

const samples = Object.fromEntries(['NoAuth', 'EntraAuth'].map(kind => [kind, `Streaik.Mcp.Registry.${kind}`]));
const marker = 'net.streaik/entra-protected-remotes';
let output;

before(async () => {
  output = await mkdtemp(join(tmpdir(), 'streaik-mcp-registry-'));
  for (const sample of Object.values(samples)) {
    const build = spawnSync('dotnet', ['build', '-c', 'Release', '--output', join(output, sample)], {
      cwd: fileURLToPath(new URL(`../samples/${sample}/`, import.meta.url)), encoding: 'utf8', timeout: 120000,
    });
    assert.ifError(build.error);
    assert.equal(build.status, 0, build.stdout + build.stderr);
  }
});

after(async () => { if (output) await rm(output, { recursive: true, force: true }); });

async function registry(t, kind, storage = '') {
  const sample = samples[kind];
  const child = spawn('dotnet', [join(output, sample, `${sample}.dll`), '--urls', 'http://127.0.0.1:0'], {
    cwd: join(output, sample), env: { ...process.env, ASPNETCORE_ENVIRONMENT: 'Testing', DOTNET_ENVIRONMENT: 'Testing',
      Storage__ConnectionString: storage, Storage__Container: 'mcp-registry' },
  });
  const closed = once(child, 'close');
  t.after(async () => { child.kill(); await closed; });
  return new Promise((resolve, reject) => {
    let output = '';
    const timer = setTimeout(() => reject(new Error(output)), 15000);
    const onData = chunk => {
      output += chunk;
      const match = output.match(/Now listening on: (http:\/\/127\.0\.0\.1:\d+)\s/);
      if (match) { clearTimeout(timer); resolve(match[1]); }
    };
    child.stdout.on('data', onData);
    child.stderr.on('data', onData);
    closed.then(() => { clearTimeout(timer); reject(new Error(output)); }, reject);
  });
}

async function blobStorage(t) {
  const files = new Map();
  const reads = [];
  let unavailable = false;
  const date = 'Thu, 01 Jan 2026 00:00:00 GMT';
  const server = createServer((request, response) => {
    const url = new URL(request.url, 'http://localhost');
    reads.push(url.pathname);
    if (unavailable) {
      return response.writeHead(403, { 'x-ms-error-code': 'AuthorizationFailure' }).end();
    }
    if (url.pathname === '/account/mcp-registry' && url.searchParams.get('comp') === 'list') {
      assert.equal(url.searchParams.get('prefix'), 'admin/');
      const blobs = [...files].filter(([name]) => name.startsWith('admin/')).map(([name, value]) =>
        `<Blob><Name>${name}</Name><Properties><Last-Modified>${date}</Last-Modified><Etag>"test"</Etag><Content-Length>${Buffer.byteLength(value)}</Content-Length><BlobType>BlockBlob</BlobType></Properties></Blob>`);
      return response.writeHead(200, { 'Content-Type': 'application/xml' }).end(`<EnumerationResults><Blobs>${blobs.join('')}</Blobs><NextMarker /></EnumerationResults>`);
    }
    const name = decodeURIComponent(url.pathname.replace(/^\/account\/mcp-registry\//, ''));
    const value = files.get(name);
    if (value === undefined) return response.writeHead(404, { 'x-ms-error-code': 'BlobNotFound' }).end();
    assert.equal(request.headers['if-match'], '"test"');
    return response.writeHead(200, { 'Content-Type': 'application/json', 'Content-Length': Buffer.byteLength(value),
      'Last-Modified': date, ETag: '"test"', 'x-ms-blob-type': 'BlockBlob' }).end(value);
  });
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  t.after(() => new Promise(resolve => server.close(resolve)));
  const origin = `http://127.0.0.1:${server.address().port}`;
  const connection = `DefaultEndpointsProtocol=http;AccountName=account;AccountKey=YWJjZA==;BlobEndpoint=${origin}/account`;
  return { files, reads, origin, connection, fail: () => { unavailable = true; } };
}

const entry = (name, remote, protectedRemote = false) => ({ server: {
  $schema: 'https://static.modelcontextprotocol.io/schemas/2025-10-17/server.schema.json',
  name, version: '1.0.0', description: 'MCP fixture', remotes: [remote],
  ...(protectedRemote ? { _meta: { [marker]: [remote.url] } } : {}),
}, _meta: { 'example/entry-metadata': { value: true } } });

const write = (...servers) => JSON.stringify({ servers, metadata: { count: servers.length } });

async function listing(origin) {
  const response = await fetch(`${origin}/v0.1/servers`, { headers: { Origin: 'https://web.example.test' } });
  assert.equal(response.status, 200);
  assert.equal(response.headers.get('access-control-allow-origin'), '*');
  return response.json();
}

for (const kind of Object.keys(samples)) {
  test(`${kind} aggregates snapshots from private Blob storage without fetching hosts`, async t => {
    const storage = await blobStorage(t);
    const byok = { type: 'streamable-http', url: `${storage.origin}/would-be-byok`, headers: [
      { name: 'Authorization', value: 'Bearer {key}', variables: { key: { isSecret: true } } },
    ] };
    const entra = { type: 'streamable-http', url: `${storage.origin}/would-be-entra`, headers: [
      { name: 'Authorization', isRequired: true, isSecret: true, value: 'Bearer {access_token}',
        variables: { access_token: { isRequired: true, isSecret: true, format: 'string' } } },
    ] };
    const other = entry('test.other/Tool', { type: 'streamable-http', url: `${storage.origin}/would-be-other` });
    const primary = entry('test.example/Tool', byok);
    const duplicate = entry(primary.server.name, entra, true);
    const conflict = entry(primary.server.name, byok, true);
    storage.files.set('admin/b-entra.json', write(duplicate, other));
    storage.files.set('admin/a-byok.json', write(primary));
    storage.files.set('admin/c-conflict.json', write(conflict));
    storage.files.set('admin/bad.json', '{"servers":[');
    storage.files.set('admin/notes.txt', 'ignore me');
    storage.files.set('users/added.json', write(entry('test.untrusted/Tool', entra)));
    const origin = await registry(t, kind, storage.connection);
    const merged = structuredClone(primary);
    merged.server.remotes.push(entra);
    merged.server._meta = { [marker]: [entra.url] };
    assert.deepEqual(await listing(origin), { servers: [merged, other], metadata: { count: 2 } });
    assert.deepEqual(storage.reads, ['/account/mcp-registry', '/account/mcp-registry/admin/a-byok.json',
      '/account/mcp-registry/admin/b-entra.json', '/account/mcp-registry/admin/bad.json', '/account/mcp-registry/admin/c-conflict.json']);
    for (const name of [...storage.files.keys()]) if (name.startsWith('admin/')) storage.files.delete(name);
    assert.deepEqual(await listing(origin), { servers: [], metadata: { count: 0 } });
    assert.equal((await fetch(`${origin}/v0.1/servers`, { method: 'POST' })).status, 405);
    assert.equal((await fetch(`${origin}/v1/servers`)).status, 404);
    storage.fail();
    assert.equal((await fetch(`${origin}/v0.1/servers`)).status, 503);
  });
}

test('missing connection string returns unavailable instead of an empty catalog', async t => {
  const origin = await registry(t, 'NoAuth');
  assert.equal((await fetch(`${origin}/v0.1/servers`)).status, 503);
});

test('publisher OAuth hints stay bound to their remotes when snapshots merge', async t => {
  const storage = await blobStorage(t);
  const publisher = 'io.modelcontextprotocol.registry/publisher-provided';
  const auth = { type: 'oauth2', flow: 'authorization_code' };
  const hint = (path, profile) => ({ resource: `https://mcp.example.test/team/${path}`,
    resourceMetadataUrl: `https://mcp.example.test/.well-known/oauth-protected-resource/team/${path}`,
    discoveryUrl: `https://mcp.example.test/.well-known/oauth-authorization-server/team/oauth/${profile}` });
  const a = hint('graph', 'default'), b = hint('images', 'images');
  const snapshot = (hint, protectedRemote = true) => {
    const item = entry('test.example/Tool', { type: 'streamable-http', url: hint.resource }, protectedRemote);
    (item.server._meta ??= {})[publisher] = { brand: { displayName: 'Fixture' }, ...(protectedRemote && { authentication: { ...auth, ...hint } }) };
    return item;
  };
  storage.files.set('admin/a.json', write(snapshot(a), entry('test.example/Other', { type: 'streamable-http', url: b.resource })));
  storage.files.set('admin/b.json', write(snapshot(b), snapshot(hint('public', 'default'), false)));
  storage.files.set('admin/c.json', write(snapshot({ ...a, discoveryUrl: b.discoveryUrl })));
  const result = await listing(await registry(t, 'NoAuth', storage.connection));
  const tool = result.servers.find(({ server }) => server.name === 'test.example/Tool').server;
  assert.equal(tool.remotes.length, 3);
  assert.deepEqual(tool._meta[marker], [a.resource, b.resource]);
  assert.deepEqual(tool._meta[publisher], { brand: { displayName: 'Fixture' }, authentication: { ...auth, remotes: [a, b] } });
});

test('runtime discovery can be imported byte-for-byte', { skip: !process.env.MCP_ROUNDTRIP_URL }, async t => {
  const runtime = await fetch(process.env.MCP_ROUNDTRIP_URL);
  assert.equal(runtime.status, 200);
  const raw = await runtime.text();
  const expected = JSON.parse(raw);
  assert.ok(expected.servers.length > 0);
  const storage = await blobStorage(t);
  storage.files.set('admin/runtime.json', raw);
  const actual = await listing(await registry(t, 'NoAuth', storage.connection));
  const sort = listing => listing.servers.toSorted((a, b) => a.server.name.localeCompare(b.server.name));
  assert.deepEqual(sort(actual), sort(expected));
  assert.deepEqual(actual.metadata, expected.metadata);
});
