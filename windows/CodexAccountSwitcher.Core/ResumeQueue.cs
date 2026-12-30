using System.Text.Json;

namespace CodexAccountSwitcher.Core;

public sealed record ResumeJob(ResumeSession Session, Guid Account, string Workspace,
    string Prompt, long Baseline, bool Confirmed, DateTimeOffset Next, DateTimeOffset Expires,
    string Directory, string? Interruption)
{
    public bool Accepts(ResumeSession.Status status, DateTimeOffset now) =>
        now < Expires && Directory == status.Directory && status.Length >= Baseline &&
        (!Confirmed || (status.Length == Baseline && Interruption == status.Interruption)) && status.Event == "quota";
}

// The per-session receipt is written before launching the CLI. A crash can skip
// a send, but cannot replay the same interruption on the next startup.
public sealed class ResumeQueue(string root)
{
    private string Pending => Path.Combine(root,"resume-pending-v1.json");
    private string Receipt(Guid id) => Path.Combine(root,$"resume-sent-{id:N}.txt");

    public static string Identity(string root,string home,Profile profile)
    {
        if(profile.IsAntigravity||string.IsNullOrWhiteSpace(profile.Email))throw new InvalidDataException();
        var live=WorkspaceConflict.Metadata(Path.Combine(home,"auth.json"));
        var saved=WorkspaceConflict.Metadata(Path.Combine(root,"accounts",profile.Id.ToString("D").ToUpperInvariant(),"auth.json"));
        if(!string.Equals(live.Email,profile.Email,StringComparison.OrdinalIgnoreCase)||
           !string.Equals(saved.Email,profile.Email,StringComparison.OrdinalIgnoreCase)||
           live.Selected!=saved.Selected||live.Origin!=saved.Origin)throw new InvalidDataException();
        return live.Selected;
    }
    public void Save(ResumeJob job)=>SecureFiles.AtomicWrite(Pending,JsonSerializer.SerializeToUtf8Bytes(job));
    public ResumeJob? Load(DateTimeOffset now)
    {
        SecureFiles.RejectLinks(Pending);
        if(!File.Exists(Pending))return null;
        if(new FileInfo(Pending).Length>65536)throw new InvalidDataException();
        var job=JsonSerializer.Deserialize<ResumeJob>(File.ReadAllBytes(Pending));
        if(job?.Session==null||job.Session.Id==Guid.Empty||job.Account==Guid.Empty||
            string.IsNullOrWhiteSpace(job.Workspace)||string.IsNullOrWhiteSpace(job.Prompt)||
            string.IsNullOrWhiteSpace(job.Directory)||(job.Confirmed&&string.IsNullOrEmpty(job.Interruption))||
            job.Prompt.Length>500||job.Baseline<=0||now>=job.Expires||job.Expires>now.AddDays(8))
        {Clear();return null;}
        return job;
    }
    public void Clear(){SecureFiles.RejectLinks(Pending);File.Delete(Pending);}
    public bool Claim(ResumeJob job,ResumeSession.Status status,DateTimeOffset now)
    {
        if(!job.Confirmed||!job.Accepts(status,now)||Load(now)!=job)return false;
        var path=Receipt(job.Session.Id);
        SecureFiles.RejectLinks(path);
        if(string.IsNullOrEmpty(status.Interruption))return false;
        if(File.Exists(path)&&File.ReadAllText(path)==status.Interruption)return false;
        SecureFiles.AtomicWrite(path,System.Text.Encoding.ASCII.GetBytes(status.Interruption));
        Clear();
        return true;
    }
}
