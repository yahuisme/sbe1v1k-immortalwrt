// node tests/luci.js /path/to/patched/luci (requires jsdom)
'use strict';
const assert = require('node:assert/strict');
const fs = require('node:fs');
const { JSDOM } = require('jsdom');
const { document } = new JSDOM().window;
function E(tag, attrs = {}, children = []) {
    if (typeof attrs === 'string' || Array.isArray(attrs)) [children, attrs] = [attrs, {}];
    const el = document.createElement(tag);
    for (const [name, value] of Object.entries(attrs))
        if (value == null) continue;
        else if (typeof value === 'function') el.addEventListener(name, value);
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
const formCode = source(base + 'form.js');
const equal = formCode.slice(formCode.indexOf('function isEqual(')).split('\n};')[0] + '\n};';
const parseBody = formCode.slice(formCode.indexOf('parse(section_id) {')).split('\n\t},')[0];
const parse = Function('_', `${equal} return ({${parseBody}\n}}).parse;`)(s => s);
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
    return { field, select, values: n => Array.from(select(n).options, o => o.value),
        change(n, v) { select(n).value = v; select(n).dispatchEvent(new document.defaultView.Event('change', {bubbles:true})); },
        save: () => field.write('test', field.formvalue('test')) };
}
async function indoorTests() {
    const cfg = { band: '6g', channel: '37', htmode: 'HE20' };
    const e = await editor(cfg, wlan, [...freqs, {band:6, channel:37, no_outdoor:true}, {band:6, channel:41}]);
    assert.equal(e.select('restricted_channel').style.display, '');
    e.change('channel', '41');
    assert.equal(e.select('restricted_channel').style.display, 'none');
    e.change('channel', '37');
    assert.equal(e.select('restricted_channel').style.display, '');
    e.change('channel', 'auto');
    assert.equal(e.select('restricted_channel').style.display, 'none');
    console.log('OK: filtered channel warnings');
}
async function retainedTests() {
    const cfg = {phy:'wl0', radio:'0', band:'6g', channel:'5', htmode:'EHT320'};
    const e = await editor(cfg);
    const field = Object.assign({isValid: () => true, isActive: () => true, stripTags: () => 'Frequency',
        getValidationError: () => '', rmempty:true, remove: () => assert.fail('unexpected removal')}, e.field);
    assert.equal(e.select('channel').selectedIndex, -1);
    await parse.call(field, 'test');
    e.change('htmode', 'EHT80');
    await assert.rejects(parse.call(field, 'test'), /Channel|invalid/);
    assert.match(e.select('frequency-error').textContent, /Channel/);
    assert.equal(e.select('frequency-error').hidden, false);
    assert.equal(cfg.htmode, 'EHT320');
    assert.equal(cfg.channel, '5');
    e.change('channel', '1');
    await parse.call(field, 'test');
    assert.equal(e.select('frequency-error').hidden, true);
    assert.deepEqual([cfg.htmode, cfg.channel], ['EHT80','1']);
    console.log('OK: preserve, reject incomplete edit, then save');
}
async function radioTests() {
    const cfg = { phy: 'wl0', radio: '0', disabled: '1', band: '6g', channel: '1', htmode: 'EHT320' };
    // wifi-detect derives max_width from HE/VHT, even with EHT320 in modes.
    const board = structuredClone(wlan);
    board.wl0.info.bands['6G'] = { max_width: 160, modes: ['EHT160', 'EHT320'] };
    const active = { ...cfg, disabled: '0', channel: '37' };
    const channels = [...freqs, {band:6, channel:37}];
    const wide = await editor(active, board, channels);
    assert.equal(wide.select('htmode').value, 'EHT320');
    assert.deepEqual(wide.field.formvalue('test'), ['EHT320','6g','37']);
    wide.change('mode', 'ax');
    wide.change('mode', 'be');
    assert.equal(wide.select('htmode').value, 'EHT320');
    board.wl0.info.bands['6G'].modes.pop();
    const limited = await editor({...active, htmode:'EHT160'}, board, channels);
    assert(!limited.values('htmode').includes('EHT320'));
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
async function powerTests() {
    const code = wireless.slice(wireless.indexOf('var CBIWifiTxPowerValue'), wireless.indexOf('var CBIWifiCountryValue'));
    const form = { ListValue: { ...baseclass, prototype: {
        load() {}, renderWidget(id, i, cfg) {
            const select = E('select');
            for (const [value, label] of this.choices)
                select.add(E('option', { value, selected: value === cfg ? '' : null }, label));
            return E('div', {}, select);
        }
    } } };
    async function render(list, cfg) {
        const env = { L, E, form, _: s => s, dom: { append: (el, n) => el.append(n) },
            rpc: { declare: () => async () => list.map(dbm => ({dbm, mw:Math.round(10 ** (dbm/10))})) } };
        const field = Function(...Object.keys(env), code + 'return CBIWifiTxPowerValue;')(...Object.values(env));
        field.choices = new Map();
        field.value = (v, label) => field.choices.set(String(v), label);
        field.wifiNetwork = {getTXPower: () => 23, getTXPowerOffset: () => 0};
        await field.load('radio0');
        const widget = field.renderWidget('radio0', 0, cfg);
        assert.match(widget.textContent, /Current power: 23 dBm/);
        return widget.querySelector('select');
    }
    for (const list of [[0, 23, 24], [23, 25, 30], [255], [], [0, 20, 23], [23, 25]]) {
        const select = await render(list, '25');
        assert.equal(select.value, '25');
        assert.equal(select.selectedOptions[0].disabled, !list.includes(25));
        assert.equal(select.selectedOptions[0].textContent, '25 dBm (316 mW)');
        assert(!select.querySelector('[value="255"]'));
        select.value = '';
        assert.equal(select.value, '');
    }
    const saved = await render([23], '17.5');
    assert.equal(saved.value, '17.5');
    assert.equal(saved.selectedOptions[0].textContent, '17.5 dBm (56 mW)');
    assert(saved.selectedOptions[0].disabled);
    assert.equal((await render([], '23')).selectedOptions[0].textContent, '23 dBm (199 mW)');
    assert.equal((await render([255], null)).value, '');
    assert.equal((await render([0, 23], '0')).value, '0');
    console.log('OK: saved limit, current power, missing and invalid power lists');
}
powerTests().catch(e => { console.error(e); process.exitCode = 1; });
async function temperatureTests() {
    const system = source('mod-status' + views + 'status/include/10_system.js');
    const acl = JSON.parse(source('mod-status/root/usr/share/rpcd/acl.d/luci-mod-status-index.json'));
    const access = acl['luci-mod-status-index'].read.ubus;
    const calls = [];
    let temps = {cpu: 51150, wan: 56500, wifi: 46000}, fan = {temp: 65001, rpm: 1230, pwm: 128};
    const rpc = { declare: ({object, method}) => async () => {
        calls.push(`${object}.${method}`);
        if (method === 'getVersion') return {branch:'LuCI', revision:'test'};
        if (method === 'getUnixtime') return 0;
        if (method === 'getTempInfo' || method === 'status') {
            const data = method === 'status' ? fan : temps;
            if (!data) throw Error('read denied');
            return data;
        }
        return {};
    } };
    const build = js => Function('baseclass','rpc','L','E','_','uci',js)(baseclass,rpc,L,E,s => s,{load: async () => {}});
    const view = build(system), rows = view.render(await view.load()).rows;
    assert(!calls.includes('luci.getTempInfo'), 'the system panel must not sample temperatures');
    assert.deepEqual(Array.from(rows, r => r.cells[0].textContent).slice(2,4), ['Architecture','Target Platform']);
    assert.equal(rows[4].cells[1].textContent, 'LuCI test');
    assert.ok(access.luci.includes('getTempInfo'));
    assert.deepEqual(access['luci.sbe1v1kfan'], ['status']);
    const widget = build(fs.readFileSync(`${__dirname}/../user/default/files/www/luci-static/resources/view/status/include/15_temperature.js`, 'utf8'));
    assert.equal(widget.title, 'Temperature & Fan');
    async function sample(values) {
        calls.length = 0;
        const panel = widget.render(await widget.load());
        const grid = panel.querySelector('.sbe-sensors');
        assert.deepEqual(Array.from(grid.children, c => c.firstElementChild.textContent),
            ['CPU','SoC','10G WAN','WiFi','Fan speed','PWM output']);
        assert.deepEqual(calls.sort(), ['luci.getTempInfo','luci.sbe1v1kfan.status']);
        assert.deepEqual(Array.from(grid.children, c => c.lastElementChild.textContent), values);
        return Array.from(grid.children, c => c.lastElementChild.getAttribute('style'));
    }
    const colors = await sample(['51.2 °C','65 °C','56.5 °C','46 °C','1230 RPM','50%']);
    assert.match(colors[0], /#eab308/);
    assert.match(colors[1], /#f97316/);
    assert.match(colors[3], /--success/);
    temps = null; fan = {temp: 75001, rpm: 0, pwm: 0};
    assert.match((await sample(['--','75 °C','--','--','0 RPM','0%']))[1], /--danger/);
    temps = {cpu: 0, wan: 0, wifi: -1200}; fan = null;
    await sample(['0 °C','--','0 °C','-1.2 °C','--','--']);
    temps = {cpu:false, wan:150001, wifi:150001}; fan = {temp:'', rpm:-1, pwm:256};
    await sample(['--','--','--','--','--','--']);
    temps = {cpu:50000, wifi:75000}; fan = {temp:65000, rpm:null, pwm:255};
    const recovered = await sample(['50 °C','65 °C','--','75 °C','--','100%']);
    assert.match(recovered[0], /#eab308/);
    assert.match(recovered[1], /#eab308/);
    assert.match(recovered[3], /#f97316/);
    console.log('OK: independent temperature and fan readings, failures, boundaries and recovery');
}
async function storageTests() {
    const calls = [];
    const rpc = { declare: ({method}) => async () => {
        calls.push(method);
        return method === 'info' ? {} : [];
    } };
    const view = Function('baseclass','rpc','L','E','_',storage)(baseclass,rpc,L,E,s => s);
    const rows = view.render(await view.load()).rows;
    assert.deepEqual(Array.from(rows, row => row.cells[0].textContent), ['Disk space', 'Temp space']);
    assert.deepEqual(calls.sort(), ['getMountPoints', 'info']);
    console.log('OK: stock overview storage rows and queries');
}
temperatureTests().catch(e => { console.error(e); process.exitCode = 1; });
radioTests().catch(e => { console.error(e); process.exitCode = 1; });
storageTests().catch(e => { console.error(e); process.exitCode = 1; });
for (const test of [indoorTests, retainedTests])
    test().catch(e => { console.error(e); process.exitCode = 1; });
