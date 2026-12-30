using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Diagnostics;
using System.Threading;
using CodexAccountSwitcher.Core;

namespace CodexAccountSwitcher;

internal sealed record SpaceName(string Title, string Plan, bool Personal);
internal sealed record SpaceAddition(Guid Parent,string Email,string Account,string Source,JsonNode Login, SpaceName Name);
internal sealed class WorkspaceDiscovery(string root,string cli)
{
    internal readonly Dictionary<Guid,SpaceName> Names=new();
    internal readonly List<SpaceAddition> Additions=new();
    private readonly Dictionary<Guid,ReloginTarget> targets=new();
    private readonly List<(Guid Id,SpaceAddition Item)> repairs=new();
    internal readonly HashSet<Guid> Repaired=new();
    internal bool HasChanges=>Additions.Count>0||repairs.Count>0;
    internal void PrepareRepair(string home,Profile profile,bool active){
        try{targets[profile.Id]=new ReloginTarget(root,home,profile,active);}
        catch{Errors++;}
    }
    internal int Missing, Errors, Verified;
    internal readonly HashSet<string> Seen=new(StringComparer.OrdinalIgnoreCase);
    internal readonly HashSet<string> Known=new(StringComparer.OrdinalIgnoreCase);
    private string Registry=>Path.Combine(root,"accounts.json");
    private string NameFile=>Path.Combine(root,"workspace-names-v1.json");
    private string Home(Guid id)=>Path.Combine(root,"accounts",id.ToString("D").ToUpperInvariant());
    private static string Key(string email,string account)=>email.Trim().ToLowerInvariant()+"\n"+account;
    private static JsonNode Load(string file){
        SecureFiles.RejectLinks(file);
        if(new FileInfo(file).Length>4*1024*1024)throw new IOException();
        return JsonNode.Parse(File.ReadAllBytes(file))!;
    }
    internal static Dictionary<Guid,SpaceName> ReadNames(string directory){
        try{return Load(Path.Combine(directory,"workspace-names-v1.json")).Deserialize<Dictionary<Guid,SpaceName>>()??new();}
        catch{return new();}
    }
    private static bool Same(string? a,string? b)=>!string.IsNullOrWhiteSpace(a)&&string.Equals(a,b,StringComparison.OrdinalIgnoreCase);
    private static string Str(JsonNode? n,string key)=>n?[key]?.ToString()??"";
    private static Guid Id(JsonNode n)=>Guid.Parse(Str(n,"id"));
    private static bool Codex(JsonNode? n)=>n!=null&&Str(n,"provider") is "" or "codex"&&Str(n,"email").Length>0&&Str(n,"accountID").Length>0;
    private static void Require(bool ok){if(!ok)throw new InvalidDataException();}
    internal async Task Scan(bool manual,Action<int,int>? progress=null,bool verifyAll=false,CancellationToken stop=default,Guid? onlySource=null,string? cliOverride=null){
        if(!File.Exists(Registry))return;
        var rows=Load(Registry)["accounts"]!.AsArray().OfType<JsonNode>().Where(Codex).ToArray();
        foreach(var r in rows)Known.Add(Key(Str(r,"email"),Str(r,"accountID")));
        var cached=ReadNames(root);
        foreach(var r in rows)if(cached.TryGetValue(Id(r),out var info))Names[Id(r)]=info;
        var ignored=Path.Combine(root,"workspace-hidden-v1.json");
        if(!manual&&onlySource==null&&File.Exists(ignored))foreach(var k in Load(ignored).AsArray())Seen.Add(k!.ToString());
        using var gate=new SemaphoreSlim(SynchronizationContext.Current==null?1:2);
        var groups=rows.Where(r=>onlySource==null||Id(r)==onlySource).GroupBy(r=>Str(r,"email"),StringComparer.OrdinalIgnoreCase).ToArray();
        int count=0;
        await Task.WhenAll(groups.Select(async group=>{
            await gate.WaitAsync(stop);
            try{
                foreach(var r in group.OrderBy(x=>targets.ContainsKey(Id(x))).ThenBy(x=>Names.ContainsKey(Id(x)))){
                    try{stop.ThrowIfCancellationRequested();await Inspect(r,rows,verifyAll,stop,onlySource!=null,cliOverride??cli);return;}catch(OperationCanceledException) when(stop.IsCancellationRequested){throw;}catch{}
                }
                Errors++;
            }finally{gate.Release();progress?.Invoke(++count,groups.Length);}
        }));
    }
    private async Task Inspect(JsonNode source,JsonNode[] rows,bool verifyAll,CancellationToken token,bool repairOnly,string executable){
        var id=Id(source);var email=Str(source,"email");
        var original=Load(Path.Combine(Home(id),"auth.json"));
        var tokens=original["tokens"]!;
        Require(Same(Str(tokens,"account_id"),Str(source,"accountID"))&&Str(tokens,"access_token").Length>0);
        // The isolated CLI cannot rotate the saved sign-in's refresh token.
        var sourceRefresh=Str(tokens,"refresh_token");
        tokens["refresh_token"]="";
        var temp=Path.Combine(root,"space-"+Guid.NewGuid().ToString("N"));
        SecureFiles.CreatePrivateDirectory(temp);
        try{
            var conf=Path.Combine(Environment.GetEnvironmentVariable("CODEX_HOME")??Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".codex"),"config.toml");
            string config="cli_auth_credentials_store = \"file\"\n";
            if(File.Exists(conf))foreach(var l in File.ReadLines(conf))if(System.Text.RegularExpressions.Regex.IsMatch(l,@"^\s*forced_(login_method|chatgpt_workspace_id)\s*="))config+=l+"\n";
            File.WriteAllText(Path.Combine(temp,"config.toml"),config);
            string auth=Path.Combine(temp,"auth.json");
            SecureFiles.AtomicWrite(auth,JsonSerializer.SerializeToUtf8Bytes(original));
            var psi=new ProcessStartInfo(executable,"app-server --listen stdio://"){UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,StandardInputEncoding=new UTF8Encoding(false),StandardOutputEncoding=Encoding.UTF8,WorkingDirectory=temp};
            psi.Environment["CODEX_HOME"]=temp;
            foreach(var k in new[]{"OPENAI_API_KEY","CODEX_ACCESS_TOKEN","OPENAI_BASE_URL","CODEX_API_KEY"})psi.Environment.Remove(k);
            using var p=Process.Start(psi)!;p.ErrorDataReceived+=(s,e)=>{};p.BeginErrorReadLine();
            int seq=0;
            async Task<JsonNode> Call(string method,object param){
                int n=++seq;
                p.StandardInput.WriteLine(JsonSerializer.Serialize(new{id=n,method,@params=param}));
                using var stop=CancellationTokenSource.CreateLinkedTokenSource(token);stop.CancelAfter(TimeSpan.FromSeconds(40));
                while(true){
                    var line=await Task.Run(async()=>await p.StandardOutput.ReadLineAsync(stop.Token)).WaitAsync(stop.Token);
                    if(line==null)throw new IOException();
                    var m=JsonNode.Parse(line)!;
                    if(m["method"]!=null&&m["id"]!=null)throw new IOException();
                    if(m["id"]?.ToString()!=n.ToString())continue;
                    Require(m["error"]==null&&m["result"]!=null);
                    return m["result"]!;
                }
            }
            try{
                await Call("initialize",new{clientInfo=new{name="codex_account_switcher",version="0.2.7"},capabilities=new{experimentalApi=true}});
                p.StandardInput.WriteLine("{\"method\":\"initialized\",\"params\":{}}");
                var list=await Call("accountSession/list",new{refreshWorkspaceMetadata=true});
                var session=list["sessions"]!.AsArray().OfType<JsonNode>().Single(s=>s["isActive"]?.GetValue<bool>()==true&&Same(Str(s,"selectedWorkspaceAccountId"),Str(source,"accountID")));
                Require(Str(session,"email")==""||Same(Str(session,"email"),email));
                var selected=Str(session,"selectedWorkspaceAccountId");
                var spaces=session["workspaces"]!.AsArray().OfType<JsonNode>().OrderByDescending(w=>Same(Str(w,"accountId"),selected)).ToArray();
                Require(spaces.Length>0);
                foreach(var w in spaces){
                    token.ThrowIfCancellationRequested();var account=Str(w,"accountId");if(account.Length==0)continue;
                    var k=Key(email,account);if(!Seen.Add(k))continue;
                    var existing=rows.FirstOrDefault(r=>Same(Str(r,"email"),email)&&Same(Str(r,"accountID"),account));
                    bool repair=existing!=null&&Id(existing)!=id&&targets.ContainsKey(Id(existing));
                    if(repairOnly&&!repair)continue;
                    bool personal=Str(w,"kind")=="personal";
                    string title=personal?"个人空间":Str(w,"name").Trim();
                    if(title.Length==0)title="团队 "+account[..Math.Min(6,account.Length)];
                    string plan=existing!=null&&Names.TryGetValue(Id(existing),out var old)?old.Plan:"";
                    var name=new SpaceName(title,plan,personal);
                    if(existing!=null)Names[Id(existing)]=name;
                    if(w["isDeactivated"]?.GetValue<bool>()==true||w["canAccessWithSession"]?.GetValue<bool>()!=true){Missing++;continue;}
                    if(existing!=null&&!repair&&!verifyAll&&!Same(account,selected))continue;
                    try{
                        if(!Same(account,selected)){
                            var sw=await Call("accountSession/switch",new{accountId=account,sessionId=Str(session,"sessionId"),allowBrowserLogin=false});
                            Require(sw["sessions"]!=null);
                            selected=account;
                        }
                        var read=await Call("account/read",new{refreshToken=false});
                        Require(Same(Str(read["workspaceRouting"],"chatgptAccountId"),account)&&Same(Str(read["account"],"email"),email));
                        var snapshot=Load(auth);
                        Require(Same(Str(snapshot["tokens"],"account_id"),account)&&Str(snapshot["tokens"],"access_token").Length>0);
                        name=name with {Plan=Str(read["account"],"planType")};
                        if(existing!=null){
                            Names[Id(existing)]=name;
                            if(repair){
                                Require(sourceRefresh.Length>0);
                                snapshot["tokens"]!["refresh_token"]=sourceRefresh;
                                repairs.Add((Id(existing),new(id,email,account,Str(tokens,"access_token"),snapshot,name)));
                            }
                        }
                        else Additions.Add(new(id,email,account,Str(tokens,"access_token"),snapshot,name));
                        if(verifyAll){
                            var limits=(await Call("account/rateLimits/read",new{}))["rateLimits"];
                            if(limits?["primary"]?["usedPercent"]!=null)Verified++;
                        }
                    }catch(OperationCanceledException) when(token.IsCancellationRequested){throw;}
                    catch{Errors++;if(p.HasExited)break;}
                }
            }finally{try{p.StandardInput.Close();if(!await Task.Run(()=>p.WaitForExit(700)))p.Kill(true);}catch{}}
        }finally{try{SecureFiles.DeleteOwnedDirectory(root,temp);}catch{}}
    }
    internal int Commit(CancellationToken stop=default){
        var registry=Load(Registry);var rows=registry["accounts"]!.AsArray();
        var created=new List<string>();
        try{
            stop.ThrowIfCancellationRequested();
            foreach(var item in Additions){
                if(rows.OfType<JsonNode>().Any(r=>Codex(r)&&Same(Str(r,"email"),item.Email)&&Same(Str(r,"accountID"),item.Account)))continue;
                var source=rows.OfType<JsonNode>().FirstOrDefault(r=>Id(r)==item.Parent&&Same(Str(r,"email"),item.Email));
                if(source==null)continue;
                var current=Load(Path.Combine(Home(item.Parent),"auth.json"))["tokens"]!;
                if(Str(current,"access_token")!=item.Source||Str(current,"refresh_token").Length==0){Errors++;continue;}
                var copy=item.Login.DeepClone();
                Require(Same(Str(copy["tokens"],"account_id"),item.Account));
                copy["tokens"]!["refresh_token"]=Str(current,"refresh_token");
                var id=Guid.NewGuid();var folder=Home(id);
                Require(!Directory.Exists(folder));SecureFiles.CreatePrivateDirectory(folder);created.Add(folder);
                SecureFiles.AtomicWrite(Path.Combine(folder,"auth.json"),JsonSerializer.SerializeToUtf8Bytes(copy));
                rows.Add(new JsonObject{["id"]=id.ToString("D").ToUpperInvariant(),["provider"]="codex",["email"]=item.Email,["displayName"]=item.Email,["accountID"]=item.Account,["createdAt"]=DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ")});
                Names[id]=item.Name;
            }
            SaveNames();
            if(created.Count>0)SecureFiles.AtomicWrite(Registry,JsonSerializer.SerializeToUtf8Bytes(registry));
            foreach(var (id,item) in repairs){
                try{
                    var source=rows.OfType<JsonNode>().Single(r=>Id(r)==item.Parent&&Codex(r)&&Same(Str(r,"email"),item.Email));
                    var current=Load(Path.Combine(Home(item.Parent),"auth.json"))["tokens"]!;
                    Require(Same(Str(current,"account_id"),Str(source,"accountID"))&&
                        Str(current,"access_token")==item.Source&&Str(current,"refresh_token")==Str(item.Login["tokens"],"refresh_token"));
                    targets[id].Repair(item.Account,JsonSerializer.SerializeToUtf8Bytes(item.Login),stop);
                    Repaired.Add(id);
                }catch{Errors++;}
            }
            return created.Count;
        }catch{
            foreach(var path in created)try{SecureFiles.DeleteOwnedDirectory(Path.Combine(root,"accounts"),path);}catch{}
            throw;
        }
    }
    internal void SaveNames()=>SecureFiles.AtomicWrite(NameFile,JsonSerializer.SerializeToUtf8Bytes(Names));
}



