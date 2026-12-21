// node tests/recovery.test.js <patched-html> — execute the inline script offline.
'use strict';
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const {Blob} = require('node:buffer');
const html = fs.readFileSync(process.argv[2], 'utf8');
const script = new vm.Script(html.match(/<script>([\s\S]*?)<\/script>/)[1]);
const board = 'BOARD=askey_sbe1v1k\n';
const pin = 'SBE1V1K_LAYOUT=mainline\n';
const token = 'SBE1V1K_REPARTITION';
const MiB = 1 << 20;
const about = {u_boot: 'U-Boot test', layout: 'mainline', kernel_pad: 7 * MiB,
  firmware_max: 129 * MiB, firmware_locked: 0, rootarg: '/dev/mmcblk0p27', uboot_part: '0#rsvd_2'};

// Independent layout oracle: the installer's complete Mainline map.
function partitions() {
  const source = fs.readFileSync(__dirname + '/../installer/Assistant/Layout.cs', 'utf8');
  const rows = [0, 1].map(i => ({kind: 'hardware', name: `eMMC boot${i}`, id: `boot${i}`,
    start: 0, blocks: 8192, block_size: 512, size: 4 * MiB, path: `/backup/boot${i}.bin`}));
  let start = 34;
  for (const [, name, count] of source.matchAll(/\("([\w:]+)",\s*(\d+)\)/g)) {
    const number = rows.length - 1, blocks = Number(count) || 2048;
    const id = `partition-${number}`;
    rows.push({kind: 'gpt', name, number, id, start, blocks, block_size: 512,
      size: blocks * 512, path: `/backup/${id}.bin`});
    start += blocks;
  }
  assert.equal(rows.length, 45);
  return rows;
}

function entry(name, data, type = '0') {
  const h = Buffer.alloc(512);
  h.write('sysupgrade-askey_sbe1v1k/' + name);
  h.write(data.length.toString(8).padStart(11, '0'), 124);
  h.fill(32, 148, 156);
  h.write(type, 156);
  h.write('ustar', 257);
  h.write('00', 263);
  h.write(h.reduce((a, b) => a + b).toString(8).padStart(6, '0') + '\0', 148);
  return [h, data, Buffer.alloc((512 - data.length % 512) % 512)];
}
function image(control = board + pin, root = 'hsqs', kernel = Buffer.from('d00dfeed', 'hex')) {
  return new Blob([...entry('', '', '5'), ...entry('CONTROL', control), ...entry('kernel', kernel),
    ...entry('root', root), Buffer.alloc(1024), 'fwtool trailer']);
}

