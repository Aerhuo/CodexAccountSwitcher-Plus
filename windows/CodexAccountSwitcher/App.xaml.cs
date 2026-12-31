using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CodexAccountSwitcher.Core;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace CodexAccountSwitcher;

public partial class App : Application
{
    public static Uri IconUri { get; } = new("pack://application:,,,/Codex-Account-Switcher-windows-x64;component/app.ico");
    private readonly bool startRuntime;
    public App() : this(true) { }
    public App(bool startRuntime) { this.startRuntime = startRuntime; }
    private Mutex? instance;
    private bool ownsMutex;
    private EventWaitHandle? activateWindow;
    private RegisteredWaitHandle? activationListener;
    private Forms.NotifyIcon? tray;
    private Forms.ContextMenuStrip? trayMenu;
    private Icon? icon;
    private string? cachedTaskbarVariant;
    private string? trayIconVariant;
    private System.Drawing.Size trayIconSize;
    private int? trayIconPercent;
    private CoreClient? client;
    private NativeSettings? native;
    private MainWindow? window;
    private bool exiting;
    private bool updatingRestart;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (!startRuntime) return;
        if(e.Args.Length==2&&e.Args[0]=="--provider-key"){
            try{
                var id=Guid.Parse(e.Args[1]);
                var store=new ApiStore(ApiStore.DefaultFolder,Environment.GetEnvironmentVariable("CODEX_HOME")??
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".codex"));
                if(store.Active()!=id||!Console.IsOutputRedirected)throw new InvalidOperationException();
                var token=store.ActiveKey(id);
                using(var output=Console.OpenStandardOutput()){output.Write(Encoding.UTF8.GetBytes(token));output.Flush();}
                Shutdown(0);
            }catch{Shutdown(1);}
            return;
        }
        if (e.Args.Contains("--self-test")) { await SelfTestAsync(); return; }
        if (e.Args.Contains("--apply-update")) { await ApplyUpdateModeAsync(e.Args); return; }
        try {
            var dataPath = Environment.GetEnvironmentVariable("CODEX_SWITCHER_DATA_HOME")
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Codex Account Switcher");
#if RESUME_PREVIEW
            dataPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Codex Resume Preview");
#endif
            var updatesRoot = Path.Combine(dataPath, "updates");
            var cleanupStagingDir = ArgValue(e.Args, "--cleanup-update");
            var cleanupWaitPid = int.TryParse(ArgValue(e.Args, "--wait-pid"), out var parsedWaitPid) ? parsedWaitPid : (int?)null;

            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(dataPath).ToUpperInvariant())));
            instance = new Mutex(true, @"Local\CodexAccountSwitcher-" + key, out ownsMutex);
            if (!ownsMutex && cleanupStagingDir != null) {
                for (var attempt = 0; attempt < 20 && !ownsMutex; attempt++) {
                    await Task.Delay(200);
                    try { ownsMutex = instance.WaitOne(0); }
                    catch (AbandonedMutexException) { ownsMutex = true; }
                }
            }
            activateWindow = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\CodexAccountSwitcher-Activate-" + key);
            if (!ownsMutex) { activateWindow.Set(); Shutdown(); return; }

            var currentProcessPath = Environment.ProcessPath;


            ApplyTheme();
            client = new CoreClient(HostRuntime.Resolve(Assembly.GetExecutingAssembly()), dataPath);
            native = new NativeSettings();
            var launchedInBackground = e.Args.Contains("--background");
            var restartHooks = new UpdateRestartHooks(TryBeginUpdateRestart, CancelUpdateRestartReservation, CompleteUpdateRestartAsync);
            window = new MainWindow(client, native, restartHooks, dataPath, updatesRoot, launchedInBackground); MainWindow = window;
            activationListener = ThreadPool.RegisterWaitForSingleObject(activateWindow, (_, _) =>
                Dispatcher.BeginInvoke(new Action(() => { if (!exiting && window != null) { ApplyTheme(); window.OpenWindow(); } })),
                null, Timeout.Infinite, false);
            tray = new Forms.NotifyIcon { Text = "Codex Account Switcher" };
            RefreshTrayIcon();
            tray.Visible = true;
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
            trayMenu = new Forms.ContextMenuStrip();
            var openItem = new Forms.ToolStripMenuItem("Codex Account Switcher");
            openItem.Click += (_, _) => { ApplyTheme(); window?.OpenWindow(); };
            var quitItem = new Forms.ToolStripMenuItem();
            quitItem.Click += (_, _) => _ = QuitAsync();
            trayMenu.Items.Add(openItem); trayMenu.Items.Add(new Forms.ToolStripSeparator()); trayMenu.Items.Add(quitItem);
            trayMenu.Opening += (_, _) => { window?.QuickMenu(trayMenu); quitItem.Text = client.State.Text("quit"); quitItem.Enabled = !exiting && !updatingRestart; if(window?.Preparing==true)quitItem.Text="停止预热并退出"; };
            tray.ContextMenuStrip = trayMenu;
            tray.MouseClick += (_, args) => {
                if (args.Button == Forms.MouseButtons.Left) { ApplyTheme(); window?.OpenWindow(); }
            };
            client.Changed += RefreshTray;
            client.LowUsage += ShowLowUsageNotification;
            if(!launchedInBackground){window.Content=new System.Windows.Controls.TextBlock{Text="正在载入账号…",Margin=new Thickness(28)};window.Show();window.Activate();}
            bool initialSettings = !File.Exists(Path.Combine(dataPath,"settings.json")); await client.InitializeAsync(); if(initialSettings) await client.CommandAsync("fiveHour", value:true);
            if(exiting)return;
            window.QuotaAlert+=DisplayQuotaAlert;window.SupplementChanged+=RefreshTray; window.InitWarm(); window.RestoreResume(); window.InitSpaces(); window.RefreshIfVisible();
