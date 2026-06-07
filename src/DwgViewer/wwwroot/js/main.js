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
    skippedCount: document.getElementById('skipped-count'),
    backBtn: document.getElementById('back-btn'),
    zoomFitBtn: document.getElementById('zoom-fit-btn'),
    layersToggleBtn: document.getElementById('layers-toggle-btn'),
    subviewHideBtn: document.getElementById('subview-hide-btn'),
    layersPanel: document.getElementById('layers-panel'),
    layersList: document.getElementById('layers-list'),
    layersAllBtn: document.getElementById('layers-all-btn'),
    layersNoneBtn: document.getElementById('layers-none-btn'),
    cursorCoords: document.getElementById('cursor-coords'),
    fileName: document.getElementById('file-name'),
    recentUploads: document.getElementById('recent-uploads'),
    entityTooltip: document.getElementById('entity-tooltip'),
    errorMessage: document.getElementById('error-message'),
    errorDetail: document.getElementById('error-detail'),
    retryBtn: document.getElementById('retry-btn'),
};

const SUPPORTED_VERSIONS = new Set([
    'AC1014', 'AC1015', 'AC1018', 'AC1021', 'AC1024', 'AC1027', 'AC1032',
]);

let state = {
    eventSource: null,
    pollTimer: null,
    viewport: null,
    layers: null,
    // Subview-hide toggle. originalBlocks is the unaltered doc.blocks; when the
    // toggle is on, filteredBlocks (lazily computed) is swapped onto the
    // viewport. State persists across redraws so the user's preference sticks
    // until they upload a new file.
    subviewHide: false,
    originalBlocks: null,
    filteredBlocks: null,
};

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
    if (state.pollTimer) {
        clearInterval(state.pollTimer);
        state.pollTimer = null;
    }
    state.viewport = null;
    state.entityIndex = null;
    state.originalBlocks = null;
    state.filteredBlocks = null;
    state.subviewHide = false;
    els.subviewHideBtn.classList.remove('active');
    els.entityTooltip.hidden = true;
    els.fileName.hidden = true;
    els.fileName.textContent = '';
    els.fileName.removeAttribute('title');
}

