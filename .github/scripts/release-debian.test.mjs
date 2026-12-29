import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { debianPackage } from '../../installer/debian-package.mjs';
import { publishRelease, releaseAssets } from './release.mjs';

const tag = 'v0.6.1-alpha';
const sha = 'a'.repeat(40);
const plan = { tag, version: tag.slice(1), sha, prerelease: true, linuxAmd64: true };
const repository = 'fixtures/clutch-cs';
const deb = `Clutch-CS-${tag}-linux-amd64.deb`;
const source = `Clutch-CS-Source-${tag}`;
const archives = [`Clutch-CS-Setup-${tag}-win-x64.zip`, source + '.zip', deb];
const digest = bytes => createHash('sha256').update(bytes).digest('hex');
const assets = archives.flatMap(file => [file, file + '.sha256']).map(name => ({
    name, path: name, size: name.length, digest: 'sha256:' + digest(name),
}));
const uploaded = assets.map((asset, id) => ({ ...asset, id: id + 1, state: 'uploaded' }));
const linux = { skip: process.platform !== 'linux' };

test('Debian filenames do not change the product version', () => {
    assert.deepEqual(debianPackage(tag), { name: deb, version: '0.6.1~alpha-1' });
    assert.equal(debianPackage('v0.6.1').version, '0.6.1-1');
    assert.equal(debianPackage('v1.2.3-rc.10').version, '1.2.3~rc.10-1');
    for (const invalid of ['1.0.0', 'v01.0.0', 'v1.0.0-rc.01', 'v1.2.3+dev', 'v1.2.3/other']) {
        assert.throws(() => debianPackage(invalid));
    }
});

test('dpkg orders prereleases before the final package', linux, () => {
    const tags = [tag, 'v0.6.1-rc.2', 'v0.6.1-rc.10', 'v0.6.1', 'v0.6.2-alpha'];
    for (let i = 1; i < tags.length; i++) {
        execFileSync('dpkg', ['--compare-versions', debianPackage(tags[i - 1]).version, 'lt', debianPackage(tags[i]).version]);
    }
});

async function fixture(context) {
    const root = await mkdtemp(join(tmpdir(), 'clutch-debian-'));
    context.after(() => rm(root, { recursive: true, force: true }));
    await mkdir(join(root, 'kit', 'DEBIAN'), { recursive: true });
    await mkdir(join(root, source));
    await writeFile(join(root, archives[0]), 'Windows Setup');
    await writeFile(join(root, source, 'SOURCE-INFO.json'), JSON.stringify({ releaseId: tag, commit: sha }));
    execFileSync('python3', ['-m', 'zipfile', '-c', archives[1], source], { cwd: root });
    const sign = async name => {
        const bytes = await readFile(join(root, name));
        await writeFile(join(root, name + '.sha256'), digest(bytes) + '  ' + name + '\n');
    };
    const pack = async (version, commit = sha) => {
        await writeFile(join(root, 'kit/DEBIAN/control'), `Package: clutch-cs
Version: ${version}
Architecture: amd64
Maintainer: Fixture <test@example.com>
X-Clutch-CS-Commit: ${commit}
Description: Offline test package
`);
        execFileSync('dpkg-deb', ['--root-owner-group', '--build', 'kit', deb], { cwd: root });
        await sign(deb);
    };
    await sign(archives[0]);
    await sign(archives[1]);
    return { root, pack, sign };
}

