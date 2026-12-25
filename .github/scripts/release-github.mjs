import { execFile } from 'node:child_process';
import { promisify } from 'node:util';

const run = promisify(execFile);

// 同期実行では転送中に相手が接続を閉じても fetch が切断を処理できず、公開時に古い接続を使うことがあります。
// https://github.com/raw-inc/Clutch-CS/issues/277
export async function uploadAssets(tag, files, repository) {
    try {
        // 再開時に不足しているファイルだけを受け取ります。同名ファイルの削除は gh に任せません。
        await run('gh', ['release', 'upload', tag, ...files, '--repo', repository], { windowsHide: true });
    } catch (error) {
        // 子プロセスの出力や起動引数には認証情報が含まれる可能性があるため、終了理由だけを残します。
        const status = error.stderr?.match(/\bHTTP (401|403)\b/)?.[1];
        const detail = status ? `HTTP ${status}` : error.code === 4 ? 'authentication required (exit 4)'
            : error.signal ? `signal ${error.signal}` : `exit ${error.code}`;
        throw new Error(`GitHub release upload ${tag} failed: ${detail}`, { cause: error });
    }
}

// 通信断と HTTP の拒否を分けます。再送できるか判断するのは個々の操作の呼出元です。
export async function githubApi(method, path, body) {
    const stage = `GitHub ${method} ${path}`;
    let response;
    try {
        response = await fetch(`${process.env.GITHUB_API_URL || 'https://api.github.com'}${path}`, {
            method,
            headers: {
                Authorization: `Bearer ${process.env.GH_TOKEN}`,
                Accept: 'application/vnd.github+json',
                'Content-Type': 'application/json',
                'X-GitHub-Api-Version': '2026-03-10',
            },
            body: body === undefined ? undefined : JSON.stringify(body),
            // 10 分の公開ジョブ内で結果を照会できるよう、JSON の応答待ちだけを区切ります。
            signal: AbortSignal.timeout(60_000),
        });
        if (response.ok) {
            if (response.status === 204 && method !== 'GET') return null;
            const result = await response.json();
            if (result == null) throw new Error('Empty GitHub response');
            return result;
        }
    } catch (error) {
        // 本文の受信中に接続が切れた場合も、サーバーでは処理が終わっている可能性があります。
        const code = error.cause?.code ?? error.name;
        throw Object.assign(new Error(`${stage} failed: response unconfirmed (${code})`, { cause: error }), { unconfirmed: true });
    }
    await response.body?.cancel().catch(() => {});
    if (method === 'GET' && response.status === 404) return null;
    const { status } = response;
    throw Object.assign(new Error(`${stage} failed: HTTP ${status}`), { status, unconfirmed: status === 408 || status >= 500 });
}
