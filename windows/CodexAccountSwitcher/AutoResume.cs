using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CodexAccountSwitcher.Core;

namespace CodexAccountSwitcher;

public sealed partial class MainWindow
{
    readonly DispatcherTimer resumeTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    TextBlock? resumeLabel;
    string resumeStatus = "未启用";
    bool checkingResume;
    record Watch(ResumeSession Session, string File, Guid Account, string Prompt,
        long Baseline, bool Confirmed, DateTimeOffset Next);
    Watch? watch;

    void ReportResume(string text)
    {
        resumeStatus = text;
        if (homeStatus != null) homeStatus.Text = ResumeSummary();
        if (resumeLabel != null) resumeLabel.Text = text;
    }

    void StopResume(string text)
    {
        watch = null;
        resumeTimer.Stop();
        ReportResume(text);
    }

    Guid? selectedResume;
    string? draftPrompt;
    TextBlock? homeStatus;

    string ResumeSummary() => watch != null ? "等待中" : checkingResume ? "正在检查" :
        resumeStatus == "未启用" ? "未启用" : "查看状态";

    void AddResumeShortcut(StackPanel body)
    {
        homeStatus = Text(ResumeSummary(),14,muted:true);
        var entry = Pair(Text("自动续答",16,bold:true),homeStatus);
        var open = Button("",ShowResume);
        open.Content = entry;
        open.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        open.HorizontalAlignment = HorizontalAlignment.Stretch;
        open.Margin = new Thickness(20,0,20,8);
        open.ToolTip = "选择对话、查看状态或取消等待";
        System.Windows.Automation.AutomationProperties.SetName(open,"自动续答");
        body.Children.Add(open);
    }

    void ShowResume() => ShowResume(null);

    internal void ShowResume(Guid? selected)
    {
        selectedResume = watch?.Session.Id ?? selected ?? selectedResume;
        Navigate("resume");
    }

    async void BuildResumePage(StackPanel body)
    {
        var home = Environment.GetEnvironmentVariable("CODEX_HOME") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        var panel = new StackPanel { Margin=new Thickness(20,0,20,18) };
        System.Windows.Documents.TextElement.SetFontSize(panel,16);
        body.Children.Add(panel);
        var buttons = new System.Windows.Controls.Primitives.UniformGrid {
            Rows=1, Margin=new Thickness(0,4,0,10) };
        TextBlock Heading(string title) => new() { Text=title, FontSize=16,
            FontWeight=FontWeights.SemiBold, Margin=new Thickness(0,10,0,6) };
        resumeLabel = new TextBlock { Text=resumeStatus, TextWrapping=TextWrapping.Wrap,
            FontWeight=FontWeights.SemiBold, Padding=new Thickness(14,10,14,10) };
        resumeLabel.SetResourceReference(TextBlock.BackgroundProperty,"Selected");
        panel.Children.Add(resumeLabel);
        panel.Children.Add(Heading("选择本机对话（最近 100 条）"));
        var list = new ComboBox { MinHeight=42, MaxDropDownHeight=300, FontSize=16 };
        panel.Children.Add(list);
        var detail = new TextBlock { TextWrapping=TextWrapping.Wrap, Margin=new Thickness(0,6,0,0) };
        list.SelectionChanged += (_,_) => detail.Text = list.SelectedItem is ResumeSession item
            ? item.Title + Environment.NewLine + item.Id : "";
        panel.Children.Add(detail);
        panel.Children.Add(Heading("恢复后发送的指令"));
        var prompt = new TextBox { Text=watch?.Prompt ?? draftPrompt ?? "继续上次因额度中断的工作。先检查进度，已完成则停止。遵守原权限，遇到需要确认的事项请暂停。",
            FontSize=16, Padding=new Thickness(8), TextWrapping=TextWrapping.Wrap,
            VerticalScrollBarVisibility=ScrollBarVisibility.Auto, Height=106, MaxLength=500 };
        panel.Children.Add(prompt);
        prompt.TextChanged += (_,_) => draftPrompt=prompt.Text;
        list.SelectionChanged += (_,_) => selectedResume=(list.SelectedItem as ResumeSession)?.Id;
        var manual = new CheckBox { Content=new TextBlock { Text="我确认已因额度耗尽中断，即使缺少错误记录也等待恢复",
            TextWrapping=TextWrapping.Wrap, FontSize=16 }, Margin=new Thickness(0,12,0,8) };
        panel.Children.Add(manual);
        panel.Children.Add(buttons);
        panel.Children.Add(new TextBlock { TextWrapping=TextWrapping.Wrap, LineHeight=22,
            Text="每 30 秒检查，恢复后续答一次并消耗额度。退出会取消等待，不会终止已启动的任务。" });
        var start = new Button { Content="开始等待", HorizontalAlignment=HorizontalAlignment.Stretch, FontSize=16, Height=42, Margin=new Thickness(0,0,6,0) };
        var cancel = new Button { Content="取消等待", HorizontalAlignment=HorizontalAlignment.Stretch, FontSize=16, Height=42, Margin=new Thickness(6,0,0,0) };
        buttons.Children.Add(start);
        buttons.Children.Add(cancel);

        cancel.Click += (_,_) => { if (watch != null) StopResume("已取消等待"); };
        start.Click += async (_,_) =>
        {
            if (checkingResume || watch != null) { MessageBox.Show(this,"请先取消已有等待或等当前检查和续答结束。"); return; }
            if (list.SelectedItem is not ResumeSession session || string.IsNullOrWhiteSpace(prompt.Text)
                || State.ActiveAccountID is not Guid id || !State.ActiveIdentityConfirmed || IsBusy)
            { ReportResume("请选择对话、填写指令并确认当前账号已登录。"); return; }
            start.IsEnabled=cancel.IsEnabled=false;
            try
            {
                var file = await Task.Run(() => session.Locate(home));
                var snapshot = await Task.Run(() => session.Inspect(file));
                if (!panel.IsVisible || State.ActiveAccountID != id || !Equals(list.SelectedItem, session)) return;
                if (manual.IsChecked == true && snapshot.Event is "ended" or "other")
                { ReportResume("对话已结束或有其他错误，未启用。"); return; }
                watch = new(session,file,id,prompt.Text.Trim(),snapshot.Length,manual.IsChecked==true,clock());
                resumeTimer.Tick -= CheckResume;
                resumeTimer.Tick += CheckResume;
                resumeTimer.Start();
                ReportResume("正在监控 " + session);
                CheckResume(null,EventArgs.Empty);
            }
            catch (Exception) { ReportResume("无法核对本地对话或项目目录，请检查记录后重试。"); }
            finally { start.IsEnabled=cancel.IsEnabled=true; }
        };
        try {
            var recent = await Task.Run(() => ResumeSession.Recent(home));
            list.ItemsSource = recent;
            list.SelectedItem = recent.FirstOrDefault(x => x.Id == (watch?.Session.Id ?? selectedResume));
            if (recent.Length == 0) ReportResume("没有找到本机对话，请先在 Codex 中开启对话。");
        }
        catch (Exception) { ReportResume("无法读取本机 Codex 对话索引。"); }


    }

