using System;
using System.Collections.Generic;

namespace TeamQuests.Client;

/// <summary>界面文案本地化：按游戏当前语言（EFT.LocalizationManager.Culture，如 en / ch）在中文/英文间切换</summary>
internal static class Loc
{
    private static int _lastLogged = -1;

    public static bool IsChinese
    {
        get
        {
            string culture = null;
            try
            {
                var lm = EFT.LocalizationManager.Instance;
                culture = lm != null ? lm.Culture : null;
                if (!string.IsNullOrEmpty(culture))
                {
                    var c = culture.ToLowerInvariant();
                    var zh = c == "ch" || c.StartsWith("zh");
                    LogLanguage(zh, culture);
                    return zh;
                }
            }
            catch { }

            bool zhOs;
            try
            {
                var sl = UnityEngine.Application.systemLanguage;
                zhOs = sl == UnityEngine.SystemLanguage.Chinese
                    || sl == UnityEngine.SystemLanguage.ChineseSimplified
                    || sl == UnityEngine.SystemLanguage.ChineseTraditional;
            }
            catch
            {
                zhOs = false;
            }
            LogLanguage(zhOs, "systemLanguage");
            return zhOs;
        }
    }

    private static void LogLanguage(bool zh, string source)
    {
        var v = zh ? 1 : 0;
        if (_lastLogged == v) return;
        _lastLogged = v;
        try { Plugin.LogInfo($"[TeamQuests] 界面语言: {(zh ? "中文" : "English")}（{source}）"); } catch { }
    }

    public static string T(string zh, string en) => IsChinese ? zh : en;

    public static string F(string zhFormat, string enFormat, params object[] args)
        => string.Format(IsChinese ? zhFormat : enFormat, args);

    private static readonly Dictionary<string, (string Zh, string En)> Errors = new()
    {
        ["bad_request"] = ("参数错误", "Invalid request"),
        ["missing_target"] = ("缺少目标", "Missing target"),
        ["target_not_found"] = ("目标档案不存在", "Target profile does not exist"),
        ["missing_invite_id"] = ("缺少邀请 id", "Missing invite id"),
        ["self_invite"] = ("不能邀请自己", "You cannot invite yourself"),
        ["target_in_team"] = ("对方已经在小队里", "That player is already in your squad"),
        ["target_in_other_team"] = ("对方已加入其他小队", "That player is already in another squad"),
        ["invite_expired"] = ("邀请已失效", "The invite is no longer valid"),
        ["invite_not_yours"] = ("这条邀请不是发给你的", "This invite was not sent to you"),
        ["already_in_team"] = ("你已在小队中", "You are already in a squad"),
        ["inviter_missing"] = ("邀请人档案不存在", "The inviter's profile no longer exists"),
        ["not_in_team"] = ("你不在小队中", "You are not in a squad"),
        ["leader_only_kick"] = ("只有队长可以移出成员", "Only the leader can kick members"),
        ["cannot_kick_self"] = ("不能移出自己（退出请用退出小队）", "You cannot kick yourself (use Leave Squad instead)"),
        ["target_not_in_team"] = ("对方不在小队中", "That player is not in your squad"),
        ["no_pending_choice"] = ("没有待处理的退队选择", "You have no pending leave choice"),
        ["leader_only_mode"] = ("只有队长可以切换同步模式", "Only the leader can change the sync mode"),
    };

    /// <summary>服务端错误码 → 本地化文本；未知内容原样返回（兼容直接带文本的旧服务端）</summary>
    public static string Error(string code)
    {
        if (string.IsNullOrEmpty(code)) return T("操作失败", "Operation failed");
        return Errors.TryGetValue(code, out var e) ? (IsChinese ? e.Zh : e.En) : code;
    }
}
