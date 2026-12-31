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
    ResumeJob? watch;
    internal bool ResumeRunning { get; private set; }
    ResumeQueue Queue => new(dataPath);
    static string ResumeHome => Environment.GetEnvironmentVariable("CODEX_HOME") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
    string? resumeFile;
    string Identity(Guid id) => ResumeQueue.Identity(dataPath,ResumeHome,
        State.Accounts.Single(r=>r.Profile.Id==id&&!r.WorkspaceReverted).Profile);

    void Arm(ResumeJob job,string file)
    {
        Queue.Save(job);
        watch=job;
        resumeFile=file;
        resumeTimer.Tick-=CheckResume;
        resumeTimer.Tick+=CheckResume;
        resumeTimer.Start();
        ReportResume("正在监控 " + job.Session);
        CheckResume(null,EventArgs.Empty);
    }

    internal async void RestoreResume()
    {
        try{
            if(Queue.Load(clock()) is not {} job)return;
            if(ExternalApi){StopResume("外部 API 模式已取消等待。");return;}
            var file=await Task.Run(()=>job.Session.Locate(ResumeHome));
            if(stopping||watch!=null||Queue.Load(clock())!=job)return;
            if(State.ActiveAccountID!=job.Account||!State.ActiveIdentityConfirmed||Identity(job.Account)!=job.Workspace)
            { StopResume("登录身份已变化，未恢复等待。");return; }
            Arm(job,file);
        }catch{if(watch==null)StopResume("无法核对上次等待的对话，请重新选择。");}
    }

    void ReportResume(string text)
    {
        resumeStatus = text;
        if (homeStatus != null) homeStatus.Text = ResumeSummary();
        if (resumeLabel != null) resumeLabel.Text = text;
    }

    void StopResume(string text)
    {
        try{Queue.Clear();}catch{text+=" 等待文件清理失败，请检查目录权限。";}
        watch = null;
        resumeTimer.Stop();
        ReportResume(text);
    }

    Guid? selectedResume;
    string? draftPrompt;
    TextBlock? homeStatus;

    string ResumeSummary() => ResumeRunning ? "续答中" : watch != null ? "等待中" : checkingResume ? "正在检查" :
        resumeStatus == "未启用" ? "未启用" : "查看状态";

    void AddResumeShortcut(Panel body)
    {
        var open = Button("自动续答",ShowResume,"\uE768");
        homeStatus=Text(ResumeSummary(),12,muted:true);
        homeStatus.Margin=new Thickness(8,0,0,0);
        ((StackPanel)open.Content).Children.Add(homeStatus);
        open.HorizontalAlignment=HorizontalAlignment.Stretch;
        open.Margin = new Thickness(4,0,0,0);
        open.MinHeight=34;
        open.ToolTip = "选择对话、查看状态或取消等待";
        System.Windows.Automation.AutomationProperties.SetName(open,"自动续答");
        body.Children.Add(open);
    }

    void ShowResume() => ShowResume(null);

    internal void ShowResume(Guid? selected)
    {
        if(ExternalApi){MessageBox.Show(this,"外部 API 模式不使用官方额度续答，请先恢复原配置。");return;}
        selectedResume = watch?.Session.Id ?? selected ?? selectedResume;
        Navigate("resume");
    }

    async void BuildResumePage(StackPanel body)
    {
        var home = ResumeHome;
        var panel = new StackPanel { Margin=new Thickness(20,0,20,18) };
        System.Windows.Documents.TextElement.SetFontSize(panel,13);
        body.Children.Add(panel);
        var buttons = new System.Windows.Controls.Primitives.UniformGrid {
            Rows=1, Margin=new Thickness(0,4,0,10) };
        TextBlock Heading(string title) => new() { Text=title, FontSize=13,
            FontWeight=FontWeights.SemiBold, Margin=new Thickness(0,10,0,6) };
        resumeLabel = new TextBlock { Text=resumeStatus, TextWrapping=TextWrapping.Wrap,
            FontWeight=FontWeights.SemiBold, Padding=new Thickness(14,10,14,10) };

        panel.Children.Add(new Border{Child=resumeLabel,CornerRadius=new CornerRadius(6),Background=B("Selected")});
        panel.Children.Add(Heading("本机对话（最近 100 条）"));
        var list = new ComboBox { MinHeight=34, MaxDropDownHeight=300, FontSize=13 };
        panel.Children.Add(list);
        var detail = new TextBlock { FontSize=12,Foreground=B("Muted"), TextWrapping=TextWrapping.Wrap, Margin=new Thickness(0,6,0,0) };
        list.SelectionChanged += (_,_) => detail.Text = list.SelectedItem is ResumeSession item
            ? "会话 ID  "+item.Id : "";
        detail.Visibility=Visibility.Collapsed;list.SelectionChanged+=(_,_)=>detail.Visibility=list.SelectedItem==null?Visibility.Collapsed:Visibility.Visible;
        panel.Children.Add(detail);
        panel.Children.Add(Heading("续答指令"));
        var prompt = new TextBox { Text=watch?.Prompt ?? draftPrompt ?? "继续上次因额度中断的工作。先检查进度，已完成则停止。遵守原权限，遇到需要确认的事项请暂停。",
            FontSize=13, Padding=new Thickness(8), TextWrapping=TextWrapping.Wrap,
            VerticalScrollBarVisibility=ScrollBarVisibility.Auto, Height=84,AcceptsReturn=true, MaxLength=500 };
        panel.Children.Add(prompt);
        prompt.TextChanged += (_,_) => draftPrompt=prompt.Text;
        list.SelectionChanged += (_,_) => selectedResume=(list.SelectedItem as ResumeSession)?.Id;
        var bound=State.Accounts.FirstOrDefault(r=>r.Profile.Id==State.ActiveAccountID&&!r.Profile.IsAntigravity)?.Profile;
        var confirm = new CheckBox { Content=new TextBlock {
            Text="确认此对话属于以下账号和工作区\n"+(bound==null?"未登录":Full(bound)),
            TextWrapping=TextWrapping.Wrap, FontSize=13 }, Margin=new Thickness(0,12,0,8) };
        list.SelectionChanged+=(_,_)=>confirm.IsChecked=false;
        panel.Children.Add(confirm);
        panel.Children.Add(buttons);
        panel.Children.Add(new TextBlock { TextWrapping=TextWrapping.Wrap, FontSize=12,Foreground=B("Muted"),LineHeight=18,
            Text="每 30 秒检查一次，额度恢复后只续答一次。等待最长 8 天，重启后继续。续答会消耗额度，并可能修改项目。" });
        var start = new Button { Content="开始等待", HorizontalAlignment=HorizontalAlignment.Stretch, FontSize=13, Height=34, Margin=new Thickness(0,0,6,0) };
        var cancel = new Button { Content="取消等待", HorizontalAlignment=HorizontalAlignment.Stretch, FontSize=13, Height=34, Margin=new Thickness(6,0,0,0) };
        PrimaryAction(start);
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
                if(confirm.IsChecked!=true||bound?.Id!=id||!State.ActiveIdentityConfirmed||IsBusy||watch!=null||checkingResume)
                { ReportResume("请核对所选对话所属的账号与工作区。");return; }
                if(snapshot.Event=="other"||string.IsNullOrWhiteSpace(prompt.Text))
                { ReportResume("对话存在其他错误或指令为空，未启用。");return; }
                var job=new ResumeJob(session,id,Identity(id),prompt.Text.Trim(),snapshot.Length,
                    snapshot.Event=="quota",clock(),clock().AddDays(8),snapshot.Directory,snapshot.Interruption);
                Arm(job,file);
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
        var file=resumeFile!;
        bool Valid() => !finding && !native.IsInstalling && !stopping && State.ActiveIdentityConfirmed && State.ActiveAccountID == job.Account
            && !State.IsMutating && !State.IsAddingAccount && !IsBusy && !runningWarm;
        try
        {
            if(ExternalApi){StopResume("外部 API 模式已取消等待。");return;}
            if(clock()>=job.Expires){StopResume("等待已到期。");return;}
            if (!State.ActiveIdentityConfirmed || State.ActiveAccountID != job.Account)
            { StopResume("账号已变化或身份未确认，已停止。"); return; }
            if (!Valid()) return;
            var state = await Task.Run(() => job.Session.Inspect(file));
            if (!ReferenceEquals(watch, job)) return;
            if (!job.Confirmed && state.Event == "ended" && job.Baseline == state.Length)
            { ReportResume("等待对话开始下一轮 · " + job.Session); return; }
            if (state.Event is "ended" or "other" || (job.Confirmed && state.Length != job.Baseline))
            { StopResume("对话已变化或结束，未发送。"); return; }
            if(state.Directory!=job.Directory||state.Length<job.Baseline){StopResume("会话记录已重置。");return;}
            if (!job.Confirmed && state.Event != "quota")
            { ReportResume("等待明确的额度中断 · " + job.Session); return; }
            if (!job.Confirmed)
            {
                job=job with { Confirmed=true, Baseline=state.Length, Interruption=state.Interruption };
                Queue.Save(job); watch=job;
            }
            if(!job.Accepts(state,clock())||Identity(job.Account)!=job.Workspace)
            {StopResume("会话或工作区不匹配，未发送。");return;}
            if (clock()<job.Next){ReportResume($"等待 {job.Next.LocalDateTime:MM-dd HH:mm} 后复查 · {job.Session}");return;}
            if (!Valid()) return;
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
                job=job with {Next=reset.AddSeconds(15)};
                Queue.Save(job);watch=job;
                ReportResume($"等待 {reset.LocalDateTime:MM-dd HH:mm} 后复查 · {job.Session}");
                return;
            }
            var latest=await Task.Run(()=>job.Session.Inspect(file));
            if (!ReferenceEquals(watch, job) || !Valid()) return;
            if (latest!=state || !File.Exists(cliFile))
            { StopResume("会话发生变化或 CLI 不可用，未发送。"); return; }
            var info=new ProcessStartInfo(cliFile) { WorkingDirectory=state.Directory, UseShellExecute=false,
                CreateNoWindow=true, StandardInputEncoding=new System.Text.UTF8Encoding(false), RedirectStandardInput=true, RedirectStandardOutput=true, RedirectStandardError=true };
            foreach (var arg in new[]{"exec","resume","--all",job.Session.Id.ToString("D"),"-"})
                info.ArgumentList.Add(arg);
            foreach(var key in new[]{"OPENAI_API_KEY","CODEX_API_KEY","CODEX_ACCESS_TOKEN","OPENAI_BASE_URL"})
                info.Environment.Remove(key);
            info.Environment["CODEX_HOME"]=ResumeHome;
            if(ExternalApi||Identity(job.Account)!=job.Workspace||!Queue.Claim(job,latest,clock()))
            { StopResume("已处理过该中断或身份不匹配，未重复发送。");return; }
            ResumeRunning=true;
            StopResume("正在续答，请等待任务结束后再切换账号。");
            using var process=Process.Start(info) ?? throw new IOException();
            var stdout=process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
            var stderr=process.StandardError.BaseStream.CopyToAsync(Stream.Null);
            try
            {
                await process.StandardInput.WriteLineAsync(job.Prompt);
                process.StandardInput.Close();
            }
            catch
            {
                try{process.StandardInput.Close();}catch{}
                await process.WaitForExitAsync();
                throw;
            }

            await Task.WhenAll(stdout,stderr,process.WaitForExitAsync());
            if (watch==null) ReportResume(process.ExitCode==0?"续答已返回，请查看原对话。":"续答失败，请检查 CLI 登录和项目权限。");
        }
        catch (Exception) { if (ReferenceEquals(watch, job) || watch==null) StopResume("无法验证对话或执行续答，已停止。"); }
        finally { if(ResumeRunning){ResumeRunning=false;OnExternalChanged();} checkingResume=false; if (homeStatus != null) homeStatus.Text=ResumeSummary(); }
    }
}
