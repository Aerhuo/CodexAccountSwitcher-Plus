#nullable disable
using System;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Collections.Generic;
using System.Text.Json;
using System.Text;
using System.Threading;
using CodexAccountSwitcher.Core;
using System.Windows.Forms;
using System.Drawing;
using System.Windows.Interop;

using System.Threading.Tasks;
using Map=System.Collections.Generic.Dictionary<string,object>;

namespace CodexAccountSwitcher;
public class WarmRule {
 public int Mode;
 public string Hours="08:00-24:00";
 public string Days="1234567";
 public long LockUntil,Next,Five,Week,Last;
 public string Result="尚未检查";
 public List<string> History=new List<string>();
 static int Minute(string s,bool end){
  if(end&&s=="24:00")return 1440;
  DateTime t;if(!DateTime.TryParseExact(s,"HH:mm",System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.None,out t))throw new FormatException();
  return t.Hour*60+t.Minute;
 }
 public bool Open(DateTime dt){
  if(Mode<1||Mode>3)return false;
  if(Mode==1)return true;
  var spans=Hours.Replace('，',',').Split(',');
  if(Mode==2&&spans.Length!=1)throw new FormatException();
  if(Mode==3&&String.IsNullOrEmpty(Days))throw new FormatException();
  bool hit=false;
  foreach(var span in spans){
   var pair=span.Split('-');if(pair.Length!=2)throw new FormatException();
   int a=Minute(pair[0].Trim(),false),b=Minute(pair[1].Trim(),true),m=dt.Hour*60+dt.Minute;
   if(a==b)throw new FormatException();
   bool overnight=a>b;
   int day=((int)dt.DayOfWeek+6)%7+1;
   if(overnight&&m<b)day=day==1?7:day-1;
   if((Mode==2||Days.Contains(day.ToString()))&&(overnight?(m>=a||m<b):(m>=a&&m<b)))hit=true;
  }
  return hit;
 }
 public void Note(string msg){
  Result=msg;History.Insert(0,DateTime.Now.ToString("MM-dd HH:mm")+"   "+msg);
  if(History.Count>60)History.RemoveRange(60,History.Count-60);
 }
 public static string When(long n){return n<=0?"—":DateTimeOffset.FromUnixTimeSeconds(n).LocalDateTime.ToString("MM-dd HH:mm");}
}
class WarmJob {
 public WarmRule R;
 public Action Save;
 public bool Manual;
 public static long Now {get{return DateTimeOffset.UtcNow.ToUnixTimeSeconds();}}
 public static bool Decide(WarmRule r,Map response,long now){
  var bucket=response["rateLimits"] as Map;
  double five=-1,week=-1;long f=0,w=0;
  foreach(var slot in new[]{"primary","secondary"}){
   object value;if(!bucket.TryGetValue(slot,out value)||value==null)continue;
   var v=(Map)value;if(v["usedPercent"]==null)throw new FormatException();
   double used=Convert.ToDouble(v["usedPercent"]);
   if(!(used>=0&&used<=100))throw new FormatException();
   long at=v.ContainsKey("resetsAt")?Convert.ToInt64(v["resetsAt"]):0;
   if(at<0||at>253402300799L)throw new FormatException();
   int mins=Convert.ToInt32(v["windowDurationMins"]);
   if(mins==300){five=used;f=at;}
   if(mins==10080){week=used;w=at;}
  }
  long oldWeek=r.Week;r.Five=f;r.Week=w;
  r.Next=now+900;
  if(five<0){r.Note("未返回 5 小时窗口，跳过");return false;}
  if(five>=100||week>=100){
   long reset=Math.Max(five>=100?f:0,week>=100?w:0);
   if(reset>now)r.Next=reset+12;
   r.Note("额度已用完，等待重置");return false;
  }
  bool weeklyDue=week==0&&oldWeek>0&&oldWeek<=now&&(w==0||w>=now+604680)&&r.Last<oldWeek;
  if(r.LockUntil>now && !weeklyDue){r.Next=w>now?Math.Min(w+12,r.LockUntil):r.LockUntil;r.Note("本轮已尝试，防止重复");return false;}

  if((five>0||(f>now&&f<now+17880))&&!weeklyDue){
   if(f>now)r.Next=f+12;
   if(w>now&&w+12<r.Next)r.Next=w+12;
   r.Note("窗口已启动，跳过");return false;
  }
  return true;
 }
 public async Task<Map> Execute(Process p,Map before,string dir){
  if(!Decide(R,before,Now)){Save();return before;}
  if(!Manual&&!R.Open(DateTime.Now)){R.Note("已离开计划时段");Save();return before;}
  var start=await QuotaReader.Call(p,10,"thread/start",new{cwd=dir,ephemeral=true,sandbox="read-only",approvalPolicy="never",developerInstructions="Reply only OK. Do not use tools or read any files."});
  var tid=(string)((Map)start["thread"])["id"];
  if(String.IsNullOrEmpty(tid))throw new Exception();
  if(!Manual&&!R.Open(DateTime.Now))return before;
  R.Last=Now;R.Next=R.LockUntil=Now+18015;R.Note("已登记请求，等待响应");Save();
  var started=await QuotaReader.Call(p,11,"turn/start",new{threadId=tid,input=new[]{new{type="text",text="Reply only OK.",text_elements=new object[0]}}});
  string id=(string)((Map)started["turn"])["id"];
  await Finish(p,tid,id);
  R.Note("请求完成，正在复查额度");Save();
  await Task.Delay(1800);
  var after=await QuotaReader.Call(p,12,"account/rateLimits/read",new{});
  var test=new WarmRule();Decide(test,after,Now);
  R.Five=test.Five;R.Week=test.Week;
  if(R.Five>Now+120&&R.Five<=Now+18100)R.Next=R.LockUntil=R.Five+15;
  if(R.Week>Now&&R.Week+15<R.Next)R.Next=R.Week+15;
  R.Note(R.Five>Now?"请求完成 · 5 小时重置 "+WarmRule.When(R.Five):"请求完成 · 重置时间待确认");
  Save();return after;
 }
 static async Task Finish(Process p,string tid,string id){
  var json=new Wire();var end=DateTime.UtcNow.AddSeconds(80);
  while(DateTime.UtcNow<end){
   var read=Task.Run(async()=>await p.StandardOutput.ReadLineAsync());
   if(await Task.WhenAny(read,Task.Delay(Math.Max(1,(int)(end-DateTime.UtcNow).TotalMilliseconds)))!=read)break;
   string line=await read;if(line==null)break;
   var m=json.Deserialize<Map>(line);
   if(m.ContainsKey("id")&&m.ContainsKey("method"))throw new Exception();
   if(!m.ContainsKey("method")||Convert.ToString(m["method"])!="turn/completed")continue;
   var data=(Map)m["params"];var turn=(Map)data["turn"];
   if((string)data["threadId"]!=tid||(string)turn["id"]!=id)continue;
   if((string)turn["status"]=="completed")return;
   break;
  }
  throw new Exception("未确认请求完成");
 }
}
class PlanStore {
 public Dictionary<string,WarmRule> Items=new Dictionary<string,WarmRule>();
 readonly string path;
 public PlanStore(string dir){
  path=Path.Combine(dir,"warm-v1.json");
  if(File.Exists(path))Items=new Wire().Deserialize<Dictionary<string,WarmRule>>(File.ReadAllText(path));
 }
 public WarmRule Get(string key){if(!Items.ContainsKey(key))Items[key]=new WarmRule();return Items[key];}
 public void Save(){
  SecureFiles.AtomicWrite(path,JsonSerializer.SerializeToUtf8Bytes(Items,Wire.Opts));
 }
}

