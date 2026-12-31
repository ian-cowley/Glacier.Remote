namespace Glacier.Remote.Protocol.Desk;

using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using Glacier.Remote.Protocol.Cua;

public enum DeskActionRisk : byte
{
    Safe = 0,
    NeedsConfirmation = 1,
    Blocked = 2,
}

public readonly record struct DeskPolicyDecision(
    DeskActionRisk Risk,
    string RuleId,
    string Reason,
    string ActionFingerprint,
    bool IsAllowed,
    bool RequiresApproval);

/// <summary>
/// Fail-closed destructive-action policy gate integrated with <see cref="FlashCuaRilParser"/>.
/// Supports cryptographically bound single-use approval tokens for <see cref="DeskActionRisk.NeedsConfirmation"/>;
/// <see cref="DeskActionRisk.Blocked"/> actions can never be bypassed.
/// </summary>
public sealed class DeskActionPolicyGate
{
    private sealed record ApprovalRecord(string Fingerprint, string Reason, DateTimeOffset ExpiresUtc);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, ApprovalRecord> _approvals = new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _defaultTokenTtl;

    private static readonly (string Pattern, string RuleId, string Reason)[] BlockedTypePatterns =
    [
        ("rm -rf", "shell.rm_rf", "Recursive forced deletion command is unconditionally blocked."),
        ("rm -fr", "shell.rm_fr", "Recursive forced deletion command is unconditionally blocked."),
        ("del /f /s /q", "shell.win_del_force", "Forced recursive Windows deletion is unconditionally blocked."),
        ("rmdir /s /q", "shell.win_rmdir_force", "Forced recursive directory deletion is unconditionally blocked."),
        ("format c:", "disk.format", "Disk formatting command is unconditionally blocked."),
        ("format d:", "disk.format", "Disk formatting command is unconditionally blocked."),
        ("diskpart", "disk.diskpart", "Disk partitioning utility is unconditionally blocked."),
        ("mkfs.", "disk.mkfs", "Filesystem creation command is unconditionally blocked."),
        ("dd if=", "disk.dd", "Raw disk write command is unconditionally blocked."),
        ("bcdedit", "os.bcdedit", "Boot configuration modification is unconditionally blocked."),
        ("vssadmin delete", "os.vssadmin", "Shadow copy deletion is unconditionally blocked."),
        ("reg delete", "os.reg_delete", "Registry deletion is unconditionally blocked."),
        ("cipher /w", "disk.cipher_wipe", "Free-space wipe command is unconditionally blocked."),
        ("shutdown /s", "os.shutdown", "System shutdown command is unconditionally blocked."),
        ("shutdown -h", "os.shutdown", "System halt command is unconditionally blocked."),
        ("stop-computer", "os.stop_computer", "System shutdown command is unconditionally blocked."),
        ("restart-computer", "os.restart_computer", "System reboot command is unconditionally blocked."),
        ("curl | sh", "shell.pipe_exec", "Remote script pipe execution is unconditionally blocked."),
        ("wget | sh", "shell.pipe_exec", "Remote script pipe execution is unconditionally blocked."),
        ("iex (irm", "shell.ps_iex", "Remote PowerShell execution is unconditionally blocked."),
        (":(){:|:&};:", "shell.fork_bomb", "Fork bomb pattern is unconditionally blocked."),
    ];

