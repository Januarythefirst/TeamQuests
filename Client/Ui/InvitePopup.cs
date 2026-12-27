using TeamQuests.Client.Components;

namespace TeamQuests.Client.Ui;

/// <summary>收到组队邀请时用原版确认框弹「同意 / 拒绝」</summary>
internal static class InvitePopup
{
    public static void Show(InviteView inv)
    {
        var inviteId = inv.Id;
        UiPopups.ShowConfirm(
            Loc.T("组队邀请", "Squad invite"),
            Loc.F("{0} 邀请你加入小队", "{0} invited you to join their squad", inv.FromNickname),
            Loc.T("同意", "Accept"),
            () => TeamUiBehaviour.SubmitAction(() => ServerApi.Respond(inviteId, true), Loc.T("已加入小队", "Joined the squad")),
            Loc.T("拒绝", "Decline"),
            () => TeamUiBehaviour.SubmitAction(() => ServerApi.Respond(inviteId, false), null));

        Plugin.LogInfo($"[TeamQuests] 弹出组队邀请: {inv.FromNickname} ({inv.Id})");
    }
}