class Wire {
 public static readonly JsonSerializerOptions Opts=new(){IncludeFields=true};
 public string Serialize(object v)=>JsonSerializer.Serialize(v,Opts);
 static object Val(JsonElement e)=>e.ValueKind switch{
  JsonValueKind.Object=>e.EnumerateObject().ToDictionary(x=>x.Name,x=>Val(x.Value)),
  JsonValueKind.String=>e.GetString(),JsonValueKind.Number=>e.GetDouble(),
  JsonValueKind.True=>true,JsonValueKind.False=>false,_=>null};
 public T Deserialize<T>(string s)=>typeof(T)==typeof(Map)?(T)Val(JsonSerializer.Deserialize<JsonElement>(s)):JsonSerializer.Deserialize<T>(s,Opts);
}
class QuotaReader {
 public static async Task<Dictionary<string,object>> Call(Process p,int id,string method,object parameters) {
  var json=new Wire();await Task.Run(()=>{p.StandardInput.WriteLine(json.Serialize(new {id=id,method=method,@params=parameters}));p.StandardInput.Flush();}).WaitAsync(TimeSpan.FromSeconds(10));
  var deadline=DateTime.UtcNow.AddSeconds(20);
  while(DateTime.UtcNow<deadline) {
   Task<string> read=Task.Run(async()=>await p.StandardOutput.ReadLineAsync());
   if(await Task.WhenAny(read,Task.Delay(Math.Max(1,(int)(deadline-DateTime.UtcNow).TotalMilliseconds)))!=read)break;
   string line=await read;if(line==null)throw new Exception("额度服务已退出");
   Dictionary<string,object> msg;try{msg=json.Deserialize<Dictionary<string,object>>(line);}catch{throw new Exception("额度返回解析失败，请更新程序后重试。");}object key;
   if(msg.TryGetValue("method",out key)&&Convert.ToString(key)=="account/chatgptAuthTokens/refresh")throw new Exception("登录凭据已过期，请重新登录该账号");
   if(msg.ContainsKey("method")&&msg.ContainsKey("id"))throw new Exception();if(!msg.TryGetValue("id",out key)||Convert.ToString(key)!=id.ToString())continue;
   if(msg.ContainsKey("error"))throw new Exception("暂时无法读取，请稍后重试或重新登录");
   return (Dictionary<string,object>)msg["result"];
  }
  throw new Exception("读取超时，请稍后刷新");
 }

