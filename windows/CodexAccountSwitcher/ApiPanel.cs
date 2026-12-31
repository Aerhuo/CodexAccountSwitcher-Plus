using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using CodexAccountSwitcher.Core;

namespace CodexAccountSwitcher;

public sealed partial class MainWindow
{
    ApiStore Providers=>new(ApiStore.DefaultFolder,ResumeHome);
    bool apiPanel;
    bool ExternalApi {
        get{try{return Providers.Active()!=null;}catch{return true;}}
    }
    void OpenApi(){
        if(IsBusy||runningWarm||State.IsAddingAccount||native.IsInstalling){MessageBox.Show(this,"请等当前操作结束再打开 API 管理。");return;}
        apiPanel=true;
        try{ProviderDialog();}
        catch{MessageBox.Show(this,"无法读取 API 列表或 Codex 配置，请检查目录权限和备份。");}
        finally{apiPanel=false;Render(true);}
    }
    sealed class StatusVisibility:System.Windows.Data.IValueConverter {
        public object Convert(object value,Type targetType,object parameter,System.Globalization.CultureInfo culture)
            =>value is int length&&length>0?Visibility.Visible:Visibility.Collapsed;
        public object ConvertBack(object value,Type targetType,object parameter,System.Globalization.CultureInfo culture)
            =>System.Windows.Data.Binding.DoNothing;
    }
    void ProviderDialog(){
        var store=Providers;
        var items=store.Profiles();
        var active=store.Active();
        var panel=new StackPanel{Margin=new Thickness(22,14,22,18)};
        var dlg=new Window{Title="外部 API 管理",Width=472,SizeToContent=SizeToContent.Height,MaxHeight=SystemParameters.WorkArea.Height-24,ResizeMode=ResizeMode.CanMinimize,
            Owner=this,WindowStartupLocation=WindowStartupLocation.CenterOwner,
            Content=new ScrollViewer{Content=panel,VerticalScrollBarVisibility=ScrollBarVisibility.Auto}};
        dlg.SetResourceReference(BackgroundProperty,"Surface");
        dlg.SetResourceReference(ForegroundProperty,"Ink");
        var status=new TextBlock{TextWrapping=TextWrapping.Wrap,FontSize=13};
        status.SetResourceReference(ForegroundProperty,"Accent");
        var mode=new TextBlock{FontSize=14,FontWeight=FontWeights.SemiBold,TextWrapping=TextWrapping.Wrap};
        var banner=new Border{Child=mode,CornerRadius=new CornerRadius(6),Padding=new Thickness(12,10,12,10)};
        banner.SetResourceReference(BackgroundProperty,"Selected");
        panel.Children.Add(banner);
        var extra=new StackPanel{Margin=new Thickness(0,0,0,10)};
        var picker=new StackPanel{Orientation=Orientation.Horizontal};
        var fetch=new StackPanel{Orientation=Orientation.Horizontal};
        T Row<T>(string title,T control,StackPanel? side=null,StackPanel? parent=null) where T:Control{
            var host=parent??panel;
            host.Children.Add(new TextBlock{Text=title,FontSize=13,FontWeight=FontWeights.SemiBold,
                TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,12,0,5)});
            control.MinHeight=34;control.FontSize=13;
            control.HorizontalAlignment=HorizontalAlignment.Stretch;
            control.VerticalContentAlignment=VerticalAlignment.Center;
            if(side==null)host.Children.Add(control);
            else host.Children.Add(Pair(control,side));
            return control;
        }
        var list=Row("已保存的接口",new ComboBox(),picker);
        var name=Row("接口名称",new TextBox{MaxLength=70});
        var url=Row("Base URL  ·  例如 https://example.com/v1",new TextBox{MaxLength=1024});
        var versionPath=new System.Windows.Controls.CheckBox{Content="自动补上 /v1（仅根地址）",IsChecked=true,
            FontSize=13,Margin=new Thickness(0,7,0,0),Visibility=Visibility.Collapsed};
        versionPath.SetResourceReference(ForegroundProperty,"Ink");
        panel.Children.Add(versionPath);
        url.TextChanged+=(_,_)=>versionPath.Visibility=ApiProfile.IsRoot(url.Text)?Visibility.Visible:Visibility.Collapsed;
        var key=Row("API Key  ·  留空沿用已保存的密钥",new PasswordBox{MaxLength=8192});
        var model=Row("默认模型 ID  ·  可手动填写",new ComboBox{IsEditable=true},fetch);
        var effort=Row("默认思考深度",new ComboBox{ItemsSource=new[]{
            "模型默认","低  ·  low","中  ·  medium","高  ·  high","很高  ·  xhigh","最大  ·  max","超高  ·  ultra"}});
        var noteText=new TextBlock{Text="用于新对话。Codex 会话可覆盖默认值，实际支持的档位取决于模型与服务商。",
            FontSize=12,TextWrapping=TextWrapping.Wrap,LineHeight=18,Margin=new Thickness(0,5,0,0)};
        noteText.SetResourceReference(ForegroundProperty,"Muted");
        panel.Children.Add(noteText);
        var path=Row("余额接口路径  ·  例如 /user/balance",new TextBox(),parent:extra);
        var field=Row("金额字段  ·  例如 data.balance",new TextBox{ToolTip="数组示例：balance_infos.0.total_balance"},parent:extra);
        var balance=new Expander{Header="余额查询设置（可选）",Content=extra,
            HorizontalContentAlignment=HorizontalAlignment.Stretch,Margin=new Thickness(0,12,0,10)};
        panel.Children.Add(balance);
        var actions=new System.Windows.Controls.Primitives.UniformGrid{Columns=2,Margin=new Thickness(-4,0,-4,0)};
        panel.Children.Add(actions);
        status.SetBinding(VisibilityProperty,new System.Windows.Data.Binding("Text.Length"){
            Source=status,Converter=new StatusVisibility()});
        panel.Children.Add(status);
        var hint=new TextBlock{TextWrapping=TextWrapping.Wrap,FontSize=12,LineHeight=18,Margin=new Thickness(0,10,0,0),
            Text="仅支持 Responses API。密钥在本机加密，修改地址需重新输入。启用后暂停预热和自动续答，请勿移动切号器。"};
        hint.SetResourceReference(ForegroundProperty,"Muted");
        panel.Children.Add(hint);
        ApiProfile? editing=null;
        bool busy=false;
        dlg.Closing+=(_,e)=>e.Cancel=busy;
        void ShowMode()=>mode.Text=active==null?(store.ManagedId()==null?"当前使用原配置":"已切回其他配置 · 删除时会清理残留标记"):"外部 API  ·  "+(items.Find(x=>x.Id==active)?.ToString()??"配置缺失，请恢复");
        void Select(ApiProfile? entry){
            versionPath.IsChecked=entry==null||!ApiProfile.IsRoot(entry.Url);
            editing=entry;key.Clear();name.Text=entry?.Name??"";url.Text=entry?.Url??"";
            effort.SelectedIndex=Math.Max(0,Array.IndexOf(ApiProfile.Levels,entry?.Effort??""));
            model.ItemsSource=null;model.Text=entry?.Model??"";path.Text=entry?.BalancePath??"";field.Text=entry?.Field??"";
            status.Text="";ShowMode();
        }
        void Reload(ApiProfile? entry){list.ItemsSource=items.ToArray();list.SelectedItem=entry;Select(entry);}
        list.SelectionChanged+=(_,_)=>Select(list.SelectedItem as ApiProfile);
        Reload(items.Find(x=>x.Id==active)??items.FirstOrDefault());
        ApiProfile Draft(){
            var address=ApiProfile.Normalize(url.Text,versionPath.IsChecked==true);
            var item=new ApiProfile(editing?.Id??Guid.NewGuid(),name.Text.Trim(),address,model.Text.Trim(),path.Text.Trim(),field.Text.Trim(),
                editing?.Url==address?editing.Secret:"",ApiProfile.Levels[Math.Max(0,effort.SelectedIndex)]);
            item.Endpoint("models");
            if(item.BalancePath!="")item.Endpoint(item.BalancePath);
            return item.WithKey(key.Password.Trim());
        }
        void Save(ApiProfile item){
            if(item.Name==""||item.Model=="")throw new ArgumentException("请填写名称和模型。");
            if(active==item.Id&&editing!=item)throw new ArgumentException("修改当前模型或深度请点「启用 API」。编辑其他信息请先恢复原配置。");
            var next=items.Where(x=>x.Id!=item.Id).Append(item).ToList();
            store.Save(next);items=next;Reload(item);status.Text="已保存到本机。";
        }
        bool Ask(string text)=>MessageBox.Show(dlg,text,"外部 API",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)==MessageBoxResult.Yes;
        void ActionButton(string text,Func<Task> run){
            var host=text switch {"新增" or "删除"=>picker,"拉取模型"=>fetch,"查余额"=>extra,_=>(Panel)actions};
            var b=new Button{Content=text,FontSize=13,MinHeight=34,Padding=new Thickness(12,4,12,4),
                HorizontalAlignment=HorizontalAlignment.Stretch,
                Margin=host==actions?new Thickness(4):host==extra?new Thickness(0,10,0,0):new Thickness(6,0,0,0)};
            if(text=="启用 API")PrimaryAction(b);
            host.Children.Add(b);
            b.Click+=async(_,_)=>{
                if(busy)return;
                busy=true;panel.IsEnabled=false;status.Text="处理中…";
                try{await run();}
                catch(Exception ex)when(ex is ArgumentException or InvalidOperationException or IOException){
                    status.Text=ex is ArgumentException or InvalidOperationException?ex.Message:"配置未能安全更新，请检查文件权限、配置标记和备份。";
                }
                catch{status.Text="操作失败，请检查网络、密钥、接口格式和余额字段。";}
                finally{busy=false;panel.IsEnabled=true;}
            };
        }
        async Task Apply(ApiProfile? item){
            if(item==null&&store.ManagedId()==null){active=null;ShowMode();status.Text="当前没有启用外部 API。";return;}
            if(store.Active()!=active||checkingResume||finding||ResumeRunning||runningWarm||State.IsMutating||State.IsAddingAccount||stopping)
                throw new InvalidOperationException("状态已变化，请稍后重试。");
            var note=item==null?(active==null?"保留当前模型和服务，清理切号器残留标记？":"恢复切换前的 Codex 配置？将备份当前配置并还原托管的模型设置。"):$"启用 {item.Model} · {item.Level} → {item.Url}？\n新请求和项目内容可能发送给该服务商并产生费用。请只使用可信服务。";
            if(!Ask(note+"\n影响共用此配置的 Codex 桌面版和 CLI。会取消自动续答等待。")){status.Text="已取消。";return;}
            bool retune=item!=null&&item.Id==active&&editing!=null&&
                (editing with{Model=item.Model,Effort=item.Effort})==item;
            if(item!=null){
                _=item.Key();
                if(!retune)Save(item);
                else if(item.Model=="")throw new ArgumentException("请填写模型。");
            }
            if(watch!=null)StopResume("API 切换已取消续答等待。");
            store.Apply(item,Environment.ProcessPath!);
            if(retune&&item!=null){
                var updated=items.Select(x=>x.Id==item.Id?item:x).ToList();
                try{store.Save(updated);}catch{store.Apply(editing,Environment.ProcessPath!);throw;}
                items=updated;Reload(item);
            }
            var cleanupOnly=item==null&&active==null;
            active=store.Active();ShowMode();
            if(cleanupOnly){status.Text="已清理残留标记，保留当前配置。";return;}
            status.Text="配置已写入，请重启 Codex 并新建对话。";
            if(!Ask("现在重启 Codex？正在运行的任务会被中断。选择“否”可稍后手动重启。"))return;
            try{
                var desktop=new DesktopController(DesktopController.DiscoverAsync);
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(95));
                await desktop.CloseAsync(timeout.Token);
                await desktop.OpenAsync(timeout.Token);
                status.Text="已重启，请新建对话并核对模型。";
            }catch{status.Text="配置已写入，自动重启未完成，请手动重启 Codex。";}
        }
        ActionButton("新增",()=>{Reload(null);dlg.Dispatcher.InvokeAsync(()=>name.Focus());return Task.CompletedTask;});
        ActionButton("拉取模型",async()=>{
            var draft=Draft();var names=await draft.Models();model.ItemsSource=names;
            model.Text=draft.Model==""?names.FirstOrDefault()??"":draft.Model;
            status.Text=$"返回 {names.Length} 个模型 · {draft.Url}";
        });
        ActionButton("测试连接",async()=>{
            var draft=Draft();
            if(draft.Model=="")throw new ArgumentException("请先选择模型。");
            if(!Ask($"向 {draft.Url} 发送一条 Reply OK 测试请求？可能产生费用。")){status.Text="已取消。";return;}
            status.Text=await draft.Test();
        });
        ActionButton("查余额",async()=>status.Text="余额（原始值）  "+await Draft().Balance());
        ActionButton("恢复原配置",()=>Apply(null));
        ActionButton("保存",()=>{Save(Draft());return Task.CompletedTask;});
        ActionButton("启用 API",()=>Apply(Draft()));
        ActionButton("删除",()=>{
            status.Text="";
            if(editing==null)return Task.CompletedTask;
            var selected=editing;
            active=store.Active();
            var marker=store.ManagedId();
            bool enabled=active==selected.Id;
            if(marker==selected.Id&&(checkingResume||finding||ResumeRunning||runningWarm||State.IsMutating||State.IsAddingAccount||stopping))
                throw new InvalidOperationException("正在处理其他操作，请稍后重试。");
            var detail=enabled?"将备份当前配置，恢复原配置，并删除此接口及本机密钥。需要重启 Codex 才能完全生效。":
                marker==selected.Id?"将保留当前服务和模型，清理残留标记，并删除此接口及本机密钥。":"将删除此接口及本机密钥。";
            if(Ask("删除「"+selected.Name+"」？\n"+detail)){
                if(store.Active()!=active)throw new InvalidOperationException("启用状态已变化，请重新确认。");
                try{items=store.Remove(selected,marker);}
                finally{active=store.Active();ShowMode();}
                Reload(items.FirstOrDefault(x=>x.Id==active)??items.FirstOrDefault());
                status.Text=enabled?"已恢复原配置并删除接口，请重启 Codex。":"已删除接口及本机密钥。";
            }else{
                status.Text="已取消。";
            }
            return Task.CompletedTask;
        });
        dlg.ShowDialog();
    }
}
