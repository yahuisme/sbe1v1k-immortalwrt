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
// Synthetic headers only; not a complete FIT or filesystem.
function fit(size = 40) {
  const h = Buffer.alloc(40);
  h.writeUInt32BE(0xd00dfeed);
  h.writeUInt32BE(size, 4);
  return h;
}
function squashfs(used = 96, version = 4) {
  const h = Buffer.alloc(96);
  h.write('hsqs');
  h.writeUInt16LE(version, 28);
  h.writeBigUInt64LE(BigInt(used), 40);
  return h;
}
function image(control = board + pin, root = squashfs(), kernel = fit()) {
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
  focus() {}
  querySelector() { return null; }
  addEventListener(key, fn) { this.events[key] = fn; }
  emit(key, event = {}) { return this.events[key].call(this, event); }
}
const flush = () => new Promise(resolve => setImmediate(resolve));
async function page(overrides = {}, rows = partitions(), hash = '#firmware') {
  const elements = new Map([...html.matchAll(/\bid="([^"]+)"/g)].map(m => [m[1], new Element()]));
  const get = id => { assert.ok(elements.has(id), id); return elements.get(id); };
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
  const context = vm.createContext({Blob, document: {getElementById: get, querySelectorAll: () => [],
    querySelector: () => new Element(), createElement: () => new Element()},
    location: {hash, replace(value) { this.hash = value; }}, window: new Element(), XMLHttpRequest: XHR,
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
    await get('file-input').emit('change');
    await flush();
  }
  return {get, info, posts, reads, select, status, timers, context};
}

async function main() {
  assert.equal(html.split('<strong>172.16.252.1</strong>').length - 1, 2, 'sidebar and header endpoints');
  assert.ok(!html.includes('192.168.255.'));
  assert.ok(html.includes('id="status-message" role="status"'));
  const p = await page();
  const stale = await page({}, partitions(), '#layout');
  const confirm = stale.get('confirm-input');
  confirm.checked = true; confirm.emit('change');
  stale.context.fetch = async () => { throw Error('offline'); };
  await stale.timers[1000]();
  assert.equal(confirm.checked, false);
  assert.equal(stale.get('repartition-button').disabled, true);
  assert.match(stale.get('device-layout').textContent, /无法读取/);
  assert.match(p.get('view-copy').textContent, /原厂.*安装 Web U-Boot.*直接.*恢复/);
  await p.select(process.argv[3] ? new Blob([fs.readFileSync(process.argv[3])]) : image());
  assert.equal(p.get('upload-button').disabled, false, p.get('file-help').textContent);
  assert.equal(p.posts.length, 0);
  p.get('upload-button').emit('click');
  const query = '?format=tar&profile=mainline&board=askey_sbe1v1k&pin=mainline';
  assert.equal(p.posts[0].url, '/action/prepare/firmware' + query);
  p.status.prepared = 1;
  p.posts[0].emit('load');
  await flush();
  assert.equal(p.posts[1].url, '/upload/firmware' + query);
  assert.equal(p.posts.length, 2);
  // /status can finish before the upload XHR delivers its last events.
  Object.assign(p.status, {prepared: 0, ok: 1, reboot: 1});
  const before = p.reads.length;
  p.timers[500](); p.timers[500]();
  assert.equal(p.reads.length, before + 1, 'do not overlap pending status reads');
  await flush();
  const result = p.get('status-message').textContent;
  assert.match(result, /写入完成.*自动重启/);
  assert.match(p.get('view-copy').textContent, /自动获取.*192\.168\.6\.1/);
  assert.doesNotMatch(p.get('view-copy').textContent, /助手|选择固件/);
  assert.equal(p.get('upload-view').hidden, true);
  assert.equal(p.get('firmware-actions').hidden, true);
  assert.equal(p.get('progress-section').hidden, false);
  p.context.window.emit('beforeunload', {preventDefault: () => assert.fail('finished page trapped user')});
  p.posts[1].emit('load');
  assert.equal(p.get('status-message').textContent, result);

  const lost = await page();
  assert.equal(lost.get('progress-section').hidden, true);
  const delayed = image();
  let resume;
  delayed.arrayBuffer = () => new Promise(resolve => { resume = resolve; });
  const pending = lost.select(delayed);
  await lost.select(image());
  const newest = lost.context.selectedFile;
  assert.equal(typeof resume, 'function', 'freeze recovery image before erase');
  resume(new ArrayBuffer(0));
  await pending;
  assert.equal(lost.context.selectedFile, newest);
  assert.equal(lost.get('upload-button').disabled, false);
  const submit = lost.get('upload-button');
  submit.emit('click');
  assert.equal(lost.get('progress-section').hidden, false);
  assert.equal(lost.get('upload-view').hidden, true);
  assert.match(lost.get('view-copy').textContent, /断电/);
  lost.posts[0].emit('error');
  let guarded = false;
  lost.context.window.emit('beforeunload', {preventDefault() { guarded = true; }});
  assert.ok(guarded, 'unknown result must retain leave warning');
  await lost.timers[1000]();
  assert.match(lost.get('status-message').textContent, /中断/);
  assert.equal(submit.disabled, true, 'ambiguous erase must not re-enable writes');
  submit.emit('click');
  assert.equal(lost.posts.length, 1);

  const q = await page();
  for (const value of ['large', 'qwrt', 'other', '', 'Mainline', 'mainline ', 'mainline\n' + pin]) {
    await q.select(image(board + 'SBE1V1K_LAYOUT=' + value + '\n'));
    assert.equal(q.get('upload-button').disabled, true, `accepted layout: ${value}`);
    assert.equal(q.get('image-layout-choice').hidden, true);
    q.get('upload-button').emit('click');
  }
  for (const bad of [image(pin), image('BOARD=askey,sbe1v1k\n' + pin), image(board + board),
    image('BOARD=spectrum_sbe1v1k\n'), image(board, 'junk'), image(board, undefined, 'junk'),
    image().slice(0, 2048), new Blob([Buffer.from('d00dfeed', 'hex')]), new Blob([])]) {
    await q.select(bad);
    assert.equal(q.get('upload-button').disabled, true);
    assert.equal(q.get('image-layout-choice').hidden, true);
    q.get('upload-button').emit('click');
  }
  for (const bad of [image(board + pin, 'hsqs'), image(board + pin, squashfs(0)),
    image(board + pin, squashfs(97)), image(board + pin, squashfs(96, 3)),
    image(board + pin, undefined, fit(0)), image(board + pin, undefined, fit(41))]) {
    await q.select(bad);
    assert.equal(q.get('upload-button').disabled, true, 'invalid FIT/SquashFS header before erase');
    assert.match(q.get('file-help').textContent, /内核|根文件系统/);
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
  q.status.error = 1;
  q.posts[0].emit('load');
  await flush();
  assert.match(q.get('status-message').textContent, /失败/);
  q.get('upload-button').emit('click');
  assert.equal(q.posts.length, 1, 'do not repeat a failed operation');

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

  mismatch.context.setView('layout');
  mismatch.get('confirm-input').checked = true;
  mismatch.get('repartition-button').emit('click');
  assert.equal(mismatch.posts.length, 0, 'reject mismatched partition table before bootloader write');
  const m = await page({}, partitions(), '#layout');
  const input = m.get('confirm-input'), apply = m.get('repartition-button');
  assert.match(html, /我已完成备份，确认这是原厂机/);
  assert.match(m.get('status-message').textContent, /请确认备份已完成/);
  assert.equal(m.get('upload-view').hidden, true, 'select firmware only after installing Web U-Boot');
  assert.equal(m.get('firmware-actions').hidden, true);
  assert.equal(input.checked, false);
  assert.equal(input.disabled, false);
  assert.equal(apply.disabled, true);
  apply.emit('click');
  await m.select(image());
  assert.equal(m.context.selectedFile, null, 'hidden chooser cannot preselect a file');
  m.context.setView('firmware');
  m.get('upload-button').emit('click');
  assert.equal(m.posts.length, 0, 'cannot skip bootloader in first install');
  input.checked = true; input.emit('change');
  assert.equal(apply.disabled, false);
  m.info.firmware_locked = 1;
  await m.timers[1000]();
  assert.equal(input.checked, false);
  assert.equal(input.disabled, true);
  input.checked = true; input.emit('change'); apply.emit('click');
  assert.equal(m.posts.length, 0);
  m.info.firmware_locked = 0;
  await m.timers[1000]();
  assert.equal(apply.disabled, true, 'lock invalidates confirmation');
  input.checked = true; input.emit('change');
  assert.equal(apply.disabled, false);
  assert.equal(m.posts.length, 0, 'acknowledgment alone never writes');
  apply.emit('click'); apply.emit('click');
  assert.equal(m.posts.length, 1);
  assert.equal(m.posts[0].url, '/action/repartition?layout=mainline');
  assert.equal(m.posts[0].body, token);
  assert.equal(m.get('layout-view').hidden, true);
  assert.equal(m.get('progress-section').hidden, false);
  Object.assign(m.status, {ok: 1, reboot: 1});
  m.posts[0].emit('load');
  await flush();
  assert.equal(m.context.location.hash, '#layout', 'firmware result cannot complete installation');
  // Lose only the partition read between the two writes. Never reuse the pre-install map.
  const fetch = m.context.fetch;
  m.context.fetch = async url => url === '/partitions' ? {ok: false} : fetch(url);
  m.status.reboot = 0;
  m.timers[500]();
  await flush();
  assert.equal(m.context.location.hash, '#firmware');
  assert.equal(m.get('choose-button').disabled, true);
  assert.match(m.get('status-message').textContent, /核实.*不要重启/);
  m.get('upload-button').emit('click');
  assert.equal(m.posts.length, 1);
  m.context.fetch = fetch;
  const beforeRetry = m.reads.length;
  await Promise.all([m.timers[1000](), m.timers[1000]()]);
  assert.deepEqual(m.reads.slice(beforeRetry), ['/partitions', '/about'], 'retry only missing checks, once');
  assert.equal(m.get('choose-button').disabled, false);
  assert.equal(m.get('upload-button').disabled, true);
  assert.equal(m.posts.length, 1, 'read recovery must not repeat or start a write');
  assert.match(m.get('status-message').textContent, /Web U-Boot 已安装.*不要重启/);
  m.info.firmware_locked = 1;
  const reads = m.reads.length;
  await Promise.all([m.timers[1000](), m.timers[1000]()]);
  assert.equal(m.reads.length, reads + 1, 'do not supersede slow device reads');
  assert.match(m.get('status-message').textContent, /核实.*不要重启/);
  m.info.firmware_locked = 0;
  await m.timers[1000]();
  assert.match(m.get('status-message').textContent, /Web U-Boot 已安装.*不要重启/);
  assert.equal(input.checked, false);
  assert.equal(apply.disabled, true);
  assert.equal(m.posts.length, 1);
  assert.ok(m.reads.filter(url => url === '/partitions').length >= 2);
  assert.equal(m.context.location.hash, '#firmware');
  assert.equal(m.get('firmware-actions').hidden, false);
  assert.equal(m.get('layout-view').hidden, true);
  assert.equal(m.get('upload-view').hidden, false);
  assert.equal(m.get('choose-button').disabled, false);
  assert.equal(m.get('upload-button').disabled, true);
  m.get('upload-button').emit('click');
  assert.equal(m.posts.length, 1);
  for (const bad of [image(board), image(pin), image(board + pin, 'junk'), image(board + pin, undefined, 'junk')]) {
    await m.select(bad);
    assert.equal(m.get('image-layout-choice').hidden, true);
    assert.equal(m.get('upload-button').disabled, true);
    m.get('upload-button').emit('click');
    assert.equal(m.posts.length, 1, 'invalid file must not erase or reinstall');
  }
  const candidate = process.argv[3] ? new Blob([fs.readFileSync(process.argv[3])]) : image();
  const checking = m.select(candidate);
  assert.equal(m.get('upload-button').disabled, true);
  await checking;
  assert.equal(m.posts.length, 1, 'inspection must not start the write');
  assert.equal(m.get('upload-button').disabled, false);
  m.info.firmware_locked = 1;
  await m.timers[1000]();
  m.get('upload-button').emit('click');
  assert.equal(m.posts.length, 1);
  m.info.firmware_locked = 0;
  await m.timers[1000]();
  m.get('upload-button').emit('click');
  assert.equal(m.posts[1].url, '/action/prepare/firmware' + query);
  m.posts[1].emit('load');
  await flush();
  assert.doesNotMatch(m.get('status-message').textContent, /写入完成/, 'ignore previous operation success');
  Object.assign(m.status, {ok: 0, prepared: 1});
  m.timers[500]();
  await flush();
  assert.equal(m.posts[2].url, '/upload/firmware' + query);
  assert.deepEqual(await m.posts[2].body.arrayBuffer(), await candidate.arrayBuffer());
  assert.notEqual(m.posts[2].body, candidate, 'use the checked in-memory snapshot, not a disk handle');

  m.posts[2].emit('load');
  await flush();
  assert.doesNotMatch(m.get('status-message').textContent, /写入完成/);
  Object.assign(m.status, {prepared: 0, ok: 1, reboot: 0});
  m.timers[500]();
  await flush();
  assert.doesNotMatch(m.get('view-title').textContent, /写入完成/, 'bootloader success is not a firmware result');
  Object.assign(m.status, {prepared: 0, ok: 1, reboot: 1});
  m.timers[500]();
  await flush();
  assert.match(m.get('view-copy').textContent, /助手.*完成.*自动获取.*192\.168\.6\.1/);
  assert.equal(m.get('upload-view').hidden, true);
  assert.match(m.get('view-title').textContent, /写入完成/);
  m.get('upload-button').emit('click');
  assert.equal(m.posts.length, 3);

  const fail = await page({}, partitions(), '#layout');
  fail.get('confirm-input').checked = true;
  fail.get('confirm-input').emit('change');
  fail.get('repartition-button').emit('click');
  fail.posts[0].emit('error');
  fail.context.setView('firmware');
  fail.get('upload-button').emit('click');
  assert.equal(fail.posts.length, 1);
  assert.match(fail.get('status-message').textContent, /保持供电.*重复提交/);
  assert.doesNotMatch(fail.get('view-copy').textContent, /自动进入/);
  assert.match(fail.get('status-message').textContent, /中断/);
  assert.match(html, /<strong[^>]*>SBE1V1K 恢复中心<\/strong>/);
  assert.doesNotMatch(html, /data-view="uboot"|<option[^>]+value="(?:qwrt|large)"/);
  for (const text of ['U-Boot', token, '/partitions', '/about', '/backup/all.tar', '擦除', '上传', '写入'])
    assert.ok(html.includes(text), text);
  console.log('OK: marked and legacy sysupgrade, refusals, live layout/lock, manual migration, backup and Chinese UI');
}
main().catch(error => { console.error(error); process.exitCode = 1; });
