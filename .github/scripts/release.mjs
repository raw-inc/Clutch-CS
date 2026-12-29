import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { createReadStream } from 'node:fs';
import { appendFile, readFile, lstat } from 'node:fs/promises';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { debianPackage, inspectDebianPackage } from '../../installer/debian-package.mjs';
import { parseReleaseVersion } from '../../installer/release-version.mjs';
import { githubApi, uploadAssets } from './release-github.mjs';
import { releaseNotes } from './release-notes.mjs';

// PRの統合方法によらず、版名と統合後のコミットを固定する。
export function planRelease(event) {
    const pr = event.pull_request;
    const repository = event.repository?.full_name;
    if (event.action !== 'closed' || pr?.merged !== true || pr.base?.ref !== 'main'
        || !repository || pr.base.repo?.full_name !== repository || pr.head?.repo?.full_name !== repository
        || !pr.head.ref?.startsWith('release/')) {
        return null;
    }
    const tag = pr.head.ref.slice('release/'.length);
    const version = parseReleaseVersion(tag);
    if (!version) return null;
    if (!/^[0-9a-f]{40}$/.test(pr.merge_commit_sha)) {
        throw new Error('The merged commit SHA is missing or invalid.');
    }
    return { tag, version, sha: pr.merge_commit_sha, prerelease: version.includes('-') };
}

function releaseFiles(tag, linuxAmd64) {
    const names = [`Clutch-CS-Setup-${tag}-win-x64.zip`, `Clutch-CS-Source-${tag}.zip`];
    if (linuxAmd64) names.push(debianPackage(tag).name);
    return names;
}

// 配布時と再開時で同じ内容を照合できるよう、チェックサム自体も含めて GitHub の digest 形式で保持します。
export async function releaseAssets(directory, tag, { linuxAmd64 = false, sha } = {}) {
    const files = [];
    for (const name of releaseFiles(tag, linuxAmd64)) {
        const path = join(directory, name);
        const checksum = `${path}.sha256`;
        for (const file of [path, checksum]) {
            const entry = await lstat(file);
            if (!entry.isFile() || entry.size === 0) throw new Error(`Missing release asset: ${file}`);
        }
        const hash = createHash('sha256');
        let size = 0;
        for await (const chunk of createReadStream(path)) {
            hash.update(chunk);
            size += chunk.length;
        }
        const digest = hash.digest('hex');
        const bytes = await readFile(checksum);
        const expected = bytes.toString('utf8').trim().split(/\s+/);
        if (expected.length !== 2 || expected[0].toLowerCase() !== digest || expected[1] !== name) {
            throw new Error(`The release asset does not match its checksum: ${name}`);
        }
        files.push({ name, path, size, digest: `sha256:${digest}` }, {
            name: `${name}.sha256`, path: checksum, size: bytes.length,
            digest: `sha256:${createHash('sha256').update(bytes).digest('hex')}`,
        });
    }
    if (linuxAmd64) {
        inspectDebianPackage(join(directory, debianPackage(tag).name), tag, sha);
        const source = `Clutch-CS-Source-${tag}`;
        const info = JSON.parse(execFileSync('unzip', ['-p', join(directory, source + '.zip'), source + '/SOURCE-INFO.json'], { encoding: 'utf8' }));
        if (info.commit !== sha || info.releaseId !== tag) throw new Error('The source archive does not match the Debian build.');
    }
    return files;
}

// タグ指定でアップロードするため、同じ名前の Draft が複数あればどれにも書き込みません。
async function findRelease(api, root, tag) {
    const pageSize = 100;
    let found;
    for (let page = 1; ; page++) {
        const releases = await api('GET', `${root}/releases?per_page=${pageSize}&page=${page}`);
        if (!Array.isArray(releases)) throw new Error('Existing releases could not be inspected.');
        for (const release of releases) {
            if (release.tag_name !== tag) continue;
            if (found) throw new Error(`Multiple releases match ${tag}.`);
            found = release;
        }
        if (releases.length < pageSize) return found;
    }
}

