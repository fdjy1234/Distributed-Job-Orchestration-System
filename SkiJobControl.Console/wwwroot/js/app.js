'use strict';
// SkiJobControl operator console. Loaded as an external script so the page can run under a strict CSP
// (script-src 'self'); all user/node supplied values are HTML-escaped and actions use data attributes
// with a single delegated click handler instead of inline onclick handlers.
(() => {
    const nodesContainer = document.getElementById('nodes');
    const statusBadge = document.getElementById('connection-status');
    const nodes = {};
    const KEY_STORAGE = 'skijob.apiKey';

    const apiKeyInput = document.getElementById('apiKey');
    apiKeyInput.value = localStorage.getItem(KEY_STORAGE) || '';
    document.getElementById('saveKey').addEventListener('click', () => {
        localStorage.setItem(KEY_STORAGE, apiKeyInput.value);
        location.reload();
    });
    const apiKey = () => localStorage.getItem(KEY_STORAGE) || '';

    async function api(path, options = {}) {
        const headers = Object.assign({ 'Content-Type': 'application/json' }, options.headers || {});
        if (apiKey()) headers['X-Api-Key'] = apiKey();
        const res = await fetch(path, Object.assign({}, options, { headers }));
        if (res.status === 401) throw new Error('未授權：請輸入正確的 API Key');
        if (res.status === 403) throw new Error('權限不足：此 API Key 不能執行這項操作');
        if (res.status === 429) throw new Error('請求過於頻繁，請稍後再試');
        if (!res.ok) {
            const text = await res.text();
            try {
                const problem = JSON.parse(text);
                const details = problem.errors ? Object.values(problem.errors).flat().join('; ') : '';
                throw new Error(details || problem.detail || problem.title || res.statusText);
            } catch (e) {
                if (e instanceof SyntaxError) throw new Error(text || res.statusText);
                throw e;
            }
        }
        return res.status === 204 ? null : res.json();
    }

    const connection = new signalR.HubConnectionBuilder()
        .withUrl('/hubs/node', { accessTokenFactory: () => apiKey() })
        .withAutomaticReconnect()
        .build();

    connection.on('UpdateNodeStatus', (status) => {
        nodes[status.nodeId] = status;
        renderNodes();
    });
    connection.on('NodeDisconnected', (nodeId) => {
        delete nodes[nodeId];
        renderNodes();
    });
    connection.on('AppendSystemLog', (e) => appendLog(e.level, e.message, e.timestamp));
    connection.onreconnected(() => {
        appendLog('info', 'SignalR 已重新連線。');
        return connection.invoke('SubscribeToAll');
    });
    connection.onreconnecting(() => appendLog('warn', 'SignalR 連線中斷，重新連線中...'));

    // System event log. Rows are built with textContent: messages carry node/job ids reported by Hosts.
    const systemLog = document.getElementById('system-log');
    const MAX_LOGS = 300;
    function appendLog(level, message, timestamp) {
        level = ['info', 'warn', 'error'].includes(String(level).toLowerCase()) ? String(level).toLowerCase() : 'info';
        const time = document.createElement('span');
        time.className = 'log-time';
        time.textContent = `[${new Date(timestamp || Date.now()).toLocaleTimeString('zh-TW', { hour12: false })}]`;
        const lvl = document.createElement('span');
        lvl.className = 'log-level-' + level;
        lvl.textContent = `[${level.toUpperCase()}]`;
        const row = document.createElement('div');
        row.className = 'log-item';
        row.append(time, lvl, ' ' + String(message ?? ''));
        systemLog.prepend(row);
        while (systemLog.children.length > MAX_LOGS) systemLog.lastChild.remove();
    }

    async function command(path, body, confirmMsg) {
        if (confirmMsg && !confirm(confirmMsg)) return;
        try {
            const r = await api(path, { method: 'POST', body: body ? JSON.stringify(body) : undefined });
            if (r && r.outcome === 'Unconfirmed') alert('指令已送出，但節點尚未確認。請查看節點狀態與系統事件 Log。');
        } catch (err) {
            alert('指令失敗: ' + err.message);
        }
    }

    const nodePath = (id, action) => `/api/control/nodes/${encodeURIComponent(id)}/${action}`;

    const actions = {
        kill: (d) => command('/api/control/terminate',
            { nodeId: d.node, processId: Number(d.pid), jobId: d.job || null },
            `確定要終止進程 ${d.pid} (任務: ${d.job || '無'}) 嗎？`),
        pause: (d) => command(nodePath(d.node, 'pause')),
        resume: (d) => command(nodePath(d.node, 'resume')),
        drain: (d) => command(nodePath(d.node, 'drain'), null, `節點 ${d.node} 將完成現有任務後停止接收新任務，確定？`),
        scale: (d) => {
            const v = prompt('新的 Worker 池大小 (1-256)', d.size);
            if (v === null) return;
            const n = parseInt(v, 10);
            if (!Number.isInteger(n) || n < 1 || n > 256) return alert('請輸入 1-256 的整數');
            command(nodePath(d.node, 'scale'), { poolSize: n });
        }
    };

    // dataset values are read back as plain strings, so node/job ids never reach a JS or HTML parser.
    nodesContainer.addEventListener('click', (e) => {
        const btn = e.target.closest('button[data-action]');
        if (btn && actions[btn.dataset.action]) actions[btn.dataset.action](btn.dataset);
    });

    document.getElementById('enqueueBtn').addEventListener('click', async () => {
        const msg = document.getElementById('enqueueMsg');
        try {
            const job = await api('/api/jobs', { method: 'POST', body: JSON.stringify({
                jobType: document.getElementById('jobType').value,
                payload: document.getElementById('jobPayload').value,
                priority: parseInt(document.getElementById('jobPriority').value || '0', 10)
            })});
            msg.textContent = `已加入 ${job.jobId}`;
            refreshStats();
        } catch (err) {
            msg.textContent = '失敗: ' + err.message;
        }
    });

    document.getElementById('mockBtn').addEventListener('click', async (e) => {
        const btn = e.currentTarget;
        btn.disabled = true;
        try {
            const r = await api('/api/jobs/mock', { method: 'POST', body: JSON.stringify({
                count: parseInt(document.getElementById('mockCount').value || '10', 10),
                prefix: document.getElementById('mockPrefix').value
            })});
            appendLog('info', `已加入 ${r.queued} 筆 Job，前綴 ${r.prefix}`);
            refreshStats();
        } catch (err) {
            appendLog('error', '產生 Job 失敗: ' + err.message);
        } finally {
            btn.disabled = false;
        }
    });

    const esc = (s) => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
    const num = (v, d = 0) => Number.isFinite(Number(v)) ? Number(v) : d;
    const pct = (v) => Math.min(100, Math.max(0, num(v)));

    function statusClass(s) {
        s = (s || '').toLowerCase();
        return s.startsWith('running') ? 'status-running' : s === 'assigned' ? 'status-assigned' : s === 'exiting' ? 'status-exiting' : 'status-idle';
    }

    function elapsed(ms) {
        if (!ms) return '';
        const s = Math.max(0, Math.round((Date.now() - ms) / 1000));
        return s < 60 ? `${s}s` : `${Math.floor(s / 60)}m${s % 60}s`;
    }

    function renderNodes() {
        const list = Object.values(nodes).sort((a, b) => String(a.nodeId).localeCompare(String(b.nodeId)));
        document.getElementById('st-nodes').textContent = list.length;
        document.getElementById('st-active').textContent = list.reduce((n, x) => n + num(x.activeWorkers), 0);

        if (list.length === 0) {
            nodesContainer.innerHTML = '<div class="empty">目前沒有連線中的節點</div>';
            return;
        }

        nodesContainer.innerHTML = list.map(node => {
            const id = esc(node.nodeId);
            const poolSize = num(node.poolSize);
            const active = num(node.activeWorkers);
            const workersHtml = (node.workers || []).map(w => {
                const pid = num(w.processId);
                return `
                <div class="worker-item">
                    <div>
                        <span class="worker-id">PID: ${pid}</span>
                        <div class="worker-job">Job: ${esc(w.jobId) || 'N/A'} ${w.jobStartedAtUnixMs ? '· ' + elapsed(num(w.jobStartedAtUnixMs)) : ''}</div>
                    </div>
                    <div>
                        <span class="worker-status ${statusClass(w.status)}">${esc(w.status)}</span>
                        <button class="danger" data-action="kill" data-node="${id}" data-pid="${pid}" data-job="${esc(w.jobId)}">Kill</button>
                    </div>
                    ${w.jobId ? `<div class="progress"><div data-progress="${pct(w.progress)}"></div></div>` : ''}
                </div>`;
            }).join('');

            const flag = node.draining ? 'DRAINING' : node.paused ? 'PAUSED' : '';
            return `
                <div class="card ${node.draining ? 'draining' : node.paused ? 'paused' : ''}">
                    <div class="node-header">
                        <div>
                            <div class="node-id">${id}</div>
                            <div class="node-sub">${esc(node.hostName)} ${node.version ? 'v' + esc(node.version) : ''} ${flag ? '· <b>' + flag + '</b>' : ''}</div>
                        </div>
                        <div class="badge ${active > 0 ? 'badge-busy' : ''}">${active}/${poolSize} busy</div>
                    </div>
                    <div class="metrics">
                        <span>CPU: ${num(node.cpuUsage).toFixed(1)}%</span>
                        <span>RAM: ${num(node.ramUsageMb).toFixed(0)} MB</span>
                    </div>
                    <div class="node-actions">
                        ${node.paused || node.draining
                            ? `<button class="ok" data-action="resume" data-node="${id}">Resume</button>`
                            : `<button class="warn" data-action="pause" data-node="${id}">Pause</button>
                               <button class="danger" data-action="drain" data-node="${id}">Drain</button>`}
                        <button class="ghost" data-action="scale" data-node="${id}" data-size="${poolSize}">Scale (${poolSize})</button>
                    </div>
                    <div class="worker-list">${workersHtml || '<div class="node-sub">no workers</div>'}</div>
                </div>`;
        }).join('');

        // Inline style attributes are blocked by the CSP; set widths through the CSSOM instead.
        for (const bar of nodesContainer.querySelectorAll('[data-progress]')) bar.style.width = bar.dataset.progress + '%';
    }

    function setBadge(text, cls) {
        statusBadge.textContent = text;
        statusBadge.className = 'badge ' + cls;
    }

    async function refreshStats() {
        try {
            const s = await api('/api/jobs/stats');
            for (const k of ['pending', 'processing', 'succeeded', 'failed']) document.getElementById('st-' + k).textContent = num(s[k]);
        } catch (err) {
            console.warn('stats failed', err);
        }
    }

    // Viewer keys: hide the controls the server would refuse anyway.
    async function applyRole() {
        try {
            const me = await api('/api/auth/me');
            document.body.classList.toggle('read-only', !me.canOperate);
        } catch (err) {
            console.warn('role unknown', err);
        }
    }

    async function loadInitialNodes() {
        try {
            for (const n of await api('/api/control/nodes')) nodes[n.nodeId] = n;
            renderNodes();
        } catch (err) {
            setBadge(err.message, 'badge-error');
        }
    }

    connection.start()
        .then(async () => {
            setBadge('SignalR 已連線', '');
            appendLog('info', 'SignalR 連線成功。');
            await connection.invoke('SubscribeToAll');
        })
        .catch(err => {
            setBadge('連線失敗 (檢查 API Key)', 'badge-error');
            appendLog('error', 'SignalR 連線失敗: ' + (err.message || err));
            console.error(err);
        });

    renderNodes();
    applyRole();
    loadInitialNodes();
    refreshStats();
    setInterval(refreshStats, 5000);
    setInterval(renderNodes, 1000); // refresh elapsed timers
})();
