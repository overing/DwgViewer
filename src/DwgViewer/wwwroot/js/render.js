const DEFAULT_COLOR = '#cccccc';

export function renderDocument(canvas, doc) {
    const ctx = canvas.getContext('2d');
    const dpr = window.devicePixelRatio || 1;

    const layerMap = new Map(doc.layers.map(l => [l.name, l]));
    const blocks = doc.blocks ?? {};
    const entities = doc.entities ?? [];
    const bbox = doc.header?.boundingBox ?? { min: [0, 0], max: [1, 1] };

    const viewport = {
        scale: 1,
        tx: 0,
        ty: 0,
        overlay: null,  // optional (ctx, viewport, dpr) => void, called after entities
        recomputeFit() {
            const w = canvas.clientWidth, h = canvas.clientHeight;
            const dx = (bbox.max[0] - bbox.min[0]) || 1;
            const dy = (bbox.max[1] - bbox.min[1]) || 1;
            const sx = w / dx, sy = h / dy;
            this.scale = Math.min(sx, sy) * 0.9;
            const cx = (bbox.min[0] + bbox.max[0]) / 2;
            const cy = (bbox.min[1] + bbox.max[1]) / 2;
            this.tx = w / 2 - cx * this.scale;
            this.ty = h / 2 + cy * this.scale;
        },
        draw() {
            drawAll(ctx, canvas, dpr, this, entities, blocks, layerMap);
            if (this.overlay) this.overlay(ctx, this, dpr);
        },
    };

    viewport.recomputeFit();
    viewport.draw();
    return viewport;
}

function drawAll(ctx, canvas, dpr, vp, entities, blocks, layerMap) {
    const w = canvas.clientWidth, h = canvas.clientHeight;
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    ctx.fillStyle = '#1e1e1e';
    ctx.fillRect(0, 0, w, h);

    ctx.setTransform(dpr * vp.scale, 0, 0, -dpr * vp.scale, dpr * vp.tx, dpr * vp.ty);
    ctx.lineWidth = 1 / vp.scale;
    ctx.lineCap = 'round';
    ctx.lineJoin = 'round';

    for (const ent of entities) {
        drawEntity(ctx, ent, blocks, layerMap, vp);
    }
}

function drawEntity(ctx, ent, blocks, layerMap, vp, inheritedColor) {
    const layer = layerMap.get(ent.layer);
    if (layer && !layer.visible) return;
    const color = resolveColor(ent.color, layer, inheritedColor);
    ctx.strokeStyle = color;
    ctx.fillStyle = color;
    ctx.lineWidth = lineWidthFor(layer) / vp.scale;
    ctx.setLineDash(dashPatternFor(layer?.lineType, vp.scale));

    switch (ent.type) {
        case 'line': return drawLine(ctx, ent);
        case 'polyline': return drawPolyline(ctx, ent);
        case 'arc': return drawArc(ctx, ent);
        case 'circle': return drawCircle(ctx, ent);
        case 'ellipse': return drawEllipse(ctx, ent);
        case 'text': return drawText(ctx, ent, vp);
        case 'mtext': return drawMText(ctx, ent, vp);
        case 'point': return drawPoint(ctx, ent, vp);
        case 'insert': return drawInsert(ctx, ent, blocks, layerMap, vp, color);
        case 'spline': return drawSpline(ctx, ent);
        case 'solid2d': return drawSolid2D(ctx, ent);
        case 'hatch': return drawHatch(ctx, ent);
        case 'leader': return drawLeader(ctx, ent, vp);
    }
}

function drawLine(ctx, e) {
    ctx.beginPath();
    ctx.moveTo(e.start[0], e.start[1]);
    ctx.lineTo(e.end[0], e.end[1]);
    ctx.stroke();
}

function drawPolyline(ctx, e) {
    const verts = e.vertices;
    if (!verts?.length) return;
    ctx.beginPath();
    ctx.moveTo(verts[0].point[0], verts[0].point[1]);
    const segCount = e.closed ? verts.length : verts.length - 1;
    for (let i = 0; i < segCount; i++) {
        const a = verts[i];
        const b = verts[(i + 1) % verts.length];
        const bulge = a.bulge ?? 0;
        if (bulge === 0 || !appendBulgeSegment(ctx, a.point[0], a.point[1], b.point[0], b.point[1], bulge)) {
            ctx.lineTo(b.point[0], b.point[1]);
        }
    }
    if (e.closed) ctx.closePath();
    ctx.stroke();
}

