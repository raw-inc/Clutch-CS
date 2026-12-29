/**
 * リリースブランチと配布物で共通のタグを検証し、製品版を返します。
 * @returns 先頭の v を除いた版名です。無効な場合は null です。
 */
export function parseReleaseVersion(tag)
{
    const match = /^v(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?$/.exec(tag);
    if (!match || match[0] !== tag || match[4]?.split('.').some(part => /^\d+$/.test(part) && (1) < (part.length) && part.startsWith('0')))
    {
        return null;
    }
    return tag.slice(1);
}
