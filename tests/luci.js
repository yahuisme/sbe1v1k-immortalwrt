// node tests/luci.js /path/to/patched/luci (requires jsdom)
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

const source = path => fs.readFileSync(`${process.argv[2]}/modules/luci-${path}`, 'utf8');
const base = 'base/htdocs/luci-static/resources/';
const views = '/htdocs/luci-static/resources/view/';
const network = source(base + 'network.js');
const wireless = source('mod-network' + views + 'network/wireless.js');
const storage = source('mod-status' + views + 'status/include/25_storage.js');
const widget = wireless.slice(wireless.indexOf('var CBIWifiFrequencyValue'), wireless.indexOf('var CBIWifiTxPowerValue'));
const device = network.slice(network.indexOf('WifiDevice = baseclass.extend(')).split('\n});')[0] + '\n});';
String.prototype.format = function(...args) { return this.replace(/%[ds]/g, () => args.shift()); };
String.format = () => '';
const L = { bind: (fn, self, ...args) => fn.bind(self, ...args), hasSystemFeature: () => true,
    toArray: v => v || [], isObject: v => v && typeof v === 'object', resolveDefault: (p, d) => p.catch(() => d) };
const baseclass = { extend: v => v };
const freqs = [{ band: 2, channel: 1 }, { band: 5, channel: 36 }, { band: 6, channel: 1 },
    { band: 6, channel: 5, restricted: true, flags: ['no_ir'] }];
