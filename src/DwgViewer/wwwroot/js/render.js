const DEFAULT_COLOR = '#cccccc';

export function renderDocument(canvas, doc) {
    const ctx = canvas.getContext('2d');
    const dpr = window.devicePixelRatio || 1;

    const layerMap = new Map(doc.layers.map(l => [l.name, l]));
    const entities = doc.entities ?? [];
    const bbox = doc.header?.boundingBox ?? { min: [0, 0], max: [1, 1] };

    const viewport = {
        scale: 1,
        tx: 0,
        ty: 0,
        // Mutable so callers can swap to a filtered version (e.g. "hide
        // sub-views" toggle replaces with a cluster-pruned copy without
        // re-creating the viewport).
        blocks: doc.blocks ?? {},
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
            drawAll(ctx, canvas, dpr, this, entities, this.blocks, layerMap);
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
        case 'hatch': return drawHatch(ctx, ent, vp);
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
    if (polylineHasWidth(e)) {
        drawPolylineWithWidth(ctx, e);
        return;
    }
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

function polylineHasWidth(e) {
    if (e.constantWidth > 0) return true;
    return e.vertices.some(v => (v.startWidth ?? 0) > 0 || (v.endWidth ?? 0) > 0);
}

// Stroke each segment independently with its effective width (in world units).
// Per-vertex StartWidth / EndWidth override ConstantWidth; tapered segments
// (start ≠ end) are approximated by the segment-average width, which is exact
// for DONUT (constant-width ring) and visually acceptable elsewhere.
function drawPolylineWithWidth(ctx, e) {
    const verts = e.vertices;
    const constW = e.constantWidth ?? 0;
    const segCount = e.closed ? verts.length : verts.length - 1;
    ctx.save();
    ctx.lineCap = 'butt';
    ctx.lineJoin = 'round';
    ctx.setLineDash([]);
    for (let i = 0; i < segCount; i++) {
        const a = verts[i];
        const b = verts[(i + 1) % verts.length];
        const startW = a.startWidth ?? constW;
        const endW = a.endWidth ?? constW;
        const w = (startW + endW) / 2;
        if (w <= 0) {
            // Mixed polyline: this segment is hairline. Fall back to thin stroke.
            ctx.lineWidth = 1 / (ctx.getTransform().a || 1);
        } else {
            ctx.lineWidth = w;
        }
        ctx.beginPath();
        ctx.moveTo(a.point[0], a.point[1]);
        const bulge = a.bulge ?? 0;
        if (bulge === 0 || !appendBulgeSegment(ctx, a.point[0], a.point[1], b.point[0], b.point[1], bulge)) {
            ctx.lineTo(b.point[0], b.point[1]);
        }
        ctx.stroke();
    }
    ctx.restore();
}

// DWG polyline vertex stores bulge = tan(θ/4) where θ is the included arc angle
// (signed: + for CCW traversal from this vertex to next around the arc's center,
// − for CW). Recovers center and pumps a ctx.arc(...) into the current path.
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
    // perp = chord direction rotated +90° CCW. Note the sign on the second
    // component: rotating (dx,dy) by +90° gives (-dy, dx).
    const perpX = -dy / c, perpY = dx / c;
    const mx = (x1 + x2) / 2, my = (y1 + y2) / 2;
    // Center = midpoint + perp × dm. dm sign already encodes which side of
    // chord. Earlier I had `- perp × dm` here — it gave geometrically incorrect
    // centers and required compensating with the wrong anticlockwise flag,
    // which then failed for |bulge| > 1 cases (tablet.dwg LIGHT bulb top regr).
    const cx = mx + perpX * dm;
    const cy = my + perpY * dm;
    const startAngle = Math.atan2(y1 - cy, x1 - cx);
    const endAngle = Math.atan2(y2 - cy, x2 - cx);
    // === DIRECTION SELECTION — VERIFIED AGAINST 4 CASES + UNIT CIRCLE ===
    //
    // Canvas semantics (transform-agnostic, purely angle arithmetic):
    //   anticlockwise=false → sweep in INCREASING-angle direction
    //   anticlockwise=true  → sweep in DECREASING-angle direction
    //
    // DWG bulge sign = direction of CIRCULAR TRAVERSAL around the arc's center
    // (not "which side of chord", which is the *consequence*). So:
    //   bulge > 0 (CCW around center) → INCREASING angles → anticlockwise=false
    //   bulge < 0 (CW around center)  → DECREASING angles → anticlockwise=true
    //
    // Verified four cases:
    //   b > 0, |b| < 1 : center on perpCCW side, short CCW arc        → anticlockwise=false
    //   b < 0, |b| < 1 : center on perpCW  side, short CW arc         → anticlockwise=true
    //   b > 0, |b| > 1 : center on perpCW  side (dm<0), long CCW arc  → anticlockwise=false
    //   b < 0, |b| > 1 : center on perpCCW side (dm>0), long CW arc   → anticlockwise=true
    // All four collapse to: anticlockwise = (bulge < 0)
    //
    // Regression checks:
    //   1. tablet.dwg central area: no spurious full circles
    //   2. tablet.dwg LIGHT bulb: rounded top visible above the base
    //   3. tablet.dwg SHADEEDGE teapot: spout / handle / lid knob complete
    ctx.arc(cx, cy, absR, startAngle, endAngle, bulge < 0);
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

// DWG Text 'Height' is the cap-height of capital letters; rendering it as the
// CSS em-size deliberately under-shoots the spec cap-height (visible caps land
// at ~0.72 × Height for typical sans-serif). We accept that under-shoot rather
// than compensate, because Tahoma / DejaVu have noticeably heavier strokes
// than AutoCAD's romans.shx — matching cap-height exactly makes the labels
// look visually bulkier than reference viewers (dwgsee.com etc.). Mapping
// Height → em-size 1:1 lands closer to the reference look.
const HEIGHT_TO_EM = 1.0;

// Narrower-than-Arial system fonts only — zero licensing risk (no font files
// embedded). Tahoma is ubiquitous on Windows / present on Linux distros that
// ship MS core fonts; DejaVu Sans is on most Linux desktops; macOS falls
// through to Helvetica via sans-serif. WidthFactor from the DWG style closes
// most of the residual visual gap to AutoCAD's romans.shx.
const TEXT_FONT_STACK = "'Tahoma', 'DejaVu Sans', 'Liberation Sans', sans-serif";

function drawText(ctx, e, vp) {
    if (!e.value) return;
    const height = Math.max(e.height || 1, 0.1);
    // DWG TextEntity stores two points: InsertPoint and AlignmentPoint.
    // For H=Left, the visual anchor is InsertPoint. For any other H value,
    // the visual anchor is AlignmentPoint (and the entity carries both).
    const h = e.horizontalAlignment;
    const v = e.verticalAlignment;
    const useAlignmentPoint = h && h !== 'left' && e.alignmentPoint &&
        (e.alignmentPoint[0] !== 0 || e.alignmentPoint[1] !== 0);
    const [px, py] = useAlignmentPoint ? e.alignmentPoint : e.position;
    const widthFactor = e.widthFactor ?? 1;
    const obliqueRad = (e.obliqueAngle ?? 0) * Math.PI / 180;
    ctx.save();
    ctx.translate(px, py);
    ctx.scale(1, -1);
    if (e.rotation) ctx.rotate(-(e.rotation * Math.PI / 180));
    // Horizontal stretch + character slant. transform(a, b, c, d, e, f) gives
    //   x' = a·x + c·y,  y' = b·x + d·y
    // After the prior scale(1,-1), "top of char" is at local y < 0, so a
    // negative shear coefficient (-tan θ) tilts the tops to the right — the
    // direction AutoCAD ObliqueAngle > 0 specifies.
    if (widthFactor !== 1 || obliqueRad !== 0) {
        ctx.transform(widthFactor, 0, -Math.tan(obliqueRad), 1, 0, 0);
    }
    ctx.font = `${height * HEIGHT_TO_EM}px ${TEXT_FONT_STACK}`;
    ctx.textAlign = mapDwgHAlignToCanvas(h);
    ctx.textBaseline = mapDwgVAlignToCanvas(v);
    ctx.fillText(e.value, 0, 0);
    ctx.restore();
}

function mapDwgHAlignToCanvas(h) {
    // Canvas only supports left / center / right / start / end. DWG's Aligned
    // and Fit modes stretch the text to fit; we fall back to center as a
    // visually-close approximation rather than mis-anchoring at the left.
    switch (h) {
        case 'center':
        case 'middle':
        case 'aligned':
        case 'fit':
            return 'center';
        case 'right':
            return 'right';
        default:
            return 'left';
    }
}

function mapDwgVAlignToCanvas(v) {
    switch (v) {
        case 'top':    return 'top';
        case 'middle': return 'middle';
        case 'bottom': return 'bottom';
        default:       return 'alphabetic';
    }
}

function drawMText(ctx, e, vp) {
    const structured = Array.isArray(e.lines) && e.lines.length > 0;
    const fallbackText = e.plainText ?? '';
    if (!structured && !fallbackText) return;
    const baseHeight = Math.max(e.height || 1, 0.1);
    const widthFactor = e.widthFactor ?? 1;
    const obliqueRad = (e.obliqueAngle ?? 0) * Math.PI / 180;
    ctx.save();
    ctx.translate(e.position[0], e.position[1]);
    ctx.scale(1, -1);
    if (e.rotation) ctx.rotate(-(e.rotation * Math.PI / 180));
    if (widthFactor !== 1 || obliqueRad !== 0) {
        ctx.transform(widthFactor, 0, -Math.tan(obliqueRad), 1, 0, 0);
    }
    const align = attachmentAlign(e.attachmentPoint);
    ctx.textAlign = align.horizontal;
    // For structured MText (carries \L underline / \H{n}x; height-scale runs
    // from the mapper) we anchor each line by its TOP edge so underline
    // placement below baseline is deterministic. Plain-text MText keeps the
    // legacy attachment-derived baseline.
    ctx.textBaseline = structured ? 'top' : align.vertical;

    if (structured) {
        let y = 0;
        for (const line of e.lines) {
            const scale = line.heightScale ?? 1;
            const lineEm = baseHeight * scale * HEIGHT_TO_EM;
            ctx.font = `${lineEm}px ${TEXT_FONT_STACK}`;
            // Wrap each styled line against RectangleWidth using its own font;
            // the underline + scale persist across wrapped sub-lines.
            const subs = wrapTextChars(ctx, line.text ?? '', e.width);
            for (const sub of subs) {
                if (sub) {
                    ctx.fillText(sub, 0, y);
                    if (line.underline) drawUnderline(ctx, sub, y, lineEm, align.horizontal);
                }
                // Line gap scales with this line's height — preserves visual
                // hierarchy between e.g. an H=1.0 caption and an H=0.6667 sub.
                y += baseHeight * scale * 1.2;
            }
        }
    } else {
        ctx.font = `${baseHeight * HEIGHT_TO_EM}px ${TEXT_FONT_STACK}`;
        // Honour DWG explicit \n first, then char-wrap each paragraph against
        // RectangleWidth. Char-level break works for CJK and degrades gracefully
        // for Latin (may split mid-word but engineering text is typically short).
        // measureText runs in the transformed frame so WidthFactor is already
        // baked into the returned widths — comparison against e.width (world
        // units) stays correct.
        const paragraphs = fallbackText.split('\n');
        const lines = [];
        for (const para of paragraphs) {
            for (const sub of wrapTextChars(ctx, para, e.width)) lines.push(sub);
        }
        // Match AutoCAD's MText "Single" line spacing factor (1.0×): line height
        // ≈ 1.2 × Height for the rendered cap-height we ship.
        const lineGap = baseHeight * 1.2;
        for (let i = 0; i < lines.length; i++) {
            ctx.fillText(lines[i], 0, i * lineGap);
        }
    }
    ctx.restore();
}

// Draw a thin filled rect just below cap height. Caller already set ctx.font
// for the run's size, so measureText returns advance in the transformed frame
// (WidthFactor included). Underline X aligns with the same anchor the glyphs
// will use under the current textAlign.
function drawUnderline(ctx, text, lineTopY, lineEm, horizontalAlign) {
    const w = ctx.measureText(text).width;
    const x = horizontalAlign === 'center' ? -w / 2
            : horizontalAlign === 'right'  ? -w
            : 0;
    // 0.95 em below the line's top ≈ just under baseline for top-anchored text.
    ctx.fillRect(x, lineTopY + lineEm * 0.95, w, lineEm * 0.06);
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

function drawHatch(ctx, e, vp) {
    const loops = e.loops;
    if (!loops?.length) return;
    // Build boundary path once; used as clip region. We don't STROKE the
    // boundary — DWG hatches show their region via the pattern (or fill); a
    // stroke would draw an outline around the stippled/cross-hatched area
    // that dwgsee.com and AutoCAD's default plot don't show.
    ctx.beginPath();
    for (const loop of loops) {
        const p = loop.points;
        if (!p?.length) continue;
        ctx.moveTo(p[0][0], p[0][1]);
        for (let i = 1; i < p.length; i++) ctx.lineTo(p[i][0], p[i][1]);
        if (loop.closed) ctx.closePath();
    }
    if (e.isSolid) {
        ctx.fill('evenodd');
        return;
    }
    if (!e.patternName) return;
    const bbox = hatchBbox(loops);
    if (!bbox) return;
    const category = hatchCategory(e.patternName);
    ctx.save();
    ctx.clip('evenodd');
    drawHatchPattern(ctx, category, bbox, vp);
    ctx.restore();
}

// AutoCAD's standard patterns (acad.pat / acadiso.pat) grouped into a few
// visual categories. The .pat file itself is Autodesk IP and can't ship, so we
// approximate the visual intent rather than reproducing exact tile geometry.
// See docs/03 §6.1 for the rationale and category coverage trade-offs.
const HATCH_CATEGORY = (() => {
    const m = Object.create(null);
    const tag = (cat, ...names) => names.forEach(n => { m[n] = cat; });
    // Single-direction dense diagonal hatching
    tag('crosshatch', 'ANSI31', 'ANSI33', 'ANSI34', 'ANSI35', 'ANSI36', 'ANSI38',
        'ANGLE', 'HOUND', 'STEEL', 'LINE');
    // Crosshatch (two directions)
    tag('doublecross', 'ANSI32', 'ANSI37', 'NET', 'NET3', 'GRATE', 'SQUARE', 'CROSS', 'GRID');
    // Scattered dots
    tag('stipple', 'AR-SAND', 'AR-CONC', 'DOTS', 'EARTH', 'GRAVEL',
        'PLAST', 'PLASTI', 'SACNCR', 'STARS', 'SWAMP', 'CLAY', 'MUDST', 'TRANS');
    // Brick / block-like
    tag('brick', 'AR-B816', 'AR-B816C', 'AR-B88', 'AR-BRELM', 'AR-BRSTD',
        'BOX', 'BRICK', 'BRASS', 'BRSTONE', 'HEX', 'HONEY', 'CORK', 'INSUL',
        'AR-HBONE', 'AR-PARQ1', 'AR-RROOF', 'AR-RSHKE');
    return m;
})();

function hatchCategory(patternName) {
    if (!patternName) return 'crosshatch';
    // Strip ACadSharp's `,_I` suffix (modifier flags) before lookup.
    const key = patternName.split(',')[0].toUpperCase();
    if (HATCH_CATEGORY[key]) return HATCH_CATEGORY[key];
    if (key.startsWith('ANSI')) return 'crosshatch';
    if (key.startsWith('AR-')) {
        if (key.includes('SAND') || key.includes('CONC')) return 'stipple';
        return 'brick';
    }
    if (key.startsWith('ISO')) return 'crosshatch';
    return 'crosshatch';  // safe default
}

function hatchBbox(loops) {
    let minX = Infinity, minY = Infinity, maxX = -Infinity, maxY = -Infinity;
    for (const loop of loops) {
        for (const p of loop.points ?? []) {
            if (p[0] < minX) minX = p[0];
            if (p[0] > maxX) maxX = p[0];
            if (p[1] < minY) minY = p[1];
            if (p[1] > maxY) maxY = p[1];
        }
    }
    if (!isFinite(minX)) return null;
    return [minX, minY, maxX, maxY];
}

// Render an approximated AutoCAD-style hatch pattern inside the current clip
// path. Sizes are expressed in CSS pixels then divided by vp.scale so the
// pattern stays the same size on screen regardless of zoom level.
function drawHatchPattern(ctx, category, bbox, vp) {
    const px = 1 / vp.scale;
    ctx.lineWidth = px;  // pattern strokes are 1 CSS px
    ctx.setLineDash([]);
    switch (category) {
        case 'stipple':     return drawStippleFill(ctx, bbox, vp);
        case 'crosshatch':  return drawCrosshatchFill(ctx, bbox, vp, 1);
        case 'doublecross': return drawCrosshatchFill(ctx, bbox, vp, 2);
        case 'brick':       return drawBrickFill(ctx, bbox, vp);
        default:            return drawCrosshatchFill(ctx, bbox, vp, 1);
    }
}

// Deterministic pseudo-random for stipple jitter — keeps dots stable across
// re-renders without an external RNG.
function patternJitter(x, y, seed) {
    const s = Math.sin(x * 12.9898 + y * 78.233 + seed * 37.719);
    return s - Math.floor(s);
}

function drawStippleFill(ctx, bbox, vp) {
    const px = 1 / vp.scale;
    const spacing = 5 * px;          // ≈ 5 CSS px between dots
    const dotSize = 0.8 * px;
    const startX = Math.floor(bbox[0] / spacing) * spacing;
    const startY = Math.floor(bbox[1] / spacing) * spacing;
    for (let x = startX; x <= bbox[2]; x += spacing) {
        for (let y = startY; y <= bbox[3]; y += spacing) {
            const jx = (patternJitter(x, y, 1) - 0.5) * spacing * 0.7;
            const jy = (patternJitter(x, y, 2) - 0.5) * spacing * 0.7;
            ctx.fillRect(x + jx - dotSize / 2, y + jy - dotSize / 2, dotSize, dotSize);
        }
    }
}

function drawCrosshatchFill(ctx, bbox, vp, directionCount) {
    const px = 1 / vp.scale;
    const spacing = 5 * px;
    ctx.beginPath();
    // Diagonal lines of slope +1 (y = x + c)
    const cMin1 = bbox[1] - bbox[2];
    const cMax1 = bbox[3] - bbox[0];
    for (let c = Math.floor(cMin1 / spacing) * spacing; c <= cMax1; c += spacing) {
        ctx.moveTo(bbox[0], bbox[0] + c);
        ctx.lineTo(bbox[2], bbox[2] + c);
    }
    if (directionCount >= 2) {
        // Diagonal lines of slope -1 (y = -x + c)
        const cMin2 = bbox[1] + bbox[0];
        const cMax2 = bbox[3] + bbox[2];
        for (let c = Math.floor(cMin2 / spacing) * spacing; c <= cMax2; c += spacing) {
            ctx.moveTo(bbox[0], c - bbox[0]);
            ctx.lineTo(bbox[2], c - bbox[2]);
        }
    }
    ctx.stroke();
}

function drawBrickFill(ctx, bbox, vp) {
    const px = 1 / vp.scale;
    const brickW = 12 * px;
    const brickH = 5 * px;
    ctx.beginPath();
    const startY = Math.floor(bbox[1] / brickH) * brickH;
    for (let y = startY, row = 0; y <= bbox[3]; y += brickH, row++) {
        // Horizontal line
        ctx.moveTo(bbox[0], y);
        ctx.lineTo(bbox[2], y);
        // Vertical separators (offset alternating rows by half brick width)
        const offset = (row % 2 === 0) ? 0 : brickW / 2;
        const xStart = Math.floor((bbox[0] - offset) / brickW) * brickW + offset;
        for (let x = xStart; x <= bbox[2]; x += brickW) {
            ctx.moveTo(x, y);
            ctx.lineTo(x, y + brickH);
        }
    }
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
