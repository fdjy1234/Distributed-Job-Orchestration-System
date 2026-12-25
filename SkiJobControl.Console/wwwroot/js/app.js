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
        if (res.status === 404) throw Object.assign(new Error('找不到這個項目，它可能已被刪除'), { status: 404 });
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
        // Never give up: when another Console takes over, the page must find it.
        .withAutomaticReconnect({
            nextRetryDelayInMilliseconds: (c) => {
                if (c.retryReason && /\b401\b/.test(c.retryReason.message)) setBadge('API Key 已失效，請重新輸入', 'badge-error');
                return Math.min(10000, 1000 * 2 ** c.previousRetryCount);
            }
        })
        .build();

    connection.on('UpdateNodeStatus', (status) => {
        nodes[status.nodeId] = status;
        scheduleRender(renderNodes);
    });
    connection.on('NodeDisconnected', (nodeId) => {
        delete nodes[nodeId];
        scheduleRender(renderNodes);
    });
    connection.on('AppendSystemLog', (e) => appendLog(e.level, e.message, e.timestamp));
    connection.onreconnected(() => {
        setBadge('SignalR 已連線', '');
        appendLog('info', 'SignalR 已重新連線。');
        applyRole(); // the key may have got another one
        // Whatever happened meanwhile was not pushed to this page.
        for (const id of Object.keys(nodes)) delete nodes[id];
        loadInitialNodes();
        loadEvents();
        return connection.invoke('SubscribeToAll');
    });
    connection.onreconnecting(() => {
        setBadge('SignalR 重新連線中...', 'badge-pending');
        appendLog('warn', 'SignalR 連線中斷，重新連線中...');
    });

    // Nodes report, and events arrive, far more often than anyone can read. Drawing everything each time would freeze the page,
    // so what changed is collected, and at least four times as long as drawing took is left for everything else.
    const changed = new Set();
    let renderTimer = null;
    let renderPause = 100;
    function scheduleRender(draw) {
        changed.add(draw);
        renderTimer ??= setTimeout(() => {
            const start = performance.now();
            for (const f of [...changed]) { changed.delete(f); f(); }
            // Measured up to the next frame: layout and painting can take longer than building the HTML.
            requestAnimationFrame(() => setTimeout(() => {
                renderPause = Math.min(5000, Math.max(100, 4 * (performance.now() - start)));
                renderTimer = null;
                if (changed.size > 0) scheduleRender([...changed][0]);
            }));
        }, renderPause);
    }

    // System event log. Rows are built with textContent: messages carry node/job ids reported by Hosts.
    const systemLog = document.getElementById('system-log');
    const MAX_LOGS = 300;
    let logs = []; // newest first
    let consoleVersion = null;
    let newLogs = []; // not shown yet
    const logTime = new Intl.DateTimeFormat('zh-TW', { hour12: false, timeStyle: 'medium' }); // creating one per row is slow
    const logDateTime = new Intl.DateTimeFormat('zh-TW', { hour12: false, dateStyle: 'short', timeStyle: 'medium' });
    const logEntry = (level, message, timestamp) => ({
        level: ['info', 'warn', 'error'].includes(String(level).toLowerCase()) ? String(level).toLowerCase() : 'info',
        message: String(message ?? ''),
        time: new Date(timestamp || Date.now()).getTime()
    });
    const appendLog = (level, message, timestamp) => addLogs([logEntry(level, message, timestamp)]);

    function addLogs(entries) {
        newLogs = newLogs.concat(entries).slice(-2 * MAX_LOGS); // a hidden page does not draw
        scheduleRender(renderLogs);
    }

    function renderLogs() {
        // An event can arrive twice: pushed, and read from the store.
        const known = new Set(logs.map(l => l.time + l.message));
        logs = logs.concat(newLogs.filter(l => !known.has(l.time + l.message) && known.add(l.time + l.message))).sort((a, b) => b.time - a.time).slice(0, MAX_LOGS);
        newLogs = [];
        const today = new Date().toDateString();
        systemLog.replaceChildren(...logs.map(l => {
            const at = new Date(l.time);
            const time = document.createElement('span');
            time.className = 'log-time';
            time.textContent = `[${at.toDateString() === today ? logTime.format(at) : logDateTime.format(at)}]`;
            const lvl = document.createElement('span');
            lvl.className = 'log-level-' + l.level;
            lvl.textContent = `[${l.level.toUpperCase()}]`;
            const row = document.createElement('div');
            row.className = 'log-item';
            row.append(time, lvl, ' ' + l.message);
            return row;
        }));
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

    // Shows new content only when it differs, so that a periodic refresh does not take the focus or a text selection away.
    function render(target, html) {
        if (target.dataset.html === html) return;
        const focused = target.contains(document.activeElement) ? document.activeElement.dataset : null;
        target.innerHTML = html;
        target.dataset.html = html;
        if (focused) {
            [...target.querySelectorAll('button')]
                .find(b => b.dataset.action === focused.action && b.dataset.toggle === focused.toggle && b.dataset.id === focused.id)?.focus();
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

    const jobPath = (id, action) => `/api/jobs/${encodeURIComponent(id)}${action ? '/' + action : ''}`;
    const schedulePath = (id, action) => `/api/schedules/${encodeURIComponent(id)}${action ? '/' + action : ''}`;

    // --- Jobs ---
    const jobsBody = document.getElementById('jobs');
    const jobsNote = document.getElementById('jobsNote');
    const jobFilter = document.getElementById('jobFilter');
    const JOBS_SHOWN = 50;
    let searchedId = '';  // show only this job
    let openJobId = null; // its details are shown
    let jobsRequest = 0;

    const STATUS = { Pending: '等待中', Processing: '執行中', Succeeded: '成功', Failed: '失敗' };
    const OUTCOME = { Succeeded: '成功', Failed: '失敗', Terminated: '被終止', Released: '交還佇列', LeaseExpired: '租約逾期' };
    const when = (t) => t ? new Date(t).toLocaleString('zh-TW', { hour12: false }) : '';

    function jobNote(j) {
        if (j.status === 'Pending' && j.waitingFor.length) return '等待 ' + j.waitingFor.join(', ');
        if (j.status === 'Pending' && j.scheduledAtUtc && new Date(j.scheduledAtUtc) > new Date()) {
            return `${when(j.scheduledAtUtc)} 後執行${j.lastError ? '；上次錯誤: ' + j.lastError : ''}`;
        }
        return (j.status === 'Processing' ? j.workerId : j.lastError) || '';
    }

    function jobDetail(j) {
        const facts = [
            ['Payload', j.payload], ['優先權', j.priority], ['逾時', j.timeoutSeconds ? j.timeoutSeconds + ' 秒' : 'Host 設定'],
            ['等待', j.waitingFor.join(', ')], ['錯誤', j.lastError]
        ].filter(([, v]) => v !== null && v !== undefined && v !== '');
        const runs = (j.executions || []).slice().reverse().map(e => `
            <tr><td>${esc(when(e.startedUtc))}</td><td>${esc(when(e.finishedUtc))}</td><td>${esc(e.workerId)}</td>
                <td>${e.outcome ? esc(OUTCOME[e.outcome] || e.outcome) : '執行中'}</td><td class="wrap">${esc(e.error)}</td></tr>`).join('');
        return `
            <dl>${facts.map(([k, v]) => `<dt>${k}</dt><dd>${esc(v)}</dd>`).join('')}</dl>
            ${runs ? `<table><thead><tr><th>開始</th><th>結束</th><th>節點</th><th>結果</th><th>錯誤</th></tr></thead><tbody>${runs}</tbody></table>`
                   : '<div class="node-sub">尚未執行過</div>'}`;
    }

    async function refreshJobs() {
        const request = ++jobsRequest;
        try {
            const query = new URLSearchParams({ take: JOBS_SHOWN, includePayload: false });
            if (jobFilter.value) query.set('status', jobFilter.value);
            const optional = (p) => p.catch(err => { if (err.status === 404) return null; throw err; });
            const detailId = searchedId || openJobId;
            const [list, detail] = await Promise.all([
                searchedId ? null : api('/api/jobs?' + query),
                detailId ? optional(api(jobPath(detailId))) : null
            ]);
            if (request !== jobsRequest) return; // the filter or search has changed since
            const shown = list || (detail ? [detail] : []);
            render(jobsBody, shown.map(j => {
                const id = esc(j.jobId);
                const open = detail && detail.jobId === j.jobId;
                return `
                <tr>
                    <td><button class="link" data-toggle="job" data-id="${id}" aria-expanded="${!!open}">${id}</button></td>
                    <td>${esc(j.jobType)}</td>
                    <td><span class="worker-status job-${esc(j.status).toLowerCase()}">${esc(STATUS[j.status] || j.status)}</span></td>
                    <td>${num(j.retryCount)}/${num(j.maxRetries)}</td>
                    <td>${esc(when(j.updateTimeUtc))}</td>
                    <td class="wrap"><div class="clip">${esc(jobNote(j))}</div></td>
                    <td class="row-actions">
                        ${j.status === 'Failed' ? `<button class="ok" data-action="retryJob" data-id="${id}" aria-label="重試 ${id}">重試</button>` : ''}
                        ${j.status === 'Pending' ? `<button class="danger" data-action="cancelJob" data-id="${id}" aria-label="取消 ${id}">取消</button>` : ''}
                    </td>
                </tr>
                ${open ? `<tr class="detail"><td colspan="7">${jobDetail(detail)}</td></tr>` : ''}`;
            }).join('') || `<tr><td colspan="7" class="empty">${searchedId ? '找不到這個 JobId' : jobFilter.value ? '沒有這個狀態的任務' : '還沒有任務'}</td></tr>`);
            jobsNote.textContent = list && list.length === JOBS_SHOWN ? `只顯示最近更新的 ${JOBS_SHOWN} 筆` : '';
        } catch (err) {
            if (request === jobsRequest) jobsNote.textContent = '無法更新任務列表: ' + err.message;
        }
    }

    async function jobCommand(id, action, confirmMsg) {
        await command(jobPath(id, action), null, confirmMsg);
        refreshJobs();
        refreshStats();
    }
    actions.retryJob = (d) => jobCommand(d.id, 'retry');
    actions.cancelJob = (d) => jobCommand(d.id, 'cancel', `確定要取消任務 ${d.id} 嗎？之後可以用「重試」重新排入。`);

    jobsBody.addEventListener('click', (e) => {
        const toggle = e.target.closest('button[data-toggle]');
        if (!toggle || searchedId) return;
        openJobId = openJobId === toggle.dataset.id ? null : toggle.dataset.id;
        refreshJobs();
    });
    jobFilter.addEventListener('change', () => { setSearch(''); });
    document.getElementById('jobSearch').addEventListener('submit', (e) => {
        e.preventDefault();
        setSearch(document.getElementById('jobSearchId').value.trim());
    });
    document.getElementById('jobSearchClear').addEventListener('click', () => setSearch(''));
    function setSearch(id) {
        searchedId = id;
        document.getElementById('jobSearchId').value = id;
        document.getElementById('jobSearchClear').hidden = !id;
        refreshJobs();
    }

    // --- Schedules ---
    const schedulesBody = document.getElementById('schedules');
    const scheduleForm = document.getElementById('scheduleForm');
    const scheduleMsg = document.getElementById('scheduleMsg');
    let schedules = [];
    let editedScheduleId = null;
    scheduleForm.elements.timeZone.value = Intl.DateTimeFormat().resolvedOptions().timeZone || 'UTC';

    async function refreshSchedules() {
        try {
            schedules = await api('/api/schedules');
        } catch (err) {
            console.warn('schedules failed', err);
            return;
        }
        render(schedulesBody, schedules.map(s => {
            const id = esc(s.scheduleId);
            const button = (action, cls, text) => `<button class="${cls}" data-action="${action}" data-id="${id}" aria-label="${text} ${id}">${text}</button>`;
            return `
            <tr>
                <td class="wrap">${id}</td><td><code>${esc(s.cron)}</code></td><td>${esc(s.timeZone)}</td><td>${esc(s.jobType)}</td>
                <td>${s.enabled ? esc(when(s.nextRunUtc)) : '已停用'}</td><td class="wrap">${esc(s.lastJobId)}</td>
                <td class="row-actions">
                    ${button('runSchedule', '', '立即執行')} ${button('editSchedule', 'ghost', '修改')}
                    ${button('toggleSchedule', s.enabled ? 'warn' : 'ok', s.enabled ? '停用' : '啟用')} ${button('deleteSchedule', 'danger', '刪除')}
                </td>
            </tr>`;
        }).join('') || '<tr><td colspan="7" class="empty">還沒有週期排程</td></tr>');
    }

    async function scheduleCommand(id, method, body) {
        try {
            await api(schedulePath(id), { method, body: body && JSON.stringify(body) });
        } catch (err) {
            alert('指令失敗: ' + err.message);
        }
        refreshSchedules();
    }
    const findSchedule = (id) => schedules.find(s => s.scheduleId === id);
    actions.runSchedule = async (d) => {
        await command(schedulePath(d.id, 'run'));
        refreshJobs();
        refreshStats();
    };
    actions.toggleSchedule = (d) => scheduleCommand(d.id, 'PUT', { ...findSchedule(d.id), enabled: !findSchedule(d.id).enabled });
    actions.deleteSchedule = (d) => {
        if (confirm(`確定要刪除排程 ${d.id} 嗎？已經排入的任務會保留。`)) scheduleCommand(d.id, 'DELETE');
    };
    actions.editSchedule = (d) => {
        const s = findSchedule(d.id);
        editedScheduleId = d.id;
        for (const field of scheduleForm.elements) {
            if (field.name === 'enabled') field.checked = s.enabled;
            else if (field.name) field.value = s[field.name] ?? '';
        }
        document.getElementById('scheduleEditor').open = true;
        scheduleForm.elements.cron.focus();
    };
    scheduleForm.addEventListener('submit', async (e) => {
        e.preventDefault();
        const f = scheduleForm.elements;
        const id = f.scheduleId.value.trim();
        const integer = (field) => field.value === '' ? undefined : parseInt(field.value, 10);
        try {
            await refreshSchedules();
            if (id !== editedScheduleId && findSchedule(id) && !confirm(`排程 ${id} 已經存在，要取代它嗎？`)) return;
            const saved = await api(schedulePath(id), { method: 'PUT', body: JSON.stringify({
                cron: f.cron.value, timeZone: f.timeZone.value, jobType: f.jobType.value, payload: f.payload.value,
                priority: integer(f.priority), maxRetries: integer(f.maxRetries), timeoutSeconds: integer(f.timeoutSeconds), enabled: f.enabled.checked
            })});
            editedScheduleId = id;
            scheduleMsg.textContent = saved.enabled ? `已儲存 ${id}，下次執行 ${when(saved.nextRunUtc)}` : `已儲存 ${id}（停用中）`;
            refreshSchedules();
        } catch (err) {
            scheduleMsg.textContent = '無法儲存: ' + err.message;
        }
    });

    // dataset values are read back as plain strings, so node/job ids never reach a JS or HTML parser.
    for (const container of [nodesContainer, jobsBody, schedulesBody]) container.addEventListener('click', (e) => {
        const btn = e.target.closest('button[data-action]');
        if (btn && actions[btn.dataset.action]) actions[btn.dataset.action](btn.dataset);
    });

    document.getElementById('enqueueBtn').addEventListener('click', async () => {
        const msg = document.getElementById('enqueueMsg');
        try {
            const timeout = document.getElementById('jobTimeout').value;
            const scheduledAt = document.getElementById('jobScheduledAt').value; // local time
            const job = await api('/api/jobs', { method: 'POST', body: JSON.stringify({
                jobType: document.getElementById('jobType').value,
                payload: document.getElementById('jobPayload').value,
                priority: parseInt(document.getElementById('jobPriority').value || '0', 10),
                timeoutSeconds: timeout ? parseInt(timeout, 10) : undefined,
                scheduledAtUtc: scheduledAt ? new Date(scheduledAt).toISOString() : undefined,
                dependsOn: document.getElementById('jobDependsOn').value.split(',').map(id => id.trim()).filter(Boolean)
            })});
            msg.textContent = `已加入 ${job.jobId}`;
            refreshJobs();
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
            refreshJobs();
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

            const otherVersion = consoleVersion && node.version && node.version !== consoleVersion;
            const flag = node.draining ? 'DRAINING' : node.paused ? 'PAUSED' : '';
            return `
                <div class="card ${node.draining ? 'draining' : node.paused ? 'paused' : ''}">
                    <div class="node-header">
                        <div>
                            <div class="node-id">${id}</div>
                            <div class="node-sub">${esc(node.hostName)} ${node.version ? 'v' + esc(node.version) : ''} ${otherVersion ? '· <b>版本與 Console 不同</b>' : ''} ${flag ? '· <b>' + flag + '</b>' : ''}</div>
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
            consoleVersion = me.version;
            document.getElementById('version').textContent = 'v' + me.version;
            renderNodes();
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

    // Events from before this page was opened, or while it was disconnected.
    async function loadEvents() {
        try {
            addLogs((await api('/api/events?take=' + MAX_LOGS)).map(e => logEntry(e.level, e.message, e.timestampUtc)));
        } catch (err) {
            console.warn('events failed', err);
        }
    }

    // Several pages may share the rate limit of one address; those in the background do not need fresh data.
    const whileVisible = (refresh) => () => { if (!document.hidden) refresh(); };

    renderNodes();
    applyRole();
    loadInitialNodes();
    loadEvents();
    refreshStats();
    refreshJobs();
    refreshSchedules();
    setInterval(whileVisible(refreshStats), 5000);
    setInterval(whileVisible(refreshJobs), 5000);
    setInterval(whileVisible(refreshSchedules), 30000);
    document.addEventListener('visibilitychange', whileVisible(() => { refreshStats(); refreshJobs(); refreshSchedules(); }));
    setInterval(() => scheduleRender(renderNodes), 1000); // refresh elapsed timers
})();
