// Run with node and jsdom against the patched LuCI channel_analysis.js.
'use strict';
const assert = require('node:assert/strict');
const fs = require('node:fs');
const { JSDOM } = require('jsdom');
const { document } = new JSDOM().window;
function E(tag, attrs = {}, children = []) {
    const el = document.createElement(tag);
    for (const [name, value] of Object.entries(attrs))
        if (typeof value !== 'function') el.setAttribute(name, value);
    el.append(...[children].flat());
    return el;
}
const freqs = [{ band: 2, channel: 1 }, { band: 5, channel: 36 }, { band: 6, channel: 37 }];
async function render(configs, frequencies = freqs) {
    const devices = configs.map((cfg, i) => ({ getName: () => `radio${i}`, get: k => cfg[k] }));
    const env = {
        view: { extend: v => v }, rpc: { declare: () => async () => frequencies },
        network: { getWifiDevices: async () => devices },
        ui: { createHandlerFn() {}, tabs: { initTabGroup() {} } }, poll: { add() {} },
        L: { bind: (fn, self, ...args) => fn.bind(self, ...args), resource: s => s },
        E, _: s => s, cbi_update_table() {}, requestAnimationFrame() {}
    };
    const view = Function(...Object.keys(env), fs.readFileSync(process.argv[2], 'utf8'))(...Object.values(env));
    view.loadSVG = async () => E('div');
    const dom = view.render(await view.load());
    for (const { dev, band } of Object.values(view.radios))
        if (dev.get('radio') != null && dev.get('band')) assert.equal(band + 'g', dev.get('band'));
    return Array.from(dom.querySelectorAll('[data-tab-title]'), t => t.dataset.tabTitle);
}
(async () => {
    const layout = ['6g', '5g', '2g'].map((band, radio) => ({ band, radio: String(radio) }));
    assert.deepEqual(await render(layout), ['radio0 (6GHz)', 'radio1 (5GHz)', 'radio2 (2.4GHz)']);
    assert.deepEqual(await render(layout.reverse()), ['radio0 (2.4GHz)', 'radio1 (5GHz)', 'radio2 (6GHz)']);
    assert.equal((await render([{ band: '5g' }, { radio: '0' }])).length, 6);
    assert.deepEqual(await render(layout, []), []);
    assert.deepEqual(await render(layout, [freqs[1]]), ['radio1 (5GHz)']);
    console.log('Channel tabs: shared PHY, reversed order, fallback, empty and partial lists OK');
})();
