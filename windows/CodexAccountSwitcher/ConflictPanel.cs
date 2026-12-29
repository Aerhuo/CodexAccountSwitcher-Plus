using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CodexAccountSwitcher.Core;

namespace CodexAccountSwitcher;

public sealed partial class MainWindow
{
    private WorkspaceConflict? conflictHint;
    private bool probingConflict;
    private bool collapsedConflict;
    private DateTimeOffset retryAfter;
    private DateTimeOffset checkedAt;
    private readonly DispatcherTimer conflictTimer = new() { Interval = TimeSpan.FromSeconds(10) };

    private bool HostConflict => WorkspaceConflict.Matches(State.Error);
    private bool HasConflict => (HostConflict || conflictHint != null) && !WorkspaceConflict.Confirmed(State);

    private void WatchConflict()
    {
        if (stopping || State.IsMutating || State.IsAddingAccount) return;
        if (WorkspaceConflict.Confirmed(State) || (State.ActiveIdentityConfirmed && !HostConflict))
        {
            conflictHint = null;
            collapsedConflict = false;
            retryAfter = checkedAt = default;
            conflictTimer.Stop();
            return;
        }
        if (conflictTimer.IsEnabled || !IsVisible) return;
        conflictTimer.Start();
        _ = RecheckConflict(false);
    }

    private async Task RecheckConflict(bool manual)
    {
        if (probingConflict || stopping || IsBusy || State.IsAddingAccount || runningWarm || !IsVisible) return;
        probingConflict = true;
        var owner = client;
        var prior = conflictHint;
        var hadConflict = HasConflict;
        try
        {
            var home = Environment.GetEnvironmentVariable("CODEX_HOME") ??
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
            var hint = await Task.Run(() => WorkspaceConflict.Inspect(dataPath, home));
            if (stopping || owner != client || IsBusy || State.IsAddingAccount || WorkspaceConflict.Confirmed(State)) return;
            if (hint != null && hint != prior) collapsedConflict = false;
            conflictHint = hint ?? prior;
            checkedAt = clock();
            // A normal refresh rechecks the binding. Never register, switch, or delete a profile here.
            if (!runningWarm && !finding && (manual || (hadConflict && hint == null && clock() >= retryAfter)))
            {
                retryAfter = clock().AddMinutes(1);
                await Run("refresh");
            }
        }
        finally
        {
            probingConflict = false;
            if (!stopping && (manual || conflictHint != prior || hadConflict)) OnExternalChanged();
        }
    }

    private void ConflictPanel(StackPanel body)
    {
        string Title(Guid? id, string fallback) =>
            id is Guid key && spaceNames.TryGetValue(key, out var space) && !string.IsNullOrWhiteSpace(space.Title)
                ? "「" + space.Title + "」" : fallback;
        var origin = Title(conflictHint?.Origin, "最初登录的工作区");
        var selected = Title(conflictHint?.Destination, "当前工作区");
        var panel = new StackPanel { Margin = new Thickness(14, 8, 14, 8) };
        var title = Text("工作区登录冲突 · 已保留两份登录", 12, bold:true);
        title.Foreground = B("Warning");
        panel.Children.Add(Pair(title, Button(collapsedConflict ? "详情" : "收起", () => {
            collapsedConflict = !collapsedConflict; Render(true);
        })));
        if (!collapsedConflict)
        {
            var note = Text($"Codex 正在用另一份登录访问{selected}。请在 Codex 的工作区菜单切回{origin}，等这里自动确认后，再用切号器切换。无需删除账号。", 12);
            note.TextWrapping = TextWrapping.Wrap;
            note.Margin = new Thickness(0, 4, 0, 6);
            panel.Children.Add(note);
            var check = Button("重新核对", () => _ = RecheckConflict(true));
            check.IsEnabled &= !probingConflict && !runningWarm && !finding && !State.IsAddingAccount;
            panel.Children.Add(Pair(Text(checkedAt == default ? "等待核对" : $"上次核对 {checkedAt.ToLocalTime():HH:mm:ss}",11,muted:true), check));
        }
        body.Children.Add(panel);
        body.Children.Add(Rule());
    }
}


