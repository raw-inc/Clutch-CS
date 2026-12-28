import { Compartment, EditorView, lineNumbers, highlightActiveLine } from './vendor/code-editor/codemirror.js';
import { attachEditor } from './code-editor-view.js';

/** 画面分割ではエディタを作り直さず、同じファイルと履歴を別のグリッド領域に表示します。
 * @returns 一つの仮想ファイルを所有するハンドルです。
 */
export function attachSource(input, marker, language)
{
    const gutter = new Compartment();
    let view, pending = false, selection = 0;
    let points = new Set(), stopped = 0;

    /** 行の追加・削除で停止点が古いコードを指さないよう、変更前の行頭を新しい本文に対応付けます。
     * @param {import('@codemirror/view').ViewUpdate} update 本文の変更です。
     */
    function changed(update)
    {
        pending = true;
        if (points.size)
        {
            const next = new Set();
            for (const number of points)
            {
                const previous = update.startState.doc;
                if (number <= previous.lines)
                {
                    next.add(update.state.doc.lineAt(update.changes.mapPos(previous.line(number).from, 1)).number);
                }
            }
            if (next.size !== points.size || [...next].some(value => !points.has(value)))
            {
                points = next;
                queueMicrotask(commitMarkers);
            }
        }
    }

    /** キーごとに全ファイルを転送せず、入力の区切りまたはフォーカス離脱でこのファイルだけを通知します。 */
    function flush()
    {
        if (pending && !view.composing)
        {
            input.dispatchEvent(new Event('change', { bubbles: true }));
        }
    }

    /** デバッグ設定を文書本文と別の入力として通知します。 */
    function commitMarkers()
    {
        if (marker.isConnected)
        {
            marker.value = [...points].join(',');
            marker.dispatchEvent(new Event('change', { bubbles: true }));
            redraw();
        }
    }

    /** 表示中の行だけにマーカーを描画します。
     * @returns 行番号の描画と操作です。
     */
    function numbers()
    {
        return lineNumbers({
            /** 行頭で停止位置とブレークポイントを区別します。
             * @returns 行番号と記号です。
             */
            formatNumber(line)
            {
                const sign = line === stopped ? '▶' : points.has(line) ? '●' : '\u200B';
                return sign + ' ' + line;
            },

            domEventHandlers: {
                /** 行番号のクリックでこの行だけを切り替えます。
                 * @returns 処理したかです。
                 */
                mousedown(editor, block, event)
                {
                    if (input.readOnly || event.button !== 0)
                    {
                        return false;
                    }
                    const line = editor.state.doc.lineAt(block.from).number;
                    if (!points.delete(line))
                    {
                        points.add(line);
                    }
                    commitMarkers();
                    return true;
                }
            }
        });
    }

    /** 履歴と選択範囲を維持したまま停止位置の表示を更新します。 */
    function redraw()
    {
        const extensions = [numbers()];
        const change = {};
        if (stopped && stopped <= view.state.doc.lines)
        {
            const anchor = view.state.doc.line(stopped).from;
            extensions.push(highlightActiveLine());
            change.selection = { anchor };
            change.effects = [gutter.reconfigure(extensions), EditorView.scrollIntoView(anchor, { y: 'center' })];
        }
        else
        {
            change.effects = gutter.reconfigure(extensions);
        }
        view.dispatch(change);
    }

    const owner = attachEditor(input, marker, language, {
        gutter: gutter.of(numbers()), changed, flush,

        /** 既存の入力・補完・IME 処理を共有し、停止位置の制御だけ追加します。 */
        ready(editor)
        {
            view = editor;
        }
    });
    input.addEventListener('change', () =>
    {
        pending = false;
    });
    return {
        /** 外部変更のみを取り込み、別のパネルの描画で入力途中のコードを置き換えません。 */
        sync(code, lines, position, readOnly)
        {
            if (!pending && !view.composing && input.value !== code)
            {
                input.value = code;
                owner.update(language);
            }
            if (input.readOnly !== readOnly)
            {
                input.readOnly = readOnly;
                owner.update(language);
            }
            const active = new Set(lines);
            if (position !== stopped || active.size !== points.size || lines.some(line => !points.has(line)))
            {
                if (!stopped && position)
                {
                    selection = view.state.selection.main.head;
                }
                const restore = stopped && !position;
                stopped = position;
                points = active;
                redraw();
                if (restore)
                {
                    view.dispatch({ selection: { anchor: Math.min(selection, view.state.doc.length) } });
                }
            }
        },

        /** 保存や試験の開始前に IME の未確定入力を検出します。
         * @returns 確定済みのソースです。
         */
        read()
        {
            return view.composing ? null : input.value;
        },

        dispose: owner.dispose
    };
}
