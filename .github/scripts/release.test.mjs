import { test } from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { planRelease, publishRelease, releaseAssets } from './release.mjs';

const repository = 'owner/project';
const sha = 'a'.repeat(40);
const otherSha = 'b'.repeat(40);
const plan = { tag: 'v1.2.3', version: '1.2.3', sha, prerelease: false };
const runUrl = 'https://github.com/owner/project/actions/runs/12345';

function event(branch = `release/${plan.tag}`) {
    return {
        action: 'closed', repository: { full_name: repository },
        pull_request: {
            merged: true, merge_commit_sha: sha,
            base: { ref: 'main', repo: { full_name: repository } },
            head: { ref: branch, repo: { full_name: repository } },
        },
    };
}

test('merged release branches strip the prefix and distinguish prereleases', () => {
    assert.deepEqual(planRelease(event()), plan);
    for (const version of ['0.1.0-alpha', '0.2.0-rc.1', '1.2.3-alpha-beta', '1.2.3-0']) {
        assert.deepEqual(planRelease(event(`release/v${version}`)), { tag: `v${version}`, version, sha, prerelease: true });
    }
});

test('legacy names, ordinary branches and malformed release versions never release', () => {
    for (const name of [
        'v1.2.3', 'v0.1.0-alpha', 'develop', 'feature/example', 'hotfix/v1.2.3', 'feature/release/v1.2.3',
        'release/', 'release/1.2.3', 'release/v1.2', 'release/v01.2.3', 'release/v1.02.3', 'release/v1.2.03',
        'release/v1.2.3-', 'release/v1.2.3-01', 'release/v1.2.3-rc.01', 'release/v1.2.3-rc..1',
        'release/v1.2.3+build', 'release/v1.2.3/extra', 'release/v1.2.3;echo unsafe', 'release/v1.2.3\n',
    ]) {
        assert.equal(planRelease(event(name)), null, name);
    }
});

test('closed without merging, other bases and forks never release', () => {
    for (const modify of [
        value => { value.pull_request.merged = false; },
        value => { value.action = 'opened'; },
        value => { value.pull_request.base.ref = 'develop'; },
        value => { value.pull_request.base.repo.full_name = 'someone/fork'; },
        value => { value.pull_request.head.repo.full_name = 'someone/fork'; },
    ]) {
        const value = event();
        modify(value);
        assert.equal(planRelease(value), null);
    }
});

test('a release requires a concrete merged commit', () => {
    const value = event();
    value.pull_request.merge_commit_sha = null;
    assert.throws(() => planRelease(value), /commit SHA/);
});

test('plan command writes tag and version outputs for release branches only', async context => {
    const directory = await mkdtemp(join(tmpdir(), 'clutch-release-plan-'));
    context.after(() => rm(directory, { recursive: true, force: true }));
    const eventFile = join(directory, 'event.json');
    const outputFile = join(directory, 'output');
    const script = fileURLToPath(new URL('./release.mjs', import.meta.url));
    for (const [branch, expected] of [
        ['release/v1.2.3', { eligible: 'true', tag: 'v1.2.3', version: '1.2.3', sha, prerelease: 'false' }],
        ['release/v0.1.0-alpha', { eligible: 'true', tag: 'v0.1.0-alpha', version: '0.1.0-alpha', sha, prerelease: 'true' }],
        ['v0.1.0-alpha', { eligible: 'false' }],
        ['release/v1.2.3-01', { eligible: 'false' }],
    ]) {
        await writeFile(eventFile, JSON.stringify(event(branch)));
        await writeFile(outputFile, '');
        execFileSync(process.execPath, [script, 'plan'], {
            env: { ...process.env, GITHUB_EVENT_PATH: eventFile, GITHUB_OUTPUT: outputFile },
        });
        const output = await readFile(outputFile, 'utf8');
        assert.deepEqual(Object.fromEntries(output.trim().split('\n').map(line => line.split('='))), expected, branch);
    }
});

const bundle = ['setup.zip', 'setup.zip.sha256', 'source.zip', 'source.zip.sha256'].map(name => ({
    name, path: name, size: name.length, digest: `sha256:${createHash('sha256').update(name).digest('hex')}`,
}));
const uploaded = bundle.map(({ name, size, digest }, id) => ({ name, size, digest, state: 'uploaded', id: id + 1 }));
const draft = { tag_name: plan.tag, draft: true, target_commitish: sha, id: 7, html_url: 'release' };

