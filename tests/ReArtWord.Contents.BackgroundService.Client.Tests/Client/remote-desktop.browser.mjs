import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { createServer } from 'node:http';
import { readFile } from 'node:fs/promises';
import { fileURLToPath } from 'node:url';
import path from 'node:path';
import { setTimeout } from 'node:timers/promises';
import { chromium, firefox } from 'playwright';

/** 実際のRemoteDesktopモジュールを、実機へ入力を送らない接続先で確認します。 */
const root = fileURLToPath(new URL('../../../src/ReArtWord.Contents.BackgroundService.Client/wwwroot/', import.meta.url));
const picture = await readFile(new URL('./fixtures/clipboard-frame.vp9', import.meta.url));
let server, origin;
before(async () =>
{
    server = createServer(async (request, response) =>
    {
        try
        {
            const pathname = new URL(request.url, 'http://localhost').pathname;
            if (pathname === '/')
            {
                response.setHeader('Content-Type', 'text/html; charset=utf-8');
                response.end('<!doctype html><link rel="stylesheet" href="/styles/fonts.css"><link rel="stylesheet" href="/styles/theme.css"><link rel="stylesheet" href="/app.css"><link rel="stylesheet" href="/styles/controls.css"><link rel="stylesheet" href="/styles/status.css"><link rel="stylesheet" href="/remote-desktop.css"><link rel="stylesheet" href="/remote-tools.css"><link rel="stylesheet" href="/styles/workspace.css"><link rel="stylesheet" href="/styles/tools.css"><div class="app-shell"><main class="page remote-tools" style="padding:0"><div id="desktop"></div></main></div>');
                return;
            }
            const file = path.resolve(root, '.' + decodeURIComponent(pathname));
            assert.ok(file.startsWith(root));
            response.setHeader('Content-Type', file.endsWith('.css') ? 'text/css' : file.endsWith('.svg') ? 'image/svg+xml' : file.endsWith('.woff2') ? 'font/woff2' : 'text/javascript');
            response.end(await readFile(file));
        }
        catch
        {
            response.statusCode = 404;
            response.end();
        }
    });
    await new Promise(resolve =>
    {
        server.listen(0, '127.0.0.1', resolve);
    });
    origin = `http://127.0.0.1:${server.address().port}`;
});

after(async () =>
{
    await new Promise(resolve =>
    {
        server?.close(resolve);
    });
});

/** WebSocketへ接続情報またはエンコーダーの応答を返します。
 * @returns 製品と同じヘッダーを持つJSON通知です。
 */
function frame(kind, value)
{
    const payload = Buffer.isBuffer(value) ? value : Buffer.from(JSON.stringify(value)), result = Buffer.alloc(24 + payload.length);
    result.writeInt32BE(kind, 0);
    result.writeInt32BE(payload.length, 8);
    payload.copy(result, 24);
    return result;
}

/** ブラウザーの入力が非同期にWebSocketへ届くまで有限時間だけ待ちます。
 * @returns 指定件数までに届いた操作入力です。
 */
async function inputsAsync(sent, count, signal)
{
    while (sent.filter(item => item[0] === 4).length < count)
    {
        await setTimeout(10, undefined, { signal });
    }
    return sent.filter(item => item[0] === 4);
}

/** 操作欄に隠れているボタンだけ「表示・入力」を開いて選びます。
 * @returns 押下する操作です。
 */
async function desktopControlAsync(page, name)
{
    const controls = page.locator('.desktop-deck > details');
    const button = page.getByRole('button', { name, exact: true });
    if (!await button.isVisible() && await controls.isVisible() && !await controls.evaluate(element => element.open))
    {
        await controls.locator('summary').click();
    }
    return button;
}

