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
    }
}

function drawLine(ctx, e) {
    ctx.beginPath();
    ctx.moveTo(e.start[0], e.start[1]);
    ctx.lineTo(e.end[0], e.end[1]);
    ctx.stroke();
}

function drawPolyline(ctx, e) {
    if (!e.vertices?.length) return;
    ctx.beginPath();
    ctx.moveTo(e.vertices[0].point[0], e.vertices[0].point[1]);
    for (let i = 1; i < e.vertices.length; i++) {
        ctx.lineTo(e.vertices[i].point[0], e.vertices[i].point[1]);
    }
    if (e.closed) ctx.closePath();
    ctx.stroke();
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
    const lines = txt.split('\n');
    for (let i = 0; i < lines.length; i++) {
        ctx.fillText(lines[i], 0, i * height * 1.2);
    }
    ctx.restore();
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
