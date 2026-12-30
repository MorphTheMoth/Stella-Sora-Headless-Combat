import { SchematicViewer } from './schematic.js';
import { CHAR_BG_COLORS } from './charColors.js';

const HUB_URL = 'https://hub.morphina.moe';

const state = {
    meta: { chars: {}, discs: {}, sampleNebula: '' },
    lastRun: null,
    currentUpload: null,
    uploadPromise: null,
    historyUploads: new Map(),
    parseTimer: 0,
};

const $ = id => document.getElementById(id);

function getCharMeta(id) {
    const entry = state.meta.chars?.[String(id)];
    const color = entry?.color || CHAR_BG_COLORS[Number(id)] || '#888888';
    if (entry) return { name: entry.name || String(id), element: entry.element || 'Other', color };
    return { name: String(id), element: 'Other', color };
}

function hexAlpha(hex, a) {
    const clean = String(hex || '').replace('#', '');
    if (clean.length !== 6) return `rgba(136,136,136,${a})`;
    const r = parseInt(clean.slice(0, 2), 16);
    const g = parseInt(clean.slice(2, 4), 16);
    const b = parseInt(clean.slice(4, 6), 16);
    return `rgba(${r},${g},${b},${a})`;
}

const schematic = new SchematicViewer(
    $('schematicCanvas'),
    $('schematicReadout'),
    {
        playBtn: $('schPlayBtn'),
        prevBtn: $('schPrevBtn'),
        nextBtn: $('schNextBtn'),
        scrubber: $('schScrubber'),
        timeEl: $('schTime'),
        speedSel: $('schSpeed'),
        layers: {
            aoes: $('layerAoes'),
            weapons: $('layerWeapons'),
            swings: $('layerSwings'),
            dmg: $('layerDmg'),
            targets: $('layerTargets'),
            labels: $('layerLabels'),
        },
    },
    getCharMeta,
);

function switchTab(name) {
    document.querySelectorAll('.tab-btn').forEach(btn => {
        const active = btn.dataset.tab === name;
        btn.classList.toggle('active', active);
        btn.setAttribute('aria-selected', String(active));
    });
    document.querySelectorAll('.view').forEach(v => {
        v.classList.toggle('active', v.id === `view-${name}`);
    });
    if (name === 'schematic') {
        schematic.resize();
        refreshRuns(true);
    } else if (name === 'history') {
        refreshRuns(false);
    }
}

document.querySelectorAll('.tab-btn').forEach(btn => {
    btn.addEventListener('click', () => switchTab(btn.dataset.tab));
});

$('loadSampleBtn').addEventListener('click', () => {
    $('nebulaInput').value = state.meta.sampleNebula || '';
    scheduleParse();
});

$('clearCmdBtn').addEventListener('click', () => {
    $('nebulaInput').value = '';
    scheduleParse();
});

$('nebulaInput').addEventListener('input', scheduleParse);

function scheduleParse() {
    clearTimeout(state.parseTimer);
    state.parseTimer = setTimeout(parseCommand, 160);
}

async function parseCommand() {
    const nebula = $('nebulaInput').value.trim();
    const el = $('parseLine');
    if (!nebula) {
        el.className = 'parse-line';
        el.textContent = 'Waiting for command.';
        return;
    }
    try {
        const res = await fetch('/api/parse', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ nebula }),
        });
        const data = await res.json();
        if (!data.ok) {
            el.className = 'parse-line is-err';
            el.textContent = data.error || 'Could not parse command.';
            return;
        }
        el.className = 'parse-line is-ok';
        const chips = (data.team || []).map(c => {
            const m = getCharMeta(c.id);
            const tint = hexAlpha(m.color, 0.16);
            const border = hexAlpha(m.color, 0.65);
            return `<span class="team-chip" style="background:${tint};border-color:${border}">${escapeHtml(m.name)} (lv${c.level} t${c.talent})</span>`;
        }).join('');
        el.innerHTML = `${chips}<span>${data.discs.length} discs · ${data.potentialCount} pots · ${data.noteCount} notes · ${data.emblemCount} emblem slots</span>`;
    } catch (err) {
        el.className = 'parse-line is-err';
        el.textContent = err.message || 'Parse request failed.';
    }
}

$('runBtn').addEventListener('click', runSimulation);

