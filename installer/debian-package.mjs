import { parseReleaseVersion } from './release-version.mjs';
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { constants, createReadStream } from 'node:fs';
import { chmod, copyFile, cp, lstat, mkdir, mkdtemp, readFile, readdir, rm, writeFile } from 'node:fs/promises';
import { isDeepStrictEqual } from 'node:util';
import { join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { gzipSync } from 'node:zlib';
import { tmpdir } from 'node:os';

const components = {
    core: 'Clutch-CS.CoreService',
    updater: 'ReArtWord.Contents.BackgroundService.Updater',
    client: 'Clutch-CS.ClientHost',
    cli: 'ReArtWord.Contents.BackgroundService.CommandLine',
};
const kitPath = '/usr/lib/clutch-cs';
const maintainer = 'Clutch-CS <56930779+kabayaki-sauce@users.noreply.github.com>';
const gui = 'ReArtWord.Contents.BackgroundService.Installer';

/**
 * UTF-8 の配布情報を読み込みます。
 * @returns 解析した JSON オブジェクトです。
 */
const readJson = async path => JSON.parse(await readFile(path, 'utf8'));

/**
 * 製品版のタグから Debian 用の版と配布名を決めます。
 * @returns アーカイブ名と Debian の版です。
 */
export function debianPackage(tag)
{
    const version = parseReleaseVersion(tag);
    if (!version)
    {
        throw new Error('A valid vMAJOR.MINOR.PATCH[-prerelease] tag is required.');
    }
    return {
        name: `Clutch-CS-${tag}-linux-amd64.deb`,
        version: version.replace('-', '~') + '-1',
    };
}

/** アーカイブ内部のパッケージ名、版、CPU とコミットを照合します。 */
export function inspectDebianPackage(path, tag, sha)
{
    const fields = { Package: 'clutch-cs', Version: debianPackage(tag).version, Architecture: 'amd64', 'X-Clutch-CS-Commit': sha };
    for (const [key, value] of Object.entries(fields))
    {
        const actual = execFileSync('dpkg-deb', ['--field', resolve(path), key], { encoding: 'utf8' }).trim();
        if (!value || actual !== value)
        {
            throw new Error(`Unexpected Debian ${key}: ${actual}`);
        }
    }
}

/**
 * 大きな配布物を分割して読み、SHA-256 を計算します。
 * @returns 小文字の16進数で表したハッシュです。
 */
async function hash(path)
{
    const digest = createHash('sha256');
    for await (const chunk of createReadStream(path))
    {
        digest.update(chunk);
    }
    return digest.digest('hex');
}

/**
 * 必須ファイルの種類、サイズ、実行権限を確認します。
 * @returns 検証したファイルの属性です。
 */
async function checkFile(path, executable = false)
{
    const entry = await lstat(path);
    if (!entry.isFile() || !entry.size || (executable && !(entry.mode & 0o100)))
    {
        throw new Error(`Invalid package file: ${path}`);
    }
    return entry;
}

/**
 * 配布元には触れず、コピーしたファイルの書き込みを所有者に限定します。
 * @returns 権限設定の完了です。
 */
async function normalize(directory)
{
    await chmod(directory, 0o755);
    for (const item of await readdir(directory, { withFileTypes: true }))
    {
        const path = join(directory, item.name);
        if (item.isDirectory())
        {
            await normalize(path);
        }
        else if (item.isFile())
        {
            await chmod(path, (await lstat(path)).mode & 0o111 ? 0o755 : 0o644);
        }
        else
        {
            throw new Error(`Unexpected link or special file: ${path}`);
        }
    }
}

/**
 * 同じコミットとランタイムから作った配布一式かを、同梱 Updater まで確認します。
 * @returns 全コンポーネントの照合結果です。
 */
export async function verifyKit(root, tag, sha, runtime)
{
    if (!/^[0-9a-f]{40}$/.test(sha) || !/^\d+\.\d+\.\d+$/.test(runtime))
    {
        throw new Error('Specify the full commit SHA and runtime version.');
    }
    const version = `${tag.slice(1)}+${sha}`;
    const manifests = {};
    for (const [component, entry] of Object.entries(components))
    {
        const directory = join(root, component);
        const manifest = await readJson(join(directory, 'release-manifest.json'));
        if (manifest.platform !== 'linux-x64' || manifest.releaseId !== tag || manifest.entryPoint !== entry
            || manifest.expectedBuildVersion !== version || !manifest.files?.some(file => file.path === entry && file.executable))
        {
            throw new Error(`Unexpected ${component} release manifest.`);
        }
        const paths = new Set();
        for (const file of manifest.files)
        {
            if (paths.has(file.path) || file.path.split(/[\\/]/).some(part => !part || part === '.' || part === '..'))
            {
                throw new Error(`Invalid manifest path: ${file.path}`);
            }
            paths.add(file.path);
            const path = join(directory, file.path);
            const info = await lstat(path);
            if (!info.isFile() || info.size !== file.size || (file.executable && !(info.mode & 0o100))
                || (await hash(path)) !== file.sha256.toLowerCase())
            {
                throw new Error(`Manifest mismatch: ${path}`);
            }
        }
        manifests[component] = manifest;
    }
    const fleet = await readJson(join(root, 'fleet-release.json'));
    if (!isDeepStrictEqual(fleet.manifest, manifests.core)
        || !isDeepStrictEqual(fleet.variants, [{ manifest: manifests.core, relativePayloadPath: 'core' }])
        || !isDeepStrictEqual(fleet.client, { manifest: manifests.client, relativePayloadPath: 'client' }))
    {
        throw new Error('The fleet release does not match the packaged components.');
    }
    for (const component of ['core', 'client'])
    {
        const updater = await readJson(join(root, component, 'updater/release-manifest.json'));
        if (!isDeepStrictEqual(updater, manifests.updater))
        {
            throw new Error(`Unexpected bundled updater in ${component}.`);
        }
        const files = new Map(manifests[component].files.map(file => [file.path, file]));
        for (const file of updater.files)
        {
            const installed = files.get('updater/' + file.path) ?? files.get(file.path);
            if (installed?.sha256 !== file.sha256)
            {
                throw new Error(`Missing updater file: ${file.path}`);
            }
        }
    }
    for (const [folder, entry] of [['', gui], ...Object.entries(components)])
    {
        const config = await readJson(join(root, folder, entry + '.runtimeconfig.json'));
        const frameworks = config.runtimeOptions.includedFrameworks;
        if (!frameworks?.length || frameworks.some(item => item.version !== runtime))
        {
            throw new Error(`Unexpected runtime: ${entry}`);
        }
    }
    const metadata = await readJson(join(root, gui + '.deps.json'));
    if (!metadata.libraries?.[gui + '/' + tag.slice(1)] || !manifests.client.files.some(file => /^wwwroot\/_framework\/dotnet[.]native.*[.]wasm$/.test(file.path)))
    {
        throw new Error('Missing WebAssembly or unexpected installer version.');
    }
    if (await hash(join(root, 'LICENSE')) !== await hash(new URL('../LICENSE', import.meta.url)))
    {
        throw new Error('The license does not match the source.');
    }
    const native = await readJson(join(root, 'native-build.json'));
    const skia = await readJson(new URL('../eng/native-skia/build.json', import.meta.url));
    if (native.runtimeIdentifier !== 'linux-x64' || native.library !== 'libSkiaSharp.so' || native.dngEnabled !== false
        || native.piexEnabled !== false || native.sourceCommit !== skia.commit || native.packageVersion !== skia.packageVersion
        || native.patchSha256.toLowerCase() !== await hash(new URL('../eng/native-skia/msvc-headers.patch', import.meta.url))
        || native.sha256.toLowerCase() !== await hash(join(root, native.library)))
    {
        throw new Error('Unexpected Skia build.');
    }
    for (const file of ['LICENSE', 'THIRD-PARTY-NOTICES.txt', 'installer/Install-Offline.ps1', 'core/libporta_pty.so',
        'client/wwwroot/_framework/blazor.webassembly.js'])
    {
        await checkFile(join(root, file));
    }
    await checkFile(join(root, 'Clutch-CS-Setup'), true);
    await checkFile(join(root, 'core/tools/signal-capture/SignalCapture'), true);
}

/**
 * サービス登録を行わない配布用フォルダーと起動コマンドを用意します。
 * @returns パッケージ構成の作成完了です。
 */
async function stageKit(root, source, tag, sha, runtime)
{
    const destination = join(root, kitPath);
    await mkdir(join(root, 'usr/bin'), { recursive: true });
    await mkdir(join(root, 'usr/share/doc/clutch-cs'), { recursive: true });
    await cp(source, destination, { recursive: true, verbatimSymlinks: true });
    const manual = join(root, 'usr/share/man/man1');
    await mkdir(manual, { recursive: true });
    for (const [command, entry] of [['clutch-cs', 'cli/' + components.cli], ['clutch-cs-setup', 'Clutch-CS-Setup']])
    {
        await writeFile(join(root, 'usr/bin', command), `#!/bin/sh\nexec "${kitPath}/${entry}" "$@"\n`, { mode: 0o755 });
        const page = await readFile(new URL(`debian/${command}.1`, import.meta.url));
        await writeFile(join(manual, command + '.1.gz'), gzipSync(page, { level: 9 }));
    }
    const docs = join(root, 'usr/share/doc/clutch-cs');
    const license = await readFile(new URL('../LICENSE', import.meta.url), 'utf8');
    const notice = license.split('Clutch-CS is offered under')[0];
    await writeFile(join(docs, 'copyright'), notice + `See /usr/share/common-licenses/LGPL-3 and /usr/share/common-licenses/GPL-3.
The original license and third-party notices are in ${kitPath}/LICENSE
and ${kitPath}/THIRD-PARTY-NOTICES.txt.
`);
    const date = new Date().toUTCString().replace('GMT', '+0000');
    await writeFile(join(docs, 'changelog.Debian.gz'), gzipSync(`clutch-cs (${debianPackage(tag).version}) trixie; urgency=medium

  * Package the Clutch-CS ${tag} setup kit and command line client.

 -- ${maintainer}  ${date}
`, { level: 9 }));
    await normalize(join(root, 'usr'));
    await verifyKit(destination, tag, sha, runtime);
    const installedSize = execFileSync('du', ['-sk', join(root, 'usr')], { encoding: 'utf8' }).split(/\s/)[0];
    await mkdir(join(root, 'DEBIAN'), { mode: 0o755 });
    await writeFile(join(root, 'DEBIAN/control'), `Package: clutch-cs
Version: ${debianPackage(tag).version}
Architecture: amd64
Section: utils
Priority: optional
Maintainer: ${maintainer}
Homepage: https://github.com/raw-inc/Clutch-CS
Installed-Size: ${installedSize}
X-Clutch-CS-Commit: ${sha}
Depends: libc6, libgcc-s1, libstdc++6, libicu76, libssl3t64, libgssapi-krb5-2, zlib1g, libfontconfig1, libfreetype6, libharfbuzz0b, libx11-6, libice6, libsm6, libxrandr2, libxext6, libxi6, libxcursor1, libxrender1, libxfixes3, libgl1
Suggests: libpcap0.8t64, powershell, xdg-utils
Description: setup kit and command-line client for Clutch-CS
 Configure workflows on connected computers with the setup wizard or CLI.
 This self-contained kit requires AVX2. Installation does not start services.
`);
}

/**
 * 検証済みの配布一式から deb とチェックサムを作成します。
 * @returns 保存したパッケージのパスです。
 */
export async function buildDebianPackage(source, output, tag, sha, runtime)
{
    const { name } = debianPackage(tag);
    const work = await mkdtemp(join(tmpdir(), 'clutch-deb-'));
    try
    {
        const root = join(work, 'root');
        await stageKit(root, resolve(source), tag, sha, runtime);
        const archive = join(work, name);
        execFileSync('dpkg-deb', ['--root-owner-group', '-Zgzip', '-z1', '--build', root, archive]);
        inspectDebianPackage(archive, tag, sha);
        const digest = await hash(archive);
        await mkdir(output, { recursive: true });
        await copyFile(archive, join(output, name), constants.COPYFILE_EXCL);
        await writeFile(join(output, name + '.sha256'), `${digest}  ${name}\n`, { flag: 'wx' });
        return join(output, name);
    }
    finally
    {
        await rm(work, { recursive: true, force: true });
    }
}

if (process.argv[1] === fileURLToPath(import.meta.url))
{
    if (process.argv.length !== 7)
    {
        throw new Error('Usage: node installer/debian-package.mjs KIT OUTPUT TAG COMMIT RUNTIME');
    }
    console.log(await buildDebianPackage(...process.argv.slice(2)));
}
