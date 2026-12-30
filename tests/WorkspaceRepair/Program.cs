using System.Text.Json;
using System.Text.Json.Nodes;
using CodexAccountSwitcher;
using CodexAccountSwitcher.Core;

const string email="fixture@example.invalid";
string Login(string space,string value){
    var payload=JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string,object>{
        {"email",email},{"https://api.openai.com/auth",new {chatgpt_account_id=space}}});
    return JsonSerializer.Serialize(new {tokens=new {account_id=space,access_token=value,
        id_token="fixture."+Convert.ToBase64String(payload)+".invalid",refresh_token="dummy-"+value}});
}
if(args.FirstOrDefault()=="app-server"){
    var current="A";
    while(Console.ReadLine() is string line){
        var msg=JsonNode.Parse(line)!;
        if(msg["id"]==null)continue;
        object result=new {};
        switch(msg["method"]!.ToString()){
            case "accountSession/list":
                result=new {sessions=new[]{new {isActive=true,email,selectedWorkspaceAccountId="A",sessionId="1",
                    workspaces="ABCDEGH".Select(c=>new {accountId=c.ToString(),kind=c=='A'?"personal":"team",canAccessWithSession=c!='D'})}}};
                break;
            case "accountSession/switch":
                current=msg["params"]!["accountId"]!.ToString();
                File.WriteAllText("auth.json",Login(current,"new-"+current));
                result=new {sessions=Array.Empty<object>()};
                break;
            case "account/read":
                result=new {workspaceRouting=new {chatgptAccountId=current}, account=new {email=current=="G"?"wrong@example.invalid":email}};
                break;
        }
        Console.WriteLine(JsonSerializer.Serialize(new {id=msg["id"],result}));
    }
    return;
}
foreach(var manual in new[]{false,true}){
    var root=Directory.CreateTempSubdirectory("workspace-fixture-").FullName;
    try{
        var profiles="ABCDEFGH".ToDictionary(c=>c,c=>new Profile(Guid.NewGuid(),"demo",c=='F'?"other@example.invalid":email));
        string PathFor(char c)=>Path.Combine(Directory.CreateDirectory(Path.Combine(root,"accounts",profiles[c].Id.ToString("D").ToUpperInvariant())).FullName,"auth.json");
        foreach(var c in profiles.Keys)File.WriteAllText(PathFor(c),Login(c.ToString(),c=='A'?"fresh":"old"));
        var live=Path.Combine(root,"auth.json");
        File.Copy(PathFor('B'),live);
        var registry=Path.Combine(root,"accounts.json");
        var original=JsonSerializer.Serialize(new {activeAccountID=profiles['B'].Id,accounts=profiles.Select(p=>new {id=p.Value.Id,email=p.Value.Email,accountID=p.Key.ToString(),note="keep"})});
        File.WriteAllText(registry,original);
        var scan=new WorkspaceDiscovery(root,Environment.ProcessPath!);
        foreach(var c in "BCDFGH")scan.PrepareRepair(root,profiles[c],c=='B');
        await scan.Scan(manual,onlySource:manual?null:profiles['A'].Id);
        File.WriteAllText(PathFor('C'),Login("C","concurrent"));
        scan.Commit();
        void Check(bool ok,string label){if(!ok)throw new Exception(label);Console.WriteLine($"PASS manual={manual} {label}");}
        Check(scan.Repaired.SetEquals(new[]{profiles['B'].Id,profiles['H'].Id}),"only eligible siblings");
        Check(File.ReadAllText(live)==File.ReadAllText(PathFor('B'))&&File.ReadAllText(live).Contains("new-B")&&File.ReadAllText(live).Contains("dummy-fresh"),"active and saved in sync");
        Check(File.ReadAllText(PathFor('C'))==Login("C","concurrent"),"concurrent update preserved");
        foreach(var c in "DEFG")Check(File.ReadAllText(PathFor(c))==Login(c.ToString(),"old"),"preserved "+c);
        Check(File.ReadAllText(registry)==original,"no duplicates or lost notes");
    }finally{SecureFiles.DeleteOwnedDirectory(Path.GetTempPath(),root);}
}

