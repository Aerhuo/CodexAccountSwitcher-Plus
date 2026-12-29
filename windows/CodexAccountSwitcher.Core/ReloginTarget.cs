using System.Security.Cryptography;
using System.Text.Json;

namespace CodexAccountSwitcher.Core;

// Reauthenticate only the selected profile. The isolated host performs the OAuth
// flow and verifies the identity with Codex before creating its registry row.
public sealed class ReloginTarget
{
    private readonly string root, live, email, account, destination, stamp;
    private readonly Guid id;
    private readonly bool active;
    private static bool Same(string? a,string? b) => !string.IsNullOrWhiteSpace(a) &&
        string.Equals(a,b,StringComparison.OrdinalIgnoreCase);
    private static byte[] Read(string path)
    {
        SecureFiles.RejectLinks(path);
        if(new FileInfo(path).Length is <=0 or >4194304) throw new InvalidDataException();
        return File.ReadAllBytes(path);
    }
    private static string ProfileFile(string folder,Guid key) =>
        Path.Combine(folder,"accounts",key.ToString("D").ToUpperInvariant(),"auth.json");
    private static string Stamp(string path) => File.Exists(path)?Convert.ToHexString(SHA256.HashData(Read(path))):"";
    private (string Account,bool Active) Lookup()
    {
        using var registry=JsonDocument.Parse(Read(Path.Combine(root,"accounts.json")));
        var row=registry.RootElement.GetProperty("accounts").EnumerateArray().Single(r=>r.GetProperty("id").GetGuid()==id);
        if(!Same(row.GetProperty("email").GetString(),email) ||
           (row.TryGetProperty("provider",out var provider)&&provider.GetString()!="codex")) throw new InvalidDataException();
        var a=row.GetProperty("accountID").GetString();
        if(string.IsNullOrWhiteSpace(a)) throw new InvalidDataException();
        return (a,registry.RootElement.TryGetProperty("activeAccountID",out var current)&&
            current.ValueKind==JsonValueKind.String&&current.GetGuid()==id);
    }
    public ReloginTarget(string folder,string home,Profile profile,bool expectedActive)
    {
        root=folder;live=Path.Combine(home,"auth.json");id=profile.Id;
        email=profile.Email??throw new InvalidDataException();
        (account,active)=Lookup();
        if(expectedActive!=active || profile.IsAntigravity) throw new InvalidDataException();
        // For the active profile let the regular host sync propagate the new login.
        destination=active?live:ProfileFile(root,id);
        stamp=Stamp(destination);
        if(active && stamp=="") throw new InvalidDataException();
        if(File.Exists(live)){
            using var doc=JsonDocument.Parse(Read(live));
            if(doc.RootElement.TryGetProperty("tokens",out var t)&&t.ValueKind==JsonValueKind.Object &&
                t.TryGetProperty("account_id",out var a)&&Same(a.GetString(),account)){
                var claims=WorkspaceConflict.Metadata(live);
                if(Same(claims.Email,email)!=active) throw new InvalidDataException();
            }else if(active) throw new InvalidDataException();
        }
    }
    public byte[] Validate(string stage)
    {
        using var registry=JsonDocument.Parse(Read(Path.Combine(stage,"accounts.json")));
        var row=registry.RootElement.GetProperty("accounts").EnumerateArray().Single();
        if(!Same(row.GetProperty("email").GetString(),email)||!Same(row.GetProperty("accountID").GetString(),account)
            || (row.TryGetProperty("provider",out var provider)&&provider.GetString()!="codex"))
            throw new InvalidOperationException("邮箱或工作区不匹配，原登录未变。请重新登录并选择指定工作区。");
        var bytes=Read(ProfileFile(stage,row.GetProperty("id").GetGuid()));
        using var login=JsonDocument.Parse(bytes);
        var tokens=login.RootElement.GetProperty("tokens");
        if(!Same(tokens.GetProperty("account_id").GetString(),account) ||
            new[]{"access_token","id_token","refresh_token"}.Any(k=>string.IsNullOrWhiteSpace(tokens.GetProperty(k).GetString())))
            throw new InvalidDataException();
        return bytes;
    }
    public void Commit(byte[] verified,CancellationToken stop)
    {
        if(Lookup()!=(account,active)||stamp!=Stamp(destination))
            throw new IOException("登录状态已改变");
        stop.ThrowIfCancellationRequested();
        SecureFiles.AtomicWrite(destination,verified);
    }

    public static bool Required(AccountRow row)
    {
        if(row.Profile.IsAntigravity) return false;
        if(row.WorkspaceReverted) return true;
        var error=(row.UsageError+" "+row.SubscriptionView?.RefreshError).ToLowerInvariant();
        return new[]{"401","unauthorized","unauthenticated","not logged in","sign in again","log in again",
            "login required","login expired","token expired","token has expired","token_expired","invalid_grant",
            "refresh_token_reused","refresh token","session expired","please login","please sign in","重新登录","登录已过期","登录失效","未登录","需要登录"}
            .Any(error.Contains);
    }
}

