// Run with node and jsdom against patched channel_analysis.js and network.js.
'use strict';
const assert = require('node:assert/strict');
const fs = require('node:fs');
const { JSDOM } = require('jsdom');
const { document } = new JSDOM().window;
function E(tag, attrs = {}, children = []) {
    if (typeof attrs === 'string') [children, attrs] = [attrs, {}];
    const el = document.createElement(tag);
    for (const [name, value] of Object.entries(attrs))
        if (typeof value === 'function') el.addEventListener(name, value);
        else el.setAttribute(name, value);
    el.append(...[children].flat());
    return el;
}
String.prototype.format = function(...args) { return this.replace(/%[dhs]/g, () => args.shift()); };
const freqs = [{ band: 2, channel: 1 }, { band: 5, channel: 36, mhz: 5180 }, { band: 6, channel: 37 }];
async function page(configs, frequencies = freqs, board = {}) {
    const network = fs.readFileSync(process.argv[3], 'utf8');
    const device = require('./wifi_device')(network);
    const { getRadioBand } = Function('baseclass', '_state', `let WifiDevice; ${device} return WifiDevice;`)({extend: v => v}, board);
    const devices = configs.map((cfg, i) => ({ getName: () => `radio${i}`, get: k => cfg[k], isDisabled: () => cfg.disabled === '1', getRadioBand, getScanList: cfg.scan }));
    const env = {
        view: { extend: v => v }, rpc: { declare: ({ method, params, reject, nobatch }) => async (name, strict) => {
            if (method === 'scan') {
                assert(reject && nobatch);
                assert.deepEqual(params, ['device', 'strict']);
                assert.equal(strict, true);
                return devices.find(d => d.getName() === name).getScanList();
            }
            if (method === 'info') return { bssid: '00:11:22:33:44:55', channel: 36, center_chan1: 36 };
            return frequencies;
        } },
        network: { getWifiDevices: async () => devices },
        ui: { createHandlerFn: (v, k) => v[k].bind(v), tabs: { initTabGroup() {} } }, poll: { add() {} },
        L: { bind: (fn, self, ...args) => fn.bind(self, ...args), resource: s => s },
        document, E, _: s => s, random: { derive_color: () => '#123456' },
        cbi_update_table(table, rows, placeholder) { table.entries = rows; table.width = rows[0]?.[3]?.textContent; table.textContent = rows.length || placeholder || 'empty'; },
        requestAnimationFrame() {}
    };
    const view = Function(...Object.keys(env), fs.readFileSync(process.argv[2], 'utf8'))(...Object.values(env));
    view.loadSVG = async () => E('div', {}, E('svg'));
    const dom = view.render(await view.load());
    return { dom, view };
}
async function render(...args) {
    const { dom, view } = await page(...args);
    for (const { dev, band } of Object.values(view.radios))
        if (dev.get('radio') != null && dev.get('radio') >= 0 && dev.get('band')) assert.equal(band + 'g', dev.get('band'));
    return Array.from(dom.querySelectorAll('[data-tab-title]'), t => t.dataset.tabTitle);
}
(async () => {
    const layout = ['6g', '5g', '2g'].map((band, radio) => ({ band, radio: String(radio) }));
    assert.deepEqual(await render(layout), ['radio0 (6GHz)', 'radio1 (5GHz)', 'radio2 (2.4GHz)']);
    assert.deepEqual(await render(layout.reverse()), ['radio0 (2.4GHz)', 'radio1 (5GHz)', 'radio2 (6GHz)']);
    assert.equal((await render([{ band: '5g' }, { radio: '0' }])).length, 6);
    for (const radio of [-1, '-1'])
        assert.equal((await render([{ band: '5g', radio }])).length, 3);
    assert.deepEqual(await render(layout, []), []);
    assert.deepEqual(await render(layout, [freqs[1]]), ['radio1 (5GHz)']);
    const ap = { bssid: '00:11:22:33:44:55', channel: 36, center_chan1: 36, htmode: 'HE20', frequency: 5180 };
    const scan = async () => [{ ...ap, band: 5, signal: -55, ssid: 'Neighbor' }];
    const { view: single } = await page([{ band: '5g', radio: '0', scan }]);
    single.active_tab = 'radio05';
    const { graph, table } = single.radios.radio05;
    for (const frequency of [5180, 6130]) {
        single.callInfo = async () => ({ ...ap, frequency });
        await single.handleScanRefresh();
        assert.equal(table.textContent, '1');
        assert.equal(graph.graph.querySelector('g text').textContent, frequency === 5180 ? 'Local Interface' : 'Neighbor');
    }
    single.radios.radio05.dev.getScanList = async () => { throw new Error('offline'); };
    await single.handleScanRefresh();
    assert.equal(table.textContent, 'Error');
    assert.equal(graph.graph.querySelector('g'), null);
    const wide = { ...ap, htmode: 'EHT160', center_chan1: 50, signal: -61 };
    const channels = Array.from({ length: 8 }, (_, i) => ({ band: 5, channel: 36 + 4 * i, mhz: 5180 + 20 * i }));
    const { view: wideView } = await page([{ band: '5g', radio: '1', scan: async () => [] }], channels);
    wideView.active_tab = 'radio05';
    const wideRadio = wideView.radios.radio05;
    const notice = () => wideRadio.notice.textContent;
    wideView.callInfo = async () => wide;
    await wideView.handleScanRefresh();
    assert.match(notice(), /160 MHz/);
    assert.equal(wideRadio.table.entries[0][0], '—');
    assert.equal(wide.signal, -61);
    wideView.callScan = async () => { throw new Error('offline'); };
    await wideView.handleScanRefresh();
    assert.match(notice(), /160 MHz/);
    assert.match(notice(), /failed/i);
    assert.equal(wideRadio.loadedOnce, false);
    wideView.callScan = async () => [{ ...ap, band: 5, bssid: 'aa:bb:cc:dd:ee:ff', ssid: 'Neighbor', signal: -65 }];
    await wideView.handleScanRefresh();
    assert.equal(notice(), '');
    assert.equal(wideRadio.table.entries.length, 2);
    wideView.callScan = async () => [];
    for (const htmode of ['HE160', 'VHT160', 'HE80', 'EHT80+80', 'HE20']) {
        wideView.callInfo = async () => ({ ...wide, htmode });
        await wideView.handleScanRefresh();
        assert.equal(notice().includes('160 MHz'), htmode.endsWith('160'));
    }
    const calls = [];
    let fail = false;
    const configs = [1, 0].map((radio, i) => ({
        band: '5g', path: 'shared', radio: String(radio), disabled: i ? '0' : '1', scan: async () => {
            calls.push(i);
            if (fail) throw new Error('offline');
            return [];
        }
    }));
    const radios = [{ index: 0, bands: { '5G': {} } }, { index: 1, bands: { '2G': {} } }];
    const { dom, view } = await page(configs, freqs, { wlan: { phy0: { path: ['shared'], info: { radios } } } });
    const tabs = Array.from(dom.querySelectorAll('[data-tab]'));
    assert.deepEqual(tabs.map(t => t.dataset.tabTitle), ['radio0 (2.4GHz)', 'radio1 (5GHz)']);
    const notify = i => tabs[i].dispatchEvent(new document.defaultView.CustomEvent('cbi-tab-active', {
        detail: { tab: tabs[i].dataset.tab }
    }));
    const activate = i => {
        tabs.forEach((tab, j) => tab.dataset.tabActive = String(i === j));
        notify(i);
    };
    const refresh = () => dom.querySelector('button').click();
    activate(0); // A disabled AP still supports initial and manual scans.
    await view.radios[view.active_tab].pending;
    refresh();
    refresh();
    activate(1);
    await Promise.all(Object.values(view.radios).map(r => r.pending));
    assert.deepEqual(calls, [0, 0, 1]);
    assert.deepEqual(tabs.map(t => t.querySelector('table').textContent), ['empty', 'empty']);
    // The first tab can deliver its deferred activation after the user switched.
    notify(0);
    fail = true;
    refresh();
    await view.radios[view.active_tab].pending;
    assert.equal(tabs[1].querySelector('table').textContent, 'Error');
    assert.equal(view.radios[view.active_tab].loadedOnce, false);
    fail = false;
    activate(1);
    await view.radios[view.active_tab].pending;
    assert.equal(tabs[1].querySelector('table').textContent, 'empty');
    assert.deepEqual(calls, [0, 0, 1, 1, 1]);
    console.log('Channel analysis: shared PHY, band mapping, initial scan, refresh, deduplication and retry OK');
})();
async function hiddenScan() {
    const scan = async () => [{band:5, channel:36, bssid:'11:22:33:44:55:66', signal:-50}];
    const { view } = await page([{band:'5g', radio:'0', scan}]);
    view.active_tab = 'radio05';
    const el = view.radios.radio05.graph.graph;
    let visible = true;
    Object.defineProperty(el, 'offsetWidth', {get: () => visible ? 642 : 0});
    Object.defineProperty(el, 'offsetHeight', {get: () => visible ? 400 : 0});
    const pending = view.handleScanRefresh();
    visible = false;
    await pending;
    visible = true;
    view.radios.radio05.layout();
    assert.match(el.querySelector('g polyline').getAttribute('points'), /,398$/);
}
async function geometry() {
    const f = [36,40,44,48,52,56,60,64,100,104,108,112].map(channel => ({band:5, channel, mhz:5000+5*channel}));
    const op = {channel_width:80, center_freq_1:42};
    const scan = async () => [{bssid:'11:22:33:44:55:66', channel:36, band:5, signal:-50, vht_operation:op}];
    const { view } = await page([{band:'5g', radio:'0', scan}], f);
    view.active_tab = 'radio05';
    const { graph, table } = view.radios.radio05;
    Object.defineProperty(graph.graph, 'offsetWidth', {value:642});
    const lines = async second => {
        op.center_freq_2 = second;
        await view.handleScanRefresh();
        return Array.from(graph.graph.querySelectorAll('g polyline[style*="stroke"]'), n => n.getAttribute('points'));
    };
    const first = await lines(0);
    assert.equal(first.length, 1);
    const split = await lines(106);
    assert.equal(table.width, '80+80 MHz');
    assert.equal(split.length, 2);
    assert.equal(split[0], first[0]);
    assert.notEqual(split[0], split[1]);
    assert.equal((await lines(50)).length, 1);
    assert.equal(table.width, '160 MHz');
    assert.deepEqual(await lines(106), split);
    console.log('OK: separate and contiguous centers');
}
async function channel2() {
    const { view } = await page([{band:'6g', radio:'0', scan:async () => []}],
        [2,1,5,9].map(channel => ({band:6,channel,mhz:channel === 2 ? 5935 : 5950+channel*5})));
    view.active_tab = 'radio06';
    const { graph } = view.radios.radio06;
    Object.defineProperty(graph.graph, 'offsetWidth', {value:642});
    await view.handleScanRefresh();
    assert(graph.offset_tbl[2] < graph.offset_tbl[1]);
    assert.equal(graph.offset_tbl[3], (graph.offset_tbl[1] + graph.offset_tbl[5]) / 2);
    console.log('OK: 5935 MHz precedes 5955 MHz');
}
for (const test of [hiddenScan, geometry, channel2])
    test().catch(e => { console.error(e); process.exitCode = 1; });
