using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CodexAccountSwitcher.Core;

namespace CodexAccountSwitcher;

public sealed partial class MainWindow : Window
{
    private const string AccountDragFormat = "CodexAccountSwitcher.AccountID";
    private IAccountClient client;
    private readonly NativeSettings native;
    private readonly UpdateRestartHooks restartHooks;
    private readonly string dataPath;
    private readonly string updatesRoot;
    private readonly bool launchedInBackground;
    private readonly Func<DateTimeOffset> clock;
    private readonly DispatcherTimer stalenessTimer;
    private readonly List<ComboBox> activeComboBoxes = [];
    private ScrollViewer? scrollViewer;
    private string page = "accounts";
    private AccountRow? target;
    private string? localError;
    private bool closingForExit;
    private bool isDragging;
    private bool pendingBackgroundRender;
    private bool renderQueued;
    private void QueueSnapshot(){
        if(stopping)return;ObserveQuota();if(renderQueued)return;
        renderQueued=true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background,new Action(()=>{renderQueued=false;OnExternalChanged();}));
    }
    internal bool UpdateBusy => checkingResume || IsBusy || runningWarm || finding || spareBusy || State.IsAddingAccount || page is "note" or "remove" or "switch";
    public bool IsBusy => apiPanel || ResumeRunning || relogin!=null || stopping || client.State.IsMutating || editingWarm || installingSpaces;
    public string CurrentPage => page;
    internal string DataPath => dataPath;
    private AccountSnapshot State => client.State;
    private string T(string key) => State.Text(key);
    private Brush B(string key) => (Brush)FindResource(key);

    public MainWindow(
        IAccountClient client,
        NativeSettings? native = null,
        UpdateRestartHooks? restartHooks = null,
        string? dataPath = null,
        string? updatesRoot = null,
        bool launchedInBackground = false,
        Func<DateTimeOffset>? clock = null)
    {
        this.client = client;
        this.native = native ?? new NativeSettings();
        this.restartHooks = restartHooks ?? new UpdateRestartHooks(() => false, () => { }, () => Task.CompletedTask);
        this.dataPath = !string.IsNullOrWhiteSpace(dataPath)
            ? dataPath
            : Environment.GetEnvironmentVariable("CODEX_SWITCHER_DATA_HOME")
                ?? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Codex Account Switcher");
        this.updatesRoot = updatesRoot ?? System.IO.Path.Combine(this.dataPath, "updates");
        this.launchedInBackground = launchedInBackground;
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        stalenessTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        conflictTimer.Tick += async (_, _) => await RecheckConflict(false);
        stalenessTimer.Tick += (_, _) => RefreshIfVisible();
        Icon = System.Windows.Media.Imaging.BitmapFrame.Create(App.IconUri);
        Title = "Codex Account Switcher"; Width = 440; SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.SingleBorderWindow; ResizeMode = ResizeMode.CanMinimize;
        SetResourceReference(BackgroundProperty,"Surface"); ShowInTaskbar = true;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        MaxHeight = SystemParameters.WorkArea.Height - 24;
        client.Changed += QueueSnapshot; this.native.Changed += OnExternalChanged;
        IsVisibleChanged += (_, _) => {
            if (IsVisible) {
                stalenessTimer.Start(); WatchConflict();
                if (pendingBackgroundRender) {
                    pendingBackgroundRender = false;
                    Render(preserveScroll: true);
                }
            } else {
                stalenessTimer.Stop(); conflictTimer.Stop();
            }
        };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape && !IsBusy && page != "accounts") { Navigate(page=="remove"||page=="note"&&!fromCompact ? "manage" : "accounts"); e.Handled = true; } };
        Closing += (_, e) => {
            if (closingForExit) return;
            e.Cancel = true;
            Hide();
        };
        Closed += (_, _) => { stalenessTimer.Stop(); conflictTimer.Stop(); client.Changed -= QueueSnapshot; this.native.Changed -= OnExternalChanged; };
        Render();
    }

    internal void RefreshIfVisible() { if (IsVisible) OnExternalChanged(); }

    private void OnExternalChanged()
    {
        if (stopping||page == "note") return;
        WatchConflict();
        if (!IsVisible || isDragging || activeComboBoxes.Any(box => box.IsDropDownOpen)) {
            pendingBackgroundRender = true;
            return;
        }
        pendingBackgroundRender = false;
        Render(preserveScroll: true);
    }

    public void CloseForExit() { closingForExit = true; Close(); }

    public void OpenWindow()
    {
        if (State.IsAddingAccount) Navigate("manage");
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        RefreshUsage();
    }
    internal void RefreshUsage() => _ = Run("refresh");
    public void Navigate(string destination) { page = destination; fromCompact=false; target = null; localError = null; Render(preserveScroll: false); }
    private async Task Run(string command, Guid? id = null, bool? value = null, string? language = null,
        Guid? targetAccountID = null, string? provider = null)
    {
        if(stopping||installingSpaces||relogin!=null||ResumeRunning||apiPanel)return;
        if(command=="switch"&&ExternalApi&&!runningWarm&&State.Accounts.Any(x=>x.Profile.Id==id&&!x.Profile.IsAntigravity)){
            if(MessageBox.Show(this,"切换订阅账号将停用外部 API 并恢复原配置。继续吗？","恢复原配置",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
            try{Providers.Apply(null,Environment.ProcessPath!);}
            catch{localError="无法安全恢复原配置，已取消切号。请核对 config.toml 和备份。";Render(true);return;}
        }
        if(command is "switch" or "remove" or "add" or "register" && watch!=null)
            StopResume("账号操作已取消自动续答等待。");
        if(runningWarm && command is "switch" or "remove" or "add" or "register"){localError="请先停止预热，再操作账号。";Render(true);return;} try {
            if(command=="remove"&&id.HasValue)RememberKey(id.Value);
            await client.CommandAsync(command, id, value, language, targetAccountID, provider);
            if(command=="remove"&&id.HasValue&&!State.Accounts.Any(r=>r.Profile.Id==id.Value))HideAfterRemoval(id.Value);
        }
        catch (Exception ex) { localError = ex.Message; Render(preserveScroll: true); }
    }
    private TextBlock Text(string text, double size = 13, bool muted = false, bool bold = false) => new() {
        Text = text, FontSize = size, Foreground = B(muted ? "Muted" : "Ink"),
        FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
        VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
    };
    private void PrimaryAction(Button button){
        var label=new TextBlock{Text=button.Content.ToString(),FontSize=13,FontWeight=FontWeights.SemiBold};
        label.SetResourceReference(TextBlock.ForegroundProperty,"ActionInk");
        button.Content=label;
        button.SetResourceReference(StyleProperty,"AccentButtonStyle");
    }
    private Button Button(string label, Action action, string? glyph = null, bool left = false)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = left ? HorizontalAlignment.Left : HorizontalAlignment.Center };
        if (glyph != null) content.Children.Add(new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), Margin = new Thickness(0, 0, label.Length > 0 ? 7 : 0, 0), VerticalAlignment = VerticalAlignment.Center });
        if (label.Length > 0) content.Children.Add(new TextBlock { Text = label, FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
        var button = new Button { Content = content, IsEnabled = !IsBusy, Padding = new Thickness(12, 6, 12, 6), MinHeight = 32, MinWidth = 32 };
        AutomationProperties.SetName(button, label); button.Click += (_, _) => action(); return button;
    }
    private Border Rule() => new() { Height = 1, Background = B("Line") };
    private Grid Pair(UIElement left, UIElement right)
    {
        var grid = new Grid(); grid.ColumnDefinitions.Add(new ColumnDefinition()); grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(right, 1); grid.Children.Add(left); grid.Children.Add(right); return grid;
    }

    private void Render(bool preserveScroll = false)
    {
        if (page == "resume" && resumeLabel?.IsLoaded == true && preserveScroll) return;
        pendingBackgroundRender = false;
        var previousOffset = preserveScroll ? scrollViewer?.VerticalOffset ?? 0 : 0;
        activeComboBoxes.Clear();
        var body = new StackPanel();
        LoginBanner(body);
        if (HasConflict) ConflictPanel(body);
        if ((!HostConflict && State.Error != null) || localError != null) {
            var message = Text(localError ?? State.Error!, 11, muted: true); message.TextWrapping = TextWrapping.Wrap;
            var box = Pair(message, Button("×", () => { if (localError == null && !HostConflict) _ = Run("dismissError"); localError = null; Render(preserveScroll: true); }));
            box.Margin = new Thickness(12, 8, 12, 10); body.Children.Add(box); body.Children.Add(Rule());
        }
        if (page == "accounts") {
            var commands = new StackPanel { Orientation = Orientation.Horizontal };
            var warmButton = Button(runningWarm?"停止预热":"全部预热", () => {if(runningWarm)StopWarm();else _ = QuickWarm();}, "\uE916"); warmButton.Margin = new Thickness(0,0,6,0); warmButton.ToolTip=runningWarm?"停止本轮，不修改后续计划":"检查可见的 Codex 工作区，仅未启动的窗口会发送一次真实请求"; commands.Children.Add(warmButton);
            var manageButton=Button(T("manage"), () => Navigate("manage"), "\uE716");manageButton.IsEnabled &= !runningWarm;commands.Children.Add(manageButton);
            var settings = Button("", () => Navigate("settings"), "\uE713");
            settings.Margin = new Thickness(8, 0, 0, 0); settings.ToolTip = T("settings");
            AutomationProperties.SetName(settings, T("settings"));
            if (native.AvailableUpdate != null) {
                var glyph = (UIElement)settings.Content; settings.Content = null;
                var indicator = new Grid(); indicator.Children.Add(glyph);
                indicator.Children.Add(new System.Windows.Shapes.Ellipse { Width = 5, Height = 5, Fill = B("Accent"),
                    HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, -3, -4, 0) });
                settings.Content = indicator;
            }
            commands.Children.Add(settings);
            var heading = Pair(Text("工作区", 19, bold: true), commands);
            heading.Margin = new Thickness(20, 14, 20, 8); body.Children.Add(heading);
            var tools=new System.Windows.Controls.Primitives.UniformGrid{Rows=1,Margin=new Thickness(20,0,20,8)};
            var api=Button(ExternalApi?"API 管理 · 已启用":"API 管理",OpenApi,"\uE774");
            api.HorizontalAlignment=HorizontalAlignment.Stretch;
            api.Margin=new Thickness(0,0,4,0);api.MinHeight=34;
            tools.Children.Add(api);
            AddResumeShortcut(tools);
            body.Children.Add(tools);
            if (plans!=null && Profiles().Length>0) {
                var rows=Profiles().Where(a=>!Hidden(a)).ToArray();
                int enabled=rows.Count(a=>plans.Get(WarmKey(a)).Mode!=0);
                var autoButton=Button($"自动 {enabled}/{rows.Length}  ▾",()=>{});
                autoButton.IsEnabled &= !runningWarm;autoButton.Padding=new Thickness(9,3,9,3);
                autoButton.MinHeight=28;
                autoButton.Click+=(_,_)=>{
                    var menu=new ContextMenu {PlacementTarget=autoButton,Placement=System.Windows.Controls.Primitives.PlacementMode.Bottom};
                    void Option(string title,Action action){
                        var opt=new MenuItem{Header=title};
                        opt.Click+=(_,_)=>action(); menu.Items.Add(opt);
                    }
                    Option("全部开启全天预热",()=>ApplyAll(true));
                    Option("全部关闭自动预热",()=>ApplyAll(false));
                    menu.Items.Add(new Separator());
                    Option("单独设置时段与记录…",OpenWarm);
                    menu.IsOpen=true;
                };
                var info=Text(warmCaption??"预热按需发送，消耗少量额度",11,muted:true);
                info.ToolTip=info.Text;
                var bar=Pair(info,autoButton);
                bar.Margin=new Thickness(20,0,20,9);body.Children.Add(bar);SpaceBar(body);
            }
        } else {
            var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(20, 16, 20, 16) };
            header.Children.Add(Button("", () => Navigate(page=="remove"||page=="note"&&!fromCompact ? "manage" : "accounts"), "\uE72B"));
            AutomationProperties.SetName(header.Children[0], T("back"));
            var title = page == "resume" ? "自动续答" : target != null && page is "switch" or "remove"
                ? T(page + "_title").Replace("%@", target.Profile.ConfirmationTitle)
                : T(page switch { "settings" => "settings", "note" => "edit_account_note", _ => "accounts" });
            var heading = Text(title, 20, bold: true); heading.Margin = new Thickness(12, 0, 0, 0); header.Children.Add(heading);
            body.Children.Add(header);
        }
        if (page is "switch" or "remove") Confirmation(body);
        else if (page == "resume") BuildResumePage(body);
        else if (page == "settings") Settings(body);
        else if (page == "note" && target is { } edited) EditNote(body, edited.Profile);
        else Accounts(body, page == "manage");
        var viewer = new ScrollViewer {
            Content = body,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        if (preserveScroll && previousOffset > 0) {
            viewer.Loaded += (_, _) => viewer.ScrollToVerticalOffset(previousOffset);
        }
        scrollViewer = viewer;
        Content = new Border { Background = B("Surface"), Child = viewer };
    }

    private Guid? DraggedAccount(IDataObject data, AccountRow targetRow)
    {
        if (IsBusy || State.IsAddingAccount || !data.GetDataPresent(AccountDragFormat, autoConvert: false)
            || !Guid.TryParse(data.GetData(AccountDragFormat, autoConvert: false) as string, out var sourceID))
            return null;
        if (sourceID == targetRow.Profile.Id) return null;
        var source = State.Accounts.FirstOrDefault(account => account.Profile.Id == sourceID);
        return source != null && source.Profile.IsAntigravity == targetRow.Profile.IsAntigravity
            ? sourceID : null;
    }

    private TextBlock BuildSubscriptionLine(AccountRow row)
    {
        var presentation = row.SubscriptionView ?? new SubscriptionPresentation("pending");
        var now = clock();
        var block = Text(presentation.FormatPrimary(now, T), 10.5, muted: true);
        if (presentation.NeedsUpdate(now)) block.Foreground = B("Warning");
        block.ToolTip = presentation.FormatDetail(now, T, CultureInfo.CurrentCulture);
        return block;
    }

    private void Accounts(StackPanel body, bool manage)
    {
        if (!manage && ((!HasConflict && !State.ActiveIdentityConfirmed) || !State.AntigravityActiveIdentityConfirmed)) {
            var warning = new StackPanel { Margin = new Thickness(12, 8, 12, 4) };
            warning.Children.Add(Text(T("active_unconfirmed"), 11, muted: true));
            warning.Children.Add(Button(T("manage"), () => Navigate("manage"), left: true)); body.Children.Add(warning);
        }
        var codexRows = State.Accounts.Where(r => !r.Profile.IsAntigravity).ToArray();
        if(!manage)codexRows=codexRows.GroupBy(r=>r.Profile.Email??r.Profile.Id.ToString(),StringComparer.OrdinalIgnoreCase).SelectMany(g=>g).ToArray();
        var antigravityRows = State.Accounts.Where(r => r.Profile.IsAntigravity).ToArray();
        var showGroupHeaders = antigravityRows.Length > 0;
        var list = new StackPanel();

        void AppendGroup(string headerKey, AccountRow[] groupRows, bool addTopRule)
        {
            if (groupRows.Length == 0) return;
            if (addTopRule) {
                list.Children.Add(Rule());
            }
            if (showGroupHeaders) {
                var header = Text(T(headerKey), 11, muted: true, bold: true);
                header.Margin = new Thickness(16, addTopRule ? 10 : 8, 16, 4);
                list.Children.Add(header);
            }
            if(!manage && headerKey=="provider_codex" && plans!=null){CompactList(list,groupRows);return;}
            var canReorder = manage && groupRows.Length > 1;
            foreach (var row in groupRows) {
                AppendAccountRow(list, row, manage, canReorder);
            }
        }

        AppendGroup("provider_codex", codexRows, addTopRule: false);
        AppendGroup("provider_antigravity", antigravityRows, addTopRule: codexRows.Length > 0);

        if (State.Accounts.Length == 0) { var empty = Text(T("no_accounts"), 12, muted: true); empty.Margin = new Thickness(12, 24, 12, 24); list.Children.Add(empty); }
        body.Children.Add(new Border { Margin = new Thickness(20, 0, 20, 20), BorderBrush = B("Line"), BorderThickness = new Thickness(1),
            Background = B("ListSurface"), CornerRadius = new CornerRadius(4), Child = list });
        if (manage) {
            var addingCodex = State.IsAddingAccount && !string.Equals(State.AddingProvider, "antigravity", StringComparison.OrdinalIgnoreCase);
            var addingAntigravity = State.IsAddingAccount && string.Equals(State.AddingProvider, "antigravity", StringComparison.OrdinalIgnoreCase);

            var actions = new StackPanel { Margin = new Thickness(20, 0, 20, 20) };
            AppendAddAccountButton(actions, provider: "codex", isPending: addingCodex, isDisabled: addingAntigravity);
            AppendAddAccountButton(actions, provider: "antigravity", isPending: addingAntigravity, isDisabled: addingCodex);

            var register = Button(T("register_current_account"), () => _ = Run("register"));
            register.IsEnabled &= !State.IsAddingAccount; register.HorizontalAlignment = HorizontalAlignment.Left;
            actions.Children.Add(register); body.Children.Add(actions);
        }
    }

    private void AppendAddAccountButton(StackPanel actions, string provider, bool isPending, bool isDisabled)
    {
        var isAntigravity = string.Equals(provider, "antigravity", StringComparison.OrdinalIgnoreCase);
        var labelKey = (isAntigravity, isPending) switch
        {
            (false, false) => "add_account",
            (false, true) => "cancel_add_account",
            (true, false) => "add_antigravity_account",
            (true, true) => "cancel_add_antigravity_account",
        };
        var hintKey = isPending ? "sign_in_pending_hint" : (isAntigravity ? "antigravity_sign_in_hint" : "sign_in_hint");
        var button = Button(T(labelKey), () => _ = Run(isPending ? "cancelAdd" : "add", provider: provider), isPending ? "\uE711" : "\uE710");
        button.IsEnabled &= !isDisabled;
        var hint = Text(T(hintKey), 12, muted: true);
        hint.ToolTip = hint.Text;
        hint.Margin = new Thickness(8, 0, 0, 0);
        var row = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.Children.Add(button); Grid.SetColumn(hint, 1); row.Children.Add(hint);
        actions.Children.Add(row);
    }

    private void AppendAccountRow(StackPanel list, AccountRow row, bool manage, bool canReorder)
    {
        var avatar = new Border { Width = 32, Height = 32, CornerRadius = new CornerRadius(4), Background = B("Hover"),
            Child = Text(row.Initials, 11, bold: true) };
        ((TextBlock)avatar.Child).HorizontalAlignment = HorizontalAlignment.Center;
        var details = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var active = State.IsActive(row.Profile);
        var title = row.DisplayTitle;
        var space=SpaceTitle(row.Profile);
        if(space.Length>0){
            var subtitle=Text(space,12,bold:true); subtitle.ToolTip=space;subtitle.Foreground=B("Accent");
            details.Children.Add(subtitle);
        }
        var name = Text(title, 14, bold: true);
        name.ToolTip = title;
        if (manage) {
            details.Children.Add(name);
            if(!row.Profile.IsAntigravity){ var login=LoginButton(row);login.HorizontalAlignment=HorizontalAlignment.Left; details.Children.Add(login); }
        } else {
            var staleError = row.UsageStatus == "stale" && !string.IsNullOrEmpty(row.UsageError) ? row.UsageError : null;
            var isAg = row.Profile.IsAntigravity;
            UIElement headerRight;
            if (row.Usage?.ResetsAt is { } headerResetsAt && !State.Settings.ShowsFiveHourUsage && !(isAg && row.Usage.SecondaryGroups is { Length: > 0 })) {
                var reset = Text(Reset(headerResetsAt)!, 10.5, muted: true);
                reset.Margin = new Thickness(7, 0, 0, 0);
                headerRight = reset;
            } else if (staleError != null) {
                headerRight = StaleUsageWarning(staleError);
            } else {
                headerRight = Text("", 10.5, muted: true);
            }
            details.Children.Add(Pair(name, headerRight));
            if (row.Usage is { } usage) {
                if (isAg) {
                    AppendAntigravityUsage(details, usage, staleError);
                } else {
                    if (State.Settings.ShowsFiveHourUsage && usage.FiveHourRemainingPercent is { } five && usage.FiveHourResetsAt is { } time)
                        details.Children.Add(UsageLine(T("five_hour"), five, Reset(time, false)));
                    details.Children.Add(UsageLine(T(State.Settings.ShowsFiveHourUsage ? "weekly" : "usage"), usage.RemainingPercent,
                        State.Settings.ShowsFiveHourUsage ? Reset(usage.ResetsAt) : null,
                        staleWarning: !State.Settings.ShowsFiveHourUsage ? staleError : null,
                        showLeftSuffix: !State.Settings.ShowsFiveHourUsage));
                }
                details.ToolTip = row.UsageError;
            } else if (!isAg && !row.WorkspaceReverted && ShowOtherQuota(details,row.Profile)) {
                details.ToolTip="按服务返回的实际周期显示";
            } else if (row.WorkspaceReverted) {
                var signIn = Text(T("workspace_reselect"), 10.5);
                signIn.Foreground = B("Warning");
                signIn.ToolTip = row.UsageError;
                AutomationProperties.SetHelpText(signIn, row.UsageError ?? "");
                details.Children.Add(signIn);
            } else { var missing = Text(row.UsageStatus == "idle" ? T("usage") + " —" : T("usage_unavailable"), 10.5, muted: true); missing.ToolTip = row.UsageError; details.Children.Add(missing); }
            if (!isAg) {
                if (row.Usage?.CodexCreditBalance is { } balance) {
                    var creditBalance = Text(T("codex_credits") + ": " + balance, 10.5, muted: true);
                    creditBalance.ToolTip = creditBalance.Text;
                    details.Children.Add(creditBalance);
                }
                UIElement accountInfo = BuildSubscriptionLine(row);
                if (row.Usage is { } infoUsage) {
                    var resetCredits = Text(T("reset_credits") + ": " + (infoUsage.ResetCreditsRemaining?.ToString(CultureInfo.CurrentCulture) ?? T("unknown")), 10.5, muted: true);
                    resetCredits.Margin = new Thickness(8, 0, 0, 0);
                    accountInfo = Pair(accountInfo, resetCredits);
                }
                details.Children.Add(accountInfo);
                if(plans!=null){
                    var plan=plans.Get(WarmKey(row.Profile));
                    var line=Text(WarmLine(row.Profile,plan),11,muted:true);
                    line.Margin=new Thickness(0,4,62,0); line.MinHeight=26; line.VerticalAlignment=VerticalAlignment.Center;
                    if(plan.Mode!=0 || line.Text.Contains("已预热"))line.Foreground=B("Accent");
                    if(line.Text.Contains("失败")||line.Text.Contains("未确认")||line.Text.Contains("过期"))line.Foreground=B("Warning");
                    line.ToolTip=string.Join("\n",plan.History.Take(5));
                    details.Children.Add(line);
                }
            }
        }
        if (row.Profile.LabeledEmail is { } email) {
            var address = Text(email, 11, muted: true);
            address.ToolTip = email;
            details.Children.Insert(1, address);
        }
        var grid = new Grid { MinHeight = manage ? 32 : 50 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) }); grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.Children.Add(avatar); Grid.SetColumn(details, 1); grid.Children.Add(details);
        if (manage) {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            UIElement action = active ? Text(T("active"), 11, muted: true) : Button("", () => { target = row; page = "remove"; Render(); }, "\uE74D");
            AutomationProperties.SetName(action, active ? T("active") : T("remove"));
            var edit = Button("", () => { target = row; page = "note"; Render(); }, "\uE70F");
            edit.IsEnabled &= !State.IsAddingAccount;
            edit.ToolTip = T("edit_account_note");
            AutomationProperties.SetName(edit, T("edit_account_note"));
            edit.Margin = new Thickness(0, 0, 6, 0);
            var rowActions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            rowActions.Children.Add(edit);
            rowActions.Children.Add(action);
            Grid.SetColumn(rowActions, 2);
            grid.Children.Add(rowActions);
            var item = new Border { Padding = new Thickness(16, 12, 16, 12), Child = grid };
            if (canReorder) {
                var handle = Text("☰", 17, muted: true);
                handle.Cursor = Cursors.SizeAll;
                handle.ToolTip = T("drag_to_reorder");
                AutomationProperties.SetName(handle, T("drag_to_reorder"));
                handle.MouseMove += (_, e) => {
                    if (!IsBusy && !State.IsAddingAccount && e.LeftButton == MouseButtonState.Pressed) {
                        isDragging = true;
                        try {
                            DragDrop.DoDragDrop(handle, new DataObject(AccountDragFormat, row.Profile.Id.ToString()), DragDropEffects.Move);
                        } finally {
                            isDragging = false;
                            if (pendingBackgroundRender) { pendingBackgroundRender = false; Render(preserveScroll: true); }
                        }
                    }
                };
                grid.ColumnDefinitions.Insert(0, new ColumnDefinition { Width = new GridLength(26) });
                Grid.SetColumn(avatar, 1);
                Grid.SetColumn(details, 2);
                Grid.SetColumn(rowActions, 3);
                grid.Children.Add(handle);
                item.AllowDrop = true;
                item.Background = Brushes.Transparent;
                item.DragOver += (_, e) => {
                    e.Effects = DraggedAccount(e.Data, row) != null ? DragDropEffects.Move : DragDropEffects.None;
                    e.Handled = true;
                };
                item.Drop += (_, e) => {
                    e.Handled = true;
                    if (DraggedAccount(e.Data, row) is { } sourceID)
                        _ = Run("move", sourceID, targetAccountID: row.Profile.Id);
                };
            }
            list.Children.Add(item);
        } else {
            var button = new Button { Content = grid, Style = (Style)FindResource("AccountRow"), Background = active ? B("Selected") : Brushes.Transparent, IsEnabled = !IsBusy };
            AutomationProperties.SetName(button, title);
            button.Click += (_, _) => { if (!active) { target = row; page = "switch"; Render(); } };
            var selection = new Border { Width = 3, Height = 24, Background = active ? B("Accent") : Brushes.Transparent,
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
            var rowContainer = new Grid(); rowContainer.Children.Add(button); rowContainer.Children.Add(selection);
            if (!row.Profile.IsAntigravity && plans != null) {
                var single = Button("预热", () => _ = WarmOne(row.Profile));
                single.HorizontalAlignment = HorizontalAlignment.Right;
                single.VerticalAlignment = VerticalAlignment.Bottom;
                single.Margin = new Thickness(0,0,16,12);
                single.Padding = new Thickness(10,2,10,2);
                single.MinHeight = 26;
                single.Height = 26;
                single.IsEnabled &= !State.IsAddingAccount;
                single.ToolTip = "只检查这个账号，按需发送一次请求。不会切换账号或修改自动计划。";
                AutomationProperties.SetName(single, "预热 " + row.Profile.PreferredTitle);
                AutomationProperties.SetAutomationId(single, "WarmOne-" + row.Profile.Id);
                rowContainer.Children.Add(single);
            }
            list.Children.Add(rowContainer);
        }
    }

    private void AppendAntigravityUsage(StackPanel details, Usage usage, string? staleError)
    {
        var primaryLabel = !string.IsNullOrEmpty(usage.PrimaryGroupName) ? usage.PrimaryGroupName! : "Gemini";
        var hasSecondary = usage.SecondaryGroups is { Length: > 0 };
        if (State.Settings.ShowsFiveHourUsage) {
            if (usage.FiveHourRemainingPercent is { } five)
                details.Children.Add(UsageLine($"{primaryLabel} {T("five_hour")}", five, Reset(usage.FiveHourResetsAt, false)));
            details.Children.Add(UsageLine($"{primaryLabel} {T("weekly")}", usage.RemainingPercent, Reset(usage.ResetsAt)));
            if (usage.SecondaryGroups is { } groups) {
                foreach (var group in groups) {
                    if (group.FiveHourRemainingPercent is { } gFive)
                        details.Children.Add(UsageLine($"{group.Name} {T("five_hour")}", gFive, Reset(group.FiveHourResetsAt, false)));
                    details.Children.Add(UsageLine($"{group.Name} {T("weekly")}", group.RemainingPercent, Reset(group.ResetsAt)));
                }
            }
        } else if (hasSecondary) {
            details.Children.Add(UsageLine(primaryLabel, usage.RemainingPercent, Reset(usage.ResetsAt)));
            foreach (var group in usage.SecondaryGroups!) {
                details.Children.Add(UsageLine(group.Name, group.RemainingPercent, Reset(group.ResetsAt)));
            }
        } else {
            details.Children.Add(UsageLine(primaryLabel, usage.RemainingPercent, null, staleWarning: staleError, showLeftSuffix: true));
        }
    }

    private void EditNote(StackPanel body, Profile profile)
    {
        var form = new StackPanel { Margin = new Thickness(20, 0, 20, 20) };
        var input = new TextBox { Text = profile.Note ?? "", Margin = new Thickness(0, 4, 0, 6), MinHeight = 30 };
        AutomationProperties.SetName(input, T("account_note"));
        form.Children.Add(Text(T("account_note")));
        form.Children.Add(input);
        form.Children.Add(Text(T("account_note_hint"), 11, muted: true));
        var error = Text("", 11);
        error.TextWrapping = TextWrapping.Wrap;
        form.Children.Add(error);
        var actions = new StackPanel {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 8, 0, 0),
        };
        var cancel = Button(T("cancel"), () => Navigate(fromCompact?"accounts":"manage"));
        var save = Button(T("save_account_note"), () => _ = SaveNoteAsync());
        save.IsDefault = true;
        save.Margin = new Thickness(8, 0, 0, 0);
        actions.Children.Add(cancel);
        actions.Children.Add(save);
        form.Children.Add(actions);
        body.Children.Add(form);
        input.Loaded += (_, _) => input.Focus();

        async Task SaveNoteAsync()
        {
            form.IsEnabled = false;
            try {
                await client.SetAccountNoteAsync(profile.Id, input.Text);
                Navigate(fromCompact?"accounts":"manage");
            } catch (Exception ex) {
                error.Text = ex.Message;
                form.IsEnabled = true;
            }
        }
    }

    private TextBlock StaleUsageWarning(string error)
    {
        var warning = new TextBlock
        {
            Text = "\uE7BA",
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 10.5,
            Foreground = B("Warning"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0),
            ToolTip = error,
        };
        AutomationProperties.SetName(warning, error);
        return warning;
    }

    private string? Reset(DateTimeOffset? date, bool includeDate = true) => date is { } value
        ? T("resets") + " " + value.ToLocalTime().ToString(includeDate ? "MMM d HH:mm" : "HH:mm", CultureInfo.CurrentCulture)
        : null;
    private Grid UsageLine(string title, int percent, string? reset, string? staleWarning = null, bool showLeftSuffix = false)
    {
        var grid = new Grid { Margin = new Thickness(0, 5, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); grid.ColumnDefinitions.Add(new ColumnDefinition()); grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (staleWarning != null) {
            var labelRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            labelRow.Children.Add(Text(title, 10.5, muted: true));
            labelRow.Children.Add(StaleUsageWarning(staleWarning));
            grid.Children.Add(labelRow);
        } else {
            grid.Children.Add(Text(title, 10.5, muted: true));
        }
        var track = new Grid { Height = 4, Margin = new Thickness(7, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center };
        track.Children.Add(new Border { Background = B("Line"), CornerRadius = new CornerRadius(1) });
        var fill = new Border { Background = B("Accent"), CornerRadius = new CornerRadius(1), HorizontalAlignment = HorizontalAlignment.Left };
        track.SizeChanged += (_, _) => fill.Width = track.ActualWidth * percent / 100.0; track.Children.Add(fill);
        AutomationProperties.SetName(track, title + " " + percent + "%"); Grid.SetColumn(track, 1); grid.Children.Add(track);
        var remainingText = reset != null
            ? percent + "%  " + reset
            : (showLeftSuffix ? percent + T("left") : percent + "%");
        var remaining = Text(remainingText, showLeftSuffix && reset == null ? 10.5 : 9.5, muted: true);
        Grid.SetColumn(remaining, 2); grid.Children.Add(remaining); return grid;
    }
    private void Confirmation(StackPanel body)
    {
        if (target == null) return;
        var content = new StackPanel { Margin = new Thickness(20, 0, 20, 20) };
        if (page!="switch" && SpaceTitle(target.Profile) is {Length:>0} work) {
            var who=Text(target.Profile.Email+" · "+work,13,bold:true);
            who.TextWrapping=TextWrapping.Wrap;who.Margin=new Thickness(0,0,0,10);content.Children.Add(who);
        }
        if (target.Profile.LabeledEmail is { } email) {
            var address = Text(email, 12, muted: true);
            address.ToolTip = email;
            address.Margin = new Thickness(0, 0, 0, 8);
            content.Children.Add(address);
        }
        if(page=="switch"&&!target.Profile.IsAntigravity){
            var hint=Text(ActivityHint(),12);hint.TextWrapping=TextWrapping.Wrap;hint.Foreground=B("Warning");hint.Margin=new Thickness(0,0,0,12);content.Children.Add(hint);
        }
        var copy = page == "switch"
            ? T(target.Profile.IsAntigravity ? "switch_antigravity_body_windows" : "switch_body_windows")
            : T("remove_body_windows");
        var text = Text(copy, 13, muted: true); text.TextWrapping = TextWrapping.Wrap; text.Margin = new Thickness(0, 0, 0, 14); content.Children.Add(text);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(Button(T("cancel"), () => Navigate(page == "remove" ? "manage" : "accounts")));
        var command = page; var id = target.Profile.Id;
        if(command=="switch"&&!target.Profile.IsAntigravity) {
            var account=Text(Full(target.Profile),12,bold:true);account.TextWrapping=TextWrapping.Wrap;
            account.Margin=new Thickness(0,0,0,8);content.Children.Insert(0,account);
        }
        var confirm = Button(T(command), () => { Navigate(command == "remove" ? "manage" : "accounts"); _ = Run(command, id); });
        if (command=="switch" && !target.Profile.IsAntigravity && HasConflict) {
            confirm.IsEnabled=false;
            content.Children.Add(Text("请先按上方提示恢复原工作区，再确认切换。",12,muted:true));
        }
        confirm.Margin = new Thickness(8, 0, 0, 0); confirm.BorderBrush = B("Accent"); confirm.IsDefault = false; buttons.Children.Add(confirm); content.Children.Add(buttons); body.Children.Add(content);
    }
    private ComboBox TrackedComboBox(string[] items, int selectedIndex)
    {
        var box = new ComboBox { Width = 160, VerticalAlignment = VerticalAlignment.Center, ItemsSource = items, SelectedIndex = selectedIndex };
        box.DropDownClosed += (_, _) => {
            if (pendingBackgroundRender) { pendingBackgroundRender = false; Render(preserveScroll: true); }
        };
        activeComboBoxes.Add(box);
        return box;
    }
    private void Settings(StackPanel body)
    {
        var settings = new StackPanel { Margin = new Thickness(20, 0, 20, 20) };
        settings.Children.Add(Text(T("settings_general"), 14, bold: true));
        void Toggle(string title, bool current, Action<bool> action) {
            var toggle = new CheckBox { IsChecked = current, Content = title, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 9, 0, 9) };
            AutomationProperties.SetName(toggle, title); toggle.Click += (_, _) => { try { action(toggle.IsChecked == true); } catch (Exception ex) { localError = ex.Message; Render(preserveScroll: true); } };
            settings.Children.Add(toggle);
        }
        Toggle(T("launch_at_login"), native.LaunchAtLogin, value => native.LaunchAtLogin = value);
        Toggle(T("show_tray_percentage"), State.Settings.ShowsMenuBarPercentage, value => _ = Run("percentage", value: value));
        var usageWindows = new[] { "fiveHour", "weekly" };
        var usageWindow = TrackedComboBox(new[] { T("five_hour"), T("weekly") }, State.Settings.StatusBarUsageWindow == "fiveHour" ? 0 : 1);
        usageWindow.SelectionChanged += (_, _) => { if (usageWindow.SelectedIndex >= 0) _ = Run("statusBarUsageWindow", language: usageWindows[usageWindow.SelectedIndex]); };
        var usageWindowRow = Pair(Text(T("status_bar_usage_window")), usageWindow);
        usageWindowRow.Height = 48; settings.Children.Add(usageWindowRow);
        Toggle(T("show_five_hour_usage"), State.Settings.ShowsFiveHourUsage, value => _ = Run("fiveHour", value: value));
        var usageWindowHint = Text(T("status_bar_usage_window_hint"), 10.5, muted: true);
        usageWindowHint.TextWrapping = TextWrapping.Wrap;
        usageWindowHint.Margin = new Thickness(0, 0, 0, 6);
        settings.Children.Add(usageWindowHint);
        var languages = new[] { "system", "english", "simplifiedChinese", "italian" };
        var language = TrackedComboBox(new[] { T("system_default"), T("english"), T("simplified_chinese"), T("italian") }, Array.IndexOf(languages, State.Settings.Language));
        language.SelectionChanged += (_, _) => { if (language.SelectedIndex >= 0) _ = Run("language", language: languages[language.SelectedIndex]); };
        var languageRow = Pair(Text(T("language")), language); languageRow.Height = 48; settings.Children.Add(languageRow);
        var experimentHeading = Text(T("settings_automation"), 14, bold: true); experimentHeading.Margin = new Thickness(0, 20, 0, 0); settings.Children.Add(experimentHeading);
        settings.Children.Add(Button("自动续答 · 选择对话", ShowResume));
        Toggle(T("auto_reset"), State.Settings.AutoResetEnabled, value => _ = Run("autoReset", value: value));
        var experimentHint = Text(T("auto_reset_hint"), 10.5, muted: true); experimentHint.TextWrapping = TextWrapping.Wrap; settings.Children.Add(experimentHint);
        settings.Children.Add(Button(T("open_reset_log"), () => {
            try {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dataPath) { UseShellExecute = true });
            } catch (Exception ex) { localError = ex.Message; Render(preserveScroll: true); }
        }));
        var lowUsageItems = Enumerable.Range(0, 100).Select(percent => percent == 0 ? T("low_usage_off") : $"{percent}%").ToArray();
        var lowUsage = TrackedComboBox(lowUsageItems, State.Settings.LowUsageThreshold is int threshold and >= 1 and <= 99 ? threshold : 0);
        AutomationProperties.SetName(lowUsage, T("low_usage_reminder"));
        lowUsage.SelectionChanged += async (_, _) => {
            if (lowUsage.SelectedIndex < 0) return;
            try { await client.SetLowUsageThresholdAsync(lowUsage.SelectedIndex == 0 ? (int?)null : lowUsage.SelectedIndex); }
            catch (Exception ex) { localError = ex.Message; Render(preserveScroll: true); }
        };
        var reminderRow = Pair(Text(T("low_usage_reminder")), lowUsage);
        reminderRow.Height = 48;
        settings.Children.Add(reminderRow);
        var notice=Text("开启后同时检查当前工作区的各个额度周期。提前 5 个百分点预警，达到设定值再提醒一次。",11,muted:true);
        notice.TextWrapping=TextWrapping.Wrap;settings.Children.Add(notice);
