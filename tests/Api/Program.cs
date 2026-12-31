using System.IO;
using System.Text.Json;
using System.Text;
using System.Net;
using System.Net.Sockets;
using CodexAccountSwitcher;

if(args.Length==2&&args[0]=="--provider-key"){Console.Write("dummy-fixture");return;}
void Check(bool ok,string name){if(!ok)throw new Exception(name);Console.WriteLine("PASS "+name);}
const string origin="https://example.invalid";
Check(ApiProfile.Normalize(origin)==origin+"/v1","default root URL");
Check(ApiProfile.Normalize(origin+"/")==origin+"/v1","root slash");
Check(ApiProfile.Normalize(origin,false)==origin,"unversioned root");
Check(ApiProfile.Normalize(origin+"/v1/")==origin+"/v1","no duplicate v1");
Check(ApiProfile.Normalize(origin+"/custom")==origin+"/custom","custom prefix");
Check(ApiProfile.Normalize("http://127.0.0.1:9010")=="http://127.0.0.1:9010/v1","loopback port");
Check(ApiProfile.Normalize(origin+"/v1/models")==origin+"/v1","strip models suffix");
Check(ApiProfile.Normalize(origin+"/prefix/v1/responses/")==origin+"/prefix/v1","strip responses suffix");
Check(ApiProfile.Normalize(origin+"/custom/models")==origin+"/custom/models","keep custom API path");
var root=Directory.CreateTempSubdirectory("plus-api-").FullName;
var cfg=Path.Combine(root,"config.toml");
var store=new ApiStore(Path.Combine(root,"profiles"),root);
const string original="model = \"original\" # keep\r\nmodel_provider = \"openai\"\r\nmodel_reasoning_effort = \"low\"\r\n[features]\r\n";
File.WriteAllText(cfg,original,Encoding.UTF8);
var baseline=File.ReadAllBytes(cfg);
using var socket=new TcpListener(IPAddress.Loopback,0);
socket.Start();
var port=((IPEndPoint)socket.LocalEndpoint).Port;
socket.Stop();
using var server=new HttpListener();
server.Prefixes.Add($"http://127.0.0.1:{port}/");
server.Start();
var item=new ApiProfile(Guid.NewGuid(),"模拟服务",$"http://127.0.0.1:{port}/v1","demo","/balance","data.0.left","").WithKey("dummy-fixture");
var second=(item with{Id=Guid.NewGuid(),Name="Other",Model="second"}).WithKey("dummy-second");
store.Save([item,second]);
Check(store.Profiles().Single(x=>x.Id==item.Id).Key()=="dummy-fixture"&&!File.ReadAllText(Path.Combine(root,"profiles","apis.json")).Contains("dummy-fixture"),"encrypted storage");
var exe=Environment.ProcessPath!;
store.Apply(item,exe);
Check(store.Active()==item.Id&&!File.ReadAllText(cfg).Contains("dummy-fixture"),"key absent in config");
Check(!File.ReadAllText(cfg).Contains("model_reasoning_effort"),"default avoids original effort");
store.Apply(second with{Effort="high"},exe);
Check(File.ReadAllText(cfg).Contains("model_reasoning_effort = \"high\""),"explicit effort");
Check(store.Active()==second.Id,"switch");
store.Apply(null,exe);
Check(baseline.SequenceEqual(File.ReadAllBytes(cfg)),"restore exact bytes");
store.Apply(item,exe);
File.AppendAllText(cfg,"\n[extra]\nflag=true\n");
store.Apply(null,exe);
Check(File.ReadAllText(cfg)==original+"\n[extra]\nflag=true\n","preserve edits");
File.WriteAllBytes(cfg,baseline);
store.Apply(item,exe);
var managed=File.ReadAllText(cfg);
File.WriteAllText(cfg,managed.Replace("model = \"demo\"","model = \"changed\"")
    .Replace("model_provider = \"switcher_plus\"","model_provider = \"openai\""));
Check(store.Active()==null&&store.ManagedId()==item.Id,"detached provider recognized");
var remaining=store.Remove(item,item.Id);
var cleaned=File.ReadAllText(cfg);
Check(remaining.SequenceEqual(new[]{second})&&store.ManagedId()==null&&
    cleaned.Contains("model = \"changed\"")&&!cleaned.Contains("original")&&
    cleaned.Split("model_provider =").Length==2&&!cleaned.Contains("switcher_plus"),"remove detached and preserve current settings");
