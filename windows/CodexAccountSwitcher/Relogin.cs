using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using CodexAccountSwitcher.Core;

namespace CodexAccountSwitcher;

public partial class App
{
    internal async Task ReplaceLogin(string runtime,string root,ReloginTarget target,byte[] verified,CancellationToken stop)
    {
        if(client==null||window==null||exiting||updatingRestart)throw new InvalidOperationException();
        var old=client;
        old.Changed-=RefreshTray;old.LowUsage-=ShowLowUsageNotification;
        await old.DisposeAsync();
        try { await Task.Run(()=>target.Commit(verified,stop)); }
        finally {
            if(!exiting){
                client=new CoreClient(runtime,root);
                window.Rebind(client);
                client.Changed+=RefreshTray;client.LowUsage+=ShowLowUsageNotification;
                await client.InitializeAsync();
            }
        }
    }
}

public sealed partial class MainWindow
{
    CancellationTokenSource? relogin;
    bool savingLogin;
    string? loginMessage;
    private bool NeedsLogin(AccountRow row) => loginFailed.Contains(row.Profile.Id) || ReloginTarget.Required(row) ||
        (!row.Profile.IsAntigravity && plans!=null && plans.Get(WarmKey(row.Profile)).Result=="登录过期，请重新登录");
    private bool CanLogin => !IsBusy&&!State.IsAddingAccount&&!runningWarm&&!native.IsInstalling;
    private Button LoginButton(AccountRow row){
        var b=Small("重新登录",()=>_ = LoginAgain(row),Full(row.Profile));
        b.IsEnabled=CanLogin;
        if(NeedsLogin(row))b.Foreground=B("Warning");
        AutomationProperties.SetAutomationId(b,"Relogin-"+row.Profile.Id);
        return b;
    }
    private void LoginBanner(StackPanel body){
        if(loginMessage==null)return;
        var line=Text(loginMessage,12);line.TextWrapping=TextWrapping.Wrap;
        var b=Button(relogin==null?"×":"取消",()=>{
            if(relogin!=null)relogin.Cancel();else loginMessage=null;
            Render(true);
        });
        b.IsEnabled=!savingLogin;
        var bar=Pair(line,b);bar.Margin=new Thickness(14,8,14,8);
        body.Children.Add(bar);
    }
    private void ClearLoginFailure(Profile profile){
            loginFailed.Remove(profile.Id);lastAttempt.Remove(profile.Id);directQuota.Remove(profile.Id);spare.Remove(profile.Id);spareFailed.Remove(profile.Id);planChecks.Remove(profile.Id);warmView.Remove(profile.Id);
            if(plans!=null && plans.Get(WarmKey(profile)) is {} rule && rule.Result=="登录过期，请重新登录"){
                rule.Result="已重新登录";try{plans.Save();}catch{}
            }
    }
    private async Task LoginAgain(AccountRow row){
        if(!CanLogin||row.Profile.IsAntigravity)return;
        if(string.IsNullOrWhiteSpace(row.Profile.Email)){loginMessage="无法核对邮箱，已保留原登录。";Render(true);return;}
        if(watch!=null)StopResume("重新登录已取消自动续答等待。");
        var profile=row.Profile;
        var active=State.IsActive(profile);
        var siblings=State.Accounts.Where(r=>!r.Profile.IsAntigravity&&r.Profile.Id!=profile.Id&&
            string.Equals(r.Profile.Email,profile.Email,StringComparison.OrdinalIgnoreCase)&&NeedsLogin(r)).ToArray();
        using var request=CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
        request.CancelAfter(TimeSpan.FromMinutes(10));
        var token=request.Token;
        var temp=Path.Combine(dataPath,"relogin-"+Guid.NewGuid().ToString("N"));
        var stage=Path.Combine(temp,"store");
        relogin=request;loginMessage="请在浏览器登录并选择 "+Full(profile);
        Render(true);
        try{
            var home=Environment.GetEnvironmentVariable("CODEX_HOME")??Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".codex");
            var targetLogin=await Task.Run(()=>new ReloginTarget(dataPath,home,profile,active),token);
            var scan=new WorkspaceDiscovery(dataPath,cliFile);
            foreach(var sibling in siblings)scan.PrepareRepair(home,sibling.Profile,State.IsActive(sibling.Profile));
            var runtime=await Task.Run(()=>HostRuntime.Resolve(Assembly.GetExecutingAssembly()),token);
            SecureFiles.CreatePrivateDirectory(temp);
            var isolated=Path.Combine(temp,"home");
            SecureFiles.CreatePrivateDirectory(isolated);
            await using(var auth=new CoreClient(runtime,stage,isolated,Path.Combine(temp,"ag"))){
                await auth.InitializeAsync().WaitAsync(token);
                if(auth.State.Accounts.Length!=0)throw new InvalidDataException();
                await auth.CommandAsync("add",provider:"codex").WaitAsync(token);
                try{
                    while(auth.State.Accounts.Length==0){
                        token.ThrowIfCancellationRequested();
                        if(!string.IsNullOrEmpty(auth.State.Error))throw new InvalidDataException();
                        await Task.Delay(200,token);
                    }
                }catch(OperationCanceledException){
                    try{await auth.CommandAsync("cancelAdd").WaitAsync(TimeSpan.FromSeconds(2));}catch{}
                    throw;
                }
            }
            var bytes=await Task.Run(()=>targetLogin.Validate(stage),token);
            while(finding||spareBusy||State.IsMutating)await Task.Delay(200,token);
            token.ThrowIfCancellationRequested();
            if(State.IsActive(profile)!=active||State.IsAddingAccount||runningWarm)throw new IOException();
            savingLogin=true;loginMessage="身份已核对，正在更新登录…";Render(true);
            await ((App)Application.Current).ReplaceLogin(runtime,dataPath,targetLogin,bytes,token);
            ClearLoginFailure(profile);
            loginMessage="已重新登录 "+Full(profile)+(active?"。若 Codex 仍提示过期，请重启 Codex。":"");
            if(siblings.Length>0){
                savingLogin=false;
                loginMessage="已重新登录，正在恢复同账号的其他工作区…";Render(true);
                try{
                    if(!File.Exists(cliFile)){
                        var desktop=await DesktopController.DiscoverAsync(token);
                        cliFile=Path.Combine(Path.GetDirectoryName(desktop.Executable)!,"resources","codex.exe");
                    }
                    await scan.Scan(false,stop:token,onlySource:profile.Id,cliOverride:cliFile);
                    token.ThrowIfCancellationRequested();
                    if(scan.HasChanges){
                        savingLogin=true;Render(true);
                        await ((App)Application.Current).InstallSpaces(scan,dataPath,token);
                        spaceNames=scan.Names;
                    }
                }catch{ /* The selected login has already committed. Report partial recovery below. */ }
                foreach(var sibling in siblings.Where(r=>scan.Repaired.Contains(r.Profile.Id)))ClearLoginFailure(sibling.Profile);
                int remaining=siblings.Length-scan.Repaired.Count;
                loginMessage=$"已重新登录，另恢复 {scan.Repaired.Count} 个工作区。"+
                    (remaining>0?$"还有 {remaining} 个未恢复，请同步工作区或单独授权。":"")+
                    (active||siblings.Any(r=>State.IsActive(r.Profile)&&scan.Repaired.Contains(r.Profile.Id))?"若 Codex 仍提示过期，请重启 Codex。":"");
            }
        }catch(OperationCanceledException){loginMessage="登录已取消或超时。";}
        catch(InvalidOperationException ex) when(ex.Message.StartsWith("邮箱或工作区",StringComparison.Ordinal)){loginMessage=ex.Message;}
        catch{loginMessage=savingLogin?"登录更新未能确认，请刷新后检查。":"未完成登录，原记录未改动。请确认登录的邮箱及工作区后重试。";}
        finally{
            try{SecureFiles.DeleteOwnedDirectory(dataPath,temp);}catch{loginMessage+=" 临时文件清理失败。";}
            relogin=null;savingLogin=false;
            if(!stopping){Render(true);if(!token.IsCancellationRequested)RefreshUsage();}
        }
    }
}

