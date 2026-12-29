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
    Check("token_count","","quota");
    Check("task_started","","active");
    Check("turn_aborted","","ended");
    Check("task_complete","","ended");
    try { (session with { Id=Guid.NewGuid() }).Inspect(path); throw new Exception("wrong id"); }
    catch (InvalidDataException) { }
    Console.WriteLine("PASS: index, lookup, interruption, manual activity, completion and identity");
}
finally { Directory.Delete(home,true); }
