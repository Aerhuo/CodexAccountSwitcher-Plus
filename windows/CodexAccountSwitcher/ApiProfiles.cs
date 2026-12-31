using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using CodexAccountSwitcher.Core;

namespace CodexAccountSwitcher;

public sealed record ApiProfile(Guid Id,string Name,string Url,string Model,string BalancePath,string Field,string Secret,string Effort="")
{
    public static bool IsRoot(string address)=>
        Uri.TryCreate(address.Trim(),UriKind.Absolute,out var uri)&&
        (uri.Scheme=="https"||uri.Scheme=="http"&&uri.IsLoopback)&&
        uri.UserInfo+uri.Query+uri.Fragment==""&&uri.AbsolutePath=="/"&&
        Regex.IsMatch(address.Trim(),@"^https?://[^/?#\\]+/*$",RegexOptions.IgnoreCase);
    public static string Normalize(string address,bool appendVersion=true){
        var url=address.Trim().TrimEnd('/');
        if(appendVersion&&IsRoot(url))return url+"/v1";
        if(url.EndsWith("/v1/responses",StringComparison.OrdinalIgnoreCase)||
           url.EndsWith("/v1/models",StringComparison.OrdinalIgnoreCase))
            return url[..url.LastIndexOf('/')];
        return url;
    }
    public static readonly string[] Levels=["","low","medium","high","xhigh","max","ultra"];
    public string Level=>string.IsNullOrEmpty(Effort)?"模型默认":Effort;
    public override string ToString()=>Name+" · "+Model+" · "+Level;
    public Uri Endpoint(string path)
    {
        if(!Uri.TryCreate(Url.TrimEnd('/')+"/",UriKind.Absolute,out var root)||
           !(root.Scheme=="https"||root.Scheme=="http"&&root.IsLoopback)||
           root.UserInfo+root.Query+root.Fragment!=""||!Uri.TryCreate(root,path,out var target)||
           target.GetLeftPart(UriPartial.Authority)!=root.GetLeftPart(UriPartial.Authority)||target.UserInfo!="")
            throw new ArgumentException("请使用 HTTPS 或本机 HTTP 地址，余额接口必须同源。");
        return target;
    }
    public ApiProfile WithKey(string value)
    {
        if(value.Length==0&&Secret.Length>0)return this;
        if(value.Length is <1 or >8192||value.Any(c=>c<'!'||c>'~'))throw new ArgumentException("请填写有效的 API Key。");
        return this with{Secret=Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value),
            Encoding.UTF8.GetBytes(Id.ToString()+Url),DataProtectionScope.CurrentUser))};
    }
    public string Key()=>Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(Secret),
        Encoding.UTF8.GetBytes(Id.ToString()+Url),DataProtectionScope.CurrentUser));

    static readonly HttpClient Http=new(new HttpClientHandler{AllowAutoRedirect=false}){
        Timeout=TimeSpan.FromSeconds(20),MaxResponseContentBufferSize=2097152};
    async Task<JsonElement> Query(string path,bool test=false)
    {
        using var req=new HttpRequestMessage(test?HttpMethod.Post:HttpMethod.Get,Endpoint(path));
        req.Headers.Authorization=new("Bearer",Key());
        if(test){
            var payload=new Dictionary<string,object>{{"model",Model},{"input","Reply OK"},{"max_output_tokens",64},{"store",false}};
            if(!string.IsNullOrEmpty(Effort))payload["reasoning"]=new{effort=Effort};
            req.Content=JsonContent.Create(payload);
        }
        using var res=await Http.SendAsync(req);
        if((int)res.StatusCode==401)throw new InvalidOperationException("密钥未通过验证，请核对服务商和 API Key。");
        if((int)res.StatusCode==403)throw new InvalidOperationException("接口拒绝访问，请检查令牌权限、模型分组和 IP 限制。");
        if(test&&(int)res.StatusCode is 400 or 422)
            throw new InvalidOperationException("服务商拒绝请求，请核对模型、Responses 支持和思考档位，可改用模型默认重试。");
        if(!res.IsSuccessStatusCode)throw new InvalidOperationException("接口返回 HTTP "+(int)res.StatusCode+"，请核对路径、权限和模型。");
        return await res.Content.ReadFromJsonAsync<JsonElement>();
    }
    public async Task<string[]> Models()=>(await Query("models")).GetProperty("data").EnumerateArray()
        .Select(x=>x.GetProperty("id").GetString()!).Where(x=>!string.IsNullOrWhiteSpace(x)).Distinct().Order().Take(2000).ToArray();
    public async Task<string> Test(){
        var result=await Query("responses",true);
        if(!result.TryGetProperty("output",out var output)||output.ValueKind!=JsonValueKind.Array||
            result.TryGetProperty("error",out var error)&&error.ValueKind!=JsonValueKind.Null)
            throw new InvalidOperationException("未获得有效的 Responses API 响应。");
        static string? Read(JsonElement obj,string field)=>obj.ValueKind==JsonValueKind.Object&&
            obj.TryGetProperty(field,out var v)&&v.ValueKind==JsonValueKind.String&&v.GetString() is { Length: >0 and <=120 } text&&
            !text.Any(char.IsControl)?text:null;
        var reported=Read(result,"model");
        var level=result.TryGetProperty("reasoning",out var reasoning)?Read(reasoning,"effort"):null;
        string Match(string? value,string expected)=>value==null?"未返回":value+(expected!=""&&value!=expected?"（与请求不同）":"");
        return $"测试请求  {Model} · {Level}\n服务商返回  {Match(reported,Model)} · 思考深度 {Match(level,Effort)}";
    }
    public async Task<string> Balance(){
        if(BalancePath==""||Field=="")throw new ArgumentException("请填写供应商的余额路径和字段。");
        var data=await Query(BalancePath);
        foreach(var part in Field.Split('.'))data=data.ValueKind==JsonValueKind.Array?data[int.Parse(part)]:data.GetProperty(part);
        if(data.ValueKind is not (JsonValueKind.Number or JsonValueKind.String)||data.ToString().Length>60)
            throw new InvalidOperationException("余额字段必须为金额或短文本。");
        return data.ToString();
    }
}

