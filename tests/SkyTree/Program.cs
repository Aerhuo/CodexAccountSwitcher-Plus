using System.Diagnostics;
using CodexAccountSwitcher.Core;

string dir = AppContext.BaseDirectory;
string Exe(string name) => Path.Combine(dir,name+".exe");
string Marker(string role) => Path.Combine(dir,role+".pid");
Process Spawn(string file,string role) => Process.Start(new ProcessStartInfo(Exe(file),role)
    {UseShellExecute=false, CreateNoWindow=true})!;
if(args.Length>0){
    string role=args[0];
    File.WriteAllText(Marker(role),Environment.ProcessId.ToString());
    switch(role){
        case "root": Spawn("SkYDive","direct"); Spawn("AppWorker","worker"); break;
        case "worker": Spawn("SkYDive","nested"); Spawn("SkydiveOther","normal"); break;
        case "nested": Spawn("AppWorker","protected"); break;
    }
    Thread.Sleep(45000);
    return;
}
foreach(var role in new[]{"worker","normal","nested","direct","protected"}) File.Delete(Marker(role));
var root="FakeDesktop"+Guid.NewGuid().ToString("N")[..8];
foreach(var file in new[]{root,"SkYDive","AppWorker","SkydiveOther"})
    File.Copy(Environment.ProcessPath!,Exe(file),true);
var all=new Dictionary<string,Process>();
try{
    all["root"]=Spawn(root,"root");
    all["independent"]=Spawn("AppWorker","independent");
    foreach(var role in new[]{"worker","normal","nested","direct","protected"}){
        for(int i=0;i<150;i++){
            if(File.Exists(Marker(role)) && int.TryParse(File.ReadAllText(Marker(role)),out var pid)){
                var p=Process.GetProcessById(pid);
                if(Path.GetDirectoryName(p.MainModule!.FileName)!=Path.TrimEndingDirectorySeparator(dir))throw new Exception("Unexpected test path");
                all[role]=p;break;
            }
            await Task.Delay(50);
        }
        if(!all.ContainsKey(role))throw new Exception(role);
    }
    var c=new DesktopController(_=>Task.FromResult(new DesktopInstallation(Exe(root))));
    using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(8));
    await c.CloseAsync(timeout.Token);
    foreach(var (role,p) in all){
        if(p.HasExited!=(role is "root" or "worker" or "normal"))throw new Exception(role);
        Console.WriteLine($"PASS {role} exited={p.HasExited}");
    }
}finally{
    foreach(var p in all.Values){if(!p.HasExited)p.Kill();p.Dispose();}
}
