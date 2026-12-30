using System;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodexAccountSwitcher.Core;

namespace CodexAccountSwitcher;

public partial class App {
    internal async Task<int> InstallSpaces(WorkspaceDiscovery scan,string root,System.Threading.CancellationToken stop=default){
        if(client==null||window==null||exiting||updatingRestart)throw new InvalidOperationException();
        var runtime=await Task.Run(()=>HostRuntime.Resolve(Assembly.GetExecutingAssembly()));
        if(exiting)throw new OperationCanceledException();
        var old=client;
        old.Changed-=RefreshTray;old.LowUsage-=ShowLowUsageNotification;
        await old.DisposeAsync();
        try{return await Task.Run(()=>scan.Commit(stop));}
        finally{
            if(!exiting){client=new CoreClient(runtime,root);
            window.Rebind(client);
            client.Changed+=RefreshTray;client.LowUsage+=ShowLowUsageNotification;
            await client.InitializeAsync();}
        }
    }
}
public sealed partial class MainWindow {
    readonly DispatcherTimer spaceTimer=new(){Interval=TimeSpan.FromSeconds(15)};
    Dictionary<Guid,SpaceName> spaceNames=new();
    readonly Dictionary<Guid,(DateTimeOffset Stamp,List<(int Minutes,int Left,DateTimeOffset? At)> Lines)> spare=new();
    bool finding,installingSpaces;
    DateTime nextScan;
    string? spaceStatus;
    string priorSet="";
    string Fingerprint()=>string.Join(",",Profiles().Select(a=>a.Id).OrderBy(a=>a));
    internal void Rebind(CoreClient next){
        client.Changed-=QueueSnapshot;client=next;client.Changed+=QueueSnapshot;
    }
    internal void InitSpaces(){
        spaceNames=WorkspaceDiscovery.ReadNames(dataPath);StartQuotaMonitor();
        spaceTimer.Tick+=async(_,_)=>{
            if(IsBusy||State.IsAddingAccount||finding||page=="note")return;
            if(DateTime.UtcNow>=nextScan||Fingerprint()!=priorSet)await SyncSpaces(false);
        };
        Closed+=(_,_)=>{spaceTimer.Stop();warmTimer.Stop();};
        spaceTimer.Start();OnExternalChanged();_ = SyncSpaces(false);
        var fallbackTimer=new DispatcherTimer{Interval=TimeSpan.FromSeconds(30)};
        fallbackTimer.Tick+=async(_,_)=>await LoadSpare();
        Closed+=(_,_)=>fallbackTimer.Stop();fallbackTimer.Start();
        IsVisibleChanged+=(_,_)=>{if(IsVisible)_ = LoadSpare();};
    }
    readonly Dictionary<Guid,(DateTimeOffset Checked,string Plan)> planChecks=new();
    string SpaceTitle(Profile p){
        if(p.IsAntigravity)return "";
        spaceNames.TryGetValue(p.Id,out var info);
        var row=State.Accounts.FirstOrDefault(r=>r.Profile.Id==p.Id);
        var sub=row?.SubscriptionView;
        var now=DateTimeOffset.UtcNow;
        string? live=sub!=null && !sub.NeedsUpdate(now) && sub.IsActive!=false && string.IsNullOrEmpty(sub.RefreshError)?sub.PlanType:null;
        string? quota=planChecks.TryGetValue(p.Id,out var recent)&&now-recent.Checked<TimeSpan.FromHours(6)?recent.Plan:null;
        string plan=row?.WorkspaceReverted==true?"":PlanLabel.Resolve(quota,live,info?.Plan);
        string title=info?.Title??"";
        if(plan.Length==0)return title;
        if(title.Length==0)return plan+" · 工作区 "+p.Id.ToString("N")[..5];
        return plan.StartsWith("Pro",StringComparison.Ordinal)||plan.Contains("高级席位")?plan+" · "+title:title+" · "+plan;
    }
    void SpaceBar(StackPanel body){
        var n=Profiles().Select(a=>a.Email??a.Id.ToString()).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        string text=spaceStatus??$"{n} 个账号 · {Profiles().Length} 个工作区";
        var line=Text(text,11,muted:true);line.ToolTip=text;
        var button=Button("同步工作区",()=>_ = SyncSpaces(true));
        button.Padding=new Thickness(9,3,9,3);button.MinHeight=28;
        button.IsEnabled &= !finding&&!State.IsAddingAccount;
        button.ToolTip="查找可访问的个人空间和团队，恢复同账号已过期的工作区。不会切换当前登录。";
        var bar=Pair(line,button);bar.Margin=new Thickness(20,0,20,8);body.Children.Add(bar);
    }
    async Task SyncSpaces(bool manual){
        if(finding||runningWarm||IsBusy||State.IsAddingAccount||Profiles().Length==0)return;
        finding=true;var before=Fingerprint();priorSet=before;nextScan=DateTime.UtcNow.AddHours(6);
        try{
            spaceStatus="正在查找工作区…";OnExternalChanged();
            if(!File.Exists(cliFile)){
                var desktop=await DesktopController.DiscoverAsync();
                cliFile=Path.Combine(Path.GetDirectoryName(desktop.Executable)!,"resources","codex.exe");
            }
            if(!File.Exists(cliFile))throw new IOException();
            _ = LoadSpare();
            var scan=new WorkspaceDiscovery(dataPath,cliFile);
            var expired=State.Accounts.Where(r=>manual&&!r.Profile.IsAntigravity&&NeedsLogin(r)).ToArray();
            var home=Environment.GetEnvironmentVariable("CODEX_HOME")??Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".codex");
            foreach(var r in expired)scan.PrepareRepair(home,r.Profile,State.IsActive(r.Profile));
            await scan.Scan(manual,(i,n)=>{spaceStatus=$"正在同步工作区  {i}/{n}";OnExternalChanged();},stop:shutdown.Token);
            if(before!=Fingerprint()||runningWarm||IsBusy||State.IsAddingAccount||page is "note" or "remove" or "switch"){
                nextScan=DateTime.UtcNow.AddMinutes(1);spaceStatus="账号状态已变，稍后重试";return;
            }
            int count=0;
            if(scan.HasChanges){
                installingSpaces=true;spaceStatus="正在保存工作区…";OnExternalChanged();
                count=await ((App)Application.Current).InstallSpaces(scan,dataPath,shutdown.Token);
                foreach(var r in expired.Where(r=>scan.Repaired.Contains(r.Profile.Id)))ClearLoginFailure(r.Profile);
                priorSet=Fingerprint();
            }else scan.SaveNames();
            spaceNames=scan.Names;
            int n=Profiles().Select(a=>a.Email??a.Id.ToString()).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            spaceStatus=$"{n} 个账号 · {Profiles().Length} 个工作区"+(count>0?$" · 新增 {count}":"");
            if(expired.Length>0)spaceStatus+=$" · 恢复 {scan.Repaired.Count}/{expired.Length}";
            if(scan.Missing>0)spaceStatus+=$" · {scan.Missing} 个不可用或需授权";
            if(scan.Errors>0){spaceStatus+=$" · {scan.Errors} 项待重试";nextScan=DateTime.UtcNow.AddMinutes(20);}
            installingSpaces=false;
            if(count>0||manual)RefreshUsage();
        }catch{spaceStatus="同步未完成，请检查登录后重试";nextScan=DateTime.UtcNow.AddMinutes(20);}
        finally{installingSpaces=false;finding=false;OnExternalChanged();_ = LoadSpare();}
    }
    void HideAfterRemoval(Guid id){
        try{
            string file=Path.Combine(dataPath,"workspace-hidden-v1.json");
            var set=File.Exists(file)?JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllBytes(file))!:new HashSet<string>();
            if(spaceKeys.TryGetValue(id,out var key)){set.Add(key);SecureFiles.AtomicWrite(file,JsonSerializer.SerializeToUtf8Bytes(set));}
        }catch{spaceStatus="未保存工作区隐藏设置";}
    }
    readonly Dictionary<Guid,string> spaceKeys=new();
    void RememberKey(Guid id){
        try{
            var row=JsonNode.Parse(File.ReadAllBytes(Path.Combine(dataPath,"accounts.json")))!["accounts"]!.AsArray().Single(x=>Guid.Parse(x!["id"]!.ToString())==id)!;
            spaceKeys[id]=row["email"]!.ToString().Trim().ToLowerInvariant()+"\n"+row["accountID"]!.ToString();
        }catch{}
    }
    bool loadingSpare,refreshAll;
    bool spareBusy=>loadingSpare||refreshAll||refreshing.Count!=0;
    readonly HashSet<Guid> refreshing=new(),directQuota=new(),loginFailed=new();
    readonly Dictionary<Guid,DateTimeOffset> lastSuccess=new(),lastAttempt=new();
    readonly Dictionary<Guid,Usage> observed=new();
    void ObserveQuota(){
        foreach(var row in State.Accounts){
            var id=row.Profile.Id;
            if(row.Usage is not {} usage||row.UsageStatus!="loaded"||!string.IsNullOrEmpty(row.UsageError)){
                observed.Remove(id);continue;
            }
            if(observed.TryGetValue(id,out var previous)&&previous==usage)continue;
            observed[id]=usage;
            if(!row.Profile.IsAntigravity){
                var readings=new List<(int,int,DateTimeOffset?)>{(10080,usage.RemainingPercent,usage.ResetsAt)};
                if(usage.FiveHourRemainingPercent is int five)readings.Add((300,five,usage.FiveHourResetsAt));
                Warn(row,readings);
            }
            if(NeedsOther(row))continue;
            lastSuccess[id]=clock();
            directQuota.Remove(id);spareFailed.Remove(id);loginFailed.Remove(id);
        }
    }
    string RefreshTip(Guid id)=> "仅刷新此工作区额度，不预热、不切换账号。"+(lastSuccess.TryGetValue(id,out var t)
        ? $"\n本次运行最近成功读取：{t.ToLocalTime():yyyy-MM-dd HH:mm:ss}" : "\n本次运行暂无成功记录");

    internal event Action? SupplementChanged;
    readonly HashSet<Guid> spareFailed=new();
    static string Period(int mins)=>mins switch{
        300=>"5 小时",10080=>"7 天",1440=>"每日",
        _ when mins%1440==0=>(mins/1440)+" 天",
        _ when mins%60==0=>(mins/60)+" 小时",
        _=>mins+" 分钟"
    };
    bool NeedsOther(AccountRow r)=>!r.Profile.IsAntigravity&&!r.WorkspaceReverted&&
        (r.Usage==null||!string.IsNullOrEmpty(r.UsageError)||r.Usage.ResetsAt<=DateTimeOffset.UtcNow||r.Usage.FiveHourResetsAt<=DateTimeOffset.UtcNow);
    List<(int Minutes,int Left,DateTimeOffset? At)>? ValidOther(AccountRow row){
        if(row.WorkspaceReverted||(!directQuota.Contains(row.Profile.Id)&&!NeedsOther(row))||!spare.TryGetValue(row.Profile.Id,out var data)||data.Lines.Count==0||
           DateTimeOffset.UtcNow-data.Stamp>TimeSpan.FromMinutes(10)||data.Lines.Any(x=>x.At<=DateTimeOffset.UtcNow))return null;
        return data.Lines;
    }
    internal (int Left,string Label)? OtherTray(){
        var row=State.Accounts.FirstOrDefault(r=>r.Profile.Id==State.ActiveAccountID);
        if(row==null||ValidOther(row) is not {} lines)return null;
        var q=lines.FirstOrDefault(x=>x.Minutes==(State.Settings.StatusBarUsageWindow=="fiveHour"?300:10080));
        if(q.Minutes==0)q=lines[0];
        return(q.Left,Period(q.Minutes));
    }
    async void ManualRefresh(){
        if(refreshAll||IsBusy||runningWarm||State.IsAddingAccount)return;
        refreshAll=true;
        try{
            RefreshUsage();
            var rows=State.Accounts.Where(r=>!r.Profile.IsAntigravity&&!r.WorkspaceReverted).OrderByDescending(r=>State.IsActive(r.Profile)).ToArray();
            OnExternalChanged();
            for(int i=0;i<rows.Length&&!IsBusy&&!runningWarm&&!stopping;i+=2)
                await Task.WhenAll(rows.Skip(i).Take(2).Select(r=>ReadQuota(r,true)));
        }finally{refreshAll=false;if(!stopping)OnExternalChanged();}
    }
    async Task LoadSpare(){
        if(spareBusy||runningWarm||IsBusy||!File.Exists(cliFile))return;
        loadingSpare=true;
        try{
            foreach(var row in State.Accounts.Where(r=>!r.Profile.IsAntigravity&&!r.WorkspaceReverted).OrderByDescending(NeedsOther)){
                if(IsBusy||runningWarm||stopping||refreshAll)break;
                var id=row.Profile.Id;
                if(!IsVisible&&!State.IsActive(row.Profile))continue;
                var checkPlan=!Hidden(row.Profile)&&(!planChecks.TryGetValue(id,out var seen)||clock()-seen.Checked>=TimeSpan.FromHours(6));
                if(!checkPlan&&!NeedsOther(row))continue;
                if(!checkPlan&&row.Usage==null&&string.IsNullOrEmpty(row.UsageError)&&row.UsageStatus=="idle"&&(!spaceNames.TryGetValue(id,out var plan)||plan.Plan!="free"))continue;
                if(lastAttempt.TryGetValue(id,out var last)&&clock()-last<TimeSpan.FromMinutes(spareFailed.Contains(id)?1:5)
                    &&(spareFailed.Contains(id)||ValidOther(row)!=null||!NeedsOther(row)))continue;
                await ReadQuota(row,false);
            }
        }finally{loadingSpare=false;}
    }
    async Task ReadQuota(AccountRow row,bool manual,bool monitor=false){
        var id=row.Profile.Id;
        if(IsBusy||(!monitor&&runningWarm)||stopping||row.WorkspaceReverted||State.IsAddingAccount||!refreshing.Add(id))return;
        var display=manual||NeedsOther(row);
        var started=clock();
        try{
            if(display&&!monitor)OnExternalChanged();
            using var deadline=System.Threading.CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(40));
            if(!File.Exists(cliFile)){
                var app=await DesktopController.DiscoverAsync(deadline.Token);
                cliFile=Path.Combine(Path.GetDirectoryName(app.Executable)!,"resources","codex.exe");
            }
            var lines=new List<(int Minutes,int Left,DateTimeOffset? At)>();
            await QuotaReader.Probe(cliFile,dataPath,row.Profile,null,report=>{
                        var limits=(Dictionary<string,object>)report["rateLimits"];
                        string? kind=limits.GetValueOrDefault("planType") as string;
                        if(report.GetValueOrDefault("rateLimitsByLimitId") is Dictionary<string,object> buckets &&
                            buckets.GetValueOrDefault("codex") is Dictionary<string,object> codex){
                            if(codex.GetValueOrDefault("planType") is string specific && PlanLabel.Resolve(specific).Length>0)kind=specific;
                            if(codex.GetValueOrDefault("primary")!=null||codex.GetValueOrDefault("secondary")!=null)limits=codex;
                        }
                        var planCode=PlanLabel.Resolve(kind,report.GetValueOrDefault("verifiedAccountPlan") as string);
                        planChecks[id]=(DateTimeOffset.UtcNow,planCode);

                        foreach(string k in new[]{"primary","secondary"}){
                            if(!limits.TryGetValue(k,out var raw)||raw is not Dictionary<string,object> w)continue;
                            if(!w.TryGetValue("usedPercent",out var amount)||amount==null||!w.TryGetValue("windowDurationMins",out var duration)||duration==null)continue;
                            var used=Convert.ToDouble(amount);var mins=Convert.ToInt32(duration);
                            if(!double.IsFinite(used)||used<0||used>100||mins<=0)continue;
                            lines.Add((mins,(int)Math.Round(100-used),w.TryGetValue("resetsAt",out var t)&&t!=null?DateTimeOffset.FromUnixTimeSeconds(Convert.ToInt64(t)):null));
                        }

            },deadline.Token);
            lines.RemoveAll(l=>l.At<=clock());
            if(lines.Count==0)throw new InvalidDataException();
            if(!State.Accounts.Any(r=>r.Profile.Id==id&&!r.WorkspaceReverted))return;
            spare[id]=(clock(),lines);lastSuccess[id]=clock();Warn(row,lines);
            if(display)directQuota.Add(id);
            spareFailed.Remove(id);loginFailed.Remove(id);
        }catch(Exception ex){
            if(display&&!stopping&&(!monitor||failures>=1)&&(!lastSuccess.TryGetValue(id,out var success)||success<started)){
                spareFailed.Add(id);
                if(!monitor&&ex.Message.Contains("登录凭据已过期"))loginFailed.Add(id);
            }
            if(!planChecks.ContainsKey(id))planChecks[id]=(clock().AddHours(-6).AddMinutes(10),"");
        }finally{
            refreshing.Remove(id);lastAttempt[id]=clock();
            if(!stopping){OnExternalChanged();SupplementChanged?.Invoke();}
        }
    }
    bool ShowOtherQuota(StackPanel panel,Profile p){
        var row=State.Accounts.FirstOrDefault(r=>r.Profile.Id==p.Id);
        if(row==null||ValidOther(row) is not {} lines)return false;
        foreach(var line in lines)panel.Children.Add(UsageLine(Period(line.Minutes),line.Left,Reset(line.At)));
        return true;
    }
}