async function runSimulation() {
    const nebula = $('nebulaInput').value.trim();
    if (!nebula) {
        $('runStatus').textContent = 'Paste a Nebula command first.';
        return;
    }
    const btn = $('runBtn');
    btn.disabled = true;
    state.currentUpload = null;
    state.uploadPromise = null;
    $('runStatus').textContent = 'Running simulation...';
    const payload = {
        nebula,
        timeLimit: Number($('timeLimitInput').value) || 180,
        toughnessPct: Number($('toughnessInput').value) || 0,
        seed: Number($('seedInput').value) || 42,
        ultTimeline: $('ultTimelineInput').value || 'none',
        title: $('titleInput').value.trim(),
        author: $('authorInput').value.trim() || 'StellaSoraHeadless',
        recordSchematic: $('recordSchematicCheck').checked,
        uploadToHub: false,
        unlisted: true,
        hubUrl: HUB_URL,
    };

    try {
        const res = await fetch('/api/run', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(payload),
        });
        const data = await res.json();
        if (!res.ok) throw new Error(data.error || `HTTP ${res.status}`);
        state.lastRun = data;
        state.currentUpload = data.upload || null;
        state.uploadPromise = null;
        renderResult(data);
        $('runStatus').textContent = data.failed ? 'Finished with errors.' : `Saved ${data.logFile}`;
    } catch (err) {
        $('runStatus').textContent = err.message || 'Simulation failed.';
    } finally {
        btn.disabled = false;
    }
}

function renderResult(data) {
    $('resultPanel').classList.remove('hidden');
    const summary = data.summary || {};
    $('resultHeading').textContent = (summary.teamNames || []).join(' / ') || data.logFile;
    $('resultErrTag').classList.toggle('hidden', !data.failed);

    const warnCount = (data.warnings || []).length;
    const warnTag = $('resultWarnTag');
    if (warnCount > 0) {
        warnTag.textContent = `${warnCount} warning${warnCount === 1 ? '' : 's'}`;
        warnTag.classList.remove('hidden');
    } else {
        warnTag.classList.add('hidden');
    }

    $('metricDmg').textContent = formatNumber(summary.totalDamage ?? data.totalDamage ?? 0);
    $('metricDps').textContent = formatNumber(summary.dps ?? 0);
    $('metricHits').textContent = String(summary.hits ?? data.hitCount ?? 0);
    $('metricSpan').textContent = `${(summary.spanSeconds ?? data.simSeconds ?? 0).toFixed(1)}s`;
    $('metricSpan').title = `LockStep frames: ${data.frames}`;
    $('metricElapsed').textContent = `${((data.elapsedMs || 0) / 1000).toFixed(1)}s`;

    const bars = (summary.attackers || []).map(a => {
        const cid = a.id.startsWith('p:') ? a.id.slice(2) : a.id;
        const m = getCharMeta(cid);
        const col = m.color;
        return `<div class="share-row"><span>${escapeHtml(m.name)}</span><div class="share-track"><div class="share-fill" style="width:${Math.max(1, a.sharePct)}%;background:${col}"></div></div><span class="share-dmg">${formatNumber(a.damage)}</span><span class="share-pct">${a.sharePct.toFixed(1)}%</span></div>`;
    }).join('');
    $('shareBars').innerHTML = bars || '<div class="status-text">No damage recorded.</div>';

    $('openSchematicBtn').classList.toggle('hidden', !data.replayFile);

    renderHubUploadState(data.upload || null, data.uploadError);

    const diagLines = data.diagnostics || [];
    $('diagSummary').textContent = `Diagnostics (${diagLines.length} lines${warnCount ? `, ${warnCount} warnings` : ''})`;
    $('diagLog').textContent = diagLines.join('\n');
    $('diagDetails').open = Boolean(data.failed || warnCount > 0);
}

function renderHubUploadState(upload, errMsg) {
    const row = $('hubResultRow');
    const errEl = $('hubUploadError');
    if (errMsg) {
        errEl.textContent = errMsg;
        errEl.classList.remove('hidden');
    } else {
        errEl.classList.add('hidden');
    }
    const hasValidRun = Boolean(state.lastRun && !state.lastRun.failed);
    if (!hasValidRun) {
        row.classList.add('hidden');
        return;
    }
    row.classList.remove('hidden');
    if (!upload) {
        $('hubVisTag').classList.add('hidden');
        $('hubPubTag').classList.add('hidden');
        $('hubResultUrl').classList.add('hidden');
        $('hubResultUrl').value = '';
        $('toggleHubVisBtn').textContent = 'Make Public';
        return;
    }
    $('hubVisTag').classList.toggle('hidden', !upload.isUnlisted);
    $('hubPubTag').classList.toggle('hidden', Boolean(upload.isUnlisted));
    $('hubResultUrl').classList.remove('hidden');
    $('hubResultUrl').value = upload.url;
    $('toggleHubVisBtn').textContent = upload.isUnlisted ? 'Make Public' : 'Hide from Hub';
}

