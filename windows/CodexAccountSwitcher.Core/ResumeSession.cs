using System.Text.Json;

namespace CodexAccountSwitcher.Core;

public sealed record ResumeSession(Guid Id, string Title, DateTimeOffset Updated)
{
    public override string ToString() => $"{Updated.LocalDateTime:MM-dd HH:mm}  {Title}  ·  {Id.ToString()[..8]}";

    static string Field(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
        && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    static StreamReader Open(string path) =>
        new(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));

    public static ResumeSession[] Recent(string home)
    {
        var rows = new Dictionary<Guid,ResumeSession>();
        using var index = Open(Path.Combine(home, "session_index.jsonl"));
        while (index.ReadLine() is { } line)
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (Guid.TryParse(Field(root,"id"),out var id) &&
                    DateTimeOffset.TryParse(Field(root,"updated_at"),out var date))
                    rows[id] = new(id, Field(root,"thread_name").ReplaceLineEndings(" "), date);
            }
            catch (JsonException) { } // index may be mid-append
        }
        return rows.Values.OrderByDescending(t => t.Updated).Take(100).ToArray();
    }

    public string Locate(string home)
    {
        var root = Path.Combine(home,"sessions");
        var mask = $"rollout-*-{Id:D}.jsonl";
        return Directory.EnumerateFiles(root,mask,SearchOption.AllDirectories).Single();
    }

    public record Status(string Directory, long Length, string Event, string? Interruption=null);
    public Status Inspect(string file)
    {
        SecureFiles.RejectLinks(file);
        using var reader = Open(file);
        long size = reader.BaseStream.Length;
        using var meta = JsonDocument.Parse(reader.ReadLine() ?? "");
        var header = meta.RootElement;
        var p = header.GetProperty("payload");
        var cwd = Field(p,"cwd");
        if (Field(header,"type") != "session_meta" || !Guid.TryParse(Field(p,"id"),out var id)
            || id != Id || !Path.IsPathFullyQualified(cwd) || cwd.StartsWith(@"\\") || !Directory.Exists(cwd))
            throw new InvalidDataException();

        // Never infer an interruption from message text. Read only a bounded tail.
        if (size > 512 * 1024)
        {
            reader.DiscardBufferedData();
            reader.BaseStream.Seek(-512 * 1024,SeekOrigin.End);
            reader.ReadLine();
        }
        string? interruption=null;
        var state = "unknown";
        while (reader.ReadLine() is { } line)
        {
            if (!line.Contains("event_msg", StringComparison.Ordinal)) continue;
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (Field(root,"type") != "event_msg") continue;
            var payload = root.GetProperty("payload");
            var kind = Field(payload,"type");
            if (kind is "task_started" or "turn_started" or "user_message") state = "active";
            if (kind is "task_complete" or "turn_complete" or "turn_aborted") state = "ended";
            if (kind == "error")
            {
                var message = Field(payload,"message");
                state = Field(payload,"codex_error_info") is "usage_limit_exceeded" or "usageLimitExceeded"
                    || message.Contains("hit your usage limit",StringComparison.OrdinalIgnoreCase)
                    || message.Contains("usage limit reached",StringComparison.OrdinalIgnoreCase)
                    ? "quota" : "other";
                interruption=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(line)));
            }
        }
        if (reader.BaseStream.Length != size) throw new IOException();
        return new(cwd,size,state,state=="quota"?interruption:null);
    }
}