    async void CheckResume(object? sender, EventArgs args)
    {
        if (checkingResume || watch is not {} job || stopping) return;
        checkingResume=true;
        bool Valid() => !stopping && State.ActiveIdentityConfirmed && State.ActiveAccountID == job.Account
            && !State.IsMutating && !State.IsAddingAccount && !IsBusy && !runningWarm;
        try
        {
            if (!State.ActiveIdentityConfirmed || State.ActiveAccountID != job.Account)
            { StopResume("账号已变化或身份未确认，已停止。"); return; }
            if (!Valid()) return;
            var state = await Task.Run(() => job.Session.Inspect(job.File));
            if (!ReferenceEquals(watch, job)) return;
            if (!job.Confirmed && state.Event == "ended" && job.Baseline == state.Length)
            { ReportResume("等待对话开始下一轮 · " + job.Session); return; }
            if (state.Event is "ended" or "other" || (job.Confirmed && state.Length != job.Baseline))
            { StopResume("对话已变化或结束，未发送。"); return; }
            if (!job.Confirmed && state.Event != "quota")
            { ReportResume("等待明确的额度中断 · " + job.Session); return; }
            if (!job.Confirmed)
                watch = job = job with { Confirmed=true, Baseline=state.Length };
            if (clock()<job.Next || !Valid()) return;
            var row = State.Accounts.FirstOrDefault(r=>r.Profile.Id==job.Account);
            if (row==null || row.Profile.IsAntigravity || row.WorkspaceReverted)
            { StopResume("当前工作区不可用。"); return; }
            if (refreshing.Contains(job.Account)) return;
            var before=clock();
            await ReadQuota(row,true,true);
            if (!ReferenceEquals(watch, job) || !Valid()) return;
            if (!spare.TryGetValue(job.Account,out var data) || data.Stamp<before || data.Lines.Count==0)
            { ReportResume("额度读取失败，稍后重试。"); return; }
            if (data.Lines.Any(x=>x.Left<=0))
            {
                var reset=data.Lines.Where(x=>x.Left<=0).Max(x=>x.At) ?? clock().AddMinutes(2);
                watch=job with {Next=reset.AddSeconds(15)};
                ReportResume($"等待 {reset.LocalDateTime:MM-dd HH:mm} 后复查 · {job.Session}");
                return;
            }
            var latest=await Task.Run(()=>job.Session.Inspect(job.File));
            if (!ReferenceEquals(watch, job) || !Valid()) return;
            if (latest!=state || !File.Exists(cliFile))
            { StopResume("会话发生变化或 CLI 不可用，未发送。"); return; }
            var info=new ProcessStartInfo(cliFile) { WorkingDirectory=state.Directory, UseShellExecute=false,
                CreateNoWindow=true, StandardInputEncoding=new System.Text.UTF8Encoding(false), RedirectStandardInput=true, RedirectStandardOutput=true, RedirectStandardError=true };
            foreach (var arg in new[]{"exec","resume","--all",job.Session.Id.ToString("D"),"-"})
                info.ArgumentList.Add(arg);
            StopResume("已启动一次续答，等待 Codex 返回。");
            using var process=Process.Start(info) ?? throw new IOException();
            var stdout=process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
            var stderr=process.StandardError.BaseStream.CopyToAsync(Stream.Null);
            process.StandardInput.WriteLine(job.Prompt);
            process.StandardInput.Close();

            await Task.WhenAll(stdout,stderr,process.WaitForExitAsync());
            if (watch==null) ReportResume(process.ExitCode==0?"续答已返回，请查看原对话。":"续答失败，请检查 CLI 登录和项目权限。");
        }
        catch (Exception) { if (ReferenceEquals(watch, job) || watch==null) StopResume("无法验证对话或执行续答，已停止。"); }
        finally { checkingResume=false; if (homeStatus != null) homeStatus.Text=ResumeSummary(); }
    }
}
