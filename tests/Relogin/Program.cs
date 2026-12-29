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
 public Task CommandAsync(string cmd,Guid? a=null,bool? b=null,string? c=null,Guid? d=null,string? e=null)=>throw new Exception(cmd);
 static IEnumerable<string> Text(DependencyObject root){
    if(root is TextBlock t)yield return t.Text;
    foreach(var node in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        foreach(var line in Text(node))yield return line;
 }
 [STAThread] static void Main(){
  var root=Directory.CreateTempSubdirectory("relogin-fixture-").FullName;
  var stage=Directory.CreateDirectory(Path.Combine(root,"stage")).FullName;
  var home=Directory.CreateDirectory(Path.Combine(root,"live")).FullName;
  const string email="test@example.invalid";
  var profile=new Profile(Guid.NewGuid(),"demo",email,"saved-note");
  var tempId=Guid.NewGuid();
  string FileFor(string dir,Guid id)=>Path.Combine(Directory.CreateDirectory(Path.Combine(dir,"accounts",id.ToString("D").ToUpperInvariant())).FullName,"auth.json");
  void Registry(string dir,Guid id,string mail,string space,Guid? active=null)=>File.WriteAllText(Path.Combine(dir,"accounts.json"),JsonSerializer.Serialize(new{activeAccountID=active,accounts=new[]{new{id,email=mail,accountID=space,provider="codex",note="saved-note"}}}));
  string Login(string space,string value){
   var payload=JsonSerializer.Serialize(new Dictionary<string,object>{{"email",email},{"https://api.openai.com/auth",new{chatgpt_account_id=space}}});
   return JsonSerializer.Serialize(new{tokens=new{account_id=space,id_token="fixture."+Convert.ToBase64String(Encoding.UTF8.GetBytes(payload))+".invalid",access_token=value,refresh_token="dummy"}});
  }
  void Check(bool ok,string test){if(!ok)throw new Exception(test);Console.WriteLine("PASS "+test);}
  void Reject(Action f,string test){try{f();}catch{Check(true,test);return;}throw new Exception(test);}
  Registry(root,profile.Id,email,"A");
  var old=FileFor(root,profile.Id);var live=Path.Combine(home,"auth.json");
  File.WriteAllText(old,Login("A","expired"));File.WriteAllText(live,Login("B","other"));
  var target=new ReloginTarget(root,home,profile,false);
  Registry(stage,tempId,"wrong@example.invalid","A");
  File.WriteAllText(FileFor(stage,tempId),Login("A","fresh"));
  Reject(()=>target.Validate(stage),"wrong email");
  Registry(stage,tempId,email,"B");
  Reject(()=>target.Validate(stage),"wrong workspace");
  Registry(stage,tempId,email,"A");
  var bytes=target.Validate(stage);
  Reject(()=>target.Commit(bytes,new CancellationToken(true)),"cancel");
  Check(File.ReadAllText(old)==Login("A","expired"),"original preserved");
  File.WriteAllText(old,Login("A","concurrent"));
  Reject(()=>target.Commit(bytes,default),"concurrent change");
  new ReloginTarget(root,home,profile,false).Commit(bytes,default);
  Check(File.ReadAllText(old)==Login("A","fresh")&&File.ReadAllText(live)==Login("B","other"),"inactive replacement");
  Registry(root,profile.Id,email,"A",profile.Id);
  Reject(()=>new ReloginTarget(root,home,profile,true),"active mismatch");
  File.WriteAllText(live,Login("A","expired"));
  new ReloginTarget(root,home,profile,true).Commit(bytes,default);
  Check(File.ReadAllText(live)==Login("A","fresh")&&File.ReadAllText(Path.Combine(root,"accounts.json")).Contains("saved-note"),"active and note");
  var r=new AccountRow(profile,"T",null,"401 Unauthorized");
  Check(ReloginTarget.Required(r)&&ReloginTarget.Required(r with{UsageError=null,WorkspaceReverted=true}),"auth failures");
  Check(!ReloginTarget.Required(r with{UsageError="timeout"})&&!ReloginTarget.Required(r with{UsageError="429 usage limit"}),"network and quota");
  var app=new App(false);app.InitializeComponent();
  var f=new Fixture{State=AccountSnapshot.Empty with{Accounts=[r],ActiveAccountID=profile.Id}};
  var w=new MainWindow(f,dataPath:root);
  w.Navigate("manage");
  Check(Text(w).Contains("重新登录"),"manage entry");
  typeof(MainWindow).GetMethod("InitWarm",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance)!.Invoke(w,null);
  w.Navigate("accounts");Check(Text(w).Contains("重新登录"),"compact entry");
  w.CloseForExit();app.Shutdown();
  SecureFiles.DeleteOwnedDirectory(Path.GetTempPath(),root);
 }
}