#if RESUME_PREVIEW || RESUME_INTEGRATED
            if (!launchedInBackground && Guid.TryParse(ArgValue(e.Args, "--select-session"), out var selected))
                window.ShowResume(selected);
#endif
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            if (!launchedInBackground && window.IsVisible) window.RefreshUsage();
            if (cleanupStagingDir != null && Directory.Exists(cleanupStagingDir) &&
                string.Equals(Path.GetDirectoryName(Path.GetFullPath(cleanupStagingDir)), Path.GetFullPath(updatesRoot), StringComparison.OrdinalIgnoreCase)
                && Path.GetFileName(cleanupStagingDir).StartsWith("staging-", StringComparison.Ordinal))
            {
                try { using var ready = File.Open(Path.Combine(cleanupStagingDir, "ready"), FileMode.CreateNew); }
                catch (IOException) { }
            }
            if (!string.IsNullOrEmpty(currentProcessPath))
                _ = Task.Run(() => WindowsUpdater.CleanupAfterUpdate(currentProcessPath, updatesRoot, cleanupStagingDir, cleanupWaitPid));
            if (e.Args.Contains("--rollback")) {
                native.AutomaticallyCheckUpdates = false;
                MessageBox.Show("新版启动失败，已回退并暂停自动更新。");
            }
#if !RESUME_PREVIEW
            _ = MonitorUpdatesAsync(native, window, updatesRoot);
