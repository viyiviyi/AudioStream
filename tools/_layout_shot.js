// 开发用：对新版管理网页做整页/首屏截图，并报告可见元素字号与横向溢出。
// 用法：node tools\_layout_shot.js http://127.0.0.1:9234 <输出前缀>
const fs = require('fs');
const path = require('path');
const CDP = process.argv[2] || 'http://127.0.0.1:9234';
const OUT = process.argv[3] || path.join(__dirname, '_layout');

function connect(url) {
    return new Promise((resolve, reject) => {
        const ws = new WebSocket(url);
        let id = 0;
        const pending = new Map();
        ws.addEventListener('open', () => resolve({
            send(method, params) {
                const mid = ++id;
                ws.send(JSON.stringify({ id: mid, method, params: params || {} }));
                return new Promise((res, rej) => pending.set(mid, { res, rej }));
            },
            close() { ws.close(); }
        }));
        ws.addEventListener('error', () => reject(new Error('WebSocket 连接失败')));
        ws.addEventListener('message', ev => {
            const msg = JSON.parse(ev.data);
            if (msg.id && pending.has(msg.id)) {
                const p = pending.get(msg.id);
                pending.delete(msg.id);
                if (msg.error) p.rej(new Error(JSON.stringify(msg.error)));
                else p.res(msg.result);
            }
        });
    });
}
const sleep = ms => new Promise(r => setTimeout(r, ms));

(async () => {
    const list = await (await fetch(CDP + '/json/list')).json();
    const page = list.find(t => t.type === 'page' && /index\.html/.test(t.url || '')) || list.find(t => t.type === 'page');
    if (!page) throw new Error('找不到页面');
    const client = await connect(page.webSocketDebuggerUrl);
    await client.send('Page.enable');
    await client.send('Runtime.enable');
    await sleep(2500);
    const evalJs = async expr => {
        const r = await client.send('Runtime.evaluate', { expression: expr, returnByValue: true, awaitPromise: true });
        if (r.exceptionDetails) throw new Error(JSON.stringify(r.exceptionDetails));
        return r.result.value;
    };
    const info = await evalJs(`(() => {
        const de = document.documentElement;
        const vis = [...document.querySelectorAll('body *')].filter(el => {
            const r = el.getBoundingClientRect();
            const s = getComputedStyle(el);
            return r.width > 0 && r.height > 0 && s.visibility !== 'hidden' && s.display !== 'none' && el.children.length === 0 && (el.textContent || '').trim();
        });
        const sizes = [...new Set(vis.map(el => getComputedStyle(el).fontSize))];
        const bad = vis.filter(el => { const s = parseFloat(getComputedStyle(el).fontSize); return s < 14 || Math.abs(s % 2) > 0.01; }).map(el => el.tagName + ':' + getComputedStyle(el).fontSize + ':' + (el.textContent || '').trim().slice(0, 20));
        const inputs = [...document.querySelectorAll('input,select,button')].filter(el => el.offsetParent !== null).map(el => {
            const s = getComputedStyle(el); const r = el.getBoundingClientRect();
            return { tag: el.tagName, type: el.type, id: el.id, h: Math.round(r.height), fs: s.fontSize, bg: s.backgroundColor, border: s.borderColor, radius: s.borderRadius };
        });
        return { title: document.title, scrollWidth: de.scrollWidth, clientWidth: de.clientWidth, scrollHeight: de.scrollHeight, sizes: sizes.sort(), bad, inputs };
    })()`);
    console.log(JSON.stringify(info, null, 2));
    const metrics = await client.send('Page.getLayoutMetrics');
    const fullH = Math.ceil(metrics.cssContentSize.height);
    for (const [name, clipW, clipH] of [['fold', 1366, 1000], ['full', 1366, fullH]]) {
        const res = await client.send('Page.captureScreenshot', {
            format: 'png', captureBeyondViewport: name === 'full',
            clip: { x: 0, y: 0, width: clipW, height: clipH, scale: 1 }
        });
        const file = OUT + '_' + name + '.png';
        fs.writeFileSync(file, Buffer.from(res.data, 'base64'));
        console.log('saved ' + file + ' ' + clipW + 'x' + clipH + ' (' + fs.statSync(file).size + ' bytes)');
    }
    // 窄屏只做版面溢出检查，不落截图。
    for (const width of [1100, 900, 768, 640, 480]) {
        await client.send('Emulation.setDeviceMetricsOverride', { width, height: 900, deviceScaleFactor: 1, mobile: false });
        await sleep(300);
        const m = await evalJs(`(() => { const de = document.documentElement; return { width: innerWidth, scrollWidth: de.scrollWidth, clientWidth: de.clientWidth }; })()`);
        console.log('responsive ' + width + ' -> ' + JSON.stringify(m));
    }
    await client.send('Emulation.clearDeviceMetricsOverride');
    await sleep(300);
    // 编辑面板展开态：滚动到面板位置再截当前视口，核对表单对齐与控件样式。
    const opened = await evalJs(`(() => {
        const btn = document.querySelector('.player-row .edit-btn');
        if (!btn) return false;
        btn.click();
        return true;
    })()`);
    if (opened) {
        await sleep(1200);
        await evalJs(`(() => { const p = document.getElementById('edit-panel'); if (p) p.scrollIntoView({ block: 'start' }); return !!p; })()`);
        await sleep(700);
        const res = await client.send('Page.captureScreenshot', { format: 'png', captureBeyondViewport: false });
        const file = OUT + '_edit.png';
        fs.writeFileSync(file, Buffer.from(res.data, 'base64'));
        console.log('saved ' + file + ' (' + fs.statSync(file).size + ' bytes)');
    }
    client.close();
    process.exit(0);
})().catch(e => { console.error(e); process.exit(1); });