async function ensureUploaded(unlisted = true) {
    if (state.currentUpload) return state.currentUpload;
    if (state.uploadPromise) return state.uploadPromise;
    if (!state.lastRun?.logFile) throw new Error('No run available to upload.');
    state.uploadPromise = (async () => {
        const res = await fetch('/api/upload', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                file: state.lastRun.logFile,
                title: $('titleInput').value.trim() || $('resultHeading').textContent,
                author: $('authorInput').value.trim() || 'StellaSoraHeadless',
                unlisted,
                hubUrl: HUB_URL,
            }),
        });
        const data = await res.json();
        if (!res.ok) throw new Error(data.error || `HTTP ${res.status}`);
        state.currentUpload = data;
        if (state.lastRun?.logFile) state.historyUploads.set(state.lastRun.logFile, data);
        renderHubUploadState(data, null);
        return data;
    })();
    try {
        return await state.uploadPromise;
    } finally {
        state.uploadPromise = null;
    }
}

$('openSchematicBtn').addEventListener('click', async () => {
    if (!state.lastRun?.replayFile) return;
    switchTab('schematic');
    await loadReplay(state.lastRun.replayFile);
});

$('openHubLogBtn').addEventListener('click', async () => {
    if (!state.lastRun?.logFile) return;
    const btn = $('openHubLogBtn');
    if (state.currentUpload) {
        window.open(state.currentUpload.openUrl || state.currentUpload.url, '_blank', 'noopener');
        return;
    }
    const win = window.open('', '_blank');
    btn.disabled = true;
    btn.textContent = 'Uploading...';
    try {
        const up = await ensureUploaded(true);
        const target = up.openUrl || up.url;
        if (win) {
            win.opener = null;
            win.location.href = target;
        } else {
            window.open(target, '_blank', 'noopener');
        }
    } catch (err) {
        if (win) try { win.close(); } catch {}
        renderHubUploadState(null, err.message || 'Upload failed.');
    } finally {
        btn.disabled = false;
        btn.textContent = 'Open on MogHub';
    }
});

$('copyHubUrlBtn').addEventListener('click', async () => {
    if (!state.lastRun?.logFile) return;
    const btn = $('copyHubUrlBtn');
    let up = state.currentUpload;
    if (!up) {
        btn.disabled = true;
        btn.textContent = 'Uploading...';
        try {
            up = await ensureUploaded(true);
        } catch (err) {
            renderHubUploadState(null, err.message || 'Upload failed.');
            btn.disabled = false;
            btn.textContent = 'Copy Link';
            return;
        } finally {
            btn.disabled = false;
        }
    }
    const url = up.url;
    if (!url) return;
    try {
        await navigator.clipboard.writeText(url);
        btn.textContent = 'Copied';
        setTimeout(() => { btn.textContent = 'Copy Link'; }, 1200);
    } catch {
        $('hubResultUrl').select();
        btn.textContent = 'Copy Link';
    }
});

$('toggleHubVisBtn').addEventListener('click', async () => {
    if (!state.lastRun?.logFile) return;
    const btn = $('toggleHubVisBtn');
    btn.disabled = true;
    if (!state.currentUpload) {
        btn.textContent = 'Uploading...';
        try {
            await ensureUploaded(false);
        } catch (err) {
            renderHubUploadState(null, err.message || 'Upload failed.');
        } finally {
            btn.disabled = false;
        }
        return;
    }
    const up = state.currentUpload;
    const nextUnlisted = !up.isUnlisted;
    try {
        const res = await fetch('/api/hub-visibility', {
            method: 'PATCH',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                hubUrl: up.hubUrl || HUB_URL,
                id: up.id,
                unlisted: nextUnlisted,
            }),
        });
        const data = await res.json();
        if (!res.ok) throw new Error(data.error || `HTTP ${res.status}`);
        up.isUnlisted = Boolean(data.isUnlisted);
        renderHubUploadState(up, null);
    } catch (err) {
        renderHubUploadState(up, err.message || 'Visibility update failed.');
    } finally {
        btn.disabled = false;
    }
});

$('replaySelect').addEventListener('change', () => {
    const file = $('replaySelect').value;
    if (file) loadReplay(file);
});

$('refreshRunsBtn').addEventListener('click', () => refreshRuns(false));

