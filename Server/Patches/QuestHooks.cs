using System.Reflection;
using HarmonyLib;
using SPTarkov.Server.Core.Controllers;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Profile;
using SPTarkov.Server.Core.Services.InRaid;

namespace TeamQuests;

/// <summary>
/// 任务钩子（Harmony 直接 Patch）。
/// 注意：SPT 5.0 的 AbstractPatch + [Injectable] 不会自动启用（2026-12-24 实测确认），
/// 所以这里用 Harmony 直打「前缀快照 → 原方法 → 后缀 diff 镜像」，参数按名绑定（方法名/参数名取自 SPT 5.0 DLL）。
/// </summary>
public static class QuestHooks
{
    private static TeamQuestService? _service;
    private static Harmony? _harmony;

    public static int Applied { get; private set; }
    public static int Failed { get; private set; }

    public static void Apply(TeamQuestService service)
    {
        _service = service;
        _harmony ??= new Harmony("com.january.teamquests");
        Applied = 0;
        Failed = 0;

        // QuestController（参数名以 SPT 5.0 反编译签名为准）
        Hook(typeof(QuestController), "AcceptQuest", nameof(AcceptQuestPrefix), nameof(AcceptQuestPostfix));
        Hook(typeof(QuestController), "HandoverQuest", nameof(HandoverQuestPrefix), nameof(HandoverQuestPostfix));
        Hook(typeof(QuestController), "CompleteQuest", nameof(CompleteQuestPrefix), nameof(CompleteQuestPostfix));
        Hook(typeof(QuestController), "CompleteStoryQuest", nameof(CompleteStoryQuestPrefix), nameof(CompleteStoryQuestPostfix));
        Hook(typeof(QuestController), "FailQuest", nameof(FailQuestPrefix), nameof(FailQuestPostfix));
        Hook(typeof(QuestController), "FailStoryQuest", nameof(FailStoryQuestPrefix), nameof(FailStoryQuestPostfix));

        // 退房结算：PMC（客户端上报的局内进度合并 / 局内完成任务自动结算）与 Scav→PMC 进度迁移
        Hook(typeof(LocationLifecycleService), "HandlePostRaidPmc", nameof(PostRaidPmcPrefix), nameof(PostRaidPmcPostfix));
        Hook(typeof(LocationLifecycleService), "MigrateScavQuestProgressToPmcProfile", nameof(ScavMigratePrefix), nameof(ScavMigratePostfix));

        // 商人对话进度保存（对话 SetVariable → pmc.Variables）：全同步模式下镜像对话/全局变量
        Hook(typeof(InventoryController), "SetDialogueProgress", nameof(SetDialogueProgressPrefix), nameof(SetDialogueProgressPostfix));
    }

    private static void Hook(Type type, string methodName, string prefixName, string postfixName)
    {
        try
        {
            var target = AccessTools.Method(type, methodName);
            if (target == null)
            {
                Failed++;
                return;
            }

            _harmony!.Patch(
                target,
                prefix: prefixName != null ? new HarmonyMethod(typeof(QuestHooks), prefixName) : null,
                postfix: postfixName != null ? new HarmonyMethod(typeof(QuestHooks), postfixName) : null);
            Applied++;
        }
        catch
        {
            Failed++;
        }
    }

    // ---- QuestController.AcceptQuest(PmcData pmcData, AcceptQuestRequestData acceptedQuest, MongoId sessionID)
    public static void AcceptQuestPrefix(PmcData pmcData, MongoId sessionID)
        => _service?.Snapshot(sessionID.ToString(), pmcData);
    public static void AcceptQuestPostfix(PmcData pmcData, MongoId sessionID)
        => _service?.Sync(sessionID.ToString(), pmcData);

    // ---- QuestController.HandoverQuest(PmcData pmcData, HandoverQuestRequestData request, MongoId sessionID)
    public static void HandoverQuestPrefix(PmcData pmcData, MongoId sessionID)
        => _service?.Snapshot(sessionID.ToString(), pmcData);
    public static void HandoverQuestPostfix(PmcData pmcData, MongoId sessionID)
        => _service?.Sync(sessionID.ToString(), pmcData);

    // ---- QuestController.CompleteQuest(PmcData pmcData, CompleteQuestRequestData request, MongoId sessionId)
    public static void CompleteQuestPrefix(PmcData pmcData, MongoId sessionId)
        => _service?.Snapshot(sessionId.ToString(), pmcData);
    public static void CompleteQuestPostfix(PmcData pmcData, MongoId sessionId)
        => _service?.Sync(sessionId.ToString(), pmcData);

    // ---- QuestController.CompleteStoryQuest(MongoId sessionId, CompleteStoryQuestRequest request)
    public static void CompleteStoryQuestPrefix(MongoId sessionId)
        => _service?.SnapshotBySession(sessionId);
    public static void CompleteStoryQuestPostfix(MongoId sessionId)
        => _service?.SyncBySession(sessionId);

    // ---- QuestController.FailQuest(PmcData pmcData, FailQuestRequestData request, MongoId sessionID, ItemEventRouterResponse output)
    public static void FailQuestPrefix(PmcData pmcData, MongoId sessionID)
        => _service?.Snapshot(sessionID.ToString(), pmcData);
    public static void FailQuestPostfix(PmcData pmcData, MongoId sessionID)
        => _service?.Sync(sessionID.ToString(), pmcData);

    // ---- QuestController.FailStoryQuest(MongoId sessionId, FailStoryQuestRequest request)
    public static void FailStoryQuestPrefix(MongoId sessionId)
        => _service?.SnapshotBySession(sessionId);
    public static void FailStoryQuestPostfix(MongoId sessionId)
        => _service?.SyncBySession(sessionId);

    // ---- LocationLifecycleService.HandlePostRaidPmc(MongoId sessionId, SptProfile fullServerProfile, ...)
    public static void PostRaidPmcPrefix(MongoId sessionId, SptProfile fullServerProfile)
        => _service?.Snapshot(sessionId.ToString(), fullServerProfile?.CharacterData?.PmcData);
    public static void PostRaidPmcPostfix(MongoId sessionId, SptProfile fullServerProfile)
        => _service?.SyncAfterRaid(sessionId.ToString(), fullServerProfile?.CharacterData?.PmcData);

    // ---- LocationLifecycleService.MigrateScavQuestProgressToPmcProfile(PmcData scavProfile, PmcData pmcProfile)
    public static void ScavMigratePrefix(PmcData pmcProfile)
        => _service?.SnapshotByPmc(pmcProfile);
    public static void ScavMigratePostfix(PmcData scavProfile, PmcData pmcProfile)
        => _service?.SyncAfterScavMigration(scavProfile, pmcProfile);

    // ---- InventoryController.SetDialogueProgress(PmcData pmcData, SaveDialogueStateRequest request, MongoId sessionId, ItemEventRouterResponse output)
    public static void SetDialogueProgressPrefix(PmcData pmcData, MongoId sessionId)
        => _service?.Snapshot(sessionId.ToString(), pmcData);
    public static void SetDialogueProgressPostfix(PmcData pmcData, MongoId sessionId)
        => _service?.Sync(sessionId.ToString(), pmcData);
}