// DWG polyline vertex stores bulge = tan(θ/4) where θ is the included arc angle
// (signed: + for CCW from this vertex to next, − for CW). Recovers center and
// pumps a ctx.arc(...) into the current path. Returns false on degenerate cases
// so the caller can fall back to a straight lineTo.
//
// Filter near-zero bulges so DWG round-off (b=1e-6..1e-3 left behind by a
// re-saved straight segment) doesn't produce a real arc. |b| < 1e-4 → θ < 0.023°.
function appendBulgeSegment(ctx, x1, y1, x2, y2, bulge) {
    const dx = x2 - x1, dy = y2 - y1;
    const c = Math.hypot(dx, dy);
    if (c < 1e-9) return false;
    if (Math.abs(bulge) < 1e-4) return false;
    const absR = Math.abs(c * (1 + bulge * bulge) / (4 * bulge));
    // Signed perpendicular offset of center from chord midpoint.
    const dm = c * (1 - bulge * bulge) / (4 * bulge);
    const perpX = -dy / c, perpY = dx / c;
    const mx = (x1 + x2) / 2, my = (y1 + y2) / 2;
    const cx = mx - perpX * dm;
    const cy = my - perpY * dm;
    const startAngle = Math.atan2(y1 - cy, x1 - cx);
    const endAngle = Math.atan2(y2 - cy, x2 - cx);
    // === DIRECTION SELECTION — DO NOT FLIP WITHOUT RE-DERIVING ALL 4 CASES ===
    //
    // First implementation used `bulge < 0`. That paints near-full circles for
    // tiny negative bulges (tablet.dwg central area regression, 2026-06).
    //
    // Canvas semantics (no transform-awareness; flag is purely about angle math):
    //   anticlockwise=false → sweep in INCREASING-angle direction
    //   anticlockwise=true  → sweep in DECREASING-angle direction
    //
    // Center placement (encoded in `dm` sign above):
    //   bulge > 0 → center on perpCW side of chord  → from there endAngle < startAngle
    //   bulge < 0 → center on perpCCW side of chord → from there endAngle > startAngle
    //
    // Required sweep magnitude |θ| = 4·atan(|bulge|). Choosing the direction
    // such that Canvas's sweep matches |θ|:
    //   b > 0, |b| < 1 : short arc, decreasing direction → anticlockwise=true
    //   b < 0, |b| < 1 : short arc, increasing direction → anticlockwise=false
    //   b > 0, |b| > 1 : long  arc, decreasing direction → anticlockwise=true
    //   b < 0, |b| > 1 : long  arc, increasing direction → anticlockwise=false
    // All four collapse to: anticlockwise = (bulge > 0)
    //
    // Regression check: tablet.dwg central region (around (6,3.6) world coords).
    // Pre-fix it shows multiple full circles; post-fix it shows only icon tools.
    ctx.arc(cx, cy, absR, startAngle, endAngle, bulge > 0);
    return true;
}

function drawArc(ctx, e) {
    const start = (e.startAngle ?? 0) * Math.PI / 180;
    const end = (e.endAngle ?? 0) * Math.PI / 180;
    ctx.beginPath();
    ctx.arc(e.center[0], e.center[1], e.radius, start, end, false);
    ctx.stroke();
}

function drawCircle(ctx, e) {
    ctx.beginPath();
    ctx.arc(e.center[0], e.center[1], e.radius, 0, Math.PI * 2);
    ctx.stroke();
}

function drawEllipse(ctx, e) {
    const rx = Math.hypot(e.majorAxis[0], e.majorAxis[1]);
    const ry = rx * (e.ratio ?? 1);
    const rotation = Math.atan2(e.majorAxis[1], e.majorAxis[0]);
    const start = (e.startAngle ?? 0) * Math.PI / 180;
    const end = (e.endAngle ?? 360) * Math.PI / 180;
    ctx.beginPath();
    ctx.ellipse(e.center[0], e.center[1], rx, ry, rotation, start, end);
    ctx.stroke();
}

function drawText(ctx, e, vp) {
    if (!e.value) return;
    const height = Math.max(e.height || 1, 0.1);
    ctx.save();
    ctx.translate(e.position[0], e.position[1]);
    ctx.scale(1, -1);
    if (e.rotation) ctx.rotate(-(e.rotation * Math.PI / 180));
    ctx.font = `${height}px sans-serif`;
    ctx.textBaseline = 'alphabetic';
    ctx.fillText(e.value, 0, 0);
    ctx.restore();
}

