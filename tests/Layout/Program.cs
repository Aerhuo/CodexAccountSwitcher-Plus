#pragma warning disable WPF0001
using System.Windows.Media.Imaging;
using System.Reflection;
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
 public Task CommandAsync(string cmd,Guid? a=null,bool? b=null,string? c=null,Guid? d=null,string? e=null)=>throw new Exception(cmd);
 [STAThread] static void Main(string[] args){
  string root=Directory.CreateTempSubdirectory("layout-").FullName;
  Environment.SetEnvironmentVariable("CODEX_HOME",root);
  var dark=args.Contains("dark");
  var app=new App(false);app.InitializeComponent();
  app.ThemeMode=dark?ThemeMode.Dark:ThemeMode.Light;
  var flags=BindingFlags.Instance|BindingFlags.NonPublic;
  typeof(App).GetMethod("ApplyPalette",flags)!.Invoke(app,[dark]);
  var id=Guid.NewGuid();
  var profile=new Profile(id,"Demo","demo@example.invalid");
  var f=new Fixture{State=AccountSnapshot.Empty with{Accounts=[new AccountRow(profile,"D",null,null)],ActiveAccountID=id}};
  File.WriteAllText(Path.Combine(root,"session_index.jsonl"),JsonSerializer.Serialize(new{id,thread_name="测试对话",updated_at=DateTimeOffset.Now}));
  var w=new MainWindow(f,dataPath:root){ShowInTaskbar=false,WindowStartupLocation=WindowStartupLocation.Manual,Left=-8000,Top=0};
  void Shot(Window window,string page){
    window.UpdateLayout();
    var b=new RenderTargetBitmap((int)window.ActualWidth,(int)window.ActualHeight,96,96,System.Windows.Media.PixelFormats.Pbgra32);
    b.Render(window);
    var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(b));
    using var stream=File.Create(Path.Combine(root,page+".png"));png.Save(stream);
  }
  Console.WriteLine(root);
  w.Show();
  w.Dispatcher.InvokeAsync(async ()=>{
    await Task.Delay(250);Shot(w,"home");w.Navigate("resume");await Task.Delay(300);Shot(w,"resume");
    _=w.Dispatcher.InvokeAsync(async ()=>{var dialog=w.OwnedWindows.Cast<Window>().Single();Shot(dialog,"api");
        var panel=(StackPanel)((ScrollViewer)dialog.Content).Content;
        panel.Children.OfType<Expander>().Single().IsExpanded=true;
        await Task.Delay(500);Shot(dialog,"expanded");dialog.Close();},DispatcherPriority.ApplicationIdle);
    typeof(MainWindow).GetMethod("ProviderDialog",flags)!.Invoke(w,null);
    w.CloseForExit();app.Shutdown();
  });
  app.Run();
 }
}