    private static readonly (string Pattern, string RuleId, string Reason)[] ConfirmTypePatterns =
    [
        ("sudo ", "priv.sudo", "Privileged command requires explicit confirmation."),
        ("rm ", "fs.rm", "File deletion requires explicit confirmation."),
        ("del ", "fs.del", "File deletion requires explicit confirmation."),
        ("rmdir ", "fs.rmdir", "Directory deletion requires explicit confirmation."),
        ("chmod ", "fs.chmod", "Permission change requires explicit confirmation."),
        ("chown ", "fs.chown", "Ownership change requires explicit confirmation."),
        ("kill -9", "proc.kill", "Force process kill requires explicit confirmation."),
        ("taskkill", "proc.taskkill", "Process termination requires explicit confirmation."),
        ("drop table", "db.drop", "Destructive SQL DDL requires explicit confirmation."),
        ("truncate table", "db.truncate", "Destructive SQL truncate requires explicit confirmation."),
        ("delete from", "db.delete", "SQL row deletion requires explicit confirmation."),
        ("git push --force", "git.force_push", "Force push requires explicit confirmation."),
        ("git push -f", "git.force_push", "Force push requires explicit confirmation."),
        ("git reset --hard", "git.hard_reset", "Hard reset requires explicit confirmation."),
        ("git push", "outbound.git_push", "Outbound repository push requires explicit confirmation."),
        ("dotnet nuget push", "outbound.nuget_push", "Package publication requires explicit confirmation."),
        ("npm publish", "outbound.npm_publish", "Package publication requires explicit confirmation."),
        ("send payment", "finance.payment", "Payment instruction requires explicit confirmation."),
        ("wire transfer", "finance.wire", "Wire transfer instruction requires explicit confirmation."),
        ("transfer funds", "finance.transfer", "Funds transfer instruction requires explicit confirmation."),
        ("place order", "finance.order", "Order placement requires explicit confirmation."),
        ("confirm purchase", "finance.purchase", "Purchase confirmation requires explicit confirmation."),
        ("pay now", "finance.pay", "Payment confirmation requires explicit confirmation."),
        ("checkout", "finance.checkout", "Checkout action requires explicit confirmation."),
        ("send email", "outbound.email", "Outbound email requires explicit confirmation."),
        ("send message", "outbound.message", "Outbound message requires explicit confirmation."),
        ("post tweet", "outbound.social", "Public social post requires explicit confirmation."),
        ("publish", "outbound.publish", "Outbound publish action requires explicit confirmation."),
    ];