function checkRelease(release, id, plan, taggedCommit) {
    if (!release) throw new Error(`Release ${id} could not be confirmed.`);
    if (release.target_commitish !== plan.sha) throw new Error(`Release ${id} belongs to a different commit.`);
    if (!Number.isSafeInteger(id) || id <= 0 || release.id !== id || release.tag_name !== plan.tag
        || typeof release.draft !== 'boolean' || !Array.isArray(release.assets)) {
        throw new Error(`Release ${id} for ${plan.tag} could not be confirmed.`);
    }
    if (taggedCommit !== plan.sha && (!release.draft || taggedCommit !== null)) {
        throw new Error(`Release ${id} has no matching Git tag for the merged commit.`);
    }
    if (!release.draft && !release.html_url) throw new Error(`The published release ${id} has no URL.`);
}

async function inspectRelease(api, root, plan, id) {
    const current = await api('GET', `${root}/releases/${id}`);
    checkRelease(current, id, plan, await releaseCommit(api, root, plan.tag));
    return current;
}

// GitHub は転送失敗時に空の starter を残す場合があります。削除できるのは同じ Draft のその ID だけです。
// https://docs.github.com/en/rest/releases/assets#upload-a-release-asset
function pendingAssets(release, assets) {
    const files = [];
    const empty = [];
    if (release.assets.some(item => /[.]deb(?:[.]sha256)?$/.test(item.name) && !assets.some(file => file.name === item.name))) {
        throw new Error('The release already contains a different Debian asset set.');
    }
    for (const file of assets) {
        const matches = release.assets.filter(asset => asset.name === file.name);
        const asset = matches[0];
        if (matches.length > 1) throw new Error(`Duplicate release asset: ${file.name}`);
        if (!asset) {
            files.push(file.path);
        } else if (asset.state === 'starter' && asset.size === 0 && Number.isSafeInteger(asset.id) && asset.id > 0) {
            empty.push(asset.id);
            files.push(file.path);
        } else if (asset.state !== 'uploaded' || asset.size !== file.size || asset.digest !== file.digest) {
            throw new Error(`Release ${release.id} asset differs or is unconfirmed: ${file.name}`);
        }
    }
    return { files, empty };
}

function checkAssets(release, assets) {
    if (pendingAssets(release, assets).files.length) throw new Error(`Release ${release.id} is missing required assets.`);
}

// 公開要求の応答が途切れても、既にタグが作られていることがあります。作成・転送からやり直さず、
// 元の ID で同じ Draft と配布物を確認した場合だけ、公開の PATCH をもう一度送ります。
async function publishDraft(api, root, plan, id, assets, body) {
    const path = `${root}/releases/${id}`;
    for (let attempt = 0; attempt < 2; attempt++) {
        let published;
        try {
            published = await api('PATCH', path, {
                body, draft: false, prerelease: plan.prerelease, make_latest: plan.prerelease ? 'false' : 'legacy',
            });
        } catch (error) {
            if (!error.unconfirmed) throw error;
            console.warn(`${error.message}; checking release ${id}.`);
        }
        if (published == null) {
            const current = await inspectRelease(api, root, plan, id);
            checkAssets(current, assets);
            if (current.draft) continue;
            return { url: current.html_url, alreadyPublished: false };
        }
        checkRelease(published, id, plan, await releaseCommit(api, root, plan.tag));
        checkAssets(published, assets);
        if (published.draft) throw new Error(`Release ${id} was not published.`);
        return { url: published.html_url, alreadyPublished: false };
    }
    throw new Error(`Release ${id} is still a draft after two publication attempts.`);
}