class Element {
  constructor() {
    this.events = {};
    this.style = {};
    this.classList = {add() {}, remove() {}, toggle() {}};
    this.value = '';
  }
  setAttribute() {}
  appendChild() {}
  querySelector() { return null; }
  addEventListener(key, fn) { this.events[key] = fn; }
  emit(key, event = {}) { return this.events[key].call(this, event); }
}
const flush = () => new Promise(resolve => setImmediate(resolve));
async function page(overrides = {}, rows = partitions()) {
  const elements = new Map([...html.matchAll(/\bid="([^"]+)"/g)].map(m => [m[1], new Element()]));
  const get = id => { assert.ok(elements.has(id), id); return elements.get(id); };
  get('layout-select').value = 'mainline';
  const info = {...about, ...overrides};
  const posts = [], reads = [], timers = [];
  class XHR extends Element {
    constructor() { super(); this.upload = new Element(); this.status = 200; }
    open(method, url) { assert.equal(method, 'POST'); this.url = url; }
    setRequestHeader() {}
    send(body) { this.body = body; posts.push(this); }
  }
  const status = {};
  const api = {'/about': info, '/partitions': {partitions: rows}, '/status': status};
  const context = vm.createContext({document: {getElementById: get, querySelectorAll: () => [],
    querySelector: () => new Element(), createElement: () => new Element()},
    location: {hash: '#firmware'}, window: new Element(), XMLHttpRequest: XHR,
    FileReader: class extends Element {
      async readAsArrayBuffer(file) { this.result = await file.arrayBuffer(); this.emit('load'); }
    },
    async fetch(url) { reads.push(url); return {ok: !!api[url], json: async () => api[url]}; },
    setInterval(fn, ms) { timers[ms] = fn; return ms; }, clearInterval() {}, setTimeout() {}});
  script.runInContext(context, {timeout: 1000});
  await flush();
  assert.ok(reads.includes('/about') && reads.includes('/partitions'));
  async function select(file) {
    file.name = 'sysupgrade.bin';
    get('file-input').files = [file];
    get('file-input').emit('change');
    await flush();
  }
  return {get, info, posts, reads, select, status, timers, context};
}

async function main() {
  assert.equal(html.split('<strong>172.16.252.1</strong>').length - 1, 2, 'sidebar and header endpoints');
  assert.ok(!html.includes('192.168.255.'));
  const p = await page();
  await p.select(process.argv[3] ? new Blob([fs.readFileSync(process.argv[3])]) : image());
  assert.equal(p.get('upload-button').disabled, false, p.get('file-help').textContent);
  assert.equal(p.posts.length, 0);
  p.get('upload-button').emit('click');
  const query = '?format=tar&profile=mainline&board=askey_sbe1v1k&pin=mainline';
  assert.equal(p.posts[0].url, '/action/prepare/firmware' + query);
  p.status.prepared = true;
  p.posts[0].emit('load');
  await flush();
  assert.equal(p.posts[1].url, '/upload/firmware' + query);
  assert.equal(p.posts.length, 2);

  const q = await page();
  for (const value of ['large', 'qwrt', 'other', '', 'Mainline', 'mainline ', 'mainline\n' + pin]) {
    await q.select(image(board + 'SBE1V1K_LAYOUT=' + value + '\n'));
    assert.equal(q.get('upload-button').disabled, true, `accepted layout: ${value}`);
    assert.equal(q.get('image-layout-choice').hidden, true);
    q.get('upload-button').emit('click');
  }
  for (const bad of [image(pin), image('BOARD=askey,sbe1v1k\n' + pin), image(board + board),
    image('BOARD=spectrum_sbe1v1k\n'), image(board, 'junk'), image(board, 'hsqs', 'junk'),
    image().slice(0, 2048), new Blob([Buffer.from('d00dfeed', 'hex')]), new Blob([])]) {
    await q.select(bad);
    assert.equal(q.get('upload-button').disabled, true);
    assert.equal(q.get('image-layout-choice').hidden, true);
    q.get('upload-button').emit('click');
  }
  await q.select(image(board));
  assert.equal(q.get('image-layout-choice').hidden, false);
  assert.equal(q.get('upload-button').disabled, true);
  const choice = q.get('image-layout-select');
  choice.value = 'mainline'; choice.emit('change');
  assert.equal(q.get('upload-button').disabled, false);
  await q.select(image(board));
  assert.equal(q.get('upload-button').disabled, true);
  assert.equal(q.posts.length, 0);
  choice.value = 'mainline'; choice.emit('change');
  q.get('upload-button').emit('click');
  assert.equal(q.posts[0].url, '/action/prepare/firmware' + query.split('&pin')[0]);

  for (const change of [{layout: 'large'}, {layout: 'qwrt', qwrt_unlocked: 1}, {layout: 'factory'},
    {layout: 'unknown'}, {firmware_locked: 1}, {firmware_locked: undefined}, {kernel_pad: 32 * MiB},
    {rootarg: ''}, {uboot_part: '0#chainloader'}, {firmware_max: 1}]) {
    const r = await page(change);
    await r.select(image());
    r.get('upload-button').emit('click');
    assert.equal(r.get('upload-button').disabled, true, JSON.stringify(change));
    assert.equal(r.posts.length, 0);
  }
  const rows = partitions();
  rows.find(row => row.name === 'rsvd_2').start++;
  const mismatch = await page({}, rows);
  await mismatch.select(image());
  assert.equal(mismatch.get('upload-button').disabled, true);
  assert.equal(mismatch.get('backup-all-button').disabled, false);

  const m = await page();
  m.context.setView('layout');
  const input = m.get('confirm-input'), apply = m.get('repartition-button');
  input.value = token + ' '; input.emit('input'); apply.emit('click');
  assert.equal(m.posts.length, 0);
  input.value = token; input.emit('input');
  assert.equal(apply.disabled, false);
  m.get('layout-select').value = 'large'; apply.emit('click');
  assert.equal(m.posts.length, 0);
  m.get('layout-select').value = 'mainline'; input.emit('input');
  apply.emit('click'); apply.emit('click');
  assert.equal(m.posts.length, 1);
  assert.equal(m.posts[0].url, '/action/repartition?layout=mainline');
  assert.equal(m.posts[0].body, token);
  m.status.ok = true;
  m.posts[0].emit('load');
  await flush();
  await m.timers[1000]();
  assert.match(m.get('status-message').textContent, /迁移完成.*不要重启/);
  assert.equal(input.value, '');
  assert.equal(apply.disabled, true);
  assert.equal(m.posts.length, 1);
  assert.ok(m.reads.filter(url => url === '/partitions').length >= 2);
  m.context.setView('firmware');
  await m.select(image());
  assert.equal(m.get('upload-button').disabled, false);
  m.info.firmware_locked = 1;
  await m.timers[1000]();
  m.get('upload-button').emit('click');
  assert.equal(m.posts.length, 1);
  assert.match(html, /<strong[^>]*>SBE1V1K 恢复中心<\/strong>/);
  assert.doesNotMatch(html, /data-view="uboot"|<option[^>]+value="(?:qwrt|large)"/);
  for (const text of ['U-Boot', token, '/partitions', '/about', '/backup/all.tar', '擦除', '上传', '写入'])
    assert.ok(html.includes(text), text);
  console.log('OK: marked and legacy sysupgrade, refusals, live layout/lock, manual migration, backup and Chinese UI');
}
main().catch(error => { console.error(error); process.exitCode = 1; });
