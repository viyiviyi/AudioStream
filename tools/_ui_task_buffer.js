// 网页「每条接收任务独立设置缓冲」的真实点击自检（开发用）。
// 前置：被测实例已启动，players.json 里预置一条带独立缓冲 80ms 的网络任务和一条跟随默认的本机任务；
// Chrome 无头实例已打开页面并暴露 CDP。用法：node tools\_ui_task_buffer.js http://127.0.0.1:9234
const CDP = process.argv[2] || 'http://127.0.0.1:9234';
async function findPage() {
    const list = await (await fetch(CDP + '/json/list')).json();
    const page = list.find(t => t.type === 'page' && /index\.html|12570/.test(t.url || '')) || list.find(t => t.type === 'page');
    if (!page) throw new Error('找不到可用的页面 target');
    return page;
}
function connect(url) {
    return new Promise((resolve, reject) => {
        const ws = new WebSocket(url);
        let id = 0; const pending = new Map(); const events = [];
        ws.addEventListener('open', () => resolve({
            send(method, params) { const mid = ++id; ws.send(JSON.stringify({ id: mid, method, params: params || {} })); return new Promise((res, rej) => pending.set(mid, { res, rej })); },
            events, close() { ws.close(); }
        }));
        ws.addEventListener('error', () => reject(new Error('WebSocket 连接失败')));
        ws.addEventListener('message', ev => {
            const msg = JSON.parse(ev.data);
            if (msg.id && pending.has(msg.id)) { const p = pending.get(msg.id); pending.delete(msg.id); if (msg.error) p.rej(new Error(JSON.stringify(msg.error))); else p.res(msg.result); }
            else if (msg.method) events.push(msg);
        });
    });
}
const PAGE_SCRIPT = `(async () => {
  const steps = [];
  const sleep = ms => new Promise(r => setTimeout(r, ms));
  const $ = id => document.getElementById(id);
  const add = (name, pass, extra) => steps.push({ name, pass: !!pass, extra: extra === undefined ? '' : String(extra) });
  const waitFor = async (fn, ms) => { const until = Date.now() + ms; while (Date.now() < until) { if (await fn()) return true; await sleep(150); } return false; };
  const api = async (path, opts) => (await fetch('http://127.0.0.1:12570/api' + path, opts)).json();
  const getPlayers = async () => (await api('/players')).Result || [];
  const lastToast = () => { const list = document.querySelectorAll('.toast'); return list.length ? list[list.length - 1].textContent : ''; };
  const clearToasts = () => document.querySelectorAll('.toast').forEach(t => t.remove());
  const setInput = (el, value) => { el.value = value; el.dispatchEvent(new Event('input', { bubbles: true })); el.dispatchEvent(new Event('change', { bubbles: true })); };

  await waitFor(() => $('info-machineid') && $('info-machineid').textContent !== '—', 15000);
  await waitFor(() => document.querySelectorAll('.player-row').length >= 2, 8000);
  const buf = (await api('/buffer')).Result;
  add('新建接收有网络缓冲输入框', !!$('new-buffer'));
  add('新建缓冲输入框提示跟随全局默认值', $('new-buffer') && $('new-buffer').placeholder.indexOf(buf.NetworkBufferMs + 'ms') >= 0, $('new-buffer') && $('new-buffer').placeholder);
  add('新建缓冲输入框范围来自全局设置', $('new-buffer').min === String(buf.MinMs) && $('new-buffer').max === String(buf.MaxMs), $('new-buffer').min + '~' + $('new-buffer').max);

  const rows = Array.from(document.querySelectorAll('.player-row'));
  add('网络任务行显示独立缓冲', rows.some(r => /缓冲 80ms（独立）/.test(r.textContent)), rows.map(r => r.textContent.replace(/\\s+/g, ' ').slice(0, 120)).join(' || '));
  add('本机任务行显示跟随本机默认', rows.some(r => /本机缓冲跟随默认（/.test(r.textContent)), '');

  // 编辑那条 80ms 的网络任务
  const netRow = rows.find(r => /缓冲 80ms（独立）/.test(r.textContent));
  netRow.querySelector('.edit-btn').click();
  await waitFor(() => !$('edit-panel').classList.contains('hidden'), 3000);
  add('编辑面板有网络缓冲输入框且回显 80', !!$('edit-buffer') && $('edit-buffer').value === '80', $('edit-buffer') && $('edit-buffer').value);
  setInput($('edit-buffer'), '66');
  $('edit-save-btn').click();
  let ok = await waitFor(async () => { const ps = await getPlayers(); return ps.some(p => p.NetworkBufferMs === 66); }, 6000);
  add('编辑改成 66ms 并保存后接口生效', ok, 'toast=' + lastToast());
  await waitFor(() => $('edit-panel').classList.contains('hidden'), 3000);
  ok = await waitFor(() => document.querySelectorAll('.player-row').length && Array.from(document.querySelectorAll('.player-row')).some(r => /缓冲 66ms（独立）/.test(r.textContent)), 4000);
  add('任务行刷新为 66ms（独立）', ok, '');

  // 非法值：界面上直接拦截，不发保存请求
  clearToasts();
  document.querySelector('.player-row .edit-btn').click();
  await waitFor(() => !$('edit-panel').classList.contains('hidden'), 3000);
  setInput($('edit-buffer'), '999');
  $('edit-save-btn').click();
  ok = await waitFor(() => /网络缓冲必须是/.test(lastToast()), 2500);
  add('编辑填 999 时页面给出范围错误提示', ok, lastToast());
  ok = (await getPlayers()).some(p => p.NetworkBufferMs === 66);
  add('被拦截的非法编辑没有改动原值', ok, '');

  // 清空 = 跟随全局默认
  clearToasts();
  setInput($('edit-buffer'), '');
  $('edit-save-btn').click();
  ok = await waitFor(async () => { const ps = await getPlayers(); const p = ps.find(x => x.ID === netRow.dataset.playerId); return p && p.NetworkBufferMs === null; }, 6000);
  add('清空缓冲并保存后接口返回跟随默认', ok, 'toast=' + lastToast());
  await waitFor(() => $('edit-panel').classList.contains('hidden'), 3000);
  ok = await waitFor(() => Array.from(document.querySelectorAll('.player-row')).some(r => /缓冲跟随默认（/.test(r.textContent)), 4000);
  add('任务行刷新为跟随默认', ok, '');

  // 新建接收：选默认输入源 + 默认输出目标，来源填不可达地址避免真的出声
  clearToasts();
  setInput($('new-ip'), '10.0.0.9');
  $('new-remote-device').value = 'default-input';
  const targetBox = $('new-local-devices').querySelector('input[type=checkbox]');
  targetBox.click();
  setInput($('new-buffer'), '-1');
  $('add-player-btn').click();
  ok = await waitFor(() => /网络缓冲必须是/.test(lastToast()), 2500);
  add('新建填 -1 时页面给出范围错误提示', ok, lastToast());
  clearToasts();
  setInput($('new-buffer'), '48');
  $('add-player-btn').click();
  ok = await waitFor(async () => { const ps = await getPlayers(); return ps.some(p => p.IP === '10.0.0.9' && p.NetworkBufferMs === 48); }, 8000);
  add('新建接收填 48ms 后创建成功且接口返回 48', ok, 'toast=' + lastToast());
  await waitFor(() => $('new-buffer').value === '' || $('player-list').textContent.indexOf('缓冲 48ms（独立）') >= 0, 5000);
  add('创建成功后新建缓冲输入框已清空', $('new-buffer').value === '', 'value=[' + $('new-buffer').value + ']');
  add('新任务行显示 48ms（独立）', await waitFor(() => Array.from(document.querySelectorAll('.player-row')).some(r => /缓冲 48ms（独立）/.test(r.textContent)), 5000), '');
  add('页面无未捕获异常', !window.__uiCheckError, window.__uiCheckError || '');
  return steps;
})()`;
async function main() {
    const page = await findPage();
    const client = await connect(page.webSocketDebuggerUrl);
    await client.send('Runtime.enable'); await client.send('Page.enable');
    await client.send('Runtime.evaluate', { expression: `window.__uiCheckError=''; window.addEventListener('error', e => { window.__uiCheckError = String(e.message); }); window.addEventListener('unhandledrejection', e => { window.__uiCheckError = String(e.reason); });` });
    const res = await client.send('Runtime.evaluate', { expression: PAGE_SCRIPT, awaitPromise: true, returnByValue: true });
    if (res.exceptionDetails) { console.error('页面脚本抛异常：', JSON.stringify(res.exceptionDetails, null, 2)); process.exit(2); }
    const steps = res.result.value || []; let failed = 0;
    steps.forEach(s => { if (!s.pass) failed++; console.log((s.pass ? '通过' : '失败') + ' | ' + s.name + (s.extra ? ' | ' + s.extra : '')); });
    const consoleErrors = client.events.filter(e => e.method === 'Runtime.consoleAPICalled' && e.params.type === 'error').map(e => (e.params.args || []).map(a => a.value || a.description || '').join(' '));
    const exceptions = client.events.filter(e => e.method === 'Runtime.exceptionThrown').map(e => (e.params.exceptionDetails && e.params.exceptionDetails.text) || '');
    if (consoleErrors.length || exceptions.length) { console.log('--- 浏览器控制台报错 ---'); consoleErrors.concat(exceptions).forEach(t => console.log('  ' + t)); failed += consoleErrors.length + exceptions.length; }
    else console.log('浏览器控制台：没有报错');
    console.log('合计 ' + steps.length + ' 项，失败 ' + failed + ' 项');
    client.close(); process.exit(failed ? 1 : 0);
}
main().catch(e => { console.error('自检脚本自身出错：', e); process.exit(2); });
