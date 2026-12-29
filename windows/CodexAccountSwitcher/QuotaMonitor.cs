using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Windows.Threading;
using CodexAccountSwitcher.Core;

namespace CodexAccountSwitcher;

public sealed partial class MainWindow
{
    readonly QuotaWarnings warnings=new();
    readonly DispatcherTimer quotaTimer=new(){Interval=TimeSpan.FromSeconds(2)};
    FileSystemWatcher? sessionActivity;
    DateTimeOffset activeUntil;
    Guid? monitored;
    DateTimeOffset nextPoll;
    int failures;
    bool polling;
    internal event Action<string,string>? QuotaAlert;

    void StartQuotaMonitor(){
        activeUntil=clock().AddMinutes(2);
        // Only filenames and modification events. No session content is read.
        try{
            var home=Environment.GetEnvironmentVariable("CODEX_HOME")??Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".codex");
            sessionActivity=new FileSystemWatcher(Path.Combine(home,"sessions"),"rollout-*.jsonl"){
                IncludeSubdirectories=true,NotifyFilter=NotifyFilters.LastWrite|NotifyFilters.FileName};
            sessionActivity.Changed+=Activity;sessionActivity.Created+=Activity;
            sessionActivity.EnableRaisingEvents=true;
        }catch{sessionActivity?.Dispose();sessionActivity=null;}
        Closed+=(_,_)=>{quotaTimer.Stop();sessionActivity?.Dispose();};
        quotaTimer.Tick+=async(_,_)=>{
            var limit=State.Settings.LowUsageThreshold;
            warnings.Configure(limit);
            if(limit==null){monitored=null;return;}
            if(polling||refreshAll||stopping||IsBusy||State.IsAddingAccount||!State.ActiveIdentityConfirmed||!File.Exists(cliFile))return;
            var row=State.Accounts.FirstOrDefault(r=>r.Profile.Id==State.ActiveAccountID);
            if(row==null||row.Profile.IsAntigravity||row.WorkspaceReverted)return;
            var id=row.Profile.Id;
            if(monitored!=id){monitored=id;failures=0;nextPoll=default;}
            if(clock()<nextPoll||refreshing.Contains(id))return;
            if(lastSuccess.TryGetValue(id,out var recent)&&clock()-recent<TimeSpan.FromSeconds(6))return;
            polling=true;
            try{
                var begin=clock();
                await ReadQuota(row,true,true);
                if(!spare.TryGetValue(id,out var data)||data.Stamp<begin)failures++;else failures=0;
                var remaining=failures>0?100:data.Lines.Where(l=>l.Left>0).Select(l=>l.Left).DefaultIfEmpty(0).Min();
                nextPoll=begin.AddSeconds(QuotaWarnings.Seconds(sessionActivity==null||clock()<activeUntil,remaining,limit.Value,failures));
                if(failures>0)nextPoll=clock().AddSeconds(QuotaWarnings.Seconds(false,100,limit.Value,failures));
            }finally{polling=false;}
        };
        quotaTimer.Start();ObserveQuota();
    }
    void Activity(object sender,FileSystemEventArgs e){
        Dispatcher.BeginInvoke(new Action(()=>{
            if(clock()>=activeUntil&&failures==0)nextPoll=default;
            activeUntil=clock().AddMinutes(2);
        }));
    }
    void Warn(AccountRow row,IEnumerable<(int Minutes,int Left,DateTimeOffset? At)> lines){
        if(stopping||!State.ActiveIdentityConfirmed||State.IsMutating||State.ActiveAccountID!=row.Profile.Id||
           row.Profile.IsAntigravity||row.WorkspaceReverted)return;
        warnings.Configure(State.Settings.LowUsageThreshold);
        var details=new List<string>();
        int highest=0;
        foreach(var l in lines){
            int level=warnings.Check(row.Profile.Id,l.Minutes,l.Left,l.At,clock());
            if(level==0)continue;
            highest=Math.Max(highest,level);
            details.Add($"{Period(l.Minutes)}剩余 {l.Left}%");
        }
        if(highest!=0)QuotaAlert?.Invoke(highest==1?"Codex 额度预警":"Codex 额度不足",
            string.Join("，",details)+" · "+NameOf(row.Profile));
    }
}

