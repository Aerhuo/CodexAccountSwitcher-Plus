using System.Reflection;
using System.Windows.Automation;
using System.Windows.Threading;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using CodexAccountSwitcher;
using CodexAccountSwitcher.Core;
class Fixture:IAccountClient{
 public AccountSnapshot State {get;set;}=AccountSnapshot.Empty;
 public event Action? Changed {add{}remove{}}
 public event Action<string,string>? LowUsage {add{}remove{}}
 public Task SetAccountNoteAsync(Guid a,string b)=>throw new Exception();
 public Task SetLowUsageThresholdAsync(int? a)=>throw new Exception();
 public int calls; public Task CommandAsync(string cmd,Guid? a=null,bool? b=null,string? c=null,Guid? d=null,string? e=null){calls++;return Task.CompletedTask;}
 static IEnumerable<string> Text(DependencyObject root){
    if(root is TextBlock t)yield return t.Text;
    foreach(var node in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        foreach(var line in Text(node))yield return line;
 }
 static void Serve(){
  string id="";
  var root=Environment.GetEnvironmentVariable("REFRESH_TEST")!;
  while(Console.ReadLine() is {} line){
   var req=JsonDocument.Parse(line).RootElement;
   if(!req.TryGetProperty("id",out var n))continue;
   object res=new{};
   if(n.GetInt32()==2){
    id=req.GetProperty("params").GetProperty("chatgptAccountId").GetString()!;
    if(id is not ("A" or "B"))throw new Exception();
    File.AppendAllText(Path.Combine(root,id),"+");
   }
   if(n.GetInt32()==3)res=new{account=new{email="demo@example.invalid"},workspaceRouting=new{chatgptAccountId=id}};
   if(n.GetInt32()==4){
    if(File.Exists(Path.Combine(root,"fail")))return;
    if(File.Exists(Path.Combine(root,"low"))){
     var now=DateTimeOffset.UtcNow;
     res=new{accountId=id,rateLimits=new{},rateLimitsByLimitId=new{codex=new{primary=new{usedPercent=96,windowDurationMins=300,resetsAt=now.AddMinutes(-5).ToUnixTimeSeconds()},secondary=new{usedPercent=96,windowDurationMins=10080,resetsAt=now.AddDays(2).ToUnixTimeSeconds()}}}};
    }else res=new{accountId=id,rateLimits=new{primary=new{usedPercent=17,windowDurationMins=300,resetsAt=DateTimeOffset.Now.AddHours(4).ToUnixTimeSeconds()}}};
   }
   Console.WriteLine(JsonSerializer.Serialize(new{id=n,result=res}));
  }
 }
 static IEnumerable<Button> Buttons(DependencyObject root){
  if(root is Button b)yield return b;
  foreach(var node in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
   foreach(var child in Buttons(node))yield return child;
 }
 [STAThread] static void Main(string[] args){
  if(args.Length>0){Serve();return;}
  var app=new App(false);app.InitializeComponent();
  SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
  var root=Directory.CreateTempSubdirectory("refresh-test-").FullName;
  Environment.SetEnvironmentVariable("REFRESH_TEST",root);
  Environment.SetEnvironmentVariable("CODEX_HOME",root);
  AccountRow Row(string key){
    var p=new Profile(Guid.NewGuid(),key,"demo@example.invalid");
    var dir=Directory.CreateDirectory(Path.Combine(root,"accounts",p.Id.ToString("D").ToUpperInvariant()));
    File.WriteAllText(Path.Combine(dir.FullName,"auth.json"),JsonSerializer.Serialize(new{tokens=new{account_id=key,access_token="dummy"}}));
    return new AccountRow(p,"D",new Usage(80,DateTimeOffset.Now.AddMinutes(-1)),null);
  }
  var a=Row("A");var b=Row("B");
  var f=new Fixture{State=AccountSnapshot.Empty with{Accounts=[a,b],ActiveAccountID=a.Profile.Id}};
  var w=new MainWindow(f,dataPath:root);
  var flags=BindingFlags.Instance|BindingFlags.NonPublic;
  typeof(MainWindow).GetMethod("InitWarm",flags)!.Invoke(w,null);
  typeof(MainWindow).GetField("cliFile",flags)!.SetValue(w,Environment.ProcessPath);
  void Check(bool ok,string name){if(!ok)throw new Exception(name);Console.WriteLine("PASS "+name);}
  Button One()=>Buttons(w).First(x=>AutomationProperties.GetAutomationId(x)=="Refresh-"+a.Profile.Id);
  void Draw()=>w.Navigate("accounts");
  void Wait(){
   var frame=new DispatcherFrame();
   var start=DateTime.Now;
   var timer=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(60)};
   timer.Tick+=(_,_)=>{if(!(bool)typeof(MainWindow).GetProperty("spareBusy",flags)!.GetValue(w)!||(DateTime.Now-start).TotalSeconds>12)frame.Continue=false;};
   timer.Start();Dispatcher.PushFrame(frame);timer.Stop();Draw();
  }
  Draw();Check(Text(w).Contains("刷新全部")&&Text(One()).Contains("待刷新"),"all and stale buttons");
  One().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Draw();
  Check(!One().IsEnabled&&Text(One()).Contains("刷新中…"),"busy");
  Wait();Check(f.calls==0&&File.ReadAllText(Path.Combine(root,"A"))=="+"&&!File.Exists(Path.Combine(root,"B")),"target only");
  Check(Text(w).Any(x=>x.Contains("83%")),"fresh quota");
  var tip=One().ToolTip.ToString();Check(tip!.Contains("成功读取"),"timestamp");
  File.WriteAllText(Path.Combine(root,"fail"),"");
  One().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Wait();
  Check(Text(One()).Contains("刷新失败 · 重试")&&One().ToolTip.ToString()==tip&&Text(w).Any(x=>x.Contains("83%")),"failure preserves quota and timestamp");
  File.Delete(Path.Combine(root,"fail"));
  Buttons(w).First(x=>Text(x).Contains("刷新全部")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Wait();
  Check(File.Exists(Path.Combine(root,"B"))&&Text(One()).Contains("刷新"),"batch recovery");
  var alerts=new List<string>();
  Action<string,string> notice=(title,message)=>alerts.Add(message);
  typeof(MainWindow).GetField("QuotaAlert",flags)!.SetValue(w,notice);
  f.State=f.State with{Settings=new Preferences(LowUsageThreshold:5)};
  File.WriteAllText(Path.Combine(root,"low"),"");
  One().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Wait();
  Check(alerts.Count==1&&alerts[0].Contains("7 天剩余 4%")&&!alerts[0].Contains("5 小时"),"weekly alert despite expired primary");
  One().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Wait();
  Check(alerts.Count==1,"no duplicate");
  w.CloseForExit();app.Shutdown();SecureFiles.DeleteOwnedDirectory(Path.GetTempPath(),root);
 }
}
