using System;
using Comfort.Common;
using EFT.UI;
using Il2CppInterop.Runtime;

namespace TeamQuests.Client.Ui;

/// <summary>原版确认弹窗（PreloaderUI.ShowMessageScreen + MessageButton）的通用封装</summary>
internal static class UiPopups
{
    public static void ShowConfirm(string title, string message, string primaryLabel, Action onPrimary,
        string secondaryLabel, Action onSecondary, bool allowDismiss = true)
    {
        try
        {
            var preloader = Singleton<PreloaderUI>.Instance;
            if (preloader == null) return;

            var primary = new MessageButton(primaryLabel, ToAction(onPrimary), true);

            Il2CppSystem.Nullable<MessageButton> secondary = null;
            if (!string.IsNullOrEmpty(secondaryLabel))
            {
                var sb = new MessageButton(secondaryLabel, ToAction(onSecondary), true);
                secondary = new Il2CppSystem.Nullable<MessageButton>(sb);
            }

            preloader.ShowMessageScreen(title, message, primary, secondary, allowDismiss);
        }
        catch (Exception ex)
        {
            Plugin.LogError($"[TeamQuests] 弹窗失败: {ex}");
        }
    }

    private static Il2CppSystem.Action ToAction(Action action)
        => DelegateSupport.ConvertDelegate<Il2CppSystem.Action>(new Action(() =>
        {
            try { action?.Invoke(); }
            catch (Exception ex) { Plugin.LogError($"[TeamQuests] 弹窗按钮回调异常: {ex}"); }
        }));
}
