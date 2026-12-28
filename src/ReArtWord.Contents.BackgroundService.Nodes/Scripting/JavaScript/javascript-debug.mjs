import { Session } from 'node:inspector/promises';
import { readFile, writeFile, rename, unlink } from 'node:fs/promises';
import { existsSync } from 'node:fs';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';
import { setTimeout as delay } from 'node:timers/promises';
import { isMainThread, parentPort, Worker, workerData } from 'node:worker_threads';

/** 同じスレッドの停止中は再開操作を処理できないため、ワーカーからこの試験のメインスレッドに接続します。
 * https://nodejs.org/api/inspector.html#support-of-breakpoints
 * @returns 停止点の登録完了です。ネットワークの待ち受けは開始しません。
 */
export async function attachDebuggerAsync(root)
{
    await new Promise((resolve, reject) =>
    {
        const control = new Worker(new URL(import.meta.url), { workerData: root });
        control.once('error', reject);
        control.once('message', resolve);
    });
}

/** getter や利用者の文字列化処理を呼ばず、現在のフレームの単純な値だけを返します。
 * @returns 変数名と表示用の値です。
 */
async function localsAsync(session, frame)
{
    const values = Object.create(null);
    for (const scope of frame.scopeChain.filter(item => ['local', 'block'].includes(item.type)))
    {
        const properties = await session.post('Runtime.getProperties', { objectId: scope.object.objectId, ownProperties: true });
        for (const item of properties.result)
        {
            if ((24) <= (Object.keys(values).length))
            {
                return values;
            }
            if (item.value && ['string', 'boolean', 'number', 'bigint'].includes(item.value.type))
            {
                values[item.name.slice(0, 80)] ??= String(item.value.unserializableValue ?? item.value.value).slice(0, 256);
            }
        }
    }
    return values;
}

/** 親プロセスがこの停止番号を指定して応答するまで、試験対象だけを止めます。
 * @returns 次の実行行で止めるかです。
 */
async function waitForCommandAsync(root, pause)
{
    const temporary = join(root, 'pause.tmp');
    await writeFile(temporary, JSON.stringify(pause));
    await rename(temporary, join(root, 'pause.json'));
    const step = join(root, `step-${pause.sequence}`);
    const resume = join(root, `continue-${pause.sequence}`);
    while (!existsSync(step) && !existsSync(resume))
    {
        await delay(25);
    }
    const next = existsSync(step);
    await unlink(next ? step : resume);
    return next;
}

/** スクリプト ID をファイル名に対応させ、ホストやパッケージ内部での停止を除きます。
 * @returns 試験の開始準備です。
 */
async function watchAsync(root)
{
    const session = new Session();
    session.connectToMainThread();
    const points = JSON.parse(await readFile(join(root, 'breakpoints.json'), 'utf8'));
    const base = pathToFileURL(join(root, 'clutch_node')).href + '/';
    const files = new Map();
    let sequence = 0;
    session.on('Debugger.scriptParsed', ({ params }) =>
    {
        if (params.url.startsWith(base))
        {
            files.set(params.scriptId, decodeURIComponent(params.url.slice(base.length)));
        }
    });
    await session.post('Debugger.enable');
    for (const point of points.length ? points : ['main.mjs:1'])
    {
        const [name, line] = point.split(':');
        await session.post('Debugger.setBreakpointByUrl', { url: pathToFileURL(join(root, 'clutch_node', name)).href, lineNumber: Number(line) - 1 });
    }
    session.on('Debugger.paused', async ({ params }) =>
    {
        const frame = params.callFrames[0];
        const file = files.get(frame.location.scriptId);
        if (!file)
        {
            await session.post('Debugger.resume');
            return;
        }
        const stack = params.callFrames.filter(item => files.has(item.location.scriptId)).slice(0, 16)
            .map(item => `${item.functionName.slice(0, 80)} · ${files.get(item.location.scriptId)}:${item.location.lineNumber + 1}`);
        const variables = await localsAsync(session, frame);
        sequence++;
        const step = await waitForCommandAsync(root, { sequence, file, line: frame.location.lineNumber + 1, variables, stack });
        await session.post(step ? 'Debugger.stepInto' : 'Debugger.resume');
    });
    parentPort.postMessage(true);
}

if (!isMainThread)
{
    // Inspector の接続だけではイベントループを保持しないため、親の試験が終わるまでポートを保持します。
    parentPort.ref();
    await watchAsync(workerData);
}