#if RESUME_PREVIEW
        settings.Children.Add(Text("自动续答测试版 · 更新已禁用"));
        body.Children.Add(settings);
#else
        var heading = Text(T("settings_updates"), 14, bold: true); heading.Margin = new Thickness(0, 20, 0, 0); settings.Children.Add(heading);
        Toggle("自动更新 Plus", native.AutomaticallyCheckUpdates, value => {
            native.AutomaticallyCheckUpdates = value;
            if (!value) native.CancelUpdate();
        });
        var hintText = native.UpdateError != null ? T(native.UpdateError)
            : native.IsChecking ? "正在检查更新…"
            : native.IsInstalling ? $"下载并验证更新 {native.DownloadPercent}%"
            : native.AvailableUpdate is {} next ? $"发现 {next.Version}，安装只重启切号器"
            : "启动及每 6 小时检查，隐藏到托盘且空闲后自动安装";
        var check = Button(native.CanCancelInstall ? "取消下载" : native.AvailableUpdate != null ? "立即更新" : "检查更新", async () => {
            if (native.CanCancelInstall) native.CancelUpdate();
            else if (native.AvailableUpdate == null) await native.CheckUpdatesAsync();
            else if (!UpdateBusy) await native.InstallUpdateAsync(restartHooks, false, updatesRoot);
        });
        check.IsEnabled = native.CanCancelInstall || (!native.IsInstalling && !native.IsChecking && !UpdateBusy);
        var hint = Text(hintText, 10.5, muted: true); hint.Margin = new Thickness(0, 0, 0, 12); hint.TextWrapping = TextWrapping.Wrap; settings.Children.Add(hint); settings.Children.Add(Rule());
        var version = Pair(Text(T("current_version").Replace("%@", native.Version), 12), check); version.Margin = new Thickness(0, 12, 0, 0); settings.Children.Add(version); body.Children.Add(settings);
#endif
    }
}



