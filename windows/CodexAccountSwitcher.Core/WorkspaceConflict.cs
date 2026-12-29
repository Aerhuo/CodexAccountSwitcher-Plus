using System.Text.Json;

namespace CodexAccountSwitcher.Core;

// Display-only hints. The Swift host remains the sole authority for binding logins.
public sealed record WorkspaceConflict(Guid? Origin, Guid Destination)
{
    public static bool Matches(string? message) =>
        message?.Contains("Codex switched workspace inside another account's sign-in", StringComparison.Ordinal) == true &&
        message.Contains("separate sign-in saved for this workspace", StringComparison.Ordinal);

    public static bool Confirmed(AccountSnapshot state) =>
        !state.IsMutating && !state.IsAddingAccount && state.ActiveIdentityConfirmed &&
        state.ActiveAccountID is Guid active && state.Accounts.Any(r =>
            !r.Profile.IsAntigravity && !r.WorkspaceReverted && r.Profile.Id == active);

    private static JsonDocument Read(string path)
    {
        SecureFiles.RejectLinks(path);
        using var stream = File.OpenRead(path);
        if (stream.Length is <= 0 or > 4194304) throw new InvalidDataException();
        return JsonDocument.Parse(stream);
    }

    internal static (string Selected, string Origin, string Email) Metadata(string path)
    {
        using var login = Read(path);
        var tokens = login.RootElement.GetProperty("tokens");
        var selected = tokens.GetProperty("account_id").GetString();
        var parts = tokens.GetProperty("id_token").GetString()!.Split('.');
        if (parts.Length != 3) throw new InvalidDataException();
        var payload = parts[1].Replace('-', '+').Replace('_', '/');
        using var claims = JsonDocument.Parse(Convert.FromBase64String(payload.PadRight((payload.Length + 3) / 4 * 4, '=')));
        var origin = claims.RootElement.GetProperty("https://api.openai.com/auth").GetProperty("chatgpt_account_id").GetString();
        var email = claims.RootElement.GetProperty("email").GetString();
        if (string.IsNullOrWhiteSpace(origin) || string.IsNullOrWhiteSpace(selected) || string.IsNullOrWhiteSpace(email))
            throw new InvalidDataException();
        return (selected, origin, email);
    }

    public static WorkspaceConflict? Inspect(string root, string home)
    {
        try
        {
            var live = Metadata(Path.Combine(home, "auth.json"));
            if (live.Selected == live.Origin) return null;
            using var registry = Read(Path.Combine(root, "accounts.json"));
            Guid? Find(string workspace) => registry.RootElement.GetProperty("accounts").EnumerateArray()
                .Where(r => (!r.TryGetProperty("provider", out var provider) || provider.GetString() == "codex") &&
                    r.TryGetProperty("email", out var mail) && string.Equals(mail.GetString(), live.Email, StringComparison.OrdinalIgnoreCase) &&
                    r.TryGetProperty("accountID", out var account) && account.GetString() == workspace)
                .Select(r => (Guid?)r.GetProperty("id").GetGuid()).SingleOrDefault();
            if (Find(live.Selected) is not Guid id) return null;
            var saved = Metadata(Path.Combine(root, "accounts", id.ToString("D").ToUpperInvariant(), "auth.json"));
            if (saved.Origin == live.Origin || saved.Selected != live.Selected ||
                !string.Equals(saved.Email, live.Email, StringComparison.OrdinalIgnoreCase)) return null;
            return new(Find(live.Origin), id);
        }
        catch (Exception) { return null; } // Missing or ambiguous evidence must never clear the host warning.
    }
}