function showFileName(name) {
    if (!name) {
        els.fileName.hidden = true;
        els.fileName.textContent = '';
        els.fileName.removeAttribute('title');
        return;
    }
    els.fileName.textContent = name;
    els.fileName.title = name;  // full name on hover when truncated by ellipsis
    els.fileName.hidden = false;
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

async function acceptFile(file) {
    els.prevalidateMsg.hidden = true;
    if (!file) {
        els.uploadBtn.disabled = true;
        return false;
    }
    const err = await preValidate(file);
    if (err) {
        els.prevalidateMsg.textContent = err;
        els.prevalidateMsg.hidden = false;
        els.uploadBtn.disabled = true;
        return false;
    }
    els.uploadBtn.disabled = false;
    return true;
}

els.fileInput.addEventListener('change', () => {
    acceptFile(els.fileInput.files?.[0]);
});

// Drag-and-drop on the upload section. dragenter / dragover both fire on every
// child element due to bubbling — we rely on a counter to know when we've
// actually left the drop target, otherwise the highlight flickers as the
// pointer crosses child boundaries.
let dragDepth = 0;
const uploadBox = screens.upload.querySelector('.upload-box') ?? screens.upload;

screens.upload.addEventListener('dragenter', (e) => {
    if (!e.dataTransfer?.types?.includes('Files')) return;
    e.preventDefault();
    dragDepth++;
    uploadBox.classList.add('drag-over');
});
screens.upload.addEventListener('dragover', (e) => {
    if (!e.dataTransfer?.types?.includes('Files')) return;
    e.preventDefault();
    e.dataTransfer.dropEffect = 'copy';
});
screens.upload.addEventListener('dragleave', (e) => {
    if (!e.dataTransfer?.types?.includes('Files')) return;
    dragDepth--;
    if (dragDepth <= 0) {
        dragDepth = 0;
        uploadBox.classList.remove('drag-over');
    }
});
screens.upload.addEventListener('drop', async (e) => {
    e.preventDefault();
    dragDepth = 0;
    uploadBox.classList.remove('drag-over');
    const file = e.dataTransfer?.files?.[0];
    if (!file) return;
    // Mirror the dropped file into the input so the visible filename matches.
    try {
        const dt = new DataTransfer();
        dt.items.add(file);
        els.fileInput.files = dt.files;
    } catch { /* DataTransfer not writable in some browsers; ignore */ }
    await acceptFile(file);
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

els.zoomFitBtn.addEventListener('click', () => zoomToFit());

// Keyboard shortcut F: zoom to fit. Only active when canvas is shown so
// shortcut doesn't interfere with the upload form.
window.addEventListener('keydown', (e) => {
    if (e.key !== 'f' && e.key !== 'F') return;
    if (!state.viewport) return;
    if (e.target.tagName === 'INPUT' || e.target.tagName === 'TEXTAREA') return;
    e.preventDefault();
    zoomToFit();
});

function zoomToFit() {
    if (!state.viewport) return;
    state.viewport.recomputeFit();
    state.viewport.draw();
}

els.layersToggleBtn.addEventListener('click', () => {
    els.layersPanel.hidden = !els.layersPanel.hidden;
});
els.layersAllBtn.addEventListener('click', () => setAllLayers(true));
els.layersNoneBtn.addEventListener('click', () => setAllLayers(false));

// Keyboard shortcut L: toggle layers panel.
window.addEventListener('keydown', (e) => {
    if (e.key !== 'l' && e.key !== 'L') return;
    if (!state.viewport) return;
    if (e.target.tagName === 'INPUT' || e.target.tagName === 'TEXTAREA') return;
    e.preventDefault();
    els.layersPanel.hidden = !els.layersPanel.hidden;
});

// ─── Subview hide toggle ───────────────────────────────────────────────────
// Some library blocks (Autodesk sample's Toilet / Sink / etc.) bundle multiple
// independent figures — top + front + side view — in one block definition. On
// INSERT these collapse to the same world location because of unit-conversion
// scaling, and they all render on top of each other. dwgsee.com apparently
// runs a similar heuristic and only shows the figure nearest the block's
// BasePoint. This toggle does the same: union-find clusters each block's
// entities by bbox adjacency, then keeps only the cluster whose bbox is
// closest to the block BasePoint.

els.subviewHideBtn.addEventListener('click', () => {
    if (!state.viewport || !state.originalBlocks) return;
    state.subviewHide = !state.subviewHide;
    els.subviewHideBtn.classList.toggle('active', state.subviewHide);
    if (state.subviewHide) {
        if (!state.filteredBlocks) state.filteredBlocks = buildFilteredBlocks(state.originalBlocks);
        state.viewport.blocks = state.filteredBlocks;
    } else {
        state.viewport.blocks = state.originalBlocks;
    }
    state.viewport.draw();
});

// For each block, decompose its entities into connected components by bbox
// adjacency, then pick the component whose bbox is closest to the BasePoint.
// Returns a new blocks dict with the kept entities; blocks that already have
// a single cluster (or too few entities to bother) are passed through as-is.
function buildFilteredBlocks(originalBlocks) {
    const bboxCache = new Map();
    function resolveBlock(blockName) {
        if (bboxCache.has(blockName)) return bboxCache.get(blockName);
        const b = originalBlocks[blockName];
        if (!b) { bboxCache.set(blockName, null); return null; }
        const bb = unionBboxes((b.entities ?? []).map(e => entityBbox(e, resolveBlock)));
        bboxCache.set(blockName, bb);
        return bb;
    }
    const out = {};
    for (const name in originalBlocks) {
        const b = originalBlocks[name];
        const kept = filterBlockToMainCluster(b, resolveBlock);
        out[name] = kept === b.entities ? b : { ...b, entities: kept };
    }
    return out;
}

// Two-pass library-block detector.
//
// Pass 1 — X asymmetry. Multi-view blocks like Toilet place auxiliary views
// offset along X from BasePoint, producing a markedly lopsided bbox. We hide
// the clusters that extend into the long side.
//
// Pass 2 — dominance. Blocks symmetric around BasePoint but containing a
// clearly dominant top-view cluster plus smaller stragglers (Sink fits this
// — main basin ≈ 19 entities, side fittings ≈ 5/4/1) keep only the dominant
// cluster.
//
// MIN_FILTER_ENTITIES gates both paths: short blocks (window markers, the
// label + plan-rectangle pairs around the perimeter) routinely look
// "asymmetric" because their label sits a few units off-centre. They have
// way fewer entities than a real multi-view fixture, so we just don't touch
// them — strictly safer than misclassifying a single legit block.
const MIN_FILTER_ENTITIES = 20;
const ASYMMETRY_THRESHOLD = 1.8;
const DOMINANCE_RATIO = 2.5;
const CLUSTER_EPS_FACTOR = 0.02;
const DOMINANCE_EPS_FACTORS = [0.02, 0.05, 0.10];

function filterBlockToMainCluster(block, resolveBlock) {
    const entities = block.entities ?? [];
    if (entities.length < MIN_FILTER_ENTITIES) return entities;

    const bboxes = entities.map(e => entityBbox(e, resolveBlock));
    const overall = unionBboxes(bboxes.filter(b => b));
    if (!overall) return entities;

    const basePoint = block.basePoint ?? [0, 0];

    // Pass 1: X asymmetry → hide far-side clusters (Toilet path).
    const leftExt = basePoint[0] - overall[0];
    const rightExt = overall[2] - basePoint[0];
    if (leftExt > 0 && rightExt > 0) {
        const xRatio = Math.max(leftExt, rightExt) / Math.min(leftExt, rightExt);
        if (xRatio >= ASYMMETRY_THRESHOLD) {
            const result = filterByXAsymmetry(entities, bboxes, basePoint, overall, leftExt, rightExt, resolveBlock);
            if (result !== entities) return result;
        }
    }

    // Pass 2: dominance — sweep eps from tight to loose, keep largest cluster
    // when it dwarfs the second largest (Sink path).
    const entVerts = entities.map(e => entityVertices(e, resolveBlock));
    const diag = Math.hypot(overall[2] - overall[0], overall[3] - overall[1]);
    for (const factor of DOMINANCE_EPS_FACTORS) {
        const clusters = clusterByVertexDistance(entVerts, diag * factor);
        if (clusters.length < 2) continue;
        clusters.sort((a, b) => b.length - a.length);
        const ratio = clusters[0].length / clusters[1].length;
        if (ratio < DOMINANCE_RATIO) continue;
        const keep = new Set(clusters[0]);
        for (let i = 0; i < entities.length; i++) {
            if (!entVerts[i] || entVerts[i].length === 0) keep.add(i);
        }
        return entities.filter((_, i) => keep.has(i));
    }
    return entities;
}

function filterByXAsymmetry(entities, bboxes, basePoint, overall, leftExt, rightExt, resolveBlock) {
    const longRight = rightExt > leftExt;
    // Auxiliary views live past the mirror of the SHORT side; symmetric "main
    // view" content fits inside [-shortExt, +shortExt] around BasePoint.
    const farThreshold = longRight ? basePoint[0] + leftExt : basePoint[0] - rightExt;

    const entVerts = entities.map(e => entityVertices(e, resolveBlock));
    const diag = Math.hypot(overall[2] - overall[0], overall[3] - overall[1]);
    const clusters = clusterByVertexDistance(entVerts, diag * CLUSTER_EPS_FACTOR);
    if (clusters.length < 2) return entities;

    const keep = new Set();
    for (const cluster of clusters) {
        const cb = unionBboxes(cluster.map(i => bboxes[i]).filter(b => b));
        if (!cb) {
            for (const i of cluster) keep.add(i);
            continue;
        }
        const inFar = longRight ? (cb[2] > farThreshold + 0.001) : (cb[0] < farThreshold - 0.001);
        if (!inFar) for (const i of cluster) keep.add(i);
    }
    for (let i = 0; i < entities.length; i++) {
        if (!entVerts[i] || entVerts[i].length === 0) keep.add(i);
    }
    if (keep.size === entities.length) return entities;
    return entities.filter((_, i) => keep.has(i));
}

// Union-Find clustering by vertex-pair proximity. Returns list of clusters
// (each is an array of entity indices). Entities with no extractable vertices
// are excluded — caller re-attaches them after picking the main cluster.
function clusterByVertexDistance(entVerts, eps) {
    const n = entVerts.length;
    const uf = new Array(n);
    for (let i = 0; i < n; i++) uf[i] = i;
    function find(x) {
        while (uf[x] !== x) { uf[x] = uf[uf[x]]; x = uf[x]; }
        return x;
    }
    function union(a, b) {
        const ra = find(a), rb = find(b);
        if (ra !== rb) uf[ra] = rb;
    }
    const eps2 = eps * eps;
    for (let i = 0; i < n; i++) {
        const vi = entVerts[i];
        if (!vi || vi.length === 0) continue;
        for (let j = i + 1; j < n; j++) {
            const vj = entVerts[j];
            if (!vj || vj.length === 0) continue;
            let merged = false;
            for (let a = 0; a < vi.length && !merged; a++) {
                const ax = vi[a][0], ay = vi[a][1];
                for (let b = 0; b < vj.length; b++) {
                    const dx = ax - vj[b][0], dy = ay - vj[b][1];
                    if (dx * dx + dy * dy < eps2) { union(i, j); merged = true; break; }
                }
            }
        }
    }
    const groups = new Map();
    for (let i = 0; i < n; i++) {
        if (!entVerts[i] || entVerts[i].length === 0) continue;
        const r = find(i);
        if (!groups.has(r)) groups.set(r, []);
        groups.get(r).push(i);
    }
    return [...groups.values()];
}

// Representative vertex set per entity: line/arc endpoints, polyline vertices,
// solid corners, hatch loop points, plus position-only anchor for text and
// inserts. The clustering only needs these "interesting points"; we don't
// sample along curves because that would add cost without changing topology.
function entityVertices(ent, resolveBlock) {
    switch (ent.type) {
        case 'line':
            return [ent.start, ent.end];
        case 'arc': {
            const sa = (ent.startAngle ?? 0) * Math.PI / 180;
            const ea = (ent.endAngle ?? 0) * Math.PI / 180;
            return [
                [ent.center[0] + ent.radius * Math.cos(sa), ent.center[1] + ent.radius * Math.sin(sa)],
                [ent.center[0] + ent.radius * Math.cos(ea), ent.center[1] + ent.radius * Math.sin(ea)],
            ];
        }
        case 'circle':
        case 'ellipse':
            // No natural endpoints; anchor on center so a co-located text or
            // insert can still chain through it.
            return [ent.center];
        case 'polyline':
            return ent.vertices ? ent.vertices.map(v => v.point) : [];
        case 'spline':
            return ent.points ?? [];
        case 'solid2d':
            return ent.corners ?? [];
        case 'hatch': {
            const pts = [];
            for (const loop of ent.loops ?? []) {
                for (const p of (loop.points ?? [])) pts.push(p);
            }
            return pts;
        }
        case 'leader':
            return ent.vertices ?? [];
        case 'text':
        case 'mtext':
        case 'point':
        case 'insert':
            return [ent.position];
        default:
            return [];
    }
}

function renderLayersPanel(layers) {
    state.layers = layers;
    els.layersList.innerHTML = '';
    const sorted = [...layers].sort((a, b) => a.name.localeCompare(b.name));
    for (const layer of sorted) {
        const li = document.createElement('li');
        const cb = document.createElement('input');
        cb.type = 'checkbox';
        cb.checked = layer.visible;
        cb.addEventListener('change', () => {
            layer.visible = cb.checked;
            state.viewport?.draw();
        });
        const swatch = document.createElement('span');
        swatch.className = 'layer-swatch';
        swatch.style.backgroundColor = layer.color ?? '#cccccc';
        const name = document.createElement('span');
        name.className = 'layer-name';
        name.textContent = layer.name;
        li.append(cb, swatch, name);
        li.addEventListener('click', (ev) => {
            if (ev.target !== cb) {
                cb.checked = !cb.checked;
                cb.dispatchEvent(new Event('change'));
            }
        });
        els.layersList.appendChild(li);
    }
}

function setAllLayers(visible) {
    if (!state.layers) return;
    for (const layer of state.layers) layer.visible = visible;
    for (const cb of els.layersList.querySelectorAll('input[type="checkbox"]')) cb.checked = visible;
    state.viewport?.draw();
}

// Mouse → world coords using the inverse of the viewport transform applied in
// render.js. Same math as the wheel zoom handler in attachViewportControls.
els.canvas.addEventListener('mousemove', (e) => {
    if (!state.viewport) return;
    const rect = els.canvas.getBoundingClientRect();
    const mx = e.clientX - rect.left;
    const my = e.clientY - rect.top;
    const wx = (mx - state.viewport.tx) / state.viewport.scale;
    const wy = (state.viewport.ty - my) / state.viewport.scale;
    els.cursorCoords.textContent = `X: ${wx.toFixed(2)}  Y: ${wy.toFixed(2)}`;
});
els.canvas.addEventListener('mouseleave', () => {
    els.cursorCoords.textContent = '';
});

function screenToWorld(clientX, clientY) {
    const rect = els.canvas.getBoundingClientRect();
    const mx = clientX - rect.left;
    const my = clientY - rect.top;
    return [
        (mx - state.viewport.tx) / state.viewport.scale,
        (state.viewport.ty - my) / state.viewport.scale,
    ];
}

async function startUpload(file) {
    resetState();
    state.lastFileName = file.name;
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
            // SSE definitively closed (not just reconnecting) — fall back to
            // polling rather than failing the request. Cloudflare Tunnel cold
            // restarts and similar intermediaries hit this path.
            es.close();
            state.eventSource = null;
            startPollingFallback(jobId);
        }
    };
}

function startPollingFallback(jobId) {
    if (state.pollTimer) return;
    els.phaseText.textContent = '連線中斷,改用輪詢…';
    state.pollTimer = setInterval(async () => {
        let res;
        try {
            res = await fetch(`/api/jobs/${jobId}`);
        } catch (e) {
            return;  // transient network error; next tick retries
        }
        if (!res.ok) return;
        const job = await res.json();
        if (job.progress != null) {
            els.progressFill.style.width = `${Math.round(job.progress * 100)}%`;
            els.phaseText.textContent = phaseLabel(job.phase) ?? '輪詢中…';
        }
        if (job.status === 'succeeded') {
            clearInterval(state.pollTimer);
            state.pollTimer = null;
            await loadAndRender(job.result?.url ?? `/api/jobs/${jobId}/result`);
        } else if (job.status === 'failed') {
            clearInterval(state.pollTimer);
            state.pollTimer = null;
            showError(job.error?.message ?? '解析失敗', job.error?.code);
        }
    }, 2000);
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
    state.originalBlocks = state.viewport.blocks;
    state.filteredBlocks = null;  // lazy; first toggle-on triggers compute
    attachViewportControls(els.canvas, state.viewport, () => state.viewport.draw());
    els.entityCount.textContent = `entities: ${doc.entities.length} · blocks: ${Object.keys(doc.blocks).length} · layers: ${doc.layers.length}`;
    updateSkippedChip(doc.skipped);
    renderLayersPanel(doc.layers);
    els.layersPanel.hidden = true;
    state.entityIndex = buildEntityIndex(doc);  // hidden by default — user opens with button or L
    showFileName(state.lastFileName);

    // Persist to recents — resultUrl is /api/jobs/{id}/result, extract the id.
    const match = String(resultUrl).match(/\/api\/jobs\/([^/]+)\/result/);
    if (match) rememberRecent(match[1], state.lastFileName ?? 'unknown.dwg');
}

// Why each skipped type is skipped. Keep in sync with docs/05 §1.2 / §1.3.
const SKIP_REASON = {
    Solid3D: 'ACIS 3D 實體 — 開源生態無法解析(見 docs/06)',
    Region: 'ACIS 區域 — 同 Solid3D',
    CadBody: 'ACIS body — 同 Solid3D',
    MultiLeader: '多重引線 — 尚未實作(W4.4 規劃中)',
    Tolerance: '幾何公差 — 尚未實作(W4.2 規劃中)',
    DimensionLinear: '無 cached block 的 dim — 罕見(W4.3 規劃中)',
    DimensionAligned: '無 cached block 的 dim — 罕見(W4.3 規劃中)',
    DimensionAngular2Line: '無 cached block 的 dim — 罕見(W4.3 規劃中)',
    DimensionAngular3Pt: '無 cached block 的 dim — 罕見(W4.3 規劃中)',
    DimensionDiameter: '無 cached block 的 dim — 罕見(W4.3 規劃中)',
    DimensionRadius: '無 cached block 的 dim — 罕見(W4.3 規劃中)',
    DimensionOrdinate: '無 cached block 的 dim — 罕見(W4.3 規劃中)',
    RasterImage: '點陣圖 — 尚未實作(W4.7 規劃中)',
    PdfUnderlay: 'PDF 底圖 — 需引入 PDF 渲染器',
    Ole2Frame: 'OLE 嵌入物件(Word/Excel)— 不打算支援',
    Shape: 'SHX 字型 shape — 不打算支援',
    ProxyEntity: '第三方 OEM 物件 — 無 schema 可解',
    UnknownEntity: '解析失敗的 entity — 定義上不可解',
    Wall: 'AEC Architecture 物件 — 評估中(W4.5 probe)',
};

function reasonFor(type) {
    return SKIP_REASON[type] ?? '未支援的型別';
}

function updateSkippedChip(skipped) {
    const entries = Object.entries(skipped ?? {})
        .sort((a, b) => b[1] - a[1]);
    const total = entries.reduce((s, [, n]) => s + n, 0);
    if (total === 0) {
        els.skippedCount.hidden = true;
        els.skippedCount.title = '';
        return;
    }
    els.skippedCount.hidden = false;

    if (entries.length === 1) {
        const [type, count] = entries[0];
        els.skippedCount.textContent = `⚠ 略過 ${count} 個 ${type}`;
    } else {
        const [topType, topCount] = entries[0];
        els.skippedCount.textContent = total === topCount
            ? `⚠ 略過 ${total} 個 ${topType}`
            : `⚠ 略過 ${total} 個 entity(主要 ${topType}×${topCount},另 ${entries.length - 1} 種)`;
    }

    els.skippedCount.title = entries
        .map(([k, v]) => `${k} × ${v} — ${reasonFor(k)}`)
        .join('\n');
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

// ─── Entity hover tooltip ──────────────────────────────────────────────────

// Pre-compute axis-aligned bboxes once per document load so mousemove can do
// a linear scan without re-measuring entities every frame. INSERT entities
// resolve to their referenced block's bbox transformed by position/scale —
// block bbox itself is cached separately.
function buildEntityIndex(doc) {
    const blockBboxCache = new Map();
    function blockBbox(blockName) {
        if (blockBboxCache.has(blockName)) return blockBboxCache.get(blockName);
        const block = doc.blocks?.[blockName];
        if (!block) { blockBboxCache.set(blockName, null); return null; }
        const bb = unionBboxes(block.entities.map(e => entityBbox(e, blockBbox)));
        blockBboxCache.set(blockName, bb);
        return bb;
    }
    return doc.entities.map(e => ({ ent: e, bbox: entityBbox(e, blockBbox) }))
        .filter(it => it.bbox);
}

function entityBbox(ent, resolveBlock) {
    switch (ent.type) {
        case 'line':    return pointsBbox([ent.start, ent.end]);
        case 'point':   return pointsBbox([ent.position]);
        case 'circle':  return [ent.center[0] - ent.radius, ent.center[1] - ent.radius,
                                ent.center[0] + ent.radius, ent.center[1] + ent.radius];
        case 'arc':     return [ent.center[0] - ent.radius, ent.center[1] - ent.radius,
                                ent.center[0] + ent.radius, ent.center[1] + ent.radius];
        case 'ellipse': {
            const r = Math.hypot(ent.majorAxis[0], ent.majorAxis[1]);
            return [ent.center[0] - r, ent.center[1] - r,
                    ent.center[0] + r, ent.center[1] + r];
        }
        case 'polyline':
        case 'spline': {
            const pts = ent.vertices ? ent.vertices.map(v => v.point) : (ent.points ?? []);
            return pointsBbox(pts);
        }
        case 'solid2d': return pointsBbox(ent.corners ?? []);
        case 'hatch': {
            const all = [];
            for (const loop of ent.loops ?? []) for (const p of loop.points ?? []) all.push(p);
            return pointsBbox(all);
        }
        case 'leader':  return pointsBbox(ent.vertices ?? []);
        case 'text':
        case 'mtext': {
            const h = Math.max(ent.height ?? 1, 0.1);
            const w = (ent.value?.length ?? ent.plainText?.length ?? 0) * h * 0.6;
            return [ent.position[0], ent.position[1], ent.position[0] + w, ent.position[1] + h];
        }
        case 'insert': {
            const inner = resolveBlock?.(ent.blockName);
            if (!inner) {
                // Best-effort fallback if block missing.
                return [ent.position[0] - 1, ent.position[1] - 1,
                        ent.position[0] + 1, ent.position[1] + 1];
            }
            const [sx, sy] = ent.scale ?? [1, 1, 1];
            const rot = (ent.rotation ?? 0) * Math.PI / 180;
            const cos = Math.cos(rot), sin = Math.sin(rot);
            // Transform the 4 block-bbox corners and take their AABB.
            const corners = [
                [inner[0], inner[1]], [inner[2], inner[1]],
                [inner[2], inner[3]], [inner[0], inner[3]],
            ];
            const transformed = corners.map(([x, y]) => [
                ent.position[0] + (x * sx) * cos - (y * sy) * sin,
                ent.position[1] + (x * sx) * sin + (y * sy) * cos,
            ]);
            return pointsBbox(transformed);
        }
        default: return null;
    }
}

function pointsBbox(pts) {
    if (!pts || pts.length === 0) return null;
    let minX = Infinity, minY = Infinity, maxX = -Infinity, maxY = -Infinity;
    for (const p of pts) {
        if (!p) continue;
        if (p[0] < minX) minX = p[0];
        if (p[1] < minY) minY = p[1];
        if (p[0] > maxX) maxX = p[0];
        if (p[1] > maxY) maxY = p[1];
    }
    if (!isFinite(minX)) return null;
    return [minX, minY, maxX, maxY];
}

function unionBboxes(arr) {
    let result = null;
    for (const b of arr) {
        if (!b) continue;
        if (!result) result = [...b];
        else {
            if (b[0] < result[0]) result[0] = b[0];
            if (b[1] < result[1]) result[1] = b[1];
            if (b[2] > result[2]) result[2] = b[2];
            if (b[3] > result[3]) result[3] = b[3];
        }
    }
    return result;
}

function pickEntityAt(worldX, worldY) {
    if (!state.entityIndex) return null;
    // Pick the smallest-bbox candidate (tightest hit) so overlapping entities
    // resolve to the most specific one.
    let best = null;
    let bestArea = Infinity;
    for (const { ent, bbox } of state.entityIndex) {
        if (worldX < bbox[0] || worldX > bbox[2] || worldY < bbox[1] || worldY > bbox[3]) continue;
        const area = (bbox[2] - bbox[0]) * (bbox[3] - bbox[1]);
        if (area < bestArea) { bestArea = area; best = ent; }
    }
    return best;
}

function showEntityTooltip(ent, screenX, screenY) {
    if (!ent) { els.entityTooltip.hidden = true; return; }
    const layer = state.layers?.find(l => l.name === ent.layer);
    const color = ent.color ?? layer?.color ?? '#cccccc';
    const rows = [`<div class="tt-type">${ent.type}</div>`];
    rows.push(rowHtml('layer', ent.layer));
    rows.push(rowHtml('color', color));
    for (const [k, v] of typeSpecificRows(ent)) rows.push(rowHtml(k, v));
    els.entityTooltip.innerHTML = rows.join('');
    els.entityTooltip.hidden = false;
    // Position relative to canvas section, biased so it doesn't clip on edges.
    const rect = els.canvas.getBoundingClientRect();
    let x = screenX - rect.left + 16;
    let y = screenY - rect.top + 16;
    const tt = els.entityTooltip.getBoundingClientRect();
    if (x + tt.width > rect.width) x = screenX - rect.left - tt.width - 16;
    if (y + tt.height > rect.height) y = screenY - rect.top - tt.height - 16;
    els.entityTooltip.style.left = `${x}px`;
    els.entityTooltip.style.top = `${y}px`;
}

function rowHtml(key, value) {
    return `<div class="tt-row"><span class="tt-key">${key}</span><span class="tt-val">${escapeHtml(String(value))}</span></div>`;
}

function escapeHtml(s) {
    return s.replace(/[&<>"']/g, c => ({ '&':'&amp;', '<':'&lt;', '>':'&gt;', '"':'&quot;', "'":'&#39;' }[c]));
}

function typeSpecificRows(ent) {
    const fmt2 = ([x, y]) => `(${x.toFixed(2)}, ${y.toFixed(2)})`;
    switch (ent.type) {
        case 'line':
            return [['start', fmt2(ent.start)], ['end', fmt2(ent.end)],
                    ['length', Math.hypot(ent.end[0]-ent.start[0], ent.end[1]-ent.start[1]).toFixed(3)]];
        case 'circle': return [['center', fmt2(ent.center)], ['radius', ent.radius.toFixed(3)]];
        case 'arc':    return [['center', fmt2(ent.center)], ['radius', ent.radius.toFixed(3)],
                               ['start', `${ent.startAngle.toFixed(1)}°`], ['end', `${ent.endAngle.toFixed(1)}°`]];
        case 'ellipse': return [['center', fmt2(ent.center)], ['ratio', ent.ratio.toFixed(3)]];
        case 'text':   return [['value', truncate(ent.value, 40)], ['position', fmt2(ent.position)],
                               ['height', ent.height.toFixed(3)]];
        case 'mtext':  return [['value', truncate(ent.plainText, 40)], ['position', fmt2(ent.position)],
                               ['height', ent.height.toFixed(3)]];
        case 'point':  return [['position', fmt2(ent.position)]];
        case 'insert': return [['block', ent.blockName], ['position', fmt2(ent.position)],
                               ['rotation', `${ent.rotation.toFixed(1)}°`]];
        case 'polyline': return [['vertices', ent.vertices?.length ?? 0],
                                 ['closed', ent.closed ? 'true' : 'false']];
        case 'spline': return [['points', ent.points?.length ?? 0]];
        case 'solid2d': return [['corners', ent.corners?.length ?? 0]];
        case 'hatch':  return [['loops', ent.loops?.length ?? 0], ['solid', ent.isSolid ? 'true' : 'false']];
        case 'leader': return [['vertices', ent.vertices?.length ?? 0], ['arrow', ent.hasArrow ? 'true' : 'false']];
        default: return [];
    }
}

function truncate(s, n) {
    if (!s) return '';
    return s.length > n ? s.slice(0, n) + '…' : s;
}

// Throttled hover dispatch. rAF cap ensures we don't run hit-test more than
// once per browser frame even if mousemove fires faster.
let hoverPending = false;
let hoverLastEvent = null;
let hoverLastEntity = null;

els.canvas.addEventListener('mousemove', (e) => {
    if (!state.viewport || !state.entityIndex) return;
    hoverLastEvent = e;
    if (hoverPending) return;
    hoverPending = true;
    requestAnimationFrame(() => {
        hoverPending = false;
        const ev = hoverLastEvent;
        if (!ev || !state.entityIndex) return;
        const p = screenToWorld(ev.clientX, ev.clientY);
        const ent = pickEntityAt(p[0], p[1]);
        if (ent !== hoverLastEntity) hoverLastEntity = ent;
        showEntityTooltip(ent, ev.clientX, ev.clientY);
    });
});

els.canvas.addEventListener('mouseleave', () => {
    hoverLastEntity = null;
    els.entityTooltip.hidden = true;
});

// ─── Recent uploads (localStorage) ─────────────────────────────────────────

const RECENT_KEY = 'dwgviewer.recent.v1';
const MAX_RECENT = 8;

function getRecents() {
    try { return JSON.parse(localStorage.getItem(RECENT_KEY) || '[]'); }
    catch { return []; }
}

function saveRecents(list) {
    try { localStorage.setItem(RECENT_KEY, JSON.stringify(list)); }
    catch { /* quota / private mode */ }
}

function rememberRecent(jobId, fileName) {
    if (!jobId) return;
    const list = getRecents();
    // Dedupe by jobId — same parse re-rendered shouldn't push a new entry.
    const filtered = list.filter(r => r.jobId !== jobId);
    filtered.unshift({ jobId, fileName, time: Date.now() });
    if (filtered.length > MAX_RECENT) filtered.length = MAX_RECENT;
    saveRecents(filtered);
}

function dropRecent(jobId) {
    saveRecents(getRecents().filter(r => r.jobId !== jobId));
}

function renderRecentUploads() {
    const list = getRecents();
    els.recentUploads.innerHTML = '';
    if (list.length === 0) {
        els.recentUploads.hidden = true;
        return;
    }
    els.recentUploads.hidden = false;
    const header = document.createElement('div');
    header.className = 'recent-header';
    header.textContent = '最近上傳';
    els.recentUploads.appendChild(header);
    for (const r of list) {
        const item = document.createElement('button');
        item.type = 'button';
        item.className = 'recent-item';
        item.title = `重新檢視:${r.fileName}`;
        const name = document.createElement('span');
        name.className = 'recent-name';
        name.textContent = r.fileName;
        const time = document.createElement('span');
        time.className = 'recent-time';
        time.textContent = formatRecentTime(r.time);
        item.append(name, time);
        item.addEventListener('click', () => reopenRecent(r));
        els.recentUploads.appendChild(item);
    }
}

function formatRecentTime(ts) {
    const diff = Date.now() - ts;
    if (diff < 60_000) return '剛剛';
    if (diff < 3_600_000) return `${Math.floor(diff / 60_000)} 分鐘前`;
    if (diff < 86_400_000) return `${Math.floor(diff / 3_600_000)} 小時前`;
    return `${Math.floor(diff / 86_400_000)} 天前`;
}

async function reopenRecent(recent) {
    // Job state on server may have been TTL-purged; try fetching the result
    // directly. If it 404s, drop this entry and let user re-upload.
    try {
        const res = await fetch(`/api/jobs/${recent.jobId}/result`);
        if (!res.ok) throw new Error(`HTTP ${res.status}`);
        const doc = await res.json();
        showScreen('canvas');
        resizeCanvasToWindow();
        state.viewport = renderDocument(els.canvas, doc);
        state.originalBlocks = state.viewport.blocks;
        state.filteredBlocks = null;
        attachViewportControls(els.canvas, state.viewport, () => state.viewport.draw());
        els.entityCount.textContent = `entities: ${doc.entities.length} · blocks: ${Object.keys(doc.blocks).length} · layers: ${doc.layers.length}`;
        updateSkippedChip(doc.skipped);
        renderLayersPanel(doc.layers);
        els.layersPanel.hidden = true;
        state.lastFileName = recent.fileName;
        showFileName(recent.fileName);
    } catch {
        dropRecent(recent.jobId);
        renderRecentUploads();
        els.prevalidateMsg.textContent = `「${recent.fileName}」已過期,請重新上傳。`;
        els.prevalidateMsg.hidden = false;
    }
}

renderRecentUploads();
showScreen('upload');