// Firefoxの全画面切替中はブラウザーがツールバーへの入力を受け取るため、試験では通知と画面切替の演出を無効にします。
for (const [name, engine, options] of [['Chrome', chromium, { channel: 'chrome' }], ['Firefox', firefox, { firefoxUserPrefs: {
    'full-screen-api.warning.timeout': 0,
    'full-screen-api.transition-duration.enter': '0 0',
    'full-screen-api.transition-duration.leave': '0 0'
} }]])
{
    /** 映像の配信と入力の記録は、このページ専用の模擬接続先で行います。
     * @returns ブラウザーのページと、接続先で観測した操作です。
     */
    async function openDesktopAsync(context, { language = 'en', ...pageOptions } = {})
    {
        const browser = await engine.launch({ headless: true, ...options });
        context.after(() => browser.close());
        const page = await browser.newPage(pageOptions);
        const sent = [], errors = [], connections = [];
        page.on('pageerror', error => errors.push(error.message));
        await page.routeWebSocket('**/client/desktop?*', socket =>
        {
            connections.push(socket);
            let details = null, videoTimer = null, timestamp = 0;
            socket.onClose(() => clearInterval(videoTimer));
            socket.onMessage(message =>
            {
                const bytes = Buffer.from(message), values = Array.from({ length: 6 }, (_, index) => bytes.readInt32BE(index * 4));
                sent.push(values);
                if (values[0] === 9)
                {
                    details = { maximumKeyFrameInterval: values[2], maximumPFrames: values[3] === -1 ? null : values[3], maximumBFrames: values[4], quality: values[5] === -1 ? null : values[5] };
                }
                if (values[0] === 6)
                {
                    socket.send(frame(3, [{ id: 0, encoder: 'fixture', codec: values[2], selection: values[3], framesPerSecond: 60, maximumBitrateKbps: 10240,
                        variableBitrate: true, codecDetails: details, scanCodeInput: true, unicodeInput: true }]));
                    socket.send(frame(4, { sampleRate: 48000, channels: 2, format: 'f32le' }));

                    // 操作の確認中も映像を送り、初回フレーム未受信による再取得を起こしません。
                    clearInterval(videoTimer);
                    videoTimer = setInterval(() =>
                    {
                        const image = frame(2, picture);
                        image.writeInt32BE(1, 12);
                        image.writeBigInt64BE(BigInt(timestamp += 200000), 16);
                        socket.send(image);
                    }, 200);
                    videoTimer.unref();
                }
            });
            socket.send(frame(7, { clusterId: 'test', hostId: 'remote', localAudioMuted: false, codecDetails: true, variableBitrate: true }));
            socket.send(frame(1, [{ id: 0, name: 'Test display', left: 0, top: 0, width: 800, height: 1200, primary: true }]));
        });
        await page.goto(origin);
        await page.evaluate(async locale =>
        {
            const { desktopView } = await import('/remote-desktop.js');
            const { uiIcon } = await import('/ui-icons.js');
            await import('/ui-icon-sprite.js');
            const controller = new AbortController();
            window.notices = [];
            window.keyEvents = [];
            window.lastAction = '';
            const ctx = { signal: controller.signal,

                t: (en, ja) => locale === 'ja' ? ja : en,

                say: value => window.notices.push(value),

                icon: uiIcon,

                peers: async () => [{ hostId: 'remote', clusterId: 'test' }],

                /** 操作の非同期完了と失敗をブラウザーテストから観測します。
                 * @returns 実際にクリックできるボタンです。
                 */
                button(label, action)
                {
                    const button = document.createElement('button');
                    button.textContent = label;
                    button.onclick = async () =>
                    {
                        try
                        {
                            await action();
                            window.lastAction = label;
                        }
                        catch (error)
                        {
                            window.notices.push(error.message);
                        }
                    };
                    return button;
                } };
            window.desktop = await desktopView(document.querySelector('#desktop'), ctx);
            document.querySelector('.desktop-viewport').addEventListener('keydown', event => window.keyEvents.push({ code: event.code, repeat: event.repeat }));
        }, language);
        return { page, sent, errors, connections };
    }

    test(`${name}: 表示モードの短い名前と図柄を接続前後で揃え、読み上げとツールチップでは表示範囲を伝える`, { timeout: 30000 }, async context =>
    {
        const { page, errors } = await openDesktopAsync(context, { language: 'ja', viewport: { width: 1920, height: 1080 } });
        const buttons = page.getByRole('group', { name: '表示モード' }).getByRole('button');
        const names = ['全画面（映像のみ）', '全画面（操作欄付き）', 'ウィンドウ内で映像を最大化'];
        for (const connected of [false, true])
        {
            if (connected)
            {
                await page.getByLabel('Host', { exact: true }).selectOption('remote');
                await page.getByLabel('伝送プリセット', { exact: true }).selectOption('lan');
                await page.getByRole('button', { name: '接続', exact: true }).click();
                await page.waitForFunction(() => document.querySelector('.desktop-connection')?.textContent === '接続中');
            }
            assert.deepEqual(await buttons.allInnerTexts(), ['映像のみ', '操作欄付き', 'ウィンドウ内']);
            const icons = await buttons.evaluateAll(items => items.map(item =>
            {
                const icon = item.querySelector('svg use');
                const bounds = icon.getBBox();
                return { name: item.getAttribute('aria-label'), title: item.title, shape: icon.getAttribute('href'), visible: 0 < bounds.width && 0 < bounds.height };
            }));
            assert.deepEqual(icons.map(item => item.name), names);
            assert.deepEqual(icons.map(item => item.title), names);
            assert.ok(icons.every(item => item.visible));
            assert.equal(new Set(icons.map(item => item.shape)).size, 3);
        }
        await buttons.nth(1).click();
        const exit = page.getByRole('button', { name: '全画面を解除' });

        // Firefox では全画面にすると指定したウィンドウ幅から実際の画面幅に切り替わります。
        // アイコンだけを表示する幅でも、解除ボタンの名前と操作は変わりません。
        assert.equal(await exit.textContent(), '解除');
        assert.equal(await exit.getAttribute('aria-pressed'), 'true');
        assert.equal(await exit.innerText(), await page.evaluate(() => (1680) <= (innerWidth) && (620) <= (innerHeight)) ? '解除' : '');
        await exit.click();
        await page.waitForFunction(() => document.fullscreenElement === null);
        assert.equal(await page.getByRole('button', { name: names[1] }).textContent(), '操作欄付き');
        await buttons.nth(2).click();
        const restore = page.getByRole('button', { name: '表示を元に戻す' });
        assert.equal(await restore.innerText(), '元に戻す');
        await page.keyboard.press('Escape');
        await page.evaluate(() => window.desktop.dispose());
        assert.deepEqual(errors, []);
    });

    test(`${name}: ウィンドウ内で映像を最大化し、サイズ変更後も座標が合い、解除操作は送信しない`, { timeout: 30000 }, async context =>
    {
        const { page, sent, errors, connections } = await openDesktopAsync(context, { hasTouch: true });
        const maximize = page.getByRole('button', { name: 'Maximize video in window', exact: true });
        const restore = page.getByRole('button', { name: 'Restore normal view', exact: true });
        const stage = page.locator('.desktop-viewport');
        await page.evaluate(() =>
        {
            const shell = document.querySelector('.app-shell');
            shell.insertAdjacentHTML('afterbegin', '<header class="topbar">Clutch-CS</header>');
            shell.insertAdjacentHTML('beforeend', '<footer class="app-statusbar">WebUI</footer>');
        });
        assert.ok(await (await desktopControlAsync(page, 'Maximize video in window')).isDisabled());
        await page.getByLabel('Host', { exact: true }).selectOption('remote');
        await page.getByLabel('Transmission preset', { exact: true }).selectOption('lan');
        await page.getByRole('button', { name: 'Connect', exact: true }).click();
        await page.waitForFunction(() => document.querySelector('.desktop-connection')?.textContent === 'Connected');
        await page.getByRole('button', { name: 'Full screen (with controls)', exact: true }).click();
        await page.waitForFunction(() => document.fullscreenElement?.id === 'desktop');
        await maximize.click();
        await restore.waitFor();
        assert.equal(await page.evaluate(() => document.fullscreenElement), null);
        assert.equal(await page.locator('.topbar:visible, .app-statusbar:visible, .desktop-rail:visible, .desktop-deck:visible').count(), 0);
        for (const [width, height] of [[1056, 720], [390, 844]])
        {
            await page.setViewportSize({ width, height });
            await page.waitForFunction(() =>
            {
                const rect = document.querySelector('.desktop-monitor canvas').getBoundingClientRect();
                const scale = Math.min(innerWidth / 800, innerHeight / 1200);
                return Math.abs(rect.width - 800 * scale) < 1 && Math.abs(rect.height - 1200 * scale) < 1;
            });
            assert.deepEqual(await stage.boundingBox(), { x: 0, y: 0, width, height });
            const image = await stage.locator('.desktop-monitor canvas').boundingBox();
            const start = sent.length;
            await page.mouse.click(image.x + image.width / 4, image.y + image.height * 3 / 4);
            while (!sent.slice(start).some(input => input[0] === 2 && input[5] === 0))
            {
                await setTimeout(10, undefined, { signal: context.signal });
            }
            const clicks = sent.slice(start).filter(input => input[0] === 2);
            assert.deepEqual(clicks.map(input => input[5]), [1, 0]);
            assert.ok(clicks.every(([, monitor, x, y]) => monitor === 0 && Math.abs(x - 200) <= 3 && Math.abs(y - 900) <= 3), JSON.stringify(clicks));
        }
        const before = sent.length;
        await page.keyboard.press('Escape');
        await maximize.waitFor();
        assert.equal(await page.locator('.topbar:visible, .app-statusbar:visible').count(), 2);

        // Enter で最大化すると、キーを離す前にボタンから映像へフォーカスが移ります。
        await maximize.focus();
        await page.keyboard.down('Enter');
        await restore.waitFor();
        await page.keyboard.down('Enter');
        await page.keyboard.up('Enter');
        await page.keyboard.press('Escape');
        await maximize.tap();
        await restore.tap();
        await maximize.waitFor();
        await maximize.click();
        await restore.click();
        await maximize.waitFor();
        assert.equal(await maximize.getAttribute('aria-pressed'), 'false');
        assert.equal(await page.evaluate(() => document.fullscreenElement), null);
        assert.equal(connections.length, 1);
        assert.equal(sent.filter(input => input[0] === 6).length, 1);
        assert.deepEqual(sent.slice(before).filter(input => [2, 4].includes(input[0])), []);
        await maximize.click();
        await restore.waitFor();
        await page.keyboard.down('Enter');
        await page.keyboard.down('Enter');
        await page.keyboard.up('Enter');
        const typed = await inputsAsync(sent, 3, context.signal);
        assert.deepEqual(typed.map(input => input.slice(4)), [[13, 1], [13, 1], [13, 0]]);
        await connections[0].close({ code: 1011, reason: 'Desktop.UpstreamDisconnected' });
        await page.waitForFunction(() => document.querySelector('.desktop-connection')?.textContent === 'Connected' &&
            !document.querySelector('[data-windowed-video]'));
        await maximize.waitFor();
        assert.equal(connections.length, 2);
        assert.ok(await restore.isHidden());
        await page.evaluate(() => window.desktop.dispose());
        assert.deepEqual(errors, []);
    });

    test(`${name}: 接続前の全画面と長押し入力を保持し、映像だけの全画面は切断で解除する`, { timeout: 30000 }, async context =>
    {
        const { page, sent, errors, connections } = await openDesktopAsync(context);
        assert.equal(await (await desktopControlAsync(page, 'Full screen (video only)')).isDisabled(), true);
        assert.equal(await page.getByLabel('Video codec', { exact: true }).inputValue(), 'vp9');
        assert.deepEqual(await page.getByLabel('Video codec', { exact: true }).locator('option').allTextContents(), ['VP9']);
        await (await desktopControlAsync(page, 'Full screen (with controls)')).click();
        await page.waitForFunction(() => window.lastAction === 'Full screen (with controls)');
        assert.equal(await page.evaluate(() => document.fullscreenElement?.id), 'desktop');
        assert.equal(sent.length, 0);
        await page.getByLabel('Host', { exact: true }).selectOption('remote');
        await page.getByLabel('Transmission preset', { exact: true }).selectOption('lan');
        await page.getByRole('button', { name: 'Connect', exact: true }).click();
        await page.waitForFunction(() => document.querySelector('button[aria-label="Show software keyboard"]')?.disabled === false);
        assert.equal(sent.findLast(input => input[0] === 6)[2], 1);
        assert.equal(await page.evaluate(() => document.fullscreenElement?.id), 'desktop');
        assert.equal(await (await desktopControlAsync(page, 'Mute audio')).getAttribute('data-muted'), 'false');
        await (await desktopControlAsync(page, 'Dot by dot (1:1)')).click();
        const beforeScroll = await page.locator('.desktop-viewport').evaluate(viewport => ({
            nameTop: viewport.querySelector('.desktop-monitor > span').getBoundingClientRect().top,
            canvasTop: viewport.querySelector('canvas').getBoundingClientRect().top,
        }));
        await page.locator('.desktop-viewport').evaluate(viewport =>
        {
            viewport.scrollTop = 300;
        });
        await page.waitForFunction(() => document.querySelector('.desktop-viewport').scrollTop === 300);
        const afterScroll = await page.locator('.desktop-viewport').evaluate(viewport => ({
            nameTop: viewport.querySelector('.desktop-monitor > span').getBoundingClientRect().top,
            canvasTop: viewport.querySelector('canvas').getBoundingClientRect().top,
        }));
        assert.ok(Math.abs(afterScroll.nameTop - beforeScroll.nameTop) <= 2);
        assert.equal(beforeScroll.canvasTop - afterScroll.canvasTop, 300);
        await (await desktopControlAsync(page, 'Dot by dot (1:1)')).click();
        await page.locator('.desktop-viewport').focus();
        let total = 0;
        for (const [key, code] of [['a', 65], ['ArrowLeft', 37], ['Backspace', 8], ['Minus', 0x10c]])
        {
            for (let repeat = 0; repeat < 5; repeat++)
            {
                await page.keyboard.down(key);
            }
            await page.keyboard.up(key);
            const keys = await inputsAsync(sent, total + 6, context.signal);
            assert.deepEqual(keys.slice(total).map(value => value.slice(4)), [...Array.from({ length: 5 }, () => [code, 1]), [code, 0]]);
            total += 6;
        }
        assert.deepEqual(await page.evaluate(() => window.keyEvents.map(event => event.repeat)), Array.from({ length: 4 }, () => [false, true, true, true, true]).flat());
        await (await desktopControlAsync(page, 'Show software keyboard')).click();
        await page.keyboard.down('Control');
        for (let repeat = 0; repeat < 4; repeat++)
        {
            await page.keyboard.down('ArrowLeft');
        }
        await page.keyboard.up('ArrowLeft');
        await page.keyboard.up('Control');
        const modified = await inputsAsync(sent, total + 7, context.signal);
        assert.deepEqual(modified.slice(total).map(value => value.slice(4)), [[0xa2, 1], [37, 1], [37, 1], [37, 1], [37, 1], [37, 0], [0xa2, 0]]);
        await (await desktopControlAsync(page, 'Hide software keyboard')).click();
        assert.equal(await (await desktopControlAsync(page, 'Automatic reconnect')).getAttribute('aria-pressed'), 'true');
        for (const count of [2, 3])
        {
            const beforeReconnect = sent.length;
            await connections.at(-1).close({ code: 1011, reason: 'Desktop.UpstreamDisconnected' });
            while (connections.length < count)
            {
                await setTimeout(10, undefined, { signal: context.signal });
            }
            assert.equal(connections.length, count);
            await page.waitForFunction(() => document.querySelector('.desktop-connection')?.textContent === 'Connected');
            assert.equal(sent.slice(beforeReconnect).some(input => [1, 2, 3, 4, 10].includes(input[0])), false);
        }
        await page.getByRole('button', { name: 'Disconnect', exact: true }).click();
        await page.waitForFunction(() => window.lastAction === 'Disconnect');
        assert.equal(connections.length, 3);
        assert.equal(await page.evaluate(() => document.fullscreenElement?.id), 'desktop');
        await (await desktopControlAsync(page, 'Exit full screen')).click();
        await page.waitForFunction(() => document.fullscreenElement === null);
        await page.getByRole('button', { name: 'Connect', exact: true }).click();
        await page.waitForFunction(() => document.querySelector('button[aria-label="Show software keyboard"]')?.disabled === false);
        await page.emulateMedia({ reducedMotion: 'no-preference' });
        for (const [width, height] of [[1880, 1080], [1680, 1050], [1440, 900], [1280, 720], [1240, 720], [988, 660], [1239, 720], [844, 390], [667, 375], [481, 360], [390, 844], [320, 568]])
        {
            await page.setViewportSize({ width, height });
            await page.waitForFunction(() =>
            {
                const workspace = document.querySelector('#desktop');
                const viewport = workspace.querySelector('.desktop-viewport');
                const canvas = viewport.querySelector('canvas');
                if (!canvas || viewport.clientWidth !== workspace.clientWidth)
                {
                    return false;
                }
                const image = canvas.getBoundingClientRect();
                return (0) < (image.width) && (0) < (image.height) &&
                    Boolean(document.elementFromPoint(image.left + image.width / 2, image.top + image.height / 2)?.closest('.desktop-monitor'));
            });

            const modes = page.getByRole('group', { name: 'Display mode' }).getByRole('button');
            assert.deepEqual(await modes.allInnerTexts(), (1680) <= (width) ? ['Video only', 'With controls', 'In window'] : ['', '', '']);
            const buttons = await modes.evaluateAll(elements => elements.map(button =>
            {
                const rect = button.getBoundingClientRect();
                return { label: button.getAttribute('aria-label'), left: rect.left, right: rect.right, top: rect.top,
                    visible: button.contains(document.elementFromPoint(rect.left + rect.width / 2, rect.top + rect.height / 2)) };
            }));
            assert.deepEqual(buttons.map(item => item.label), ['Full screen (video only)', 'Full screen (with controls)', 'Maximize video in window']);
            assert.ok(buttons.every((button, index) => button.visible && button.right <= width && button.top === buttons[0].top &&
                (index === 0 || buttons[index - 1].right <= button.left)), width + 'px ' + JSON.stringify(buttons));
            if (1240 <= width)
            {
                assert.ok(await page.locator('.desktop-toolbar').evaluate(element => element.scrollWidth <= element.clientWidth + 1), width + 'px');
            }
            if (width === 667)
            {
                const workspace = page.locator('.desktop-workspace');
                const bounds = await workspace.evaluate(element =>
                {
                    const stage = element.querySelector('.desktop-viewport');
                    return { video: stage.clientHeight, workspace: element.clientHeight };
                });
                assert.ok(bounds.workspace - bounds.video <= 42, JSON.stringify(bounds));
            }

            if (width < 1240)
            {
                const tools = page.locator('.desktop-deck > details'), toolbar = tools.locator('.desktop-toolbar');
                assert.equal(await tools.evaluate(element => element.open), false);

                // 共通の開閉アニメーションが有効でも、閉じたツールバーが接続情報を押し出さないことを確認します。
                const positions = await tools.evaluate(element =>
                {
                    const workspace = element.closest('.desktop-workspace');

                    const target = workspace.querySelector('.desktop-targets > strong').getBoundingClientRect();
                    const badge = workspace.querySelector('.desktop-connection').getBoundingClientRect();
                    const trigger = element.querySelector('summary').getBoundingClientRect();

                    /** 操作の中央が別の要素に覆われていないか確認します。
                     * @returns 指定した要素かその子にポインターが届く場合は true です。
                     */
                    const visible = selector =>
                    {
                        const item = workspace.querySelector(selector), box = item.getBoundingClientRect();
                        return item.contains(document.elementFromPoint(box.left + box.width / 2, box.top + box.height / 2));
                    };

                    return {
                        host: target.width,
                        endGap: workspace.getBoundingClientRect().right - trigger.right,
                        separate: badge.right <= trigger.left || badge.bottom <= trigger.top,
                        accessible: visible('.desktop-connection') && visible('.desktop-targets .desktop-labeled:enabled') && visible('.desktop-deck > details > summary')
                    };
                });
                assert.ok((0) < (positions.host) && Math.abs(positions.endGap) <= 1 && positions.separate && positions.accessible, width + 'px ' + JSON.stringify(positions));
                await tools.locator('summary').click();
                assert.ok(await toolbar.isVisible());
                assert.ok(await toolbar.evaluate(element => element.scrollWidth <= element.clientWidth + 1));
                if (width === 390)
                {
                    const sizes = await toolbar.locator('button:visible').evaluateAll(buttons => buttons.map(button =>
                    {
                        const { width, height } = button.getBoundingClientRect();
                        return { width, height };
                    }));
                    assert.ok(8 <= sizes.length && sizes.every(size => 44 <= size.width && 44 <= size.height), JSON.stringify(sizes));
                }
                const canvas = page.locator('.desktop-monitor canvas');
                const whileOpen = await canvas.boundingBox();
                await tools.locator('summary').click();
                assert.equal(await toolbar.isVisible(), false);
                assert.deepEqual(await canvas.boundingBox(), whileOpen);
                await tools.locator('summary').click();
                await page.keyboard.press('Escape');
                assert.equal(await toolbar.isVisible(), false);
                assert.deepEqual(await canvas.boundingBox(), whileOpen);
            }
        }
        await page.getByRole('button', { name: 'Full screen (video only)', exact: true }).click();
        await page.waitForFunction(() => document.fullscreenElement?.className === 'desktop-viewport');
        await page.evaluate(() => window.desktop.dispose());
        await page.waitForFunction(() => document.fullscreenElement === null);
        assert.deepEqual(errors, []);
    });
}
