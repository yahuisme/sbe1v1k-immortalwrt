import hashlib
import json
from pathlib import Path
import re
import subprocess
import tempfile
import unittest
import xml.etree.ElementTree as ET
from unittest.mock import patch
from zipfile import BadZipFile, ZipFile

import yaml
from scripts import boot_bundle
from scripts.stage import stage
from scripts.verify_staged import ASSETS, ASSISTANT, IMAGE, WEB_UBOOT, collect, verify


GUIDE = 'sbe1v1k-first-flash.md'
EN_GUIDE = 'sbe1v1k-first-flash.en.md'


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
        self.assertIn('patch', install.split())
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
        self.assertIn('build-record/built-at.txt', upload['with']['path'].splitlines())
        prepare, = (s['run'] for s in jobs['firmware']['steps'] if '/cache-scripts/packages.sh' in s.get('run', ''))
        for record in ('immortalwrt.txt', 'feeds.conf'):
            self.assertLess(prepare.index('/build-record/' + record), prepare.index('/cache-scripts/packages.sh'))
        self.assertEqual(steps[-2]['id'], 'stage')
        block = steps[-2]['run']
        self.assertLess(block.index('python3 scripts/stage.py'), block.index('node tests/recovery.test.js'))
        self.assertLess(block.index('node tests/recovery.test.js'), block.index('echo "acceptance='))
        self.assertFalse(spec['concurrency']['cancel-in-progress'])
        for name in ('firmware', 'installer'):
            self.assertEqual(jobs[name].get('permissions', spec['permissions'])['contents'], 'read')
        download, = [s['with'] for s in steps if 'artifact-ids' in s.get('with', {})]
        self.assertEqual(download['artifact-ids'].split(','), [
            '${{ needs.firmware.outputs.artifact }}', '${{ needs.installer.outputs.artifact }}'])
        self.assertEqual(download['path'], 'inputs')
        self.assertFalse(download.get('merge-multiple', False))
        self.assertEqual(download['digest-mismatch'], 'error')

    def test_release_source(self):
        jobs = yaml.safe_load(Path('.github/workflows/SBE1V1K.yaml').read_text())['jobs']
        block = jobs['release']['steps'][-2]['run']
        prepare = block[:block.index('python3 scripts/stage.py')]
        script = block[block.index('core=$('):block.index('echo "acceptance=')]
        with tempfile.TemporaryDirectory() as tmp:
            # Partial reruns can pair artifacts from different attempts.
            Path(tmp, 'inputs/firmware-1').mkdir(parents=True)
            self.assertNotEqual(subprocess.run(['bash', '-ec', prepare], cwd=tmp, capture_output=True).returncode, 0)
        with tempfile.TemporaryDirectory() as tmp:
            for name in ('firmware-1', 'assistant-2'):
                Path(tmp, 'inputs', name).mkdir(parents=True)
            subprocess.run(['bash', '-ec', prepare], cwd=tmp, check=True)
            self.assertTrue(Path(tmp, 'inputs/installer').is_dir())
            inputs = Path(tmp, 'inputs/firmware')
            output = Path(tmp, 'firmware')
            output.mkdir()
            core = 'abcdef12' * 5
            (inputs / 'immortalwrt.txt').write_text(core + '\n')
            (inputs / 'built-at.txt').write_text('1767398400\n')
            for revision in ('r51-abcdef12', 'r51-12345678', 'r51-a'):
                (inputs / 'metadata.json').write_text(json.dumps({'version': {'revision': revision}}))
                result = subprocess.run(['bash', '-ec', script], cwd=tmp, capture_output=True, text=True)
                if revision == 'r51-abcdef12':
                    self.assertEqual(result.returncode, 0, result.stderr)
                    notes = (output / 'release-notes.md').read_text()
                    self.assertIn('/immortalwrt/commit/' + core, notes)
                    self.assertIn('`SBE1V1K-Web-U-Boot.itb`', notes)
                    self.assertIn('/sbe1v1k-first-flash.md#web-uboot)', notes)
                    self.assertIn('已安装本项目', notes)
                    self.assertIn('大分区（expanded）', notes)
                    self.assertNotRegex(notes, r'旧版?大分区|\blarge\b')
                    self.assertIn(f'/{EN_GUIDE}#first)', notes)
                    self.assertIn('不改变分区布局和系统', notes)
                    self.assertEqual((output / 'version.txt').read_text().strip(), 'SBE1V1K-ImmortalWrt-r51-26.01.03_08.00.00')
                else:
                    self.assertNotEqual(result.returncode, 0)
                    self.assertIn('Firmware revision does not match', result.stdout)

    def test_offline_assistant(self):
        assistant = Path('installer/Assistant')
        for file in ('Images.cs', 'Wizard.xaml', 'Wizard.xaml.cs'):
            source = (assistant / file).read_text()
            if file == 'Wizard.xaml':
                # Only the project and author links may leave the offline UI.
                for link in (
                    'NavigateUri="https://github.com/yahuisme/sbe1v1k-immortalwrt"',
                    'NavigateUri="https://ryanz.de"',
                ):
                    self.assertEqual(source.count(link), 1)
                    source = source.replace(link, '')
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
        steps = spec['jobs']['installer']['steps']
        prepare, = (i for i, step in enumerate(steps) if step.get('run') == 'python scripts/boot_bundle.py prepare')
        sdk = json.loads(Path('global.json').read_text())['sdk']
        self.assertEqual(sdk, {'version': '8.0.100', 'rollForward': 'latestFeature'})
        self.assertFalse(any('dotnet new' in step.get('run', '') for step in steps))
        publish, protocols, window, package, upload = steps[prepare + 1:]
        self.assertIn('dotnet publish', publish['run'])
        self.assertEqual(publish['id'], 'publish')
        self.assertIn('dotnet run --project installer/SelfTest', protocols['run'])
        self.assertIn('$env:GITHUB_WORKSPACE/output', protocols['run'])
        # A protocol failure must not hide WPF errors or allow packaging/upload.
        self.assertEqual(window['if'], "${{ !cancelled() && steps.publish.outcome == 'success' }}")
        for step in (publish, protocols, window, package, upload):
            self.assertNotIn('continue-on-error', step)
            if step is not window:
                self.assertNotIn('if', step)
        self.assertEqual((package['id'], upload['id']), ('package', 'artifact'))
        smoke = window['run']
        package = package['run']
        exe = 'SBE1V1K-Flash-Assistant.exe'
        self.assertIn(f"-NewName '{exe}' -PassThru", smoke)
        self.assertIn("Start-Process -FilePath $exe.FullName -ArgumentList '--check-bundle'", smoke)
        self.assertIn('-RedirectStandardError $checkLog', smoke)
        self.assertIn('if ($check.ExitCode -ne 0) { throw', smoke)
        self.assertLess(smoke.index('Get-Content -LiteralPath $checkLog'), smoke.index('$check.ExitCode'))
        self.assertNotIn('CreateFromDirectory', smoke)
        self.assertEqual(ASSISTANT, 'SBE1V1K-Flash-Assistant-win-x64.zip')
        self.assertIn(f"$zip = '{ASSISTANT}'", package.splitlines())
        self.assertEqual(upload['with']['path'], ASSISTANT)
        self.assertIn('CreateFromDirectory', package)
        self.assertIn(f'Copy-Item {GUIDE} output/', package.splitlines())
        self.assertIn(f'Copy-Item {EN_GUIDE} output/', package.splitlines())
        for doc in ('README.md', 'README.en.md', GUIDE, EN_GUIDE):
            text = Path(doc).read_text()
            self.assertIn(f'`{exe}`', text)
            self.assertIn(f'`{ASSISTANT}`', text)
        self.assertIn('python3 /cache-scripts/pin_layout.py', str(spec['jobs']['firmware']['steps']))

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
        for name, handler in [('Start', 'Run'), ('Resume', 'Run'), ('ShowBackup', 'OpenBackup'), ('Stop', 'Finish')]:
            self.assertEqual(names[name].get('Click'), handler)
        for name in ('Start', 'Resume', 'Stop'):
            self.assertEqual(names[name].get('IsEnabled'), 'False')
        self.assertEqual(names['Adapters'].get('SelectionChanged'), 'AdapterChanged')
        self.assertEqual(window.get('Closing'), 'OnClosing')

    def test_guided_setup(self):
        _, nodes = self.wizard_nodes()
        self.assertIn('Connection', list(nodes))
        for panel, controls in [('Connection', ('Adapters', 'Confirmed', 'Next')),
                                ('Destination', ('Output', 'Start', 'Resume', 'Back')),
                                ('Session', ('Status', 'Cue', 'InstallOptions', 'ShowBackup', 'Stop'))]:
            self.assertEqual(nodes[panel].get('Visibility', 'Visible'),
                             'Visible' if panel == 'Connection' else 'Collapsed')
            for control in controls:
                self.assertIn(nodes[control], nodes[panel].iter())
        self.assertEqual(nodes['Records'].get('IsExpanded'), 'False')
        self.assertIn(nodes['LogBox'], nodes['Records'].iter())
        self.assertNotIn(nodes['Cue'], nodes['Records'].iter())
        self.assertEqual(nodes['Next'].get('Click'), 'ContinueSetup')
        self.assertEqual(nodes['Back'].get('Click'), 'GoBack')
        self.assertEqual(nodes['ShowBackup'].get('Visibility'), 'Collapsed')

    def test_flashing_version(self):
        _, nodes = self.wizard_nodes()
        version = nodes['ToolVersion'].get('Text')
        self.assertIn(nodes['ToolVersion'], nodes['Sidebar'].iter())
        self.assertRegex(version, r'^\d{8}-r[1-9]\d*$')
        page = Path('uboot/files/lib/lwip/httpd/htdocs/index.html').read_text()
        sidebar = page.split('<aside class="sidebar">', 1)[1].split('</aside>', 1)[0]
        self.assertIn(f'<span id="tool-version">{version}</span>', sidebar)
        for doc in ('README.md', 'README.en.md'):
            rows = Path(doc).read_text().splitlines()
            for asset in (ASSISTANT, WEB_UBOOT):
                with self.subTest(doc=doc, asset=asset):
                    row, = (line for line in rows if line.startswith(f'| `{asset}` |'))
                    self.assertEqual(row.split('|')[2].strip(), f'`{version}`')
        footer = ET.fromstring(sidebar[sidebar.index('<footer'):])
        links = footer.findall('.//a')
        self.assertEqual([link.get('href') for link in links],
                         [nodes[key].get('NavigateUri') for key in ('Repository', 'Author')])
        self.assertEqual([link.text for link in links], ['GitHub 仓库 ↗', 'RyanZ'])
        self.assertIn('© 2026 RyanZ', ''.join(footer.itertext()))
        for link in links:
            self.assertEqual(link.get('target'), '_blank')
            self.assertEqual(link.get('rel'), 'noopener noreferrer')
        self.assertNotIn('footer-version', page)
        self.assertNotIn('textContent=data.u_boot', page)

    def test_wizard_sidebar(self):
        _, nodes = self.wizard_nodes()
        self.assertIn('Sidebar', nodes)
        sidebar = nodes['Sidebar']
        self.assertIn(nodes['Steps'], sidebar.iter())
        self.assertTrue(nodes['Steps'].tag.endswith('}ItemsControl'))
        self.assertEqual(sidebar.get('Grid.RowSpan'), '2')
        self.assertEqual(nodes['MainPane'].get('Grid.Column'), '1')
        self.assertIn(nodes['Viewport'], nodes['MainPane'].iter())
        text = ''.join(sidebar.itertext())
        source = Path('installer/Assistant/Wizard.xaml').read_text()
        self.assertIn('<Run Text="© 2026 "/>', source)
        self.assertIn('<Run Text="RyanZ"/>', source)
        self.assertNotIn('<Run Text=" 制作"/>', source)
        author = nodes['Author']
        self.assertIn(author, sidebar.iter())
        self.assertEqual(author.get('NavigateUri'), 'https://ryanz.de')
        self.assertEqual(author.get('RequestNavigate'), 'OpenLink')
        self.assertIn('刷机助手', text)
        self.assertNotRegex(text, r'(?i)immortalwrt|openwrt')
        link = nodes['Repository']
        self.assertIn(link, sidebar.iter())
        self.assertEqual(link.get('NavigateUri'), 'https://github.com/yahuisme/sbe1v1k-immortalwrt')
        self.assertEqual(link.get('RequestNavigate'), 'OpenLink')
        wizard = Path('installer/Assistant/Wizard.xaml.cs').read_text()
        handler = wizard.split('void OpenLink(')[1].split('void CopyRepository(')[0]
        self.assertIn('new ProcessStartInfo(e.Uri.AbsoluteUri)', handler)
        self.assertIn('active != null', handler)
        self.assertIn('CopyRepository', [e.get('Click') for e in link.iter()])

    def test_completion_layout_check(self):
        checks = Path('installer/Assistant/Wizard.Checks.cs').read_text()
        layout = checks.split('void LayoutPage()', 1)[1].split('void CheckSteps(', 1)[0]
        self.assertIn('Shell.UpdateLayout();', layout)
        self.assertLess(layout.index('Shell.Arrange('), layout.index('Shell.UpdateLayout();'))
        success, = (block.split('done = null;', 1)[0] for block in checks.split('await RunInstall(')[1:]
                    if 'return Task.CompletedTask;' in block.split('});', 1)[0])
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
        self.assertIn('管理地址和账号见固件发布说明', ''.join(details.itertext()))
        self.assertNotIn(nodes['FinishInstall'], details.iter())
        self.assertIs(list(page)[list(page).index(nodes['FinishInstall']) - 1], nodes['RestoreTip'])
        self.assertEqual(nodes['RestoreTip'].get('Visibility', 'Visible'), 'Visible')
        visible = ''.join(''.join(child.itertext()) for child in page if child is not details)
        for cue in ('自动重启', '断电', '拔线', '再点击「完成」'):
            self.assertIn(cue, visible)
        for cue in ('刷机完成', '请勿断电或拔线', '自动重启', '恢复网卡原设置', '固件发布说明', '核对'):
            self.assertIn(cue, ''.join(page.itertext()))
        self.assertEqual([(b.text, b.get('Click')) for b in page.iter() if b.tag.endswith('}Button')],
                         [('完成', 'Finish')])
        self.assertEqual(nodes['Done'].get('Stroke'), '{StaticResource SuccessGreen}')
        self.assertEqual(nodes['SuccessMark'].get('Stroke'), nodes['Done'].get('Stroke'))
        guide = Path(GUIDE).read_text().split('## 免拆安装与重装')[1].split('## 日常升级')[0]
        headings = [line for line in guide.splitlines() if line.startswith('### 0')]
        self.assertEqual(headings, [f'### {i:02}　{title}' for i, title in enumerate(
            ('连接设备', '安装准备', '引导与备份', '刷入固件', '刷机完成'), 1)])

    def test_backup_scope_and_intent(self):
        _, nodes = self.wizard_nodes()
        choices = [e for e in nodes['Destination'].iter() if e.tag.endswith('}RadioButton')]
        self.assertEqual([''.join(e.itertext()).strip() for e in choices],
                         ['备份关键分区（推荐）', '备份所有分区（耗时较长）'])
        critical, full = choices
        self.assertTrue(critical.get('GroupName'))
        self.assertEqual(critical.get('GroupName'), full.get('GroupName'))
        self.assertEqual(critical.get('IsChecked'), 'True')
        self.assertNotEqual(full.get('IsChecked'), 'True')
        only, = [e for e in nodes['Destination'].iter() if e.tag.endswith('}CheckBox')]
        self.assertIs(only, nodes['BackupOnly'])
        self.assertNotEqual(only.get('IsChecked'), 'True')
        self.assertEqual(''.join(only.itertext()).strip(), '仅备份，不刷入固件')
        self.assertEqual(nodes['Start'].text, '引导并备份')
        alternate = nodes['ChooseImage']
        self.assertEqual((alternate.text, alternate.get('Click')), ('选择其他固件…', 'Run'))
        self.assertEqual(alternate.get('Visibility'), 'Collapsed')
        self.assertIn(f'**{alternate.text}**', Path(GUIDE).read_text())
        self.assertEqual(nodes['Resume'].get('Visibility'), 'Collapsed')

    def test_connection_viewport(self):
        _, nodes = self.wizard_nodes()
        self.assertEqual(nodes['Viewport'].get('SizeChanged'), 'FitSetup')
        self.assertIn(nodes['ConnectionArt'], nodes['Connection'].iter())
        self.assertIn(nodes['CompletionArt'], nodes['Success'].iter())
        self.assertEqual(nodes['Viewport'].get('VerticalScrollBarVisibility'), 'Auto')
        checks = Path('installer/Assistant/Wizard.Checks.cs').read_text()
        self.assertIn('action == Write ? WriteBar : Viewport', checks)
        self.assertIn('TransformToAncestor(pane)', checks)
        self.assertIn('CheckViewport(Next', checks)
        self.assertIn('CheckViewport(FinishInstall, "restoring")', checks)
        self.assertIn('Confirmed.IsChecked = true;', checks)
        self.assertNotIn('action.BringIntoView()', checks)
        self.assertIn('Viewport.ScrollToVerticalOffset(', Path('installer/Assistant/Wizard.xaml.cs').read_text())

    def test_setup_polish(self):
        assistant = Path('installer/Assistant')
        _, nodes = self.wizard_nodes()
        self.assertIn('NetworkHint', list(nodes))
        self.assertIn(nodes['NetworkHint'], nodes['Connection'].iter())
        wizard = (assistant / 'Wizard.xaml.cs').read_text()
        for event in ('Checked', 'Unchecked'):
            self.assertEqual(nodes['Confirmed'].get(event), 'UpdateNext')
        update = wizard.split('void UpdateNext(')[1].split('void SetupUnverified(')[0]
        self.assertIn('Next.IsEnabled = Connected;', update)
        self.assertIn('UpdateAutomaticHint();', update)
        self.assertIn('UpdateAutomaticHint();', wizard.split('void NetworkResult(')[1].split('void UpdateAutomaticHint(')[0])
        self.assertIn('ManualAddress', nodes)
        self.assertEqual(nodes['ManualAddress'].get('Visibility'), 'Collapsed')
        self.assertIn('172.16.252.252', ''.join(nodes['ManualAddress'].itertext()))
        self.assertNotIn('自动安装', ''.join(nodes['Destination'].itertext()))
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
        for name in ('Dhcp.cs', 'Link.cs', 'Tftp.cs', 'Recovery.cs', 'Layout.cs', 'Images.cs', 'Install.cs'):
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

    def test_large_to_expanded_interrupted_before_gpt(self):
        src = Path('uboot/files/net/lwip/httpd_recovery.c').read_text()
        lba = {k: int(v) for k, v in re.findall(r'^#define RECOVERY_SBE1V1K_(\w+)\s+(\d+)ULL', src, re.M)}
        # P28 changes location. Under the old GPT its new header is inside P29.
        self.assertEqual(lba['KERNEL_START'], 118818)
        self.assertIn(lba['EXPANDED_KERNEL_START'], range(lba['ROOTFS_START'], lba['DATA_START']))
        gpt = src.split('static int recovery_write_sbe1v1k_gpt(', 1)[1].split('\n}', 1)[0]
        before = gpt.split('write_gpt_table(', 1)[0]
        calls = re.findall(r'recovery_invalidate_fit\(desc, ([^,]+), verify\)', before)
        self.assertEqual(calls, ['RECOVERY_SBE1V1K_KERNEL_START', 'layout->kernel_start'],
                         'Disable Large boot before touching its rootfs')
        self.assertRegex(before, r'if \(expanded && active_sbe1v1k_layout == RECOVERY_SBE1V1K_LAYOUT_LARGE\) \{\s+'
                         r'ret = recovery_invalidate_fit\(desc, RECOVERY_SBE1V1K_KERNEL_START, verify\);\s+'
                         r'if \(ret\)\s+goto out;\s+\}')
        self.assertLess(before.index('recovery_copy_factory_slot('), before.index('recovery_invalidate_fit('))
        self.assertNotIn('blk_dwrite(', before)

    def test_reverse_kernel_guard(self):
        src = Path('uboot/files/net/lwip/httpd_recovery.c').read_text()
        gpt = src.split('static int recovery_write_sbe1v1k_gpt(', 1)[1].split('\n}', 1)[0]
        condition = ("if (expanded ? source != &sbe1v1k_layout_mainline :\n"
                     "\t    !large && active_sbe1v1k_layout != RECOVERY_SBE1V1K_LAYOUT_FACTORY) {")
        self.assertIn(condition, gpt)
        guard = gpt.split(condition)[1].split('\n\t}')[0]
        self.assertRegex(guard, r'^\s*ret = recovery_invalidate_fit\(desc, layout->kernel_start, verify\);\s+'
                         r'if \(ret\)\s+goto out;\s*$')
        invalidate = src.split('static int recovery_invalidate_fit(', 1)[1].split('\n}', 1)[0]
        order = ['storage_touched = true;', 'memset(verify, 0, 512)',
                 'blk_dwrite(desc, start, 1, verify) != 1', 'blkcache_invalidate(',
                 'memset(verify + 512, 0xff, 512)', 'blk_dread(desc, start, 1, verify + 512) != 1',
                 'memcmp(verify, verify + 512, 512)', 'return 0;']
        self.assertEqual(invalidate.count('blk_dwrite('), 1)
        self.assertEqual(invalidate.count('return -EIO;'), 2)
        self.assertLess(invalidate.index('return -EIO;'), invalidate.index('blkcache_invalidate('))
        self.assertLess(invalidate.index('memcmp('), invalidate.rindex('return -EIO;'))
        self.assertEqual(sorted(order, key=invalidate.index), order)
        self.assertLess(gpt.index('recovery_read_sbe1v1k_map('), gpt.index(guard))
        self.assertLess(gpt.index(guard), gpt.index('write_gpt_table('))
        self.assertIn('第 25 分区', Path('installer/Assistant/Wizard.Install.cs').read_text())
        self.assertIn('第 25 分区', Path(GUIDE).read_text())

    def test_shared_loader_migration(self):
        src = Path('uboot/files/net/lwip/httpd_recovery.c').read_text()
        lba = {k: int(v) for k, v in re.findall(r'^#define RECOVERY_SBE1V1K_(\w+)\s+(\d+)ULL', src, re.M)}
        start = lba['EXPANDED_KERNEL_START']
        self.assertIn(start, range(lba['MAINLINE_DATA_START'], lba['MAINLINE_DATA_START'] + lba['MAINLINE_DATA_SIZE']))
        route = src.split('recovery_change_sbe1v1k_profile(', 1)[1].split('\n}', 1)[0]
        guard = route.split("if (source == &sbe1v1k_layout_mainline && layout == &sbe1v1k_layout_expanded) {")[1].split("\n\t}")[0]
        self.assertIn("recovery_get_mmc_part(source->data_part, &desc, &part)", guard)
        self.assertIn("layout->kernel_start - part.start >= part.size", guard)
        self.assertRegex(guard, r"blk_dread\(desc, layout->kernel_start, 1, readback\) != 1\)\s+goto out;")
        self.assertRegex(guard, r"genimg_get_format\(readback\) != IMAGE_FORMAT_INVALID\)\s+goto out;")
        self.assertNotIn("invalidate_fit", guard)
        self.assertNotIn("blk_dwrite", guard)
        self.assertLess(route.index(guard), route.index("recovery_install_chainloader_fit(source,"))
        self.assertLess(route.index(guard), route.index("recovery_write_sbe1v1k_gpt(layout, source)"))
        self.assertIn('source->uboot_start == layout->uboot_start', route)
        self.assertIn('source->uboot_size == layout->uboot_size', route)
        self.assertRegex(route, r'if \(shared_slot\) \{\s+ret = recovery_install_chainloader_fit\(source,[^;]+;\s+if \(ret\)\s+goto out;')
        self.assertRegex(route, r'recovery_verify_sbe1v1k_gpt\(layout, true\);\s+if \(ret\)\s+goto out;\s+active_sbe1v1k_layout = layout_id;')
        self.assertRegex(route, r'if \(!shared_slot\)\s+ret = recovery_install_chainloader_fit\(layout,')

    def test_installed_oem_tail_keeps_live_overlay_until_gpt(self):
        src = Path('uboot/files/net/lwip/httpd_recovery.c').read_text()
        previous = src.split('static bool recovery_previous_boot(')[1].split('\n}')[0]
        self.assertRegex(previous, r'!strcmp\(marker, "mainline"\) \|\| !strcmp\(marker, "qwrt"\)'
                         r'[\s\S]*LAYOUT_FACTORY && !factory_gap[\s\S]*ENV_CHECK_BOOT[\s\S]*'
                         r'recovery_read_loader_at\([\s\S]*recovery_validate_chainloader_fit\(')
        env = src.split('static int recovery_profile_env(')[1].split('\n}')[0]
        self.assertRegex(env, r'!recovery_previous_boot\(desc, data, size, marker\)\) \{\s*'
                         r'ret = -EPERM;\s*goto out;\s*\}\s*if \(installed_tail\)\s*'
                         r'\*installed_tail = marker && active_sbe1v1k_layout == RECOVERY_SBE1V1K_LAYOUT_FACTORY;')
        route = src.split('recovery_change_sbe1v1k_profile(')[1].split('\n}')[0]
        # Rebuild even for an installed OEM tail -> Mainline. A blank OEM has no shared loader.
        order = ['bool rebuild = layout != source;', 'recovery_check_sbe1v1k_map(active_sbe1v1k_layout)',
                 'ENV_PREFLIGHT_BOOT, NULL, 0, &installed_tail)', 'if (installed_tail)',
                 'source = &sbe1v1k_layout_mainline;', 'shared_slot = rebuild && source &&',
                 'shared_slot && !recovery_loader_supports(source->id, fit)', 'genimg_get_format(readback)',
                 'recovery_install_chainloader_fit(source,', 'if (rebuild)', 'recovery_write_sbe1v1k_gpt(layout, source)',
                 'recovery_verify_sbe1v1k_gpt(layout, true)', 'ENV_WRITE_BOOT']
        self.assertEqual(sorted(order, key=route.index), order)
        self.assertNotIn('active_sbe1v1k_layout = ', route.split('if (rebuild)')[0])

    def test_reprobe_after_firmware_failure(self):
        src = Path('uboot/files/net/lwip/httpd_recovery.c').read_text()
        cleanup = src.split('static void recovery_fail_staged(void)')[-1].split('\n}')[0]
        self.assertRegex(cleanup, r'recovery_mmc_stream_reset\(\);\s+if \(!storage_touched\)\s+'
                         r'boot_ready = recovery_boot_ready\(\);\s+recovery_fail\(\);')
        for message in ('Firmware validation or write failed', 'Firmware upload preparation failed'):
            self.assertIn('recovery_fail_staged();', src.split(message)[0][-80:])

    def test_wizard_choice_layout(self):
        window, nodes = self.wizard_nodes()
        for page, keys in [('Destination', ('CriticalBackup', 'FullBackup')),
                           ('InstallOptions', ('KeepBoot', 'Standard', 'Expanded', 'Qwrt'))]:
            with self.subTest(page=page):
                choices = [nodes[key] for key in keys]
                panel = next(e for e in nodes[page] if choices[0] in e)
                self.assertTrue(panel.tag.endswith('}StackPanel'), panel.tag)
                self.assertEqual(panel.get('Orientation', 'Vertical'), 'Vertical')
                self.assertEqual([e for e in panel if e.tag.endswith('}RadioButton')], choices)
                self.assertTrue(all(not e.get('Margin') for e in choices))
        style = window.find("{*}Window.Resources/{*}Style[@TargetType='RadioButton']")
        self.assertIsNotNone(style)
        self.assertEqual(style.find("{*}Setter[@Property='MinHeight']").get('Value'), '32')
        self.assertEqual(style.find('.//{*}TextBlock').get('TextWrapping'), 'Wrap')

    def test_reinstall_contract(self):
        _, nodes = self.wizard_nodes()
        self.assertEqual(nodes['KeepBoot'].get('GroupName'), nodes['Expanded'].get('GroupName'))
        self.assertEqual(nodes['KeepBoot'].get('Visibility'), 'Collapsed')
        self.assertEqual(nodes['Expanded'].text, '完整安装 · 大分区')
        self.assertIn(f"| {nodes['Expanded'].text} |", Path(GUIDE).read_text())
        self.assertNotIn('原厂机', Path('installer/Assistant/Wizard.Install.cs').read_text())
        source = Path('uboot/files/net/lwip/httpd_recovery.c').read_text()
        route = source.split('recovery_change_sbe1v1k_profile(', 1)[1].split('\n}', 1)[0]
        order = ['recovery_verify_sbe1v1k_gpt(source, true)', 'recovery_boot_image(', 'ENV_PREFLIGHT_BOOT',
                 'recovery_alloc_loader_buffer(size)', 'recovery_install_chainloader_fit(source,',
                 'if (rebuild)', 'recovery_write_sbe1v1k_gpt(layout, source)',
                 'recovery_verify_sbe1v1k_gpt(layout, true)', 'active_sbe1v1k_layout = layout_id;',
                 'recovery_install_chainloader_fit(layout,',
                 'ENV_WRITE_BOOT', 'recovery_apply_sbe1v1k_layout(']
        self.assertEqual(sorted(order, key=route.index), order)
        self.assertIn('!boot_sha256[0]', route)
        gpt = source.split('static int recovery_write_sbe1v1k_gpt(', 1)[1].split('\n}', 1)[0]
        order = ['recovery_read_sbe1v1k_map(', 'header->last_usable_lba = cpu_to_le64(desc->lba - 34)',
                 'if (fill)', 'recovery_copy_factory_slot(', 'recovery_invalidate_fit(desc, layout->kernel_start, verify)', 'write_gpt_table(']
        self.assertEqual(sorted(order, key=gpt.index), order)
        copy = source.split('static int recovery_copy_factory_slot(', 1)[1].split('\n}', 1)[0]
        order = ['blk_dread(desc, src', 'storage_touched = true', 'blk_dwrite(desc, dst',
                 'blkcache_invalidate(', 'blk_dread(desc, dst', 'memcmp(buf, check']
        self.assertEqual(sorted(order, key=copy.index), order)
        self.assertIn('memcmp(factory_digest, digest, sizeof(digest))', source)
        self.assertIn('!recovery_valid_end(factory, slot + 1, end, last)', source)
        self.assertNotIn('recovery_clone_sbe1v1k_hlos_1', source)
        self.assertIn('"?from=factory&layout="', source)
        self.assertIn('source.Factory', Path('installer/Assistant/Install.cs').read_text())
        parser = source.split('static int recovery_layout_from_uri(', 1)[1].split('\n}', 1)[0]
        for layout in ('mainline', 'expanded', 'large', 'qwrt'):
            self.assertIn(f'"?from={layout}&layout="', parser)
            if layout != 'large':
                self.assertIn(f'strcmp(value, "{layout}")', parser)
        self.assertNotIn('strcmp(value, "large")', parser)
        self.assertIn('return -EINVAL;', parser)
        self.assertIn('desc->lba - 34 <', source)
        self.assertIn('双向切换', Path(GUIDE).read_text())
        self.assertNotIn('大分区不能切回', Path(GUIDE).read_text())
        for key in ('boot_ready', 'boot_sha256'):
            self.assertIn(key, Path('installer/Assistant/Recovery.cs').read_text())
            self.assertEqual(source.count(r'\"' + key + r'\"'), 1)

    def test_qwrt_profile(self):
        src = Path('uboot/files/net/lwip/httpd_recovery.c').read_text()
        def body(name):
            return src.split(name + '(', 1)[1].split('\n}', 1)[0]

        self.assertRegex(body('recovery_sbe1v1k_layout_desc'),
                         r'case RECOVERY_SBE1V1K_LAYOUT_QWRT:\s+return &sbe1v1k_layout_mainline;')
        self.assertIn(r'\"qwrt_unlocked\"', body('recovery_open_about'))
        self.assertRegex(body('recovery_open_about'),
                         r'prog_phase == -1 \|\|\s+\(active_sbe1v1k_layout == RECOVERY_SBE1V1K_LAYOUT_QWRT && '
                         r'!qwrt_button_unlocked\),\s+recovery_backup_active,')
        self.assertIn('qwrt_button_unlocked', body('recovery_firmware_query'))
        self.assertIn('qwrt_button_unlocked', body('recovery_layout_from_uri'))
        flash = body('recovery_flash_firmware')
        self.assertIn('recovery_stream.profile != active_sbe1v1k_layout', flash)
        self.assertLess(flash.index('!qwrt_button_unlocked'), flash.index('recovery_mmc_erase_resolved('))
        board = Path('uboot/files/board/qualcomm/sbe1v1k-chainloader/sbe1v1k-chainloader.c').read_text()
        self.assertIn('legacy_qwrt && !sbe1v1k_uses_large_layout()', board)
        self.assertIn('fstools_ignore_partname=1', board)
        self.assertIn('recovery_qwrt_button_poll()', body('run_http_recovery'))
        self.assertIn('recovery_sbe1v1k_layout_name(profile)', body('recovery_boot_env'))
        self.assertIn('spectrum_sbe1v1k', body('recovery_control_ok'))

    def test_unmarked_secondary_loader(self):
        source = Path('uboot/files/net/lwip/httpd_recovery.c').read_text()
        detect = source.split('static int recovery_detect_sbe1v1k_layout(void)', 1)[1].split('\n}', 1)[0]
        # On the stock 43-partition unit p26 is present, p43 ends at 15269887.
        # The upstream geometry probe must not depend on APPSBLENV or raw GPT policy.
        self.assertNotIn('read_sbe1v1k_layout_marker', detect)
        for layout in ('large', 'mainline', 'expanded'):
            self.assertIn(f'recovery_verify_sbe1v1k_gpt(&sbe1v1k_layout_{layout}, false)', detect)
        verify = source.rsplit('static int recovery_verify_sbe1v1k_gpt(', 1)[1].split('\n}', 1)[0]
        self.assertLess(verify.index('if (require_hlos_1)'), verify.index('recovery_check_sbe1v1k_map('))
        self.assertIn('recovery_check_sbe1v1k_prefix(', verify)
        strict = verify.split('if (require_hlos_1) {')[1].split('\n\t}')[0]
        self.assertNotIn('recovery_get_mmc_part_ex(', strict)
        for part in ('uboot', 'kernel', 'rootfs', 'data'):
            self.assertIn(f'layout->{part}_part', strict)
            self.assertIn(f'layout->{part}_start', strict)
            self.assertIn(f'layout->{part}_size', strict)
        check = source.split('static int recovery_check_slot(')[1].split('\n}')[0]
        self.assertIn('part_get_info(desc, number, &part)', check)
        for gate in ('ret ||', 'strcmp(', 'part.start != start', 'part.size != size', 'part.size < 1048576'):
            self.assertIn(gate, check)
        env = source.split('static int recovery_profile_env(', 1)[1].split('\n}', 1)[0]
        self.assertLess(env.index('recovery_verify_appsblenv_crc('), env.index('ENV_PREFLIGHT_BOOT'))
        self.assertIn('strcmp(marker, source)', env)
        ready = source.split('static bool recovery_boot_ready(void)\n{', 1)[1].split('\n}', 1)[0]
        self.assertIn('ENV_CHECK_BOOT', ready)
        self.assertIn('recovery_validate_chainloader_fit(', ready)

    def test_assistant_profile(self):
        source = Path('installer/Assistant/Recovery.cs').read_text()
        profile = source.split('Device CheckProfile(', 1)[1].split('static HttpClient')[0]
        checks = Path('installer/SelfTest/Program.cs').read_text()
        about = json.loads(checks.split('const string profileJson = """')[1].split('"""')[0])
        self.assertEqual(about['firmware_max'], 129 << 20)
        self.assertTrue(about['u_boot'].strip())
        for key in ('u_boot', 'layout', 'kernel_pad', 'rootarg', 'uboot_part', 'firmware_locked', 'firmware_max'):
            self.assertIn(key, about)
            self.assertIn(f'"{key}"', profile)

    def test_firmware_picker_order(self):
        source = Path('installer/Assistant/Wizard.xaml.cs').read_text()
        run = source.split('async void Run(')[1].split('void OpenBackup(')[0]
        before, after = run.split('picker.ShowDialog(this)')
        self.assertNotIn('BeginSession(resume);', before)
        self.assertIn('WaitForFirmware();', before)
        self.assertLess(after.index('VerifyFirmware();'), after.index('Images.Firmware('))
        self.assertLess(after.index('WaitForFirmware();'), after.index('MessageBox.Show('))
        self.assertLess(after.index('Log(Verification(firmware)'), after.index('BeginSession(resume);'))
        self.assertLess(after.index('BeginSession(resume);'), after.index('Tftp.BootAsync('))

    def test_assistant_backup_boundaries(self):
        source = Path('installer/Assistant/Wizard.xaml.cs').read_text()
        run = source.split('async void Run(')[1].split('void OpenBackup(')[0]
        preflight = run.split('Tftp.BootAsync(')[0]
        self.assertIn('Recovery.CheckFolder(target, full)', preflight)
        self.assertIn('Images.AdjacentFirmware(', preflight)
        self.assertIn('Images.Firmware(path!, automatic ? AppContext.BaseDirectory : null, token)', preflight)
        failure = preflight.split('Images.Firmware(')[1].split('WaitForFirmware();')[0]
        self.assertIn('return;', failure.split('if (automatic)')[1].split('}')[0])
        stopped = source.split('void ReturnToSetup(')[1].split('SetRetry(atPage);')[0]
        self.assertIn('return;', stopped.split('if (outcome == Outcome.Incompatible)')[1])
        selection = source.split('void PickBackup(')[1].split('void SetFolder(')[0]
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
        self.assertIn('Layout.Parse(value, full, device.Profile, device.Factory,', publish)
        self.assertIn('bool gptLocked = device.Block == "gpt" && !device.Paired;', publish)
        self.assertIn('criticalOnly: gptLocked && !full, checkCriticalRetry: gptLocked && full && device.Factory == ""', publish)
        self.assertIn('if (blocked) Log(', source)
        self.assertIn('progress, full, layout.Images', publish)
        self.assertLess(publish.index('CheckFolder(folder, full,'), publish.index('await Download('))
        self.assertLess(publish.index('VerifyAsync(token)'), publish.index('Directory.Move('))
        self.assertIn('Task<Backup> Save(HttpClient', recovery)
        self.assertIn('await WaitPage(client, token);', recovery.split('Task<Backup> Save(HttpClient')[1])
        self.assertIn('await Recovery.Save(client,', Path('installer/SelfTest/Program.cs').read_text())
        install = Path('installer/Assistant/Install.cs').read_text().split('report(Phase.Check);')[1]
        self.assertLess(install.index('await saved.VerifyAsync(token);'), install.index('await Identify(false);'))
        self.assertLess(install.index('await Identify(false);'), install.index('await Post('))

    def test_language_controls(self):
        _, nodes = self.wizard_nodes()
        self.assertTrue({'Chinese', 'English'} <= nodes.keys())
        for name in ('Chinese', 'English'):
            self.assertEqual(nodes[name].get('Click'), 'ChangeLanguage')
        ui = Path('installer/Assistant/Wizard.Language.cs').read_text()
        self.assertIn('CurrentUICulture', ui)
        self.assertNotRegex(ui, r'\b(?:Refresh|Navigate|RunInstall|CheckNetwork|SetFolder)\(')

    def test_assistant_recovery_probe(self):
        source = Path('installer/Assistant/Recovery.cs').read_text()
        probe = source.split('bool IsPage(')[1].split('internal sealed record Device')[0]
        self.assertNotRegex(probe, 'layout-options|SBE1V1K_REPARTITION')
        page = Path('uboot/files/lib/lwip/httpd/htdocs/index.html').read_text()
        fixture = Path('installer/SelfTest/Program.cs').read_text().split('const string Page = """')[1].split('"""')[0]
        stable = '<meta name="sbe-recovery" content="SBE1V1K">'
        self.assertIn(stable, page)
        self.assertIn(stable, probe.replace('\\"', '"'))
        for marker in ('SBE1V1K 恢复中心', 'U-Boot', 'id="firmware-actions"', 'id="partition-select"',
                       'id="backup-button"',
                       '/partitions', '/about'):
            self.assertIn(marker, probe.replace('\\"', '"'))
            self.assertIn(marker, fixture)
            self.assertIn(marker, page)
        save = source.split('Task<Backup> Save(HttpClient')[1]
        self.assertLess(save.index('await WaitPage('), save.index('pageReady();'))
        self.assertLess(save.index('pageReady();'), save.index('await SaveCritical('))

    def test_assistant_backup_route(self):
        wizard = Path('installer/Assistant/Wizard.xaml.cs').read_text()
        self.assertIn('["连接设备", "备份准备", "备份分区", "备份完成"]', wizard)
        self.assertIn('BackupMode => retryBackup || BackupOnly.IsChecked == true;', wizard)
        self.assertIn('SetRetry(atPage);', wizard)
        self.assertIn('atPage = false;', wizard.split('catch (Recovery.Incompatible ex)')[1].split('catch (OperationCanceledException)')[0])
        self.assertIn('Caption(Resume, retry ? new UiText("重新备份", "Retry Backup") : new UiText("仅备份（已在恢复页）", "Back Up Only (Already in Recovery)"));', wizard)
        run = wizard.split('async void Run(')[1].split('void OpenBackup(')[0]
        self.assertIn('bool backupOnly = BackupMode;', run)
        self.assertIn('resume ? !backupOnly : retryBackup', run)
        pick = run.split('if (!backupOnly)')[1].split('using var cts')[0]
        self.assertIn('Images.AdjacentFirmware(', pick)
        self.assertIn('new OpenFileDialog', pick)
        self.assertIn('校验后自动引导并备份', pick)
        self.assertIn('if (!resume)', run.split('await Tftp.BootAsync')[0])
        _, nodes = self.wizard_nodes()
        self.assertEqual([e.get('Click') for e in nodes['Session'].iter() if e.tag.endswith('}Button')],
                         ['OpenBackup', 'Finish'])
        bar = nodes['WriteBar']
        self.assertEqual(bar.get('DockPanel.Dock'), 'Bottom')
        self.assertIn(bar, nodes['MainPane'].iter())
        self.assertNotIn(bar, nodes['Viewport'].iter())
        self.assertEqual(bar.get('Visibility'), '{Binding Visibility, ElementName=InstallOptions}')
        self.assertIn(nodes['Write'], bar.iter())
        self.assertIn(nodes['InstallHint'], bar.iter())
        self.assertNotIn(nodes['ShowBackup'], nodes['InstallOptions'].iter())

    def test_firmware_uses_verified_layout(self):
        source = Path('uboot/files/net/lwip/httpd_recovery.c').read_text()
        prepare = source.split('static int recovery_mmc_stream_prepare(', 1)[1].split('\n}', 1)[0]
        self.assertIn('recovery_check_sbe1v1k_map(layout->id)', source)
        self.assertNotIn('erase', prepare)
        self.assertIn('recovery_stream.prepared_at = get_timer(0);', prepare)
        loop = source.split('int run_http_recovery(void)', 1)[1]
        self.assertRegex(loop, r'if \(\(recovery_stream.prepared \|\| prog_phase == 5\) &&\s+'
                        r'!storage_touched && !recovery_storage_busy\(\) &&\s+'
                        r'get_timer\(recovery_stream.prepared_at\) >= RECOVERY_PREPARE_TIMEOUT_MS\) \{\s+'
                        r'recovery_mmc_stream_reset\(\);\s+recovery_fail\(\);')
        self.assertRegex(loop, r'recovery_stream.prepared_at = get_timer\(0\);\s+prog_phase = 5;')
        migration = source.split('recovery_change_sbe1v1k_profile(', 1)[1].split('\n}', 1)[0]
        self.assertLess(migration.index('!recovery_stream.validated'), migration.index('recovery_write_sbe1v1k_gpt('))
        client = Path('installer/Assistant/Install.cs').read_text().split('        report(Phase.Check);')[1]
        order = ['await Expect(4)', 'await Post("/upload/firmware"', 'await Expect(5)',
                 '/action/repartition', 'await Identify(true)', '/action/commit', 'await Expect(3, reboot: 1)']
        self.assertEqual(sorted(order, key=client.index), order)
        order = ['lmb_alloc_mem(', '!recovery_stream.addr', 'map_sysmem(',
                 '!recovery_stream.data', 'recovery_stream.prepared = true', 'prog_phase = 4']
        self.assertEqual(sorted(order, key=prepare.index), order)
        self.assertRegex(prepare, r'if \(ret \|\| !recovery_stream.addr\)\s+return ret \?: -ENOMEM;')
        self.assertRegex(prepare, r'if \(!recovery_stream.data\)\s+goto release;')
        self.assertRegex(prepare, r'release:\s+lmb_free\(recovery_stream.addr, size, LMB_NONE\);\s+return -ENOMEM;')
        flash = source.split('static int recovery_flash_firmware(', 1)[1].split('\n}', 1)[0]
        for check in ('recovery_verify_sbe1v1k_gpt(layout, true)', 'recovery_boot_ready()',
                      'recovery_parse_firmware(', 'recovery_validate_sbe1v1k_kernel_fit(',
                      'recovery_validate_sbe1v1k_rootfs('):
            self.assertLess(flash.index(check), flash.index('recovery_mmc_erase_resolved('))
        for part in ('kernel', 'rootfs', 'data'):
            lookup = f'recovery_get_mmc_part(layout->{part}_part,'
            self.assertEqual(flash.count(lookup), 1)
            self.assertLess(flash.index(lookup), flash.index('recovery_mmc_erase_resolved('))
            self.assertIn(f'recovery_mmc_erase_resolved(layout->{part}_part,', flash)
        self.assertNotIn('"recovery_part_', source)
        # A marker alone never authorizes recovery of an interrupted migration.
        self.assertIn('!recovery_previous_boot(desc, data, size, marker)', source)
        self.assertIn('strcmp(marker, source)', source)
        self.assertIn('install_block[0] || !layout', source)
        self.assertIn('install_block = "gpt"', source)
        self.assertIn('header->alternate_lba = cpu_to_le64(desc->lba - 1)', source)
        self.assertIn('header->num_partition_entries = cpu_to_le32(128)', source)
        for layout in ('mainline', 'expanded', 'large'):
            self.assertIn(f'"?format=tar&profile={layout}&board=askey_sbe1v1k"', source)
        self.assertIn('recovery_stream.total_expected != content_len', source)
        self.assertIn('recv_off != recv_total', source)
        self.assertLess(source.index('rc = recovery_flash_firmware();'),
                        source.index('prog_reboot = 1;'))

    def test_firmware_commit_and_failure_lock(self):
        source = Path('uboot/files/net/lwip/httpd_recovery.c').read_text()
        def body(name):
            return source.split(name + '(', 1)[1].split('\n}', 1)[0]

        parse = body('recovery_parse_firmware')
        for check in ('recovery_tar_verify_checksum(', 'recovery_control_ok(', 'recovery_fwtool_ok('):
            self.assertIn(check, parse)
        flash = body('recovery_flash_firmware')
        self.assertLess(flash.index('recovery_write_verified(&rootfs'), flash.index('recovery_write_verified(&kernel'))
        self.assertLess(flash.index('recovery_write_verified(&kernel, 512'), flash.index('recovery_write_verified(&kernel, 0'))
        write = body('recovery_write_verified')
        self.assertLess(write.index('blk_dwrite('), write.index('blk_dread('))
        self.assertIn('memcmp(', write)
        post = body('httpd_post_begin')
        self.assertLess(post.index('prog_phase == -1'), post.index('post_ok = 0'))
        self.assertIn('!layout || install_block[0] || prog_phase == -1', body('recovery_open_about'))

    def test_delayed_flash_reserves_storage(self):
        source = Path('uboot/files/net/lwip/httpd_recovery.c').read_text()
        finished = source.split('void httpd_post_finished(', 1)[1].split('\n}', 1)[0]
        self.assertRegex(finished, r'flash_request = -1;\s+sys_timeout\(FLASH_START_DELAY_MS, post_delay_cb, NULL\);')
        self.assertRegex(source, r'post_delay_cb\(void \*arg\)[^}]+flash_request = 1;')
        self.assertRegex(source, r'if \(flash_request > 0\) \{[^}]+flash_image\(&status_leds\);\s+flash_request = 0;')
        busy = source.split('static bool recovery_storage_busy(void)', 1)[1].split('\n}', 1)[0]
        for flag in ('post_connection', 'flash_request', 'prepare_request', 'recovery_stream.verifying', 'prog_reboot', 'reboot_request'):
            self.assertRegex(busy, rf'\b{re.escape(flag)}\b')
        for entry, before in [('httpd_post_begin', 'post_ok = 0'), ('recovery_open_backup', 'blk_get_device_by_str'),
                              ('recovery_open_partitions', 'blk_get_device_by_str')]:
            body = source.split(entry + '(', 1)[1].split('\n}', 1)[0]
            self.assertLess(body.index('recovery_storage_busy()'), body.index(before))

    def test_stock_recovery_network(self):
        # Stock Reset checks the /16 lease and requests the first image at a fixed IP.
        guide = Path(GUIDE).read_text()
        _, nodes = self.wizard_nodes()
        fields = [node.text for node in nodes['ManualAddress'].iter() if node.tag.endswith(('}TextBlock', '}Button'))]
        for label, value in [('电脑 IPv4', '172.16.252.252'), ('子网掩码', '255.255.0.0')]:
            self.assertEqual(fields[fields.index(label) + 1], value)
        for path in ('README.md', GUIDE, 'installer/Assistant/Link.cs', 'installer/Assistant/Wizard.xaml'):
            self.assertNotIn('/16', Path(path).read_text(), path)
        for value in ('172.16.252.252', '255.255.0.0', 'http://172.16.252.1/', 'http://192.168.8.1/'):
            self.assertIn(value, guide)
        source = Path('uboot/files/net/lwip/httpd_recovery.c').read_text().splitlines()
        for key, value in [('STATIC_IPADDR', '172.16.252.1'), ('STATIC_NETMASK', '255.255.0.0'),
                           ('DHCP_CLIENT_IPADDR', '172.16.252.252'), ('DHCP_BROADCAST_IPADDR', '172.16.255.255')]:
            self.assertIn(['#define', 'RECOVERY_' + key, f'"{value}"'], [line.split() for line in source])

    def test_public_layout_names(self):
        for name in ('README.md', 'README.en.md', GUIDE, EN_GUIDE):
            with self.subTest(name=name):
                text = Path(name).read_text().lower()
                self.assertIn('expanded', text)
                self.assertNotRegex(text, r'旧版?大分区|\blarge\b|p27 · chainloader')

    def test_flash_confirmation(self):
        install = Path('installer/Assistant/Wizard.Install.cs').read_text()
        prompt = install.split('async void InstallNow(')[1].split('await RunInstall(')[0]
        self.assertIn('MessageBoxResult.No) != MessageBoxResult.Yes) return;', prompt)
        self.assertNotIn('Impact.Text', prompt)
        self.assertIn('imageName', prompt)
        self.assertIn('ProfileName(profile)', prompt)

    def test_first_install_in_assistant(self):
        assistant = Path('installer/Assistant')
        source = ''.join(p.read_text() for p in assistant.glob('Wizard.*'))
        self.assertNotRegex(source, 'UseWeb|UseAssistant|Handoff|OpenPage|InstallAddress|Fallback|browserOpened|#layout|网页安装')
        self.assertIn('Verified(saved, backupOnly);', source)
        self.assertIn('!saved.Device.Paired || firmware == null', source)
        self.assertIn('InstallOptions.Visibility = backupOnly ? Visibility.Collapsed : Visibility.Visible;', source)
        self.assertIn('Recovery.Install(link, saved, package, plan, ReportInstall)', source)
        guide = Path(GUIDE).read_text().split('## 免拆安装与重装')[1].split('## 日常升级')[0]
        self.assertNotIn('SBE1V1K_REPARTITION', guide)
        _, nodes = self.wizard_nodes()
        hint = ''.join(nodes['InstallHint'].itertext()).strip()
        self.assertEqual(hint, '将清空系统和配置')
        options = list(nodes['InstallOptions'].iter()) + list(nodes['WriteBar'].iter())
        order = [options.index(nodes[k]) for k in ('CheckedFile', 'Expanded', 'Impact', 'InstallHint', 'Write')]
        self.assertEqual(order, sorted(order))
        self.assertIn('勿断电、拔线、重启或退出助手', Path('installer/Assistant/Wizard.Install.cs').read_text())
        self.assertNotRegex(hint, '选择布局|预检固件|上传同一份固件')
        order = ['备份关键分区（推荐）', '256 MiB', '备份所有分区（耗时较长）', '9 GiB', '选择目录',
                 '引导并备份', '仅备份，不刷入固件', '备份准备', '打开备份文件夹',
                 '### 04　刷入固件', '备份已完成', '默认（mainline）', '大分区（expanded）',
                 '仅重装系统', '完整安装', '### 05　刷机完成', '固件写入完成', '首次登录']
        self.assertEqual(sorted(order, key=guide.index), order)
        self.assertEqual(nodes['Write'].get('Click'), 'InstallNow')
        self.assertEqual(nodes['Standard'].get('IsChecked'), 'True')
        self.assertEqual(nodes['InstallOptions'].get('Visibility'), 'Collapsed')

    def test_wizard_exit_and_login(self):
        wizard = Path('installer/Assistant/Wizard.xaml.cs').read_text()
        guide = Path(GUIDE).read_text()
        verified = wizard.split('void Verified(')[1].split('async void Run(')[0]
        self.assertIn('Stop.Visibility = backupOnly ? Visibility.Visible : Visibility.Collapsed;', verified)
        self.assertIn('if (backupOnly) Caption(Stop, new UiText("完成", "Finish"));', verified)
        self.assertIn('结束助手', wizard)
        self.assertIn('恢复原网络设置', wizard)
        self.assertIn('Recovery.CheckFolder(', wizard.split('void PickBackup(')[1].split('void Present(')[0])
        stop = wizard.split('bool RequestStop()')[1].split('void Finish(')[0]
        self.assertIn('if (installing) return false;', stop)
        self.assertIn('if (attempted && !ConfirmReboot()) return false;', stop)
        install = Path('installer/Assistant/Wizard.Install.cs').read_text()
        confirm = install.split('bool ConfirmReboot()')[1]
        self.assertIn('writeRequestConfirmed |= phase == Recovery.Phase.AwaitWrite;', install)
        keep_open = 'if (writeFailed || !writeRequestConfirmed && outcome != Outcome.FirmwareInterrupted)'
        self.assertIn(keep_open, confirm)
        guard = confirm.split(keep_open)[1].split('}')[0]
        self.assertIn('设备报告写入失败', guard)
        self.assertIn('Outcome.BootOnly', guard)
        self.assertIn('installPhase == Recovery.Phase.Confirm', install)
        self.assertIn('引导已写入，固件尚未提交', install)
        protocol = Path('installer/Assistant/Install.cs').read_text()
        recheck = protocol.split('bootInstalled = true;')[1].split('await Post("/action/commit"')[0]
        self.assertRegex(recheck, r'(?s)report\(Phase.Confirm\).*Identify\(true\).*Expect\(3\).*report\(Phase.Commit\)')
        self.assertIn('MessageBoxResult.No', guard)
        self.assertNotIn('自动重启', guard)
        self.assertIn('勿改网', confirm)
        self.assertIn('手动', confirm)
        self.assertIn('退出不代表成功', confirm)
        self.assertEqual(confirm.count('MessageBoxResult.No'), 2)
        for text in (confirm, guide.split('**写入报错或状态不明？**')[1]):
            self.assertIn('未确认最终写入请求', text)
            self.assertNotIn('未确认上传完成', text)
            self.assertRegex(text, r'(?s)写入结果未确认.*设备(?:是否)?已自动重启')
        self.assertRegex(install, '勿改网.*重启.*重复提交')
        setup = wizard.split('void ReturnToSetup(')[1].split('async void Run(')[0]
        self.assertNotRegex(setup, r'Restore|恢复原网络设置', 'hide unrelated restoration warning during preparation')
        self.assertIn('重新备份', guide)
        for text, mode, start, resume in (
            (guide, '仅备份，不刷入固件', '引导并备份', '已在恢复页'),
            (Path(EN_GUIDE).read_text(), 'Backup Only', 'Boot & Back Up', 'Already in Recovery'),
        ):
            backup = text.split('<a id="backup"></a>')[1].split('<a id="hold"></a>')[0]
            self.assertNotIn(resume.lower(), backup.lower())
            steps = ['#connect', f'**{mode}**', '#backup-scope', f'**{start}**', '#hold', '#backup-exit']
            self.assertEqual(sorted(steps, key=backup.index), steps)
        self.assertNotRegex(guide + wizard, '另存|仅结束备份|复制到另一块磁盘')
        self.assertIn('恢复网卡原设置', guide)
        self.assertNotIn('自动获取 IP 和 DNS', guide)
        self.assertNotIn('退出助手，正常重启', guide)

    def test_install_waits_follow_progress(self):
        install = Path('installer/Assistant/Install.cs').read_text()
        self.assertIn('CancellationTokenSource(TimeSpan.FromMinutes(30))', install)
        expect = install.split('async Task Expect(')[1].split('        report(Phase.Check);')[0]
        self.assertIn('int done = Field("done");', expect)
        self.assertIn('const int idleMinutes = 4;', expect)
        self.assertIn('wait.CancelAfter(TimeSpan.FromMinutes(idleMinutes));', expect)
        self.assertIn('fastPoll: reboot == 1', expect)
        self.assertIn('fastPoll && attempt < 3 ? 1500 : 45000', install)
        self.assertIn('done > lastDone', expect)
        self.assertIn('phase != lastPhase', expect)
        self.assertIn('if (complete && phase == -1', expect)
        self.assertIn('!boot && totals == (0, reserved, 0)', expect)

    def test_web_result_wait_and_unsupported_factory_message(self):
        page = Path('uboot/files/lib/lwip/httpd/htdocs/index.html').read_text()
        self.assertIn('const RESULT_TIMEOUT_MS=90000;', page)
        self.assertIn('resultTimer=setTimeout(function(){unconfirmed("")},RESULT_TIMEOUT_MS);', page)
        self.assertIn('原厂布局未识别。请停止操作，勿切换布局或刷写。', page)
        self.assertIn('.file-name.selected{color:var(--ink);font-weight:640;white-space:normal;overflow-wrap:break-word;word-break:normal;', page)
        self.assertIn('@media(max-width:620px)', page)
        mobile = page.split('@media(max-width:620px)')[1].split('@media')[0]
        self.assertIn('.workspace{padding:12px 16px}', mobile)
        self.assertIn('.upload-view,.backup-view{animation:none}', mobile)
        self.assertIn('.file-picker{grid-template-columns:minmax(0,1fr) auto}', mobile)
        self.assertIn('.file-size{grid-row:1;grid-column:2;', mobile)
        self.assertIn('.file-name{grid-column:1/-1;', mobile)
        self.assertIn('#choose-button{min-height:44px;', mobile)

    def test_adapter_preflight(self):
        src = Path('installer/Assistant')
        link = (src / 'Link.cs').read_text()
        boot = (src / 'Tftp.cs').read_text().split('Task BootAsync(')[1]
        self.assertFalse('GatewayAddresses.Count' in link, 'counts unrelated Windows gateway records')
        self.assertIn('GetIpForwardTable', link)
        self.assertIn('OperationalStatus.Down', link)
        self.assertIn('DuplicateAddressDetectionState.Preferred', link)
        # Test the snapshot wiring too: a veto here bypasses every CheckAddress fixture.
        snapshot = link.split('IPv4[] Addresses) Check(')[1].split('internal static bool CheckAddress(')[0]
        self.assertNotRegex(snapshot, r'if\s*\(ip\.IsDhcpEnabled\)')
        self.assertIn('x.PrefixOrigin', snapshot)
        self.assertIn('x.SuffixOrigin', snapshot)
        self.assertIn('CheckAddress(nic.OperationalStatus, allowDown, ip.IsDhcpEnabled, addresses)', snapshot)
        # Detect occupied ports before prompting; allow the operator the whole boot window.
        self.assertLess(boot.index('link.Udp(69)'), boot.index('prompt(Cue.Ready)'))
        self.assertLess(boot.index('link.Udp(67)'), boot.index('prompt(Cue.Ready)'))
        self.assertIn('port == 0 ? Boot : IPAddress.Any', link)
        self.assertLess(boot.index('rx.PacketInformation.Interface != link.Index'), boot.index('session.Reply('))
        self.assertLess(boot.index('!destination.Equals(Link.Boot) || !client.Address.Equals(Link.Peer)'), boot.index('session.Request('))
        self.assertIn('await link.WaitReady(token)', boot.split('session.Reply(')[1].split('dhcp.SendToAsync(')[0])
        self.assertIn('link.Check();', boot.split('session.Request(')[1].split('await Transfer(')[0])
        self.assertIn('link.Check();', (src / 'Recovery.cs').read_text().split('ConnectCallback =')[1])

    def test_offline_refresh_and_power_on(self):
        src = Path('installer/Assistant')
        wizard = (src / 'Wizard.xaml.cs').read_text()
        refresh = wizard.split('void Refresh(')[1].split('void AdapterChanged(')[0]
        self.assertIn('SameAdapter', refresh)
        summary = wizard.split('string Summary()')[1].split('async void CopySummary')[0]
        self.assertNotIn('ManualAddress.Visibility', summary, 'automatic setup hides even a pending address')
        self.assertIn('NetworkInterface.GetAllNetworkInterfaces()', refresh)
        self.assertIn('Confirmed.IsChecked = false;', refresh)
        address = (src / 'Link.cs').read_text().split('internal static bool CheckAddress(')[1]
        self.assertLess(address.index('return true;'), address.index('addresses.Length'))
        boot = (src / 'Tftp.cs').read_text().split('Task BootAsync(')[1]
        self.assertLess(boot.index('ThrowIfCancellationRequested()'), boot.index('link.Udp('))
        polling = boot.split('prompt(Cue.Ready);')[1].split('Socket.Select(')[0]
        self.assertIn('link.Check(allowDown: true)', polling)
        self.assertIn('await link.WaitReady(token)', polling)
        prompt = wizard.split('void Prompt(')[1].split('void WaitingForPage(')[0]
        self.assertLess(prompt.index('IsCancellationRequested'), prompt.index('resetPrompted = true'))

    def test_tar_prefix_matches_recovery(self):
        self.assertIn('hdr->prefix[0]', Path('uboot/files/net/lwip/httpd_recovery.c').read_text())
        self.assertIn('bytes[345]', Path(boot_bundle.PAGE.replace('licenses/', 'uboot/')).read_text())
        self.assertTrue('header[345] != 0' in Path('installer/Assistant/Images.cs').read_text(),
                        'GNU prefix can pass PC preflight but fail on device')

    def test_first_final_ack_loss(self):
        source = Path('installer/Assistant/Tftp.cs').read_text()
        self.assertIn('if (last && onlyTimeouts) return false;', source)
        self.assertLess(source.index('Ack(buffer.AsSpan(0, n), block - 1)'), source.index('onlyTimeouts = false;'))
        boot = source.split('Task BootAsync(')[1]
        self.assertIn('if (file == Images.Second) return;', boot.split('await Transfer(')[1])
        self.assertIn('Tftp.ReadRequest(packet) != nextFile', Path('installer/Assistant/Dhcp.cs').read_text())

    def test_one_preflight_per_decision(self):
        src = Path('installer/Assistant')
        wizard = (src / 'Wizard.xaml.cs').read_text()
        lease = (src / 'AdapterLease.cs').read_text()
        opening = lease.split('Task<AdapterLease> Open(')[1].split('Process.Start(')[0]
        self.assertNotRegex(opening, r'AutoBlock|Inspect\(|GetAllNetworkInterfaces')
        setup = wizard.split('async void ContinueSetup(')[1].split('catch (Win32Exception')[0]
        self.assertLess(setup.index('!CheckNetwork(link)'), setup.index('await AdapterLease.Open(link)'))
        inspect = wizard.split(' Inspect(Link link, bool allowDown)')[1].split('void SetAuto(')[0]
        self.assertEqual(inspect.count('link.Check('), 1)
        self.assertIn('AdapterLease.AutoBlock(link, dhcp, addresses)', inspect)
        block = lease.split('UiText? AutoBlock(')[1].split('WaitForRestore(')[0]
        self.assertNotRegex(block, r'Inspect\(|GetAllNetworkInterfaces|HasDefaultRoute')
        # Elevation can take time: never reuse the UI snapshot for the actual change.
        worker = lease.split('static async Task SetAddress(')[1].split('Process.Start(')[0]
        self.assertIn('link.Check(allowDown: true)', worker)
        self.assertIn('!pending || AutoBlock(link, enabled, addresses) != null', worker)

    def test_temporary_ipv4(self):
        src = Path('installer/Assistant')
        _, nodes = self.wizard_nodes()
        self.assertIn('AutoIp', nodes)
        self.assertIn(nodes['AutoIp'], nodes['Connection'].iter())
        self.assertEqual(nodes['AutoIp'].get('Visibility', 'Visible'), 'Visible')
        self.assertEqual(nodes['AutoIp'].get('IsEnabled'), 'False')
        self.assertIn('自动设置 IP', ''.join(nodes['AutoIp'].itertext()))
        self.assertEqual(nodes['Next'].get('Click'), 'ContinueSetup')
        lease = (src / 'AdapterLease.cs').read_text()
        wizard = (src / 'Wizard.xaml.cs').read_text()
        self.assertNotIn('AutoIp.Visibility =', wizard)
        self.assertIn('NetworkChange.NetworkAddressChanged += OnNetworkChange', wizard)
        self.assertIn('NetworkChange.NetworkAddressChanged -= OnNetworkChange', wizard)
        self.assertIn('manualChoice?.SameAdapter(link)', wizard)
        self.assertIn('await AdapterLease.Open(link)', wizard)
        cancel = wizard.split('ex.NativeErrorCode == 1223)')[1].split('catch (Exception)')[0]
        self.assertIn('if (CheckNetwork(link) && autoAvailable)', cancel)
        self.assertNotIn('Notify(', cancel)
        self.assertIn('await lease.Finish(', wizard)
        closing = wizard.split('async void OnClosing(')[1]
        self.assertIn('AdapterLease.RestoreAllowed(', closing)
        self.assertNotIn('Notify(', closing)
        self.assertIn('Caption(FinishInstall,', closing)
        self.assertIn('lease.Adapter.Label', closing)
        self.assertIn('手动恢复', closing)
        self.assertIn('await WaitForRestore(', lease)
        self.assertIn('AdapterLease.Run(args)', (src / 'Program.cs').read_text())
        self.assertIn('await LeaseChecks.Run(Check)', Path('installer/SelfTest/Program.cs').read_text())
        # With LAN1 down, Windows may retain the automatic address but clear its active flag.
        initial = lease.split('UiText? AutoBlock(')[1].split('WaitForRestore(')[0]
        self.assertNotIn('IsAutomaticPrivateAddressingActive', initial)
        self.assertIn('SimpleDhcp(dhcp, addresses)', initial)
        self.assertIn('dhcp && AutomaticSnapshot(addresses, allowLinkLocal: true)', lease)
        eligibility = lease.split('bool SimpleDhcp(')[1].split('bool Owned(')[0]
        # The previous router can have issued the target address over DHCP.
        self.assertNotIn('Link.Boot', eligibility + initial)
        checks = Path('installer/SelfTest/LeaseChecks.cs').read_text()
        for origin in ('SuffixOrigin.Random', 'SuffixOrigin.LinkLayerAddress'):
            self.assertIn(origin, checks)
            self.assertIn(origin, eligibility)
        self.assertIn('store=active', lease)
        # The helper acknowledges a successful command, not an offline IP snapshot.
        success = lease.split('if (process.ExitCode == 0)')[1].split('catch when (!dhcp)')[0]
        self.assertRegex(success, r'^\s*\{\s*(?://[^\n]*\s*)?if \(!dhcp\) return;')
        self.assertLess(lease.index('await apply(false);'), lease.index('await channel.WriteAsync(new byte[] { Ready }'))
        self.assertNotIn('手动设置后刷新。', wizard.split('async void ContinueSetup(')[1].split('void ChooseDestination(')[0])
        # A disconnected adapter may hide changes made by another app.
        # Only setup may defer verification; restore and rollback need the exact address.
        writer = lease.split('static async Task SetAddress(')[1]
        self.assertIn('if (state != State.Temporary) throw', writer.split('Process.Start(')[0])
        self.assertNotIn('State.Offline', writer.split('catch when (!dhcp)')[1])
        self.assertIn('await SetAddress(link, true);', writer.split('catch when (!dhcp)')[1])
        self.assertLess(writer.index('await WaitForRestore('), writer.index('if (state != State.Temporary) throw'))
        self.assertIn('down && !restoreSucceeded', lease)
        self.assertIn('PipeOptions.CurrentUserOnly', lease)
        self.assertNotRegex(lease.lower(), r'store=persistent|dnsservers|advfirewall|powershell|cmd\.exe')
        for f in src.glob('*.cs'):
            if f.name != 'AdapterLease.cs':
                self.assertNotRegex(f.read_text(), r'netsh\.exe|"runas"')
        self.assertNotIn('requireAdministrator', (src / 'Assistant.csproj').read_text())
        self.assertIn('if (args.Length != 0) return 1;', (src / 'Program.cs').read_text())
        self.assertIn('new Dhcp()', (src / 'Tftp.cs').read_text())
        self.assertIn('LinkChecks.Run(Check)', Path('installer/SelfTest/Program.cs').read_text())

    def test_finish_accepts_reboot_once(self):
        wizard = Path('installer/Assistant/Wizard.xaml.cs').read_text()
        finish = wizard.split('void Finish(')[1].split('static readonly UiText Restoring')[0]
        self.assertIn('sender == FinishInstall && completed && writeRequestConfirmed && !writeFailed', finish)
        self.assertIn('closeAfterStop = true;', finish)
        self.assertIn('done.TrySetResult(true)', finish)
        self.assertNotIn('MessageBox', finish)

    def test_reboot_transition_and_feedback(self):
        src = Path('installer/Assistant')
        lease = (src / 'AdapterLease.cs').read_text()
        initial = lease.split('static State InspectRestore(')[1].split('internal static State AfterChange(')[0]
        self.assertNotIn('if (!down && nic.OperationalStatus != OperationalStatus.Up) return State.Other;', initial)
        self.assertIn('State.Offline', initial)
        self.assertNotIn('Link.List(', initial)
        self.assertEqual(initial.count('GetIPProperties()'), 1)
        self.assertIn('result == State.Temporary && !restoreSucceeded && link.HasDefaultRoute()', initial)
        self.assertIn('return RestoreState(result, StoredDhcp(link));', initial)
        self.assertIn('SetupReason(StoredDhcp(link), dhcp, addresses)', lease)
        checks = Path('installer/SelfTest/LeaseChecks.cs').read_text()
        self.assertIn('RestoreState(temporary, 0)', checks)
        self.assertIn('RestoreState(AdapterLease.State.Dhcp, 0)', checks)
        self.assertIn('RestoreIssue.Changed', lease)
        self.assertIn('RestoreIssue.Command', lease)
        self.assertIn('RestoreIssue.Verify', lease)
        self.assertIn('RestoreIssue.Offline', lease)
        self.assertIn('AdapterLease.RestoreMessage', (src / 'Wizard.xaml.cs').read_text())

    def test_operational_cues(self):
        src = Path('installer/Assistant')
        _, nodes = self.wizard_nodes()
        wizard = (src / 'Wizard.xaml.cs').read_text()
        install = (src / 'Wizard.Install.cs').read_text()
        self.assertIn('原设置', ''.join(nodes['RestoreTip'].itertext()))
        self.assertIn('助手显示绿色', wizard)
        self.assertIn('上传完成，等待设备确认', wizard)
        self.assertIn('当前布局', wizard)
        self.assertIn('恢复原网络设置', install)
        self.assertIn('原设置', wizard)
        self.assertIn('sysupgrade.bin', (src / 'Images.cs').read_text())
        self.assertNotIn('UpdatePreparation();', wizard.split('void SetRetry(')[1].split('void ModeChanged(')[0])
        self.assertNotIn('UpdateImpact();', wizard.split('void Verified(')[1].split('Task Published(')[0])

    def test_plan_and_finish_copy(self):
        _, nodes = self.wizard_nodes()
        self.assertIn('请等待设备自动重启后再点击「完成」', ''.join(nodes['RebootHint'].itertext()))
        self.assertNotIn('固件写入完成', ''.join(nodes['Success'].itertext()))
        self.assertNotIn('看到', ''.join(nodes['Success'].itertext()))
        details = nodes['PartitionDetails']
        self.assertEqual(details.get('IsExpanded'), 'False')
        self.assertIn(nodes['PartitionInfo'], details.iter())
        for name in ('Impact', 'FirmwareHint', 'InstallHint', 'Write'):
            self.assertNotIn(nodes[name], details.iter())
        self.assertIn('CheckViewport(Write, "partition"', Path('installer/Assistant/Wizard.Checks.cs').read_text())

    def test_restore_after_reboot(self):
        src = Path('installer/Assistant')
        lease = (src / 'AdapterLease.cs').read_text()
        self.assertIn('AfterChange(down, ip.IsDhcpEnabled, addresses, ip.IsAutomaticPrivateAddressingActive, restoreSucceeded)', lease)
        writer = lease.split('static async Task SetAddress(')[1]
        self.assertEqual(lease.count('restoreSucceeded: true'), 1)
        post = writer.split('if (process.ExitCode == 0)')[1].split('catch when (!dhcp)')[0]
        self.assertIn('if (InspectRestore(link, restoreSucceeded: true) == State.Dhcp) return;', post)
        self.assertLess(post.index('InspectRestore('), post.index('Task.Delay('))
        self.assertIn('if (temporary is not { } lease) return;', (src / 'Wizard.xaml.cs').read_text())
        self.assertIn('AfterChange(true, true, [], false, true)', Path('installer/SelfTest/LeaseChecks.cs').read_text())

    def test_automatic_ip_at_power_on(self):
        src = Path('installer/Assistant')
        boot = (src / 'Tftp.cs').read_text().split('Task BootAsync(')[1]
        self.assertIn('await link.WaitReady(token)', boot.split('session.Reply(')[1].split('dhcp.SendToAsync(')[0])
        self.assertIn('link.Check();', boot.split('session.Request(')[1].split('link.Udp(0)')[0])
        wizard = (src / 'Wizard.xaml.cs').read_text()
        setup = wizard.split('async void ContinueSetup(')[1].split('void ChooseDestination(')[0]
        ready = setup.split('finally { changingAddress')[1]
        self.assertNotIn('CheckNetwork(', ready)
        self.assertIn('Log(addressPending ? PowerOnCheck : IpVerified);', ready)
        self.assertIn('pending ? PowerOnCheck', wizard)
        self.assertIn('SetupUnverified(link);', setup)
        fallback = wizard.split('void SetupUnverified(')[1].split('async void ContinueSetup(')[0]
        self.assertIn('CheckNetwork(link', fallback)
        self.assertNotIn('AdapterLease.Open', fallback)
        self.assertIn('SetupUnverified(', (src / 'Wizard.Checks.cs').read_text())
        self.assertIn('auto || error != null || !pending ? DirectConnection', wizard)
        self.assertLess(boot.index('link.Check();'), boot.index('prompt(file == Images.First'))
        prompt = wizard.split('void Prompt(')[1].split('void WaitingForPage(')[0]
        self.assertIn('step == Tftp.Cue.FirstImage', prompt)
        self.assertIn('addressPending = false;', prompt)

    def test_click_to_copy_network_values(self):
        _, nodes = self.wizard_nodes()
        card = nodes['ManualAddress']
        buttons = [b for b in card.iter() if b.tag.endswith('}Button')]
        self.assertEqual([(b.text, b.get('Click')) for b in buttons],
                         [('172.16.252.252', 'CopyNetworkValue'), ('255.255.0.0', 'CopyNetworkValue')])
        self.assertIn(nodes['CopyHint'], card.iter())
        self.assertIn('点击数字', nodes['CopyHint'].get('Text'))

    def test_manual_ip_guidance(self):
        _, nodes = self.wizard_nodes()
        guide = Path(GUIDE).read_text()
        self.assertIn('自动设置 IP', guide)
        self.assertIn('手动设置', ''.join(nodes['ManualAddress'].itertext()))
        self.assertIn('LAN1', ''.join(nodes['Confirmed'].itertext()))
        # The address card already shows both values. Don't repeat them in the error.
        self.assertNotIn('255.255.0.0', Path('installer/Assistant/Link.cs').read_text())
        self.assertIn('手动', ''.join(nodes['Success'].itertext()))
        self.assertIn('手动恢复', guide)
        self.assertIn('手动恢复', Path('installer/Assistant/Wizard.xaml.cs').read_text())

    def test_hold_until_identified(self):
        ui = Path('installer/Assistant/Wizard.xaml.cs').read_text()
        transfer = Path('installer/Assistant/Tftp.cs').read_text()
        hold = ui.split('void Prompt(')[1].split('void PageReady(')[0]
        self.assertNotIn('松开 Reset', hold + transfer)
        self.assertNotIn('再次按', hold + transfer)
        gesture = ui.split('void Gesture(')[1].split('void Prompt(')[0]
        self.assertNotRegex(gesture, 'AutoReverse|RepeatBehavior', 'one press, one release')
        self.assertIn('SystemParameters.ClientAreaAnimation', gesture)
        self.assertIn('引导传输限时 5 分钟', transfer)
        self.assertIn('松开 Reset', ui.split('void PageReady(')[1].split('void BackupProgress(')[0])

    def test_recovery_cues(self):
        guide = Path(GUIDE).read_text()
        self.assertIn('暂时关闭 Wi-Fi、VPN 和虚拟网卡', guide)
        self.assertNotIn('ncpa.cpl', guide)
        first, recovery = guide.split('## Web U-Boot 恢复中心\n')
        self.assertIn('## Web U-Boot Recovery Center\n', Path(EN_GUIDE).read_text())
        prompts = ['按住 Reset，接通电源', '保持按住 Reset', '松开 Reset']
        self.assertNotIn('再次按住', first)
        self.assertEqual(sorted(prompts, key=first.index), prompts)
        readme = Path('README.md').read_text()
        self.assertNotRegex(guide + readme, r'网页(?:手动)?安装|手动安装|#manual|/#layout|下载全部分区|\.tar')
        anchors = re.findall(r'<a id="([^"]+)"></a>', guide)
        self.assertEqual(len(set(anchors)), len(anchors))
        self.assertTrue({'files', 'first', 'layout', 'upgrade', 'recovery'} <= set(anchors))
        for target in re.findall(r'\((?:sbe1v1k-first-flash\.md)?#([^)]+)\)', guide + readme):
            self.assertIn(target, anchors)
        self.assertIn('下载所选分区', recovery)
        recovery = recovery.split('## 常见问题')[0]
        self.assertNotIn('二阶段', recovery)
        self.assertNotIn('安装 Web U-Boot', recovery)
        cues = ['接通电源', '绿灯', '5 秒', '按住 Reset', '彩色', '松开 Reset',
                'http://172.16.252.1/', '选择固件', '固件写入完成', 'http://192.168.8.1/']
        self.assertEqual(sorted(cues, key=recovery.index), cues)

    def test_lwip_post_header_boundary(self):
        # Exercise the build-time correction against the pinned lwIP expression.
        script = Path('uboot/build.sh').read_text().split('done < "$licenses/upstream.sha256"')[1]
        script = script.split('python3 lib/lwip/httpd/makefsdata.py')[0]
        with tempfile.TemporaryDirectory() as tmp:
            httpd = Path(tmp, 'lib/lwip/lwip/src/apps/http/httpd.c')
            httpd.parent.mkdir(parents=True)
            httpd.write_text('      char *scontent_len_end = lwip_strnstr(content_len_num, CRLF,\n'
                             '                                            LWIP_MIN((size_t)(crlfcrlf - content_len_num),\n'
                             '                                                     (size_t)(HTTP_HDR_CONTENT_LEN_DIGIT_MAX_LEN + 8)));\n')
            subprocess.run(['bash', '-ec', script], cwd=tmp, check=True)
            expr = re.search(r'crlfcrlf - content_len_num(?: \+ (\d+))?\)', httpd.read_text())
            extra = int(expr[1] or 0)
            for tail in (b'\r\nConnection: close', b''):
                data = b'18' + tail + b'\r\n\r\n'
                end = data.index(b'\r\n\r\n')
                self.assertEqual(data.find(b'\r\n', 0, min(end + extra, 18)), 2, tail)
            self.assertEqual(extra, 2, 'include only the final header CRLF')

    def test_web_update_contract(self):
        from scripts.verify_staged import WEB_UBOOT
        guide = Path(GUIDE).read_text().split('<a id="web-uboot"></a>')[1].split('## 常见问题')[0]
        html = Path('uboot/files/lib/lwip/httpd/htdocs/index.html').read_text()
        for label in (WEB_UBOOT, '备份当前引导', '选择更新文件', '确认更新', 'Web U-Boot 更新完成', '校验未通过，未写入'):
            self.assertIn(label, guide)
            self.assertIn(label, html)
        server = Path('uboot/files/net/lwip/httpd_recovery.c').read_text()
        for text in (html, server, Path('uboot/build.sh').read_text()):
            self.assertIn('yahuisme,sbe1v1k-web-uboot-v1', text)
        for path in ('installer/Assistant/Install.cs', 'installer/SelfTest/InstallChecks.cs'):
            app = Path(path).read_text()
            self.assertIn('update_sha256', app)
            self.assertIn('update_id', app)
            self.assertIn('"&id="', app)
            self.assertIn('Phase.Reconcile', app)
            self.assertNotIn('/upload/uboot', app)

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

            def package(bundle, guide=Path(GUIDE).read_bytes(), english=Path(EN_GUIDE).read_bytes()):
                with ZipFile(archive, 'w') as z:
                    z.writestr(GUIDE, guide)
                    if english is not None:
                        z.writestr(EN_GUIDE, english)
                    z.writestr('SBE1V1K-Flash-Assistant.exe', b'fixture')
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
            for english in (None, b'outdated translation'):
                package(payload, english=english)
                with self.assertRaisesRegex(ValueError, 'Missing assistant program or guide|Incorrect assistant guide'):
                    stage(root, output, digest(image), digest(archive), binding)
                self.assertFalse(output.exists())
            package(payload, b'outdated guide')
            with self.assertRaisesRegex(ValueError, 'assistant guide'):
                stage(root, output, digest(image), digest(archive), binding)
            self.assertFalse(output.exists())
            package(payload, Path(GUIDE).read_text().replace('\n', '\r\n').encode())
            stage(root, output, digest(image), digest(archive), binding)
            self.assertEqual((output / 'recovery.html').read_bytes(), payload[boot_bundle.PAGE])
            web = output / 'SBE1V1K-Web-U-Boot.itb'
            member = 'boot/sbe1v1k-chainloader.itb'
            self.assertEqual(web.read_bytes(), payload[member])
            with ZipFile(output / ASSISTANT) as final:
                self.assertEqual(final.read(EN_GUIDE), Path(EN_GUIDE).read_bytes())
                self.assertEqual(final.read(member), web.read_bytes())
                self.assertEqual(final.read(GUIDE).replace(b'\r\n', b'\n'), Path(GUIDE).read_text().encode())
                self.assertEqual(final.read('boot/firmware.sha256'), (digest(image) + '\n').encode())
                self.assertEqual(set(final.namelist()), set(payload) | {
                    GUIDE, EN_GUIDE, 'SBE1V1K-Flash-Assistant.exe', 'boot/firmware.sha256'})
            self.assertNotEqual(digest(output / ASSISTANT), digest(archive))
            proof = output / 'accepted-images.json'
            self.assertCountEqual([p.name for p in verify(output, proof, digest(proof))],
                                  [IMAGE, ASSISTANT, web.name, 'SHA256SUMS'])
            self.assertEqual((output / 'SHA256SUMS').read_text(),
                             f'{digest(image)}  {IMAGE}\n{digest(output / ASSISTANT)}  {ASSISTANT}\n'
                             f'{digest(web)}  {web.name}\n')
            for name in ASSETS:
                with self.subTest(changed=name):
                    path = output / name
                    data = path.read_bytes()
                    path.write_bytes(bytes([data[0] ^ 1]) + data[1:])
                    with self.assertRaisesRegex(ValueError, 'differs from native acceptance'):
                        verify(output, proof, digest(proof))
                    path.write_bytes(data)

            # Corruption during extraction must not be blessed by a new proof.
            def corrupt_copy(directory):
                (directory / web.name).write_bytes(b'x' * web.stat().st_size)
                return collect(directory)

            with patch('scripts.stage.collect', side_effect=corrupt_copy):
                with self.assertRaisesRegex(ValueError, 'Staging copy differs'):
                    stage(root, root / 'corrupt', digest(image), digest(archive), binding)
            self.assertFalse((root / 'corrupt/accepted-images.json').exists())
            web.unlink()
            with self.assertRaisesRegex(ValueError, 'unexpected staged assets'):
                verify(output, proof, digest(proof))
            # Even a correctly bound legacy proof cannot authorize a new release.
            legacy = json.loads(proof.read_text())
            legacy['images'] = [e for e in legacy['images'] if e['name'] != web.name]
            proof.write_text(json.dumps(legacy))
            with self.assertRaisesRegex(ValueError, 'invalid native acceptance inventory'):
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