test('valid ZIPs cannot mask missing, empty, corrupt, renamed or mismatched Debian assets', linux, async context => {
    const { root, pack, sign } = await fixture(context);
    const inspect = () => releaseAssets(root, tag, plan);
    assert.equal((await releaseAssets(root, tag)).length, 4);
    await assert.rejects(inspect(), /ENOENT/);
    await writeFile(join(root, deb), '');
    await assert.rejects(inspect(), /Missing/);
    await pack('0.6.1-1');
    await assert.rejects(inspect(), /Version/);
    await pack('0.6.1~alpha-1', 'b'.repeat(40));
    await assert.rejects(inspect(), /Commit/);
    await pack('0.6.1~alpha-1');
    const valid = await inspect();
    assert.deepEqual(valid.map(item => item.name), assets.map(item => item.name));
    const checksum = join(root, deb + '.sha256');
    await rm(checksum);
    await assert.rejects(inspect(), /ENOENT/);
    await writeFile(checksum, '');
    await assert.rejects(inspect(), /Missing/);
    await writeFile(checksum, valid[4].digest.slice(7) + '  other.deb');
    await assert.rejects(inspect(), /checksum/);
    await sign(deb);
    await writeFile(join(root, deb), 'changed');
    await assert.rejects(inspect(), /checksum/);
    await pack('0.6.1~alpha-1');
    await writeFile(join(root, source, 'SOURCE-INFO.json'), JSON.stringify({ releaseId: tag, commit: 'b'.repeat(40) }));
    execFileSync('python3', ['-m', 'zipfile', '-c', archives[1], source], { cwd: root });
    await sign(archives[1]);
    await assert.rejects(inspect(), /source archive/);
});

function draftFixture(initial) {
    const release = { id: 71, draft: true, assets: initial.slice(), tag_name: tag, target_commitish: sha, html_url: 'release' };
    const writes = [];
    const api = async (method, path) => {
        if (method === 'GET' && path.includes('/git/ref/')) return release.draft ? null : { object: { type: 'commit', sha } };
        if (method === 'GET' && path.includes('/releases?')) return [release];
        if (method === 'GET' && path.endsWith('/releases/71')) return release;
        if (method === 'POST' && path.endsWith('/generate-notes')) return { body: 'notes' };
        assert.equal(method, 'PATCH');
        assert.equal(path, '/repos/' + repository + '/releases/71');
        writes.push(method);
        release.draft = false;
        return null; // 公開済みで応答だけが欠落した場合
    };
    return { api, release, writes };
}

test('Linux publication fails before contacting GitHub when one of six inputs is invalid', async () => {
    const unexpected = async () => assert.fail('Unexpected network request');
    for (const invalid of [assets.slice(0, 4), assets.slice(0, 5), [...assets.slice(0, 5), assets[0]],
        [...assets.slice(0, 5), { ...assets[5], size: 0 }], [...assets.slice(0, 5), { ...assets[5], digest: '' }]]) {
        await assert.rejects(publishRelease(unexpected, unexpected, repository, plan, invalid), /required/);
    }
});

test('an interrupted upload resumes only missing Debian data and recovers a lost publication response', async () => {
    const { api, release, writes } = draftFixture(uploaded.slice(0, 4));
    await assert.rejects(publishRelease(api, async (_, files) => {
        assert.deepEqual(files, [deb, deb + '.sha256']);
        release.assets.push(uploaded[4]);
        throw new Error('disconnected');
    }, repository, plan, assets), /disconnected/);
    assert.deepEqual(writes, []);
    const result = await publishRelease(api, async (_, files) => {
        assert.deepEqual(files, [deb + '.sha256']);
        release.assets.push(uploaded[5]);
    }, repository, plan, assets);
    assert.equal(result.url, release.html_url);
    assert.deepEqual(writes, ['PATCH']);
    assert.equal((await publishRelease(api, assert.fail, repository, plan, assets)).alreadyPublished, true);
    assert.deepEqual(writes, ['PATCH']);
});

test('a wrong digest or a missing asset after a lost response never confirms the release', async () => {
    const broken = draftFixture([...uploaded.slice(0, 5), { ...uploaded[5], digest: 'sha256:' + '0'.repeat(64) }]);
    await assert.rejects(publishRelease(broken.api, assert.fail, repository, plan, assets), /differs/);
    assert.deepEqual(broken.writes, []);
    const missing = draftFixture(uploaded);
    const api = async (method, path) => {
        const response = await missing.api(method, path);
        if (method === 'PATCH') missing.release.assets.pop();
        return response;
    };
    await assert.rejects(publishRelease(api, assert.fail, repository, plan, assets), /missing required/);
    assert.deepEqual(missing.writes, ['PATCH']);
    await assert.rejects(publishRelease(missing.api, assert.fail, repository, { ...plan, linuxAmd64: false }, assets.slice(0, 4)), /different Debian/);
});
