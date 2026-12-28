import { setControlLabel } from './ui-icons.js';
import { createTerminalStream } from './terminal-stream.js';
import { createTerminalLayout } from './terminal-layout.js';
import { createTerminalKeys } from './terminal-keys.js';
import { createTerminalFullscreen } from './terminal-fullscreen.js';
import { experimentalEnabled } from './experimental.js';

/** ターミナルの接続・入出力・セッション表示を構成します。
 * @returns 処理の完了と結果を伝えるPromiseです。
 * @contract 公開済みのJavaScriptメソッド名と呼出し側の契約を維持します。
 */
export async function terminalView(root, ctx)
{
    const experimental = experimentalEnabled();
    root.className = 'terminal-workspace';
    const sidebar = document.createElement('aside');
    sidebar.className = 'remote-sidebar terminal-sidebar';
    const sidebarDetails = document.createElement('details'), sidebarSummary = document.createElement('summary');
    sidebarDetails.className = 'terminal-sources';
    sidebarDetails.open = true;
    sidebarSummary.textContent = ctx.t('Peers and shared sessions', 'Peer と共有セッション');
    sidebarDetails.append(sidebarSummary, sidebar);
    const sources = document.createElement('clutch-scroll-area');
    sources.className = 'terminal-source-scroll';
    sources.append(sidebarDetails);
    const narrow = window.matchMedia('(max-width: 650px)');
    narrow.addEventListener('change', () =>
    {
        sidebarDetails.open = !narrow.matches || !session;
    }, { signal: ctx.signal });
    const peersTree = document.createElement('div');
    const sessions = document.createElement('div');
    peersTree.className = 'terminal-peer-list';
    sessions.className = 'terminal-session-list';
    const peerHeading = document.createElement('div'), sessionHeading = document.createElement('div');
    peerHeading.className = sessionHeading.className = 'terminal-sidebar-heading';
    const panel = document.createElement('section');
    panel.className = 'terminal-panel';
    const toolbar = document.createElement('div');
    toolbar.className = 'toolbar tool-toolbar terminal-toolbar tool-connection';
    const host = document.createElement('div');
    host.className = 'terminal-screen';
    const note = document.createElement('p');
    note.className = 'tool-status terminal-target';
    note.textContent = ctx.t('Select a peer to start a shell, or take over a shared session.', 'Peer を選んでシェルを起動するか、共有セッションを引き継いでください。');
    sidebar.append(peerHeading, peersTree, sessionHeading, sessions);
    const connectionState = document.createElement('span');
    connectionState.className = 'badge terminal-state';
    connectionState.setAttribute('role', 'status');
    panel.append(connectionState, note, host);
    root.append(toolbar, sources, panel);
    let peer, session, term, fit, stream, generation = 0, owner;
    let disposed = false, terminationDialog;
    let peers = [], listTimer, listing, sessionSignature = '', peerSignature = '';
    const shellSelect = document.createElement('select');
    shellSelect.className = 'terminal-shell';
    shellSelect.setAttribute('aria-label', ctx.t('New session shell', '新しいセッションのシェル'));
    const shellLabel = document.createElement('label');
    shellLabel.className = 'terminal-shell-field';
    shellLabel.textContent = ctx.t('Shell', 'シェル');
    shellLabel.append(shellSelect);
    const shellPath = document.createElement('p');
    shellPath.className = 'terminal-shell-path';
    shellPath.id = 'terminal-shell-path';
    shellSelect.setAttribute('aria-describedby', shellPath.id);
    const adminHint = document.createElement('p');
    adminHint.className = 'terminal-launch-hint';
    adminHint.id = 'terminal-launch-hint';
    adminHint.hidden = true;
    const shellCatalogs = new Map();
    let shellTarget = '', shells = [], shellLoading = false, shellGeneration = 0;
    let capabilities = null, capabilityTarget = '', capabilityRequest = null, savingTokenPolicy = false;
    const keys = createTerminalKeys(ctx, { ready: isConnected,

        send: data => stream?.input(data),

        focus: () => term?.focus(),

        applicationCursor: () => !!term?.modes?.applicationCursorKeysMode });
    const keyScroll = document.createElement('clutch-scroll-area');
    keyScroll.className = 'terminal-key-scroll';
    keyScroll.dataset.scrollAxis = 'inline';
    keyScroll.append(keys.element);
    panel.append(keyScroll);
    host.addEventListener('paste', () => keys.reset(), { capture: true, signal: ctx.signal });

    /** 終了するセッションを確定し、取消時には接続を維持します。
     * @returns 利用者が対象セッションの終了を確定した場合はtrueです。
     */
    function confirmTermination(target, value, endLabel)
    {
        const dialog = document.createElement('dialog'), heading = document.createElement('div'), title = document.createElement('h2');
        const scroll = document.createElement('clutch-scroll-area'), body = document.createElement('div'), footer = document.createElement('form');
        dialog.className = 'dialog dialog-compact terminal-termination';
        title.textContent = endLabel;
        dialog.setAttribute('aria-label', endLabel);
        heading.className = 'dialog-heading';
        const close = ctx.button(ctx.t('Close dialog', '閉じる'), () => dialog.close());
        close.className = 'quiet icon-button';
        close.setAttribute('aria-label', close.textContent);
        close.replaceChildren(ctx.icon('close'));
        heading.append(title, close);
        body.className = 'dialog-content';
        const impact = document.createElement('p'), description = document.createElement('span');
        impact.className = 'notice warning';
        description.textContent = ctx.t('This closes the shared session and interrupts commands still running in it.', '共有セッションを終了します。実行中のコマンドも中断されます。');
        impact.append(ctx.icon('warning'), description);
        const hostName = document.createElement('p'), sessionName = document.createElement('p');
        hostName.textContent = `${target.clusterId} / ${target.hostId} / ${target.peerId}`;
        sessionName.className = 'terminal-confirm-session';
        sessionName.append(sessionSummary(value));
        if (isConnected() && samePeer(peer, target) && session.sessionId === value.sessionId)
        {
            const connected = document.createElement('span');
            connected.className = 'badge good';
            connected.textContent = ctx.t('Connected', '接続中');
            sessionName.append(connected);
            description.textContent = ctx.t('This closes the shared session and interrupts commands still running in it. This screen will also disconnect.', '共有セッションを終了すると、実行中のコマンドが中断され、この画面の接続も切断されます。');
        }
        const details = document.createElement('details'), titleId = document.createElement('summary'), identifier = document.createElement('code');
        details.className = 'secondary-details';
        titleId.textContent = ctx.t('Session ID', 'セッションID');
        identifier.textContent = value.sessionId;
        details.append(titleId, identifier);
        body.append(hostName, sessionName, impact, details);
        scroll.append(body);
        footer.className = 'toolbar';
        footer.method = 'dialog';
        const cancel = document.createElement('button'), confirm = document.createElement('button');
        cancel.textContent = ctx.t('Cancel', 'キャンセル');
        cancel.value = 'cancel';
        cancel.autofocus = true;
        confirm.textContent = endLabel;
        const terminate = 'terminate';
        confirm.value = terminate;
        confirm.className = 'danger confirm-action';
        setControlLabel(confirm, ctx.icon('stop'));
        footer.append(cancel, confirm);
        dialog.append(heading, scroll, footer);
        root.append(dialog);
        terminationDialog = dialog;
        return new Promise(resolve =>
        {
            dialog.addEventListener('close', () =>
            {
                terminationDialog = null;
                dialog.remove();
                resolve(dialog.returnValue === terminate);
            }, { once: true });
            dialog.showModal();
        });
    }

    /** xtermはCanvasに描画するため、端末面に適用された配色を渡します。
     * @returns 文字・背景・カーソルの表示色です。
     */
    function terminalTheme()
    {
        const style = window.getComputedStyle(host);
        return { background: style.backgroundColor, foreground: style.color, cursor: style.caretColor };
    }

    /** セッションとスクロール位置を保ったまま配色を切り替えます。 */
    function refreshTheme()
    {
        if (term)
        {
            term.options.theme = terminalTheme();
        }
    }

    const scheme = window.matchMedia('(prefers-color-scheme: dark)');
    scheme.addEventListener('change', refreshTheme, { signal: ctx.signal });
    window.addEventListener('clutch-theme-change', refreshTheme, { signal: ctx.signal });
    const sessionLists = new Map();
    const layout = createTerminalLayout(root, host, () => fit?.fit(), ctx.signal);

    /** ピアの所属と実体を区別するキーを作成します。
     * @returns 呼出し元が使用する値です。
     */
    const peerKey = value => value ? JSON.stringify([value.clusterId, value.peerId, value.instanceId]) : '';

    /** 接続先が同じピアの同じ実体かを照合します。
     * @returns 呼出し元が使用する判定結果です。
     */
    const samePeer = (a, b) => peerKey(a) === peerKey(b);

    /** 接続と描画を終了し、保留中の解放処理を保持します。 */
    const disconnect = () =>
    {
        void fullscreen.exit().catch(() =>
        {});
        generation++;
        stream?.close();
        stream = null;
        term?.dispose();
        term = null;
        fit = null;
        session = null;
        host.replaceChildren();
        updateControls();
        renderSessions();
    };

    /** シェルの稼働中と、この画面から入力できる状態を区別します。
     * @returns この画面がシェルに接続している場合は true です。
     */
    function isConnected()
    {
        return !!stream?.ready && !!session && !session.exited;
    }

    /** 一覧と終了確認で同じシェルと短縮 ID を照合できるようにします。
     * @returns シェル名、短縮 ID、実行権限、稼働状態の表示です。
     */
    function sessionSummary(view, unconfirmed = false)
    {
        const name = document.createElement('span'), shell = document.createElement('strong'), identifier = document.createElement('code');
        const account = document.createElement('span'), state = document.createElement('span');
        name.className = 'terminal-session-summary';
        shell.textContent = view.shell.split(/[\\/]/).pop();
        shell.title = view.shell;
        identifier.textContent = view.sessionId.slice(0, 8);
        identifier.title = view.sessionId;
        account.textContent = view.system ? 'SYSTEM' : view.elevated ? ctx.t('Administrator', '管理者') : ctx.t('User', 'ユーザー');
        state.textContent = unconfirmed ? ctx.t('Unconfirmed', '未確認') : view.exited ? ctx.t('Exited', '終了済み') : ctx.t('Running', '実行中');
        state.className = unconfirmed ? 'terminal-unconfirmed' : view.exited ? '' : 'terminal-running';
        name.append(shell, identifier, account, state);
        return name;
    }

    /** 引き継ぎと終了は一覧の選択先ではなく、そのセッションを所有する Peer に送ります。
     * @returns 接続状態と実行できる操作を表示するセッション行です。
     */
    function sessionRow(selected, value, current, unconfirmed)
    {
        const row = document.createElement('div');
        row.className = 'terminal-session' + (current ? ' selected' : '');
        if (current)
        {
            row.setAttribute('aria-current', 'true');
        }
        row.dataset.peer = peerKey(selected);
        row.setAttribute('role', 'group');
        row.setAttribute('aria-label', [selected.clusterId, selected.hostId, selected.peerId, value.sessionId].join(' / '));
        row.append(sessionSummary(value, unconfirmed));
        if (current)
        {
            const status = document.createElement('span'), indicator = document.createElement('span');
            status.className = 'terminal-connected';
            indicator.className = 'badge good';
            indicator.setAttribute('data-status-label', '');
            indicator.textContent = ctx.t('Connected', '接続中');
            status.append(indicator);
            row.append(status);
        }
        const claim = current ? null : ctx.button(ctx.t('Take over', '引き継ぐ'), () => connectAsync(value, false, selected));
        claim?.setAttribute('aria-label', ctx.t('Take over', '接続を引き継ぐ'));
        const endLabel = ctx.t('End session', 'セッションを終了');
        const terminate = ctx.button(ctx.t('End', '終了'), async () =>
        {
            if (!await confirmTermination(selected, value, endLabel) || disposed || ctx.signal.aborted)
            {
                return;
            }
            if (samePeer(peer, selected) && session?.sessionId === value.sessionId)
            {
                disconnect();
            }
            await ctx.api('/api/v2/terminal/close', selected, { sessionId: value.sessionId });
            await list();
        });
        terminate.className = 'danger terminal-end-session';
        terminate.setAttribute('aria-label', endLabel);
        terminate.title = endLabel;
        setControlLabel(terminate, ctx.icon('stop'));
        terminate.disabled = unconfirmed;
        if (claim)
        {
            claim.classList.add('terminal-claim');
            claim.disabled = unconfirmed || (samePeer(peer, selected) && session?.sessionId === value.sessionId && !session.exited);
            row.append(claim);
        }
        row.append(terminate);
        return row;
    }

    /** 取得したセッションと接続状態を表示します。 */
    function renderSessions()
    {
        if (disposed || ctx.signal.aborted)
        {
            return;
        }
        const signature = JSON.stringify([peerKey(peer), session?.sessionId, isConnected(), [...sessionLists].map(([key, item]) => [key, item.failed, item.target.hostId, item.values.map(value => [value.sessionId, value.shell, value.elevated, value.system, value.exited])])]);
        if (signature === sessionSignature)
        {
            return;
        }
        sessionSignature = signature;
        sessions.replaceChildren();

        // 接続中のセッションを先頭に置き、他の Peer の引き継ぎ候補も一覧に残します。
        const groups = [...sessionLists.values()];
        const failed = groups.filter(item => item.failed).length;
        if (failed)
        {
            const warning = document.createElement('p');
            warning.className = 'terminal-unconfirmed';
            warning.textContent = ctx.t(`Reads unconfirmed: ${failed} peers`, `未確認の Peer: ${failed} 台`);
            sessions.append(warning);
        }
        let total = 0;
        if (isConnected())
        {
            groups.sort((a, b) => Number(samePeer(b.target, peer)) - Number(samePeer(a.target, peer)));
        }
        for (const item of groups)
        {
            const selected = item.target;
            if (!item.values.length)
            {
                continue;
            }
            const group = document.createElement('h3'), machine = document.createElement('strong'), source = document.createElement('span');
            machine.textContent = selected.hostId;
            source.textContent = selected.clusterId + ' / ' + selected.peerId;
            group.append(machine, source);
            sessions.append(group);
            const active = isConnected() && samePeer(peer, selected);
            const values = active ? [...item.values].sort((a, b) => Number(b.sessionId === session.sessionId) - Number(a.sessionId === session.sessionId)) : item.values;
            for (const value of values)
            {
                total++;
                sessions.append(sessionRow(selected, value, active && session.sessionId === value.sessionId, item.failed));
            }
        }
        sessionTitle.textContent = ctx.t('Shared sessions', '共有セッション') + ' · ' + total;
        if (!total && !failed)
        {
            const empty = document.createElement('p');
            empty.className = 'remote-empty';
            empty.textContent = ctx.t('No shared sessions.', '共有セッションはありません。');
            sessions.append(empty);
        }
    }

    /** 対象の一覧を再取得して現在の表示を更新します。
     * @returns 呼出し元が使用する値です。
     */
    function list()
    {
        if (disposed)
        {
            return Promise.resolve();
        }
        if (listing)
        {
            return listing;
        }
        clearTimeout(listTimer);
        listing = (async () =>
        {
            try
            {
                const entries = await ctx.api('/client/terminal/sessions');
                if (disposed)
                {
                    return;
                }
                for (const entry of entries)
                {
                    const target = { ...entry.peer, clusterId: entry.clusterId };
                    sessionLists.set(peerKey(target), { target, values: entry.sessions, failed: !entry.confirmed });
                }
                await loadPeersAsync(entries.map(entry => ({ ...entry.peer, clusterId: entry.clusterId })));
                await loadCapabilities(true);
            }
            catch (error)
            {
                if (!disposed)
                {
                    ctx.say(error.message);
                }
            }
            finally
            {
                listing = null;
                if (!disposed && !ctx.signal.aborted)
                {
                    listTimer = setTimeout(() =>
                    {
                        void list();
                    }, 3000);
                }
            }
        })();
        return listing;
    }

    /** 接続対象と応答を確認して通信を開始します。
     * @returns 処理の完了と結果を伝えるPromiseです。
     */
    async function connectAsync(value, created = false, target = peer)
    {
        disconnect();
        ctx.say('');
        peer = target;
        await selectPeer();
        const run = generation;
        owner = created ? value.owner : crypto.randomUUID();
        const claimed = created ? value : await ctx.api('/api/v2/terminal/claim', peer, { sessionId: value.sessionId, owner });
        if (run !== generation || disposed)
        {
            return;
        }
        session = claimed;
        if (narrow.matches)
        {
            sidebarDetails.open = false;
        }
        term = new window.Terminal({ cursorBlink: true, scrollback: 3000, fontSize: 14, fontFamily: 'Consolas, "Liberation Mono", monospace', minimumContrastRatio: 4.5, theme: terminalTheme() });
        const surface = document.createElement('div');
        surface.className = 'terminal-surface';
        host.append(surface);
        fit = new window.FitAddon.FitAddon();
        term.loadAddon(fit);
        term.open(surface);
        fit.fit();
        term.focus();
        term.attachCustomKeyEventHandler(event =>
        {
            const expectedKeydown = 'keydown';

            if (event.type !== expectedKeydown)
            {
                return true;
            }
            if ((event.ctrlKey || event.metaKey) && event.shiftKey && ['c', 'v'].includes(event.key.toLowerCase()))
            {
                const expectedC = 'c';

                event.preventDefault();
                void ctx.guard(event.key.toLowerCase() === expectedC ? copySelectionAsync : pasteClipboardAsync);
                return false;
            }
            return true;
        });
        stream = createTerminalStream(term, peer, claimed, {
            created,

            active: () => run === generation && !disposed,

            ready: () =>
            {
                updateControls();
                renderSessions();
                sessions.scrollTop = 0;
                layout.update();
            },

            transformInput: data => keys.transform(data),

            problem: () => ctx.say(ctx.t('Input queue is full. Paste in smaller parts.', '入力待ちが上限です。小さく分けて貼り付けてください。')),

            /** 接続が終了した理由と残った状態を反映します。 */
            closed(reason, view)
            {
                const expectedExited = 'exited';
                const expectedOwnership = 'ownership';

                if (run !== generation || disposed)
                {
                    return;
                }
                session = reason === expectedExited ? view : null;
                updateControls();
                renderSessions();
                ctx.say(reason === expectedExited ? ctx.t('Shell exited.', 'シェルが終了しました。') : reason === expectedOwnership ? ctx.t('Another client took over this terminal.', '別の画面がこのターミナルの接続を引き継ぎました。') : ctx.t('Terminal connection ended. Take over the session to reconnect. Unconfirmed input was not resent.', '端末の接続が終了しました。共有セッションから再接続できます。未確認の入力は再送していません。'));
            }
        });
        term.onResize(() =>
        {
            if (run === generation)
            {
                stream?.resize();
            }
        });
        updateControls();
        layout.update();
        await list();
    }

    /** 到達可能なピアを再取得して選択欄を更新します。
     * @returns 処理の完了と結果を伝えるPromiseです。
     */
    async function loadPeersAsync(discovered)
    {
        if (disposed)
        {
            return;
        }
        peers = [...new Map(discovered.map(target => [peerKey(target), target])).values()];
        const keys = new Set(peers.map(peerKey));
        for (const key of sessionLists.keys())
        {
            if (!keys.has(key))
            {
                sessionLists.delete(key);
            }
        }
        for (const key of shellCatalogs.keys())
        {
            if (!keys.has(key))
            {
                shellCatalogs.delete(key);
            }
        }
        renderSessions();
        const signature = JSON.stringify(peers.map(target => [peerKey(target), target.hostId]));
        if (signature === peerSignature)
        {
            await selectPeer();
            return;
        }
        peerSignature = signature;
        peersTree.replaceChildren();
        peerTitle.textContent = ctx.t('Clusters & peers', 'Cluster / Peer') + ' · ' + peers.length;
        if (!peers.length)
        {
            const empty = document.createElement('p');
            empty.textContent = ctx.t('No peers discovered. Configure a network using Select connection.', 'ピアが見つかりません。Select connectionから接続ネットワークを設定してください。');
            peersTree.append(empty);
        }
        for (const cluster of [...new Set(peers.map(item => item.clusterId))])
        {
            const branch = document.createElement('details');
            branch.open = true;
            const label = document.createElement('summary');
            label.textContent = cluster;
            branch.append(label);
            for (const target of peers.filter(item => item.clusterId === cluster))
            {
                const button = ctx.button(`${target.hostId} / ${target.peerId}`, async () =>
                {
                    disconnect();
                    peer = target;
                    ctx.say('');
                    shellTarget = '';
                    await selectPeer();
                    updateControls();
                    renderSessions();
                });
                button.className = 'row-button';
                button.dataset.peer = peerKey(target);
                setControlLabel(button, ctx.icon('monitor'));
                branch.append(button);
            }
            peersTree.append(branch);
        }
        await selectPeer();
    }

    /** 現在選択したピアの表示と必要な照会を更新します。
     * @returns 呼出し元が使用する値です。
     */
    function selectPeer()
    {
        peersTree.querySelectorAll('button[data-peer]').forEach(button => button.classList.toggle('selected', button.dataset.peer === peerKey(peer)));
        return Promise.all([loadShellsAsync(), loadCapabilities()]);
    }

    /** 接続先が対応している操作機能を取得します。
     * @returns 呼出し元が使用する値です。
     */
    function loadCapabilities(force = false)
    {
        const selected = peer, key = peerKey(selected);
        if (key === capabilityTarget && (capabilityRequest || !force))
        {
            return capabilityRequest ?? Promise.resolve();
        }
        if (key !== capabilityTarget)
        {
            capabilities = null;
            capabilityTarget = key;
            updateControls();
        }
        if (!selected)
        {
            return Promise.resolve();
        }
        const request = (async() =>
        {
            try
            {
                const value = await ctx.api('/api/terminal/capabilities', selected);
                if (typeof value?.userAvailable !== 'boolean' || typeof value?.administratorAvailable !== 'boolean')
                {
                    throw new Error('Invalid terminal capabilities.');
                }
                if (!disposed && peerKey(peer) === key)
                {
                    const changed = capabilities && (capabilities.userAvailable !== value.userAvailable || capabilities.settings?.strictUserToken !== value.settings?.strictUserToken);
                    capabilities = value;
                    if (changed && !shellLoading)
                    {
                        await loadShellsAsync(true);
                    }
                }
            }
            catch
            {
                // An older Core can still provide ordinary sessions; never guess administrator availability.
                if (!disposed && peerKey(peer) === key)
                {
                    capabilities = { userAvailable: true, administratorAvailable: false, administratorReason: 'CapabilitiesUnavailable' };
                }
            }
            finally
            {
                if (!disposed && peerKey(peer) === key)
                {
                    updateControls();
                }
            }
        })();
        capabilityRequest = request;
        return request.finally(() =>
        {
            if (capabilityRequest === request)
            {
                capabilityRequest = null;
            }
        });
    }

    /** ユーザー別の起動口を表示用に識別します。登録と権限は Core が起動時に再確認します。
     * @returns 通常ユーザー専用のパスなら true を返します。
     */
    const userPowerShell = path => /\\Microsoft\\WindowsApps\\(?:.*\\)?pwsh\.exe$/i.test(path);

    /** Store 版のパッケージ本体を起動口と区別します。
     * @returns バージョン別の実行ファイルなら true を返します。
     */
    const storePackage = path => /\\WindowsApps\\Microsoft\.PowerShell_7\.[^\\]+\\pwsh\.exe$/i.test(path);

    /** 利用可能なシェルを選択欄へ反映します。 */
    function showShells(message, selected = '')
    {
        shellSelect.replaceChildren();
        if (!shells.length || !selected)
        {
            const option = document.createElement('option');
            option.value = '';
            option.disabled = true;
            option.textContent = shells.length ? ctx.t('Select a shell again', 'シェルを選び直してください') : message;
            shellSelect.append(option);
        }
        for (const [index, shell] of shells.entries())
        {
            const option = document.createElement('option');
            option.value = shell.path;
            let name = shell.name;
            if (userPowerShell(shell.path))
            {
                name = ctx.t('PowerShell 7 (Store · user only)', 'PowerShell 7（Store・通常ユーザー専用）');
            }
            else if (storePackage(shell.path))
            {
                name = ctx.t('PowerShell 7 (package)', 'PowerShell 7（パッケージ本体）');
            }
            name += index === 0 ? ctx.t(' (default)', '（既定）') : '';
            option.textContent = !userPowerShell(shell.path) && shells.some(item => item !== shell && item.name === shell.name && !userPowerShell(item.path)) ? name + ' · ' + shell.path : name;
            shellSelect.append(option);
        }
        shellSelect.value = selected;
        updateShellPath(message);
    }

    /** 選択したシェルのパスを、選択欄の幅に制限されない場所に表示します。 */
    function updateShellPath(message = '')
    {
        const path = shellSelect.value;
        shellPath.textContent = path;
        if (storePackage(path))
        {
            shellPath.textContent += shells.some(item => userPowerShell(item.path)) ?
                ctx.t(' · For a user session, select Store · user only to avoid package access errors.', ' · 通常ユーザーで起動する場合は、アクセス拒否を避けるため「Store・通常ユーザー専用」を選んでください。') :
                ctx.t(' · Check the pwsh.exe app execution alias on the target PC and refresh the peer list.', ' · 接続先の Windows 設定で pwsh.exe の「アプリ実行エイリアス」を確認し、Peer 一覧を更新してください。');
        }
        shellPath.hidden = !path;
        shellSelect.title = path || message;
    }

    /** シェル一覧の件数と必須項目を検証します。 */
    function validateShellCatalog(items)
    {
        if (!Array.isArray(items) || (64) < (items.length) || items.some(item => typeof item.path !== 'string' || !item.path || typeof item.name !== 'string'))
        {
            throw new Error(ctx.t('The shell catalog could not be verified.', 'Shell一覧を確認できません。'));
        }
    }

    /** ユーザー別の起動口は、同じ Core でもログオン状態が変わるため再選択時に照会します。
     * @returns 今回の候補と、前回の選択が有効ならそのパスを返します。
     */
    async function readShellCatalogAsync(selected, key, run, force)
    {
        let catalog = shellCatalogs.get(key);
        if (force || !catalog || catalog.items.some(item => userPowerShell(item.path)))
        {
            const items = await ctx.api('/api/terminal/shells', selected);
            validateShellCatalog(items);

            // 選択していたユーザーの登録が消えても、別のシェルで操作を続けないようにします。
            const previous = catalog?.selected ?? items[0]?.path;
            catalog = { items, selected: items.some(item => item.path === previous) ? previous : '' };
            if (!disposed && run === shellGeneration && peers.some(item => peerKey(item) === key))
            {
                shellCatalogs.set(key, catalog);
            }
        }
        return catalog;
    }

    /** 接続先のシェル候補を取得します。
     * @returns 処理の完了と結果を伝えるPromiseです。
     */
    async function loadShellsAsync(force = false)
    {
        const selected = peer, key = peerKey(selected);
        if (!force && key === shellTarget)
        {
            return;
        }
        const run = ++shellGeneration;
        shellTarget = key;
        shells = [];
        shellLoading = !!selected;
        showShells(selected ? ctx.t('Loading shells…', 'シェルを取得中…') : ctx.t('Select a peer', 'Peer を選択'));
        updateControls();
        if (!selected)
        {
            return;
        }
        try
        {
            const catalog = await readShellCatalogAsync(selected, key, run, force);
            if (disposed || run !== shellGeneration || peerKey(peer) !== key)
            {
                return;
            }
            shells = catalog.items;
            showShells(ctx.t('No shell available', '利用できるシェルがありません'), catalog.selected);
        }
        catch(error)
        {
            if (!disposed && run === shellGeneration && peerKey(peer) === key)
            {
                showShells(ctx.t('Shell list unavailable · select peer again', 'Shell取得不可 · ピアを再選択'));
                ctx.say(error.message);
            }
        }
        finally
        {
            if (!disposed && run === shellGeneration && peerKey(peer) === key)
            {
                shellLoading = false;
                updateControls();
            }
        }
    }

    shellSelect.onchange = () =>
    {
        const catalog = shellCatalogs.get(peerKey(peer));
        if (catalog)
        {
            catalog.selected = shellSelect.value;
        }
        updateShellPath();
        updateLaunchControls();
    };

    /** 選択された内容をクリップボードへコピーします。
     * @returns 処理の完了と結果を伝えるPromiseです。
     */
    async function copySelectionAsync()
    {
        const text = term?.getSelection();
        if (!text)
        {
            ctx.say(ctx.t('Select terminal text to copy.', 'コピーする端末テキストを選択してください。'));
            return;
        }
        try
        {
            await navigator.clipboard.writeText(text);
        }
        catch
        {
            ctx.say(ctx.t('Clipboard access is unavailable. Use the browser Copy command or Ctrl+C with selected text.', 'クリップボードにアクセスできません。選択したテキストをブラウザーのコピー操作またはCtrl+Cでコピーしてください。'));
        }
    }

    /** クリップボードの文字列を現在の入力へ渡します。
     * @returns 処理の完了と結果を伝えるPromiseです。
     */
    async function pasteClipboardAsync()
    {
        if (!session || session.exited)
        {
            return;
        }
        const active = session;
        try
        {
            const text = await navigator.clipboard.readText();
            if (session === active && !disposed)
            {
                keys.reset();
                term.paste(text);
                term.focus();
            }
        }
        catch
        {
            ctx.say(ctx.t('Clipboard access is unavailable. Focus the terminal and use Ctrl+V / Cmd+V.', 'クリップボードにアクセスできません。端末にフォーカスしてCtrl+V / Cmd+Vで貼り付けてください。'));
        }
    }

    /** 入力された条件から新しい対象を作成します。
     * @returns 呼出し元が使用する値です。
     */
    const create = elevated => ctx.button(elevated ? ctx.t('Administrator', '管理者実行') : ctx.t('User session', 'ユーザー実行'), async () =>
    {
        const selected = peer, run = generation, shell = shellSelect.value;
        if (disposed || ctx.signal.aborted || !selected || shellLoading || !shells.some(item => item.path === shell) || (elevated && userPowerShell(shell)) || (elevated ? capabilities?.administratorAvailable !== true : capabilities?.userAvailable !== true))
        {
            return;
        }
        const value = await ctx.api('/api/v2/terminal/create', selected, { sessionId: crypto.randomUUID(), owner: crypto.randomUUID(), elevated, shell });
        if (selected === peer && run === generation && !disposed)
        {
            await connectAsync(value, true);
        }
    });

    const user = create(false), admin = create(true);
    admin.setAttribute('aria-describedby', adminHint.id);
    user.className = 'primary';
    const copy = ctx.button(ctx.t('Copy', 'コピー'), copySelectionAsync), paste = ctx.button(ctx.t('Paste', '貼り付け'), pasteClipboardAsync);
    copy.title = 'Ctrl+Shift+C';
    paste.title = 'Ctrl+Shift+V';
    const leave = ctx.button(ctx.t('Disconnect', '接続解除'), async () => disconnect());
    const fullscreen = createTerminalFullscreen(root, host, ctx, { active: () => !!term,

        focus: () => term?.focus(),

        fit: () => layout.update() });
    for (const [button, icon] of [[user, 'play'], [admin, 'settings'], [copy, 'copy'], [paste, 'clipboard'], [leave, 'close']])
    {
        setControlLabel(button, ctx.icon(icon));
    }

    /** 手動更新ではシェルを追加した場合も候補を再確認します。
     * @returns セッションとシェルの両方を更新するまで待ちます。
     */
    const refresh = () => Promise.all([list(), loadShellsAsync(true)]);

    const refreshSessions = ctx.button(ctx.t('Refresh sessions', 'セッション更新'), refresh);
    const tokenPolicy = experimental ? ctx.button('', async() =>
    {
        const selected = peer, current = capabilities?.settings;
        if (!selected || savingTokenPolicy || typeof current?.strictUserToken !== 'boolean')
        {
            return;
        }
        savingTokenPolicy = true;
        updateControls();
        try
        {
            await ctx.api('/api/v2/terminal/settings/save', selected, { strictUserToken: !current.strictUserToken, version: current.version });
            if (samePeer(selected, peer))
            {
                ctx.say(ctx.t('Saved on this Core. Applies to new user sessions from every client.', 'このCoreに保存しました。全クライアントからの新規ユーザーセッションに適用します。'));
            }
        }
        finally
        {
            savingTokenPolicy = false;
            await capabilityRequest;
            await loadCapabilities(true);
            updateControls();
        }
    }) : null;

    /** 管理者実行の条件を選択したシェルに合わせて案内します。
     * @returns 起動権限の説明です。
     */
    function administratorHint(userOnly)
    {
        if (userOnly)
        {
            return ctx.t('Select a machine-wide shell to run as administrator or SYSTEM.', '管理者または SYSTEM で実行するには、PC 全体にインストールされたシェルを選んでください。');
        }
        const expectedCoreadministratorrequired = 'CoreAdministratorRequired';
        return capabilities?.administratorUsesSystem ? ctx.t('No user is logged on. Start as SYSTEM.', '未ログオンのためSYSTEMとして起動します。') :
            capabilities?.administratorAvailable ? ctx.t('Start as this user with administrator privileges', 'ユーザー本人の管理者権限で起動') :
                capabilities?.administratorReason === expectedCoreadministratorrequired ? ctx.t('Core must run as administrator or SYSTEM. Terminal does not request UAC elevation.', 'Coreを管理者またはSYSTEMで起動してください。TerminalからUAC昇格は行いません。') :
                    ctx.t('An elevated token could not be confirmed on this Core.', 'このCoreで昇格トークンを確認できません。');
    }

    /** 接続先の権限とシェル一覧を起動操作へ反映します。 */
    function updateLaunchControls()
    {
        const unavailable = !peer || shellLoading || !shells.length || !peers.some(item => samePeer(item, peer));
        const noShell = unavailable || !shellSelect.value;
        const userOnly = userPowerShell(shellSelect.value);
        user.disabled = noShell || capabilities?.userAvailable !== true;
        admin.disabled = noShell || userOnly || capabilities?.administratorAvailable !== true;
        setControlLabel(admin, ctx.icon('shield'), capabilities?.administratorUsesSystem ? ctx.t('SYSTEM session', 'SYSTEM 実行') : ctx.t('Administrator', '管理者実行'));
        user.title = capabilities?.userAvailable ? '' : ctx.t('No non-elevated user token is available.', '通常ユーザーのトークンを取得できません。');
        admin.title = administratorHint(userOnly);
        adminHint.hidden = !capabilities || !admin.disabled || noShell;
        adminHint.textContent = ctx.t('Administrator: ', '管理者実行：') + admin.title;
        shellSelect.disabled = unavailable;
    }

    /** 現在の接続・選択・処理中の状態を操作欄へ反映します。 */
    function updateControls()
    {
        updateLaunchControls();
        refreshSessions.disabled = disposed;
        copy.disabled = leave.disabled = !term;
        const live = isConnected();
        paste.disabled = !live;
        host.dataset.emptyHint = user.disabled ? ctx.t('Choose an available peer and shell.', '接続できるピアとシェルを選んでください。')
            : ctx.t('Use Run as user to open the terminal.', '「ユーザー実行」で端末を開けます。');
        connectionState.textContent = live ? ctx.t('Connected', '接続中') : ctx.t('Disconnected', '未接続');
        connectionState.classList.toggle('good', live);
        if (peer)
        {
            const target = `${peer.clusterId} / ${peer.hostId} / ${peer.peerId}`;
            note.textContent = session ? target + ' · ' + ctx.t('Session ', 'セッション ') + session.sessionId.slice(0, 8) : target;
            note.title = session ? session.sessionId : '';
        }
        keys.refresh();
        fullscreen.update();
        if (tokenPolicy)
        {
            const settings = capabilities?.settings, strict = settings?.strictUserToken === true;
            tokenPolicy.disabled = !peer || savingTokenPolicy || typeof settings?.strictUserToken !== 'boolean';
            tokenPolicy.textContent = ctx.t('Strict unelevated: ', '厳密な非昇格: ') + (strict ? 'ON' : 'OFF');
            tokenPolicy.setAttribute('aria-pressed', String(strict));
            tokenPolicy.title = ctx.t('Experimental · saved on the selected Core. OFF uses the existing user-token method; ON enforces a restricted token and Medium integrity. Existing sessions keep their original mode.', 'Experimental · 選択中Coreに保存。OFFは従来のユーザートークン方式、ONは制限トークンとMedium整合性を使用。起動済みセッションは変更しません。');
        }
    }

    showShells(ctx.t('Select a peer', 'Peer を選択'));
    const sessionActions = document.createElement('div'), screenActions = document.createElement('div');
    sessionActions.className = 'terminal-session-actions';
    screenActions.className = 'terminal-screen-actions';
    sessionActions.append(shellLabel, shellPath, user, admin, leave);
    screenActions.append(copy, paste, ...fullscreen.buttons);
    toolbar.append(sessionActions, screenActions);
    if (tokenPolicy)
    {
        sessionActions.append(tokenPolicy);
    }
    sessionActions.append(adminHint);
    const peerTitle = document.createElement('h2'), sessionTitle = document.createElement('h2');
    peerTitle.textContent = ctx.t('Clusters & peers', 'Cluster / Peer');
    sessionTitle.textContent = ctx.t('Shared sessions', '共有セッション');
    const refreshPeers = ctx.button(ctx.t('Refresh peers', 'Peer 一覧を更新'), refresh);
    for (const button of [refreshPeers, refreshSessions])
    {
        const label = button.textContent;
        button.className = 'quiet icon-button';
        button.title = label;
        button.setAttribute('aria-label', label);
        button.replaceChildren(ctx.icon('refresh'));
    }
    peerHeading.append(peerTitle, refreshPeers);
    sessionHeading.append(sessionTitle, refreshSessions);
    sessionTitle.title = ctx.t('All discovered peers · automatic refresh', 'すべての Peer のセッションを自動更新します。');
    const empty = document.createElement('p');
    empty.className = 'remote-empty';
    empty.textContent = ctx.t('Loading shared sessions…', '共有セッションを取得中…');
    sessions.append(empty);
    const menu = document.createElement('div');
    menu.className = 'terminal-context-menu';
    menu.hidden = true;
    menu.setAttribute('role', 'menu');
    const menuCopy = ctx.button(ctx.t('Copy selection', '選択範囲をコピー'), async () =>
    {
        menu.hidden = true;
        await copySelectionAsync();
    });
    const menuPaste = ctx.button(ctx.t('Paste', '貼り付け'), async () =>
    {
        menu.hidden = true;
        await pasteClipboardAsync();
    });
    const selectAll = ctx.button(ctx.t('Select all', 'すべて選択'), async () =>
    {
        term?.selectAll();
        menu.hidden = true;
    });
    for (const button of [menuCopy, menuPaste, selectAll])
    {
        button.setAttribute('role', 'menuitem');
    }
    menu.append(menuCopy, menuPaste, selectAll);
    panel.append(menu);
    document.addEventListener('fullscreenchange', () =>
    {
        menu.hidden = true;
        (document.fullscreenElement === host ? host : panel).append(menu);
    }, { signal: ctx.signal });

    /** 開いている操作メニューを閉じます。 */
    const hideMenu = event =>
    {
        if (!menu.contains(event.target))
        {
            menu.hidden = true;
        }
    };

    document.addEventListener('pointerdown', hideMenu, { signal: ctx.signal });
    document.addEventListener('scroll', () =>
    {
        const assignedValue = menu.hidden = true;
        return assignedValue;
    }, { signal: ctx.signal, capture: true });
    host.addEventListener('contextmenu', event =>
    {
        if (!term)
        {
            return;
        }
        event.preventDefault();
        menuCopy.disabled = !term.hasSelection();
        menuPaste.disabled = !session || session.exited;
        menu.hidden = false;
        menu.style.left = Math.max(8, Math.min(event.clientX, innerWidth - menu.offsetWidth - 8)) + 'px';
        menu.style.top = Math.max(8, Math.min(event.clientY, innerHeight - menu.offsetHeight - 8)) + 'px';
        menu.querySelector('button:not(:disabled)')?.focus();
    });
    menu.onkeydown = event =>
    {
        const expectedEscape = 'Escape';
        const expectedTab = 'Tab';

        const buttons = [...menu.querySelectorAll('button:not(:disabled)')];
        if (event.key === expectedEscape || event.key === expectedTab)
        {
            menu.hidden = true;
            term?.focus();
        }
        if (['ArrowDown', 'ArrowUp'].includes(event.key))
        {
            const expectedArrowdown = 'ArrowDown';

            event.preventDefault();
            const index = buttons.indexOf(document.activeElement);
            buttons[(index + (event.key === expectedArrowdown ? 1 : buttons.length - 1)) % buttons.length]?.focus();
        }
    };
    updateControls();
    await list();
    return { updateControls,

        /** 所有する監視・接続・表示資源を解放します。 */
        dispose()
        {
            disposed = true;
            terminationDialog?.close();
            clearTimeout(listTimer);
            shellCatalogs.clear();
            fullscreen.dispose();
            layout.close();
            disconnect();
        } };
}