export async function publishRelease(api, upload, repository, plan, assets, runUrl) {
    const expected = releaseFiles(plan.tag, plan.linuxAmd64).flatMap(name => [name, name + '.sha256']);
    const names = new Set(assets.map(file => file.name));
    if (plan.linuxAmd64) {
        if (assets.length !== expected.length || expected.some(name => !names.has(name))
            || assets.some(file => !(file.size > 0) || !/^sha256:[a-f0-9]{64}$/.test(file.digest))) {
            throw new Error('Both archives, the Debian package and their checksums are required.');
        }
    } else if (assets.length !== expected.length || names.size !== expected.length || assets.some(file => !/[.]zip(?:[.]sha256)?$/.test(file.name))) {
        throw new Error('Both archives and their checksums are required.');
    }
    const root = `/repos/${repository}`;
    const taggedCommit = await releaseCommit(api, root, plan.tag);
    if (taggedCommit && taggedCommit !== plan.sha) throw new Error('This version tag already points to a different commit.');
    let release = await findRelease(api, root, plan.tag);
    if (release) {
        checkRelease(release, release.id, plan, taggedCommit);
        if (!release.draft) {
            checkAssets(release, assets);
            return { url: release.html_url, alreadyPublished: true };
        }
    }
    const notes = await api('POST', `${root}/releases/generate-notes`, {
        tag_name: plan.tag, target_commitish: plan.sha,
    });
    const body = releaseNotes(notes.body, runUrl);
    if (!release) {
        release = await api('POST', `${root}/releases`, {
            tag_name: plan.tag, target_commitish: plan.sha, name: `Clutch-CS ${plan.tag}`,
            body, draft: true, prerelease: plan.prerelease,
        });
        checkRelease(release, release?.id, plan, taggedCommit);
        if (!release.draft) throw new Error('GitHub did not create a draft release.');
    } else {
        release = await inspectRelease(api, root, plan, release.id);
    }
    if (release.draft) {
        const pending = pendingAssets(release, assets);
        for (const assetId of pending.empty) await api('DELETE', `${root}/releases/assets/${assetId}`);
        if (pending.files.length) {
            await upload(plan.tag, pending.files, repository);

            // gh の終了コードだけでは、元の Draft に全ファイルがそろったことは保証できません。
            release = await inspectRelease(api, root, plan, release.id);
        }
    }
    checkAssets(release, assets);
    if (!release.draft) return { url: release.html_url, alreadyPublished: true };
    return publishDraft(api, root, plan, release.id, assets, body);
}

// 公開した版だけを取り込み、CI実行中にmainへ加わった次の版は含めない。
export async function syncDevelop(api, repository, plan) {
    const root = `/repos/${repository}`;
    const release = await api('GET', `${root}/releases/tags/${encodeURIComponent(plan.tag)}`);
    if (!release || release.draft !== false || release.tag_name !== plan.tag) {
        throw new Error('The release must be published before merging into develop.');
    }
    if (await releaseCommit(api, root, plan.tag) !== plan.sha) {
        throw new Error('The published release tag does not match the merged commit.');
    }
    const main = await api('GET', `${root}/compare/${plan.sha}...main`);
    if (!main || !['identical', 'ahead'].includes(main.status)) {
        throw new Error('The released commit is no longer contained in main.');
    }
    try {
        const merged = await api('POST', `${root}/merges`, {
            base: 'develop', head: plan.sha, commit_message: `chore: merge ${plan.tag} release into develop`,
        });
        if (merged !== null && !/^[0-9a-f]{40}$/.test(merged?.sha)) {
            throw new Error('The merge result could not be confirmed.');
        }
        return { alreadyMerged: merged === null, sha: merged?.sha };
    } catch (error) {
        if (error.status !== 409) throw error;
    }
    return openSyncPullRequest(api, repository, plan, release.html_url);
}

