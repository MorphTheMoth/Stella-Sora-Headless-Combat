export class SchematicViewer {
    constructor(canvas, readoutEl, controls, getCharMeta) {
        this.canvas = canvas;
        this.ctx = canvas.getContext('2d');
        this.readoutEl = readoutEl;
        this.controls = controls;
        this.getCharMeta = getCharMeta;

        this.replay = null;
        this.frameIdx = 0;
        this.playing = false;
        this.speed = 1;
        this.lastTick = 0;
        this.playTime = 0;
        this.timelineKey = null;
        this.rafId = 0;
        this.runningDmg = [];
        this.popups = [];
        this.lastPopupIdx = -1;
        this.hiddenChars = new Set();
        this.entityCidMap = new Map();
        this.summonDataCidMap = new Map();
        this.teamCids = new Set();
        this.lastView = null;

        this.bindControls();
        this.resize();
        window.addEventListener('resize', () => this.resize());
    }

    resolveOwnerCid(entityId, fallbackCid) {
        if (entityId != null && this.entityCidMap.has(entityId)) return this.entityCidMap.get(entityId);
        if (fallbackCid != null && this.teamCids.has(fallbackCid)) return fallbackCid;
        if (fallbackCid != null && this.summonDataCidMap.has(fallbackCid)) return this.summonDataCidMap.get(fallbackCid);
        if (fallbackCid >= 1000000) {
            const prefix = Math.floor(fallbackCid / 100000);
            if (this.teamCids.has(prefix)) return prefix;
        }
        return null;
    }

    getCharColor(cid) {
        return this.getCharMeta(cid).color || '#888888';
    }

    isCharHidden(cid) {
        return cid != null && this.hiddenChars.has(cid);
    }

    toggleChar(cid) {
        if (cid == null || Number.isNaN(cid)) return;
        if (this.hiddenChars.has(cid)) this.hiddenChars.delete(cid);
        else this.hiddenChars.add(cid);
        this.render();
    }

    bindControls() {
        const c = this.controls;
        c.playBtn.addEventListener('click', () => this.togglePlay());
        c.prevBtn.addEventListener('click', () => this.step(-1));
        c.nextBtn.addEventListener('click', () => this.step(1));
        c.scrubber.addEventListener('input', () => {
            this.frameIdx = Number(c.scrubber.value) || 0;
            this.popups = [];
            this.lastPopupIdx = this.frameIdx;
            this.playTime = this.frameTime(this.frameIdx);
            this.lastTick = performance.now();
            this.render();
        });
        c.speedSel.addEventListener('change', () => {
            this.speed = Number(c.speedSel.value) || 1;
        });
        for (const chk of Object.values(c.layers)) {
            chk.addEventListener('change', () => this.render());
        }
        this.readoutEl.addEventListener('click', e => {
            const card = e.target.closest('[data-cid]');
            if (!card) return;
            this.toggleChar(Number(card.dataset.cid));
        });
        this.canvas.addEventListener('click', e => {
            const frame = this.replay?.frames?.[this.frameIdx];
            if (!frame || !this.lastView) return;
            const rect = this.canvas.getBoundingClientRect();
            const mx = e.clientX - rect.left;
            const my = e.clientY - rect.top;
            const { wx, wz, scale } = this.lastView;
            for (const a of frame.actors || []) {
                if (this.isCharHidden(a.cid)) continue;
                const rad = Math.max(6, (a.r || 0.55) * scale);
                const hitRad = Math.max(12, rad + 4);
                const dx = mx - wx(a.x);
                const dy = my - wz(a.z);
                if (dx * dx + dy * dy <= hitRad * hitRad) {
                    this.toggleChar(a.cid);
                    return;
                }
            }
        });
        window.addEventListener('keydown', e => {
            if (!this.canvas.closest('.view.active')) return;
            if (e.target.tagName === 'INPUT' || e.target.tagName === 'TEXTAREA' || e.target.tagName === 'SELECT') return;
            if (e.code === 'Space') {
                e.preventDefault();
                this.togglePlay();
            } else if (e.code === 'ArrowLeft') {
                e.preventDefault();
                this.step(-1);
            } else if (e.code === 'ArrowRight') {
                e.preventDefault();
                this.step(1);
            }
        });
    }

    load(replay) {
        this.stop();
        this.replay = replay;
        this.frameIdx = 0;
        this.popups = [];
        this.lastPopupIdx = -1;
        this.hiddenChars.clear();
        this.entityCidMap.clear();
        this.summonDataCidMap.clear();
        this.teamCids.clear();

        for (const cid of replay?.meta?.team || []) this.teamCids.add(Number(cid));

        const frames = replay?.frames || [];
        const isMonotonic = key => frames.length > 1 && frames.every((f, i) =>
            Number.isFinite(f[key]) && (i === 0 || f[key] >= frames[i - 1][key] - 1e-9));
        this.timelineKey = isMonotonic('wt') ? 'wt' : isMonotonic('t') ? 't' : null;
        for (const fr of frames) {
            for (const a of fr.actors || []) {
                if (a.id != null && a.cid != null) {
                    this.entityCidMap.set(a.id, a.cid);
                    this.teamCids.add(a.cid);
                }
            }
        }
        for (const fr of frames) {
            for (const s of fr.summons || []) {
                if (s.id != null && this.entityCidMap.has(s.own)) {
                    const ownerCid = this.entityCidMap.get(s.own);
                    this.entityCidMap.set(s.id, ownerCid);
                    if (s.cid != null) this.summonDataCidMap.set(s.cid, ownerCid);
                }
            }
        }

        this.runningDmg = new Array(frames.length);
        let acc = 0;
        for (let i = 0; i < frames.length; i++) {
            const hits = frames[i].hits || [];
            for (const h of hits) acc += h.dmg || 0;
            this.runningDmg[i] = acc;
        }

        this.controls.scrubber.max = String(Math.max(0, frames.length - 1));
        this.controls.scrubber.value = '0';
        this.resize();
        this.render();
    }

    togglePlay() {
        if (!this.replay?.frames?.length) return;
        if (this.playing) {
            this.stop();
        } else {
            if (this.frameIdx >= this.replay.frames.length - 1) {
                this.frameIdx = 0;
                this.popups = [];
                this.lastPopupIdx = -1;
            }
            this.playing = true;
            this.controls.playBtn.textContent = 'Pause';
            this.lastTick = performance.now();
            this.playTime = this.frameTime(this.frameIdx);
            this.rafId = requestAnimationFrame(t => this.tick(t));
        }
    }

    stop() {
        this.playing = false;
        this.controls.playBtn.textContent = 'Play';
        if (this.rafId) {
            cancelAnimationFrame(this.rafId);
            this.rafId = 0;
        }
    }

    step(delta) {
        if (!this.replay?.frames?.length) return;
        this.stop();
        this.frameIdx = Math.max(0, Math.min(this.replay.frames.length - 1, this.frameIdx + delta));
        this.collectPopups(this.frameIdx);
        this.render();
    }

    frameClock(frame) {
        if (!frame) return 0;
        if (this.timelineKey && Number.isFinite(frame[this.timelineKey])) return frame[this.timelineKey];
        return frame.t || 0;
    }

    frameTime(idx) {
        const frames = this.replay?.frames || [];
        if (idx < 0 || idx >= frames.length) return 0;
        if (this.timelineKey) return frames[idx][this.timelineKey] || 0;
        const hz = this.replay?.meta?.sampleHz || 10;
        return idx / hz;
    }

    tick(now) {
        if (!this.playing || !this.replay?.frames?.length) return;
        const frames = this.replay.frames;
        const elapsed = Math.max(0, (now - this.lastTick) / 1000);
        this.lastTick = now;
        this.playTime += elapsed * this.speed;
        const endT = this.frameTime(frames.length - 1);
        let next = this.frameIdx;
        while (next + 1 < frames.length && this.frameTime(next + 1) <= this.playTime + 1e-9) {
            next++;
            this.collectPopups(next);
        }
        if (next !== this.frameIdx) {
            this.frameIdx = next;
            this.render();
        }
        if (this.frameIdx >= frames.length - 1 || this.playTime >= endT) {
            if (this.frameIdx < frames.length - 1) {
                for (let i = this.frameIdx + 1; i < frames.length; i++) this.collectPopups(i);
                this.frameIdx = frames.length - 1;
                this.render();
            }
            this.stop();
            return;
        }
        this.rafId = requestAnimationFrame(t => this.tick(t));
    }

    collectPopups(idx) {
        const frame = this.replay?.frames?.[idx];
        if (!frame || idx === this.lastPopupIdx) return;
        this.lastPopupIdx = idx;
        if (frame.hits) {
            for (const h of frame.hits) {
                this.popups.push({
                    x: h.tx + (Math.random() - 0.5) * 1.4,
                    z: h.tz + (Math.random() - 0.5) * 0.9,
                    dmg: h.dmg,
                    crit: Boolean(h.crit),
                    cid: this.resolveOwnerCid(h.attId, h.att),
                    t: frame.t,
                });
            }
            if (this.popups.length > 80) this.popups.splice(0, this.popups.length - 80);
        }
    }

    resize() {
        const rect = this.canvas.getBoundingClientRect();
        if (rect.width === 0 || rect.height === 0) return;
        const dpr = window.devicePixelRatio || 1;
        this.canvas.width = Math.round(rect.width * dpr);
        this.canvas.height = Math.round(rect.height * dpr);
        this.ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
        this.render();
    }

    render() {
        const ctx = this.ctx;
        const rect = this.canvas.getBoundingClientRect();
        const W = rect.width || 640;
        const H = rect.height || 540;
        ctx.clearRect(0, 0, W, H);
        ctx.fillStyle = '#121212';
        ctx.fillRect(0, 0, W, H);

        if (!this.replay?.frames?.length) {
            ctx.fillStyle = '#666';
            ctx.font = '12px sans-serif';
            ctx.textAlign = 'center';
            ctx.fillText('No replay loaded', W / 2, H / 2);
            return;
        }

        const frame = this.replay.frames[this.frameIdx];
        const arena = this.replay.meta?.arena || { radius: 14.725, corridor: { minX: -2, maxX: 3, minZ: -28.875, maxZ: -14 } };
        const scale = Math.min(W, H) / 36;
        const cx = W / 2;
        const cy = H / 2 - scale * 1.5;

        const wx = x => cx + x * scale;
        const wz = z => cy - z * scale; // +Z is up on screen
        this.lastView = { wx, wz, scale };

        this.controls.scrubber.value = String(this.frameIdx);
        this.controls.timeEl.textContent = formatTime(this.frameClock(frame));

        const layers = this.controls.layers;

        // 1. Arena corridor + main circle
        const cor = arena.corridor;
        if (cor) {
            ctx.fillStyle = '#191919';
            ctx.strokeStyle = '#333';
            ctx.lineWidth = 1.5;
            const x0 = wx(cor.minX);
            const z0 = wz(cor.maxZ);
            ctx.fillRect(x0, z0, (cor.maxX - cor.minX) * scale, (cor.maxZ - cor.minZ) * scale);
            ctx.strokeRect(x0, z0, (cor.maxX - cor.minX) * scale, (cor.maxZ - cor.minZ) * scale);
        }

        ctx.beginPath();
        ctx.arc(wx(0), wz(0), (arena.radius || 14.725) * scale, 0, Math.PI * 2);
        ctx.fillStyle = '#1a1a1a';
        ctx.fill();
        ctx.strokeStyle = '#3a3a3a';
        ctx.lineWidth = 1.5;
        ctx.stroke();

        // 5m range rings
        ctx.strokeStyle = '#252525';
        ctx.lineWidth = 1;
        for (const rm of [5, 10]) {
            ctx.beginPath();
            ctx.arc(wx(0), wz(0), rm * scale, 0, Math.PI * 2);
            ctx.stroke();
        }
        ctx.beginPath();
        ctx.moveTo(wx(-arena.radius), wz(0));
        ctx.lineTo(wx(arena.radius), wz(0));
        ctx.moveTo(wx(0), wz(-arena.radius));
        ctx.lineTo(wx(0), wz(arena.radius));
        ctx.stroke();

        // Obstacles
        for (const o of arena.obstacles || []) {
            this.drawShape(ctx, wx, wz, scale, o.shape === 2 ? 0 : 1, o.x, o.z, o.rot || 0, o.r || 0.5, 0, 0, o.w || 1, o.l || 1, 'rgba(90,90,90,0.45)', '#666', false);
        }

        // 2. Persistent AoEs
        if (layers.aoes.checked) {
            for (const a of frame.aoes || []) {
                const cid = this.resolveOwnerCid(a.own);
                if (this.isCharHidden(cid)) continue;
                const col = cid != null ? this.getCharColor(cid) : '#9a7a7a';
                const fill = hexAlpha(col, a.active ? 0.16 : 0.08);
                const stroke = hexAlpha(col, a.active ? 0.72 : 0.55);
                this.drawShape(ctx, wx, wz, scale, a.shape, a.x, a.z, a.rot, a.r, a.innerR, a.angle, a.w, a.l, fill, stroke, !a.active);
            }
        }

        // 3. Transient HitBox swings
        if (layers.swings.checked) {
            const frameAoes = frame.aoes || [];
            for (const s of frame.swings || []) {
                let cid = this.resolveOwnerCid(s.own, s.att);
                if (s.aoe || (!s.own && !s.att)) {
                    const matchedAoe = frameAoes.find(a =>
                        a.shape === s.shape
                        && Math.abs((a.x || 0) - (s.x || 0)) < 0.75
                        && Math.abs((a.z || 0) - (s.z || 0)) < 0.75
                        && Math.abs((a.r || 0) - (s.r || 0)) < 0.6);
                    if (matchedAoe) {
                        if (layers.aoes.checked) continue;
                        if (cid == null) cid = this.resolveOwnerCid(matchedAoe.own);
                    }
                }
                if (this.isCharHidden(cid)) continue;
                const col = cid != null ? this.getCharColor(cid) : '#777777';
                this.drawShape(ctx, wx, wz, scale, s.shape, s.x, s.z, s.rot, s.r, s.innerR, s.angle, s.w, s.l, hexAlpha(col, 0.18), hexAlpha(col, 0.82), false);
            }
        }

        // 4. Target lines + summon owner tethers
        const entityPos = new Map();
        for (const a of frame.actors || []) entityPos.set(a.id, a);
        for (const m of frame.monsters || []) entityPos.set(m.id, m);

        if (layers.targets.checked) {
            ctx.save();
            ctx.setLineDash([4, 4]);
            ctx.lineWidth = 1;
            for (const a of frame.actors || []) {
                if (this.isCharHidden(a.cid)) continue;
                if (!a.active || !a.tgt) continue;
                const tgt = entityPos.get(a.tgt);
                if (!tgt) continue;
                ctx.strokeStyle = 'rgba(200,200,200,0.22)';
                ctx.beginPath();
                ctx.moveTo(wx(a.x), wz(a.z));
                ctx.lineTo(wx(tgt.x), wz(tgt.z));
                ctx.stroke();
            }
            for (const s of frame.summons || []) {
                const cid = this.resolveOwnerCid(s.own);
                if (this.isCharHidden(cid)) continue;
                const own = entityPos.get(s.own);
                if (!own) continue;
                const col = cid != null ? this.getCharColor(cid) : '#9a9a9a';
                ctx.strokeStyle = hexAlpha(col, 0.3);
                ctx.beginPath();
                ctx.moveTo(wx(s.x), wz(s.z));
                ctx.lineTo(wx(own.x), wz(own.z));
                ctx.stroke();
            }
            ctx.restore();
        }

        // 5. Weapons / Projectiles
        if (layers.weapons.checked) {
            for (const w of frame.weapons || []) {
                const cid = this.resolveOwnerCid(w.own);
                if (this.isCharHidden(cid)) continue;
                const col = cid != null ? this.getCharColor(cid) : '#9a7a7a';
                if (w.kind === 'laser' && Array.isArray(w.pts) && w.pts.length >= 2) {
                    ctx.strokeStyle = hexAlpha(col, 0.85);
                    ctx.lineWidth = 2.5;
                    ctx.beginPath();
                    ctx.moveTo(wx(w.pts[0][0]), wz(w.pts[0][1]));
                    for (let i = 1; i < w.pts.length; i++) ctx.lineTo(wx(w.pts[i][0]), wz(w.pts[i][1]));
                    ctx.stroke();
                } else if (w.kind === 'bomb') {
                    this.drawShape(ctx, wx, wz, scale, w.bShape ?? 1, w.tx ?? w.x, w.tz ?? w.z, w.rot, w.outerR || w.r || 1.5, w.innerR || 0, w.angle || 0, w.w, w.l, hexAlpha(col, 0.16), hexAlpha(col, 0.8), true);
                } else if (w.kind === 'rotate') {
                    this.drawShape(ctx, wx, wz, scale, 1, w.x, w.z, w.rot, Math.max(0.3, w.r || 0.8), w.innerR || 0, w.angle || 0, 0, 0, hexAlpha(col, 0.18), hexAlpha(col, 0.8), false);
                } else if (w.bShape !== undefined) {
                    this.drawShape(ctx, wx, wz, scale, w.bShape, w.x, w.z, w.rot, Math.max(0.25, w.r || 0.4), 0, 0, w.w || 0.5, w.l || 0.8, hexAlpha(col, 0.18), hexAlpha(col, 0.78), false);
                } else {
                    ctx.beginPath();
                    ctx.arc(wx(w.x), wz(w.z), Math.max(3, (w.r || 0.25) * scale), 0, Math.PI * 2);
                    ctx.fillStyle = hexAlpha(col, 0.22);
                    ctx.fill();
                    ctx.strokeStyle = hexAlpha(col, 0.82);
                    ctx.lineWidth = 1.3;
                    ctx.stroke();
                }
            }
        }

        // 6. Monsters / Boss
        for (const m of frame.monsters || []) {
            const rad = Math.max(6, (m.r || 1.0) * scale);
            ctx.beginPath();
            ctx.arc(wx(m.x), wz(m.z), rad, 0, Math.PI * 2);
            ctx.fillStyle = m.broken ? 'rgba(200, 200, 200, 0.18)' : 'rgba(160, 120, 120, 0.18)';
            ctx.fill();
            ctx.strokeStyle = m.broken ? '#b8b8b8' : '#9a7878';
            ctx.lineWidth = 2;
            ctx.stroke();

            // Facing tick
            const radAng = ((m.rot || 0) * Math.PI) / 180;
            ctx.beginPath();
            ctx.moveTo(wx(m.x), wz(m.z));
            ctx.lineTo(wx(m.x + Math.sin(radAng) * (m.r || 1.0)), wz(m.z + Math.cos(radAng) * (m.r || 1.0)));
            ctx.stroke();

            // Mini HP / toughness bar
            const bw = Math.max(36, rad * 1.6);
            const bx = wx(m.x) - bw / 2;
            const by = wz(m.z) - rad - 12;
            if (m.hpMax > 0) {
                ctx.fillStyle = '#111';
                ctx.fillRect(bx, by, bw, 4);
                ctx.fillStyle = '#8c5a5a';
                ctx.fillRect(bx, by, bw * Math.max(0, Math.min(1, m.hp / m.hpMax)), 4);
            }
            if (m.toughMax > 0) {
                ctx.fillStyle = '#111';
                ctx.fillRect(bx, by + 5, bw, 3);
                ctx.fillStyle = m.broken ? '#b8b8b8' : '#7a7a7a';
                ctx.fillRect(bx, by + 5, bw * Math.max(0, Math.min(1, m.tough / m.toughMax)), 3);
            }

            if (layers.labels.checked) {
                ctx.fillStyle = '#ddd';
                ctx.font = '11px sans-serif';
                ctx.textAlign = 'center';
                ctx.fillText(`Boss ${m.cid}`, wx(m.x), wz(m.z) + rad + 13);
            }
        }

        // 7. Summons (diamonds)
        for (const s of frame.summons || []) {
            const cid = this.resolveOwnerCid(s.own);
            if (this.isCharHidden(cid)) continue;
            const col = cid != null ? this.getCharColor(cid) : '#9a9a9a';
            const rad = Math.max(5, (s.r || 0.45) * scale);
            const sx = wx(s.x);
            const sz = wz(s.z);
            ctx.beginPath();
            ctx.moveTo(sx, sz - rad);
            ctx.lineTo(sx + rad, sz);
            ctx.lineTo(sx, sz + rad);
            ctx.lineTo(sx - rad, sz);
            ctx.closePath();
            ctx.fillStyle = hexAlpha(col, 0.25);
            ctx.fill();
            ctx.strokeStyle = col;
            ctx.lineWidth = 1.4;
            ctx.stroke();
        }

        // 8. Players
        for (const a of frame.actors || []) {
            if (this.isCharHidden(a.cid)) continue;
            const meta = this.getCharMeta(a.cid);
            const col = this.getCharColor(a.cid);
            const rad = Math.max(6, (a.r || 0.55) * scale);
            ctx.save();
            if (!a.active) ctx.globalAlpha = 0.28;
            ctx.beginPath();
            ctx.arc(wx(a.x), wz(a.z), rad, 0, Math.PI * 2);
            ctx.fillStyle = hexAlpha(col, a.kind === 'main' ? 0.35 : 0.22);
            ctx.fill();
            ctx.strokeStyle = col;
            ctx.lineWidth = a.kind === 'main' ? 2.2 : 1.5;
            if (!a.active) ctx.setLineDash([3, 3]);
            ctx.stroke();
            ctx.setLineDash([]);

            const ang = ((a.rot || 0) * Math.PI) / 180;
            ctx.beginPath();
            ctx.moveTo(wx(a.x), wz(a.z));
            ctx.lineTo(wx(a.x + Math.sin(ang) * ((a.r || 0.55) + 0.5)), wz(a.z + Math.cos(ang) * ((a.r || 0.55) + 0.5)));
            ctx.stroke();

            if (layers.labels.checked) {
                ctx.fillStyle = '#f0f0f0';
                ctx.font = 'bold 11px sans-serif';
                ctx.textAlign = 'center';
                ctx.fillText(meta.name, wx(a.x), wz(a.z) - rad - 5);
            }
            ctx.restore();
        }

        // 9. Damage popups (fade over 1.0s)
        if (layers.dmg.checked) {
            const curT = frame.t || 0;
            this.popups = this.popups.filter(p => curT - p.t >= 0 && curT - p.t <= 1.0);
            ctx.textAlign = 'center';
            for (const p of this.popups) {
                if (this.isCharHidden(p.cid)) continue;
                const age = curT - p.t;
                const col = p.cid != null ? this.getCharColor(p.cid) : '#cccccc';
                ctx.save();
                ctx.globalAlpha = Math.max(0, 1 - age);
                ctx.font = p.crit ? 'bold 13px sans-serif' : '11px sans-serif';
                ctx.fillStyle = col;
                ctx.fillText(formatShort(p.dmg), wx(p.x), wz(p.z) - age * 26);
                ctx.restore();
            }
        }

        this.renderReadout(frame);
    }

    drawShape(ctx, wx, wz, scale, shape, x, z, rotDeg, r, innerR, angleDeg, w, l, fill, stroke, dashed) {
        ctx.save();
        ctx.fillStyle = fill;
        ctx.strokeStyle = stroke;
        ctx.lineWidth = 1.3;
        if (dashed) ctx.setLineDash([4, 3]);
        const px = wx(x);
        const pz = wz(z);
        const rotRad = ((rotDeg || 0) * Math.PI) / 180;

        if (shape === 0) {
            // Rectangle
            ctx.translate(px, pz);
            ctx.rotate(rotRad);
            const rw = Math.max(2, (w || 1) * scale);
            const rl = Math.max(2, (l || 1) * scale);
            ctx.fillRect(-rw / 2, -rl / 2, rw, rl);
            ctx.strokeRect(-rw / 2, -rl / 2, rw, rl);
        } else if (shape === 2) {
            // Fan / sector (0 deg = +Z = -PI/2 on canvas)
            const outer = Math.max(2, (r || 1) * scale);
            const inner = Math.max(0, (innerR || 0) * scale);
            const half = (((angleDeg || 60) * Math.PI) / 180) / 2;
            const dir = -Math.PI / 2 + rotRad;
            ctx.beginPath();
            ctx.arc(px, pz, outer, dir - half, dir + half);
            if (inner > 0) ctx.arc(px, pz, inner, dir + half, dir - half, true);
            else ctx.lineTo(px, pz);
            ctx.closePath();
            ctx.fill();
            ctx.stroke();
        } else {
            // Circle / Ring
            const outer = Math.max(2, (r || 0.5) * scale);
            const inner = Math.max(0, (innerR || 0) * scale);
            ctx.beginPath();
            ctx.arc(px, pz, outer, 0, Math.PI * 2);
            if (inner > 0) ctx.arc(px, pz, inner, 0, Math.PI * 2, true);
            ctx.fill('evenodd');
            ctx.stroke();
        }
        ctx.restore();
    }

    renderReadout(frame) {
        const lines = [];
        const dmg = this.runningDmg[this.frameIdx] || 0;
        lines.push(`<div class="readout-group"><div class="readout-title"><span>t = ${formatTime(this.frameClock(frame))}</span><span>${formatShort(dmg)}</span></div><div class="readout-meta">Frame ${frame.f} · ${(frame.weapons || []).length} proj · ${(frame.aoes || []).length} AoE · ${(frame.summons || []).length} summons</div></div>`);

        for (const a of frame.actors || []) {
            const meta = this.getCharMeta(a.cid);
            const col = this.getCharColor(a.cid);
            const hidden = this.isCharHidden(a.cid);
            const enPct = a.enMax > 0 ? Math.max(0, Math.min(100, (a.en / a.enMax) * 100)) : 0;
            const roleLabel = hidden ? 'Hidden' : (a.active ? (a.kind === 'main' ? 'Main' : 'On-field') : 'Off-field');
            lines.push(`<div class="readout-group readout-char${hidden ? ' is-hidden' : ''}" data-cid="${a.cid}" title="Click to ${hidden ? 'show' : 'hide'} ${escapeHtml(meta.name)}"><div class="readout-title"><span class="readout-char-name" style="color:${col}">${escapeHtml(meta.name)}</span><span>${roleLabel}</span></div><div class="readout-meta">${escapeHtml(a.clip || a.state || 'Idle')} (${a.skill || '-'})</div><div class="mini-bar"><div style="width:${enPct.toFixed(1)}%;background:${col}"></div></div></div>`);
        }

        for (const m of frame.monsters || []) {
            const hpPct = m.hpMax > 0 ? Math.max(0, Math.min(100, (m.hp / m.hpMax) * 100)) : 0;
            const tgPct = m.toughMax > 0 ? Math.max(0, Math.min(100, (m.tough / m.toughMax) * 100)) : 0;
            lines.push(`<div class="readout-group"><div class="readout-title"><span>Boss ${m.cid}</span><span>${m.broken ? 'Broken' : `${hpPct.toFixed(1)}%`}</span></div><div class="mini-bar"><div style="width:${hpPct.toFixed(1)}%;background:#8c5a5a"></div></div>${m.toughMax > 0 ? `<div class="mini-bar"><div style="width:${tgPct.toFixed(1)}%;background:${m.broken ? '#b8b8b8' : '#7a7a7a'}"></div></div>` : ''}</div>`);
        }

        this.readoutEl.innerHTML = lines.join('');
    }
}

function hexAlpha(hex, a) {
    const clean = hex.replace('#', '');
    if (clean.length !== 6) return `rgba(200,200,200,${a})`;
    const r = parseInt(clean.slice(0, 2), 16);
    const g = parseInt(clean.slice(2, 4), 16);
    const b = parseInt(clean.slice(4, 6), 16);
    return `rgba(${r},${g},${b},${a})`;
}

function formatTime(sec) {
    const s = Math.max(0, sec);
    const m = Math.floor(s / 60);
    const r = (s - m * 60).toFixed(1).padStart(4, '0');
    return `${String(m).padStart(2, '0')}:${r}`;
}

function formatShort(n) {
    if (n >= 1e9) return `${(n / 1e9).toFixed(2)}B`;
    if (n >= 1e6) return `${(n / 1e6).toFixed(2)}M`;
    if (n >= 1e3) return `${(n / 1e3).toFixed(1)}K`;
    return String(Math.round(n));
}

function escapeHtml(s) {
    return String(s || '').replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');
}