 public static async Task Probe(string cli,string root,Profile profile,WarmJob job,Action<Map> quota=null,CancellationToken stop=default){
  stop.ThrowIfCancellationRequested();
  string path=Path.Combine(root,"accounts",profile.Id.ToString("D").ToUpperInvariant(),"auth.json");
  SecureFiles.RejectLinks(path);
  var wire=new Wire();
  var tokens=(Map)wire.Deserialize<Map>(File.ReadAllText(path))["tokens"];
  string access=(string)tokens["access_token"],id=(string)tokens["account_id"];
  if(string.IsNullOrWhiteSpace(access)||string.IsNullOrWhiteSpace(id))throw new Exception();
  var temp=Path.Combine(root,"warm-"+Guid.NewGuid().ToString("N"));
  SecureFiles.CreatePrivateDirectory(temp);
  try{
   var home=Environment.GetEnvironmentVariable("CODEX_HOME")??Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".codex");
   var conf=Path.Combine(home,"config.toml");
   string config="cli_auth_credentials_store = \"ephemeral\"\n";
   if(File.Exists(conf))foreach(var l in File.ReadLines(conf))if(System.Text.RegularExpressions.Regex.IsMatch(l,@"^\s*forced_(login_method|chatgpt_workspace_id)\s*="))config+=l+"\n";
   File.WriteAllText(Path.Combine(temp,"config.toml"),config);
   var psi=new ProcessStartInfo(cli,"app-server --listen stdio://"){UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,StandardInputEncoding=new UTF8Encoding(false),StandardOutputEncoding=Encoding.UTF8,WorkingDirectory=temp};
   psi.Environment["CODEX_HOME"]=temp;foreach(var key in new[]{"OPENAI_API_KEY","CODEX_ACCESS_TOKEN","OPENAI_BASE_URL","CODEX_API_KEY"})psi.Environment.Remove(key);
   using var p=Process.Start(psi);p.ErrorDataReceived+=(s,e)=>{};p.BeginErrorReadLine();
   using var cancel=stop.Register(()=>{_ = Task.Run(()=>{try{if(!p.HasExited)p.Kill(true);}catch{}});});
   try{
    await Call(p,1,"initialize",new{clientInfo=new{name="codex_account_switcher",version="0.2.7"},capabilities=new{experimentalApi=true}});
    p.StandardInput.WriteLine("{\"method\":\"initialized\",\"params\":{}}");
    await Call(p,2,"account/login/start",new{type="chatgptAuthTokens",accessToken=access,chatgptAccountId=id});
    var read=await Call(p,3,"account/read",new{refreshToken=false});
    var account=(Map)read["account"];
    if(!read.TryGetValue("workspaceRouting",out var route)||route is not Map routing||!routing.TryGetValue("chatgptAccountId",out var routed)||!string.Equals(id,routed as string,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException();
    if(string.IsNullOrWhiteSpace(profile.Email)||!string.Equals((string)account["email"],profile.Email,StringComparison.OrdinalIgnoreCase))throw new Exception();
    var report=await Call(p,4,"account/rateLimits/read",new{});
    if(report.TryGetValue("accountId",out var subject)&&subject is string key&&key.Length>0&&!string.Equals(key,id,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException();
    if(account.TryGetValue("planType",out var kind))report["verifiedAccountPlan"]=kind;
    stop.ThrowIfCancellationRequested();if(job!=null)await job.Execute(p,report,temp);else quota?.Invoke(report);
   }finally{try{await Task.Run(()=>{p.StandardInput.Close();if(!p.WaitForExit(750))p.Kill(true);}).WaitAsync(TimeSpan.FromSeconds(3));}catch{}}
  }finally{try{SecureFiles.DeleteOwnedDirectory(root,temp);}catch{}}
 }
}
partial class MainWindow {
 private readonly System.Windows.Threading.DispatcherTimer warmTimer=new(){Interval=TimeSpan.FromSeconds(30)};
 private PlanStore plans;
 private bool editingWarm,runningWarm;
 private CancellationTokenSource warmStop;
 private readonly CancellationTokenSource shutdown=new();
 private bool stopping;
 internal bool NeedsSafeExit=>savingLogin||installingSpaces||client.State.IsMutating;
 internal bool Preparing=>runningWarm;
 internal void StopWarm(){
    if(!runningWarm||warmStop==null)return;
    warmCaption="正在停止预热…";warmStop.Cancel();OnExternalChanged();
 }
 internal async Task StopBackground(){
    stopping=true;resumeTimer.Stop();warmTimer.Stop();spaceTimer.Stop();shutdown.Cancel();StopWarm();
    for(int i=0;i<160&&(runningWarm||spareBusy||finding||relogin!=null);i++)await Task.Delay(50);
 }
 private string cliFile;
 private Profile[] Profiles()=>State.Accounts.Where(a=>!a.Profile.IsAntigravity).Select(a=>a.Profile).ToArray();
 private static string WarmKey(Profile a)=>a.Id.ToString("D");
 internal void InitWarm(){
  try{plans=new PlanStore(dataPath);LoadView();}catch{return;}
  warmTimer.Tick+=async(s,e)=>{
   if(stopping||finding||spareBusy||(IsVisible&&page!="accounts")||IsBusy||editingWarm||runningWarm||State.IsAddingAccount)return;
   try{
    var due=Profiles().Where(a=>!Hidden(a)).Where(a=>{var r=plans.Get(WarmKey(a));return r.Next<=WarmJob.Now&&r.Open(DateTime.Now);}).ToArray();
    if(due.Length>0)await WarmBatch(due,false);
   }catch{warmTimer.Stop();}
  };
  warmTimer.Start();
 }
 string warmCaption;
 readonly Dictionary<Guid,string> warmView=new();
 string WarmLine(Profile a,WarmRule r){
  string label=r.Mode switch{1=>"全天",2=>"工作时段",3=>"自定义",_=>"手动"};
  string msg=warmView.TryGetValue(a.Id,out var view)?view:r.Result;
  if(msg.Contains("本轮已尝试")&&r.Last>0){
   bool done=r.History.TakeWhile(h=>!h.Contains("已登记请求")).Any(h=>h.Contains("请求完成 ·")||h.Contains("请求完成，额度"));
   msg=done?"已预热 "+WarmRule.When(r.Last).Substring(6)+"，无需重复":"本轮已尝试，未重复发送";
  }
  if(msg.StartsWith("请求完成 ·"))msg="已预热 "+WarmRule.When(r.Last).Substring(6)+" · "+msg.Substring(6).Trim();
  if(msg=="窗口已启动，跳过")msg="已在计时，无需预热";
  if(msg=="额度已用完，等待重置")msg="额度已用完，等待重置";
  if(!runningWarm&&r.Next>0&&r.Next<=WarmJob.Now&&r.Mode==0)msg="上次检查已过期，可重新检查";
  return label+"  ·  "+msg;
 }
 void ApplyAll(bool on){
  if(IsBusy||plans==null)return;
  var list=Profiles().Where(a=>!on||!Hidden(a)).ToArray();
  if(System.Windows.MessageBox.Show(this,on?$"为 {list.Length} 个可见工作区开启全天自动预热？将覆盖现有时段，按需发送真实请求并消耗额度。":$"关闭全部 {list.Length} 个账号的自动预热？原有时段仍会保留。","自动预热",System.Windows.MessageBoxButton.OKCancel)!=System.Windows.MessageBoxResult.OK)return;
  var backup=list.Select(a=>plans.Get(WarmKey(a))).Select(r=>(r,r.Mode,r.Next)).ToArray();
  try{foreach(var item in backup){item.r.Mode=on?1:0;item.r.Next=0;}plans.Save();warmTimer.Start();warmCaption=on?"已全部开启，30 秒内检查":"自动预热已全部关闭";}
  catch{foreach(var item in backup){item.r.Mode=item.Mode;item.r.Next=item.Next;}warmCaption="设置未保存，请检查目录权限";}
  Render(true);
 }
 async Task WarmOne(Profile chosen){
  if(IsBusy||plans==null||State.IsAddingAccount)return;
  var account=Profiles().FirstOrDefault(p=>p.Id==chosen.Id);
  if(account==null){warmCaption="账号已变动，请重新选择";Render(true);return;}
  await WarmBatch(new[]{account},true);
 }
 async Task QuickWarm(){
  if(IsBusy||plans==null||State.IsAddingAccount){localError="正在处理账号，请稍后再试。";Render(true);return;}
  var batch=Profiles().Where(a=>!Hidden(a)).ToArray();
  if(batch.Length==0){warmCaption="请先添加 Codex 账号";localError=warmCaption;Render(true);return;}
  await WarmBatch(batch,true);
 }
 async Task WarmBatch(Profile[] entries,bool manual){
  if(runningWarm||stopping||apiPanel)return;
  if(ExternalApi){if(manual)System.Windows.MessageBox.Show("外部 API 模式已暂停官方预热。");return;}
  using var requestStop=CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
  warmStop=requestStop;runningWarm=true;
  int sent=0,skip=0,failed=0,number=0;
  bool storeFailed=false;
  foreach(var entry in entries)warmView[entry.Id]="排队中";
  try{
   foreach(var a in entries){
    await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);if(requestStop.IsCancellationRequested)break;
    number++;
    warmCaption=$"正在检查 {number}/{entries.Length}  ·  已预热 {sent}";
    warmView[a.Id]="检查中…";OnExternalChanged();
    var rule=plans.Get(WarmKey(a));
    if(client.State.IsMutating||!Profiles().Any(x=>x.Id==a.Id)){
     warmView[a.Id]="账号变动，本次跳过";skip++;continue;
    }
    if(!manual&&(!rule.Open(DateTime.Now)||rule.Next>WarmJob.Now)){warmView.Remove(a.Id);skip++;continue;}
    long previous=rule.Last;
    try{
     if(!File.Exists(cliFile)){
      var app=await DesktopController.DiscoverAsync();
      cliFile=Path.Combine(Path.GetDirectoryName(app.Executable),"resources","codex.exe");
     }
     if(!File.Exists(cliFile))throw new FileNotFoundException();
     using var deadline=CancellationTokenSource.CreateLinkedTokenSource(requestStop.Token);
     deadline.CancelAfter(TimeSpan.FromSeconds(95));
     await QuotaReader.Probe(cliFile,dataPath,a,new WarmJob{R=rule,Save=plans.Save,Manual=manual},null,deadline.Token);
     if(rule.Last!=previous)sent++;else skip++;
    }catch(Exception ex){
     if(requestStop.IsCancellationRequested){
      rule.Next=Math.Max(rule.LockUntil,WarmJob.Now+900);
      rule.Note(rule.Last==previous?"检查已停止":"已停止等待，本轮不重发");
     }else if(rule.Last!=previous){
      if(rule.Result.StartsWith("请求完成")){sent++;rule.Note("请求完成，额度复查失败");}
      else{failed++;rule.Note("未确认请求完成，本轮不重发");}
     }else{
      failed++;rule.Next=WarmJob.Now+1800;
      rule.Note(ex.Message.Contains("过期")?"登录过期，请重新登录":ex is FileNotFoundException?"缺少登录文件或 Codex 程序":ex.Message.Contains("超时")?"查询超时，请稍后再试":"检查失败，请刷新额度或重新登录");
     }
    }
    warmView.Remove(a.Id);
    try{plans.Save();}catch{warmTimer.Stop();storeFailed=true;break;}
   }
  }finally{
   warmStop=null;runningWarm=false;
   foreach(var a in entries)if(warmView.TryGetValue(a.Id,out var v)&&v=="排队中")warmView[a.Id]="未执行";
   warmCaption=requestStop.IsCancellationRequested?"已停止预热，未继续处理排队账号":storeFailed?"记录保存失败，自动预热已暂停":$"{DateTime.Now:HH:mm}  预热 {sent} · 跳过 {skip} · 异常 {failed}";
   if(!stopping){OnExternalChanged();if(!requestStop.IsCancellationRequested)RefreshUsage();}
  }
 }
 void OpenWarm(){
  if(plans==null){System.Windows.MessageBox.Show("无法加载预热计划。");return;}
  if(runningWarm||editingWarm||IsBusy||State.IsAddingAccount){System.Windows.MessageBox.Show("正在处理账号，请稍后再试。");return;}
  if(Profiles().Length==0){System.Windows.MessageBox.Show("请先添加 Codex 账号。");return;}
  editingWarm=true;try{PlanDialog();}finally{editingWarm=false;Render(preserveScroll:true);}
 }
 private bool Startup()=>native.LaunchAtLogin;
 private void Startup(bool on)=>native.LaunchAtLogin=on;
 private string Identity(Profile a)=>a.PreferredTitle+"  ·  "+SpaceTitle(a)+"  "+a.Id.ToString("N").Substring(0,6);
 class WarmOwner(IntPtr h):System.Windows.Forms.IWin32Window{public IntPtr Handle=>h;}
 void PlanDialog(){
  var Ink=Color.FromArgb(23,28,35);var White=Color.White;var Muted=Color.FromArgb(190,200,215);var Lime=Color.FromArgb(123,203,255);var Surface=Color.FromArgb(40,50,64);

  using(var f=new Form{Text="预热计划  ·  Codex Switch",Icon=System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath),Font=new Font("Microsoft YaHei UI",16,GraphicsUnit.Pixel),BackColor=Ink,ForeColor=White,AutoScaleMode=AutoScaleMode.None,StartPosition=FormStartPosition.CenterScreen,FormBorderStyle=FormBorderStyle.FixedDialog,MaximizeBox=false,MinimizeBox=false,ClientSize=new Size(790,592)}){
   Action<Control,int,int,int,int> put=(c,x,y,w,h)=>{c.SetBounds(x,y,w,h);f.Controls.Add(c);};
   Func<string,int,int,int,Label> label=(t,x,y,w)=>{var c=new Label{Text=t,ForeColor=Muted,TextAlign=ContentAlignment.MiddleLeft,AutoEllipsis=true};put(c,x,y,w,28);return c;};
   Func<string,int,int,int,bool,System.Windows.Forms.Button> btn=(t,x,y,w,primary)=>{var c=new System.Windows.Forms.Button{Text=t,FlatStyle=FlatStyle.Flat,BackColor=primary?Lime:Surface,ForeColor=primary?Ink:White};c.FlatAppearance.BorderSize=0;put(c,x,y,w,38);return c;};
   var title=label("单独设置",22,14,180);title.Font=new Font(f.Font,System.Drawing.FontStyle.Bold);title.ForeColor=Lime;
   var boot=new CheckBox{Text="登录 Windows 后在托盘运行",Checked=Startup()};put(boot,508,14,265,28);
   label("工作区",22,57,82);
   var who=new ComboBox{DropDownStyle=ComboBoxStyle.DropDownList,BackColor=Surface,ForeColor=White,FlatStyle=FlatStyle.Flat};
   put(who,110,56,654,34);
   var items=Profiles();
   string[] modes={"关闭","全天","工作时段","自定义"};
   Func<Profile,string> caption=a=>"["+modes[plans.Get(WarmKey(a)).Mode]+"]  "+Identity(a);
   foreach(var a in items)who.Items.Add(caption(a));
   label("模式",22,105,80);
   var radios=new RadioButton[4];
   for(int i=0;i<4;i++){radios[i]=new RadioButton{Text=modes[i],ForeColor=White};put(radios[i],110+155*i,104,145,30);}
   label("每周",22,146,80);
   var days=new CheckBox[7];for(int i=0;i<7;i++){days[i]=new CheckBox{Text="周"+"一二三四五六日"[i]};put(days[i],110+91*i,146,88,28);}
   label("本地时段",22,189,86);
   var hours=new TextBox{BackColor=Surface,ForeColor=White,BorderStyle=BorderStyle.FixedSingle};put(hours,110,188,654,32);
   var hint=label("",110,220,650);
   var reset=label("",22,262,745);reset.ForeColor=White;
   var summary=label("",22,292,745);summary.ForeColor=Lime;
   var history=new ListBox{BackColor=Surface,ForeColor=White,BorderStyle=BorderStyle.None,IntegralHeight=false};put(history,22,330,742,106);
   label("先检查额度，窗口已启动或额度耗尽时跳过。每次预热会发送一条真实请求，消耗少量额度。",22,449,752);
   label("保存并关闭此设置窗口后按本地时间运行。请保留托盘进程，休眠期间不会执行。",22,477,750);
   var one=btn("预热当前所选",22,530,145,false);
   label("全部预热可直接在首页执行",180,534,310);
   var exit=btn("关闭",523,530,92,false);
   var save=btn("保存计划",627,530,137,true);
   Func<int> modeId=()=>Array.FindIndex(radios,b=>b.Checked);
   Action enable=()=>{
    int m=modeId();hours.Enabled=m>=2;
    foreach(var d in days)d.Enabled=m==3;
    hint.Text=m==3?"可跨天，多个时段用逗号分隔，例如 08:00-12:00,14:00-22:00":m==2?"每天一个时段，例如 08:00-24:00 或 22:00-06:00":m==1?"每天全天检查，已启动的周期不会重复预热。":"不自动发送请求，仍可手动预热。";
   };
   foreach(var r in radios)r.CheckedChanged+=(s,e)=>enable();
   bool loading=false;int index=-1;
   Action load=()=>{
    loading=true;index=who.SelectedIndex;var a=items[index];var r=plans.Get(WarmKey(a));
    radios[r.Mode].Checked=true;hours.Text=r.Hours;
    for(int i=0;i<7;i++)days[i].Checked=r.Days.Contains((i+1).ToString());
    var live=State.Accounts.FirstOrDefault(x=>x.Profile.Id==a.Id)?.Usage;reset.Text="最近请求  "+WarmRule.When(r.Last)+"      5 小时重置  "+WarmRule.When(r.Five>WarmJob.Now?r.Five:live?.FiveHourResetsAt?.ToUnixTimeSeconds()??0)+"      周重置  "+WarmRule.When(r.Week>WarmJob.Now?r.Week:live?.ResetsAt?.ToUnixTimeSeconds()??0);
    summary.Text=r.Result+"    ·    "+(r.Mode==0?"自动预热已关闭":r.Next>WarmJob.Now?"最早复查 "+WarmRule.When(r.Next)+"（计划内）":"计划时段内检查");
    history.Items.Clear();history.Items.AddRange(r.History.ToArray());if(history.Items.Count==0)history.Items.Add("暂无预热记录。保存计划后，程序每 30 秒检查一次是否到期。");
    enable();loading=false;
   };
   Func<string> weekdays=()=>String.Concat(Enumerable.Range(0,7).Where(i=>days[i].Checked).Select(i=>(i+1).ToString()));
   Func<bool> dirty=()=>{if(index<0)return false;var r=plans.Get(WarmKey(items[index]));return modeId()!=r.Mode||hours.Text!=r.Hours||weekdays()!=r.Days||boot.Checked!=Startup();};
   Func<bool> discard=()=>!dirty()||MessageBox.Show(f,"放弃尚未保存的修改？","计划未保存",MessageBoxButtons.YesNo)==System.Windows.Forms.DialogResult.Yes;
   who.SelectedIndexChanged+=(s,e)=>{if(loading)return;if(!discard()){loading=true;who.SelectedIndex=index;loading=false;return;}boot.Checked=Startup();load();};
   who.SelectedIndex=Math.Max(0,Array.IndexOf(items,items.FirstOrDefault(x=>State.IsActive(x))));
   f.FormClosing+=(s,e)=>{if(!stopping&&(runningWarm||!discard()))e.Cancel=true;};
   exit.Click+=(s,e)=>{if(runningWarm)StopWarm();else f.Close();};
   save.Click+=(s,e)=>{
    var a=items[index];var r=plans.Get(WarmKey(a));var temp=new WarmRule{Mode=modeId(),Days=weekdays(),Hours=hours.Text.Trim()};
    try{temp.Open(DateTime.Now);}catch{MessageBox.Show(f,"请检查时段和星期。使用 HH:mm-HH:mm，起止不能相同，自定义至少选一天。");return;}
    if(temp.Mode!=0&&r.Mode!=temp.Mode&&MessageBox.Show(f,"为 "+Identity(a)+" 启用自动预热？每轮可能消耗一次真实请求。","确认计划",MessageBoxButtons.OKCancel)!=System.Windows.Forms.DialogResult.OK)return;
    int m=r.Mode;string h=r.Hours,d=r.Days;long n=r.Next;
    try{
     r.Mode=temp.Mode;r.Days=temp.Days;r.Hours=temp.Hours;r.Next=0;plans.Save();
    }catch{r.Mode=m;r.Days=d;r.Hours=h;r.Next=n;MessageBox.Show(f,"写入计划失败，原设置已保留。");return;}
    try{if(boot.Checked!=Startup())Startup(boot.Checked);}catch{MessageBox.Show(f,"计划已保存，无法修改开机启动项。");boot.Checked=Startup();}
    loading=true;who.Items[index]=caption(a);who.SelectedIndex=index;load();summary.Text="已保存  ·  "+summary.Text;warmTimer.Start();warmView.Remove(a.Id);warmCaption=null;
   };
   Func<bool,Task> go=async batch=>{
    if(dirty()){MessageBox.Show(f,"请先保存修改。");return;}
    if(client.State.IsMutating){MessageBox.Show(f,"请先处理上次切换的确认或恢复。");return;}
    if(MessageBox.Show(f,(batch?"检查全部 "+items.Length+" 个工作区（包括计划关闭的账号）":"检查 "+Identity(items[index]))+"？忽略时段，按需发送真实请求，已启动的窗口会跳过。","手动预热",MessageBoxButtons.OKCancel)!=System.Windows.Forms.DialogResult.OK)return;
    one.Enabled=save.Enabled=who.Enabled=false;exit.Text="停止";summary.Text="正在检查，请稍候…";
    try{await WarmBatch(batch?items:new[]{items[index]},true);}finally{one.Enabled=save.Enabled=who.Enabled=true;exit.Text="关闭";load();}
   };
   one.Click+=async(s,e)=>await go(false);
   f.ShowDialog(new WarmOwner(new WindowInteropHelper(this).Handle));
  }
 }
}