function githubFixture(existing = null, reference = null) {
    const calls = [];
    let release = existing && { assets: [], ...existing };
    const transfers = [];
    const upload = async (tag, files, repo) => {
        assert.equal(tag, plan.tag);
        assert.equal(repo, repository);
        assert.equal(release.draft, true);
        transfers.push(files);
        for (const path of files) {
            const asset = uploaded.find(item => item.name === path);
            assert.ok(asset);
            assert.ok(!release.assets.some(item => item.name === asset.name));
            release = { ...release, assets: [...release.assets, asset] };
        }
    };
    const api = async (method, path, body) => {
        calls.push({ method, path, body });
        if (method === 'GET' && path.includes('/git/ref/')) return reference;
        if (method === 'GET' && path.includes('/git/tags/')) return { object: { type: 'commit', sha } };
        if (method === 'GET' && path.includes('/releases?')) return release ? [release] : [];
        if (method === 'GET' && path.endsWith(`/releases/${release?.id}`)) return release;
        if (method === 'DELETE' && path.includes('/releases/assets/')) {
            release = { ...release, assets: release.assets.filter(asset => !path.endsWith(`/${asset.id}`)) };
            return null;
        }
        if (method === 'POST' && path.endsWith('/generate-notes')) return { body: 'Generated notes' };
        if (method === 'POST' && path.endsWith('/releases')) {
            release = { id: 7, assets: [], ...body, html_url: 'https://github.com/owner/project/releases/tag/v1.2.3' };
            return release;
        }
        if (method === 'PATCH') {
            assert.equal(path, `/repos/${repository}/releases/${release.id}`);
            release = { ...release, ...body };
            reference ??= { object: { type: 'commit', sha } };
            return release;
        }
        throw new Error(`Unexpected request: ${method} ${path}`);
    };
    return { api, calls, upload, transfers, current: () => release };
}

test('publishing creates a draft, uploads binary and source assets, then publishes', async () => {
    const fixture = githubFixture();
    const files = ['setup.zip', 'setup.zip.sha256', 'source.zip', 'source.zip.sha256'];
    const result = await publishRelease(fixture.api, async (tag, assets, repo) => {
        assert.equal(fixture.current().draft, true);
        assert.equal(fixture.current().target_commitish, sha);
        assert.equal(fixture.current().body, `Generated notes\n\n## Build Results\nCheck the CI results: ${runUrl}\n`);
        assert.equal(tag, plan.tag);
        assert.equal(repo, repository);
        assert.deepEqual(assets, files);
        await fixture.upload(tag, assets, repo);
    }, repository, plan, bundle, runUrl);
    assert.equal(result.alreadyPublished, false);
    assert.equal(fixture.current().draft, false);
    assert.equal(fixture.current().make_latest, 'legacy');
    assert.equal(fixture.current().prerelease, false);
    assert.equal(fixture.current().body, `Generated notes\n\n## Build Results\nCheck the CI results: ${runUrl}\n`);
});

test('failed upload leaves a draft and rerunning resumes that same release', async () => {
    const fixture = githubFixture();
    const previous = 'https://github.com/owner/project/actions/runs/100';
    const current = 'https://github.com/owner/project/actions/runs/101';
    await assert.rejects(publishRelease(fixture.api, async () => { throw new Error('Upload failed'); }, repository, plan, bundle, previous), /Upload failed/);
    assert.equal(fixture.current().draft, true);
    assert.ok(fixture.current().body.includes(previous));
    assert.equal(fixture.calls.some(call => call.method === 'PATCH'), false);
    await publishRelease(fixture.api, fixture.upload, repository, plan, bundle, current);
    assert.equal(fixture.current().draft, false);
    assert.ok(fixture.current().body.includes(current));
    assert.ok(!fixture.current().body.includes(previous));
    assert.equal(fixture.calls.filter(call => call.method === 'POST' && call.path.endsWith('/releases')).length, 1);
});

test('a published version is not changed on rerun', async () => {
    const fixture = githubFixture({ ...draft, draft: false, assets: uploaded }, { object: { type: 'commit', sha } });
    const result = await publishRelease(fixture.api, async () => assert.fail('No upload expected'), repository, plan, bundle);
    assert.equal(result.alreadyPublished, true);
    assert.equal(fixture.calls.every(call => call.method === 'GET'), true);
});

