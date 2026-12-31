// Formatted text boxes (David, 20 Dec 2026): Trix, loaded the first time a box is shown, never on the owners' portal pages
// that don't write anything. Bold, italic, links and lists only: no pictures or files (they go as attachments), no headings.
// Whatever this sends is cleaned again on the server; this is about what staff see while they write.

let loading;

function loadTrix() {
    if (window.Trix) return Promise.resolve();
    loading ??= new Promise((resolve, reject) => {
        const script = document.createElement('script');
        script.src = 'lib/trix/trix.umd.min.js';
        script.onload = () => {
            // Our own toolbar only. Without this, every box after the first gets Trix's standard buttons as well: once Trix is
            // loaded it fills a toolbar the moment it appears, before Blazor has put ours in it.
            window.Trix.config.toolbar.getDefaultHTML = () => '';
            resolve();
        };
        script.onerror = () => { loading = undefined; reject(new Error('The formatting editor did not load.')); };
        document.head.appendChild(script);
    });
    return loading;
}

function report(editor, dotnet) {
    // The document's own words, a block per line, without the newline Trix ends every document with.
    const text = editor.editor.getDocument().toString().replace(/\s+$/, '');
    dotnet.invokeMethodAsync('Changed', text.length === 0 ? '' : editor.value, text);
}

export async function attach(editor, dotnet, html) {
    await loadTrix();
    await customElements.whenDefined('trix-editor');
    if (!editor.editor) await new Promise(resolve => editor.addEventListener('trix-initialize', resolve, { once: true }));

    const handlers = {
        'trix-change': () => report(editor, dotnet),
        // Pictures and files: send them as photos or attachments instead.
        'trix-file-accept': e => e.preventDefault(),
        'trix-attachment-add': e => e.attachment.remove(),
    };
    for (const [name, handler] of Object.entries(handlers)) editor.addEventListener(name, handler);
    editor._paddockside = handlers;

    if (html) editor.editor.loadHTML(html);
    editor.editor.resetUndos?.();
}

export function setHtml(editor, html) {
    if (!editor?.editor) return;
    editor.editor.loadHTML(html ?? '');
}

export function focus(editor) {
    editor?.focus();
}

export function detach(editor) {
    const handlers = editor?._paddockside;
    if (!handlers) return;
    for (const [name, handler] of Object.entries(handlers)) editor.removeEventListener(name, handler);
    delete editor._paddockside;
}