store.Apply(null,exe);
Check(File.ReadAllText(cfg)==cleaned,"repeat restore harmless");
store.Save([item,second]);
File.WriteAllBytes(cfg,baseline);
store.Apply(item,exe);
try{store.Remove(item,null);throw new Exception("stale");}catch(InvalidOperationException){}
Check(store.Profiles().Count==2&&store.Active()==item.Id,"reject stale deletion");
store.Remove(second,item.Id);
Check(store.Active()==item.Id&&store.Profiles().Single()==item,"remove inactive only");
File.WriteAllText(cfg,managed.Replace("model = \"demo\"","model = \"changed\""),Encoding.UTF8);
store.Remove(item,item.Id);
Check(store.Active()==null&&store.Profiles().Count==0&&File.ReadAllBytes(cfg).SequenceEqual(baseline),"restore edited model and remove active");
store.Save([item,second]);
File.WriteAllText(cfg,managed.Replace("# End provider","broken"));
try{store.Remove(item,item.Id);throw new Exception("broken");}catch(IOException){}
Check(store.Profiles().Count==2&&File.ReadAllText(cfg).Contains("broken"),"keep credentials if restore fails");
File.WriteAllBytes(cfg,baseline);
foreach(string path in new[]{"https://example.invalid/","//example.invalid/balance"}){
    try{item.Endpoint(path);throw new Exception("origin");}catch(ArgumentException){}
}
Check(true,"reject offsite balance");
async Task Serve(string route,string body){
    var context=await server.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(30));
    Console.WriteLine("route="+context.Request.Url!.AbsolutePath+" auth="+(context.Request.Headers["Authorization"]=="Bearer dummy-fixture"));
    Check(context.Request.Url!.AbsolutePath==route&&context.Request.Headers["Authorization"]=="Bearer dummy-fixture",route);
    if(route.EndsWith("/responses")){
        using var request=await JsonDocument.ParseAsync(context.Request.InputStream);
        var r=request.RootElement;
        Check(r.GetProperty("model").GetString()=="demo"&&r.GetProperty("reasoning").GetProperty("effort").GetString()=="high","test payload");
    }
    var bytes=Encoding.UTF8.GetBytes(body);
    context.Response.ContentType="application/json";
    context.Response.Close(bytes,false);
}
var models=Serve("/v1/models","{\"data\":[{\"id\":\"demo\"}]}");
Check((await item.Models()).Single()=="demo","models");await models;
var balance=Serve("/balance","{\"data\":[{\"left\":42.5}]}");
Check(await item.Balance()=="42.5","balance");await balance;
var test=Serve("/v1/responses","""{"output":[],"model":"mapped","reasoning":{"effort":"low"}}""");
var report=await (item with{Effort="high"}).Test();await test;
Check(report.Contains("mapped")&&report.Contains("low")&&report.Contains("与请求不同"),"report provider mismatch");
if(args.Contains("--mock")){
    File.WriteAllBytes(cfg,baseline);
    var fixture=new ApiStore(ApiStore.FolderFor(root),root);
    item=item with{Effort="high"};
    fixture.Save([item]);
    fixture.Apply(item,Path.GetFullPath("dist/Codex-Account-Switcher-windows-x64.exe"));
    Console.WriteLine(root);
    for(int i=0;i<8;i++){
        var c=await server.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(30));
        bool auth=c.Request.Headers["Authorization"]=="Bearer dummy-fixture";
        Console.WriteLine("route="+c.Request.Url!.AbsolutePath+" auth="+auth);
        if(c.Request.Url.AbsolutePath=="/v1/responses"){
            using var request=await System.Text.Json.JsonDocument.ParseAsync(c.Request.InputStream);
            var body=request.RootElement;
            var effort=body.TryGetProperty("reasoning",out var reasoning)&&reasoning.TryGetProperty("effort",out var e)?e.GetString():"<absent>";
            Console.WriteLine($"model={body.GetProperty("model")} effort={effort}");
            c.Response.ContentType="text/event-stream";
            var events=new[]{
                """{"type":"response.created","response":{"id":"resp_demo","status":"in_progress","output":[]}}""",
                """{"type":"response.output_item.added","output_index":0,"item":{"type":"message","role":"assistant","id":"msg_demo","content":[]}}""",
                """{"type":"response.output_text.delta","item_id":"msg_demo","output_index":0,"content_index":0,"delta":"FIXTURE_OK"}""",
                """{"type":"response.output_item.done","output_index":0,"item":{"type":"message","role":"assistant","id":"msg_demo","content":[{"type":"output_text","text":"FIXTURE_OK"}]}}""",
                """{"type":"response.completed","response":{"id":"resp_demo","status":"completed","output":[]}}"""
            };
            c.Response.Close(Encoding.UTF8.GetBytes(string.Concat(events.Select(x=>"data: "+x+"\n\n"))),false);
        }else{c.Response.StatusCode=404;c.Response.Close();}
        if(c.Request.Url.AbsolutePath=="/v1/responses"){Check(auth,"CLI authorization");fixture.Save([]);return;}
    }
    throw new Exception("Missing Responses request");
}
CodexAccountSwitcher.Core.SecureFiles.DeleteOwnedDirectory(Path.GetTempPath(),root);