test('a conflicting tag or draft cannot be repointed', async () => {
    for (const fixture of [
        githubFixture(null, { object: { type: 'commit', sha: otherSha } }),
        githubFixture({ tag_name: plan.tag, draft: true, target_commitish: otherSha }),
    ]) {
        await assert.rejects(publishRelease(fixture.api, async () => assert.fail('No upload expected'), repository, plan, bundle), /different commit/);
        assert.equal(fixture.calls.every(call => call.method === 'GET'), true);
    }
});

test('annotated tags are resolved and suffix versions remain prereleases', async () => {
    const fixture = githubFixture(null, { object: { type: 'tag', sha: otherSha } });
    await publishRelease(fixture.api, fixture.upload, repository, { ...plan, prerelease: true }, bundle);
    assert.equal(fixture.current().prerelease, true);
    assert.equal(fixture.current().make_latest, 'false');
});

test('release lookup follows pagination', async () => {
    const fixture = githubFixture({ ...draft, id: 9 });
    const api = async (method, path, body) => {
        if (path.endsWith('page=1')) return Array.from({ length: 100 }, (_, index) => ({ tag_name: `old-${index}` }));
        return fixture.api(method, path, body);
    };
    await publishRelease(api, fixture.upload, repository, plan, bundle);
    assert.equal(fixture.current().id, 9);
});

test('an unavailable release lookup cannot start publication', async () => {
    await assert.rejects(publishRelease(async () => null, async () => assert.fail('No upload expected'), repository, plan, bundle), /could not be inspected/);
});

test('resuming a complete draft only publishes and leaves all four assets untouched', async () => {
    const fixture = githubFixture({ ...draft, assets: uploaded });
    await publishRelease(fixture.api, fixture.upload, repository, plan, bundle, runUrl);
    assert.deepEqual(fixture.transfers, []);
    assert.deepEqual(fixture.calls.filter(call => call.method !== 'GET').map(call => call.path), [
        `/repos/${repository}/releases/generate-notes`, `/repos/${repository}/releases/7`,
    ]);
});

test('partial uploads resume only missing files and replace only an empty starter by ID', async () => {
    const fixture = githubFixture({ ...draft, assets: [
        uploaded[0], { id: 17, name: uploaded[1].name, state: 'starter', size: 0 }, uploaded[3],
    ] });
    await publishRelease(fixture.api, fixture.upload, repository, plan, bundle, runUrl);
    assert.deepEqual(fixture.transfers, [[bundle[1].path, bundle[2].path]]);
    assert.deepEqual(fixture.calls.filter(call => call.method === 'DELETE').map(call => call.path),
        [`/repos/${repository}/releases/assets/17`]);
    assert.equal(fixture.current().draft, false);
});

test('a successful upload process alone does not authorize publication', async () => {
    const fixture = githubFixture();
    await assert.rejects(publishRelease(fixture.api, async (tag, paths, repo) => {
        await fixture.upload(tag, paths.slice(1), repo);
    }, repository, plan, bundle, runUrl), /missing required assets/);
    assert.equal(fixture.current().draft, true);
    assert.ok(!fixture.calls.some(call => call.method === 'PATCH'));
});

test('an ambiguous tag or changed draft cannot receive files', async () => {
    const fixture = githubFixture({ ...draft, assets: [] });
    const ambiguous = async (method, path, body) => path.includes('/releases?')
        ? [draft, { ...draft, id: 8 }] : fixture.api(method, path, body);
    await assert.rejects(publishRelease(ambiguous, fixture.upload, repository, plan, bundle, runUrl), /Multiple releases/);
    const replaced = async (method, path, body) => path.endsWith('/releases/7')
        ? { ...draft, id: 8, assets: [] } : fixture.api(method, path, body);
    await assert.rejects(publishRelease(replaced, fixture.upload, repository, plan, bundle, runUrl), /could not be confirmed/);
    assert.deepEqual(fixture.transfers, []);
    assert.ok(!fixture.calls.some(call => ['DELETE', 'PATCH'].includes(call.method)));
});

