"""Recipe and payload checks; set SBE_SOURCE to a pristine core for full replay."""
import gzip
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
PAYLOAD = ROOT / 'user/sbe1v1k-patches'
UCI = Path('package/system/uci')
RPCD = Path('package/system/rpcd')
IW = Path('package/network/utils/iwinfo')
MAC = Path('package/kernel/mac80211')
WIFI = MAC / 'patches/ath12k'
ETH = Path('target/linux/qualcommbe/patches-6.18')


class IwinfoScan(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        lines = (PAYLOAD / 'iwinfo/998-fix-multi-radio-scan.patch').read_text().splitlines()
        cls.added = ' '.join(line[1:].strip() for line in lines if line.startswith('+') and line[1:].strip())
        cls.patched = ' '.join(line[1:].strip() for line in lines if line.startswith((' ', '+')) and line[1:].strip())

    def test_custom_radio_dispatch(self):
        # A wifi-device like "upstairs" must not require a radioX prefix.
        self.assertIn('if (!nl80211_is_ifname(ifname) && nl80211_phy_idx_from_phy(ifname) < 0 && '
                      'nl80211_phy_idx_from_uci(ifname) >= 0)', self.added)
        self.assertIn('nl80211_get_netdev_data(ifname, &data)', self.added)
        self.assertIn('nl80211_request(ifname, NL80211_CMD_GET_INTERFACE', self.added)

    def test_interleaved_scan_events(self):
        code = self.patched
        # Replay the callback's gates as a source contract (not native C).
        stop = 'cv->recv = gnlh->cmd; return NL_STOP;'
        self.assertIn(stop, code)
        before = code.split(stop)[0]
        local = 'if (rem || ifindex != cv->ifindex) return NL_SKIP;' in before
        start = 'if (gnlh->cmd == NL80211_CMD_TRIGGER_SCAN) cv->started = true;'
        gate = ('if (!cv->started || (gnlh->cmd != NL80211_CMD_NEW_SCAN_RESULTS && '
                'gnlh->cmd != NL80211_CMD_SCAN_ABORTED)) return NL_SKIP;')

        def first(events):
            started = False
            for index, cmd in events:
                if local and index != 7:
                    continue
                if cmd == 'start':
                    started = start in before
                elif started or gate not in before:
                    return cmd

        for result, opposite in [('done', 'abort'), ('abort', 'done')]:
            with self.subTest(result=result):
                self.assertEqual(first([(7, 'start'), (8, opposite), (7, result), (7, opposite)]), result)
                self.assertIsNone(first([(7, 'start'), (None, result), (8, result)]))
                self.assertEqual(first([(8, 'start'), (7, opposite), (7, 'start'), (7, result)]), result)
        self.assertIn('if (rem || ifindex != cv->ifindex) return NL_SKIP; ' + start + ' ' + gate + ' ' + stop, code)
        self.assertIn('!genlmsg_valid_hdr(hdr, 0)', code)
        self.assertIn('if (ifindex || attr->nla_type != NL80211_ATTR_IFINDEX || '
                      'nla_len(attr) != sizeof(uint32_t)) return NL_SKIP; ifindex = nla_get_u32(attr);', code)

    def test_only_completed_scans_can_dump_cached_results(self):
        code = self.patched
        self.assertIn('nl_socket_add_membership(events, cv.id)', code)
        self.assertIn('nl_socket_set_nonblocking(events)', code)
        self.assertIn('nl_socket_modify_cb(events, NL_CB_VALID, NL_CB_CUSTOM, nl80211_wait_cb, &cv)', code)
        self.assertIn('nla_put_u32(req->msg, NL80211_ATTR_IFINDEX, ifindex)', code)
        self.assertIn('if (!ifindex) goto out;', code)
        self.assertIn('nl80211_subscribe(events, "nl80211", "scan") || '
                      'nl80211_scan_request(ifindex, NL80211_CMD_TRIGGER_SCAN, 0, NULL, NULL) || '
                      'nl80211_wait(events, ifindex) != NL80211_CMD_NEW_SCAN_RESULTS) goto out; '
                      'if (nl80211_scan_request(ifindex, NL80211_CMD_GET_SCAN, NLM_F_DUMP,', code)
        self.assertIn('struct nl80211_scan_event cv = { .ifindex = ifindex };', code)
        self.assertIn('deadline = now + 20000;', code)
        self.assertIn('clock_gettime(CLOCK_MONOTONIC,', code)
        self.assertIn('now >= deadline', code)
        self.assertIn('poll(&pfd, 1, deadline - now)', code)
        self.assertIn('nl_recvmsgs_default(events) < 0', code)
        self.assertIn('nl_socket_free(events);', code)


class Drivers(unittest.TestCase):
    def test_iwinfo_candidate_lookup(self):
        # A netdev and a UCI wifi-device may have the same name.
        delta = (PAYLOAD / 'iwinfo/998-fix-multi-radio-scan.patch').read_text()
        self.assertIn('!= sl->band', delta)
        added = '\n'.join(line[1:] for line in delta.splitlines() if line.startswith('+'))
        ap = added.split('if (data.mode == IWINFO_OPMODE_MASTER)', 1)[1].split('else if', 1)[0]
        self.assertIn('IFF_UP', ap)
        self.assertIn('return nl80211_get_scanlist_nl(ifname, buf, len, data.band);', ap)
        self.assertNotIn('iwinfo_ifup(', ap)
        self.assertNotIn('iwinfo_ifdown(ifname)', added)
        self.assertNotIn('nl80211_hostapd_hup(', added)
        self.assertIn('iwinfo_ifdown(res)', added)
        self.assertIn('nl80211_ifdel(res)', added)
        self.assertNotIn('nl80211_get_if_data(e->d_name', delta)
        self.assertIn('nl80211_get_netdev_data(e->d_name, &data)', delta)
        self.assertIn('nl80211_request(ifname, NL80211_CMD_GET_INTERFACE', delta)

    def test_iwinfo_txpower(self):
        path = PAYLOAD / 'iwinfo/999-fix-txpower-list.patch'
        self.assertTrue(path.is_file(), 'missing split-dump txpower lookup')
        added = '\n'.join(line[1:] for line in path.read_text().splitlines() if line.startswith('+'))
        for token in ['NL80211_ATTR_SPLIT_WIPHY_DUMP', 'NLM_F_DUMP', 'nl80211_get_frequency(',
                      'NL80211_FREQUENCY_ATTR_DISABLED', 'limit->mhz', 'limit.dbm < 0']:
            self.assertIn(token, added)

    def test_disabled_power_lookup(self):
        delta = (PAYLOAD / 'iwinfo/999-fix-txpower-list.patch').read_text()
        added = '\n'.join(line[1:] for line in delta.splitlines() if line.startswith('+'))
        self.assertIn('limit.mhz = nl80211_disabled_freq(ifname);', added)
        helper = added.split('static int nl80211_disabled_freq(', 1)[1].split('\n}', 1)[0]
        for field in ('disabled', 'band', 'channel'):
            self.assertIn(f'uci_lookup_option_string(uci_ctx, s, "{field}")', helper)
        for band in ('2g', '5g', '6g'):
            self.assertIn(f'strcmp(band, "{band}")', helper)
        self.assertIn('nl80211_channel2freq(ch, "g", 0)', helper)
        self.assertIn('nl80211_channel2freq(ch, "a", 0)', helper)
        self.assertIn('strcmp(disabled, "1")', helper)
        self.assertNotIn('"txpower"', helper)
        self.assertLess(added.index('nl80211_get_frequency(ifname'),
                        added.index('limit.mhz = nl80211_disabled_freq(ifname)'))

    def test_payload(self):
        from scripts.drivers import PAYLOAD as expected
        self.assertEqual({p.relative_to(PAYLOAD).as_posix() for p in PAYLOAD.rglob('*.patch')}, set(expected))
        patches = sorted((PAYLOAD / 'ath12k').glob('*.patch'))
        for p, token in zip(patches, ['htc->wmi_ep_count = min_t', 'ath12k_fw_stats_init(ar);',
                                      'ahvif->link[link_id]', 'ath12k_wifi7_dp_tx_encap_eapol',
                                      'kfree(wiphy->addresses);', 'reo_cmd_quarantine',
                                      'if (new_qbuf)', 'rx_tid_active_bitmask &=',
                                      'tpc_info->tpe_present = false;', 'chunk->size = 0;',
                                      'if (status.sta)', 'if (!restart)',
                                      'dma_unmap_single(dp->dev, skb_cb->paddr, skb->len,',
                                      'ath12k_dp_reoq_lut_addr_reset(ath12k_ab_to_dp(ab));',
                                      'if (arvif->is_up && info->he_support) {',
                                      'alloc_pages_exact(', 'page_frag_alloc(',
                                      'rhashtable_destroy(rhash_addr_tbl);',
                                      'return cmd == SET_KEY ? -ENOLINK : 0;',
                                      'ieee80211_report_low_ack(sta, 1);',
                                      'if (!keep_dfs) {',
                                      'peer->tx_retries += ath12k_htt_ppdu_get_unacked_mpdus(usr_stats);',
                                      'peer->tx_failed++;', '#define IEEE80211_DFS_MIN_CAC_TIME_MS\t\t10000'], strict=True):
            added = [line for line in p.read_text().splitlines() if line.startswith('+')]
            self.assertTrue(any(token in line for line in added), p.name)
        self.assertIn('HAL_DESC_REO_NON_QOS_TID', patches[2].read_text())
        self.assertNotIn('arsta->arvif', patches[2].read_text())
        flush = patches[5].read_text()
        self.assertIn('list_move_tail(&cmd->list, &dp->reo_cmd_quarantine);', flush)
        self.assertIn('list_splice_init(&dp->reo_cmd_quarantine, &dp->reo_cmd_list);', flush)
        self.assertIn('cmd->handler == ath12k_dp_reo_cmd_free', flush)
        self.assertIn('cmd_status != HAL_REO_CMD_SUCCESS', flush)
        # Both directions use the same size on partial-init unwind and teardown.
        pages = '\n'.join(line[1:] for line in patches[15].read_text().splitlines()
                          if line.startswith('+'))
        self.assertEqual(pages.count('alloc_pages_exact('), 2)
        self.assertEqual(pages.count('GFP_ATOMIC | __GFP_ZERO'), 2)
        self.assertEqual(pages.count('free_pages_exact('), 2)
        for direction in ('rx', 'tx'):
            self.assertEqual(pages.count(f'ATH12K_{direction.upper()}_DESC_BATCH_SIZE'), 3)
            self.assertIn(f'free_pages_exact(dp->{direction}baddr[', pages)
        rx = patches[16].read_text()
        for op in ('page_frag_cache_init', 'page_frag_alloc', 'page_frag_cache_drain'):
            self.assertIn(f'{op}(&dp->rx_frag_cache', rx)
        self.assertIn('skb_free_frag(data);', rx)
        peer = patches[17].read_text()
        self.assertEqual(peer.count('+\tif (!dp->rhead_peer_addr)'), 3)
        self.assertIn('+\tspin_lock_init(&dp->dp_lock);', peer)
        self.assertEqual(patches[18].read_text().count('if (!arvif->ar)'), 2)
        recovery = patches[19].read_text()
        self.assertIn('if (ahvif && ahvif->vdev_type == WMI_VDEV_TYPE_AP &&', recovery)
        self.assertIn('ahvif->vdev_subtype == WMI_VDEV_SUBTYPE_NONE)', recovery)
        self.assertEqual(recovery.count('ieee80211_iterate_stations_atomic(hw,'), 1)
        dfs = patches[20].read_text()
        for condition in ('wiphy->n_radio > 1 && tmp', 'alpha2_equal(tmp->alpha2, regd->alpha2)',
                          'tmp->dfs_region == regd->dfs_region',
                          'end_freq_khz >= MHZ_TO_KHZ(5925)',
                          'start_freq_khz < MHZ_TO_KHZ(5925)',
                          'end_freq_khz > MHZ_TO_KHZ(7125)', 'rule->flags & NL80211_RRF_DFS',
                          'n && n == reg_rules_before_6ghz(regd)',
                          '!memcmp(tmp->reg_rules, regd->reg_rules,',
                          'n * sizeof(*regd->reg_rules)',
                          'handle_band_custom(wiphy, wiphy->bands[band], regd, false)',
                          'same_rules || (band == NL80211_BAND_5GHZ && same_5ghz)'):
            self.assertIn(condition, dfs)
        phy, = (PAYLOAD / 'qualcommbe').glob('0901-*.patch')
        reset = phy.read_text()
        self.assertIn('priv->package_mode == PHY_INTERFACE_MODE_QSGMII;', reset)
        self.assertIn('priv->serdes_reset_pending && phy_is_started(phydev)', reset)
        self.assertEqual(reset.count('+\tif (val < 0)'), 2)
        fan, = (PAYLOAD / 'qualcommbe').glob('0900-*.patch')
        code = fan.read_text()
        self.assertIn('DEVICE_ATTR_RW(cooling_profile)', code)
        self.assertIn('devm_device_add_group(dev, &pwm_fan_profile_group)', code)
        added = ' '.join(line[1:].strip() for line in code.splitlines() if line.startswith('+'))
        self.assertIn('sbe1v1k_levels[] = { 36, 45, 54, 63, 72, 86, 100, 114, '
                      '128, 146, 164, 182, 200, 218, 236, 255 }', added)
        self.assertIn('sbe1v1k_quiet[] = { 36, 40, 45, 54, 63, 78, 94, 111, '
                      '128, 146, 164, 182, 200, 218, 236, 255 }', added)
        self.assertIn('pwm = sbe1v1k_quiet[state];', code)
        self.assertIn('pwm = max(pwm, 128U);', code)
        self.assertIn('pwm = MAX_PWM;', code)
        self.assertIn('kfree(addresses);', patches[4].read_text())

    def check_hotplug(self, trigger):
        # Exercise the installed script with no hardware or running netifd.
        body = trigger.read_text().replace('. /usr/share/libubox/jshn.sh', 'true')
        mocks = r'''
grep() { return 0; }
json_init() { :; }
json_load() { :; }
json_get_keys() { radios="radio0 radio1"; }
json_select() { :; }
json_get_vars() { up=$UP; retry_setup_failed=$FAILED; }
iwinfo() {
    case "$*" in
        'nl80211 phyname radio0') echo phy0;;
        'nl80211 phyname radio1') echo phy1; return "$LOOKUP";;
        *) return 1;;
    esac
}
ubus() { echo "$*"; }
'''
        def run(up=0, failed=1, lookup=0, phy='phy1'):
            return subprocess.check_output(['sh', '-c', mocks + body], text=True, env=dict(
                ACTION='add', DEVICENAME=phy, UP=str(up), FAILED=str(failed), LOOKUP=str(lookup)))
        self.assertEqual(run().splitlines(), ['call network reload',
                         'call network.wireless down {"device": "radio1"}',
                         'call network.wireless up {"device": "radio1"}'])
        for args in [dict(up=1), dict(failed=0), dict(lookup=1), dict(phy=''), dict(phy='phy2')]:
            self.assertEqual(run(**args), '')

    @unittest.skipUnless(os.getenv('SBE_SOURCE'), 'set SBE_SOURCE to unmodified ImmortalWrt')
    def test_production(self):
        from scripts.drivers import install
        with tempfile.TemporaryDirectory() as tmp:
            tree = Path(tmp)
            for path in [UCI, RPCD, IW, MAC, ETH, Path('package/network/config/wifi-scripts'),
                         Path('target/linux/generic'), Path('target/linux/qualcommbe/dts')]:
                shutil.copytree(Path(os.environ['SBE_SOURCE']) / path, tree / path)
            k = tree / ETH
            d = tree / WIFI
            first, second = sorted(k.glob('037[12]-*.patch'))
            def native_state():
                return [(p.read_bytes(), p.stat().st_mtime_ns) for p in (first, second)]

            for path in (first, second):
                original = path.read_bytes()
                path.write_bytes(b'different')
                with self.assertRaisesRegex(ValueError, 'EDMA'):
                    install(tree, PAYLOAD)
                self.assertFalse(list(d.glob('9*.patch')))
                path.unlink()
                with self.assertRaisesRegex(ValueError, 'EDMA'):
                    install(tree, PAYLOAD)
                self.assertFalse(path.exists())
                path.write_bytes(original)
            for folder, module in [(k, 'edma_tx.c'), (k, 'ppe_port.c'),
                                   (tree / 'target/linux/generic/pending-6.18', 'edma_cfg_rx.c')]:
                foreign = folder / '0800-new-ppe.patch'
                foreign.write_text(f'+++ b/drivers/net/ethernet/qualcomm/ppe/{module}\n')
                with self.assertRaisesRegex(ValueError, 'EDMA'):
                    install(tree, PAYLOAD)
                self.assertFalse(list(k.glob('09*.patch')))
                self.assertFalse(list(d.glob('9*.patch')))
                foreign.unlink()
            before = native_state()
            upstream = tree / 'target/linux/generic/pending-6.18/744-qca807x.patch'
            upstream.write_text('+++ b/drivers/net/phy/qcom/qca807x.c\n')
            with self.assertRaisesRegex(ValueError, 'QCA807x'):
                install(tree, PAYLOAD)
            self.assertFalse(list(k.glob('09*.patch')))
            self.assertFalse(list(d.glob('9*.patch')))
            upstream.unlink()
            bad = d / '101-extra.patch.gz'
            bad.touch()
            with self.assertRaisesRegex(ValueError, 'native mac80211'):
                install(tree, PAYLOAD)
            bad.unlink()
            board = tree / 'target/linux/qualcommbe/dts/ipq9570-sbe1v1k.dts'
            original = board.read_bytes()
            board.write_bytes(original + b'\n')
            with self.assertRaises(ValueError):
                install(tree, PAYLOAD)
            self.assertFalse(list(d.glob('9*.patch')))
            board.write_bytes(original)
            recipe = tree / UCI / 'Makefile'
            original = recipe.read_bytes()
            recipe.write_bytes(original + b'\n')
            with self.assertRaisesRegex(ValueError, 'UCI'):
                install(tree, PAYLOAD)
            self.assertEqual(native_state(), before)
            recipe.write_bytes(original)
            series = tree / UCI / 'patches/series'
            series.parent.mkdir()
            series.touch()
            with self.assertRaisesRegex(ValueError, 'UCI'):
                install(tree, PAYLOAD)
            self.assertEqual(list(series.parent.iterdir()), [series])
            series.unlink()
            series.parent.rmdir()
            rpcd = tree / RPCD / 'patches'
            rpcd.mkdir()
            (rpcd / 'series').touch()
            with self.assertRaisesRegex(ValueError, 'rpcd'):
                install(tree, PAYLOAD)
            (rpcd / 'series').unlink()
            rpcd.rmdir()
            iw = tree / IW / 'patches'
            extra = iw / 'series'
            extra.touch()
            with self.assertRaisesRegex(ValueError, 'iwinfo'):
                install(tree, PAYLOAD)
            extra.unlink()
            mac = tree / MAC / 'Makefile'
            native = mac.read_bytes()
            self.assertIn(b'PKG_RELEASE:=24\n', native)
            mac.write_bytes(native.replace(b'PKG_RELEASE:=24\n', b'PKG_RELEASE:=28\n'))
            with self.assertRaisesRegex(ValueError, 'mac80211 recipe'):
                install(tree, PAYLOAD)
            self.assertFalse(list(d.glob('9*.patch')))
            mac.write_bytes(native)
            trigger = tree / 'package/network/config/wifi-scripts/files/etc/hotplug.d/ieee80211/11-ath12k-trigger'
            generic = tree / 'target/linux/generic'
            for installed in (False, True):
                for group, name in [('backport', '099-extra.patch.gz'), ('pending', 'series'),
                                    ('hack', '099-link.patch'), ('pending', '099-dir.patch')]:
                    with self.subTest(installed=installed, group=group, entry=name):
                        bad = generic / (group + '-6.18') / name
                        if name.endswith('link.patch'):
                            bad.symlink_to(first)
                        elif name.endswith('dir.patch'):
                            bad.mkdir()
                        elif name == 'series':
                            bad.write_text(next(bad.parent.glob('*.patch')).name + '\n')
                        else:
                            bad.write_bytes(gzip.compress(first.read_bytes()))
                        try:
                            prior = mac.read_bytes(), trigger.read_bytes()
                            with self.assertRaisesRegex(ValueError, 'kernel patch order'):
                                install(tree, PAYLOAD)
                            self.assertEqual((mac.read_bytes(), trigger.read_bytes()), prior)
                            self.assertEqual(series.parent.exists(), installed)
                            self.assertEqual(bool(list(k.glob('09*.patch'))), installed)
                            self.assertEqual(bool(list(d.glob('9*.patch'))), installed)
                        finally:
                            if bad.is_dir():
                                bad.rmdir()
                            else:
                                bad.unlink()
                install(tree, PAYLOAD)
                self.assertEqual(mac.read_bytes(), native.replace(b'PKG_RELEASE:=24\n', b'PKG_RELEASE:=34\n'))
            installed = board.read_text()
            self.assertIn('cooling-levels = <36 45 54 63 72 86 100 114 128 146 164 182 200 218 236 255>;', installed)
            self.assertEqual(installed.count('cooling-device = <&fan '), 16)
            trips = (40, 45, 48, 53, 56, 58, 60, 62, 65, 68, 70, 72, 74, 76, 78, 80)
            for state, temp in enumerate(trips):
                label = f'cpu_trip_active_{temp}'
                trip = installed.split(label + ':', 1)[1].split('};', 1)[0]
                self.assertIn(f'temperature = <{temp}000>;', trip)
                self.assertIn('type = "active";', trip)
                hyst = 1 if temp in (40, 65, 80) else 2
                self.assertIn(f'hysteresis = <{hyst}000>;', trip)
                self.assertRegex(installed, rf'cooling-device = <&fan {state} {state}>;\s+trip = <&{label}>;')
            self.assertEqual(installed.split('cpu_trip_crit:')[1].split('cpu_trip_active_')[0],
                             (Path(os.environ['SBE_SOURCE']) / board.relative_to(tree)).read_text()
                             .split('cpu_trip_crit:')[1].split('cpu_trip_active_')[0])
            self.check_hotplug(trigger)
            scan = tree / 'package/network/config/wifi-scripts/files-ucode/usr/share/ucode/iwinfo.uc'
            code = scan.read_text()
            band = code[code.index('function format_band('):].split('\n}', 1)[0] + '\n}'
            start = code.index('let scan = nl80211.request(')
            body = code[code.index('\n', start):code.index('let cell = {', start)]
            probe = band + """
for (let dev, iface in [{}, {radio:{radio:-1}}, {radio:{radio:'-1'}},
                        {radio:{radio:0}}, {radio:{radio:'1'}}, {radio:{radio:1},multi_radio:true}]) {
    let ifaces = { [dev]: iface };
    iface.radio ??= {};
    iface.radio.band = '5g';
    let scan = map([2484,5180,5935], f => ({bss:{frequency:f}}));
    """ + body + """
        push(cells, bss.frequency);
    }
    print(sprintf('%J\\n', cells));
}"""
            results = subprocess.check_output(['ucode', '-e', probe], text=True).splitlines()
            all_bands = [2484, 5180, 5935]
            self.assertEqual(list(map(json.loads, results)), [all_bands] * 3 + [[5180]] * 2 + [all_bands])
            self.assertEqual(native_state(), before)
            for group, target in [('ath12k', d), ('qualcommbe', k), ('uci', series.parent),
                                  ('rpcd', tree / RPCD / 'patches'), ('iwinfo', iw)]:
                for p in (PAYLOAD / group).glob('*.patch'):
                    self.assertEqual(p.read_bytes(), (target / p.name).read_bytes())
            (d / '973-sbe1v1k-cac-time.patch').unlink()
            with self.assertRaises(ValueError):
                install(tree, PAYLOAD)