async function refreshRuns(populateSelectOnly) {
    try {
        const res = await fetch('/api/runs');
        const data = await res.json();
        const runs = data.runs || [];

        const sel = $('replaySelect');
        const prev = sel.value;
        const replays = runs.filter(r => r.hasReplay);
        sel.innerHTML = replays.length
            ? replays.map(r => `<option value="${escapeHtml(r.replayFile)}">${escapeHtml(r.replayFile)}</option>`).join('')
            : '<option value="">No replays</option>';
        if (prev && replays.some(r => r.replayFile === prev)) sel.value = prev;

        if (!populateSelectOnly) {
            $('historyBody').innerHTML = runs.map(r => {
                const sz = `${(r.sizeBytes / 1024).toFixed(0)} KB`;
                const dt = r.mtimeUtc ? new Date(r.mtimeUtc).toLocaleString() : '';
                const watchBtn = r.hasReplay
                    ? `<button type="button" class="btn-control" data-watch="${escapeHtml(r.replayFile)}">Schematic</button>`
                    : '';
                const sendBtn = `<button type="button" class="btn-control" data-send="${escapeHtml(r.file)}">Open on MogHub</button>`;
                return `<tr><td>${escapeHtml(r.file)}</td><td>${sz}</td><td>${escapeHtml(dt)}</td><td class="actions-cell">${watchBtn}${sendBtn}</td></tr>`;
            }).join('') || '<tr><td colspan="4" class="status-text">No saved runs yet.</td></tr>';

            $('historyBody').querySelectorAll('[data-watch]').forEach(btn => {
                btn.addEventListener('click', async () => {
                    switchTab('schematic');
                    await loadReplay(btn.dataset.watch);
                });
            });
            $('historyBody').querySelectorAll('[data-send]').forEach(btn => {
                btn.addEventListener('click', async () => {
                    const file = btn.dataset.send;
                    const cached = state.historyUploads.get(file);
                    if (cached) {
                        window.open(cached.openUrl || cached.url, '_blank', 'noopener');
                        return;
                    }
                    const win = window.open('', '_blank');
                    btn.disabled = true;
                    btn.textContent = 'Uploading...';
                    try {
                        const res2 = await fetch('/api/upload', {
                            method: 'POST',
                            headers: { 'Content-Type': 'application/json' },
                            body: JSON.stringify({
                                file,
                                title: file.replace(/\.txt$/i, ''),
                                author: $('authorInput').value.trim() || 'StellaSoraHeadless',
                                unlisted: true,
                                hubUrl: HUB_URL,
                            }),
                        });
                        const data2 = await res2.json();
                        if (!res2.ok) throw new Error(data2.error || `HTTP ${res2.status}`);
                        state.historyUploads.set(file, data2);
                        const target = data2.openUrl || data2.url;
                        if (win) {
                            win.opener = null;
                            win.location.href = target;
                        } else {
                            window.open(target, '_blank', 'noopener');
                        }
                        btn.textContent = 'Open on MogHub';
                    } catch (err) {
                        if (win) try { win.close(); } catch {}
                        btn.textContent = 'Error';
                        alert(err.message || 'Upload failed.');
                        setTimeout(() => { btn.textContent = 'Open on MogHub'; }, 1200);
                    } finally {
                        btn.disabled = false;
                    }
                });
            });
        }
    } catch {}
}

async function loadReplay(file) {
    $('schematicStatus').textContent = 'Loading...';
    try {
        const res = await fetch(`/api/replay?file=${encodeURIComponent(file)}`);
        if (!res.ok) throw new Error(`HTTP ${res.status}`);
        const replay = await res.json();
        $('replaySelect').value = file;
        schematic.load(replay);
        $('schematicStatus').textContent = `${(replay.frames || []).length} frames`;
    } catch (err) {
        $('schematicStatus').textContent = err.message || 'Failed to load replay.';
    }
}

function formatNumber(n) {
    if (n >= 1e9) return `${(n / 1e9).toFixed(2)}B`;
    if (n >= 1e6) return `${(n / 1e6).toFixed(2)}M`;
    if (n >= 1e3) return `${(n / 1e3).toFixed(1)}K`;
    return String(Math.round(n));
}

function escapeHtml(s) {
    return String(s || '').replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');
}

async function boot() {
    try {
        const res = await fetch('/api/meta');
        state.meta = await res.json();
        if (!$('nebulaInput').value && state.meta.sampleNebula) {
            $('nebulaInput').value = state.meta.sampleNebula;
            await parseCommand();
        }
    } catch {}
}

boot();
