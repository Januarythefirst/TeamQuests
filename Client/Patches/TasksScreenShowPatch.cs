using System;
using System.Reflection;
using EFT.UI;
using HarmonyLib;
using SPTushonka.Reflection.Patching;
using TeamQuests.Client.Ui;

namespace TeamQuests.Client.Patches;

/// <summary>任务页每次打开时：确保「小队」页签和面板存在（幂等）</summary>
public class TasksScreenShowPatch : ModulePatch
{
    protected override MethodBase GetTargetMethod()
    {
        // TasksScreen.Show(InventoryController, QuestController, IEftSession, NotesManager, InventoryScreenController, ItemContext)
        return AccessTools.FirstMethod(
            typeof(TasksScreen),
            x => x.Name == "Show" && x.GetParameters().Length == 6);
    }

    [PatchPostfix]
    public static void Postfix(TasksScreen __instance)
    {
        try
        {
            TeamTab.Ensure(__instance);
        }
        catch (Exception ex)
        {
            Plugin.LogError($"[TeamQuests] TasksScreen.Show 补丁异常: {ex}");
        }
    }
}
