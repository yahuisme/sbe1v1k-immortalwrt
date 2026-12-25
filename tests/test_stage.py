import hashlib
import json
from pathlib import Path
import subprocess
import tempfile
import unittest
import xml.etree.ElementTree as ET
from zipfile import BadZipFile, ZipFile

import yaml
from scripts import boot_bundle
from scripts.stage import stage
from scripts.verify_staged import ASSETS, ASSISTANT, IMAGE, verify


GUIDE = 'sbe1v1k-first-flash.md'


class PublishTests(unittest.TestCase):
    def test_firmware_summary(self):
        job = yaml.safe_load(Path('.github/workflows/SBE1V1K.yaml').read_text())['jobs']['firmware']
        self.assertEqual(job['name'], 'Firmware')
        steps = job['steps']
        record, = (s for s in steps if s['name'] == 'Upload build record')
        self.assertEqual(record['with']['name'], 'build-record-${{ github.run_attempt }}')
        self.assertEqual(record['with']['retention-days'], 30)
        cache, = (s for s in steps if s.get('uses') == './.github/actions/maintain-caches')
        self.assertEqual(set(cache), {'name', 'uses', 'env'})
        self.assertLess(steps.index(cache), steps.index(record))

    def test_workflow(self):
        spec = yaml.safe_load(Path('.github/workflows/SBE1V1K.yaml').read_text())
        jobs = spec['jobs']
        self.assertEqual(set(jobs), {'firmware', 'uboot', 'installer', 'release'})
        self.assertEqual(set(jobs['release']['needs']), {'firmware', 'installer'})
        self.assertEqual(jobs['installer']['needs'], ['uboot'])
        self.assertNotIn('needs.firmware', str(jobs['installer']))
        self.assertEqual([jobs[k]['name'] for k in ('firmware', 'uboot', 'installer', 'release')],
                         ['Firmware', 'U-Boot', 'Assistant', 'Release'])
        self.assertIn("needs.uboot.outputs.binding != ''", jobs['installer']['if'])
        self.assertIn("needs.uboot.outputs.artifact != ''", jobs['installer']['if'])
        self.assertIn("needs.uboot.result == 'success'", jobs['installer']['if'])
        self.assertIn('!cancelled()', jobs['installer']['if'])
        self.assertEqual(jobs['installer']['outputs']['binding'], '${{ needs.uboot.outputs.binding }}')
        self.assertIn('bash uboot/build.sh', str(jobs['uboot']['steps']))
        install, = (line for step in jobs['uboot']['steps'] for line in step.get('run', '').splitlines()
                    if line.startswith('sudo apt-get install '))
        self.assertIn('libc6-dev-arm64-cross', install.split())
        upload, = (s for s in jobs['firmware']['steps'] if s.get('id') == 'artifact')
        self.assertEqual(upload.get('if'), "${{ !cancelled() && steps.formal.outcome == 'success' }}")
        self.assertEqual(jobs['firmware']['outputs']['artifact'],
                         "${{ steps.artifact.outcome == 'success' && steps.artifact.outputs.artifact-id || '' }}")
        self.assertEqual(jobs['firmware']['outputs']['validated'], '${{ steps.formal.outcome }}')
        self.assertEqual(jobs['release']['if'].strip(),
                         "${{ !cancelled() && "
                         "needs.installer.result == 'success' && needs.installer.outputs.binding != '' && "
                         "needs.firmware.outputs.validated == 'success' && "
                         "needs.firmware.outputs.artifact != '' && needs.installer.outputs.artifact != '' }}")
        steps = jobs['release']['steps']
        self.assertEqual(steps[-1]['if'], "${{ !cancelled() && github.ref == 'refs/heads/main' && steps.stage.outcome == 'success' }}")
        self.assertFalse(steps[0]['with']['persist-credentials'])
        self.assertEqual(steps[-2]['env']['BOOT_SHA'], '${{ needs.installer.outputs.binding }}')
        self.assertIn('build-record/immortalwrt.txt', upload['with']['path'].splitlines())
        self.assertEqual(steps[-2]['id'], 'stage')
        block = steps[-2]['run']
        self.assertLess(block.index('python3 scripts/stage.py'), block.index('node tests/recovery.test.js'))
        self.assertLess(block.index('node tests/recovery.test.js'), block.index('echo "acceptance='))
        self.assertFalse(spec['concurrency']['cancel-in-progress'])
        for name in ('firmware', 'installer'):
            self.assertEqual(jobs[name].get('permissions', spec['permissions'])['contents'], 'read')
            self.assertIn('${{ needs.' + name + '.outputs.artifact }}',
                          [s.get('with', {}).get('artifact-ids') for s in jobs['release']['steps']])

    def test_release_source(self):
        jobs = yaml.safe_load(Path('.github/workflows/SBE1V1K.yaml').read_text())['jobs']
        block = jobs['release']['steps'][-2]['run']
        script = block[block.index('core=$('):block.index('echo "acceptance=')]
        with tempfile.TemporaryDirectory() as tmp:
            inputs = Path(tmp, 'inputs/firmware')
            inputs.mkdir(parents=True)
            output = Path(tmp, 'firmware')
            output.mkdir()
            core = 'abcdef12' * 5
            (inputs / 'immortalwrt.txt').write_text(core + '\n')
            for revision in ('r51-abcdef12', 'r51-12345678', 'r51-a'):
                (inputs / 'metadata.json').write_text(json.dumps({'version': {'revision': revision}}))
                result = subprocess.run(['bash', '-ec', script], cwd=tmp, capture_output=True, text=True)
                if revision == 'r51-abcdef12':
                    self.assertEqual(result.returncode, 0, result.stderr)
                    self.assertIn('/immortalwrt/commit/' + core, (output / 'release-notes.md').read_text())
                    self.assertTrue((output / 'version.txt').read_text().startswith('SBE1V1K-ImmortalWrt-r51-'))
                else:
                    self.assertNotEqual(result.returncode, 0)
                    self.assertIn('Firmware revision does not match', result.stdout)

    def test_offline_assistant(self):
        assistant = Path('installer/Assistant')
        for file in ('Images.cs', 'Wizard.xaml', 'Wizard.xaml.cs'):
            source = (assistant / file).read_text()
            if file == 'Wizard.xaml':
                # Only the user-initiated project link may leave the offline UI.
                for link in (
                    'NavigateUri="https://github.com/yahuisme/sbe1v1k-immortalwrt"',
                    'NavigateUri="https://ryanz.de"',
                ):
                    self.assertEqual(source.count(link), 1)
                    source = source.replace(link, '')
                source = source.replace('https://ryanz.de', '')
            self.assertNotRegex(source, r'PrepareAsync|HttpClient|https://|下载引导文件|PickImages|Inputs\.Text')
        self.assertIn('Images.Load(AppContext.BaseDirectory)', (assistant / 'Wizard.xaml.cs').read_text())
        images = (assistant / 'Images.cs').read_text()
        for file in (boot_bundle.FIRST, boot_bundle.SECOND):
            self.assertIn(file, images)
        for key in ('FirstSha', 'SecondSha', 'FirstSize', 'SecondSize'):
            self.assertIn('BootPins.' + key, images)
        link = (assistant / 'Link.cs').read_text()
        self.assertIn('172.16.252.252', link)
        self.assertIn('172.16.252.10', link)
        self.assertIn('PrefixLength != 16', link)
        self.assertNotRegex(link, 'HoldAlias|AddIPAddress|runas|WithWebAsync')
        self.assertIn('172.16.252.1', (assistant / 'Recovery.cs').read_text())
        self.assertIn('1, 4, 255, 255, 0, 0,', (assistant / 'Dhcp.cs').read_text())
        self.assertEqual(Path('uboot/boot.cmd').read_text().splitlines(), [
            'setenv serverip 172.16.252.252', 'tftpboot 0x80000000 initramfs.itb && bootm 0x80000000'])
        spec = yaml.safe_load(Path('.github/workflows/SBE1V1K.yaml').read_text())
        runs = [step.get('run', '') for step in spec['jobs']['installer']['steps']]
        prepare = runs.index('python scripts/boot_bundle.py prepare')
        self.assertIn('dotnet publish', runs[prepare + 1])
        package = runs[prepare + 3]
        exe = 'SBE1V1K 刷机助手.exe'
        self.assertIn(f"-NewName '{exe}' -PassThru", package)
        self.assertIn("Start-Process -FilePath $exe.FullName -ArgumentList '--check-bundle'", package)
        self.assertIn('-RedirectStandardError $checkLog', package)
        self.assertIn('if ($check.ExitCode -ne 0) { throw', package)
        self.assertLess(package.index('Get-Content -LiteralPath $checkLog'), package.index('$check.ExitCode'))
        self.assertLess(package.index('$check.ExitCode'), package.index('CreateFromDirectory'))
        self.assertIn(f'Copy-Item {GUIDE} output/', package.splitlines())
        for doc in ('README.md', GUIDE):
            self.assertIn(f'`{exe}`', Path(doc).read_text())
        self.assertIn('python3 /cache-scripts/pin_layout.py', str(spec['jobs']['firmware']['steps']))
        prepare += 1
        self.assertIn('dotnet run --project installer/SelfTest', runs[prepare + 1])
        self.assertIn('$env:GITHUB_WORKSPACE/output', runs[prepare + 1])
        self.assertIn('CreateFromDirectory', runs[prepare + 2])

    @staticmethod
    def wizard_nodes():
        # Only inspect the checked-in XAML, never a user-supplied file.
        window = ET.parse('installer/Assistant/Wizard.xaml').getroot()
        key = '{http://schemas.microsoft.com/winfx/2006/xaml}Name'
        return window, {e.get(key): e for e in window.iter() if key in e.attrib}

    def test_single_file_wizard(self):
        assistant = Path('installer/Assistant')
        project = ET.parse(assistant / 'Assistant.csproj')
        for prop in ('PublishSingleFile', 'IncludeNativeLibrariesForSelfExtract'):
            self.assertEqual(project.findtext('PropertyGroup/' + prop), 'true')
        self.assertNotEqual(project.findtext('PropertyGroup/PublishTrimmed'), 'true')
        window, names = self.wizard_nodes()
        self.assertEqual(window.get('Title'), 'SBE1V1K 刷机助手')
        for name, handler in [('Start', 'Run'), ('Resume', 'Run'), ('Open', 'OpenPage'), ('Stop', 'Finish')]:
            self.assertEqual(names[name].get('Click'), handler)
        for name in ('Open', 'Stop'):
            self.assertEqual(names[name].get('IsEnabled'), 'False')
        self.assertEqual(names['Adapters'].get('SelectionChanged'), 'AdapterChanged')
        self.assertEqual(window.get('Closing'), 'OnClosing')

    def test_guided_setup(self):
        _, nodes = self.wizard_nodes()
        self.assertIn('Connection', list(nodes))
        for panel, controls in [('Connection', ('Adapters', 'Confirmed', 'Next')),
                                ('Destination', ('Output', 'Start', 'Resume', 'Back')),
                                ('Session', ('Status', 'Cue', 'Open', 'Stop'))]:
            self.assertEqual(nodes[panel].get('Visibility', 'Visible'),
                             'Visible' if panel == 'Connection' else 'Collapsed')
            for control in controls:
                self.assertIn(nodes[control], nodes[panel].iter())
        self.assertEqual(nodes['Records'].get('IsExpanded'), 'False')
        self.assertIn(nodes['LogBox'], nodes['Records'].iter())
        self.assertNotIn(nodes['Cue'], nodes['Records'].iter())
        self.assertEqual(nodes['Next'].get('Click'), 'ContinueSetup')
        self.assertEqual(nodes['Back'].get('Click'), 'GoBack')
        self.assertEqual(nodes['Open'].get('Visibility'), 'Collapsed')

    def test_wizard_sidebar(self):
        _, nodes = self.wizard_nodes()
        self.assertIn('Sidebar', nodes)
        sidebar = nodes['Sidebar']
        self.assertIn(nodes['Steps'], sidebar.iter())
        self.assertTrue(nodes['Steps'].tag.endswith('}ItemsControl'))
        self.assertEqual(sidebar.get('Grid.RowSpan'), '2')
        self.assertEqual(nodes['Viewport'].get('Grid.Column'), '1')
        text = ''.join(sidebar.itertext())
        source = Path('installer/Assistant/Wizard.xaml').read_text()
        self.assertIn('<Run Text="© 2026 "/>', source)
        self.assertIn('<Run Text="RyanZ"/>', source)
        self.assertNotIn('<Run Text=" 制作"/>', source)
        self.assertIn('NavigateUri="https://ryanz.de"', source)
        self.assertIn('刷机助手', text)
        self.assertNotRegex(text, r'(?i)immortalwrt|openwrt')
        link = nodes['Repository']
        self.assertIn(link, sidebar.iter())
        self.assertEqual(link.get('NavigateUri'), 'https://github.com/yahuisme/sbe1v1k-immortalwrt')
        self.assertEqual(link.get('RequestNavigate'), 'OpenRepository')
        self.assertIn('CopyRepository', [e.get('Click') for e in link.iter()])

    def test_completion_layout_check(self):
        checks = Path('installer/Assistant/Wizard.Checks.cs').read_text()
        layout = checks.split('void LayoutPage()', 1)[1].split('void CheckSteps(', 1)[0]
        self.assertIn('Shell.UpdateLayout();', layout)
        self.assertLess(layout.index('Shell.Arrange('), layout.index('Shell.UpdateLayout();'))
        success = checks.split('await RunInstall(', 1)[1].split('done = null;', 1)[0]
        self.assertLess(success.index('LayoutPage();'), success.index('FinishInstall.ActualWidth <= 0'))
        self.assertIn('FinishInstall.ActualWidth > Success.ActualWidth', success)
        self.assertIn('Success.ActualWidth > Viewport.ActualWidth', success)

    def test_completion_page(self):
        _, nodes = self.wizard_nodes()
        self.assertIn('Success', list(nodes))
        page = nodes['Success']
        self.assertEqual(page.get('Visibility'), 'Collapsed')
        self.assertIn(page, nodes['Viewport'].iter())
        self.assertNotIn(page, nodes['Session'].iter())
        self.assertIn('LoginDetails', nodes)
        details = nodes['LoginDetails']
        self.assertEqual(details.get('IsExpanded'), 'False')
        self.assertIn('root', ''.join(details.itertext()))
        self.assertNotIn(nodes['FinishInstall'], details.iter())
        visible = ''.join(''.join(child.itertext()) for child in page if child is not details)
        for cue in ('自动重启', '断电', '拔线', '点「完成」'):
            self.assertIn(cue, visible)
        for cue in ('刷机完成', '固件写入完成', '自动重启', '自动获取 IP 和 DNS', '192.168.6.1', 'root', '核对'):
            self.assertIn(cue, ''.join(page.itertext()))
        self.assertEqual([(b.text, b.get('Click')) for b in page.iter() if b.tag.endswith('}Button')],
                         [('完成', 'Finish')])
        self.assertEqual(nodes['Done'].get('Stroke'), '{StaticResource SuccessGreen}')
        self.assertEqual(nodes['SuccessMark'].get('Stroke'), nodes['Done'].get('Stroke'))
        guide = Path(GUIDE).read_text().split('## 免拆安装与重装')[1].split('## 日常升级')[0]
        headings = [line for line in guide.splitlines() if line.startswith('### 0')]
        self.assertEqual(headings, [f'### {i:02}　{title}' for i, title in enumerate(
            ('连接设备', '安装准备', '引导与备份', '刷入固件', '刷机完成'), 1)])

    def test_setup_polish(self):
        assistant = Path('installer/Assistant')
        _, nodes = self.wizard_nodes()
        self.assertIn('NetworkHint', list(nodes))
        self.assertIn(nodes['NetworkHint'], nodes['Connection'].iter())
        self.assertIn('ManualAddress', nodes)
        self.assertEqual(nodes['ManualAddress'].get('Visibility'), 'Collapsed')
        self.assertIn('172.16.252.252', ''.join(nodes['ManualAddress'].itertext()))
        self.assertNotIn('自动安装', ''.join(nodes['Destination'].itertext()))
        self.assertEqual(nodes['UseAssistant'].get('IsChecked'), 'True')
        for option in ('UseWeb', 'BackupOnly'):
            self.assertIn(nodes[option], nodes['Modes'].iter())
            self.assertEqual(nodes[option].get('GroupName'), nodes['UseAssistant'].get('GroupName'))
        actions = list(nodes['Handoff'])
        self.assertLess(actions.index(nodes['Open']), actions.index(nodes['ShowBackup']))
        self.assertEqual(nodes['ShowBackup'].get('Click'), 'OpenBackup')
        self.assertEqual(nodes['Handoff'].get('Visibility'), 'Collapsed')
        self.assertIn('Steps', nodes)
        project = ET.parse(assistant / 'Assistant.csproj')
        icon = (assistant / project.findtext('PropertyGroup/ApplicationIcon')).read_bytes()
        self.assertEqual(icon[:4], b'\x00\x00\x01\x00')
        sizes = {icon[6 + i * 16] or 256 for i in range(int.from_bytes(icon[4:6], 'little'))}
        self.assertTrue({16, 32, 48, 256} <= sizes)

    def test_assistant_selftest_sources(self):
        # Protocol behavior runs in SelfTest; ensure it links the production code.
        project = Path('installer/SelfTest/SelfTest.csproj')
        compile_item, = ET.parse(project).findall('ItemGroup/Compile')
        included = set(project.parent.glob(compile_item.get('Include')))
        for pattern in compile_item.get('Exclude', '').split(';'):
            included.difference_update(project.parent.glob(pattern))
        for name in ('Dhcp.cs', 'Link.cs', 'Tftp.cs', 'Recovery.cs', 'Layout.cs'):
            self.assertIn(project.parent / '../Assistant' / name, included)

    def test_chainloader_boot_contract(self):
        src = Path('uboot/files/net/lwip/httpd_recovery.c').read_text()
        check = src.split('static bool recovery_is_sbe1v1k_chainloader_fit(', 1)[1].split('\n}', 1)[0]
        self.assertIn('fit_check_format(', check)
        self.assertIn('fdt_path_offset(fit, "/configurations/conf-1")', check)
        for node, key, value in [('configs', 'default', 'conf-1'), ('conf', 'kernel', 'kernel-1'),
                                 ('conf', 'fdt', 'fdt-1')]:
            self.assertIn(f'recovery_fit_string(fit, {node}, "{key}", "{value}")', check)
        for name in ('kernel-1', 'fdt-1', 'uboot-1'):
            self.assertIn(f'"/images/{name}"', check)
        ready = src.split('static bool recovery_boot_ready(void)\n{', 1)[1].split('\n}', 1)[0]
        self.assertIn('recovery_validate_chainloader_fit(fit, size)', ready)

    def test_reinstall_contract(self):
        _, nodes = self.wizard_nodes()
        self.assertEqual(nodes['KeepBoot'].get('GroupName'), nodes['Expanded'].get('GroupName'))
        self.assertEqual(nodes['KeepBoot'].get('Visibility'), 'Collapsed')
        self.assertNotIn('原厂机', Path('installer/Assistant/Wizard.Install.cs').read_text())
        source = Path('uboot/files/net/lwip/httpd_recovery.c').read_text()
        route = source.split('recovery_change_sbe1v1k_profile(', 1)[1].split('\n}', 1)[0]
        order = ['recovery_verify_sbe1v1k_gpt(source, true)', 'recovery_boot_image(', 'ENV_PREFLIGHT_BOOT',
                 'layout_id != active_sbe1v1k_layout', 'recovery_write_sbe1v1k_gpt(layout)',
                 'recovery_verify_sbe1v1k_gpt(layout, true)', 'recovery_install_chainloader_fit(',
                 'ENV_WRITE_BOOT', 'recovery_apply_sbe1v1k_layout(']
        self.assertEqual(sorted(order, key=route.index), order)
        self.assertIn('!boot_sha256[0]', route)
        self.assertNotIn('recovery_clone_sbe1v1k_hlos_1', source)
        parser = source.split('static int recovery_layout_from_uri(', 1)[1].split('\n}', 1)[0]
        for layout in ('mainline', 'large'):
            self.assertIn(f'"?from={layout}&layout="', parser)
            self.assertIn(f'strcmp(value, "{layout}")', parser)
        self.assertIn('return -EINVAL;', parser)
        self.assertIn('desc->lba - 34 <', source)
        self.assertIn('双向切换', Path(GUIDE).read_text())
        self.assertNotIn('大分区不能切回', Path(GUIDE).read_text())
        for key in ('boot_ready', 'boot_sha256'):
            self.assertIn(key, Path('installer/Assistant/Recovery.cs').read_text())
            self.assertEqual(source.count(r'\"' + key + r'\"'), 2)

    def test_assistant_profile(self):
        source = Path('installer/Assistant/Recovery.cs').read_text()
        profile = source.split('Device CheckProfile(')[1].split('static HttpClient')[0]
        checks = Path('installer/SelfTest/Program.cs').read_text()
        about = json.loads(checks.split('const string profileJson = """')[1].split('"""')[0])
        self.assertEqual(about['firmware_max'], 129 << 20)
        self.assertTrue(about['u_boot'].strip())
        for key in ('u_boot', 'layout', 'kernel_pad', 'rootarg', 'uboot_part', 'firmware_locked', 'firmware_max'):
            self.assertIn(key, about)
            self.assertIn(f'"{key}"', profile)

    def test_assistant_backup_boundaries(self):
        source = Path('installer/Assistant/Wizard.xaml.cs').read_text()
        run = source.split('async void Run(')[1].split('void OpenBackup(')[0]
        preflight = run.split('Tftp.BootAsync(')[0]
        self.assertIn('Recovery.CheckFolder(target, full)', preflight)
        self.assertIn('Images.AdjacentFirmware(', preflight)
        self.assertIn('firmware = Images.Firmware(path)', preflight)
        selection = source.split('void PickBackup(')[1].split('void PreferBackup(')[0]
        self.assertIn('SetFolder("")', selection.split('catch (Exception ex)')[1])
        self.assertIn('if (checkingFolder) SetFolder("");', run)
        committed = run.split('await Recovery.Save(')[1].split('catch (')[0]
        self.assertNotIn('ThrowIfCancellationRequested', committed)
        self.assertNotIn('WaitAsync(token)', committed)
        self.assertIn('catch (Recovery.Incompatible', run)
        self.assertIn('await Published(link, saved, backupOnly);', committed)
        self.assertIn('return done.Task;', source)
        recovery = Path('installer/Assistant/Recovery.cs').read_text()
        probe = recovery.split('DriveInfo CheckLocation(')[1].split('Task<Backup> SaveCritical(')[0]
        for check in ('DriveType.Fixed', 'AvailableFreeSpace', 'FileMode.CreateNew', 'Flush(', 'Delete('):
            self.assertIn(check, probe)
        publish = recovery.split('Task<Backup> SaveCritical(')[1]
        self.assertIn('CheckFolder(folder', publish)
        self.assertLess(publish.index('VerifyAsync(token)'), publish.index('Directory.Move('))
        self.assertIn('Task<Backup> Save(HttpClient', recovery)
        self.assertIn('await WaitPage(client, token);', recovery.split('Task<Backup> Save(HttpClient')[1])
        self.assertIn('await Recovery.Save(client,', Path('installer/SelfTest/Program.cs').read_text())
        handoff = source.split('Task<bool> PrepareHandoff(')[1].split('void BrowserHandoff(')[0]
        self.assertLess(handoff.index('VerifyAsync('), handoff.index('BrowserHandoff();'))
        self.assertIn('if (await PrepareHandoff())', source)

    def test_assistant_browser_fallback(self):
        _, nodes = self.wizard_nodes()
        self.assertIn('InstallAddress', nodes)
        self.assertIn(nodes['InstallAddress'], nodes['Session'].iter())
        self.assertNotIn(nodes['InstallAddress'], nodes['Handoff'].iter())
        self.assertTrue(nodes['InstallAddress'].tag.endswith('}TextBox'))
        self.assertEqual(nodes['InstallAddress'].get('IsReadOnly'), 'True')
        self.assertEqual(nodes['Manual'].get('Visibility'), 'Collapsed')
        self.assertIn(nodes['InstallAddress'], nodes['Manual'].iter())
        fallback = nodes['Fallback']
        self.assertTrue(fallback.tag.endswith('}Expander'))
        self.assertEqual(fallback.get('IsExpanded'), 'False')
        self.assertIn(nodes['InstallAddress'], fallback.iter())
        self.assertIn('尚未写入', ''.join(fallback.itertext()))
        warnings = ''.join(node.text or '' for node in nodes['Manual'] if node is not fallback)
        for cue in ('状态不明', '断电', '拔线', '改网', '刷新', '重启', '重复提交'):
            self.assertIn(cue, warnings)

    def test_delayed_flash_reserves_storage(self):
        source = Path('uboot/files/net/lwip/httpd_recovery.c').read_text()
        finished = source.split('void httpd_post_finished(', 1)[1].split('\n}', 1)[0]
        self.assertRegex(finished, r'flash_request = -1;\s+sys_timeout\(FLASH_START_DELAY_MS, post_delay_cb, NULL\);')
        self.assertRegex(source, r'post_delay_cb\(void \*arg\)[^}]+flash_request = 1;')
        self.assertRegex(source, r'if \(flash_request > 0\) \{[^}]+flash_image\(&status_leds\);\s+flash_request = 0;')
        busy = source.split('static bool recovery_storage_busy(void)', 1)[1].split('\n}', 1)[0]
        for flag in ('post_connection', 'flash_request', 'prepare_request', 'restore_prepare_request'):
            self.assertRegex(busy, rf'\b{flag}\b')
        for entry, before in [('httpd_post_begin', 'post_ok = 0'), ('recovery_open_backup', 'blk_get_device_by_str'),
                              ('recovery_open_partitions', 'blk_get_device_by_str')]:
            body = source.split(entry + '(', 1)[1].split('\n}', 1)[0]
            self.assertLess(body.index('recovery_storage_busy()'), body.index(before))

    def test_stock_recovery_network(self):
        # Stock Reset checks the /16 lease and requests the first image at a fixed IP.
        guide = Path(GUIDE).read_text()
        wizard, _ = self.wizard_nodes()
        fields = [node.text for node in wizard.iter() if node.tag.endswith('}TextBlock')]
        for label, value in [('电脑 IPv4', '172.16.252.252'), ('子网掩码', '255.255.0.0')]:
            self.assertEqual(fields[fields.index(label) + 1], value)
        for path in ('README.md', GUIDE, 'installer/Assistant/Link.cs', 'installer/Assistant/Wizard.xaml'):
            self.assertNotIn('/16', Path(path).read_text(), path)
        for value in ('172.16.252.252', '255.255.0.0', 'http://172.16.252.1/', 'http://192.168.6.1/'):
            self.assertIn(value, guide)
        source = Path('uboot/files/net/lwip/httpd_recovery.c').read_text().splitlines()
        for key, value in [('STATIC_IPADDR', '172.16.252.1'), ('STATIC_NETMASK', '255.255.0.0'),
                           ('DHCP_CLIENT_IPADDR', '172.16.252.252'), ('DHCP_BROADCAST_IPADDR', '172.16.255.255')]:
            self.assertIn(['#define', 'RECOVERY_' + key, f'"{value}"'], [line.split() for line in source])

    def test_first_install_handoff(self):
        wizard = Path('installer/Assistant/Wizard.xaml.cs').read_text()
        page = Path('installer/Assistant/Wizard.xaml').read_text()
        self.assertIn('打开网页安装', page)
        self.assertIn('Verified(saved, backupOnly);', wizard)
        self.assertIn('Open.IsEnabled = !backupOnly && UseWeb.IsChecked == true;', wizard)
        self.assertIn('Recovery.Home + "#layout"', wizard)
        self.assertIn('Open.IsEnabled = false;', wizard.split('void OpenPage(')[1].split('bool RequestStop')[0])
        guide = Path(GUIDE).read_text().split('## 免拆安装与重装')[1].split('## 日常升级')[0]
        self.assertNotIn('SBE1V1K_REPARTITION', guide)
        _, nodes = self.wizard_nodes()
        hint = ''.join(nodes['InstallHint'].itertext()).strip()
        self.assertEqual(hint, '将清空系统和配置。')
        self.assertIn('勿断电、拔线、重启或退出助手', Path('installer/Assistant/Wizard.Install.cs').read_text())
        self.assertNotRegex(hint, '选择布局|预检固件|上传同一份固件')
        self.assertNotIn('打开备份文件夹', guide)
        order = ['### 04　刷入固件', '备份已完成', '默认（mainline）', '大分区（large）',
                 '仅重装系统', '完整安装', '### 05　刷机完成', '固件写入完成', '首次登录', '打开网页安装',
                 '选择固件', '已识别双布局固件', '已备份，确认保留原厂底层引导', '核对失败',
                 '就绪', 'Web U-Boot 已安装', '请上传已检查的固件', '上传并刷入固件']
        self.assertEqual(sorted(order, key=guide.index), order)
        self.assertIn('备份所有分区', guide)
        self.assertEqual(nodes['Write'].get('Click'), 'InstallNow')
        self.assertEqual(nodes['Standard'].get('IsChecked'), 'True')
        self.assertEqual(nodes['Automatic'].get('Visibility'), 'Collapsed')

    def test_wizard_exit_and_login(self):
        wizard = Path('installer/Assistant/Wizard.xaml.cs').read_text()
        guide = Path(GUIDE).read_text()
        verified = wizard.split('void Verified(')[1].split('async void Run(')[0]
        self.assertIn('Stop.Visibility = backupOnly ? Visibility.Visible : Visibility.Collapsed;', verified)
        handoff = wizard.split('void BrowserHandoff()')[1].split('bool RequestStop')[0]
        self.assertIn('Stop.Visibility = Visibility.Visible;', handoff)
        self.assertIn('Stop.Content = "完成";', handoff)
        self.assertIn('结束助手', wizard)
        for cue in ('自动获取 IP 和 DNS', '192.168.6.1', '恢复原网络设置', '改网'):
            self.assertIn(cue, wizard)
        self.assertIn('Recovery.CheckFolder(', wizard.split('void PickBackup(')[1].split('void Present(')[0])
        self.assertNotIn('「写入完成」', wizard)
        stop = wizard.split('bool RequestStop()')[1].split('void Finish(')[0]
        self.assertRegex(handoff, '固件写入完成.*自动重启.*点「完成」')
        self.assertIn('固件写入完成', stop)
        for text in (stop, guide.split('**写入报错或状态不明？**')[1]):
            self.assertRegex(text, '写入结果未确认.*固件上传后.*亲眼看到设备自动重启')
        self.assertIn('退出不代表写入成功', stop)
        self.assertIn('MessageBoxResult.No', stop)
        self.assertIn('从未开始写入', stop)
        self.assertRegex(stop, '刷新.*重复提交')
        self.assertIn('仅备份（已在恢复页）', guide)
        self.assertNotRegex(guide + wizard, '另存|仅结束备份|复制到另一块磁盘')
        self.assertIn('自动获取 IP 和 DNS', guide)
        self.assertNotIn('退出助手，正常重启', guide)

    def test_install_waits_follow_progress(self):
        install = Path('installer/Assistant/Install.cs').read_text()
        self.assertIn('CancellationTokenSource(TimeSpan.FromMinutes(30))', install)
        expect = install.split('async Task Expect(')[1].split('        report(Phase.Check);')[0]
        self.assertIn('int done = Field("done");', expect)
        self.assertIn('const int idleMinutes = 4;', expect)
        self.assertIn('wait.CancelAfter(TimeSpan.FromMinutes(idleMinutes));', expect)
        self.assertIn('done > lastDone', expect)
        self.assertIn('phase != lastPhase', expect)

    def test_web_result_wait_and_unsupported_factory_message(self):
        page = Path('uboot/files/lib/lwip/httpd/htdocs/index.html').read_text()
        self.assertIn('const RESULT_TIMEOUT_MS=90000;', page)
        self.assertIn('resultTimer=setTimeout(function(){unconfirmed("")},RESULT_TIMEOUT_MS);', page)
        self.assertIn('未识别到受支持的原厂分区布局，请停止操作；不要切换布局或刷写。', page)
        self.assertIn('.file-name.selected{color:var(--ink);font-weight:640;white-space:normal;overflow-wrap:break-word;word-break:normal;', page)
        self.assertIn('@media(max-width:620px)', page)
        self.assertIn('.workspace{padding:22px 19px 32px}', page)

    def test_one_elevation(self):
        directory = Path('installer/Assistant')
        ui = (directory / 'Wizard.Network.cs').read_text()
        close = (directory / 'Wizard.xaml.cs').read_text()
        program = (directory / 'Program.cs').read_text()
        self.assertNotIn('Verb = "runas"', ui)
        self.assertIn('AdapterLease.Open', ui)
        self.assertIn('await FinishAddress(lease)', close)
        self.assertIn('await lease.Finish(!leaveNetwork)', ui)
        self.assertIn('leaveNetwork = true', (directory / 'Wizard.Install.cs').read_text())
        self.assertIn('AdapterLease.Run', program)
        self.assertNotIn('requireAdministrator', (directory / 'Assistant.csproj').read_text())
        lease = (directory / 'AdapterLease.cs').read_text()
        self.assertEqual(lease.count('Verb = "runas"'), 1)
        self.assertIn('GetNamedPipeClientProcessId', lease)
        self.assertIn('GetNamedPipeServerProcessId', lease)
        self.assertIn('store=active', lease)
        self.assertIn('UseShellExecute = false', lease)
        self.assertIn('一次授权', Path(GUIDE).read_text())

    def test_hold_until_identified(self):
        ui = Path('installer/Assistant/Wizard.xaml.cs').read_text()
        transfer = Path('installer/Assistant/Tftp.cs').read_text()
        hold = ui.split('void Prompt(')[1].split('void PageReady(')[0]
        self.assertNotIn('松开 Reset', hold + transfer)
        self.assertNotIn('再次按', hold + transfer)
        self.assertIn('引导传输限时 5 分钟', transfer)
        self.assertIn('松开 Reset', ui.split('void PageReady(')[1].split('void BackupProgress(')[0])

    def test_recovery_cues(self):
        guide = Path(GUIDE).read_text()
        self.assertIn('暂时关闭 Wi-Fi、VPN 和虚拟网卡', guide)
        self.assertNotIn('ncpa.cpl', guide)
        first, recovery = guide.split('## 网页恢复 · Web U-Boot')
        prompts = ['按住 Reset，接通电源', '保持按住 Reset', '松开 Reset']
        self.assertNotIn('再次按住', first)
        self.assertEqual(sorted(prompts, key=first.index), prompts)
        handoff = first.split('仅备份后继续首装', 1)[-1].split('1. 在网页', 1)[0]
        steps = ['退出助手', '手动设置', '打开[安装页]']
        self.assertEqual(sorted(steps, key=handoff.index), steps)
        recovery = recovery.split('## 常见问题')[0]
        self.assertNotIn('二阶段', recovery)
        self.assertNotIn('安装 Web U-Boot', recovery)
        cues = ['接通电源', '绿灯', '5 秒', '按住 Reset', '彩色', '松开 Reset',
                'http://172.16.252.1/', '选择固件', '固件写入完成', 'http://192.168.6.1/']
        self.assertEqual(sorted(cues, key=recovery.index), cues)

    def test_boot_sources(self):
        root = Path('uboot/files')
        pins = Path('uboot/upstream.sha256').read_text().splitlines()
        paths = [line.split('  ')[1] for line in pins]
        self.assertEqual(paths, sorted(p.relative_to(root).as_posix() for p in root.rglob('*') if p.is_file()))
        self.assertEqual({'licenses/files/' + p for p in paths},
                         {p for p in boot_bundle.FILES if p.startswith('licenses/files/')})
        self.assertIn('licenses/upstream.sha256', boot_bundle.FILES)
        self.assertEqual(boot_bundle.PAGE, 'licenses/files/lib/lwip/httpd/htdocs/index.html')
        self.assertIn(boot_bundle.PAGE, boot_bundle.FILES)

    def test_staging(self):
        payload = {name: b'payload:' + name.encode() for name in boot_bundle.FILES}
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            image = root / 'firmware' / IMAGE
            archive = root / 'installer' / ASSISTANT
            image.parent.mkdir()
            archive.parent.mkdir()
            image.write_bytes(b'firmware')

            def package(bundle, guide=Path(GUIDE).read_bytes()):
                with ZipFile(archive, 'w') as z:
                    z.writestr(GUIDE, guide)
                    z.writestr('SBE1V1K 刷机助手.exe', b'fixture')
                    for name, data in bundle.items():
                        z.writestr(name, data)

            def digest(path):
                return hashlib.sha256(path.read_bytes()).hexdigest()

            output = root / 'output'
            bundle = root / 'bundle'
            for name, data in payload.items():
                (bundle / name).parent.mkdir(exist_ok=True, parents=True)
                (bundle / name).write_bytes(data)
            binding = boot_bundle.binding(bundle)
            pins = root / 'BootPins.g.cs'
            with self.assertRaisesRegex(ValueError, 'Invalid boot'):
                boot_bundle.prepare(bundle, root / 'output', pins, '0' * 64)
            self.assertFalse(pins.exists())
            boot_bundle.prepare(bundle, root / 'prepared', pins, binding)
            for value in (IMAGE, boot_bundle.PAGE):
                self.assertIn(f'"{value}"', pins.read_text())
            for name in (boot_bundle.FIRST, boot_bundle.SECOND):
                self.assertIn(digest(bundle / 'boot' / name), pins.read_text())
            package(payload)
            with self.assertRaisesRegex(ValueError, 'Invalid boot'):
                stage(root, output, digest(image), digest(archive), '0' * 64)
            for a, b in [('1'*64, digest(archive)), (digest(image), '1'*64)]:
                with self.assertRaises(ValueError):
                    stage(root, output, a, b, binding)
            package(payload, b'outdated guide')
            with self.assertRaisesRegex(ValueError, 'assistant guide'):
                stage(root, output, digest(image), digest(archive), binding)
            self.assertFalse(output.exists())
            package(payload, Path(GUIDE).read_text().replace('\n', '\r\n').encode())
            stage(root, output, digest(image), digest(archive), binding)
            self.assertEqual((output / 'recovery.html').read_bytes(), payload[boot_bundle.PAGE])
            with ZipFile(output / ASSISTANT) as final:
                self.assertEqual(final.read(GUIDE).replace(b'\r\n', b'\n'), Path(GUIDE).read_text().encode())
                self.assertEqual(final.read('boot/firmware.sha256'), (digest(image) + '\n').encode())
                self.assertEqual(set(final.namelist()), set(payload) | {
                    GUIDE, 'SBE1V1K 刷机助手.exe', 'boot/firmware.sha256'})
            self.assertNotEqual(digest(output / ASSISTANT), digest(archive))
            proof = output / 'accepted-images.json'
            self.assertEqual({p.name for p in verify(output, proof, digest(proof))}, set(ASSETS))
            self.assertEqual(len(json.loads(proof.read_text())['images']), 3)
            self.assertEqual((output / 'SHA256SUMS').read_text(),
                             f'{digest(image)}  {IMAGE}\n{digest(output / ASSISTANT)}  {ASSISTANT}\n')
            (output / IMAGE).write_bytes(b'changed')
            with self.assertRaises(ValueError):
                verify(output, proof, digest(proof))
            def reject(bundle, reason):
                package(bundle)
                with self.assertRaisesRegex(ValueError, reason):
                    stage(root, root / 'bad', digest(image), digest(archive), binding)
                self.assertFalse((root / 'bad').exists())

            # A correct outer hash does not excuse a broken member CRC.
            for sample in (b'fixture', payload[boot_bundle.PAGE]):
                package(payload)
                archive.write_bytes(archive.read_bytes().replace(sample, b'!' * len(sample), 1))
                with self.assertRaisesRegex(BadZipFile, 'CRC'):
                    stage(root, root / 'bad', digest(image), digest(archive), binding)
                self.assertFalse((root / 'bad').exists())

            reject({}, 'Missing boot')
            for name, data in payload.items():
                with self.subTest(name=name):
                    reject({k: v for k, v in payload.items() if k != name}, 'Missing boot')
                    reject({**payload, name: b'x' * len(data)}, 'Invalid boot')
            for extra in ('boot/firmware.sha256', 'SBE1V1K.exe', 'coreclr.dll', 'zh-Hans/test.dll', 'createdump.exe',
                          'boot.img', 'boot/initramfs.itb', 'backup.bin', 'boot/../x',
                          'boot/' + boot_bundle.FIRST.upper(), 'licenses/extra', 'boot//x'):
                with self.subTest(extra=extra):
                    reject({**payload, extra: b'forbidden'}, 'Unexpected assistant member')