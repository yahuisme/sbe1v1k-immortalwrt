using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Markup;

namespace Assistant;

public partial class Wizard
{
    internal static bool UseEnglish => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName != "zh";
    bool english;
    int stepNumber = 1;
    bool backupRoute;
    readonly Dictionary<DependencyObject, UiText> captions = new();
    readonly List<UiText> history = new();
    string T(string zh, string en) => english ? en : zh;

    // Capture the original XAML captions before any state-dependent updates.
    void InitializeLanguage()
    {
        void Register(DependencyObject control, string en)
        {
            string zh = control switch
            {
                TextBlock label => label.Text,
                Run inline => inline.Text,
                ContentControl button => (string)button.Content,
                _ => throw new InvalidOperationException()
            };
            captions.Add(control, new UiText(zh, en));
        }
        Register(Brand, "Flash Assistant");
        Register(ProjectLink, "GitHub ↗");
        Register(ConnectTitle, "Connect directly to LAN1");
        Register(DisconnectTip, "Disconnect other networks. Turn off sharing, bridging and forwarding.");
        Register(RefreshButton, "Refresh");
        Register(IpLabel, "PC IPv4");
        Register(MaskLabel, "Subnet mask");
        Register(CopyHint, "Click to copy");
        Register(SetupHint, " · Set IP manually. Leave gateway and DNS blank. Save and refresh.");
        Register(ConfirmLabel, "IP set manually and connected directly to LAN1");
        Register(Next, "Continue");
        Register(Back, "〈 Back");
        Register(PrepTitle, "Preparation");
        Register(CriticalBackup, "Critical partitions (recommended)");
        Register(FullBackup, "All partitions (slower)");
        Register(Pick, "Choose Folder");
        Register(EmptyPath, "Backup folder");
        Register(FolderNote, "Local, unsynced folder. Private backup for this device only.");
        Register(BackupOnly, "Backup Only");
        Register(Start, "Boot & Back Up");
        Register(ChooseImage, "Choose Other Firmware…");
        Register(Resume, "Back Up Only (Already in Recovery)");
        Register(KeepBoot, "Reinstall System");
        Register(Standard, "Full Install · Mainline");
        Register(Expanded, "Full Install · Expanded");
        Register(Qwrt, "Full Install · QWRT");
        Register(InstallHint, "Erases the system and settings.");
        Register(Write, "Full Install");
        Register(ShowBackup, "Open Backup Folder");
        Register(Stop, "Stop");
        Register(CopyDiagnostics, "Copy Diagnostic Summary");
        Register(CompleteTitle, "Complete");
        Register(CompleteHint, "Firmware written. Keep power and Ethernet connected.");
        Register(RebootHint, "The assistant cannot detect a reboot. Click Finish only after you see the router reboot automatically.");
        Register(LoginTitle, "First login");
        Register(RestoreTip, "After exit, manually set IP and DNS to automatic.");
        Register(LoginTip, "See the firmware release notes for the address and login details.");
        Register(PasswordTip, "Check model and version. Set admin and Wi-Fi passwords.");
        Register(FinishInstall, "Finish");
        SetLanguage(UseEnglish);
    }

    void Caption(DependencyObject control, UiText text)
    {
        captions[control] = text;
        Render(control, text.Get(english));
    }

    static void Render(DependencyObject control, string text)
    {
        switch (control)
        {
            case TextBlock label: label.Text = text; break;
            case Run inline: inline.Text = text; break;
            case ContentControl button: button.Content = text; break;
            default: throw new InvalidOperationException();
        }
    }

    void ChangeLanguage(object sender, RoutedEventArgs e) => SetLanguage(sender == English);

    void SetLanguage(bool useEnglish)
    {
        english = useEnglish;
        Language = XmlLanguage.GetLanguage(T("zh-CN", "en-US"));
        Chinese.IsEnabled = english;
        English.IsEnabled = !english;
        Title = T("SBE1V1K 刷机助手", "SBE1V1K Flash Assistant");
        CopyLink.Header = T("复制仓库链接", "Copy Repository Link");
        Adapters.Tag = T("选择有线网卡", "Select Ethernet");
        Records.Header = T("运行记录", "Activity Log");
        AutomationProperties.SetName(LogBox, (string)Records.Header);
        AutomationProperties.SetName(Steps, T("向导步骤", "Steps"));
        AutomationProperties.SetName(Adapters, T("专用有线网卡", "Dedicated Ethernet adapter"));
        AutomationProperties.SetName(CopyIp, T("复制 IP 地址 ", "Copy IP address ") + CopyIp.Content);
        AutomationProperties.SetName(CopyMask, T("复制子网掩码 ", "Copy subnet mask ") + CopyMask.Content);
        AutomationProperties.SetName(Output, T("备份目录", "Backup folder"));
        AutomationProperties.SetName(Activity, T("操作进度", "Progress"));
        foreach (var (control, text) in captions) Render(control, text.Get(english));
        LogBox.Text = string.Concat(history.Select(line => line.Get(english)));
        LogBox.ScrollToEnd();
        RenderSteps();
    }
}