#endif
        } catch (Exception ex) {
            if (e.Args.Contains("--cleanup-update")) { Shutdown(1); return; }
            MessageBox.Show(ex.Message, "Codex Account Switcher", MessageBoxButton.OK, MessageBoxImage.Error);
            await QuitAsync();
        }
    }

    private async Task ApplyUpdateModeAsync(string[] args)
    {
        try {
            var stagedExePath = Environment.ProcessPath;
            var target = ArgValue(args, "--target");
            var staging = ArgValue(args, "--staging");
            var pidText = ArgValue(args, "--parent-pid");
            var relaunchInBackground = args.Contains("--background");
            if (string.IsNullOrWhiteSpace(stagedExePath) || string.IsNullOrWhiteSpace(target)
                || string.IsNullOrWhiteSpace(staging) || !int.TryParse(pidText, out var parentPid)) {
                Shutdown(1);
                return;
            }
            await WindowsUpdater.ApplyUpdateAsync(stagedExePath, target, parentPid, staging, relaunchInBackground);
            Shutdown(0);
        } catch (Exception ex) {
            MessageBox.Show(ex.Message, "Codex Account Switcher", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private static string? ArgValue(string[] args, string flag)
    {
        for (var i = 0; i < args.Length - 1; i++) {
            if (args[i] == flag) return args[i + 1];
        }
        return null;
    }

    private async Task MonitorUpdatesAsync(NativeSettings settings, MainWindow main, string root)
    {
        var due = DateTime.UtcNow;
        var hiddenSince = due;
        var retry = due;
        while (!exiting && !updatingRestart)
        {
            if (main.IsVisible || main.UpdateBusy) hiddenSince = DateTime.UtcNow;
            if (settings.AutomaticallyCheckUpdates && !settings.IsInstalling && !settings.IsChecking)
            {
                if (DateTime.UtcNow >= due)
                {
                    due = DateTime.UtcNow.AddHours(6);
                    await settings.CheckUpdatesAsync();
                }
                bool Idle() => !exiting && !main.IsVisible && !main.UpdateBusy && settings.AutomaticallyCheckUpdates;
                if (settings.AvailableUpdate != null && Idle() && DateTime.UtcNow >= retry &&
                    DateTime.UtcNow - hiddenSince >= TimeSpan.FromMinutes(1))
                {
                    retry = DateTime.UtcNow.AddMinutes(30);
                    await settings.InstallUpdateAsync(new UpdateRestartHooks(() => Idle() && TryBeginUpdateRestart(),
                        CancelUpdateRestartReservation, CompleteUpdateRestartAsync), true, root);
                }
            }
            await Task.Delay(TimeSpan.FromSeconds(30));
        }
    }

    private bool TryBeginUpdateRestart()
    {
        if (exiting || updatingRestart || window?.UpdateBusy != false) return false;
        updatingRestart = true;
        return true;
    }

    private void CancelUpdateRestartReservation() => updatingRestart = false;

    private async Task CompleteUpdateRestartAsync()
    {
        await ReleaseRuntimeAsync();
        Shutdown(0);
    }

    private async Task ReleaseRuntimeAsync()
    {
        exiting = true;
        activationListener?.Unregister(null);
        activationListener = null;
        if (client != null) {
            client.Changed -= RefreshTray;
            client.LowUsage -= ShowLowUsageNotification;
            await client.DisposeAsync();
            client = null;
        }
        window?.CloseForExit();
        window = null;
        ReleaseNativeHandles();
    }

    private void ReleaseNativeHandles()
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        if (tray != null) { tray.Visible = false; tray.Dispose(); tray = null; }
        trayMenu?.Dispose(); trayMenu = null;
        icon?.Dispose(); icon = null;
        activateWindow?.Dispose(); activateWindow = null;
        if (ownsMutex) {
            ownsMutex = false;
            instance?.ReleaseMutex();
        }
        instance?.Dispose();
        instance = null;
    }

    private void ShowLowUsageNotification(string title, string message)
    {
        if(client!=null&&title==client.State.Text("low_usage_title"))return;
        DisplayQuotaAlert(title,message);
    }

    private void DisplayQuotaAlert(string title,string message)
    {
        if (exiting || string.IsNullOrEmpty(message)) return;
        tray?.ShowBalloonTip(0, title, message, Forms.ToolTipIcon.Warning);
    }

    private void RefreshTray()
    {
        if (client == null || tray == null) return;
        var percent = ActiveTrayPercent();
        RefreshTrayIcon(percent);
        var active = client.State.Accounts.FirstOrDefault(row => row.Profile.Id == client.State.ActiveAccountID)
            ?? client.State.Accounts.FirstOrDefault(row => row.Profile.Id == client.State.ActiveAntigravityAccountID);
        var windowSuffix = percent != null && client.State.ActiveUsageWindow is "fiveHour" or "weekly"
            ? " (" + client.State.Text(client.State.ActiveUsageWindow == "fiveHour" ? "five_hour" : "weekly") + ")"
            : "";
        if(percent!=null&&window?.OtherTray() is {} other)windowSuffix=" ("+other.Label+")";
        var label = active == null
            ? "Codex Account Switcher"
            : active.Profile.DisplayName + (percent != null ? " · " + percent + "%" + windowSuffix : "");
        tray.Text = label.Length > 63 ? label[..63] : label;
    }
    private int? ActiveTrayPercent() =>
        client?.State.Settings.ShowsMenuBarPercentage == true ? (window?.OtherTray()?.Left ?? client.State.ActiveRemainingPercent) : null;
    private void RefreshTrayIcon() => RefreshTrayIcon(ActiveTrayPercent());
    private void RefreshTrayIcon(int? percent)
    {
        if (tray == null) return;
        if (cachedTaskbarVariant == null) {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            // Taskbar appearance can differ from the application's light/dark theme.
            cachedTaskbarVariant = key?.GetValue("SystemUsesLightTheme") is int light && light != 0 ? "light" : "dark";
        }
        var variant = cachedTaskbarVariant;
        var size = Forms.SystemInformation.SmallIconSize;
        if (trayIconVariant == variant && trayIconSize == size && trayIconPercent == percent) return;
        Icon replacement;
        if (percent is { } value) {
            replacement = TrayUsageIcon.Create(value, variant == "light", size);
        } else {
            var uri = new Uri($"pack://application:,,,/Codex-Account-Switcher-windows-x64;component/tray-{variant}.ico");
            using var resource = GetResourceStream(uri).Stream;
            using var original = new Icon(resource, size);
            replacement = (Icon)original.Clone();
        }
        tray.Icon = replacement;
        icon?.Dispose(); icon = replacement;
        trayIconVariant = variant; trayIconSize = size; trayIconPercent = percent;
    }
    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(new Action(() => {
            if (!exiting) {
                ApplyTheme();
                cachedTaskbarVariant = null;
                RefreshTrayIcon();
            }
        }));
    }
    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.Resume || Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(new Action(() => { if (!exiting) window?.RefreshUsage(); }));
    }
    private static bool IsDark() {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("AppsUseLightTheme") is int value && value == 0;
    }
    private void ApplyTheme() => ApplyPalette(IsDark());
    private void ApplyPalette(bool dark) {
        foreach (var pair in new[] { ("ActionInk",dark ? "#101820" : "#FFFFFF"), ("ListSurface", dark ? "#2D2D2D" : "#FFFFFF"), ("Surface", dark ? "#282828" : "#F5F5F5"), ("Ink", dark ? "#F5F5F5" : "#1A1A1A"),
            ("Muted", dark ? "#BEBEBE" : "#666666"), ("Line", dark ? "#444444" : "#DDDDDD"),
            ("Accent", dark ? "#60CDFF" : "#0067C0"), ("Selected", dark ? "#293F50" : "#E2EEFA"), ("Hover", dark ? "#15FFFFFF" : "#0C000000"),
            ("Warning", dark ? "#FFB74D" : "#B25900") })
        {
            var color = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(pair.Item2);
            if (Resources[pair.Item1] is SolidColorBrush brush && !brush.IsFrozen) brush.Color = color;
            else Resources[pair.Item1] = new SolidColorBrush(color);
        }
    }
    private async Task QuitAsync() {
        if(exiting||updatingRestart)return;
        if(native?.CanCancelInstall==true) native.CancelUpdate();
        else if(native?.IsInstalling==true){MessageBox.Show("更新正在安装，请等安装完成。");return;}
        if(window?.ResumeRunning==true&&MessageBox.Show("自动续答仍在执行。退出后后台任务可能继续运行，切号可能打断它。仍要退出吗？",
            "退出切号器",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
        if(window?.NeedsSafeExit==true){
            if(MessageBox.Show("正在更新工作区或操作账号，退出可能中断切换。仍要退出吗？","退出切号器",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
        }
        exiting=true;
        if(window!=null)await window.StopBackground();
        try{await ReleaseRuntimeAsync().WaitAsync(TimeSpan.FromSeconds(10));}catch{ReleaseNativeHandles();}
        Shutdown();
    }
    private async Task SelfTestAsync() {
        var root = Path.Combine(Path.GetTempPath(), "switcher-package-check-" + Guid.NewGuid());
        var result = "PASS"; var exitCode = 0;
        try {
            Directory.CreateDirectory(Path.Combine(root, "active"));
            var host = HostRuntime.Resolve(Assembly.GetExecutingAssembly());
            await using var core = new CoreClient(host, Path.Combine(root, "data"), Path.Combine(root, "active"), Path.Combine(root, "antigravity"));
            await core.InitializeAsync().WaitAsync(TimeSpan.FromSeconds(30));
            await core.CommandAsync("fiveHour", value: true).WaitAsync(TimeSpan.FromSeconds(10));
            if (!File.Exists(Path.Combine(root, "data", "settings.json"))) throw new IOException("Shared settings were not persisted.");
            if (File.Exists(Path.Combine(root, "active", "auth.json"))) throw new IOException("Empty startup created an unexpected credential.");
            result += ": bundled .NET, extracted Swift runtime, shared host and isolated settings.";
        } catch (Exception ex) { result = "FAIL: " + ex; exitCode = 1; }
        finally { if (Directory.Exists(root)) SecureFiles.DeleteOwnedDirectory(Path.GetTempPath(), root); }
        if (Environment.GetEnvironmentVariable("CODEX_SWITCHER_SELF_TEST_RESULT") is { } output) File.WriteAllText(output, result);
        Shutdown(exitCode);
    }
    protected override void OnExit(ExitEventArgs e) {
        ReleaseNativeHandles();
        base.OnExit(e);
    }
}