test('uploaded assets of a different size or digest are never replaced or accepted', async () => {
    for (const change of [{ size: 0 }, { state: 'starter' }, { digest: null }, { digest: uploaded[2].digest }]) {
        for (const isDraft of [true, false]) {
            const release = { ...draft, draft: isDraft, assets: [{ ...uploaded[0], ...change }, ...uploaded.slice(1)] };
            const fixture = githubFixture(release, { object: { type: 'commit', sha } });
            await assert.rejects(publishRelease(fixture.api, fixture.upload, repository, plan, bundle, runUrl), /differs or is unconfirmed/);
            assert.deepEqual(fixture.transfers, []);
            assert.ok(!fixture.calls.some(call => ['DELETE', 'PATCH'].includes(call.method)));
        }
    }
});

test('a lost publication response never authorizes changing a different release, tag or asset', async () => {
    const unchanged = { ...draft, assets: uploaded };
    for (const observed of [
        null, { ...unchanged, id: 8 }, { ...unchanged, tag_name: 'v1.2.4' }, { ...unchanged, target_commitish: otherSha },
        { ...unchanged, draft: undefined }, { ...unchanged, draft: false }, { ...unchanged, assets: uploaded.slice(1) },
        { ...unchanged, assets: [uploaded[0], ...uploaded] },
    ]) {
        const fixture = githubFixture(unchanged);
        let attempts = 0;
        const api = async (method, path, body) => {
            if (method === 'PATCH') {
                attempts++;
                throw Object.assign(new Error('Disconnected'), { unconfirmed: true });
            }
            if (attempts && path.endsWith('/releases/7')) return observed;
            return fixture.api(method, path, body);
        };
        await assert.rejects(publishRelease(api, fixture.upload, repository, plan, bundle, runUrl),
            /could not be confirmed|different commit|no matching Git tag|missing required assets|Duplicate release asset/);
        assert.equal(attempts, 1);
        assert.deepEqual(fixture.transfers, []);
    }
});

test('a moved tag stops publication even when the draft is unchanged', async () => {
    const fixture = githubFixture({ ...draft, assets: uploaded });
    let attempts = 0;
    const api = async (method, path, body) => {
        if (method === 'PATCH') {
            attempts++;
            throw Object.assign(new Error('Disconnected'), { unconfirmed: true });
        }
        if (attempts && path.includes('/git/ref/')) return { object: { type: 'commit', sha: otherSha } };
        return fixture.api(method, path, body);
    };
    await assert.rejects(publishRelease(api, fixture.upload, repository, plan, bundle, runUrl), /no matching Git tag/);
    assert.equal(attempts, 1);
});

test('a lost draft creation response cannot repeat the POST or start an upload', async () => {
    const fixture = githubFixture();
    const api = async (method, path, body) => {
        const result = await fixture.api(method, path, body);
        if (method === 'POST' && path.endsWith('/releases')) throw Object.assign(new Error('Disconnected'), { unconfirmed: true });
        return result;
    };
    await assert.rejects(publishRelease(api, fixture.upload, repository, plan, bundle, runUrl), /Disconnected/);
    assert.equal(fixture.calls.filter(call => call.method === 'POST' && call.path.endsWith('/releases')).length, 1);
    assert.deepEqual(fixture.transfers, []);
    assert.equal(fixture.current().draft, true);
});

test('assets require the matching checksum and archive name', async context => {
    const directory = await mkdtemp(join(tmpdir(), 'clutch-release-assets-'));
    context.after(() => rm(directory, { recursive: true, force: true }));
    const names = [`Clutch-CS-Setup-${plan.tag}-win-x64.zip`, `Clutch-CS-Source-${plan.tag}.zip`];
    const files = [];
    const bytes = Buffer.from('archive fixture');
    for (const name of names) {
        const file = join(directory, name);
        await writeFile(file, bytes);
        await writeFile(`${file}.sha256`, `${createHash('sha256').update(bytes).digest('hex')}  ${name}\n`);
        files.push(file, `${file}.sha256`);
    }
    const assets = await releaseAssets(directory, plan.tag);
    assert.deepEqual(assets.map(item => item.path), files);
    for (const asset of assets) {
        const content = await readFile(asset.path);
        assert.equal(asset.size, content.length);
        assert.equal(asset.digest, `sha256:${createHash('sha256').update(content).digest('hex')}`);
    }
    for (const name of names) {
        const file = join(directory, name);
        await writeFile(file, 'corrupted');
        await assert.rejects(releaseAssets(directory, plan.tag), /checksum/);
        await writeFile(file, bytes);
    }
    await rm(join(directory, names[1]));
    await assert.rejects(releaseAssets(directory, plan.tag), /Source/);
});