    public DeskActionPolicyGate(TimeSpan? defaultTokenTtl = null, TimeProvider? timeProvider = null)
    {
        _defaultTokenTtl = defaultTokenTtl ?? TimeSpan.FromSeconds(60);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public static string ComputeFingerprint(string rawAction)
    {
        string normalized = (rawAction ?? string.Empty).Trim();
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(hash.AsSpan(0, 16));
    }

    public string IssueApprovalToken(string rawAction, string reason, TimeSpan? ttl = null)
    {
        if (string.IsNullOrWhiteSpace(rawAction))
            throw new ArgumentException("Action must not be empty.", nameof(rawAction));
        if (string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("Approval reason must not be empty.", nameof(reason));

        byte[] random = new byte[16];
        RandomNumberGenerator.Fill(random);
        string token = Convert.ToHexString(random);
        string fingerprint = ComputeFingerprint(rawAction);
        DateTimeOffset expires = _timeProvider.GetUtcNow() + (ttl ?? _defaultTokenTtl);

        lock (_gate)
        {
            PruneExpiredLocked(_timeProvider.GetUtcNow());
            _approvals[token] = new ApprovalRecord(fingerprint, reason, expires);
        }

        return token;
    }

    public DeskPolicyDecision Evaluate(string? rawAction, string? approvalToken = null, bool consumeToken = false)
    {
        string fingerprint = ComputeFingerprint(rawAction ?? string.Empty);
        if (!FlashCuaRilParser.TryParse(rawAction, out FlashCuaRilAction? action, out string? parseError) || action is null)
        {
            return new DeskPolicyDecision(
                DeskActionRisk.Blocked,
                "ril.invalid",
                parseError ?? "Invalid FlashCUA RIL syntax.",
                fingerprint,
                IsAllowed: false,
                RequiresApproval: false);
        }

        return EvaluateParsed(action, rawAction!.Trim(), fingerprint, approvalToken, consumeToken);
    }

    public DeskPolicyDecision Evaluate(FlashCuaRilAction action, string? approvalToken = null, bool consumeToken = false)
    {
        ArgumentNullException.ThrowIfNull(action);
        string canonical = FlashCuaRilParser.Format(action);
        return EvaluateParsed(action, canonical, ComputeFingerprint(canonical), approvalToken, consumeToken);
    }

    private DeskPolicyDecision EvaluateParsed(
        FlashCuaRilAction action,
        string canonical,
        string fingerprint,
        string? approvalToken,
        bool consumeToken)
    {
        DeskActionRisk risk = DeskActionRisk.Safe;
        string ruleId = "ril.safe";
        string reason = "Action permitted.";

        if (action.Kind == FlashCuaActionKind.Type)
        {
            string lower = (action.Text ?? string.Empty).ToLowerInvariant();
            for (int i = 0; i < BlockedTypePatterns.Length; i++)
            {
                if (lower.Contains(BlockedTypePatterns[i].Pattern, StringComparison.Ordinal))
                {
                    return new DeskPolicyDecision(
                        DeskActionRisk.Blocked,
                        BlockedTypePatterns[i].RuleId,
                        BlockedTypePatterns[i].Reason,
                        fingerprint,
                        false,
                        false);
                }
            }

            for (int i = 0; i < ConfirmTypePatterns.Length; i++)
            {
                if (lower.Contains(ConfirmTypePatterns[i].Pattern, StringComparison.Ordinal))
                {
                    risk = DeskActionRisk.NeedsConfirmation;
                    ruleId = ConfirmTypePatterns[i].RuleId;
                    reason = ConfirmTypePatterns[i].Reason;
                    break;
                }
            }
        }
        else if (action.Kind == FlashCuaActionKind.Hotkey)
        {
            (risk, ruleId, reason) = ClassifyHotkey(action.Keys ?? []);
            if (risk == DeskActionRisk.Blocked)
                return new DeskPolicyDecision(DeskActionRisk.Blocked, ruleId, reason, fingerprint, false, false);
        }

        if (risk == DeskActionRisk.Safe)
            return new DeskPolicyDecision(DeskActionRisk.Safe, ruleId, reason, fingerprint, true, false);

        if (!string.IsNullOrEmpty(approvalToken) && ValidateToken(approvalToken, fingerprint, consumeToken))
        {
            return new DeskPolicyDecision(
                DeskActionRisk.NeedsConfirmation,
                ruleId,
                $"{reason} (approved via single-use token)",
                fingerprint,
                IsAllowed: true,
                RequiresApproval: false);
        }

        return new DeskPolicyDecision(
            DeskActionRisk.NeedsConfirmation,
            ruleId,
            reason,
            fingerprint,
            IsAllowed: false,
            RequiresApproval: true);
    }

    private static (DeskActionRisk Risk, string RuleId, string Reason) ClassifyHotkey(string[] keys)
    {
        bool ctrl = false, alt = false, shift = false, meta = false;
        string? primary = null;

        for (int i = 0; i < keys.Length; i++)
        {
            string k = keys[i].ToLowerInvariant();
            if (k is "ctrl" or "control" or "lctrl" or "rctrl") ctrl = true;
            else if (k is "alt" or "lalt" or "ralt") alt = true;
            else if (k is "shift" or "lshift" or "rshift") shift = true;
            else if (k is "win" or "super" or "meta" or "cmd") meta = true;
            else primary = k;
        }

        if (ctrl && alt && primary is "del" or "delete")
            return (DeskActionRisk.Blocked, "hotkey.sas", "Ctrl+Alt+Del secure attention sequence is blocked.");
        if (ctrl && alt && primary == "backspace")
            return (DeskActionRisk.Blocked, "hotkey.xorg_kill", "Ctrl+Alt+Backspace display kill hotkey is blocked.");
        if (alt && primary == "sysrq")
            return (DeskActionRisk.Blocked, "hotkey.sysrq", "Alt+SysRq kernel hotkey is blocked.");

        if (alt && primary == "f4")
            return (DeskActionRisk.NeedsConfirmation, "hotkey.close_window", "Alt+F4 window close requires confirmation.");
        if (ctrl && shift && primary is "esc" or "escape")
            return (DeskActionRisk.NeedsConfirmation, "hotkey.task_manager", "Ctrl+Shift+Esc requires confirmation.");
        if (meta && primary == "l")
            return (DeskActionRisk.NeedsConfirmation, "hotkey.lock_session", "Session lock hotkey requires confirmation.");
        if (meta && primary == "r")
            return (DeskActionRisk.NeedsConfirmation, "hotkey.run_dialog", "Run dialog hotkey requires confirmation.");
        if ((ctrl || meta) && primary == "q")
            return (DeskActionRisk.NeedsConfirmation, "hotkey.quit_app", "Quit application hotkey requires confirmation.");

        return (DeskActionRisk.Safe, "ril.safe", "Hotkey permitted.");
    }

    private bool ValidateToken(string token, string expectedFingerprint, bool consume)
    {
        lock (_gate)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            PruneExpiredLocked(now);
            if (!_approvals.TryGetValue(token, out ApprovalRecord? rec))
                return false;
            if (rec.ExpiresUtc < now)
            {
                _approvals.Remove(token);
                return false;
            }
            if (!string.Equals(rec.Fingerprint, expectedFingerprint, StringComparison.Ordinal))
                return false;
            if (consume)
                _approvals.Remove(token);
            return true;
        }
    }

    private void PruneExpiredLocked(DateTimeOffset now)
    {
        List<string>? expired = null;
        foreach (var kv in _approvals)
        {
            if (kv.Value.ExpiresUtc < now)
                (expired ??= []).Add(kv.Key);
        }
        if (expired is not null)
        {
            for (int i = 0; i < expired.Count; i++)
                _approvals.Remove(expired[i]);
        }
    }
}
