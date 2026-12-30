using System.Text.Json;
using CodexAccountSwitcher.Core;

var home = Directory.CreateTempSubdirectory("resume-test-").FullName;
try
{
    var id = Guid.NewGuid();
    string Row(string title) => JsonSerializer.Serialize(new { id, thread_name=title, updated_at=DateTimeOffset.Now });
    File.WriteAllLines(Path.Combine(home,"session_index.jsonl"), [Row("old"),"{",Row("new")]);
    var session = ResumeSession.Recent(home).Single();
    if (session.Title!="new") throw new Exception("index");
    var dir = Directory.CreateDirectory(Path.Combine(home,"sessions","2026")).FullName;
    var path = Path.Combine(dir,$"rollout-test-{id}.jsonl");
    File.WriteAllText(path, JsonSerializer.Serialize(new {type="session_meta",payload=new {id,cwd=home}})+"\n");
    if (session.Locate(home)!=path) throw new Exception("lookup");
    void Check(string type, string message, string expected)
    {
        File.AppendAllText(path,JsonSerializer.Serialize(new {type="event_msg",payload=new {type,message}})+"\n");
        if (session.Inspect(path).Event!=expected) throw new Exception(type);
    }
    Check("user_message","hit your usage limit","active");
    Check("error","network unavailable","other");
    Check("error","You've hit your usage limit","quota");
    var now=DateTimeOffset.UtcNow;
    var state=session.Inspect(path);
    var queue=new ResumeQueue(home);
    var job=new ResumeJob(session,Guid.NewGuid(),"A","continue",state.Length,true,now,now.AddDays(7),state.Directory,state.Interruption);
    void Require(bool ok,string label){if(!ok)throw new Exception(label); Console.WriteLine("PASS "+label);}
    queue.Save(job);
    Require(new ResumeQueue(home).Load(now)==job,"restart");
    Require(!job.Accepts(state with{Event="active"},now)&&!job.Accepts(state with{Event="ended"},now),"no live or ended task");
    Require(!queue.Claim(job with{Workspace="B"},state,now)&&!queue.Claim(job with{Account=Guid.NewGuid()},state,now),"workspace and account binding");
    Require(!job.Accepts(state with{Directory=dir},now),"changed project");
    Require(!job.Accepts(state with{Interruption="different"},now),"same size but different interruption");
    Require(queue.Claim(job,state,now)&&!queue.Claim(job,state,now),"claim once");
    Check("token_count","","quota");
    var appended=session.Inspect(path);
    Require(!job.Accepts(appended,now),"changed file");
    var duplicate=job with{Baseline=appended.Length};
    queue.Save(duplicate);
    Require(!queue.Claim(duplicate,appended,now),"same error after appended metadata");
    queue.Clear();
    Require(queue.Load(now)==null,"cancel");
    queue.Save(job);
    Require(queue.Load(now.AddDays(9))==null,"expiry");
    string Auth(string account,string mail){
        var payload=JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string,object>{
            {"email",mail},{"https://api.openai.com/auth",new{chatgpt_account_id=account}}});
        return JsonSerializer.Serialize(new{tokens=new{account_id=account,id_token="mock."+Convert.ToBase64String(payload)+".invalid"}});
    }
    var profile=new Profile(job.Account,"demo","test@example.invalid");
    var saved=Directory.CreateDirectory(Path.Combine(home,"accounts",job.Account.ToString("D").ToUpperInvariant())).FullName;
    File.WriteAllText(Path.Combine(saved,"auth.json"),Auth("A",profile.Email!));
    var live=Path.Combine(home,"auth.json");
    File.WriteAllText(live,Auth("A",profile.Email!));
    Require(ResumeQueue.Identity(home,home,profile)=="A","matching live identity");
    foreach(var wrong in new[]{Auth("B",profile.Email!),Auth("A","other@example.invalid")}){
        File.WriteAllText(live,wrong);
        try{ResumeQueue.Identity(home,home,profile);throw new Exception("mismatch accepted");}
        catch(InvalidDataException){Console.WriteLine("PASS rejected wrong live identity");}
    }
    Check("task_started","","active");
    Check("turn_aborted","","ended");
    Check("task_complete","","ended");
    try { (session with { Id=Guid.NewGuid() }).Inspect(path); throw new Exception("wrong id"); }
    catch (InvalidDataException) { }
    Console.WriteLine("PASS: index, lookup, interruption, manual activity, completion and identity");
}
finally { Directory.Delete(home,true); }