function drawMText(ctx, e, vp) {
    const txt = e.plainText ?? '';
    if (!txt) return;
    const height = Math.max(e.height || 1, 0.1);
    ctx.save();
    ctx.translate(e.position[0], e.position[1]);
    ctx.scale(1, -1);
    if (e.rotation) ctx.rotate(-(e.rotation * Math.PI / 180));
    ctx.font = `${height}px sans-serif`;
    const align = attachmentAlign(e.attachmentPoint);
    ctx.textAlign = align.horizontal;
    ctx.textBaseline = align.vertical;
    // Honour DWG explicit \n first, then char-wrap each paragraph against
    // RectangleWidth. Char-level break works for CJK and degrades gracefully
    // for Latin (may split mid-word but engineering text is typically short).
    const paragraphs = txt.split('\n');
    const lines = [];
    for (const para of paragraphs) {
        for (const sub of wrapTextChars(ctx, para, e.width)) lines.push(sub);
    }
    for (let i = 0; i < lines.length; i++) {
        ctx.fillText(lines[i], 0, i * height * 1.2);
    }
    ctx.restore();
}

function wrapTextChars(ctx, text, maxWidth) {
    if (!maxWidth || maxWidth <= 0 || !text) return [text];
    const out = [];
    let current = '';
    for (const ch of text) {
        const test = current + ch;
        if (ctx.measureText(test).width > maxWidth && current) {
            out.push(current);
            current = ch;
        } else {
            current = test;
        }
    }
    if (current) out.push(current);
    return out;
}

function attachmentAlign(ap) {
    const v = ap?.startsWith('top') ? 'top'
           : ap?.startsWith('middle') ? 'middle'
           : 'alphabetic';
    const h = ap?.endsWith('Center') ? 'center'
            : ap?.endsWith('Right') ? 'right'
            : 'left';
    return { vertical: v, horizontal: h };
}

function drawPoint(ctx, e, vp) {
    const s = 3 / vp.scale;
    ctx.beginPath();
    ctx.moveTo(e.position[0] - s, e.position[1]);
    ctx.lineTo(e.position[0] + s, e.position[1]);
    ctx.moveTo(e.position[0], e.position[1] - s);
    ctx.lineTo(e.position[0], e.position[1] + s);
    ctx.stroke();
}

function drawSpline(ctx, e) {
    const pts = e.points;
    if (!pts?.length) return;
    ctx.beginPath();
    ctx.moveTo(pts[0][0], pts[0][1]);
    for (let i = 1; i < pts.length; i++) {
        ctx.lineTo(pts[i][0], pts[i][1]);
    }
    if (e.closed) ctx.closePath();
    ctx.stroke();
}

// AutoCAD 2D SOLID stores corners in bowtie order: 1, 2, 4, 3 traces the outline.
// 3-corner solids set ThirdCorner === FourthCorner; treating it as a degenerate
// quad keeps the same path code.
function drawSolid2D(ctx, e) {
    const c = e.corners;
    if (!c || c.length < 3) return;
    ctx.beginPath();
    ctx.moveTo(c[0][0], c[0][1]);
    ctx.lineTo(c[1][0], c[1][1]);
    if (c.length >= 4) ctx.lineTo(c[3][0], c[3][1]);
    ctx.lineTo(c[2][0], c[2][1]);
    ctx.closePath();
    ctx.fill();
}

function drawHatch(ctx, e) {
    const loops = e.loops;
    if (!loops?.length) return;
    ctx.beginPath();
    for (const loop of loops) {
        const p = loop.points;
        if (!p?.length) continue;
        ctx.moveTo(p[0][0], p[0][1]);
        for (let i = 1; i < p.length; i++) ctx.lineTo(p[i][0], p[i][1]);
        if (loop.closed) ctx.closePath();
    }
    if (e.isSolid) ctx.fill('evenodd');
    ctx.stroke();
}

function drawLeader(ctx, e, vp) {
    const v = e.vertices;
    if (!v?.length) return;
    ctx.beginPath();
    ctx.moveTo(v[0][0], v[0][1]);
    for (let i = 1; i < v.length; i++) ctx.lineTo(v[i][0], v[i][1]);
    ctx.stroke();

    if (e.hasArrow && v.length >= 2) {
        // Arrow on the last segment, sized in world units (small relative to view).
        const [x1, y1] = v[v.length - 2];
        const [x2, y2] = v[v.length - 1];
        const len = Math.hypot(x2 - x1, y2 - y1) || 1;
        const arrowSize = Math.min(len * 0.2, 8 / vp.scale);
        const dx = (x2 - x1) / len;
        const dy = (y2 - y1) / len;
        const bx = x2 - dx * arrowSize;
        const by = y2 - dy * arrowSize;
        const w = arrowSize * 0.35;
        ctx.beginPath();
        ctx.moveTo(x2, y2);
        ctx.lineTo(bx - dy * w, by + dx * w);
        ctx.lineTo(bx + dy * w, by - dx * w);
        ctx.closePath();
        ctx.fill();
    }
}

