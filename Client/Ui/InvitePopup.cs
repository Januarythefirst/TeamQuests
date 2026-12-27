using TeamQuests.Client.Components;

namespace TeamQuests.Client.Ui;

/// <summary>收到组队邀请时用原版确认框弹「同意 / 拒绝」</summary>
internal static class InvitePopup
{
    public static void Show(InviteView inv)
    {
        var inviteId = inv.Id;
        UiPopups.ShowConfirm(
            "组队邀请",
            $"{inv.FromNickname} 邀请你加入小队",
            "同意",
            () => TeamUiBehaviour.SubmitAction(() => ServerApi.Respond(inviteId, true), "已加入小队"),
            "拒绝",
            () => TeamUiBehaviour.SubmitAction(() => ServerApi.Respond(inviteId, false), null));

        Plugin.LogInfo($"[TeamQuests] 弹出组队邀请: {inv.FromNickname} ({inv.Id})");
    }
}
