using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Media;
using CodexAccountSwitcher.Core;
using Forms=System.Windows.Forms;

namespace CodexAccountSwitcher;
internal sealed class ViewPrefs {
    public HashSet<Guid> Stars {get;set;}=new();
    public HashSet<Guid> Hidden {get;set;}=new();
    public Dictionary<string,bool> Open {get;set;}=new();
    public int Tab {get;set;}
}
public sealed partial class MainWindow {
    ViewPrefs prefs=new();
    string PrefFile=>Path.Combine(dataPath,"compact-view.json");
    void LoadView(){
        try{if(File.Exists(PrefFile)){
            SecureFiles.RejectLinks(PrefFile);
            var v=JsonSerializer.Deserialize<ViewPrefs>(File.ReadAllBytes(PrefFile));
            if(v is {Stars:not null,Hidden:not null,Open:not null,Tab:>=0 and <=3})prefs=v;
        }}catch{}
    }
    void StoreView(bool preserve=true){
        try{SecureFiles.AtomicWrite(PrefFile,JsonSerializer.SerializeToUtf8Bytes(prefs));}
        catch{localError="视图偏好未保存，本次仍可使用。";}
        Render(preserve);
    }
    bool Hidden(Profile p)=>prefs.Hidden.Contains(p.Id)&&!State.IsActive(p);
    bool Star(Profile p)=>prefs.Stars.Contains(p.Id);
    string NameOf(Profile p){
        var space=SpaceTitle(p);
        if(space.Length==0)space="工作区 "+p.Id.ToString("N")[..5];
        return string.IsNullOrWhiteSpace(p.Note)?space:p.Note+" · "+space;
    }
    string Mail(Profile p)=>p.Email??p.DisplayName;
    string Full(Profile p)=>Mail(p)+"  /  "+NameOf(p);
    string GroupId(Profile p)=>Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Mail(p).ToLowerInvariant())));
    Usage? RankedQuota(AccountRow r){
        if(r.Profile.IsAntigravity||Hidden(r.Profile)||NeedsLogin(r)||spareFailed.Contains(r.Profile.Id))return null;
        var now=clock();
        if(ValidOther(r) is {} lines){
            var five=lines.FirstOrDefault(x=>x.Minutes==300);
            var week=lines.FirstOrDefault(x=>x.Minutes==10080);
            return five.Left>0&&week.Left>0&&five.At>now&&week.At>now?new Usage(week.Left,week.At,five.Left,five.At):null;
        }
        return string.IsNullOrEmpty(r.UsageError)&&r.Usage is {FiveHourRemainingPercent:>0 and <=100, RemainingPercent:>0 and <=100} u
            &&u.ResetsAt>now&&u.FiveHourResetsAt>now?u:null;
    }
    bool Eligible(AccountRow r)=>RankedQuota(r)!=null;
    double Score(AccountRow r){
        if(RankedQuota(r) is not {} u)return -1;
        int f=u.FiveHourRemainingPercent!.Value,w=u.RemainingPercent;
        var soon=1-Math.Clamp((u.FiveHourResetsAt!.Value-DateTimeOffset.Now).TotalHours/5,0,1);
        return Math.Min(f,w)*.55+f*.25+w*.20+soon*2;
    }
    AccountRow? Best()=>State.Accounts.Where(r=>Eligible(r)&&!State.IsActive(r.Profile)).OrderByDescending(Score).ThenByDescending(r=>Star(r.Profile)).FirstOrDefault();
    void SelectSpace(Guid id){
        if(IsBusy||State.IsAddingAccount)return;
        var row=State.Accounts.FirstOrDefault(r=>r.Profile.Id==id);
        if(row==null||State.IsActive(row.Profile)||row.WorkspaceReverted)return;
        target=row;page="switch";Render();
    }
    Button Small(string title,Action click,string? tip=null){
        var b=Button(title,click);b.MinWidth=26;b.MinHeight=26;b.Padding=new Thickness(8,2,8,2);
        b.ToolTip=tip;b.Margin=new Thickness(4,0,0,0);return b;
    }
    void CompactList(StackPanel list,AccountRow[] rows){
        var visible=rows.Where(r=>!Hidden(r.Profile)).ToArray();
        var tabs=new StackPanel{Orientation=Orientation.Horizontal,Margin=new Thickness(6,8,6,8)};
        var labels=new[]{"按邮箱","额度优先","收藏 "+visible.Count(r=>Star(r.Profile)),"隐藏 "+(rows.Length-visible.Length)};
        for(int i=0;i<labels.Length;i++){
            int j=i;var tab=Small(labels[j],()=>{prefs.Tab=j;StoreView(false);});tab.Padding=new Thickness(5,2,5,2);
            if(prefs.Tab==j){tab.BorderBrush=B("Accent");tab.Foreground=B("Accent");tab.Background=B("Selected");}
            tabs.Children.Add(tab);
        }
        var reload=Small(refreshAll?"刷新中…":"刷新全部",ManualRefresh,"刷新所有工作区额度");reload.IsEnabled &= !refreshAll&&!runningWarm&&!State.IsAddingAccount;reload.Foreground=B("Accent");AutomationProperties.SetName(reload,"刷新全部额度");
        reload.Margin=new Thickness(4,8,10,8);list.Children.Add(Pair(tabs,reload));
        var best=Best();
        if(prefs.Tab==1){
            var hint=Text("优先看两档额度中较低的一档，接近重置时略微优先",11,muted:true);
            hint.Margin=new Thickness(12,0,10,8);list.Children.Add(hint);
        }
        if(prefs.Tab==0){
            var groups=visible.GroupBy(r=>GroupId(r.Profile)).OrderByDescending(g=>g.Any(r=>State.IsActive(r.Profile))).ThenByDescending(g=>g.Any(r=>Star(r.Profile))).ToList();
            foreach(var g in groups){
                bool current=g.Any(r=>State.IsActive(r.Profile));
                bool open=prefs.Open.TryGetValue(g.Key,out var saved)?saved:current||g.Any(r=>Star(r.Profile))||groups.Count==1||!State.ActiveAccountID.HasValue&&g==groups.First();
                var mail=Mail(g.First().Profile);
                var heading=Text((open?"▾   ":"▸   ")+mail,13,bold:true);heading.ToolTip=mail;
                var suggested=!open&&g.Any(r=>r.Profile.Id==best?.Profile.Id);var badge=Text((current?"当前  ·  ":"")+(suggested?"推荐  ·  ":"")+g.Count()+" 个空间",11,muted:!current&&!suggested);
                if(current||suggested)badge.Foreground=B("Accent");
                int expired=g.Count(NeedsLogin);
                if(expired>0){badge.Text=expired+" 个需登录";badge.Foreground=B("Warning");}
                var header=new Button{Content=Pair(heading,badge),Style=(Style)FindResource("AccountRow"),Padding=new Thickness(12,9,12,9),Background=B("Surface")};
                AutomationProperties.SetName(header,(open?"收起 ":"展开 ")+mail);
                header.Click+=(_,_)=>{prefs.Open[g.Key]=!open;StoreView();};
                list.Children.Add(Rule());list.Children.Add(header);
                if(open)foreach(var row in g.OrderByDescending(r=>Star(r.Profile)).ThenByDescending(r=>State.IsActive(r.Profile)))CompactRow(list,row,best,false);
            }
        }else{
            var ordered=prefs.Tab switch{
                1=>visible.OrderByDescending(Score).ThenByDescending(r=>Star(r.Profile)).ToArray(),
                2=>visible.Where(r=>Star(r.Profile)).ToArray(),
                _=>rows.Where(r=>Hidden(r.Profile)).ToArray()};
            foreach(var row in ordered)CompactRow(list,row,best,true);
            if(ordered.Length==0){var empty=Text(prefs.Tab==2?"点击工作区旁的 ☆ 收藏":"没有隐藏的工作区",12,muted:true);empty.Margin=new Thickness(16);list.Children.Add(empty);}
        }
        if(prefs.Tab==0&&visible.Length==0)list.Children.Add(Text("请到「隐藏」恢复工作区",12,muted:true));
    }
    void CompactRow(StackPanel list,AccountRow row,AccountRow? best,bool showMail){
        var p=row.Profile;bool active=State.IsActive(p);bool hidden=Hidden(p);
        var panel=new StackPanel{Margin=new Thickness(10,7,10,8)};
        list.Children.Add(Rule());
        list.Children.Add(new Border{Background=active?B("Selected"):Brushes.Transparent,Child=panel,BorderBrush=active?B("Accent"):Brushes.Transparent,BorderThickness=new Thickness(3,0,0,0)});
        var star=Small(Star(p)?"★":"☆",()=>{if(!prefs.Stars.Remove(p.Id))prefs.Stars.Add(p.Id);StoreView();},Star(p)?"取消收藏":"收藏置顶");
        star.Padding=new Thickness(2,0,2,0);star.Margin=new Thickness(0,0,6,0);
        if(Star(p))star.Foreground=B("Warning");
        var heading=Text(NameOf(p),13,bold:true);heading.ToolTip=Full(p);
        var tier=SpaceTitle(p);
        if(tier.StartsWith("Pro ",StringComparison.Ordinal)||tier.StartsWith("Business 高级席位",StringComparison.Ordinal)){
            heading.Foreground=B("Accent");
            if(!string.IsNullOrWhiteSpace(p.Note))heading.Text=tier.Split(" · ")[0]+" · "+p.Note+" · "+string.Join(" · ",tier.Split(" · ").Skip(1));
        }
        var left=new DockPanel();left.Children.Add(star);left.Children.Add(heading);
        var right=new StackPanel{Orientation=Orientation.Horizontal};
        if(NeedsLogin(row)){
            if(active)right.Children.Add(Text("使用中",11,muted:true));
            right.Children.Add(LoginButton(row));
        }
        else if(active){var tag=Text("使用中",12,bold:true);tag.Foreground=B("Accent");right.Children.Add(tag);}
        else if(!hidden){
            var select=Small(row.WorkspaceReverted?"需登录":"切换",()=>SelectSpace(p.Id),Full(p));
            select.IsEnabled &= !runningWarm&&!row.WorkspaceReverted&&!State.IsAddingAccount;
            AutomationProperties.SetAutomationId(select,"Switch-"+p.Id);right.Children.Add(select);
        }
        var more=Small("···",()=>{},"备注、显示与隐藏");more.Padding=new Thickness(3,0,3,0);
        more.Click+=(_,_)=>{
            var menu=new ContextMenu{PlacementTarget=more,Placement=System.Windows.Controls.Primitives.PlacementMode.Bottom};
            var login=new MenuItem{Header="重新登录",IsEnabled=CanLogin};login.Click+=(_,_)=>_ = LoginAgain(row);menu.Items.Add(login);
            var note=new MenuItem{Header="编辑备注"};note.Click+=(_,_)=>{NavigateNote(row);};menu.Items.Add(note);
            var hide=new MenuItem{Header=hidden?"恢复显示":active?"当前工作区不能隐藏":"隐藏工作区",IsEnabled=!active};
            hide.Click+=(_,_)=>{if(hidden)prefs.Hidden.Remove(p.Id);else prefs.Hidden.Add(p.Id);StoreView();};menu.Items.Add(hide);
            menu.IsOpen=true;
        };
        right.Children.Add(more); panel.Children.Add(Pair(left,right));
        if(showMail){var mail=Text(Mail(p),11,muted:true);mail.ToolTip=mail.Text;panel.Children.Add(mail);}
        var other=ValidOther(row);
        if(NeedsLogin(row))panel.Children.Add(Text(row.WorkspaceReverted?"登录对应其他空间，请重新选择工作区":"登录已过期。同账号登录一次后会尝试恢复其他工作区",11,muted:true));
        if(!row.WorkspaceReverted && other!=null){
            ShowOtherQuota(panel,p);
            panel.ToolTip="按实际返回周期显示 · "+spare[p.Id].Stamp.ToLocalTime().ToString("HH:mm")+" 更新";
        }else if(!row.WorkspaceReverted && row.Usage is { } u){
            if(State.Settings.ShowsFiveHourUsage&&u.FiveHourRemainingPercent is int f)
                panel.Children.Add(UsageLine("5 小时",f,Reset(u.FiveHourResetsAt,false)));
            panel.Children.Add(UsageLine("7 天",u.RemainingPercent,Reset(u.ResetsAt)));
            panel.ToolTip=BuildSubscriptionLine(row).Text+"   ·   重置次数 "+(u.ResetCreditsRemaining?.ToString()??"未知")+(u.CodexCreditBalance!=null?"   ·   点数 "+u.CodexCreditBalance:"");
        }else if(!NeedsLogin(row)){
            var unavailable=Text(spareFailed.Contains(p.Id)?"额度读取失败，请重试":refreshing.Contains(p.Id)?"正在读取额度…":!spare.ContainsKey(p.Id)?"尚未获取额度":"未返回有效额度",11,muted:true);
            unavailable.ToolTip=row.UsageError;panel.Children.Add(unavailable);
        }
        if(hidden)panel.Children.Add(Small("恢复显示",()=>{prefs.Hidden.Remove(p.Id);StoreView();}));
        var action=Small("预热",()=>_ = WarmOne(p),"仅预热此工作区，不切换账号");
        bool noFive=other!=null&&other.All(x=>x.Minutes!=300);
        action.IsEnabled &= !runningWarm&&!row.WorkspaceReverted&&!State.IsAddingAccount&&!noFive;
        AutomationProperties.SetAutomationId(action,"WarmOne-"+p.Id);
        var rule=plans.Get(WarmKey(p));var msg=WarmLine(p,rule).Replace("手动  ·  尚未检查","手动预热").Replace("全天  ·  尚未检查","全天自动预热");
        if(noFive)msg="此周期不支持 5 小时预热";
        var low=(other?.Min(x=>x.Left)??Math.Min(row.Usage?.FiveHourRemainingPercent??100,row.Usage?.RemainingPercent??100))<=(State.Settings.LowUsageThreshold??10);
        bool stale=other==null&&row.Usage!=null&&NeedsOther(row);
        var flag=low?"低额度":best?.Profile.Id==p.Id?"推荐":"";
        var status=Text((flag==""?"":flag+"  ·  ")+msg,11,muted:true);
        if(low)status.Foreground=B("Warning");else if(flag!="")status.Foreground=B("Accent");
        if(other==null)status.ToolTip=string.Join("\n",new[]{msg,row.UsageError}.Concat(rule.History.Take(3)).Where(l=>!string.IsNullOrEmpty(l)));
        var actions=new StackPanel{Orientation=Orientation.Horizontal};
        if(!NeedsLogin(row)){
            var busy=refreshing.Contains(p.Id);
            var failed=spareFailed.Contains(p.Id)||(other==null&&!string.IsNullOrEmpty(row.UsageError));
            var label=busy?"刷新中…":failed?"刷新失败 · 重试":stale||other==null&&row.Usage==null?"待刷新":"刷新";
            var refresh=Small(label,()=>_ = ReadQuota(row,true),RefreshTip(p.Id));
            refresh.IsEnabled &= !busy&&!runningWarm&&!refreshAll&&!State.IsAddingAccount;
            ToolTipService.SetShowOnDisabled(refresh,true);
            refresh.Foreground=B(failed&&!busy?"Warning":"Accent");
            AutomationProperties.SetAutomationId(refresh,"Refresh-"+p.Id);
            actions.Children.Add(refresh);
            if(!hidden&&!noFive)actions.Children.Add(action);
        }
        var bottom=Pair(status,actions);bottom.Margin=new Thickness(0,4,0,0);panel.Children.Add(bottom);
    }
    bool fromCompact; void NavigateNote(AccountRow row){fromCompact=true;target=row;page="note";Render();}
    internal void QuickMenu(Forms.ContextMenuStrip menu){
        while(menu.Items.Count>3){var old=menu.Items[1];menu.Items.RemoveAt(1);old.Dispose();}
        int pos=1;
        void Add(string name,Action? act=null){
            var item=new Forms.ToolStripMenuItem(name.Replace("&","&&")){Enabled=act!=null&&!IsBusy&&!State.IsAddingAccount};
            if(act!=null)item.Click+=(_,_)=>act();
            menu.Items.Insert(pos++,item);
        }
        var current=State.Accounts.FirstOrDefault(r=>!r.Profile.IsAntigravity&&State.IsActive(r.Profile));
        string Caption(AccountRow r)=>Full(r.Profile)+(ValidOther(r) is {} lines?"   "+string.Join(" / ",lines.Select(l=>Period(l.Minutes)+" "+l.Left+"%")):r.Usage is {} u?"   "+(u.FiveHourRemainingPercent is int v?v+"% / ":"")+u.RemainingPercent+"%":"");
        if(current!=null)Add("使用中   "+Caption(current));
        void Pick(AccountRow r){if(runningWarm)StopWarm();Show();WindowState=WindowState.Normal;Activate();SelectSpace(r.Profile.Id);}
        var best=Best();
        if(best!=null)Add("推荐   "+Caption(best),()=>Pick(best));
        foreach(var r in State.Accounts.Where(r=>Star(r.Profile)&&!r.Profile.IsAntigravity&&!Hidden(r.Profile)&&!State.IsActive(r.Profile)&&!r.WorkspaceReverted&&r.Profile.Id!=best?.Profile.Id))
            Add("★   "+Caption(r),()=>Pick(r));
        Add("刷新全部额度",ManualRefresh);
        if(runningWarm)Add("停止预热",StopWarm);else Add("全部预热（按需发送）",()=>{OpenWindow();Navigate("accounts");_ = QuickWarm();});
    }
    static string ActivityHint(){
        try{
            var home=Environment.GetEnvironmentVariable("CODEX_HOME")??Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".codex");
            foreach(var day in new[]{DateTime.Now,DateTime.UtcNow,DateTime.Now.AddDays(-1)}.DistinctBy(d=>d.Date)){
                string folder=Path.Combine(home,"sessions",day.ToString("yyyy/MM/dd",System.Globalization.CultureInfo.InvariantCulture));
                if(!Directory.Exists(folder))continue;
                if(Directory.EnumerateFiles(folder,"rollout-*.jsonl").Any(f=>File.GetLastWriteTimeUtc(f)>DateTime.UtcNow.AddMinutes(-3)))
                    return "最近 3 分钟有本地会话活动。请先确认任务已结束，切换会重启客户端。";
            }
        }catch{}
        return "无法确认所有后台任务是否已结束。切换前请保存工作。";
    }
}


