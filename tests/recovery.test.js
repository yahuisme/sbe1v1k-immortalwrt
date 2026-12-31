// node tests/recovery.test.js <recovery-html> [sysupgrade.bin] [update.itb] [third-party.bin ...] — execute the inline script offline.
'use strict';
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const {Blob} = require('node:buffer');
const html = fs.readFileSync(process.argv[2], 'utf8');
const script = new vm.Script(html.match(/<script>([\s\S]*?)<\/script>/)[1]);
const board = 'BOARD=askey_sbe1v1k\n';
const spectrum = 'BOARD=spectrum_sbe1v1k\n';
const qwrt = {layout: 'qwrt', qwrt_unlocked: 1, firmware_locked: 0};
const lockedQwrt = {layout: 'qwrt', qwrt_unlocked: 0, firmware_locked: 1};
const pin = 'SBE1V1K_LAYOUT=mainline\n';
const dual = 'SBE1V1K_LAYOUTS=mainline,large\n';
const MiB = 1 << 20;
const about = {sbe_api: 4, backup_active: 0, boot_ready: 1, boot_sha256: 'a'.repeat(64), u_boot: 'U-Boot test', layout: 'mainline', kernel_pad: 7 * MiB,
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

function entry(name, data, type = '0', vendor = 'askey') {
  const h = Buffer.alloc(512);
  h.write(`sysupgrade-${vendor}_sbe1v1k/` + name);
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
function image(control = board + dual, root = squashfs(), kernel = Buffer.concat([fit(), Buffer.alloc(472)])) {
  const tar = Buffer.concat([...entry('', '', '5'), ...entry('CONTROL', control), ...entry('kernel', kernel),
    ...entry('root', root), Buffer.alloc(1024)].map(b => Buffer.from(b)));
  return new Blob([fwtool(tar, 1, Buffer.concat([Buffer.alloc(8), Buffer.from('{"supported_devices":["askey,sbe1v1k"]}')]))]);
}

function spectrumImage({control = spectrum, vendor = 'spectrum', order = ['root', 'kernel', 'CONTROL'],
                        kernel = Buffer.concat([fit(), Buffer.alloc(472)]), device, padding = 0} = {}) {
  const files = {'': '', root: squashfs(), kernel, CONTROL: control};
  const entries = order.flatMap(name => entry(name, files[name], name ? '0' : '5', vendor));
  const tar = Buffer.concat([...entries.map(b => Buffer.from(b)), Buffer.alloc(1024 + padding)]);
  const metadata = JSON.stringify({new_supported_devices: [device]});
  return new Blob([device ? fwtool(tar, 1, Buffer.concat([Buffer.alloc(8), Buffer.from(metadata)])) : tar]);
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
    this.classList = {add() {}, toggle() {}, remove: token => {
      this.className = (this.className || '').split(' ').filter(name => name !== token).join(' ');
    }};
    this.value = '';
  }
  setAttribute(name, value) { this[name] = String(value); }
  appendChild() {}
  focus() {}
  showModal() { this.open = true; }
  close() { this.open = false; }
  removeAttribute() {}
  getAttribute(name) { return this[name]; }
  addEventListener(key, fn) { this.events[key] = fn; }
  emit(key, event = {}) { return this.events[key].call(this, event); }
}
const flush = () => new Promise(resolve => setImmediate(resolve));
async function page(overrides = {}, rows = partitions(), hash = '#firmware', navigator = {language: 'zh-CN'}) {
  // Track hidden ancestors in the actual page, not just the message's own flag.
  const elements = new Map(), nav = [], stack = [], nodes = [];
  for (const [, tag, name, text] of html.split('<body>')[1].split('<script>')[0].matchAll(/(<\/?(\w+)[^>]*>)([^<]*)/g)) {
    if (tag.startsWith('</')) { stack.pop(); continue; }
    const el = new Element();
    nodes.push(el);
    el.textContent = text.trim();
    for (const [, attr, value] of tag.matchAll(/ ([\w-]+)="([^"]*)"/g)) el.setAttribute(attr, value);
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
    send(body) {
      this.body = body; posts.push(this);
      status.update_id = new URL(this.url, 'http://test/').searchParams.get('id') || '';
    }
  }
  const status = {update_id: '', update_sha256: '', phase: 0, done: 0, total: 0, write_total: 0, write_done: 0,
    erase_total: 0, erase_done: 0, error: 0, in_progress: 0, prepared: 0, ok: 0, reboot: 0};
  function prepared() {
    Object.assign(status, {phase: 4, prepared: 1, ok: 0, write_total: context.selectedFile.size, write_done: 0});
  }
  function finished(reboot) {
    const bytes = context.selectedFile.size, erase = context.updateMode ? 1000 : 3000;
    Object.assign(status, {phase: 3, prepared: 0, ok: 1, reboot, write_total: bytes, write_done: bytes,
      erase_done: erase, erase_total: erase, done: erase + bytes, total: erase + bytes});
  }
  const api = {'/about': info, '/partitions': {partitions: rows}, '/status': status};
  const deadlines = new Map();
  let now = 0;
  async function advance(ms) {
    now += ms;
    for (const [fn, due] of deadlines) if (due <= now) { deadlines.delete(fn); fn(); }
    await flush();
  }
  const context = vm.createContext({Blob, AbortController, navigator, document: {documentElement: {}, getElementById: get,
    querySelectorAll: selector => selector === '.nav-button' ? nav : nodes.filter(el => el.getAttribute(selector.slice(1, -1)) !== undefined),
    querySelector: selector => selector === '.file-picker' ? new Element() :
      nav.find(el => selector === `[data-view="${el['data-view']}"]`), createElement: () => new Element()},
    location: {hash, replacements: 0, replace(value) { this.replacements++; this.hash = value; }}, window: Object.assign(new Element(), {crypto: require('node:crypto').webcrypto}), XMLHttpRequest: XHR,
    FileReader: class extends Element {
      async readAsArrayBuffer(file) { this.result = await file.arrayBuffer(); this.emit('load'); }
    },
    async fetch(url) { reads.push(url); return {ok: !!api[url], json: async () => api[url]}; },
    setInterval(fn, ms) { timers[ms] = fn; return ms; }, clearInterval(ms) { delete timers[ms]; },
    setTimeout(fn, ms) { deadlines.set(fn, now + ms); return fn; }, clearTimeout(fn) { deadlines.delete(fn); }});
  script.runInContext(context, {timeout: 1000});
  await flush();
  assert.ok(reads.includes('/about') && reads.includes('/partitions'));
  async function select(file, name = 'sysupgrade.bin') {
    file.name = name;
    get('file-input').files = [file];
    await get('file-input').emit('change');
    await flush();
  }
  return {get, nodes, deadlines, prepared, finished, visible, nav, advance, info, posts, reads, select, status, timers, context};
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
  const routes = [...src.matchAll(/"(\/(?:upload|action)\b[^"\s?]*)"/g)].map(m => m[1]);
  assert.deepEqual([...new Set(routes)].sort(), ['/action/commit', '/action/prepare/firmware', '/action/repartition', '/upload/firmware', '/upload/uboot']);
  assert.ok(!/backup\/all\.tar|restore_prepare_request|prepare_auth|TARGET_UBOOT/.test(src));
  const envCheck = src.split('static int recovery_profile_env(')[1].split('\n}')[0];
  assert.match(envCheck, /marker && \(active_sbe1v1k_layout == RECOVERY_SBE1V1K_LAYOUT_FACTORY \|\|\s*strcmp\(marker, source\)[\s\S]*!recovery_previous_boot\(desc, data, size, marker\)[\s\S]*ret = -EPERM;/);
  const prior = src.split('static bool recovery_previous_boot(')[1].split('\n}')[0];
  assert.match(prior, /!strcmp\(marker, "mainline"\)[\s\S]*!strcmp\(marker, "large"\)[\s\S]*else\s*return false;/, 'reject unknown profiles');
  assert.match(prior, /recovery_boot_env\(previous, data, size, ENV_CHECK_BOOT\)[\s\S]*recovery_read_loader_at\([\s\S]*recovery_validate_chainloader_fit\(/);
  assert.doesNotMatch(prior, /blk_dwrite|blk_derase|boot_ready\s*=|boot_sha256|ENV_WRITE_BOOT/);
  const update = src.split('static int recovery_update_boot(')[1].split('\n}')[0];
  assert.doesNotMatch(update, /write_sbe1v1k_gpt|profile_env|ENV_WRITE_BOOT|change_sbe1v1k_profile/);
  const gates = ['recovery_verify_sbe1v1k_gpt(layout, true)', 'recovery_boot_ready()',
    'recovery_fit_digest(', 'strcmp(hex, update_sha256)', 'recovery_validate_chainloader_fit(',
    'recovery_is_web_update(', 'recovery_loader_supports(', 'recovery_install_chainloader_fit('];
  let last = -1;
  for (const gate of gates) {
    assert.ok(update.indexOf(gate) > last, `pre-erase guard: ${gate}`);
    last = update.indexOf(gate);
  }
  const install = src.split('recovery_install_chainloader_fit(')[1].split('\n}')[0];
  assert.doesNotMatch(update + install, /boot_ready = false|prog_phase = 1;/, 'preflight must remain retryable');
  const begin = src.split('static void recovery_mmc_begin_erase(')[1].split('\n}')[0];
  assert.match(begin, /if \(update_fit\)\s*boot_ready = false;\s*prog_phase = 1;/);
  for (const [fn, op] of [['recovery_mmc_zero_part', 'blk_dwrite'], ['recovery_mmc_erase_resolved', 'blk_derase']]) {
    const erase = src.split(`static int ${fn}(`)[1].split('\n}')[0];
    assert.match(erase, new RegExp(`recovery_mmc_begin_erase\\(\\);\\s*if \\(${op}\\(`));
  }
  const flash = src.split('static int flash_image(')[1].split('\n}')[0];
  assert.match(begin, /storage_touched = true;/);
  assert.match(src, /storage_touched = true;\s*ret = write_gpt_table\(/);
  assert.match(src, /prog_phase = storage_touched \? -1 : -2;/);
  assert.equal(src.match(/storage_touched = false;/g).length, 1);
  assert.match(flash, /recovery_free_update\(\);[\s\S]*if \(ret\) \{\s*recovery_fail_staged\(\);/);
  assert.match(src, /static void recovery_fail_staged\(void\)\s*\{\s*recovery_mmc_stream_reset\(\);\s*if \(!storage_touched\)\s*boot_ready = recovery_boot_ready\(\);\s*recovery_fail\(\);/);
  assert.match(flash, /if \(!ret\) \{\s*boot_ready = recovery_boot_ready\(\);[\s\S]*prog_phase = 3;/);
  const migration = src.split('recovery_change_sbe1v1k_profile(')[1].split('\n}')[0];
  for (const [route, size] of [[migration, 'size'], [update, 'recv_total']]) {
    const reserve = route.indexOf(`readback = recovery_alloc_loader_buffer(${size})`);
    const firstWrite = route.indexOf('recovery_install_chainloader_fit(');
    if (route === migration) assert.ok(firstWrite < route.indexOf('recovery_write_sbe1v1k_gpt('));
    assert.ok(route.indexOf('recovery_loader_supports(') > 0 && route.indexOf('recovery_loader_supports(') < reserve);
    assert.ok(reserve > 0 && reserve < firstWrite, 'reserve loader readback before GPT or erase');
    assert.match(route.slice(reserve, firstWrite), /if \(!readback\)[^}]*-ENOMEM/);
    assert.match(route.slice(firstWrite), /recovery_install_chainloader_fit\([^;]+, readback\);[\s\S]*free\(readback\);/);
  }
  assert.match(src, /recovery_alloc_loader_buffer\(size_t size\)[^{]*\{\s*return memalign\(ARCH_DMA_MINALIGN, ALIGN\(size, 512\)\);/);
  assert.doesNotMatch(install, /memalign\(|free\(readback\)/);
  for (const gate of ['part.start != layout->uboot_start', 'part.size != layout->uboot_size', 'blksz != 512'])
    assert.ok(install.includes(gate) && install.indexOf(gate) < install.indexOf('recovery_mmc_erase_resolved('));
  assert.match(install, /blk_dwrite[\s\S]*blk_dread[\s\S]*memcmp\(readback, fit, fit_size\)[\s\S]*recovery_validate_chainloader_fit\(readback/);
  const source = src.split('static int recovery_backup_source_from_partition(')[1].split('\n}')[0];
  // A loose profile probe is not proof that p30 is empty. Never hide an actual p30.
  const slot = source.indexOf('if (ret && active_sbe1v1k_layout == RECOVERY_SBE1V1K_LAYOUT_EXPANDED && number == 30)');
  assert.ok(source.indexOf('part_get_info(desc, number, &part)') > 0 && slot > source.indexOf('part_get_info(desc, number, &part)'));
  assert.match(source.slice(slot), /return recovery_check_empty_p30\(desc\);/);
  const hole = src.split('static int recovery_check_empty_p30(')[1].split('\n}')[0];
  assert.match(hole, /recovery_read_primary_gpt\(false, &device, &buf\)[\s\S]*device != desc[\s\S]*memchr_inv\(&entries\[29\], 0, sizeof\(\*entries\)\)[\s\S]*-EIO : -ENOENT/);
  assert.doesNotMatch(hole, /recovery_read_sbe1v1k_map|blk_dwrite|blk_derase/);
  const primary = src.split('static int recovery_read_primary_gpt(')[1].split('\n}')[0];
  assert.match(primary, /blk_dread\(desc, 0, 34, buf\) != 34[\s\S]*slots > 128[\s\S]*is_valid_gpt_buf\(desc, buf\)/);
  assert.match(hole, /le32_to_cpu\(header->num_partition_entries\) <\s+recovery_partition_count\(RECOVERY_SBE1V1K_LAYOUT_EXPANDED\)/);
  assert.match(hole, /if \(ret\)\s*return -EIO;[\s\S]*free\(buf\);\s*return ret;/);
  const strict = src.split('static int recovery_read_sbe1v1k_map(')[1].split('\n}')[0];
  assert.match(strict, /recovery_read_primary_gpt\(factory,[\s\S]*expanded && slot == 29[\s\S]*memchr_inv\(entry, 0,[\s\S]*entry->partition_name\[j\].*!= name\[j\]/);
  assert.match(source, /part_get_info\([\s\S]*if \(ret \|\| !part.size\)\s*return number <= recovery_partition_count\(active_sbe1v1k_layout\) \? -EIO : -ENOENT;/);
  const count = src.split('static int recovery_partition_count(')[1].split('\n}')[0];
  for (const layout of ['mainline', 'large']) {
    const cases = count.split(`case RECOVERY_SBE1V1K_LAYOUT_${layout.toUpperCase()}:`)[1];
    assert.equal(cases.split('return ')[1].split(';')[0], `26 + ARRAY_SIZE(sbe1v1k_${layout}_tail)`);
  }
  assert.match(src, /recovery_backup_source_from_partition\(desc, p, source, factory\);\s*if \(!ret\)\s*return 1;\s*if \(ret != -ENOENT\)\s*return ret;/);
  const list = src.split('static int recovery_open_partitions(')[1].split('\n}')[0];
  assert.match(list, /recovery_backup_next_source[\s\S]*EMMC_HWPART_DEFAULT[\s\S]*if \(ret < 0\)\s*return recovery_http_error\(file, "503 Service Unavailable"[\s\S]*200 OK/);
  const download = src.split('static int recovery_open_backup(')[1].split('\n}')[0];
  for (const route of [list, download])
    assert.match(route, /u8 \*factory = NULL;[\s\S]*&factory\)[\s\S]*free\(factory\);/);
  assert.match(source, /if \(!\*factory\) \{\s*ret = recovery_read_sbe1v1k_map\(active_sbe1v1k_layout, &device, factory, false\);\s*if \(ret \|\| device != desc\)\s*return -EIO;/);
  assert.equal(source.match(/recovery_read_sbe1v1k_map\(/g).length, 1);
  assert.match(src, /recv_off != recv_total[\s\S]*flash_request = -1;/);
  const macros = new Map([...src.matchAll(/^#define (RECOVERY_\w+)\s+(\S+)/gm)].map(m => [m[1], m[2]]));
  const value = key => parseInt(macros.get(key) || key, 10);
  for (const [layout, rows] of [['mainline', partitions()], ['large', largeRows()], ['expanded', expandedRows()]]) {
    const tail = src.split(`sbe1v1k_${layout}_tail[] = {`)[1].split('};')[0];
    const entries = [...tail.matchAll(/\{\s*"([\w:]+)",\s*(\w+),\s*(\w+),\s*([\w"-]+)\s*\}/g)];
    if (layout === 'expanded') {
      assert.equal(macros.get('RECOVERY_SBE1V1K_ARCHIVE'), '"stock_hlos"');
      assert.equal(entries.length, 8);
      assert.match(tail, /rootfs_data[^}]+},\s*\{ 0 \},/);
      assert.deepEqual(rows.filter(p => p.number >= 36), partitions().filter(p => p.number >= 36));
    } else assert.equal(entries.length, rows.length - 28);
    for (const [i, [, name, start, blocks, guid]] of entries.entries()) {
      const row = rows[i + 28];
      assert.deepEqual([name, value(start), value(blocks)],
        [row.name, row.start, layout !== 'expanded' && i === entries.length - 1 ? 0 : row.blocks]);
      assert.match(macros.get(guid) || guid, /^"[A-F0-9]{8}(?:-[A-F0-9]{4}){3}-[A-F0-9]{12}"$/);
    }
  }
}

const expandedInfo = {layout: 'expanded', kernel_pad: 32 * MiB, firmware_max: 545 * MiB};
function expandedRows() {
  const rows = partitions().filter(p => p.number !== 30);
  const resized = {25:['stock_hlos',7], 27:['rootfs',512], 28:['0:HLOS',32], 29:['rootfs_data',1024], 35:['usr_app',724]};
  let start = 34;
  for (const p of rows.slice(2)) {
    if (resized[p.number]) {
      const [name, mib] = resized[p.number];
      Object.assign(p, {name, blocks: mib * 2048, size: mib * MiB});
    }
    p.start = start;
    start += p.blocks;
  }
  assert.equal(rows.find(p => p.number === 40).start, 5201954);
  return rows;
}
async function checkExpanded() {
  const info = expandedInfo;
  for (const control of [board, board + pin, board + dual, spectrum]) {
    const p = await page(info, expandedRows());
    await p.select(image(control), 'third-party.bin');
    assert.equal(p.get('upload-button').disabled, false, p.get('file-help').textContent);
    flashFirmware(p);
    assert.equal(p.posts[0].url, '/action/prepare/firmware?format=tar&profile=expanded&board=askey_sbe1v1k');
  }
  const wide = await page(info, expandedRows());
  await wide.select(image(board, squashfs(), Buffer.concat([fit(), Buffer.alloc(7 * MiB)])));
  assert.equal(wide.get('upload-button').disabled, false, wide.get('file-help').textContent);
  // Exercise the actual limit checks without allocating a half-GiB Blob in CI.
  const ctx = wide.context;
  ctx.firmwareInfo = {...ctx.firmwareInfo, kernel:32*MiB, root:512*MiB};
  ctx.selectedFile = {size:545*MiB};
  assert.equal(ctx.fileError(), '');
  ctx.firmwareInfo.root++;
  assert.match(ctx.fileError()[1], /512 MiB/);
  ctx.firmwareInfo.root--;
  ctx.selectedFile.size++;
  assert.ok(ctx.fileError() && !wide.posts.length);
  // A renamed P41 locks writes, not a read-only P40 download past the P30 hole.
  const locked = await page({...info, install_block:'gpt', boot_ready:0, firmware_locked:1},
    expandedRows().map(p => p.number === 41 ? {...p, name:'vendor_tail'} : p));
  const picker = locked.visible('partition-select'), urls = [], doc = locked.context.document;
  picker.value = 'partition-40'; picker.emit('change');
  doc.body = {appendChild() {}, removeChild() {}};
  doc.createElement = () => ({style: {}, click() { urls.push(this.href); }});
  locked.visible('backup-button').emit('click');
  assert.deepEqual(urls, ['/backup/partition-40.bin']);
  assert.ok(locked.get('upload-button').disabled && !locked.posts.length);
  const stale = expandedRows();
  stale.splice(stale.findIndex(p => p.number === 31), 0, partitions().find(p => p.number === 30));
  for (const parts of [partitions(), largeRows(), stale,
                        expandedRows().map(p => p.number === 25 ? {...p, name:'0:HLOS'} : p),
                        expandedRows().map(p => p.number === 28 ? {...p, name:'kernel'} : p),
                        expandedRows().filter(p => p.number !== 42),
                        expandedRows().map(p => p.number === 42 ? {...p, start:p.start+1} : p)]) {
    const p = await page(info, parts);
    await p.select(image());
    assert.ok(p.get('upload-button').disabled && !p.posts.length);
  }
  const p = await page(info, expandedRows());
  await p.select(image(board + pin.replace('mainline', 'large')));
  assert.ok(p.get('upload-button').disabled && !p.posts.length);
}
async function checkLarge() {
  await checkExpanded();
  checkNativeLayouts();
  const largeQuery = '?format=tar&profile=large&board=askey_sbe1v1k';
  for (const bad of ['chainloader', 'kernel', 'rootfs', 'rootfs_data', '0:HLOS', '0:HLOS_1']) {
    const parts = largeRows(); parts.find(row => row.name === bad).start++;
    const p = await page(largeInfo, parts);
    await p.select(image());
    assert.equal(p.get('upload-button').disabled, true, bad);
  }
  const recovery = await page({...largeInfo, boot_sha256: ''}, largeRows());
  for (const control of [board, board + pin.replace('mainline', 'large')]) {
    const p = await page(largeInfo, largeRows());
    await p.select(image(control), 'renamed');
    assert.equal(p.get('upload-button').disabled, false, p.get('file-help').textContent);
    p.get('upload-button').emit('click');
    if (control === board) {
      assert.ok(p.get('confirm-update').open && !p.posts.length);
      assert.match(p.get('confirm-target').textContent, /大分区.*清除系统和配置/);
      assert.ok(p.get('confirm-risk').hidden);
      p.get('cancel-update').emit('click');
      assert.equal(p.posts.length, 0);
      p.get('upload-button').emit('click');
    }
    assert.equal(p.posts.length, 0);
    p.get('confirm-write').emit('click');
    assert.equal(p.posts[0].url, '/action/prepare/firmware' + largeQuery);
  }
  for (const control of [board + pin, board + dual + pin, board + dual + dual]) {
    await recovery.select(image(control));
    assert.equal(recovery.get('upload-button').disabled, true);
  }
  await recovery.select(image());
  assert.equal(recovery.get('upload-button').disabled, false);
  flashFirmware(recovery);
  assert.equal(recovery.posts[0].url, '/action/prepare/firmware' + largeQuery);
  recovery.prepared();
  recovery.posts[0].emit('load'); await flush();
  assert.equal(recovery.posts[1].url, '/upload/firmware' + largeQuery + '&id=' + recovery.status.update_id);
}

function flashFirmware(p) {
  const before = p.posts.length;
  p.get('upload-button').emit('click');
  assert.equal(p.posts.length, before, 'never prepare before confirmation');
  assert.equal(!!p.get('confirm-update').open, !p.get('upload-button').disabled);
  p.get('confirm-write').emit('click');
}

async function checkSafety() {
  for (const [state, recover] of [[{boot_ready: 0}, false], [{boot_sha256: ''}, true],
    [{boot_ready: undefined}, false], [{boot_ready: 0, boot_sha256: 'invalid'}, false]]) {
    const p = await page(state, partitions(), '#layout');
    assert.deepEqual(p.nav.map(b => b['data-view']), ['firmware', 'uboot', 'backup']);
    assert.equal(p.context.activeView, 'firmware');
    await p.select(image());
    flashFirmware(p);
    assert.equal(p.posts.length, Number(recover), 'verify boot capability before POST');
    if (!recover) assert.match(p.get('file-help').textContent, /刷机助手/, 'guide blocked firmware recovery');
  }
  const failures = [];
  async function refuse(label, rows, file, info = {}) {
    const p = await page(info, rows);
    await p.select(file);
    const action = p.get('upload-button');
    action.emit('click');
    if (!action.disabled || p.posts.length) failures.push(label);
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
  await refuse('stale API', partitions(), image(), {sbe_api: 3});
  const valid = Buffer.from(await image().arrayBuffer());
  const raw = Buffer.concat([fit(), Buffer.alloc(4096), squashfs()]);
  const metadata = Buffer.concat([Buffer.alloc(8), Buffer.from('{"supported_devices":["askey,sbe1v1k"]}')]);
  await refuse('same board, raw FIT + SquashFS', partitions(), new Blob([fwtool(raw, 1, metadata)]));
  const signed = fwtool(valid, 0, Buffer.from('signature'));
  const p = await page();
  await p.select(new Blob([signed]));
  assert.equal(p.get('upload-button').disabled, false, 'metadata with signature trailer');
  function flipped(data, offset) {
    const copy = Buffer.from(data);
    copy[offset] ^= 1;
    return new Blob([copy]);
  }
  const wrong = Buffer.from(valid.subarray(0, -16));
  wrong[wrong.lastIndexOf('askey,sbe1v1k')] = 120;
  const size = valid.readUInt32BE(valid.length - 4);
  await refuse('wrong metadata', partitions(), new Blob([fwtool(wrong.subarray(0, valid.length - size), 1,
    wrong.subarray(valid.length - size))]));
  const malformed = Buffer.from(await spectrumImage().arrayBuffer());
  // The last checksum byte is padding, not part of the checksum itself.
  malformed[155] = 49;
  await refuse('junk after tar checksum', partitions(), new Blob([malformed]));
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

// Ambiguous activity blocks a clean refusal, but is not measured progress.
async function checkFirstSample(p, erase, digest = '') {
  await flush();
  const count = digest ? 1 : 2;
  assert.equal(p.posts.length, count);
  const xhr = p.posts[count - 1], size = p.context.selectedFile.size;
  xhr.upload.emit('progress', {lengthComputable: true, loaded: 1, total: 4});
  const detail = p.get('progress-detail').textContent, deadline = [...p.deadlines];
  await p.advance(80000);
  const valid = {update_sha256: digest, prepared: 0, phase: 1, in_progress: 1, write_total: size,
    erase_total: erase, total: erase + size, erase_done: 10, done: 10};
  for (const fault of [{erase_total: erase + 1}, {done: 11}, {phase: 2}, {reboot: 1}]) {
    Object.assign(p.status, valid, fault);
    await p.timers[500](); await flush();
    assert.equal(p.get('upload-percent').textContent, '25%');
    assert.equal(p.get('progress-detail').textContent, detail);
    assert.deepEqual([...p.deadlines], deadline);
  }
  xhr.upload.emit('progress', {lengthComputable: true, loaded: 2, total: 4});
  await p.advance(11000);
  assert.equal(p.get('upload-percent').textContent, '50%');
  Object.assign(p.status, valid, {reboot: 0});
  await p.timers[500](); await flush();
  assert.equal(p.get('upload-percent').textContent, '100%');
  assert.equal(p.get('progress-detail').textContent, '');
  assert.equal(p.get('state').textContent, '擦除中');
  assert.equal(p.posts.length, count);
}

// Exercise the exact published FIT in staging. Tiny headers only cover the browser preflight.
async function checkUpdate() {
  const name = 'SBE1V1K-Web-U-Boot.itb';
  const path = require('node:path');
  const file = process.argv[4] || (path.basename(process.argv[2]) === 'recovery.html' &&
    path.join(path.dirname(process.argv[2]), name));
  const bytes = file ? fs.readFileSync(file) : Buffer.concat([fit(512), Buffer.alloc(472)]);
  if (!file) bytes.write('yahuisme,sbe1v1k-web-uboot-v1\0expanded-v1\0', 76);
  const digest = require('node:crypto').createHash('sha256').update(bytes).digest('hex');
  const ready = {boot_sha256: '', web_update: 1};
  async function select(p, data = bytes) {
    await p.select(new Blob([data]), name);
    return p.visible('upload-button');
  }
  const partial = await page(ready, partitions(), '#uboot');
  (await select(partial)).emit('click'); partial.get('confirm-write').emit('click');
  await checkFirstSample(partial, 1000, digest);
  const old = Buffer.from(bytes);
  const capability = old.subarray(0, 4096).indexOf('expanded-v1\0');
  assert.ok(capability > 0);
  old[capability] = 0;
  const expanded = await page({...ready, ...expandedInfo}, expandedRows(), '#uboot');
  assert.ok((await select(expanded, old)).disabled && !expanded.posts.length);
  // An update selected before device detection must follow the live layout.
  const detecting = await page({...ready, ...expandedInfo, u_boot: ''}, expandedRows(), '#uboot');
  const update = await select(detecting, old);
  detecting.info.u_boot = about.u_boot;
  await detecting.timers[1000]();
  assert.equal(detecting.context.activeLayout, 'expanded');
  update.emit('click'); detecting.get('confirm-write').emit('click');
  assert.ok(update.disabled && !detecting.posts.length, 'old FIT became eligible on Expanded');
  assert.equal((await select(detecting)).disabled, false);
  const hidden = await page(ready, partitions(), '#uboot');
  (await select(hidden)).emit('click');
  hidden.nav[2].emit('click');
  assert.ok(!hidden.get('confirm-update').open);
  hidden.info.install_block = 'env_crc'; await hidden.timers[1000]();
  hidden.info.install_block = ''; await hidden.timers[1000]();
  hidden.nav[1].emit('click');
  hidden.get('upload-button').emit('click'); hidden.get('confirm-write').emit('click');
  assert.equal(hidden.context.selectedFile, null);
  assert.equal(hidden.context.updateDigest, '');
  assert.ok(hidden.get('upload-button').disabled && !hidden.posts.length);
  const lost = await page(ready, partitions(), '#uboot');
  assert.equal((await select(lost, old)).disabled, false);
  for (const size of [0, 55, 56, 63, 64, 65, 4 * MiB]) {
    const input = new Uint8Array(size).fill(0xa5);
    assert.equal(lost.context.updateSha256(input.buffer),
      require('node:crypto').createHash('sha256').update(input).digest('hex'), `SHA-256: ${size} bytes`);
  }
  const action = await select(lost);
  assert.equal(action.disabled, false, 'selecting an ITB alone should enable update');
  action.emit('click'); lost.get('confirm-write').emit('click');
  lost.posts[0].emit('error'); lost.finished(1);
  lost.status.update_sha256 = digest; delete lost.status.update_id;
  await flush(); await lost.timers[500](); await flush(); await lost.advance(91000);
  assert.match(lost.visible('view-title').textContent, /未确认/);
  assert.doesNotMatch(lost.get('view-copy').textContent, /恢复网卡/);
  assert.equal(lost.posts.length, 1);
  for (const event of ['error', 'silent', 'empty']) {
    const p = await page(ready, partitions(), '#uboot');
    (await select(p)).emit('click'); p.get('confirm-write').emit('click');
    const id = p.status.update_id;
    p.finished(1); p.status.update_sha256 = digest; p.status.update_id = 'stale';
    if (event === 'error') p.posts[0].emit(event);
    if (event === 'empty') { p.posts[0].responseText = ''; p.posts[0].emit('load'); }
    await flush();
    assert.ok(p.timers[500], 'keep checking after a lost update receipt');
    await p.timers[500](); await flush();
    assert.doesNotMatch(p.get('view-title').textContent, /完成/);
    p.status.update_id = id;
    await p.timers[500](); await flush();
    assert.equal(p.get('view-title').textContent, 'Web U-Boot 更新完成');
    assert.match(p.get('view-copy').textContent, /自动重启.*网卡.*原设置.*原管理地址/);
    assert.equal(p.posts.length, 1);
  }
  for (const [state, rows] of [[ready, partitions()], [{...ready, ...expandedInfo}, expandedRows()], [{...ready, ...largeInfo}, largeRows()],
                               [{...ready, ...lockedQwrt}, partitions()]]) {
    const p = await page(state, rows, '#uboot');
    const save = p.visible('backup-boot'), urls = [], doc = p.context.document;
    doc.body = {appendChild() {}, removeChild() {}};
    const create = doc.createElement;
    doc.createElement = () => ({style: {}, click() { assert.equal(this.download, ''); urls.push(this.href); }});
    const selected = await select(p);
    const original = p.context.selectedFile;
    p.nav[2].emit('click');
    const picker = p.visible('partition-select');
    picker.value = 'partition-20'; picker.emit('change');
    assert.match(p.visible('target-value').textContent, /P20.*ART/);
    assert.equal(p.context.selectedPartition().id, 'partition-20');
    p.nav[1].emit('click');
    assert.equal(p.context.selectedFile, original, 'read-only navigation must not require another ITB selection');
    assert.equal(p.context.updateDigest, digest);
    assert.ok(!p.get('confirm-update').open && !p.posts.length);
    const expectedSize = state.layout === 'large' ? /4 MiB/ : /32 MiB/;
    assert.match(p.visible('boot-note').textContent, expectedSize);
    assert.ok(p.get('source-note').hidden && p.get('power-note').hidden);
    assert.match(p.visible('warning-copy').textContent, /断电.*无法启动/);
    assert.match(p.visible('boot-note').textContent, /备份.*下载/);
    save.emit('click'); save.emit('click');
    doc.createElement = create;
    assert.deepEqual(urls, [`/backup/partition-${state.layout === 'large' ? 27 : 40}.bin`]);
    assert.ok(save.disabled && selected.disabled);
    const snapshot = p.context.selectedFile;
    p.get('lang-en').emit('click');
    assert.equal(p.get('view-title').textContent, 'Update Web U-Boot');
    assert.match(p.visible('status-message').textContent, /download/);
    assert.ok(save.disabled && selected.disabled && p.context.backupPending);
    assert.equal(p.context.selectedFile, snapshot);
    p.get('lang-zh').emit('click');
    p.info.backup_active = 1;
    await p.advance(1100); await p.timers[1000]();
    selected.emit('click'); p.get('confirm-write').emit('click');
    assert.ok(save.disabled && selected.disabled && !p.posts.length);
    p.info.backup_active = 0; await p.timers[1000]();
    assert.ok(!save.disabled && !selected.disabled && p.context.selectedFile);
    const button = selected;
    assert.equal(p.context.updateDigest, digest);
    assert.equal(button.disabled, false, p.get('file-help').textContent);
    assert.equal(p.get('file-input').accept, '.itb');
    button.emit('click');
    assert.ok(p.get('confirm-update').open);
    p.visible('dialog-en').emit('click');
    assert.match(p.visible('confirm-risk').textContent, /backup.*rollback/i);
    assert.match(p.visible('boot-note').textContent, expectedSize);
    assert.match(p.visible('file-help').textContent, /origin|source/i);
    assert.doesNotMatch(p.get('confirm-risk').textContent, /CDT/);
    assert.match(p.get('confirm-target').textContent, /P(27|40).*system/);
    p.get('dialog-zh').emit('click');
    assert.equal(p.posts.length, 0);
    p.get('confirm-update').close();
    assert.equal(p.posts.length, 0);
    button.emit('click'); p.get('confirm-write').emit('click');
    button.emit('click'); p.get('confirm-write').emit('click');
    assert.equal(p.posts.length, 1);
    assert.match(p.status.update_id, /^[a-f0-9]{16}$/);
    assert.equal(p.posts[0].url, `/upload/uboot?layout=${p.info.layout}&sha256=${digest}&id=${p.status.update_id}`);
    assert.deepEqual(Buffer.from(await p.posts[0].body.arrayBuffer()), bytes);
    p.finished(1); p.posts[0].emit('load'); await flush();
    assert.doesNotMatch(p.get('view-title').textContent, /完成/);
    p.status.update_sha256 = digest; p.status.write_done--;
    await p.timers[500](); await flush();
    assert.doesNotMatch(p.get('view-title').textContent, /完成/);
    p.status.write_done++; await p.timers[500](); await flush();
    assert.equal(p.get('view-title').textContent, 'Web U-Boot 更新完成');
    assert.doesNotMatch(p.get('view-copy').textContent, /192\.168\.8\.1/);
  }
  for (const info of [{web_update: 0}, {web_update: undefined}, {boot_ready: 0}, {firmware_locked: 1},
                      {boot_sha256: 'a'.repeat(64)}, {layout: 'qwrt'}, largeInfo]) {
    const p = await page({...ready, ...info}, partitions(), '#uboot');
    const button = await select(p); button.emit('click');
    assert.ok(button.disabled && !p.posts.length && !p.get('confirm-update').open);
  }
  const conflict = await page(ready, largeRows(), '#backup');
  conflict.info.u_boot = '';
  await conflict.timers[1000]();
  Object.assign(conflict.info, largeInfo, {u_boot: about.u_boot});
  await conflict.timers[1000]();
  conflict.context.setView('uboot');
  const blocked = await select(conflict);
  blocked.emit('click');
  assert.ok(blocked.disabled && !conflict.get('confirm-update').open && !conflict.posts.length,
    'known GPT conflicts with /about: keep update locked across reconnect');
  const p = await page(ready, partitions(), '#uboot');
  let finish;
  const pending = p.select({size: bytes.length, arrayBuffer: () => new Promise(resolve => { finish = resolve; })}, name);
  assert.ok(p.visible('upload-button').disabled);
  await select(p);
  finish(new ArrayBuffer(0)); await pending;
  assert.equal(p.context.updateDigest, digest);
  for (const blob of [image(), fit(), bytes.subarray(0, -1), Buffer.alloc(4 * MiB + 1)])
    assert.ok((await select(p, blob)).disabled);
  assert.equal(p.context.updateDigest, '');
  (await select(p)).emit('click');
  p.info.boot_ready = 0; await p.timers[1000]();
  p.get('confirm-write').emit('click'); assert.equal(p.posts.length, 0);
  p.context.setView('firmware'); assert.equal(p.get('file-input').accept, '');
  assert.equal(p.context.selectedFile, null);
  for (const fault of ['reject', 'late', 'missing', 'erase', 'contradiction']) {
    const q = await page(ready, partitions(), '#uboot');
    (await select(q)).emit('click'); q.get('confirm-write').emit('click');
    if (fault === 'late') await q.advance(91000);
    if (fault === 'missing') q.posts[0].responseText = 'other';
    Object.assign(q.status, {phase: fault === 'erase' ? -1 : -2, error: 1, write_done: 0, erase_done: 0, update_sha256: digest});
    if (fault === 'erase') Object.assign(q.status, {erase_total: 1000, write_total: bytes.length, total: 1000 + bytes.length});
    if (fault === 'contradiction') Object.assign(q.status, {phase: -1, reboot: 1});
    q.posts[0].emit('load'); await flush();
    if (fault === 'erase') {
      assert.match(q.visible('view-title').textContent, /写入失败/);
      assert.match(q.visible('status-message').textContent, /可能.*勿刷新.*重试/);
      q.get('lang-en').emit('click');
      assert.match(q.visible('status-message').textContent, /may have changed.*not reboot.*do not.*retry/i);
      q.get('confirm-write').emit('click');
    } else assert.match(q.get('view-title').textContent, fault === 'reject' || fault === 'missing' ? /未写入/ : /未确认/);
    assert.equal(q.posts.length, 1);
  }
}

async function checkPreparation() {
  async function begin() {
    const p = await page();
    await p.select(image());
    flashFirmware(p);
    assert.equal(p.posts.length, 1);
    assert.match(p.visible('status-message').textContent, /未上传.*未写入/);
    return p;
  }
  function locked(p) {
    let warned = false;
    p.context.window.emit('beforeunload', {preventDefault() { warned = true; }});
    assert.ok(warned && p.get('upload-button').disabled);
    p.get('upload-button').emit('click');
    assert.equal(p.posts.length, 1);
  }
  for (const event of ['error', 'timeout', 'bad-ack', 'silent', 'no-ready']) {
    const p = await begin(), post = p.posts[0], snapshot = p.context.selectedFile;
    if (event === 'no-ready') { post.emit('load'); await flush(); }
    p.prepared();
    if (event === 'silent' || event === 'no-ready') await p.advance(91000);
    else if (event === 'bad-ack') { post.responseText = 'bad'; post.emit('load'); }
    else post.emit(event);
    await flush();
    assert.match(p.visible('view-title').textContent, /准备/);
    assert.match(p.visible('status-message').textContent, /未上传/);
    assert.ok(p.timers[500] && p.reads.includes('/status'), event);
    post.responseText = 'OK'; post.emit('load');
    await p.advance(120000); await p.timers[500](); await flush();
    locked(p); // A lost receipt cannot authorize even a matching RAM reservation.
    Object.assign(p.status, {phase: -2, prepared: 0, error: 1});
    const before = p.reads.length;
    await p.timers[500](); await flush();
    assert.deepEqual(p.reads.slice(before), ['/status', '/partitions', '/about']);
    const retry = p.visible('upload-button');
    assert.ok(!retry.disabled && !p.timers[500] && p.nav.every(b => !b.disabled));
    assert.equal(p.context.selectedFile, snapshot);
    assert.match(p.visible('status-message').textContent, /未上传.*未写入.*重试/);
    p.get('lang-en').emit('click');
    assert.match(p.visible('status-message').textContent, /not uploaded.*nothing written.*retry/i);
    assert.equal(p.posts.length, 1);
    flashFirmware(p); retry.emit('click');
    assert.equal(p.posts.length, 2);
    assert.equal(p.posts[1].url, post.url);
    p.status.error = 0; p.prepared(); post.emit('load'); await flush();
    assert.equal(p.posts.length, 2, 'late acknowledgement cannot own retry');
    p.posts[1].emit('load'); await flush();
    assert.equal(p.posts[2].body, snapshot);
  }
  // Browser history can move even though the busy panel rejects navigation.
  for (const hash of ['#backup', '#uboot']) {
    const p = await begin(), snapshot = p.context.selectedFile;
    p.context.location.hash = hash;
    p.context.window.emit('hashchange');
    assert.equal(p.context.activeView, 'firmware');
    Object.assign(p.status, {phase: -2, error: 1});
    p.posts[0].emit('error'); await flush();
    await p.timers[1000]();
    assert.equal(p.context.location.hash, '#firmware');
    assert.equal(p.context.activeView, 'firmware');
    assert.equal(p.context.selectedFile, snapshot);
    assert.match(p.visible('status-message').textContent, /未上传.*未写入.*重试/);
    assert.equal(p.posts.length, 1);
  }
  // A device can become backup-only while reconciling a lost prepare response.
  const stopped = await begin();
  Object.assign(stopped.info, {install_block: 'env_crc', firmware_locked: 1, boot_ready: 0});
  stopped.posts[0].emit('error'); await flush();
  await stopped.timers[1000]();
  assert.equal(stopped.context.activeView, 'backup');
  assert.ok(stopped.nav[0].disabled && stopped.nav[1].disabled && !stopped.nav[2].disabled);
  assert.equal(stopped.visible('partition-select').disabled, false);
  assert.equal(stopped.context.location.hash, '#backup');
  assert.equal(stopped.context.location.replacements, 1);
  assert.equal(stopped.context.selectedFile, null);
  assert.equal(stopped.posts.length, 1);
  // A second disconnect during the final /about check must not erase the retry cue.
  const retryPage = await begin(), connected = retryPage.context.fetch;
  Object.assign(retryPage.status, {phase: -2, error: 1});
  retryPage.context.fetch = async url => url === '/about' ? {ok: false} : connected(url);
  retryPage.posts[0].emit('error'); await flush();
  assert.ok(retryPage.get('upload-button').disabled);
  retryPage.context.fetch = connected;
  await retryPage.timers[1000](); await retryPage.timers[1000]();
  assert.equal(retryPage.visible('state').textContent, '已停止');
  assert.match(retryPage.visible('status-message').textContent, /未上传.*未写入.*重试/);
  retryPage.get('upload-button').emit('click');
  assert.ok(retryPage.get('confirm-update').open);
  retryPage.get('cancel-update').emit('click');
  await retryPage.select(image());
  assert.doesNotMatch(retryPage.get('state').textContent, /已停止/);
  assert.equal(retryPage.posts.length, 1);

  const idle = await begin(), online = idle.context.fetch;
  // Phase zero alone also covers a queued prepare. Storage must be available.
  idle.context.fetch = async url => url === '/partitions' ? {ok: false, status: 409} : online(url);
  idle.posts[0].emit('error'); await flush(); locked(idle);
  idle.context.fetch = online;
  await idle.timers[500](); await flush();
  assert.equal(idle.visible('upload-button').disabled, false);
  assert.equal(idle.posts.length, 1);

  for (const fault of [{phase: 1}, {phase: 2, in_progress: 1}, {phase: 5}, {phase: -1, error: 1},
    {phase: -2, error: 1, total: 1}, {erase_total: 1}, {write_done: 1}, {erase_done: undefined},
    {update_id: 'foreign'}, {update_sha256: 'foreign'}, {ok: 1}, {reboot: 1}, {write_total: 1}]) {
    const p = await begin(), clean = {...p.status};
    Object.assign(p.status, fault);
    p.posts[0].emit('error'); await flush();
    Object.assign(p.status, clean);
    p.timers[500]?.(); await flush(); await p.advance(150000);
    locked(p);
  }
  const refused = await begin(), fetch = refused.context.fetch;
  Object.assign(refused.status, {phase: -2, error: 1});
  refused.context.fetch = async url => url === '/partitions' ? {ok: false, status: 503} : fetch(url);
  refused.posts[0].emit('load'); await flush();
  refused.context.fetch = fetch;
  refused.status.error = 0; refused.prepared();
  await refused.timers[500](); await flush();
  locked(refused); // No later reservation can undo a refusal of this request.

  for (const fault of [{total: 1}, {erase_total: 3000}, {update_id: 'foreign'}]) {
    const p = await begin();
    p.prepared(); p.posts[0].emit('load'); await flush();
    Object.assign(p.status, {phase: -2, error: 1, prepared: 0}, fault);
    p.posts[1].emit('load'); await flush(); await p.advance(91000);
    assert.match(p.visible('view-title').textContent, /未确认/);
    assert.equal(p.posts.length, 2);
  }
  const offline = await begin();
  offline.context.fetch = async () => { throw Error('offline'); };
  offline.posts[0].emit('error'); await flush(); await offline.advance(150000);
  assert.equal(offline.timers[500], undefined);
  assert.match(offline.visible('view-title').textContent, /准备.*未确认/);
  assert.doesNotMatch(offline.visible('status-message').textContent, /写入结果/);
  assert.match(offline.visible('status-message').textContent, /未上传.*未写入.*勿.*重试/);
  offline.get('lang-en').emit('click');
  assert.match(offline.visible('status-message').textContent, /not uploaded.*nothing written.*do not.*retry/i);
  locked(offline);
}

async function checkLanguages() {
  for (const [navigator, expected] of [
    [{language: 'ZH-hant-TW'}, 'zh-CN'], [{language: 'zh'}, 'zh-CN'],
    [{language: 'fr', languages: ['fr', 'zh']}, 'en'], [{languages: ['zh-HK']}, 'zh-CN'], [{}, 'en']
  ]) {
    const p = await page({}, partitions(), '#firmware', navigator);
    assert.equal(p.context.document.documentElement.lang, expected);
    assert.match(p.visible('warning-copy').textContent, expected === 'en' ? /rootfs_data.*undone/ : /rootfs_data.*不可回滚/);
    assert.match(p.visible('power-note').textContent, expected === 'en' ? /power.*Ethernet.*reboot/ : /断电.*拔线.*重启/);
    assert.match(p.visible('source-note').textContent, expected === 'en' ? /trusted.*CRC32.*origin/ : /可信.*CRC32.*来源/);
    assert.equal(p.get('source-note').parent, p.get('file-help').parent);
    assert.ok(p.get('boot-note').hidden);
    assert.equal(p.get('power-note').parent, p.get('upload-button').parent);
    assert.equal(p.visible('view-title').textContent, expected === 'en' ? 'Flash Firmware' : '刷入固件');
  }
  assert.ok(html.includes('<meta name="sbe-recovery" content="SBE1V1K">'));
  const p = await page({}, partitions(), '#firmware', {language: 'en-US'});
  const {get, context, nodes} = p;
  assert.equal(context.document.title, 'SBE1V1K Recovery Center');
  assert.equal(get('lang-en').getAttribute('aria-pressed'), 'true');
  assert.match(get('device-layout').textContent, /Mainline/);
  assert.match(get('source-note').textContent, /CRC32.*origin/);
  assert.doesNotMatch(html, /update-digest|SHA256SUMS|粘贴|Paste hash/);
  for (const el of nodes) {
    if (!el['data-lang']) assert.doesNotMatch(el.textContent + (el['aria-label'] || ''), /\p{Script=Han}/u, el.id);
  }
  let rejectRead;
  const pending = p.select({size: 512, arrayBuffer: () => new Promise((_, reject) => { rejectRead = reject; })});
  assert.match(get('file-help').textContent, /Checking/);
  get('lang-zh').emit('click');
  assert.match(get('file-help').textContent, /正在检查/);
  rejectRead(new Error('原始错误'));
  await pending;
  get('lang-en').emit('click');
  assert.match(get('file-help').textContent, /Cannot read file/);
  await p.select(new Blob(['bad']));
  assert.match(get('file-help').textContent, /incomplete/i);
  get('lang-zh').emit('click');
  assert.match(get('file-help').textContent, /不完整/);
  assert.ok(get('upload-button').disabled);
  const name = '刷入固件 <test>.bin';
  await p.select(image(board), name);
  const file = context.selectedFile, reads = p.reads.length;
  get('lang-en').emit('click');
  assert.equal(get('file-name').textContent, name);
  assert.match(p.visible('status-message').textContent, /layout/);
  assert.equal(get('state').getAttribute('data-tone'), 'review');
  get('upload-button').emit('click');
  assert.match(get('confirm-target').textContent, /Mainline.*0:HLOS.*cancel.*system/i);
  get('dialog-zh').emit('click');
  assert.equal(get('confirm-file').textContent, name);
  assert.match(get('confirm-target').textContent, /未声明布局/);
  assert.ok(get('confirm-update').open && !p.posts.length);
  get('dialog-en').emit('click');
  assert.equal(context.selectedFile, file);
  assert.equal(p.reads.length, reads);
  get('confirm-write').emit('click');
  p.prepared(); p.posts[0].emit('load'); await flush();
  p.posts[1].upload.emit('progress', {lengthComputable: true, loaded: 1, total: 2});
  const deadlines = [...p.deadlines], epoch = context.pollEpoch;
  get('lang-zh').emit('click');
  assert.equal(get('upload-percent').textContent, '50%');
  assert.match(get('state').textContent, /传输.*校验/);
  assert.match(p.visible('status-message').textContent, /上传.*不代表.*写入/);
  assert.ok(get('facts').hidden, 'do not show preflight limits during a write');
  assert.deepEqual([...p.deadlines], deadlines);
  assert.equal(context.pollEpoch, epoch);
  assert.equal(p.posts.length, 2);
  await p.advance(91000);
  get('lang-en').emit('click');
  assert.match(get('view-title').textContent, /unconfirmed/i);
  assert.match(p.visible('status-message').textContent, /may.*power.*refresh.*retry/i);
  assert.ok(context.busy && get('upload-button').disabled && !p.timers[500]);
  let warned = false;
  context.window.emit('beforeunload', {preventDefault() { warned = true; }});
  assert.ok(warned, 'unconfirmed write still warns on exit');
  const q = await page({install_block: 'env_crc'}, partitions(), '#uboot', {language: 'de'});
  assert.equal(q.get('view-title').textContent, 'Partition Backup');
  assert.equal(q.context.location.hash, '#backup');
  q.context.location.hash = '#firmware';
  q.context.window.emit('hashchange');
  assert.equal(q.context.location.hash, '#backup');
  assert.equal(q.context.activeView, 'backup');
  assert.match(q.get('device-layout').textContent, /CRC.*backup only/i);
  const picker = q.get('partition-select');
  picker.value = 'partition-40'; picker.emit('change');
  q.get('lang-zh').emit('click');
  assert.match(q.visible('backup-help').textContent, /下载.*大小.*33554432 字节/);
  q.get('lang-en').emit('click');
  assert.match(q.visible('backup-help').textContent, /download.*size.*33554432 bytes/i);
  assert.equal(picker.value, 'partition-40');
  assert.ok(q.nav[0].disabled && q.nav[1].disabled && !q.posts.length);
}

async function checkQwrt() {
  const p = await page(lockedQwrt);
  assert.ok(p.get('view-copy').hidden, 'show the unlock instruction instead of generic setup help');
  const flash = p.visible('upload-button');
  assert.match(p.visible('device-layout').textContent, /QWRT/);
  assert.equal(p.visible('target-value').textContent, '0:HLOS + rootfs');
  assert.match(p.visible('limit-value').textContent, /129/);
  assert.match(p.visible('file-help').textContent, /10 秒.*Reset.*5 次.*本次/);
  p.get('lang-en').emit('click');
  assert.match(p.visible('file-help').textContent, /Reset 5 times within 10 seconds.*session/);
  await p.select(spectrumImage({padding: 512}), 'renamed.bin');
  flashFirmware(p);
  assert.ok(flash.disabled && !p.posts.length);
  const before = p.reads.length;
  Object.assign(p.info, qwrt);
  await p.timers[1000]();
  assert.deepEqual(p.reads.slice(before), ['/about']);
  assert.ok(!flash.disabled && !p.posts.length);
  assert.match(p.visible('file-help').textContent, /no fwtool.*structure/i);
  assert.equal(p.get('state').textContent, 'Check compatibility');
  assert.notEqual(p.get('state').getAttribute('data-tone'), 'success');
  flash.emit('click');
  assert.match(p.visible('confirm-target').textContent, /QWRT.*0:HLOS.*system/);
  assert.match(p.visible('confirm-risk').textContent, /QWRT.*erase.*CDT.*boot/);
  p.get('dialog-zh').emit('click');
  assert.match(p.visible('confirm-risk').textContent, /擦除.*CDT.*无法启动/);
  Object.assign(p.info, lockedQwrt);
  await p.timers[1000]();
  assert.ok(flash.disabled && !p.get('confirm-update').open);
  p.get('confirm-write').emit('click');
  assert.equal(p.posts.length, 0);
  Object.assign(p.info, qwrt);
  await p.timers[1000]();
  flashFirmware(p);
  const query = '?format=tar&profile=qwrt&board=askey_sbe1v1k';
  assert.equal(p.posts[0].url, '/action/prepare/firmware' + query);
  p.prepared(); p.posts[0].emit('load'); await flush();
  assert.equal(p.posts[1].url, '/upload/firmware' + query + '&id=' + p.status.update_id);

  for (const invalid of [{qwrt_unlocked: undefined}, {qwrt_unlocked: '1'}, {qwrt_unlocked: 0},
                         {firmware_locked: 1}, {boot_ready: 0}, {rootarg: ''}, {kernel_pad: 32 * MiB}]) {
    const r = await page({...qwrt, ...invalid});
    await r.select(spectrumImage());
    flashFirmware(r);
    assert.ok(r.get('upload-button').disabled && !r.posts.length, JSON.stringify(invalid));
  }
  const q = await page(qwrt), main = await page(), large = await page(largeInfo, largeRows());
  const qwrtPin = pin.replace('mainline', 'qwrt');
  for (const [control, allowed] of [[spectrum, [q, main]], [spectrum + pin, [main]],
      [spectrum.replace('_', ',') + qwrtPin, [q]], [spectrum + pin.replace('mainline', 'large'), [large]]]) {
    for (const r of [q, main, large]) {
      await r.select(spectrumImage({control, vendor: 'askey', device: 'spectrum,sbe1v1k',
                                    order: ['', 'kernel', 'CONTROL', 'root']}));
      assert.equal(r.get('upload-button').disabled, !allowed.includes(r), `${r.info.layout}: ${control}`);
      if (allowed.includes(r)) assert.match(r.visible('file-help').textContent, /CRC32/);
    }
  }
  const changed = await page();
  await changed.select(spectrumImage());
  changed.get('upload-button').emit('click');
  assert.ok(changed.get('confirm-update').open && changed.get('confirm-risk').hidden);
  Object.assign(changed.info, qwrt);
  await changed.timers[1000]();
  changed.get('confirm-write').emit('click');
  assert.ok(!changed.get('confirm-update').open && !changed.posts.length, 'new profile needs new consent');
  const good = spectrumImage({device: 'askey,sbe1v1k'});
  await q.select(good);
  assert.equal(q.get('upload-button').disabled, false);
  const badCRC = Buffer.from(await good.arrayBuffer());
  badCRC[badCRC.length - 12] ^= 1;
  for (const bad of [image(board), image(), image(board + qwrtPin), spectrumImage({control: spectrum + dual}),
    spectrumImage({control: spectrum + qwrtPin + qwrtPin}), spectrumImage({control: spectrum + '\0'}),
    spectrumImage({device: 'spectrum,sbe1v1k-x'}), new Blob([badCRC]), good.slice(0, -1),
    new Blob([spectrumImage(), Buffer.alloc(512, 1)]), spectrumImage({order: ['kernel', 'kernel', 'CONTROL']}),
    spectrumImage({kernel: Buffer.concat([fit(), Buffer.alloc(7 * MiB)])})]) {
    await q.select(bad);
    flashFirmware(q);
    assert.ok(q.get('upload-button').disabled && !q.posts.length);
  }
  for (const bad of [spectrumImage({control: board, vendor: 'askey', order: ['', 'CONTROL', 'kernel', 'root']}),
    spectrumImage({control: board, device: 'askey,sbe1v1k'}),
    spectrumImage({control: board, vendor: 'askey', device: 'askey,sbe1v1k'}),
    spectrumImage({control: board, vendor: 'askey', order: ['', 'CONTROL', 'kernel', 'root'], device: 'spectrum,sbe1v1k'})]) {
    await main.select(bad);
    assert.equal(main.get('upload-button').disabled, true, 'Askey rules must not be relaxed');
  }
  const retry = await page(qwrt);
  await retry.select(good);
  flashFirmware(retry);
  Object.assign(retry.status, {phase: -2, error: 1});
  retry.posts[0].emit('load'); await flush();
  assert.equal(retry.visible('upload-button').disabled, false, 'QWRT still matches Mainline GPT on refusal');
}

async function checkCompatibility() {
  const p = await page();
  for (const head of [fit(), squashfs()]) {
    await p.select(new Blob([head, Buffer.alloc(8192)]));
    assert.match(p.visible('file-help').textContent, /FIT.*RAW.*sysupgrade tar/);
    assert.ok(p.get('upload-button').disabled && !p.posts.length);
  }
  await p.select({size: 129 * MiB + 1, arrayBuffer() { assert.fail('read oversized file'); }});
  assert.match(p.visible('file-help').textContent, /整包.*大分区/);
  await p.select(image(board));
  const ctx = p.context;
  assert.equal(ctx.fileError(), '');
  ctx.firmwareInfo.kernel = 7 * MiB + 1;
  assert.match(ctx.fileError()[0], /内核.*7 MiB.*大分区/);
  ctx.firmwareInfo.kernel--;
  ctx.firmwareInfo.root = 122 * MiB + 1;
  assert.match(ctx.fileError()[1], /root.*122 MiB.*Expanded/i);
  ctx.firmwareInfo.root = 512 * MiB + 1;
  assert.doesNotMatch(ctx.fileError()[0], /大分区/);
  ctx.validateFile();
  assert.ok(p.get('upload-button').disabled && !p.posts.length);

  // Board-only archives: replay the measured kernel/root lengths offline, or supply real images.
  const samples = [
    ['openwrt-qualcommbe-ipq95xx-askey_sbe1v1k-squashfs-sysupgrade.bin', 6113540, 11010048],
    ['immortalwrt-qualcommbe-ipq95xx-askey_sbe1v1k-squashfs-sysupgrade.bin', 6237832, 13434880],
    ['qualcommbe-ipq95xx-askey_sbe1v1k-squashfs-sysupgrade-VIKINGYFY-owrt-none-26.12.28-02.27.59.bin', 6012088, 58130432]
  ];
  const paths = process.argv.slice(5);
  for (const [name, kernel, root] of paths.length ? paths.map(path => [path]) : samples) {
    const file = paths.length ? new Blob([fs.readFileSync(name)]) : image(board,
      Buffer.concat([squashfs(root)], root), Buffer.concat([fit(kernel)], kernel));
    for (const view of [await page(), await page(expandedInfo, expandedRows())]) {
      await view.select(file, require('node:path').basename(name));
      assert.equal(view.visible('upload-button').disabled, false, name);
      assert.equal(view.get('state').getAttribute('data-tone'), 'review');
      assert.match(view.visible('status-message').textContent, /未声明布局.*启动.*升级/);
      assert.ok(!view.posts.length);
      flashFirmware(view);
      assert.equal(view.posts[0].url, `/action/prepare/firmware?format=tar&profile=${view.info.layout}&board=askey_sbe1v1k`);
    }
  }
}

async function checkBackupNavigation() {
  // A disconnect discards the menu, not the fact that this page saw a different GPT.
  const rows = partitions(), reconnect = await page({}, rows);
  await reconnect.select(image());
  reconnect.get('upload-button').emit('click');
  assert.ok(reconnect.get('confirm-update').open);
  reconnect.info.u_boot = '';
  await reconnect.timers[1000]();
  assert.ok(!reconnect.get('confirm-update').open);
  rows.splice(0, rows.length, ...expandedRows());
  Object.assign(reconnect.info, expandedInfo, {u_boot: about.u_boot});
  await reconnect.timers[1000]();
  await reconnect.timers[1000]();
  flashFirmware(reconnect);
  assert.ok(reconnect.get('upload-button').disabled && !reconnect.posts.length, 'changed GPT after disconnect');
  reconnect.nav[2].emit('click');
  const current = reconnect.visible('partition-select');
  current.value = 'partition-28'; current.emit('change');
  assert.match(reconnect.visible('target-value').textContent, /P28.*0:HLOS/);
  assert.ok(!reconnect.visible('backup-button').disabled);

  // Factory compact and gap have the same extents but different download numbers.
  const gap = partitions().filter(p => p.number !== 26);
  const compact = gap.map(p => p.number >= 27 ? {...p, number: p.number - 1,
    id: `partition-${p.number - 1}`, path: `/backup/partition-${p.number - 1}.bin`} : p);
  // P39 is rsvd_2 on OEM compact, but rsvd_1 on Mainline and Expanded.
  for (const [info, stale, live, boot] of [
    [{factory_source: 'compact'}, gap, compact, 39], [{factory_source: 'gap'}, compact, gap, 40],
    [{factory_source: 'tail'}, compact, partitions(), 40], [about, compact, partitions(), 40],
    [expandedInfo, compact, expandedRows(), 40], [largeInfo, gap, largeRows(), 27],
    [expandedInfo, gap, expandedRows(), 40], [{layout: 'qwrt'}, compact, partitions(), 40]
  ]) {
    const inventory = stale.slice();
    const p = await page(info.factory_source ? {layout: 'factory', ...info, boot_ready: 0, firmware_locked: 1,
      kernel_pad: 0, firmware_max: 0, rootarg: '', uboot_part: ''} : info, inventory, '#backup');
    const menu = p.visible('partition-select'), backup = p.visible('backup-button');
    assert.ok(menu.disabled && backup.disabled && !p.context.partitions.length, info.factory_source || info.layout);
    inventory.splice(0, inventory.length, ...live);
    await p.timers[1000]();
    assert.ok(!menu.disabled && backup.disabled && p.context.partitionMismatch);
    menu.value = `partition-${boot}`; menu.emit('change');
    const part = live.find(row => row.number === boot);
    assert.equal(part.name, boot === 27 ? 'chainloader' : 'rsvd_2');
    assert.ok(p.visible('target-value').textContent.includes(part.name));
    const doc = p.context.document, downloads = [];
    doc.body = {appendChild() {}, removeChild() {}};
    doc.createElement = () => ({style: {}, click() { downloads.push(this.href); }});
    assert.ok(!backup.disabled);
    backup.emit('click');
    assert.deepEqual(downloads, [part.path]);
    assert.ok(p.get('upload-button').disabled && !p.posts.length);
  }

  // A local read can finish while the partition picker is active. It must not
  // replace its status or assume the selected partition is the bootloader.
  const delayed = await page();
  let resume;
  const reading = delayed.select({size: 1, arrayBuffer: () => new Promise(resolve => { resume = resolve; })});
  delayed.nav[2].emit('click');
  const picker = delayed.visible('partition-select');
  picker.value = 'partition-20'; picker.emit('change');
  const selected = delayed.visible('target-value').textContent;
  resume(new ArrayBuffer(1)); await reading;
  assert.equal(delayed.visible('target-value').textContent, selected);
  assert.ok(!delayed.visible('backup-button').disabled && !delayed.posts.length);
  delayed.nav[0].emit('click');
  assert.match(delayed.visible('file-help').textContent, /不完整/);
  const hiddenFile = await page();
  await hiddenFile.select(image());
  assert.equal(hiddenFile.get('upload-button').disabled, false);
  hiddenFile.context.setView('backup');
  Object.assign(hiddenFile.info, {install_block: 'gpt', boot_ready: 0, firmware_locked: 1});
  await hiddenFile.timers[1000]();
  assert.equal(hiddenFile.context.selectedFile, null, 'backup-only must discard even a hidden selection');
  Object.assign(hiddenFile.info, about, {install_block: ''});
  await hiddenFile.timers[1000]();
  hiddenFile.context.setView('firmware');
  flashFirmware(hiddenFile);
  assert.ok(hiddenFile.get('upload-button').disabled && !hiddenFile.posts.length);
}

async function checkChunkedFirmware() {
  const p = await page();
  const source = image(board + dual, Buffer.concat([squashfs()], 5 * MiB));
  let reads = 0;
  const file = {
    size: source.size,
    slice(start, end) {
      reads++;
      assert.ok(end - start <= 4 * MiB);
      return source.slice(start, end);
    }
  };
  await p.select(file);
  assert.ok(reads > 1 && !p.get('upload-button').disabled, 'bounded firmware snapshot');
  file.slice = () => assert.fail('must not reopen the original file');
  flashFirmware(p);
  p.prepared(); p.posts[0].emit('load'); await flush();
  assert.deepEqual(Buffer.from(await p.posts[1].body.arrayBuffer()), Buffer.from(await source.arrayBuffer()));
  const bad = await page();
  const corrupted = Buffer.from(await source.arrayBuffer());
  corrupted[4 * MiB] ^= 1;
  await bad.select(new Blob([corrupted]));
  assert.match(bad.get('file-help').textContent, /CRC32/);
  assert.ok(bad.get('upload-button').disabled && !bad.posts.length);
}

async function main() {
  await checkChunkedFirmware();
  await checkCompatibility();
  await checkBackupNavigation();
  assert.match(html, /id="status-message"[\s\S]*id="upload-button"/, 'show layout warnings before flash');
  await checkQwrt();
  await checkLanguages();
  const preview = await page();
  await preview.select(image(), 'my firmware.bin');
  preview.get('upload-button').emit('click');
  assert.equal(preview.posts.length, 0, 'declared layout still needs consent');
  assert.equal(preview.visible('confirm-file').textContent, 'my firmware.bin');
  assert.match(preview.visible('confirm-target').textContent, /默认.*0:HLOS.*清除系统和配置/);
  preview.get('cancel-update').emit('click');
  assert.ok(!preview.get('confirm-update').open && !preview.posts.length);
  preview.get('upload-button').emit('click');
  preview.context.setView('backup');
  assert.ok(!preview.get('confirm-update').open);
  preview.context.setView('firmware');
  preview.get('confirm-write').emit('click');
  assert.ok(!preview.posts.length && !preview.get('upload-button').disabled);
  await checkPreparation();
  await checkUpdate();
  assert.ok(!/data-view="layout"|repartition|#layout|安装 Web U-Boot|backup-all|backup\/all\.tar|下载全部分区/.test(html), 'recovery only');
  const rowsAfterRetry = [];
  const empty = await page({}, rowsAfterRetry, '#backup');
  assert.ok(empty.get('backup-button').disabled && empty.get('partition-select').disabled);
  assert.match(empty.visible('backup-help').textContent, /未读到分区.*重试/);
  assert.equal(empty.get('state').textContent, '不可用');
  rowsAfterRetry.push(...partitions());
  await empty.timers[1000]();
  assert.ok(!empty.get('partition-select').disabled && empty.get('backup-button').disabled);
  empty.context.setView('firmware');
  await empty.select(image());
  assert.ok(empty.get('upload-button').disabled, 'retry must not clear a mismatched partition map');
  assert.equal(empty.posts.length, 0);
  const backing = await page();
  backing.context.setView('backup');
  const parts = backing.get('partition-select');
  parts.value = 'partition-40'; parts.emit('change');
  const target = backing.visible('target-value').textContent;
  const size = backing.visible('limit-value').textContent;
  assert.match(target, /P40/);
  backing.info.backup_active = 1; await backing.timers[1000]();
  backing.context.setView('firmware'); backing.context.setView('backup');
  assert.ok(parts.disabled && backing.get('backup-button').disabled);
  assert.equal(backing.visible('target-value').textContent, target, 'retain selected target while busy');
  assert.equal(backing.visible('limit-value').textContent, size);
  assert.equal(backing.visible('state').textContent, '备份中');
  backing.info.backup_active = 0; await backing.timers[1000]();
  assert.ok(!parts.disabled && !backing.get('backup-button').disabled && !backing.posts.length);
  const active = await page({backup_active: 1});
  await active.select(image());
  const action = active.get('upload-button');
  action.emit('click');
  assert.ok(action.disabled && !active.posts.length);
  active.info.backup_active = 0; await active.timers[1000]();
  assert.equal(action.disabled, false);
  const unsupported = await page({boot_sha256: '', web_update: 1}, partitions(), '#uboot');
  delete unsupported.context.window.crypto;
  await unsupported.select(image());
  assert.match(unsupported.get('file-help').textContent, /浏览器/);
  const backup = await page({boot_ready: 0}, partitions(), '#backup');
  assert.equal(backup.get('firmware-actions').hidden, true);
  const downloaded = [];
  const doc = backup.context.document;
  doc.body = {appendChild() {}, removeChild() {}};
  doc.createElement = () => ({style: {}, click() { downloaded.push(this.href); }});
  const choose = backup.visible('partition-select');
  for (const id of ['boot0', 'partition-40']) {
    choose.value = id; choose.emit('change');
    const download = backup.visible('backup-button');
    assert.equal(download.disabled, false);
    download.emit('click'); download.emit('click');
    assert.ok(download.disabled);
    await backup.advance(1100); await backup.timers[1000]();
  }
  assert.deepEqual(downloaded, ['/backup/boot0.bin', '/backup/partition-40.bin']);
  assert.equal(backup.posts.length, 0);
  await checkSafety();
  for (const fault of ['missing', 'length', 'ack', 'short-write', 'no-owner', 'web-update']) {
    const p = await page();
    await p.select(image());
    flashFirmware(p);
    p.prepared();
    if (fault === 'missing') delete p.status.phase;
    if (fault === 'length') p.status.write_total++;
    if (fault === 'no-owner') delete p.status.update_sha256;
    if (fault === 'web-update') p.status.update_sha256 = '1'.repeat(64);
    if (fault === 'ack') p.posts[0].responseText = '<html>unexpected</html>';
    p.posts[0].emit('load'); await flush();
    if (fault === 'ack') assert.match(p.visible('view-title').textContent, /准备/);
    if (fault === 'short-write') {
      assert.equal(p.posts.length, 2);
      p.finished(1); p.status.write_done--;
      p.posts[1].emit('load'); await flush();
      assert.doesNotMatch(p.get('view-title').textContent, /写入完成/);
    } else assert.equal(p.posts.length, 1, fault);
  }
  await checkLarge();
  assert.equal(html.split('<strong>172.16.252.1</strong>').length - 1, 1);
  assert.equal((html.match(/id="[^"]*-version"/g) || []).length, 1);
  const sidebar = await page();
  assert.match(sidebar.visible('tool-version').textContent, /^\d{8}-r\d+$/);
  sidebar.get('lang-en').emit('click');
  assert.equal(sidebar.visible('project-link').textContent, 'GitHub ↗');
  assert.ok(!html.includes('恢复页已加载'));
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
  flashFirmware(hang);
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
  assert.equal(hang.visible('view-title').textContent, '固件写入完成');
  assert.match(hang.visible('status-message').textContent, /勿断电.*手动重启/);
  assert.equal(hang.get('state').textContent, '等待重启');
  assert.equal(hang.posts.length, 2);

  for (const upload of [false, true]) {
    const refused = await page();
    await refused.select(image());
    flashFirmware(refused);
    assert.equal(refused.get('project-info').inert, true);
    if (upload) {
      refused.prepared();
      refused.posts[0].emit('load');
      await flush();
      refused.posts[1].upload.emit('progress', {lengthComputable: true, loaded: 1, total: 4});
      assert.ok(refused.get('progress-detail').textContent);
    }
    Object.assign(refused.status, {phase: -2, error: 1, prepared: 0, write_done: 0, erase_done: 0});
    if (upload) refused.timers[500]();
    else refused.posts[0].emit('load');
    await flush();
    if (upload) {
      assert.equal(refused.get('progress-detail').textContent, '');
      assert.equal(refused.get('upload-percent').textContent, '25%');
      assert.match(refused.visible('view-title').textContent, /未写入/);
      assert.match(refused.visible('view-copy').textContent, /核对.*刷新/);
      refused.get('lang-en').emit('click');
      assert.match(refused.visible('view-title').textContent, /nothing written/i);
      assert.match(refused.visible('view-copy').textContent, /check.*refresh/i);
    }
    else assert.equal(refused.visible('upload-button').disabled, false);
    assert.equal(refused.get('project-info').inert, upload, 'restore links only on return to preparation');
    refused.context.window.emit('beforeunload', {preventDefault: () => assert.fail('refusal locked refresh')});
    if (upload) refused.get('upload-button').emit('click');
    assert.equal(refused.posts.length, upload ? 2 : 1);
  }

  // An OK arriving long after all bytes were sent is not forward progress.
  const stalled = await page();
  await stalled.select(image()); flashFirmware(stalled);
  stalled.prepared(); stalled.posts[0].emit('load'); await flush();
  const stalledSize = stalled.status.write_total;
  stalled.posts[1].upload.emit('progress', {lengthComputable: true, loaded: stalledSize, total: stalledSize});
  await stalled.advance(80000);
  stalled.posts[1].emit('load'); await flush(); await stalled.advance(11000);
  assert.equal(stalled.get('view-title').textContent, '写入结果未确认');
  assert.equal(stalled.posts.length, 2);

  for (const event of ['empty', 'error', 'timeout', 'bad']) {
    const p = await page();
    await p.select(image()); flashFirmware(p);
    p.prepared(); p.posts[0].emit('load'); await flush();
    const id = p.status.update_id;
    assert.match(id, /^[a-f0-9]{16}$/);
    const request = p.posts[1];
    request.responseText = event === 'bad' ? 'unexpected' : '';
    request.emit(event === 'empty' || event === 'bad' ? 'load' : event);
    await flush();
    assert.ok(p.timers[500]);
    p.finished(1); p.status.update_id = '';
    await p.timers[500](); await flush();
    assert.doesNotMatch(p.get('view-title').textContent, /完成/);
    p.status.update_id = id;
    await p.timers[500](); await flush();
    assert.equal(p.get('view-title').textContent, '固件写入完成');
    assert.equal(p.posts.length, 2);
  }
  for (const reply of ['', 'unexpected']) {
    const p = await page();
    await p.select(image()); flashFirmware(p);
    p.prepared(); p.posts[0].emit('load'); await flush();
    Object.assign(p.status, {prepared: 0, phase: 1, in_progress: 1, done: 1, erase_done: 1,
      erase_total: 3000, total: 3000 + p.status.write_total});
    await p.timers[500](); await flush();
    assert.equal(p.get('state').textContent, '擦除中');
    p.posts[1].responseText = reply; p.posts[1].emit('load'); await flush();
    assert.ok(p.timers[500], 'an invalid receipt must not interrupt observed erase progress');
    p.finished(1); p.status.in_progress = 0;
    if (reply) p.status.write_done--;
    await p.timers[500](); await flush(); await p.advance(91000);
    assert.equal(p.get('view-title').textContent, reply ? '写入结果未确认' : '固件写入完成');
    assert.equal(p.posts.length, 2);
  }

  const partial = await page();
  await partial.select(image()); flashFirmware(partial);
  partial.prepared(); partial.posts[0].emit('load');
  await checkFirstSample(partial, 3000);

  // A broken /status sample must neither extend the deadline nor certify a failed write.
  for (const fault of ['wrongPlan', 'rewind', 'sum']) {
    const p = await page();
    await p.select(image()); flashFirmware(p);
    p.prepared(); p.posts[0].emit('load'); await flush();
    Object.assign(p.status, {prepared: 0, phase: 1, in_progress: 1, erase_total: 3000,
      total: 3000 + p.status.write_total, erase_done: 10, done: 10});
    await p.timers[500](); await flush();
    await p.advance(80000);
    if (fault === 'wrongPlan') Object.assign(p.status, {erase_total: 1000, done: 20, erase_done: 20});
    else Object.assign(p.status, {phase: -1, error: 1, in_progress: 0, done: fault === 'rewind' ? 5 : 20, erase_done: 5});
    await p.timers[500](); await flush(); await p.advance(11000);
    assert.equal(p.visible('view-title').textContent, '写入结果未确认', fault);
    assert.equal(p.posts.length, 2);
  }
  const conflict = await page();
  await conflict.select(image());
  flashFirmware(conflict);
  conflict.prepared();
  conflict.posts[0].emit('load');
  await flush();
  Object.assign(conflict.status, {prepared: 0, phase: 1, in_progress: 1, done: 0, erase_done: 0});
  conflict.posts[1].emit('load');
  await flush();
  Object.assign(conflict.status, {phase: -2, in_progress: 0, error: 1});
  conflict.timers[500]();
  await flush();
  assert.match(conflict.visible('view-title').textContent, /未确认/);

  const verify = await page();
  await verify.select(image());
  flashFirmware(verify);
  verify.prepared();
  verify.posts[0].emit('load');
  await flush();
  // Receiving into RAM is also phase 2, but no erase plan exists yet.
  Object.assign(verify.status, {prepared: 0, phase: 2, in_progress: 1});
  await verify.timers[500](); await flush();
  const receiving = verify.get('state').textContent;
  assert.match(receiving, /传输.*校验/);
  verify.posts[1].upload.emit('progress', {lengthComputable: true, loaded: 1, total: 2});
  assert.equal(verify.get('state').textContent, receiving, 'XHR and RAM status share one phase');
  assert.equal(verify.get('upload-percent').textContent, '50%');
  verify.posts[1].emit('load'); await flush();
  assert.equal(verify.get('state').textContent, receiving);
  verify.posts[1].upload.emit('progress', {lengthComputable: true, loaded: 3, total: 4});
  assert.equal(verify.get('upload-percent').textContent, '100%');
  assert.equal(verify.get('progress-detail').textContent, '');
  assert.doesNotMatch(verify.get('row-write').className, /active/);
  // All bytes transferred, but readback is still in phase 2: no early success.
  const verifiedBytes = verify.status.write_total;
  Object.assign(verify.status, {phase: 2, erase_total: 3000, erase_done: 3000, write_done: verifiedBytes,
    done: 3000 + verifiedBytes, total: 3000 + verifiedBytes});
  verify.posts[1].emit('load');
  await flush();
  assert.match(verify.visible('status-message').textContent, /等待.*回读.*结果/);
  verify.get('lang-en').emit('click');
  assert.match(verify.visible('status-message').textContent, /wait.*readback/i);
  verify.get('lang-zh').emit('click');
  Object.assign(verify.status, {phase: -1, in_progress: 0, error: 1, reboot: 0});
  verify.timers[500]();
  await flush();
  assert.match(verify.visible('status-message').textContent, /可能.*保持供电.*勿.*重试/);
  assert.doesNotMatch(verify.get('row-write').className, /active/, 'stop pulsing after failure');
  assert.equal(verify.get('write-percent').textContent, '100%', 'keep last reported progress');
  assert.match(verify.visible('view-title').textContent, /写入失败/);
  verify.get('upload-button').emit('click');
  assert.equal(verify.posts.length, 2);

  const missed = await page();
  await missed.select(image());
  flashFirmware(missed);
  missed.prepared();
  missed.posts[0].emit('load');
  await flush();
  const upload = missed.posts[1];
  await missed.advance(20000);
  upload.upload.emit('progress', {lengthComputable: true, loaded: 1, total: 2});
  await missed.advance(20000);
  Object.assign(missed.status, {prepared: 0, in_progress: 1, phase: 2, erase_total: 3000, erase_done: 3000,
    write_done: 512, done: 3512, total: 3000 + missed.status.write_total});
  missed.timers[500](); // Device reports a write before the last XHR events.
  await flush();
  assert.match(missed.visible('status-message').textContent, /等待.*完成/);
  // A stale RAM snapshot must not replace eMMC progress.
  const current = {...missed.status};
  Object.assign(missed.status, {erase_total: 0, erase_done: 0, write_done: 0, done: 0, total: 0});
  missed.timers[500](); await flush();
  assert.equal(missed.get('state').textContent, '写入中');
  assert.equal(missed.get('erase-percent').textContent, '100%');
  Object.assign(missed.status, current);
  upload.upload.emit('progress', {lengthComputable: true, loaded: 2, total: 3});
  assert.equal(missed.get('state').textContent, '写入中', 'late progress must not replace device state');
  assert.equal(missed.get('upload-percent').textContent, '100%');
  await missed.advance(20000);
  upload.emit('load');
  assert.equal(missed.get('state').textContent, '写入中');
  await flush();
  // A final /status can be lost when the device reboots, even after HTTP 200.
  let late;
  missed.context.fetch = () => new Promise(resolve => { late = resolve; });
  missed.timers[500]();
  await missed.advance(10000);
  assert.match(missed.visible('status-message').textContent, /暂时/);
  missed.context.fetch = async () => { throw Error('offline'); };
  // The late HTTP receipt above is not new device progress.
  for (let i = 0; i < 120 && missed.timers[500]; i++) {
    missed.timers[500]();
    await missed.advance(500);
  }
  const unknown = missed.visible('status-message').textContent;
  assert.match(unknown, /可能.*保持供电.*勿刷新.*重试/);
  assert.doesNotMatch(missed.get('view-title').textContent, /完成/);
  assert.doesNotMatch(missed.get('row-write').className, /active/, 'freeze progress on timeout');
  assert.match(missed.visible('view-copy').textContent, /保留本页.*勿.*更改网络设置.*手动重启/);
  assert.doesNotMatch(missed.visible('view-copy').textContent, /自动获取|192\.168\.8\.1/);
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

  const p = await page();
  p.nav[2].emit('click');
  assert.equal(p.context.activeView, 'backup');
  p.context.location.hash = ''; // Back to the original URL with no fragment.
  p.context.window.emit('hashchange');
  assert.equal(p.context.activeView, 'firmware');
  assert.match(p.visible('file-help').textContent, /sysupgrade/);
  assert.match(p.visible('warning-title').textContent, /系统.*配置.*保留.*分区表.*Web U-Boot/);
  await p.select(candidate);
  assert.equal(p.get('upload-button').disabled, false, p.get('file-help').textContent);
  assert.match(p.visible('file-help').textContent, /已识别 SBE1V1K 固件/);
  assert.ok(p.get('view-copy').hidden, 'hide setup guidance after choosing firmware');
  assert.equal(p.get('state').getAttribute('data-tone'), 'success');
  assert.equal(p.get('status-message').hidden, true, 'do not repeat file checks');
  assert.match(p.visible('warning-copy').textContent, /rootfs_data.*回滚/);
  assert.match(p.visible('power-note').textContent, /断电.*重启/);
  assert.match(p.visible('source-note').textContent, /可信.*固件.*CRC32.*无法验证来源/);
  assert.ok(html.indexOf('id="warning-copy"') < html.indexOf('id="upload-button"'));
  assert.equal(p.posts.length, 0);
  flashFirmware(p);
  const query = '?format=tar&profile=mainline&board=askey_sbe1v1k';
  assert.equal(p.posts[0].url, '/action/prepare/firmware' + query);
  p.prepared();
  p.posts[0].emit('load');
  await flush();
  assert.equal(p.posts[1].url, '/upload/firmware' + query + '&id=' + p.status.update_id);
  assert.equal(p.posts.length, 2);
  // /status can finish before the upload XHR delivers its last events.
  for (const field of ['erase_done', 'erase_total', 'done', 'total']) {
    p.finished(1); p.status[field]--;
    await p.timers[500](); await flush();
    assert.equal(p.context.pollOutcome, 0, field);
  }
  p.finished(1);
  const before = p.reads.length;
  p.timers[500](); p.timers[500]();
  assert.equal(p.reads.length, before + 1, 'do not overlap pending status reads');
  await flush();
  const result = p.get('status-message').textContent;
  assert.equal(p.visible('view-title').textContent, '固件写入完成');
  assert.match(result, /勿断电.*手动重启/);
  p.get('lang-en').emit('click');
  assert.match(p.get('view-copy').textContent, /automatic reboot.*original adapter settings.*this build.*192\.168\.8\.1/i);
  assert.equal(p.get('write-percent').textContent, '100%');
  p.get('lang-zh').emit('click');
  assert.equal(p.get('status-message').textContent, result);
  assert.match(p.get('view-copy').textContent, /恢复网卡原设置.*192\.168\.8\.1/);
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
  await lost.select(new Blob(['not firmware']));
  assert.equal(staleCopies, 0, 'invalid files must not be copied into upload snapshots');
  assert.ok(lost.get('upload-button').disabled && !lost.posts.length);
  await lost.select(image());
  assert.equal(lost.get('upload-button').disabled, false);
  lost.context.filePicker.emit('drop', {preventDefault() {}, dataTransfer: {files: [image(), image()]}});
  await flush();
  assert.ok(lost.get('upload-button').disabled && !lost.posts.length, 'do not guess which image to use');
  assert.match(lost.get('file-help').textContent, /一个文件/);
  await lost.select(image());
  const submit = lost.get('upload-button');
  flashFirmware(lost);
  assert.equal(lost.get('progress-section').hidden, false);
  assert.equal(lost.get('upload-view').hidden, true);
  assert.match(lost.visible('view-copy').textContent, /断电/);
  lost.prepared();
  lost.posts[0].emit('error');
  let guarded = false;
  lost.context.window.emit('beforeunload', {preventDefault() { guarded = true; }});
  assert.ok(guarded, 'unknown result must retain leave warning');
  await lost.timers[1000]();
  assert.match(lost.get('status-message').textContent, /未上传/);
  assert.equal(submit.disabled, true, 'pending preparation must not re-enable writes');
  submit.emit('click');
  assert.equal(lost.posts.length, 1);

  const q = await page();
  for (const control of [board, board + pin]) {
    await q.select(image(control), 'personal.img');
    assert.equal(q.get('upload-button').disabled, false);
    if (control === board) assert.match(q.visible('status-message').textContent, /未声明布局.*启动.*升级/);
  }
  for (const bad of [image(board + pin.replace('mainline', 'large')), image(board + dual + pin), image().slice(512),
    image(board + dual.trim()), image(board + dual + '\n'), image('BOARD=spectrum_sbe1v1k\n' + dual),
    image().slice(0, 2048), new Blob([Buffer.from('d00dfeed', 'hex')]), new Blob([])]) {
    await q.select(bad);
    assert.equal(q.get('upload-button').disabled, true);
    q.get('upload-button').emit('click');
  }
  for (const bad of [image(board + dual, 'hsqs'), image(board + dual, squashfs(0)),
    image(board + dual, squashfs(1)), image(board + dual, squashfs(97)),
    image(board + dual, squashfs(2 ** 32 + 96)), image(board + dual, squashfs(96, 3)),
    image(board + dual, undefined, fit(0)), image(board + dual, undefined, fit(41)),
    image(board + dual, undefined, Buffer.concat([fit(), Buffer.alloc(471)]))]) {
    await q.select(bad);
    assert.equal(q.get('upload-button').disabled, true, 'invalid FIT/SquashFS header before erase');
    assert.match(q.get('file-help').textContent, /内核|根文件系统/);
    assert.equal(q.get('status-message').hidden, true, 'file error shown once by the file picker');
    q.get('upload-button').emit('click');
  }
  assert.equal(q.posts.length, 0);
  await q.select(image());
  flashFirmware(q);
  assert.equal(q.posts[0].url, '/action/prepare/firmware' + query);
  q.status.error = 1;
  q.posts[0].emit('load');
  await flush();
  assert.match(q.visible('status-message').textContent, /无法确认设备空闲.*未上传.*未写入.*勿刷新或重试/);
  q.get('upload-button').emit('click');
  assert.equal(q.posts.length, 1, 'do not repeat a failed operation');

  for (const [install_block, message] of [['env_crc', /CRC/], ['env', /启动环境/], ['profile', /启动设置/], ['gpt', /分区表/]]) {
    const blocked = {install_block, boot_ready: 0, boot_sha256: '', firmware_locked: 1};
    if (install_block !== 'gpt') Object.assign(blocked, {layout: 'factory', factory_source: 'tail',
      kernel_pad: 0, firmware_max: 0, rootarg: '', uboot_part: ''});
    const r = await page(blocked);
    const reason = r.visible('device-layout').textContent;
    assert.match(reason, message);
    assert.match(reason, /仅可备份/);
    assert.doesNotMatch(reason, /完整安装/);
    assert.equal(r.get('upload-button').disabled, true);
    assert.equal(r.context.activeView, 'backup');
    assert.equal(r.visible('partition-select').disabled, false);
    assert.ok(r.nav[0].disabled && r.nav[1].disabled && !r.nav[2].disabled);
    r.context.setView('uboot');
    assert.equal(r.context.activeView, 'backup');
    assert.ok(r.get('firmware-actions').hidden);
    assert.equal(r.posts.length, 0);
    Object.assign(r.info, about, {install_block: ''});
    await r.timers[1000]();
    assert.ok(r.nav.every(b => !b.disabled));
    assert.equal(r.context.activeView, 'backup', 'do not interrupt a backup');
  }
  for (const change of [{layout: 'large'}, {layout: 'qwrt', qwrt_unlocked: 1}, {layout: 'factory'},
    ...['tail','gap','compact'].map(factory_source => ({layout: 'factory', factory_source, boot_ready: 0,
      firmware_locked: 1, kernel_pad: 0, firmware_max: 0, rootarg: '', uboot_part: ''})),
    {layout: 'unknown'}, {firmware_locked: 1}, {firmware_locked: undefined}, {kernel_pad: 32 * MiB},
    {rootarg: ''}, {uboot_part: '0#chainloader'}, {firmware_max: 1}]) {
    const r = await page(change);
    await r.select(image());
    r.get('upload-button').emit('click');
    if (change.factory_source) assert.match(r.get('device-layout').textContent, /助手完整安装/);
    assert.equal(r.get('upload-button').disabled, true, JSON.stringify(change));
    assert.equal(r.posts.length, 0);
  }
  {
    const device = partitions();
    const r = await page({}, device);
    await r.select(image());
    assert.match(r.visible('source-note').textContent, /可信.*固件.*CRC32.*无法验证来源/);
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
    assert.equal(r.get('partition-select').disabled, true, 'stale backup list');
    const before = r.reads.length;
    device.find(row => row.name === 'rsvd_2').start++;
    await r.timers[1000]();
    assert.equal(flash.disabled, true, 'changed map after reconnect');
    assert.deepEqual(r.reads.slice(before), ['/partitions', '/about']);
    assert.match(r.get('device-layout').textContent, /分区表/);
    r.context.setView('backup');
    const picker = r.visible('partition-select'), download = r.visible('backup-button');
    picker.value = 'partition-40'; picker.emit('change');
    assert.equal(download.disabled, false, 'mismatch allows read-only backup');
    await disconnect();
    assert.ok(picker.disabled && download.disabled, 'drop stale backup after mismatch');
    assert.equal(r.context.selectedPartition(), null);
    const retry = r.reads.length;
    device.find(row => row.name === 'rsvd_2').start--;
    await r.timers[1000]();
    assert.deepEqual(r.reads.slice(retry), ['/partitions', '/about']);
    assert.equal(picker.disabled, false);
    picker.value = 'boot0'; picker.emit('change');
    assert.equal(download.disabled, false);
    r.context.setView('firmware');
    assert.equal(flash.disabled, true, 'confirmed mismatch must stay locked');
    flash.emit('click');
    assert.equal(r.posts.length, 0);
  }
  for (const [info, rows] of [[{}, partitions()], [largeInfo, largeRows()]]) {
    const p = await page(info, rows);
    const online = p.context.fetch;
    await p.select(image());
    p.context.fetch = async () => ({ok: false, status: 503});
    await p.timers[1000](); // drop the cached map on disconnect
    p.context.fetch = async url => url === '/partitions' ? {ok: false, status: 503} : online(url);
    await p.timers[1000]();
    assert.ok(p.get('upload-button').disabled && p.get('partition-select').disabled);
    p.context.fetch = online;
    await p.timers[1000]();
    assert.ok(!p.get('upload-button').disabled && !p.get('partition-select').disabled && !p.posts.length);
  }
  // A switch can also occur between the initial /partitions and /about reads.
  const initialRows = partitions();
  const raced = await page(expandedInfo, initialRows, '#backup');
  assert.ok(raced.visible('partition-select').disabled, 'discard a stale initial map');
  assert.equal(raced.context.partitions.length, 0);
  initialRows.splice(0, initialRows.length, ...expandedRows());
  const beforeRetry = raced.context.fetch;
  let resumeAbout;
  raced.context.fetch = url => url === '/about'
    ? new Promise(resolve => { resumeAbout = () => resolve(beforeRetry(url)); }) : beforeRetry(url);
  const retrying = raced.timers[1000]();
  await flush();
  assert.ok(raced.visible('partition-select').disabled, 'wait for the matching device info');
  resumeAbout();
  await retrying;
  assert.equal(raced.visible('partition-select').disabled, false);
  assert.equal(raced.context.partitionLayout, 'expanded');
  assert.ok(raced.visible('backup-button').disabled && raced.context.partitionMismatch);
  // The device can publish a new GPT without a failed /about poll in between.
  const switched = await page({}, partitions(), '#backup');
  const picker = switched.visible('partition-select'), download = switched.visible('backup-button');
  picker.value = 'partition-28'; picker.emit('change');
  assert.match(switched.visible('target-value').textContent, /P28.*rootfs_1/);
  assert.equal(download.disabled, false);
  const fetchBefore = switched.context.fetch;
  switched.context.fetch = async url => url === '/partitions'
    ? {ok: true, json: async () => ({partitions: expandedRows()})} : fetchBefore(url);
  Object.assign(switched.info, expandedInfo);
  await switched.timers[1000]();
  assert.equal(switched.context.selectedPartition(), null, 'discard old backup targets on a live GPT switch');
  assert.ok(download.disabled && picker.disabled);
  await switched.timers[1000]();
  assert.equal(picker.disabled, false);
  assert.ok(download.disabled, 'do not reselect the same number on a different map');
  picker.value = 'partition-28'; picker.emit('change');
  assert.match(switched.visible('target-value').textContent, /P28.*0:HLOS/);
  assert.ok(!download.disabled && !switched.context.partitions.some(p => p.number === 30));
  switched.context.setView('firmware');
  await switched.select(image());
  flashFirmware(switched);
  assert.ok(switched.get('upload-button').disabled && !switched.posts.length);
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
  assert.equal(mismatch.get('partition-select').disabled, false, 'allow read-only backup');
  mismatch.get('upload-button').emit('click');
  assert.equal(mismatch.posts.length, 0);
  assert.doesNotMatch(html, /串口/);
  assert.match(html, /<strong[^>]*>SBE1V1K 恢复中心<\/strong>/);
  assert.doesNotMatch(html, /data-view="layout"|<option[^>]+value="qwrt"/);
  for (const text of ['U-Boot', '/partitions', '/about', '擦除', '上传', '写入'])
    assert.ok(html.includes(text), text);
  console.log('OK: full mainline + expanded + legacy large GPT, QWRT session lock, Spectrum and Askey images, fwtool CRC32, refusals, live layout/lock, in-place Web U-Boot, timeout/late events, single backup and offline zh/en UI');
}
main().catch(error => { console.error(error); process.exitCode = 1; });