const radios = ['6G', '2G', '5G'].map((key, index) => ({ index, bands: { [key]: {} } }));
const wlan = { wl0: { path: ['shared'], info: { radios, bands: { '5G': { max_width: 80 } } } } };
async function editor(cfg, inventory = wlan, list = freqs) {
    const uci = { unset: (c, s, k) => delete cfg[k], get: (c, s, k) => cfg[k], set: (c, s, k, v) => { cfg[k] = v; } };
    const dev = Function('baseclass', '_state', 'uci', 'L', `let WifiDevice; ${device} return WifiDevice;`)(baseclass, {wlan: inventory}, uci, L);
    dev._ubusdata = { dev: { iwinfo: { hwmodes: ['a','g','n','ac','ax','be'],
        htmodes: ['HT20','VHT80','HE20','HE80','EHT20','EHT80','EHT160','EHT320'] } } };
    const env = { L, E, uci, _: s => s, dom: { content: (el, nodes) => el.append(...nodes) },
        rpc: { declare: () => async () => list }, network: { getWifiDevice: async () => dev }, form: { Value: baseclass } };
    const field = Function(...Object.keys(env), widget + 'return CBIWifiFrequencyValue;')(...Object.values(env));
    field.map = { checkDepends() {}, findElement: () => el };
    field.cbid = () => 'freq';
    await field.load('test');
    const el = field.renderWidget('test');
    const select = name => el.querySelector('.' + name);
    return { field, values: n => Array.from(select(n).options, o => o.value),
        change(n, v) { select(n).value = v; select(n).dispatchEvent(new document.defaultView.Event('change')); },
        save: () => field.write('test', field.formvalue('test')) };
}
async function radioTests() {
    const cfg = { phy: 'wl0', radio: '0', disabled: '1', band: '6g', channel: '1', htmode: 'EHT320' };
    const six = await editor(cfg);
    assert.deepEqual(six.values('mode'), ['ax', 'be']);
    assert.deepEqual(six.values('channel'), ['auto','1']);
    six.change('mode', 'ax');
    await six.save();
    assert.deepEqual([cfg.band, cfg.htmode, cfg.channel], ['6g','HE20','1']);
    const stale = {path:'shared', radio:'1', band:'5g', channel:'36', htmode:'VHT80', hwmode:'11a'};
    const two = await editor(stale);
    assert.deepEqual(two.values('mode'), ['', 'n','ax','be']);
    two.change('mode', 'be');
    assert.deepEqual(two.values('htmode'), ['EHT20']);
    assert.deepEqual(two.values('band'), ['2g']);
    two.change('channel', '1');
    await two.save();
    assert.deepEqual([stale.band, stale.channel, stale.htmode, stale.hwmode], ['2g','1','EHT20',undefined]);
    await assert.rejects(two.field.write('test', ['VHT80','5g','36']), /Operating frequency/);
    const five = await editor({phy:'wl0', radio:'2', band:'5g', htmode:'EHT80'});
    assert.deepEqual(five.values('htmode'), ['EHT20','EHT80']);
    five.change('mode','ac');
    assert.deepEqual(five.values('band'), ['5g']);
    assert.deepEqual((await editor(cfg, {})).values('mode'), ['ax','be']);
    assert.deepEqual((await editor({...cfg, radio:null})).values('band'), ['2g','5g','6g']);
    assert.deepEqual((await editor(cfg, wlan, [])).field.formvalue('test'), ['HE20','6g','1']);
    console.log('OK: shared PHY, mode, width, channel and UCI');
}
async function temperatureTests() {
    const system = source('mod-status' + views + 'status/include/10_system.js');
    const acl = JSON.parse(source('mod-status/root/usr/share/rpcd/acl.d/luci-mod-status-index.json'));
    assert.ok(acl['luci-mod-status-index'].read.ubus.luci.includes('getTempInfo'));
    const tempinfo = 'CPU: 51.5°C, WiFi: 46.0°C';
    const rpc = { declare: ({method}) => async () => method === 'getTempInfo' ? {tempinfo} : method === 'getUnixtime' ? 0 : {} };
    const view = Function('baseclass','rpc','L','E','_','uci',system)(baseclass,rpc,L,E,s => s,{load: async () => {}});
    const rows = view.render(await view.load()).rows;
    assert.deepEqual(Array.from(rows, r => r.cells[0].textContent).slice(2,5), ['Architecture','Temperature','Target Platform']);
    assert.equal(rows[3].cells[1].textContent, tempinfo);
    console.log('OK: overview temperature row and read access');
}
async function storageTests() {
    let count = 0;
    const rpc = { declare: ({method}) => async () => {
        if (method === 'getEmmcInfo') {
            count++;
            return { name:'ABC123', manfid:'0x000015', size:'15269888', life:'0x01 0x0b', eol:'0x02' };
        }
        return method === 'info' ? {} : [];
    } };
    const view = Function('baseclass','rpc','L','E','_',storage)(baseclass,rpc,L,E,s => s);
    const data = await view.load();
    const text = view.render(data).textContent;
    assert.match(text, /eMMC details.*Samsung.*ABC123.*7\.82 GB/);
    assert.match(text, /A 0–10%.*B >100%.*Warning/);
    const wear = life => {
        const table = view.render([{}, [], {life, eol:'0x01'}]);
        assert.equal(table.rows[table.rows.length - 1].cells[1].textContent, 'Normal');
        return table.rows[table.rows.length - 2].cells[1].textContent;
    };
    assert.equal(wear('0x01 0x00'), '0–10%');
    assert.equal(wear('0x00 0x02'), '10–20%');
    assert.equal(wear('0x01'), '0–10%');
    assert.equal(wear('0x0a 0x0a'), '90–100%');
    assert.equal(wear('0x00 0xff'), 'Unknown');
    await view.load();
    assert.equal(count, 1);
    assert.match(view.render([{},[],{life:'0x00 0xff',eol:'0x00'}]).textContent, /Unknown.*Unknown/);
    assert.doesNotMatch(view.render([{},[],{}]).textContent, /0 GB|Normal|0–10%/);
    console.log('OK: eMMC wear, warning, missing data, single read');
}
temperatureTests().catch(e => { console.error(e); process.exitCode = 1; });
radioTests().catch(e => { console.error(e); process.exitCode = 1; });
storageTests().catch(e => { console.error(e); process.exitCode = 1; });