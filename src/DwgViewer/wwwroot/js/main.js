import { renderDocument, attachViewportControls } from './render.js';

const screens = {
    upload: document.getElementById('upload-section'),
    parsing: document.getElementById('parsing-overlay'),
    canvas: document.getElementById('canvas-section'),
    error: document.getElementById('error-section'),
};

const els = {
    fileInput: document.getElementById('file-input'),
    uploadBtn: document.getElementById('upload-btn'),
    prevalidateMsg: document.getElementById('prevalidate-msg'),
    progressFill: document.getElementById('progress-fill'),
    phaseText: document.getElementById('phase-text'),
    canvas: document.getElementById('canvas'),
    entityCount: document.getElementById('entity-count'),
    backBtn: document.getElementById('back-btn'),
    errorMessage: document.getElementById('error-message'),
    errorDetail: document.getElementById('error-detail'),
    retryBtn: document.getElementById('retry-btn'),
};

const SUPPORTED_VERSIONS = new Set([
    'AC1014', 'AC1015', 'AC1018', 'AC1021', 'AC1024', 'AC1027', 'AC1032',
]);

let state = { eventSource: null, viewport: null };

function showScreen(name) {
    for (const [key, el] of Object.entries(screens)) {
        el.hidden = key !== name;
    }
}

function resetState() {
    if (state.eventSource) {
        state.eventSource.close();
        state.eventSource = null;
    }
    state.viewport = null;
}

async function preValidate(file) {
    if (!file.name.toLowerCase().endsWith('.dwg')) {
        return '請選擇 .dwg 副檔名的檔案。';
    }
    const head = await file.slice(0, 6).arrayBuffer();
    const ascii = new TextDecoder('ascii').decode(head);
    if (!ascii.startsWith('AC')) {
        return '無法判讀 DWG 表頭(可能不是有效的 DWG 檔)。';
    }
    if (!SUPPORTED_VERSIONS.has(ascii)) {
        return `DWG 版本 ${ascii} 不在支援範圍內,請使用 AutoCAD R14 ~ 2018+ 儲存後再上傳。`;
    }
    return null;
}

els.fileInput.addEventListener('change', async () => {
    const file = els.fileInput.files?.[0];
    els.prevalidateMsg.hidden = true;
    if (!file) {
        els.uploadBtn.disabled = true;
        return;
    }
    const err = await preValidate(file);
    if (err) {
        els.prevalidateMsg.textContent = err;
        els.prevalidateMsg.hidden = false;
        els.uploadBtn.disabled = true;
    } else {
        els.uploadBtn.disabled = false;
    }
});

els.uploadBtn.addEventListener('click', async () => {
    const file = els.fileInput.files?.[0];
    if (!file) return;
    await startUpload(file);
});

els.backBtn.addEventListener('click', () => {
    resetState();
    els.fileInput.value = '';
    els.uploadBtn.disabled = true;
    showScreen('upload');
});

els.retryBtn.addEventListener('click', () => {
    resetState();
    els.fileInput.value = '';
    els.uploadBtn.disabled = true;
    showScreen('upload');
});

async function startUpload(file) {
    resetState();
    showScreen('parsing');
    els.progressFill.style.width = '0%';
    els.phaseText.textContent = '上傳中…';

    const fd = new FormData();
    fd.append('file', file);

    let res;
    try {
        res = await fetch('/api/uploads', { method: 'POST', body: fd });
    } catch (e) {
        return showError('網路錯誤', e.message);
    }

    if (!res.ok) {
        const body = await res.json().catch(() => null);
        return showError(body?.error?.message ?? `上傳失敗 (HTTP ${res.status})`,
                         body?.error?.code);
    }

    const payload = await res.json();
    subscribeEvents(payload.jobId);
}

function subscribeEvents(jobId) {
    const es = new EventSource(`/api/jobs/${jobId}/events`);
    state.eventSource = es;

    es.addEventListener('progress', (e) => {
        const data = JSON.parse(e.data);
        const pct = Math.round(data.progress * 100);
        els.progressFill.style.width = `${pct}%`;
        els.phaseText.textContent = phaseLabel(data.phase) ?? '';
    });

    es.addEventListener('done', async (e) => {
        const data = JSON.parse(e.data);
        es.close();
        state.eventSource = null;
        await loadAndRender(data.resultUrl);
    });

    es.addEventListener('failed', (e) => {
        const data = JSON.parse(e.data);
        es.close();
        state.eventSource = null;
        showError(data.error?.message ?? '解析失敗', data.error?.code);
    });

    es.onerror = () => {
        if (es.readyState === EventSource.CLOSED) {
            showError('與伺服器連線中斷,請重試。');
        }
    };
}

async function loadAndRender(resultUrl) {
    els.phaseText.textContent = '下載結果…';
    let doc;
    try {
        const res = await fetch(resultUrl);
        if (!res.ok) throw new Error(`HTTP ${res.status}`);
        doc = await res.json();
    } catch (e) {
        return showError('無法取得解析結果', e.message);
    }

    showScreen('canvas');
    resizeCanvasToWindow();
    state.viewport = renderDocument(els.canvas, doc);
    attachViewportControls(els.canvas, state.viewport, () => state.viewport.draw());
    els.entityCount.textContent = `entities: ${doc.entities.length} · blocks: ${Object.keys(doc.blocks).length} · layers: ${doc.layers.length}`;
}

function resizeCanvasToWindow() {
    const dpr = window.devicePixelRatio || 1;
    const w = els.canvas.clientWidth;
    const h = els.canvas.clientHeight;
    els.canvas.width = w * dpr;
    els.canvas.height = h * dpr;
}

window.addEventListener('resize', () => {
    if (!state.viewport) return;
    resizeCanvasToWindow();
    state.viewport.recomputeFit();
    state.viewport.draw();
});

function phaseLabel(phase) {
    switch (phase) {
        case 'reading-header': return '讀取 header…';
        case 'reading-tables': return '讀取 layer / linetype…';
        case 'reading-blocks': return '讀取 blocks…';
        case 'reading-entities': return '讀取 entities…';
        case 'serializing': return '組裝 JSON…';
        case 'done': return '完成';
        default: return phase ?? '';
    }
}

function showError(message, code) {
    resetState();
    els.errorMessage.textContent = message;
    els.errorDetail.textContent = code ? `(${code})` : '';
    showScreen('error');
}

showScreen('upload');