public sealed class ApiStore(string folder,string home)
{
    public static string FolderFor(string home)=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Codex Account Switcher","providers",Hash(Path.TrimEndingDirectorySeparator(Path.GetFullPath(home)).ToUpperInvariant()));
    public static string DefaultFolder=>FolderFor(Environment.GetEnvironmentVariable("CODEX_HOME")??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".codex"));
    public string ActiveKey(Guid id){
        var item=Profiles().Single(x=>x.Id==id);
        var text=Decode(Read()).Replace("\r\n","\n");
        if(Active()!=id||!text.Contains("\nbase_url = "+Quote(item.Url.TrimEnd('/'))+"\n")||
           !text.Contains("\nmodel_provider = \"switcher_plus\"\n"))throw new InvalidOperationException();
        return item.Key();
    }
    string FileName=>Path.Combine(folder,"apis.json");
    string Config=>Path.Combine(home,"config.toml");
    const string Begin="# BEGIN Switcher Plus API ";
    const string End="# END Switcher Plus API";
    const string Saved="# Switcher Plus original ";
    static string Quote(string s)=>JsonSerializer.Serialize(s);
    public List<ApiProfile> Profiles(){
        SecureFiles.RejectLinks(FileName);
        return File.Exists(FileName)?JsonSerializer.Deserialize<List<ApiProfile>>(File.ReadAllBytes(FileName))??[]:[];
    }
    public void Save(List<ApiProfile> profiles){
        SecureFiles.CreatePrivateDirectory(folder);
        SecureFiles.AtomicWrite(FileName,JsonSerializer.SerializeToUtf8Bytes(profiles));
    }
    byte[] Read(){
        SecureFiles.RejectLinks(Config);
        return File.Exists(Config)?File.ReadAllBytes(Config):[];
    }
    static string Decode(byte[] data)=>new UTF8Encoding(false,true).GetString(data).TrimStart('\uFEFF');
    public Guid? Active(){
        var text=Decode(Read());
        var id=Marker(text);
        return id!=null&&Detached(text)?null:id;
    }
    public Guid? ManagedId()=>Marker(Decode(Read()));
    static Guid? Marker(string text){
        if(!text.StartsWith(Begin,StringComparison.Ordinal)){
            if(text.Contains("[model_providers.switcher_plus]"))throw new InvalidDataException();
            return null;
        }
        return Guid.Parse(text.Split('\n')[0][Begin.Length..].Trim());
    }
    static bool Detached(string text){
        var end=text.IndexOf(End,StringComparison.Ordinal);
        if(end<0)return false;
        var m=Regex.Match(text[..end],"""(?m)^[ \t]*model_provider\s*=\s*"([a-zA-Z0-9_.-]+)"[ \t]*\r?$""");
        return m.Success&&m.Groups[1].Value!="switcher_plus";
    }
    static string Strip(string text,bool restoring){
        if(!text.StartsWith(Begin,StringComparison.Ordinal))return text;
        if(text.Split('\n')[0].EndsWith('\r'))text=text.Replace("\r\n","\n");
        var end=text.IndexOf(End+"\n",StringComparison.Ordinal);
        if(end<0)throw new IOException("API 配置标记损坏，请检查备份。");
        var block=text[..end].Split('\n');
        if(block.Length is not (5 or 6)||!Regex.IsMatch(block[^2],@"^# hash [A-F0-9]{64}$"))
            throw new InvalidOperationException("配置标记不完整，未覆盖 config.toml。请检查备份。");
        var lines=block[1..^2];
        bool detached=Detached(text);
        if(block[^2][7..]!=Hash(string.Join("\n",lines))){
            var keys=lines.Select(l=>Regex.Match(l,"""^[ \t]*(model|model_provider|model_reasoning_effort)[ \t]*=[ \t]*"[^"\r\n]*"[ \t]*$""").Groups[1].Value).ToArray();
            if((!restoring&&!detached)||keys.Contains("")||!keys.Contains("model")||!keys.Contains("model_provider")||keys.Distinct().Count()!=keys.Length)
                throw new InvalidOperationException("模型配置被修改，无法安全识别托管字段。已保留配置和密钥。");
        }
        var body=text[(end+End.Length+1)..];
        var start=body.LastIndexOf("\n# Switcher Plus provider\n",StringComparison.Ordinal);
        var stop=body.IndexOf("# End provider\n",Math.Max(0,start),StringComparison.Ordinal);
        if(start<0||stop<0||!body[start..stop].Contains("[model_providers.switcher_plus]"))throw new IOException("外部 API 配置不完整。");
        body=body.Remove(start,stop+"# End provider\n".Length-start);
        // Another client may have selected its own provider inside our header.
        // Retain its live settings instead of resurrecting the old model.
        if(detached)body=string.Join("\n",lines)+"\n"+body;
        var root=Regex.Split(body,@"(?m)^[ \t]*\[")[0];
        var restored=Regex.Replace(body,@"(?m)^# Switcher Plus original ([A-Za-z0-9+/=]+)\r?$",m=>{
            var line=Encoding.UTF8.GetString(Convert.FromBase64String(m.Groups[1].Value));
            var key=Regex.Match(line,@"^[ \t]*(model|model_provider|model_reasoning_effort)[ \t]*=").Groups[1].Value;
            if(key==""||line.Contains('\n'))throw new InvalidOperationException("原配置标记异常，未写入。");
            return Regex.IsMatch(root,@"(?m)^[ \t]*"+key+@"[ \t]*=")?"":line;
        });
        if(restored.Contains(Begin)||restored.Contains("[model_providers.switcher_plus]")||
           Regex.IsMatch(restored,"""(?m)^\s*model_provider\s*=\s*["']switcher_plus["']"""))
            throw new InvalidOperationException("配置仍引用外部 API，已保留密钥。");
        return restored;
    }
    static string Hash(string text)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    public List<ApiProfile> Remove(ApiProfile selected,Guid? expectedMarker){
        var list=Profiles();
        if(!list.Contains(selected)||ManagedId()!=expectedMarker)
            throw new InvalidOperationException("配置已变化，请重新打开 API 管理。");
        if(expectedMarker==selected.Id)WriteConfig(null,"",selected.Id);
        if(ManagedId()==selected.Id||!Profiles().SequenceEqual(list))
            throw new InvalidOperationException("配置发生变化，未删除密钥。请重新打开 API 管理。");
        list.RemoveAll(x=>x.Id==selected.Id);
        Save(list);
        return list;
    }
    public void Apply(ApiProfile? api,string exe)=>WriteConfig(api,exe,null);
    void WriteConfig(ApiProfile? api,string exe,Guid? expected){
        var bytes=Read();
        var raw=Decode(bytes);
        if(api==null&&!raw.StartsWith(Begin,StringComparison.Ordinal))return;
        if(expected!=null&&Marker(raw)!=expected)throw new InvalidOperationException("配置已变化，未删除。");
        string body=Strip(raw,api==null);
        if(api!=null){
            api.Endpoint("responses");
            if(string.IsNullOrWhiteSpace(api.Model)||api.Model.Any(char.IsControl)||api.Name.Any(char.IsControl))
                throw new ArgumentException("请核对名称和模型。");
            if(body.Contains("switcher_plus")||body.Contains(Saved)||body.Contains(Begin)||body.Contains("\"\"\"")||body.Contains("'''"))
                throw new IOException("存在同名配置或多行字符串，已停止以保护原配置。");
            var split=Regex.Match(body,@"(?m)^[ \t]*\[");
            int n=split.Success?split.Index:body.Length;
            var root=body[..n];
            if(Regex.IsMatch(root,"(?m)^[ \\t]*(?:profile|['\"](?:model|model_provider|model_reasoning_effort)['\"])[ \\t]*="))
                throw new IOException("检测到 profile 或特殊模型配置，请先核对配置。");
            root=Regex.Replace(root,@"(?m)^[ \t]*(?:model|model_provider|model_reasoning_effort)[ \t]*=[^\n]*",
                m=>Saved+Convert.ToBase64String(Encoding.UTF8.GetBytes(m.Value)));
            var lines="model = "+Quote(api.Model)+"\nmodel_provider = \"switcher_plus\"";
            if(!ApiProfile.Levels.Contains(api.Effort))throw new ArgumentException("不支持的思考深度。");
            if(api.Effort!="")lines+="\nmodel_reasoning_effort = "+Quote(api.Effort);
            var section="\n# Switcher Plus provider\n[model_providers.switcher_plus]\nname = "+Quote(api.Name)+
                "\nbase_url = "+Quote(api.Url.TrimEnd('/'))+"\nwire_api = \"responses\"\n"+
                "[model_providers.switcher_plus.auth]\ncommand = "+Quote(exe)+
                "\nargs = [\"--provider-key\", "+Quote(api.Id.ToString())+"]\ntimeout_ms = 15000\n# End provider\n";
            body=Begin+api.Id+"\n"+lines+"\n# hash "+Hash(lines)+"\n"+End+"\n"+root+body[n..]+section;
        }
        if(raw.StartsWith(Begin,StringComparison.Ordinal)&&api==null)
            SecureFiles.AtomicWrite(Config+".before-api-restore",bytes);
        if(!Read().SequenceEqual(bytes))throw new IOException("配置发生变化，请重试。");
        if(api!=null&&!raw.StartsWith(Begin,StringComparison.Ordinal))
            SecureFiles.AtomicWrite(Config+".before-switcher",bytes);
        SecureFiles.AtomicWrite(Config,Encoding.UTF8.GetBytes((bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble)?"\uFEFF":"")+body));
    }
}