function drawInsert(ctx, ins, blocks, layerMap, vp, parentColor) {
    const block = blocks[ins.blockName];
    if (!block) return;
    ctx.save();
    ctx.translate(ins.position[0], ins.position[1]);
    if (ins.rotation) ctx.rotate(ins.rotation * Math.PI / 180);
    const [sx, sy] = ins.scale ?? [1, 1, 1];
    ctx.scale(sx, sy);
    ctx.translate(-block.basePoint[0], -block.basePoint[1]);
    for (const child of block.entities ?? []) {
        drawEntity(ctx, child, blocks, layerMap, vp, parentColor);
    }
    ctx.restore();
}

// AutoCAD's standard linetypes by name → dash array (in CSS px). We divide by
// vp.scale so dashes stay roughly the same size on screen regardless of zoom.
// Pattern lengths are conservative; matching exact DWG ".lin" specs would
// require parsing the LineType table — overkill for the visual hierarchy.
const DASH_PATTERNS_PX = {
    DASHED: [6, 3],
    DASHED2: [3, 2],
    DASHEDX2: [12, 6],
    HIDDEN: [4, 3],
    HIDDEN2: [2, 2],
    CENTER: [12, 3, 3, 3],
    CENTER2: [6, 2, 2, 2],
    CENTERX2: [24, 6, 6, 6],
    PHANTOM: [12, 3, 3, 3, 3, 3],
    PHANTOM2: [6, 2, 2, 2, 2, 2],
    DOT: [1, 3],
    DOTTED: [1, 3],
    DASHDOT: [6, 3, 1, 3],
    DIVIDE: [8, 3, 1, 3, 1, 3],
    BORDER: [8, 3, 8, 3, 1, 3],
};

function dashPatternFor(lineTypeName, scale) {
    if (!lineTypeName) return [];
    const upper = lineTypeName.toUpperCase();
    // Common DWG naming: try exact key first, then substring match (handles
    // ACAD_ISO patterns, _2 / _X2 suffixes, and OEM variants).
    let px = DASH_PATTERNS_PX[upper];
    if (!px) {
        for (const key of Object.keys(DASH_PATTERNS_PX)) {
            if (upper.includes(key)) { px = DASH_PATTERNS_PX[key]; break; }
        }
    }
    if (!px) return [];
    return px.map(v => v / scale);
}

// DWG lineweight (1/100 mm) → screen px bucket. Pixel-bucketing avoids the
// noise of trying to render every weight as an exact physical mm (which would
// need DPI awareness + the file's unit system). Buckets are visually distinct
// enough to convey "thin / normal / thick / extra-thick" hierarchy.
function lineWidthFor(layer) {
    const lw = layer?.lineWeight;
    // Default (and ByLayer/ByBlock when unresolved): 1 px = thin/normal.
    if (lw == null) return 1;
    if (lw <= 25) return 1;
    if (lw <= 50) return 2;
    if (lw <= 100) return 3;
    if (lw <= 200) return 5;
    return 7;
}

function resolveColor(entColor, layer, inherited) {
    if (entColor && entColor !== 'byBlock') return entColor;
    if (entColor === 'byBlock' && inherited) return inherited;
    if (layer?.color) return layer.color;
    return DEFAULT_COLOR;
}

export function attachViewportControls(canvas, vp, redraw) {
    let panning = false;
    let lastX = 0, lastY = 0;

    canvas.addEventListener('mousedown', (e) => {
        panning = true;
        lastX = e.clientX;
        lastY = e.clientY;
    });

    window.addEventListener('mouseup', () => { panning = false; });

    window.addEventListener('mousemove', (e) => {
        if (!panning) return;
        vp.tx += e.clientX - lastX;
        vp.ty += e.clientY - lastY;
        lastX = e.clientX;
        lastY = e.clientY;
        redraw();
    });

    canvas.addEventListener('wheel', (e) => {
        e.preventDefault();
        const rect = canvas.getBoundingClientRect();
        const mx = e.clientX - rect.left;
        const my = e.clientY - rect.top;
        const wx = (mx - vp.tx) / vp.scale;
        const wy = (vp.ty - my) / vp.scale;
        const factor = e.deltaY < 0 ? 1.15 : 1 / 1.15;
        vp.scale *= factor;
        vp.tx = mx - wx * vp.scale;
        vp.ty = my + wy * vp.scale;
        redraw();
    }, { passive: false });
}