// 競合時だけPRに切り替える。再実行でPRを重複作成せず、手動の競合解消を上書きしない。
async function openSyncPullRequest(api, repository, plan, releaseUrl) {
    const root = `/repos/${repository}`;
    const branch = `feature/sync-${plan.tag}-to-develop`;
    const query = new URLSearchParams({ state: 'all', base: 'develop', head: `${repository.split('/')[0]}:${branch}`, per_page: '1' });
    const pulls = await api('GET', `${root}/pulls?${query}`);
    if (!Array.isArray(pulls)) throw new Error('Existing develop sync PRs could not be inspected.');
    const existing = pulls[0];
    if (existing) {
        if (!existing.html_url) throw new Error('The existing develop sync PR could not be confirmed.');
        if (existing.merged_at) {
            throw new Error(`The previous sync PR was merged, but the released commit still conflicts with develop. Review the merge history: ${existing.html_url}`);
        }
        if (existing.state !== 'open') {
            throw new Error(`The develop sync PR was closed without merging. Review or reopen it: ${existing.html_url}`);
        }
        return { alreadyCreated: true, url: existing.html_url };
    }

    let reference = await api('GET', `${root}/git/ref/heads/${branch}`);
    if (!reference) {
        reference = await api('POST', `${root}/git/refs`, { ref: `refs/heads/${branch}`, sha: plan.sha });
    }
    if (reference?.object?.type !== 'commit' || reference.object.sha !== plan.sha) {
        throw new Error('The develop sync branch does not point to the published commit; it was not overwritten.');
    }
    const pull = await api('POST', `${root}/pulls`, {
        base: 'develop', head: branch, title: `chore: merge ${plan.tag} into develop`,
        body: `公開済みの [Clutch-CS ${plan.tag}](${releaseUrl}) を develop へ自動マージする際に競合が発生しました。\n\n`
            + `対象コミット: \`${plan.sha}\`\n\n`
            + '内容を確認し、競合がある場合は解消してから **Create a merge commit** でマージしてください。',
    });
    if (pull?.state !== 'open' || !pull.html_url) throw new Error('The develop sync PR could not be confirmed.');
    return { alreadyCreated: false, url: pull.html_url };
}

// 軽量タグと注釈付きタグのどちらも、指しているコミットで照合する。
async function releaseCommit(api, root, name) {
    const reference = await api('GET', `${root}/git/ref/tags/${encodeURIComponent(name)}`);
    if (reference === null) return null;
    let object = reference?.object;
    while (object?.type === 'tag') {
        const tag = await api('GET', `${root}/git/tags/${object.sha}`);
        if (!tag) throw new Error('The annotated tag cannot be resolved.');
        object = tag.object;
    }
    if (object?.type !== 'commit' || !/^[0-9a-f]{40}$/.test(object.sha)) throw new Error('The release tag does not point to a commit.');
    return object.sha;
}

async function main() {
    const event = JSON.parse(await readFile(process.env.GITHUB_EVENT_PATH, 'utf8'));
    const plan = planRelease(event);
    if (plan && process.env.RELEASE_LINUX_AMD64 !== undefined) {
        if (!['true', 'false'].includes(process.env.RELEASE_LINUX_AMD64)) throw new Error('Invalid Linux release selection.');
        plan.linuxAmd64 = process.env.RELEASE_LINUX_AMD64 === 'true';
    }
    if (process.argv[2] === 'plan') {
        const output = { eligible: Boolean(plan), ...plan };
        await appendFile(process.env.GITHUB_OUTPUT, Object.entries(output).map(([key, value]) => `${key}=${value}\n`).join(''));
        return;
    }
    if (!['publish', 'sync-develop'].includes(process.argv[2]) || !plan) throw new Error('A merged release/vx.y.z[-suffix] branch is required.');
    if (!process.env.GH_TOKEN) throw new Error('GH_TOKEN is required for release operations.');
    if (process.argv[2] === 'sync-develop') {
        const result = await syncDevelop(githubApi, event.repository.full_name, plan);
        const summary = result.alreadyMerged || !result.url
            ? `${result.alreadyMerged ? 'Already merged' : 'Merged'}: ${plan.tag} into develop`
            : `${result.alreadyCreated ? 'Existing' : 'Created'} conflict resolution PR: [${plan.tag}](${result.url}) — resolve conflicts and merge manually.`;
        await appendFile(process.env.GITHUB_STEP_SUMMARY, `${summary}\n`);
        return;
    }
    const assets = await releaseAssets(process.argv[3], plan.tag, plan);
    const runUrl = `${process.env.GITHUB_SERVER_URL}/${event.repository.full_name}/actions/runs/${process.env.GITHUB_RUN_ID}`;
    const result = await publishRelease(githubApi, uploadAssets, event.repository.full_name, plan, assets, runUrl);
    await appendFile(process.env.GITHUB_STEP_SUMMARY, `${result.alreadyPublished ? 'Already published' : 'Published'}: [Clutch-CS ${plan.tag}](${result.url})\n`);
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
    try {
        await main();
    } catch (error) {
        // 通信エラーの cause や gh の標準エラーには、応答本文や認証情報が含まれることがあります。
        console.error(error.message);
        process.exitCode = 1;
    }
}
