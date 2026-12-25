// node tests/recovery.test.js <recovery-html> [sysupgrade.bin] — execute the inline script offline.
'use strict';
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const {Blob} = require('node:buffer');
const html = fs.readFileSync(process.argv[2], 'utf8');
const script = new vm.Script(html.match(/<script>([\s\S]*?)<\/script>/)[1]);
const board = 'BOARD=askey_sbe1v1k\n';
const pin = 'SBE1V1K_LAYOUT=mainline\n';
const dual = 'SBE1V1K_LAYOUTS=mainline,large\n';
const token = 'SBE1V1K_REPARTITION';
const MiB = 1 << 20;
const about = {sbe_api: 3, boot_ready: 1, boot_sha256: 'a'.repeat(64), u_boot: 'U-Boot test', layout: 'mainline', kernel_pad: 7 * MiB,
  firmware_max: 129 * MiB, firmware_locked: 0, rootarg: '/dev/mmcblk0p27', uboot_part: '0#rsvd_2'};

// Independent layout oracle: the installer's complete Mainline map.
function partitions() {
  const source = fs.readFileSync(__dirname + '/../installer/Assistant/Layout.cs', 'utf8')
    .match(/\bMainline\s*=\s*\[([\s\S]*?)\];/)[1];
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
function image(control = board + dual, root = squashfs(), kernel = fit()) {
  const tar = Buffer.concat([...entry('', '', '5'), ...entry('CONTROL', control), ...entry('kernel', kernel),
    ...entry('root', root), Buffer.alloc(1024)].map(b => Buffer.from(b)));
  return new Blob([fwtool(tar, 1, Buffer.concat([Buffer.alloc(8), Buffer.from('{}')]))]);
}

// Bitwise reference independent of the page's lookup table. fwtool stores the uncomplemented CRC.
function fwtool(input, type, payload) {
  const data = Buffer.concat([input, payload]);
  let crc = -1;
  for (const byte of data) {
    crc ^= byte;
    for (let i = 0; i < 8; i++) crc = (crc >>> 1) ^ ((crc & 1) ? 0xedb88320 : 0);
  }
  const trailer = Buffer.alloc(16);
  trailer.write('FWx0');
  trailer.writeUInt32BE(crc >>> 0, 4);
  trailer[8] = type;
  trailer.writeUInt32BE(payload.length + trailer.length, 12);
  return Buffer.concat([data, trailer]);
}

const candidate = process.argv[3] ? new Blob([fs.readFileSync(process.argv[3])]) : image();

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
  removeAttribute() {}
  getAttribute(name) { return this[name]; }
  addEventListener(key, fn) { this.events[key] = fn; }
  emit(key, event = {}) { return this.events[key].call(this, event); }
}
const flush = () => new Promise(resolve => setImmediate(resolve));
async function page(overrides = {}, rows = partitions(), hash = '#firmware') {
  // Track hidden ancestors in the actual page, not just the message's own flag.
  const elements = new Map(), nav = [], stack = [];
  for (const [tag, name] of html.split('<body>')[1].split('<script>')[0].matchAll(/<\/?(\w+)[^>]*>/g)) {
    if (tag.startsWith('</')) { stack.pop(); continue; }
    const el = new Element();
    el.parent = stack.at(-1);
    el.hidden = /\shidden\b/.test(tag);
    const id = tag.match(/\sid="([^"]+)"/)?.[1];
    if (id) elements.set(id, el);
    if (tag.includes('data-view=')) {
      el['data-view'] = tag.match(/data-view="(\w+)"/)[1];
      nav.push(el);
    }
    if (!['input', 'br'].includes(name)) stack.push(el);
  }
  const get = id => { assert.ok(elements.has(id), id); return elements.get(id); };
  function visible(id) {
    for (let el = get(id); el; el = el.parent) assert.ok(!el.hidden, `${id} hidden by page`);
    return get(id);
  }
  const info = {...about, ...overrides};
  const posts = [], reads = [], timers = [];
  class XHR extends Element {
    constructor() { super(); this.upload = new Element(); this.status = 200; this.responseText = 'OK'; }
    open(method, url) { assert.equal(method, 'POST'); this.url = url; }
    setRequestHeader() {}
    send(body) { this.body = body; posts.push(this); }
  }
  const status = {phase: 0, error: 0, in_progress: 0, prepared: 0, ok: 0, reboot: 0};
  function prepared() {
    Object.assign(status, {phase: 4, prepared: 1, ok: 0, write_total: context.selectedFile.size, write_done: 0});
  }
  function finished(reboot) {
    const bytes = reboot ? context.selectedFile.size : 4000000;
    Object.assign(status, {phase: 3, prepared: 0, ok: 1, reboot, write_total: bytes, write_done: bytes});
  }
  const api = {'/about': info, '/partitions': {partitions: rows}, '/status': status};
  const deadlines = new Map();
  let now = 0;
  async function advance(ms) {
    now += ms;
    for (const [fn, due] of deadlines) if (due <= now) { deadlines.delete(fn); fn(); }
    await flush();
  }
  const context = vm.createContext({Blob, AbortController, document: {getElementById: get, querySelectorAll: () => nav,
    querySelector: selector => selector === '.file-picker' ? new Element() :
      nav.find(el => selector === `[data-view="${el['data-view']}"]`), createElement: () => new Element()},
    location: {hash, replace(value) { this.hash = value; }}, window: new Element(), XMLHttpRequest: XHR,
    FileReader: class extends Element {
      async readAsArrayBuffer(file) { this.result = await file.arrayBuffer(); this.emit('load'); }
    },
    async fetch(url) { reads.push(url); return {ok: !!api[url], json: async () => api[url]}; },
    setInterval(fn, ms) { timers[ms] = fn; return ms; }, clearInterval(ms) { delete timers[ms]; },
    setTimeout(fn, ms) { deadlines.set(fn, now + ms); return fn; }, clearTimeout(fn) { deadlines.delete(fn); }});
  script.runInContext(context, {timeout: 1000});
  await flush();
  assert.ok(reads.includes('/about') && reads.includes('/partitions'));
  async function select(file) {
    file.name = 'sysupgrade.bin';
    get('file-input').files = [file];
    await get('file-input').emit('change');
    await flush();
  }
  return {get, prepared, finished, visible, nav, advance, info, posts, reads, select, status, timers, context};
}

