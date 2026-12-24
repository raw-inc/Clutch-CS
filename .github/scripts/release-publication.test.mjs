import assert from 'node:assert/strict';
import { execFile } from 'node:child_process';
import { createHash } from 'node:crypto';
import { mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { promisify } from 'node:util';

const repository = { full_name: 'fixture/project' };
const tag = 'v1.2.3-alpha';
const sha = 'a'.repeat(40);
const script = fileURLToPath(new URL('./release.mjs', import.meta.url));
const secret = 'fixture-token-must-not-appear';

// CLI の起動先だけを隔離し、子プロセスの終了待ちと fetch の接続管理は本番と同じ経路を通します。
const stub = `
import childProcess from 'node:child_process';
import { syncBuiltinESMExports } from 'node:module';
const execute = childProcess.execFile;
childProcess.execFile = (command, args, options, done) => {
    if (command !== 'gh') throw new Error('Unexpected command');
    return execute(process.execPath, ['upload.mjs', ...args], options, done);
};
syncBuiltinESMExports();
`;
const worker = `
const response = await fetch(process.env.GITHUB_API_URL + '/upload', {
    method: 'POST', body: JSON.stringify(process.argv.slice(2)),
});
if (!response.ok) {
    console.error(process.env.GH_TOKEN);
    process.exitCode = response.status === 403 ? 4 : 1;
}
`;

async function publish(context, mode) {
    const directory = await mkdtemp(join(tmpdir(), 'clutch-publication-'));
    context.after(() => rm(directory, { recursive: true, force: true }));
    const summary = join(directory, 'summary.md');
    const event = {
        action: 'closed', repository,
        pull_request: {
            merged: true, merge_commit_sha: sha, base: { ref: 'main', repo: repository },
            head: { ref: `release/${tag}`, repo: repository },
        },
    };
    await writeFile(join(directory, 'event.json'), JSON.stringify(event));
    await writeFile(summary, '');
    await writeFile(join(directory, 'stub.mjs'), stub);
    await writeFile(join(directory, 'upload.mjs'), worker);
    const assets = [];
    const digest = bytes => createHash('sha256').update(bytes).digest('hex');
    for (const archive of [`Clutch-CS-Setup-${tag}-win-x64.zip`, `Clutch-CS-Source-${tag}.zip`]) {
        const zip = Buffer.from(archive);
        const checksum = Buffer.from(`${digest(zip)}  ${archive}\n`);
        for (const [name, bytes] of [[archive, zip], [archive + '.sha256', checksum]]) {
            await writeFile(join(directory, name), bytes);
            assets.push({ name, state: 'uploaded', size: bytes.length, digest: 'sha256:' + digest(bytes) });
        }
    }

    const calls = [];
    const release = { id: 17, tag_name: tag, target_commitish: sha, draft: true, html_url: 'https://example.com/release', assets: [] };
    const sockets = new Set();
    let attempts = 0;
    let uploaded;
    const server = createServer(async (request, response) => {
        const { socket, method } = request;
        const path = request.url.split('?')[0];
        calls.push(`${method} ${path}`);
        let body = '';
        for await (const chunk of request) body += chunk;
        function reply(status, data) {
            response.writeHead(status, { 'Content-Type': 'application/json' });
            response.end(JSON.stringify(data));
        }
        if (path === '/upload') {
            uploaded = JSON.parse(body);
            // アップロード中に API の待機接続を閉じます。固定時間の sleep で競合を作らないようにします。
            for (const connection of sockets) {
                if (connection !== socket) {
                    connection.pause();
                    connection.end();
                }
            }
            if (mode === 'upload denied') return reply(403, {});
            if (mode === 'upload failed') return reply(500, {});
            release.assets = assets;
            return reply(200, {});
        }
        if (path.endsWith(`/git/ref/tags/${tag}`)) {
            return release.draft ? reply(404, {}) : reply(200, { object: { type: 'commit', sha } });
        }
        if (method === 'GET' && path.endsWith('/releases')) return reply(200, []);
        if (method === 'POST' && path.endsWith('/generate-notes')) return reply(200, { body: 'Notes' });
        if (method === 'POST' && path.endsWith('/releases')) return reply(201, release);
        if (method === 'GET' && path.endsWith('/releases/17')) {
            if (mode === 'lost confirmation' && attempts) return reply(503, { message: secret });
            return reply(200, release);
        }
        if (method === 'PATCH' && path.endsWith('/releases/17')) {
            attempts++;
            if (mode === 'forbidden') return reply(403, { message: secret });
            if (mode === 'never applied' || mode === 'lost confirmation' || (mode === 'lost request' && attempts === 1)) {
                return socket.destroy();
            }
            if (mode === 'gateway' && attempts === 1) return reply(502, { message: secret });
            Object.assign(release, JSON.parse(body));
            if (mode === 'lost response') return socket.destroy();
            if (mode === 'empty response') {
                response.writeHead(204);
                return response.end();
            }
            if (mode === 'broken JSON') {
                response.writeHead(200, { 'Content-Type': 'application/json' });
                return response.end('{"bad":"' + secret);
            }
            return reply(200, release);
        }
        return reply(400, {});
    });
    server.on('connection', socket => {
        sockets.add(socket);
        socket.once('close', () => sockets.delete(socket));
    });
    await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
    context.after(() => {
        server.closeAllConnections();
        return new Promise(resolve => server.close(resolve));
    });
    const url = `http://127.0.0.1:${server.address().port}`;
    const result = await promisify(execFile)(process.execPath, ['--import', './stub.mjs', script, 'publish', '.'], {
        cwd: directory, windowsHide: true, timeout: 10000,
        env: {
            SystemRoot: process.env.SystemRoot, PATH: directory, GH_TOKEN: secret,
            GITHUB_API_URL: url, GITHUB_SERVER_URL: url, GITHUB_RUN_ID: '123',
            GITHUB_STEP_SUMMARY: summary, GITHUB_EVENT_PATH: join(directory, 'event.json'),
        },
    }).then(output => ({ ...output, code: 0 }), error => error);
    assert.equal(calls.filter(call => call.endsWith('/releases') && call.startsWith('POST')).length, 1, result.stderr);
    assert.equal(calls.filter(call => call.endsWith('/upload')).length, 1, result.stderr);
    assert.deepEqual(uploaded, ['release', 'upload', tag, ...assets.map(asset => asset.name), '--repo', repository.full_name]);
    assert.ok(!result.stderr.includes(secret));
    return { ...result, attempts, release, summary: await readFile(summary, 'utf8') };
}

for (const [mode, count] of [['idle disconnect', 1], ['lost request', 2], ['lost response', 1], ['empty response', 1], ['broken JSON', 1], ['gateway', 2]]) {
    test(`publication confirms the original release after ${mode}`, async context => {
        const result = await publish(context, mode);
        assert.equal(result.code, 0, result.stderr);
        assert.equal(result.attempts, count);
        assert.equal(result.release.draft, false);
        assert.equal(result.release.prerelease, true);
        assert.match(result.summary, /Published: .*example\.com\/release/);
        if (mode.startsWith('lost')) assert.match(result.stderr, /PATCH .*UND_ERR_SOCKET/);
    });
}

for (const [mode, count, failure] of [
    ['upload denied', 0, /upload .*authentication required/],
    ['upload failed', 0, /upload .*exit 1/],
    ['forbidden', 1, /PATCH .*HTTP 403/],
    ['never applied', 2, /still a draft/],
    ['lost confirmation', 1, /GET .*HTTP 503/],
]) {
    test(`publication stops without a success summary: ${mode}`, async context => {
        const result = await publish(context, mode);
        assert.equal(result.code, 1, result.stderr);
        assert.equal(result.attempts, count);
        assert.equal(result.release.draft, true);
        assert.match(result.stderr, failure);
        assert.equal(result.summary, '');
    });
}
