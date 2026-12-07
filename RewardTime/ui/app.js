const byId = id => document.getElementById(id);
const text = (id, value) => { byId(id).textContent = value; };
const sourceNames = {anki: 'Anki 答题日志', macrodroid: 'MacroDroid 计时日志', todoist: 'Todoist 完成记录', aict: 'Windows 前台活动'};
const trustNames = {review_log: '有答题记录', configured_timer: '由现有宏计时', declared: '自报完成', device_observed: '设备观测'};
const auditNames = {earned: '获得', redeemed: '兑换', expired: '过期', task_planned: '预设任务', daily_cap: '达到当日奖励上限'};
const details = {first_10m: '首次累计专注 10 分钟', focus_25m: '累计专注满 25 分钟', manually_verified: '手动核验任务', windows: 'Windows', curbox: 'Curbox'};
const formatTime = ms => new Date(ms).toLocaleString('zh-CN', {timeZone: 'Asia/Shanghai', hour12: false});

async function api(path, body) {
    const options = body ? {method: 'POST', headers: {'Content-Type': 'application/json', 'X-Reward-Time': 'local'}, body: JSON.stringify(body)} : {};
    const response = await fetch(path, options);
    const result = await response.json();
    if (!response.ok) throw new Error(result.error);
    return result;
}

function renderList(id, items, render) {
    byId(id).replaceChildren(...items.map(item => {
        const row = document.createElement('li');
        render(row, item);
        return row;
    }));
}

async function refresh() {
    const state = await api('/v1/account');
    text('balance', state.balance);
    text('earned', `${state.earned_today} / ${state.cap} 分钟`);
    text('focus', `${Math.floor(state.focus_seconds / 60)} 分 ${state.focus_seconds % 60} 秒`);
    const pending = state.active.find(item => item.target === 'windows');
    const active = state.windows.active;
    const redeem = byId('redeem');
    redeem.querySelector('button').disabled = !!pending || !state.windows.eligible || state.balance < 10;
    redeem.elements.minutes.readOnly = state.balance <= 60;
    if (state.balance <= 60) redeem.elements.minutes.value = 10;
    redeem.elements.minutes.max = Math.max(10, state.balance);
    text('availability', pending ? `${active ? '奖励租约已被专注计划识别' : '等待专注计划识别租约'} · 至 ${formatTime(pending.until)}` :
        state.windows.eligible ? '额度封锁可兑换。其余规则仍独立生效。' : '当前没有可兑换的 Windows 额度封锁');
    const sources = state.sources.map(source => `${sourceNames[source.source]} · ${trustNames[source.trust]} · 今日 ${source.count} 条`);
    for (const [source, status] of Object.entries(state.sync)) sources.push(`${source} · ${status}`);
    renderList('sources', sources, (row, source) => { row.textContent = source; });
    renderList('audit', state.audit, (row, item) => {
        row.textContent = `${formatTime(item.at)} · ${auditNames[item.kind]} ${item.minutes} 分钟 ${details[item.detail] || ''}`;
    });
    renderList('tasks', state.tasks, (row, item) => {
        const status = item.verified ? '已核验' : ({completed: '待核验', reopened: '已重新打开'}[item.kind] || '待完成');
        row.textContent = `任务 ${item.id.slice(0, 8)} · ${item.minutes} 分钟 · ${status} `;
        if (item.kind === 'completed' && !item.verified) {
            const button = document.createElement('button');
            button.textContent = '确认实际完成';
            button.onclick = async () => {
                if (!confirm('确认已根据实际成果核验该任务？')) return;
                await run(async () => api('/v1/tasks/verify', {event: item.event_id}));
            };
            row.append(button);
        }
    });
}

async function run(action) {
    try {
        const result = await action();
        text('message', result?.inserted !== undefined ? `导入 ${result.inserted} 条，获得 ${result.earned} 分钟` : '操作已记录');
        await refresh();
    } catch (error) {
        text('message', error.message);
    }
}

function form(id, action) {
    byId(id).onsubmit = async event => {
        event.preventDefault();
        const button = event.submitter;
        button.disabled = true;
        await run(() => action(Object.fromEntries(new FormData(event.currentTarget))));
        button.disabled = false;
        await refresh().catch(error => text('message', error.message));
    };
}

form('redeem', data => api('/v1/windows/redeem', {request: crypto.randomUUID(), minutes: Number(data.minutes)}));
form('macro', data => api('/v1/macro/import', data));
form('task', data => api('/v1/tasks/plan', {task: data.task, minutes: Number(data.minutes)}));
byId('refresh').onclick = () => refresh().catch(error => text('message', error.message));
refresh().catch(error => text('message', error.message));
setInterval(() => refresh().catch(error => text('message', error.message)), 15_000);