const largeInfo = {layout: 'large', kernel_pad: 32 * MiB, firmware_max: 1024 * MiB,
  rootarg: 'PARTLABEL=rootfs', uboot_part: '0#chainloader'};
function largeRows() {
  const rows = partitions().slice(0, 28);
  for (const [name, start, blocks] of [['chainloader', 110626, 8192], ['kernel', 118818, 65536],
    ['rootfs', 184354, 2097152], ['rootfs_data', 2281506, 12988349]]) {
    const number = rows.length - 1, id = `partition-${number}`;
    rows.push({kind: 'gpt', name, number, id, start, blocks, block_size: 512,
      size: blocks * 512, path: `/backup/${id}.bin`});
  }
  return rows;
}
// Match both native GPT tails to the independent maps exercised by the page.
function checkNativeLayouts() {
  const src = fs.readFileSync(__dirname + '/../uboot/files/net/lwip/httpd_recovery.c', 'utf8');
  const macros = new Map([...src.matchAll(/^#define (RECOVERY_\w+)\s+(\S+)/gm)].map(m => [m[1], m[2]]));
  const value = key => parseInt(macros.get(key) || key, 10);
  for (const [layout, rows] of [['mainline', partitions()], ['large', largeRows()]]) {
    const tail = src.split(`sbe1v1k_${layout}_tail[] = {`)[1].split('};')[0];
    const entries = [...tail.matchAll(/\{\s*"(\w+)",\s*(\w+),\s*(\w+),\s*([\w"-]+)\s*\}/g)];
    assert.equal(entries.length, rows.length - 28);
    for (const [i, [, name, start, blocks, guid]] of entries.entries()) {
      const row = rows[i + 28];
      assert.deepEqual([name, value(start), value(blocks)],
        [row.name, row.start, i === entries.length - 1 ? 0 : row.blocks]);
      assert.match(macros.get(guid) || guid, /^"[A-F0-9]{8}(?:-[A-F0-9]{4}){3}-[A-F0-9]{12}"$/);
    }
  }
}

async function checkLarge() {
  checkNativeLayouts();
  const largeQuery = '?format=tar&profile=large&board=askey_sbe1v1k';
  for (const move of ['success', 'stale', 'wrong-map']) {
    const rows = partitions(), p = await page({}, rows, '#layout');
    const select = p.visible('layout-select'), check = p.get('confirm-input');
    assert.equal(select.value, 'mainline');
    const warning = p.visible('layout-warning-copy');
    const original = warning.textContent;
    assert.match(original, /关键备份包含.*第 40 分区.*不含完整系统和用户数据/);
    await p.select(candidate);
    check.checked = true; check.emit('change');
    select.value = 'large'; select.emit('change');
    assert.equal(check.checked, false);
    assert.match(warning.textContent, /第 27 分区起的数据将丢失.*关键备份包含.*第 40 分区/);
    select.value = 'mainline'; select.emit('change');
    assert.equal(warning.textContent, original);
    select.value = 'large'; select.emit('change');
    p.get('repartition-button').emit('click');
    assert.equal(p.posts.length, 0);
    check.checked = true; check.emit('change');
    p.get('repartition-button').emit('click');
    assert.equal(p.posts[0].url, '/action/repartition?from=mainline&layout=large');
    assert.equal(select.disabled, true);
    for (const [phase, erase_done, write_done, erase, write] of [
      [2, 0, 0, 0, 0], [2, 0, 20, 0, 20], [1, 500, 20, 50, 20],
      [1, 999, 20, 99, 20], [2, 1000, 80, 100, 80]]) {
      p.context.updateServerProgress({phase, erase_done, write_done, erase_total: 1000, write_total: 100});
      assert.equal(p.get('erase-percent').textContent, `${erase}%`);
      assert.equal(p.get('write-percent').textContent, `${write}%`);
    }
    if (move !== 'stale') Object.assign(p.info, largeInfo);
    if (move === 'success') rows.splice(0, rows.length, ...largeRows());
    p.finished(0);
    p.posts[0].emit('load'); await flush();
    if (move !== 'success') {
      assert.equal(p.get('upload-button').disabled, true, move);
      assert.equal(p.visible('state').textContent, '核对失败', move);
      p.get('upload-button').emit('click');
      assert.equal(p.posts.length, 1, move);
      continue;
    }
    assert.match(p.visible('device-layout').textContent, /large/);
    assert.equal(p.get('choose-button').disabled, true);
    assert.equal(p.get('upload-button').disabled, false, p.get('file-help').textContent);
    p.get('upload-button').emit('click');
    assert.equal(p.posts[1].url, '/action/prepare/firmware' + largeQuery);
    p.prepared();
    p.posts[1].emit('load'); await flush();
    assert.equal(p.posts[2].url, '/upload/firmware' + largeQuery);
  }
  for (const bad of ['chainloader', 'kernel', 'rootfs', 'rootfs_data', '0:HLOS', '0:HLOS_1']) {
    const parts = largeRows(); parts.find(row => row.name === bad).start++;
    const p = await page(largeInfo, parts);
    await p.select(image());
    assert.equal(p.get('upload-button').disabled, true, bad);
  }
  for (const fault of ['', 'stale', 'wrong-map', 'changed-boot', 'no-space']) {
    const rows = largeRows(), tail = rows.at(-1);
    if (fault === 'no-space') {
      tail.blocks = partitions().at(-1).start - tail.start;
      tail.size = tail.blocks * 512;
    }
    const p = await page(largeInfo, rows, '#layout');
    const select = p.visible('layout-select'), check = p.get('confirm-input');
    assert.equal(select.value, 'large');
    assert.equal(select.disabled, fault === 'no-space');
    await p.select(image());
    check.checked = true; check.emit('change');
    select.value = 'mainline'; select.emit('change');
    p.get('repartition-button').emit('click');
    assert.equal(p.posts.length, 0);
    if (fault === 'no-space') continue;
    assert.equal(check.checked, false);
    assert.match(p.visible('layout-warning-copy').textContent, /第 27 分区起.*不恢复原厂.*关键备份包含.*第 27 分区/);
    check.checked = true; check.emit('change');
    p.get('repartition-button').emit('click');
    assert.equal(p.posts[0].url, '/action/repartition?from=large&layout=mainline');
    if (fault !== 'stale') Object.assign(p.info, about);
    if (fault === 'changed-boot') p.info.boot_sha256 = 'b'.repeat(64);
    if (fault !== 'wrong-map') rows.splice(0, rows.length, ...partitions());
    p.finished(0); p.posts[0].emit('load'); await flush();
    p.get('upload-button').emit('click');
    if (fault) { assert.equal(p.posts.length, 1, fault); continue; }
    const query = '?format=tar&profile=mainline&board=askey_sbe1v1k';
    assert.equal(p.posts[1].url, '/action/prepare/firmware' + query);
    p.prepared(); p.posts[1].emit('load'); await flush();
    assert.equal(p.posts[2].url, '/upload/firmware' + query);
    p.finished(1); p.posts[2].emit('load'); await flush();
    assert.equal(p.visible('view-title').textContent, '固件写入完成');
  }
  const reinstall = await page(largeInfo, largeRows(), '#layout');
  assert.equal(reinstall.get('layout-select').value, 'large');
  assert.equal(reinstall.get('layout-select').disabled, false);
  assert.doesNotMatch(reinstall.get('layout-warning-copy').textContent, /清空第 27|重建|第 40/);
  await reinstall.select(image());
  const confirm = reinstall.get('confirm-input');
  confirm.checked = true; confirm.emit('change');
  assert.equal(reinstall.get('return-button').hidden, true, 'stay on verified assistant route');
  const install = reinstall.get('repartition-button');
  assert.equal(install.disabled, false);
  reinstall.get('layout-select').value = 'mainline'; install.emit('click');
  assert.equal(reinstall.posts.length, 0);
  reinstall.get('layout-select').value = 'large'; install.emit('click');
  assert.equal(reinstall.posts[0].url, '/action/repartition?from=large&layout=large');
  Object.assign(reinstall.info, {boot_ready: 0});
  reinstall.finished(0);
  reinstall.posts[0].emit('load'); await flush();
  assert.equal(reinstall.visible('state').textContent, '核对失败');
  reinstall.get('upload-button').emit('click');
  assert.equal(reinstall.posts.length, 1);
  const mixed = await page(largeInfo, largeRows().concat(partitions().filter(p => p.number === 40)));
  await mixed.select(image());
  assert.equal(mixed.get('upload-button').disabled, true, 'unexpected large GPT tail');
  const direct = await page({...largeInfo, boot_sha256: ''}, largeRows(), '#layout');
  assert.equal(direct.get('repartition-button').disabled, true);
  direct.visible('return-button').emit('click');
  assert.equal(direct.context.location.hash, '#firmware');
  direct.visible('recovery-nav');
  assert.equal(direct.posts.length, 0);
  const locked = await page({...largeInfo, firmware_locked: 1}, largeRows(), '#layout');
  assert.equal(locked.get('return-button').hidden, true);
  locked.get('return-button').emit('click');
  assert.equal(locked.context.location.hash, '#layout');
  const recovery = await page({...largeInfo, boot_sha256: ''}, largeRows());
  assert.equal(recovery.nav.find(el => el['data-view'] === 'layout').hidden, true);
  for (const control of [board, board + pin, board + dual + pin, board + dual + dual]) {
    await recovery.select(image(control));
    assert.equal(recovery.get('upload-button').disabled, true);
  }
  await recovery.select(image());
  assert.equal(recovery.get('upload-button').disabled, false);
  recovery.context.setView('layout');
  assert.equal(recovery.get('confirm-input').disabled, true);

}

async function checkSafety() {
  for (const [state, install, recover] of [
    [{boot_ready: 0}, true, false], [{boot_sha256: ''}, false, true],
    [{boot_ready: undefined, boot_sha256: undefined}, false, false],
    [{boot_ready: 0, boot_sha256: 'invalid'}, false, false]]) {
    for (const layout of [true, false]) {
      const p = await page(state, partitions(), layout ? '#layout' : '#firmware');
      await p.select(image());
      p.get('confirm-input').checked = true;
      p.get('confirm-input').emit('change');
      p.get(layout ? 'repartition-button' : 'upload-button').emit('click');
      assert.equal(p.posts.length, Number(layout ? install : recover), 'verify boot capability before POST');
    }
  }
  const failures = [];
  async function refuse(label, rows, file, info = {}) {
    for (const view of ['#firmware', '#layout']) {
      const p = await page(info, rows, view);
      await p.select(file);
      const action = p.get(view === '#layout' ? 'repartition-button' : 'upload-button');
      p.get('confirm-input').checked = true;
      p.get('confirm-input').emit('change');
      action.emit('click');
      if (!action.disabled || p.posts.length) failures.push(label + view);
    }
  }
  for (const [label, change] of [
    ['p28 overlaps p27', {start: 360481}], ['zero blocks', {blocks: 0}],
    ['overflow', {start: Number.MAX_SAFE_INTEGER}], ['wrong block size', {block_size: 4096}],
    ['duplicate number', {number: 31}], ['bad name', {name: 'rootfs_data_1'}],
    ['bad kind', {kind: 'hardware'}], ['fraction', {blocks: 249855.5}]
  ]) {
    const rows = partitions(), row = rows.find(p => p.number === 28);
    Object.assign(row, change);
    row.size = row.blocks * row.block_size;
    await refuse(label, rows, image());
  }
  await refuse('missing p28', partitions().filter(p => p.number !== 28), image());
  await refuse('extra tail', partitions().concat({...partitions().at(-1), number: 44}), image());
  await refuse('missing API', partitions(), image(), {sbe_api: undefined});
  await refuse('stale API', partitions(), image(), {sbe_api: 2});
  const valid = Buffer.from(await image().arrayBuffer());
  const signed = fwtool(valid, 0, Buffer.from('signature'));
  const p = await page();
  await p.select(new Blob([signed]));
  assert.equal(p.get('upload-button').disabled, false, 'metadata with signature trailer');
  function flipped(data, offset) {
    const copy = Buffer.from(data);
    copy[offset] ^= 1;
    return new Blob([copy]);
  }
  await refuse('no metadata', partitions(), image().slice(0, -26));
  await refuse('oversized trailer', partitions(), flipped(valid, valid.length - 4));
  await refuse('bad CRC', partitions(), flipped(valid, valid.length - 12));
  await refuse('bad outer CRC', partitions(), flipped(signed, signed.length - 12));
  const badInner = Buffer.from(valid);
  badInner[badInner.length - 12] ^= 1;
  await refuse('bad inner CRC', partitions(), new Blob([fwtool(badInner, 0, Buffer.from('signature'))]));
  // Change content, leaving both the tar checksum and the filesystem/FIT headers intact.
  const real = Buffer.from(await candidate.arrayBuffer());
  for (const [name, skip] of [['kernel', 32], ['root', 90]]) {
    const header = real.indexOf('sysupgrade-askey_sbe1v1k/' + name);
    assert.ok(header > 0);
    const size = parseInt(real.toString('ascii', header + 124, header + 135), 8);
    await refuse('corrupt ' + name, partitions(), flipped(real, header + 512 + Math.max(skip, Math.floor(size / 2))));
  }
  assert.deepEqual(failures, [], 'unsafe files/maps must not enable or submit either action');
}

async function main() {
  await checkSafety();
  for (const fault of ['missing', 'length', 'ack', 'short-write']) {
    const p = await page();
    await p.select(image());
    p.get('upload-button').emit('click');
    p.prepared();
    if (fault === 'missing') delete p.status.phase;
    if (fault === 'length') p.status.write_total++;
    if (fault === 'ack') p.posts[0].responseText = '<html>unexpected</html>';
    p.posts[0].emit('load'); await flush();
    if (fault === 'ack') assert.match(p.visible('view-title').textContent, /结果未确认/);
    if (fault === 'short-write') {
      assert.equal(p.posts.length, 2);
      p.finished(1); p.status.write_done--;
      p.posts[1].emit('load'); await flush();
      assert.doesNotMatch(p.get('view-title').textContent, /写入完成/);
    } else assert.equal(p.posts.length, 1, fault);
  }
  await checkLarge();
  assert.equal(html.split('<strong>172.16.252.1</strong>').length - 1, 2, 'sidebar and header endpoints');
  assert.ok(!html.includes('192.168.255.'));
  assert.ok(html.includes('id="status-message" role="status"'));
  const hang = await page();
  const online = hang.context.fetch;
  let resolveBody;
  hang.context.fetch = async () => ({ok: true, json: () => new Promise(resolve => { resolveBody = resolve; })});
  hang.timers[1000]();
  await flush();
  assert.equal(typeof resolveBody, 'function');
  await hang.advance(10000);
  assert.match(hang.get('device-layout').textContent, /无法读取/);
  hang.context.fetch = online;
  await hang.timers[1000]();
  resolveBody({...about, firmware_locked: 1});
  await flush();
  assert.match(hang.get('device-layout').textContent, /当前布局/);
  await hang.select(image());
  hang.get('upload-button').emit('click');
  let latePrepare;
  hang.context.fetch = () => new Promise(resolve => { latePrepare = resolve; });
  hang.posts[0].emit('load');
  await hang.advance(10000);
  assert.match(hang.visible('status-message').textContent, /暂时/);
  hang.context.fetch = online;
  hang.prepared();
  hang.timers[500]();
  await flush();
  assert.equal(hang.posts.length, 2);
  hang.posts[1].emit('error'); // An interrupted upload response can still be verified by /status.
  latePrepare({ok: true, json: async () => ({error: 1})});
  await flush();
  hang.finished(1);
  hang.timers[500]();
  await flush();
  assert.match(hang.visible('status-message').textContent, /固件写入完成/);
  assert.equal(hang.posts.length, 2);

  const verify = await page();
  await verify.select(image());
  verify.get('upload-button').emit('click');
  verify.prepared();
  verify.posts[0].emit('load');
  await flush();
  // All bytes transferred, but readback is still in phase 2: no early success.
  Object.assign(verify.status, {prepared: 0, phase: 2, in_progress: 1, write_done: 8192, write_total: 8192});
  verify.posts[1].emit('load');
  await flush();
  assert.match(verify.visible('status-message').textContent, /回读/);
  Object.assign(verify.status, {phase: -1, in_progress: 0, error: 1, reboot: 0});
  verify.timers[500]();
  await flush();
  assert.match(verify.visible('status-message').textContent, /失败.*保持供电/);
  verify.get('upload-button').emit('click');
  assert.equal(verify.posts.length, 2);

  const missed = await page();
  await missed.select(image());
  missed.get('upload-button').emit('click');
  missed.prepared();
  missed.posts[0].emit('load');
  await flush();
  const upload = missed.posts[1];
  await missed.advance(20000);
  upload.upload.emit('progress', {lengthComputable: true, loaded: 1, total: 2});
  await missed.advance(20000);
  Object.assign(missed.status, {prepared: 0, in_progress: 1, phase: 2, done: 20});
  upload.emit('load');
  await flush();
  assert.match(missed.visible('status-message').textContent, /写入/);
  // A final /status can be lost when the device reboots, even after HTTP 200.
  let late;
  missed.context.fetch = () => new Promise(resolve => { late = resolve; });
  missed.timers[500]();
  await missed.advance(10000);
  assert.match(missed.visible('status-message').textContent, /暂时/);
  missed.context.fetch = async () => { throw Error('offline'); };
  for (let i = 0; i < 220 && missed.timers[500]; i++) {
    missed.timers[500]();
    await missed.advance(500);
  }
  const unknown = missed.visible('status-message').textContent;
  assert.match(unknown, /写入结果未确认.*保持供电.*重复提交/);
  assert.doesNotMatch(missed.get('view-title').textContent, /完成/);
  assert.match(missed.visible('view-copy').textContent, /若.*自动重启.*自动获取 IP 和 DNS.*192\.168\.6\.1.*核对/);
  late({ok: true, json: async () => ({ok: 1, reboot: 1})});
  upload.emit('error');
  upload.upload.emit('progress', {lengthComputable: true, loaded: 1, total: 2});
  missed.posts[0].emit('load');
  await flush();
  assert.equal(missed.get('status-message').textContent, unknown);
  let warned = false;
  missed.context.window.emit('beforeunload', {preventDefault() { warned = true; }});
  assert.ok(warned);
  missed.get('upload-button').emit('click');
  assert.equal(missed.posts.length, 2);

  const back = await page();
  await back.select(image());
  assert.equal(back.get('upload-button').disabled, false);
  const install = back.nav.find(button => button['data-view'] === 'layout');
  install.emit('click');
  await back.select(image());
  const ack = back.get('confirm-input');
  ack.checked = true; ack.emit('change');
  back.visible('return-button').emit('click');
  assert.equal(back.context.location.hash, '#firmware');
  assert.equal(ack.checked, false);
  assert.equal(back.context.selectedFile, null);
  assert.equal(back.visible('upload-button').disabled, true);
  assert.equal(back.visible('recovery-nav').hidden, false);
  await back.select(image());
  assert.equal(back.get('upload-button').disabled, false);
  install.emit('click');
  assert.equal(back.get('repartition-button').disabled, true);
  await back.select(image());
  ack.checked = true; ack.emit('change');
  back.get('repartition-button').emit('click');
  back.get('return-button').emit('click');
  assert.equal(back.get('upload-view').hidden, true);
  assert.equal(back.posts.length, 1);
  back.posts[0].emit('load');
  await flush();
  await back.advance(100000);
  assert.match(back.visible('status-message').textContent, /写入结果未确认/);
  back.get('return-button').emit('click');
  assert.equal(back.get('upload-view').hidden, true);
  assert.equal(back.posts.length, 1);

  const p = await page();
  const stale = await page({}, partitions(), '#layout');
  await stale.select(image());
  const confirm = stale.get('confirm-input');
  confirm.checked = true; confirm.emit('change');
  stale.context.fetch = async () => { throw Error('offline'); };
  await stale.timers[1000]();
  assert.equal(confirm.checked, false);
  assert.equal(stale.get('repartition-button').disabled, true);
  assert.match(stale.get('device-layout').textContent, /无法读取/);
  assert.match(p.get('view-copy').textContent, /兼容引导.*直接恢复.*助手/);
  await p.select(candidate);
  assert.equal(p.get('upload-button').disabled, false, p.get('file-help').textContent);
  assert.match(p.visible('warning-copy').textContent, /CRC32.*未验证.*来源.*SHA-256/);
  assert.ok(html.indexOf('id="warning-copy"') < html.indexOf('id="upload-button"'));
  assert.equal(p.posts.length, 0);
  p.get('upload-button').emit('click');
  const query = '?format=tar&profile=mainline&board=askey_sbe1v1k';
  assert.equal(p.posts[0].url, '/action/prepare/firmware' + query);
  p.prepared();
  p.posts[0].emit('load');
  await flush();
  assert.equal(p.posts[1].url, '/upload/firmware' + query);
  assert.equal(p.posts.length, 2);
  // /status can finish before the upload XHR delivers its last events.
  p.finished(1);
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
  // The stale buffer must not be copied into another snapshot.
  let staleCopies = 0;
  lost.context.Blob = class extends Blob { constructor(parts) { super(parts); staleCopies++; } };
  resume(new ArrayBuffer(0));
  await pending;
  assert.equal(staleCopies, 0);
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
  for (const bad of [image(board), image(board + pin), image(board + dual + pin), image().slice(512),
    image(board + dual.trim()), image(board + dual + '\n'), image('BOARD=spectrum_sbe1v1k\n' + dual),
    image().slice(0, 2048), new Blob([Buffer.from('d00dfeed', 'hex')]), new Blob([])]) {
    await q.select(bad);
    assert.equal(q.get('upload-button').disabled, true);
    q.get('upload-button').emit('click');
  }
  for (const bad of [image(board + dual, 'hsqs'), image(board + dual, squashfs(0)),
    image(board + dual, squashfs(1)), image(board + dual, squashfs(97)),
    image(board + dual, squashfs(2 ** 32 + 96)), image(board + dual, squashfs(96, 3)),
    image(board + dual, undefined, fit(0)), image(board + dual, undefined, fit(41))]) {
    await q.select(bad);
    assert.equal(q.get('upload-button').disabled, true, 'invalid FIT/SquashFS header before erase');
    assert.match(q.get('file-help').textContent, /内核|根文件系统/);
    q.get('upload-button').emit('click');
  }
  assert.equal(q.posts.length, 0);
  await q.select(image());
  q.get('upload-button').emit('click');
  assert.equal(q.posts[0].url, '/action/prepare/firmware' + query);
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
  for (const first of [false, true]) {
    const device = partitions();
    const r = await page({}, device, first ? '#layout' : '#firmware');
    await r.select(image());
    if (first) {
      r.get('confirm-input').checked = true;
      r.get('confirm-input').emit('change');
      r.get('repartition-button').emit('click');
      r.finished(0);
      r.posts[0].emit('load');
      await flush();
    }
    assert.match(r.visible('warning-copy').textContent, /CRC32.*未验证.*来源.*SHA-256/);
    const flash = r.get('upload-button');
    assert.equal(flash.disabled, false);
    const online = r.context.fetch;
    const disconnect = async () => {
      r.context.fetch = async url => url === '/about' ? {ok: false} : online(url);
      await r.timers[1000]();
      assert.equal(flash.disabled, true);
      r.context.fetch = online;
    };
    await disconnect();
    assert.equal(r.get('backup-all-button').disabled, true, 'stale backup list');
    const before = r.reads.length;
    device.find(row => row.name === 'rsvd_2').start++;
    await r.timers[1000]();
    assert.equal(flash.disabled, true, 'changed map after reconnect, first=' + first);
    assert.deepEqual(r.reads.slice(before), ['/partitions', '/about']);
    assert.match(r.get('device-layout').textContent, /分区表/);
    await disconnect();
    device.find(row => row.name === 'rsvd_2').start--;
    await r.timers[1000]();
    assert.equal(flash.disabled, true, 'confirmed mismatch must stay locked');
    flash.emit('click');
    assert.equal(r.posts.length, Number(first));
  }
  const steady = await page();
  const initial = steady.reads.length;
  steady.context.matchesRows = () => assert.fail('unchanged partition map rescanned');
  await steady.timers[1000]();
  assert.deepEqual(steady.reads.slice(initial), ['/about']);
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
  assert.match(html, /已备份，确认保留原厂底层引导/);
  assert.match(m.visible('status-message').textContent, /选择.*固件/);
  assert.equal(m.get('return-button').hidden, true, 'assistant must stay in first install');
  m.get('return-button').emit('click');
  m.visible('choose-button');
  assert.equal(m.get('firmware-actions').hidden, true);
  for (const bad of [null, image(board), image(board + pin), image(board + dual, 'junk'), image().slice(512)]) {
    if (bad) await m.select(bad);
    assert.equal(input.disabled, true);
    input.checked = true; input.emit('change'); apply.emit('click');
    assert.equal(m.posts.length, 0, 'missing or invalid file must block installation');
  }
  await m.select(image());
  input.checked = true; input.emit('change');
  assert.equal(apply.disabled, false);

  const checking = m.select(candidate);
  assert.equal(input.checked, false, 'replacing the image invalidates confirmation');
  assert.equal(apply.disabled, true);
  await checking;
  assert.equal(apply.disabled, true);
  const snapshot = m.context.selectedFile;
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
  assert.equal(m.posts[0].url, '/action/repartition?from=mainline&layout=mainline');
  assert.equal(m.posts[0].body, token);
  assert.equal(m.get('layout-view').hidden, true);
  assert.equal(m.get('progress-section').hidden, false);
  m.finished(1);
  m.posts[0].emit('load');
  await flush();
  assert.equal(m.context.location.hash, '#layout', 'firmware result cannot complete installation');
  // Lose only the partition read between the two writes. Never reuse the pre-install map.
  const fetch = m.context.fetch;
  let lateMap;
  m.context.fetch = url => url === '/partitions' ? new Promise(resolve => { lateMap = resolve; }) : fetch(url);
  m.status.reboot = 0;
  m.timers[500]();
  await flush();
  assert.equal(typeof lateMap, 'function');
  await m.advance(10000);
  assert.equal(m.context.location.hash, '#firmware');
  assert.equal(m.get('choose-button').disabled, true);
  assert.match(m.get('status-message').textContent, /核实.*不要重启/);
  m.get('upload-button').emit('click');
  assert.equal(m.posts.length, 1);
  lateMap({ok: true, json: async () => ({partitions: partitions()})});
  await flush();
  m.context.fetch = async url => url === '/partitions' ? {ok: false} : fetch(url);
  await m.timers[1000]();
  assert.equal(m.get('choose-button').disabled, true);
  assert.match(m.visible('status-message').textContent, /核实.*不要重启/);
  m.context.fetch = fetch;
  const beforeRetry = m.reads.length;
  await Promise.all([m.timers[1000](), m.timers[1000]()]);
  assert.deepEqual(m.reads.slice(beforeRetry), ['/partitions', '/about'], 'retry only missing checks, once');
  assert.equal(m.get('choose-button').disabled, true);
  assert.equal(m.get('upload-button').disabled, false);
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
  assert.equal(m.get('choose-button').disabled, true);
  await m.select(image(board));
  assert.equal(m.context.selectedFile, snapshot, 'install must retain the preflight snapshot');
  assert.equal(m.posts.length, 1);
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
  m.prepared();
  m.timers[500]();
  await flush();
  assert.equal(m.posts[2].url, '/upload/firmware' + query);
  assert.deepEqual(await m.posts[2].body.arrayBuffer(), await candidate.arrayBuffer());
  assert.notEqual(m.posts[2].body, candidate, 'use the checked in-memory snapshot, not a disk handle');

  m.posts[2].emit('load');
  await flush();
  assert.doesNotMatch(m.get('status-message').textContent, /写入完成/);
  m.finished(0);
  m.timers[500]();
  await flush();
  assert.doesNotMatch(m.get('view-title').textContent, /写入完成/, 'bootloader success is not a firmware result');
  m.finished(1);
  m.timers[500]();
  await flush();
  assert.match(m.visible('view-copy').textContent, /自动重启后.*完成.*退出刷机助手.*自动获取.*192\.168\.6\.1/);
  assert.equal(m.get('upload-view').hidden, true);
  assert.match(m.get('view-title').textContent, /写入完成/);
  m.get('upload-button').emit('click');
  assert.equal(m.posts.length, 3);

  const fail = await page({}, partitions(), '#layout');
  await fail.select(image());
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
  assert.doesNotMatch(html, /串口/);
  assert.match(html, /<strong[^>]*>SBE1V1K 恢复中心<\/strong>/);
  assert.doesNotMatch(html, /data-view="uboot"|<option[^>]+value="qwrt"/);
  for (const text of ['U-Boot', token, '/partitions', '/about', '/backup/all.tar', '擦除', '上传', '写入'])
    assert.ok(html.includes(text), text);
  console.log('OK: full mainline + large GPT, fwtool CRC32, dual image preflight, refusals, live layout/lock, manual migration, timeout/late events, return, backup and Chinese UI');
}
main().catch(error => { console.error(error); process.exitCode = 1; });