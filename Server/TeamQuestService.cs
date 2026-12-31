using System.Reflection;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Controllers;
using SPTarkov.Server.Core.Helpers.Profile;
using SPTarkov.Server.Core.Helpers.Quest;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Profile;
using SPTarkov.Server.Core.Models.Eft.Quests;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Routers;

namespace TeamQuests;

/// <summary>
/// 队伍任务共享核心：
/// 在玩家任务数据被修改的方法上做「前后快照 → diff → 镜像到队友档案」。
/// - 计数类（击杀/访问/上交条件）：按 max(队友当前, 发起者新值) 镜像（幂等，A杀+1/B杀+1 累加）
/// - completedConditions：新增项并入队友
/// - 接任务（→Started）：队友可见该任务则自动接下；新接的一方回填队伍已有进度
/// - 完成（→Success）：队友走同样的完成流程（拿自己的奖励）
/// - 失败/过期（→Fail/Expired）：队友同任务一并失败
/// - 主线（IsStoryQuest）走 CompleteStoryQuest / FailStoryQuest，保持章节推进一致
/// </summary>
[Injectable(InjectionType.Singleton)]
public class TeamQuestService
{
    private readonly ISptLogger<TeamQuestService> _logger;
    private readonly QuestController _questController;
    private readonly QuestHelper _questHelper;
    private readonly ProfileHelper _profileHelper;
    private readonly TemplateTable _templateTable;
    private readonly EventOutputHolder _eventOutput;
    private readonly TeamRegistry _registry;
    private readonly QuestClassifier _classifier;
    private readonly EndingController _endingController;

    private readonly MethodInfo _updateCounterMethod;
    private readonly MethodInfo _updateQuestStateMethod;
    private readonly Dictionary<string, string> _conditionToQuest = new();
    private bool _conditionMapBuilt;
    private readonly bool _enabled;
    private readonly bool _log;

    // 前缀存快照 → 后缀取快照做 diff（同一线程同步调用链内有效）。
    // _depth 处理嵌套钩子（如 CompleteStoryQuest 内部调用 CompleteQuest）：只在最外层做快照与同步。
    [ThreadStatic] private static ProfileSnap? _pendingSnap;
    [ThreadStatic] private static string? _pendingSession;
    [ThreadStatic] private static int _depth;
    // 镜像过程中我们自己在调用 QuestController 的方法，禁止再次触发镜像
    [ThreadStatic] private static bool _mirroring;

    public TeamQuestService(
        ISptLogger<TeamQuestService> logger,
        QuestController questController,
        QuestHelper questHelper,
        ProfileHelper profileHelper,
        TemplateTable templateTable,
        EventOutputHolder eventOutput,
        TeamRegistry registry,
        QuestClassifier classifier,
        EndingController endingController)
    {
        _logger = logger;
        _questController = questController;
        _questHelper = questHelper;
        _profileHelper = profileHelper;
        _templateTable = templateTable;
        _eventOutput = eventOutput;
        _registry = registry;
        _classifier = classifier;
        _endingController = endingController;

        _enabled = registry.Enabled;
        _log = registry.LogSync;

        _updateCounterMethod = typeof(QuestController).GetMethod(
            "UpdateProfileTaskConditionCounterValue",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingMethodException("QuestController.UpdateProfileTaskConditionCounterValue not found");

        _updateQuestStateMethod = typeof(QuestHelper).GetMethod(
            "UpdateQuestState",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            ?? throw new MissingMethodException("QuestHelper.UpdateQuestState not found");
    }

    public void Initialize()
    {
        if (!_enabled)
        {
            _logger.Info("[TeamQuests] 配置中已禁用（config.json enabled=false）", null);
            return;
        }

        _logger.Info($"[TeamQuests] 已加载，队伍数: {_registry.TeamCount}，成员条目: {_registry.MemberCount}", null);
    }

    public bool IsTeamMember(string sessionId)
        => _enabled && !string.IsNullOrEmpty(sessionId) && _registry.GetTeamMembers(sessionId) != null;

    /// <summary>该玩家所在小队是否处于「全同步」模式（对话类任务与对话变量也跟队长；默认个人对话）</summary>
    private bool IsFullSync(string sessionId)
        => _registry.GetTeamOf(sessionId)?.FullSync == true;

    // ================= 补丁调用入口 =================

    public void Snapshot(string sessionId, PmcData? pmcData)
    {
        if (!_enabled || _mirroring || pmcData == null) return;
        if (string.IsNullOrEmpty(sessionId) || !IsTeamMember(sessionId)) return;

        if (_depth++ == 0)
        {
            _pendingSnap = TakeSnapshot(pmcData);
            _pendingSession = sessionId;
        }
    }

    public void Sync(string sessionId, PmcData? pmcData)
    {
        if (!_enabled || _mirroring || pmcData == null) return;
        if (string.IsNullOrEmpty(sessionId) || !IsTeamMember(sessionId)) return;
        if (_depth <= 0) return;
        if (--_depth > 0) return;

        if (_pendingSnap == null || !string.Equals(_pendingSession, sessionId, StringComparison.OrdinalIgnoreCase))
        {
            _pendingSnap = null;
            _pendingSession = null;
            return;
        }

        var before = _pendingSnap;
        _pendingSnap = null;
        _pendingSession = null;

        var after = TakeSnapshot(pmcData);
        var diff = ComputeDiff(before, after, IsFullSync(sessionId));
        if (diff != null)
        {
            try
            {
                if (BackfillStartedFromTeam(sessionId, pmcData, diff))
                    _registry.NotifyQuestsChanged(sessionId);
                ApplyDiff(sessionId, pmcData, diff);
            }
            catch (Exception ex)
            {
                _logger.Error($"[TeamQuests] sync {sessionId} failed: {ex}", ex);
            }
        }

        // 发起者自己的改动（任务完成/交付等）SPT 不会立刻写盘，只有 60s 周期保存且关服不落盘：
        // 这里同步写盘，保证共享完成返回前发起者与队友双方档案都已落盘（issue #1）
        _registry.PersistProfile(sessionId);
    }

    /// <summary>没有 pmcData 参数的补丁（主线完成/失败）用：自己按 sessionId 取 PMC 档案</summary>
    public void SnapshotBySession(MongoId sessionId)
    {
        var sid = sessionId.ToString();
        if (!_enabled || _mirroring || !IsTeamMember(sid)) return;
        var pmc = _profileHelper.GetFullProfile(sessionId)?.CharacterData?.PmcData;
        Snapshot(sid, pmc);
    }

    public void SyncBySession(MongoId sessionId)
    {
        var sid = sessionId.ToString();
        if (!_enabled || _mirroring) return;
        if (_pendingSnap == null || !string.Equals(_pendingSession, sid, StringComparison.OrdinalIgnoreCase)) return;
        var pmc = _profileHelper.GetFullProfile(sessionId)?.CharacterData?.PmcData;
        Sync(sid, pmc);
    }

    /// <summary>拿不到 sessionId 参数的补丁（Scav 任务进度迁移）用：档案 id 就是 sessionId</summary>
    public void SnapshotByPmc(PmcData? pmcData)
    {
        if (!_enabled || _mirroring || pmcData == null) return;
        var sid = pmcData.Id?.ToString();
        if (string.IsNullOrEmpty(sid)) return;
        Snapshot(sid, pmcData);
    }

    public void SyncByPmc(PmcData? pmcData)
    {
        if (!_enabled || _mirroring || pmcData == null) return;
        var sid = pmcData.Id?.ToString();
        if (string.IsNullOrEmpty(sid)) return;
        Sync(sid, pmcData);
    }

    // ================= 战局结算保护（配合 Fika 任务共享） =================
    // 局内实时共享用 Fika 3.0 自带的 sharedQuestProgression：谁击杀/到达/拾取都直接给
    // 全队本地任务计数 +1（结算时两边数字已一致）。这里只做「不回退」保护：
    // SPT 原逻辑用客户端上报的绝对计数整表覆盖 → 上报值低于服务器已有值（可能来自队友镜像）时取大值，
    // 客户端没报但服务器有的计数按快照补回；另保护终态任务不被旧快照回退。

    /// <summary>PMC 战局结算（HandlePostRaidPmc 后缀）</summary>
    public void SyncAfterRaid(string sessionId, PmcData? pmcData)
    {
        if (!_enabled || _mirroring || pmcData == null) return;
        if (string.IsNullOrEmpty(sessionId) || !IsTeamMember(sessionId)) return;
        if (_pendingSnap != null && string.Equals(_pendingSession, sessionId, StringComparison.OrdinalIgnoreCase))
            ReconcileAfterRaid(_pendingSnap, pmcData, scavProfile: null);
        Sync(sessionId, pmcData);
    }

    /// <summary>Scav 局结算迁移到 PMC（MigrateScavQuestProgressToPmcProfile 后缀）</summary>
    public void SyncAfterScavMigration(PmcData? scavProfile, PmcData? pmcProfile)
    {
        if (!_enabled || _mirroring || pmcProfile == null || scavProfile == null) return;
        var sid = pmcProfile.Id?.ToString();
        if (string.IsNullOrEmpty(sid) || !IsTeamMember(sid)) return;
        if (_pendingSnap != null && string.Equals(_pendingSession, sid, StringComparison.OrdinalIgnoreCase))
            ReconcileAfterRaid(_pendingSnap, pmcProfile, scavProfile);
        Sync(sid, pmcProfile);
    }

    private void ReconcileAfterRaid(ProfileSnap before, PmcData pmc, PmcData? scavProfile)
    {
        try
        {
            if (scavProfile != null)
            {
                // Scav→PMC 迁移：迁移源（scavProfile 的计数对象）与 pmc 共用引用，改值即生效
                var scCounters = scavProfile.TaskConditionCounters;
                if (scCounters != null)
                {
                    foreach (var kv in scCounters)
                    {
                        if (kv.Value == null) continue;
                        var key = kv.Key.ToString();
                        var s = before.Counters.TryGetValue(key, out var bs) ? bs.Value : 0;
                        var r = kv.Value.Value ?? 0;
                        if (s > r) kv.Value.Value = s;
                    }
                }
                ProtectTerminalQuests(before, pmc);
                return;
            }

            var reported = pmc.TaskConditionCounters;
            if (reported == null)
            {
                reported = new Dictionary<MongoId, TaskConditionCounter>();
                pmc.TaskConditionCounters = reported;
            }

            foreach (var kv in reported)
            {
                if (kv.Value == null) continue;
                var keyStr = kv.Key.ToString();
                var s = before.Counters.TryGetValue(keyStr, out var bs) ? bs.Value : 0;
                var r = kv.Value.Value ?? 0;
                if (s > r) kv.Value.Value = s; // 上报比服务器已有值小（被队友镜像抬过）→ 取大值
            }

            // 被镜像写过、但客户端上报里没有的键 → 按快照元数据补回
            foreach (var kv in before.Counters)
            {
                if (kv.Value.Value <= 0) continue;
                var key = new MongoId(kv.Key);
                if (reported.ContainsKey(key)) continue;
                reported[key] = new TaskConditionCounter
                {
                    Id = key,
                    Value = kv.Value.Value,
                    SourceId = kv.Value.SourceId != null ? new MongoId(kv.Value.SourceId) : null,
                    Type = kv.Value.Type,
                };
            }

            ProtectTerminalQuests(before, pmc);
        }
        catch (Exception ex)
        {
            _logger.Error($"[TeamQuests] 战局结算校正失败: {ex}", ex);
        }
    }

    private void ProtectTerminalQuests(ProfileSnap before, PmcData pmc)
    {
        if (pmc.Quests == null) return;
        foreach (var q in pmc.Quests)
        {
            if (q == null) continue;
            var qid = q.QId.ToString();
            if (!before.Quests.TryGetValue(qid, out var beforeState)) continue;
            if (!IsTerminalStatus(beforeState.Status)) continue;

            if (q.Status != beforeState.Status)
            {
                if (_log) _logger.Info($"[TeamQuests] 战局结算把任务 {qid} 从 {beforeState.Status} 回退成 {q.Status}，已恢复", null);
                q.Status = beforeState.Status;
            }

            if (beforeState.Completed.Count > 0)
            {
                q.CompletedConditions ??= new List<string>();
                foreach (var c in beforeState.Completed)
                    if (!q.CompletedConditions.Contains(c)) q.CompletedConditions.Add(c);
            }
        }
    }

    private static bool IsTerminalStatus(QuestStatusEnum status)
        => status == QuestStatusEnum.Success
           || status == QuestStatusEnum.Fail
           || status == QuestStatusEnum.FailRestartable
           || status == QuestStatusEnum.Expired;

    // ================= 快照与 diff =================

    private sealed class QuestStateSnap
    {
        public QuestStatusEnum Status;
        public HashSet<string> Completed = new();
    }

    private sealed class CounterSnap
    {
        public int Value;
        public string? SourceId;
        public string? Type;
    }

    private sealed class ProfileSnap
    {
        public Dictionary<string, QuestStateSnap> Quests = new();
        public Dictionary<string, CounterSnap> Counters = new();
        public Dictionary<string, int> Variables = new();
    }

    private sealed class StatusChange
    {
        public string Qid = "";
        public QuestStatusEnum Old;
        public QuestStatusEnum New;
    }

    private sealed class QuestDiff
    {
        public List<StatusChange> StatusChanges = new();
        /// <summary>questId -> (conditionId, 发起者变化后的计数绝对值)</summary>
        public Dictionary<string, List<(string condId, int afterValue)>> CounterChanges = new();
        public Dictionary<string, List<string>> CompletedAdded = new();
        /// <summary>对话/全局变量：varId -> 发起者变化后的值（仅全同步模式收集/镜像）</summary>
        public Dictionary<string, int> VariableChanges = new();
        public bool IsEmpty => StatusChanges.Count == 0 && CounterChanges.Count == 0 && CompletedAdded.Count == 0 && VariableChanges.Count == 0;
    }

    private static ProfileSnap TakeSnapshot(PmcData pmc)
    {
        var snap = new ProfileSnap();

        if (pmc.Quests != null)
        {
            foreach (var q in pmc.Quests)
            {
                if (q == null) continue;
                var state = new QuestStateSnap { Status = q.Status };
                if (q.CompletedConditions != null)
                {
                    foreach (var c in q.CompletedConditions)
                        if (!string.IsNullOrEmpty(c)) state.Completed.Add(c);
                }
                snap.Quests[q.QId.ToString()] = state;
            }
        }

        if (pmc.TaskConditionCounters != null)
        {
            foreach (var kv in pmc.TaskConditionCounters)
            {
                snap.Counters[kv.Key.ToString()] = new CounterSnap
                {
                    Value = kv.Value?.Value ?? 0,
                    SourceId = kv.Value?.SourceId?.ToString(),
                    Type = kv.Value?.Type,
                };
            }
        }

        if (pmc.Variables != null)
        {
            foreach (var kv in pmc.Variables)
                snap.Variables[kv.Key.ToString()] = kv.Value;
        }

        return snap;
    }

    private QuestDiff? ComputeDiff(ProfileSnap before, ProfileSnap after, bool includeVariables)
    {
        var diff = new QuestDiff();

        foreach (var kv in after.Quests)
        {
            var qid = kv.Key;
            var afterState = kv.Value;
            if (!before.Quests.TryGetValue(qid, out var beforeState))
            {
                diff.StatusChanges.Add(new StatusChange { Qid = qid, Old = QuestStatusEnum.Locked, New = afterState.Status });
                continue;
            }

            if (beforeState.Status != afterState.Status)
                diff.StatusChanges.Add(new StatusChange { Qid = qid, Old = beforeState.Status, New = afterState.Status });

            foreach (var cond in afterState.Completed)
            {
                if (beforeState.Completed.Contains(cond)) continue;
                if (!diff.CompletedAdded.TryGetValue(qid, out var list))
                    diff.CompletedAdded[qid] = list = new List<string>();
                list.Add(cond);
            }
        }

        foreach (var kv in after.Counters)
        {
            var oldVal = before.Counters.TryGetValue(kv.Key, out var v) ? v.Value : 0;
            if (kv.Value.Value <= oldVal) continue; // 只镜像正向变化（重置/回退不扩散）

            var questId = ResolveQuestByCondition(kv.Key);
            if (questId == null) continue;

            if (!diff.CounterChanges.TryGetValue(questId, out var list))
                diff.CounterChanges[questId] = list = new List<(string condId, int afterValue)>();
            list.Add((kv.Key, kv.Value.Value));
        }

        if (includeVariables)
        {
            foreach (var kv in after.Variables)
            {
                if (before.Variables.TryGetValue(kv.Key, out var oldVal) && oldVal == kv.Value) continue;
                diff.VariableChanges[kv.Key] = kv.Value;
            }
        }

        return diff.IsEmpty ? null : diff;
    }

    private string? ResolveQuestByCondition(string conditionId)
    {
        if (!_conditionMapBuilt)
        {
            _conditionMapBuilt = true;
            foreach (var kv in _templateTable.Quests)
            {
                var questId = kv.Key.ToString();
                var conds = kv.Value?.Conditions;
                if (conds == null) continue;

                AddConditions(conds.Started, questId);
                AddConditions(conds.AvailableForFinish, questId);
                AddConditions(conds.AvailableForStart, questId);
                AddConditions(conds.Success, questId);
                AddConditions(conds.Fail, questId);
                AddConditions(conds.AutoStart, questId);
            }
        }

        return _conditionToQuest.TryGetValue(conditionId, out var quest) ? quest : null;

        void AddConditions(List<QuestCondition>? list, string questId)
        {
            if (list == null) return;
            foreach (var c in list)
            {
                if (c?.Id == null) continue;
                _conditionToQuest[c.Id.ToString()] = questId;
            }
        }
    }

    // ================= 镜像 =================

    /// <summary>
    /// 发起者本次「新接」了任务时，把队友在该任务上已有的进度回填给发起者（后接任务的人立刻拿到队伍总进度）。
    /// 队友的同任务 Success 也可回填（成员补主线时会用上）；对话类任务只回填非对话条件。
    /// 这时还没做 ApplyDiff，所以发起的档案是原始状态；只读队友、只补发起者。返回是否修改了发起者档案。
    /// </summary>
    private bool BackfillStartedFromTeam(string fromSessionId, PmcData fromPmc, QuestDiff diff)
    {
        var members = _registry.GetTeamMembers(fromSessionId);
        if (members == null) return false;

        bool modified = false;
        var fullSync = IsFullSync(fromSessionId);

        foreach (var sc in diff.StatusChanges)
        {
            if (sc.New != QuestStatusEnum.Started) continue;

            var qid = new MongoId(sc.Qid);
            if (_classifier.IsEndingQuest(qid)) continue; // 结局任务不回填（各自完成/全同步靠完成镜像）
            var pQs = FindQuestStatus(fromPmc, qid);
            if (pQs == null) continue;

            var prev = _mirroring;
            _mirroring = true;
            try
            {
                foreach (var toId in members)
                {
                    if (string.Equals(toId, fromSessionId, StringComparison.OrdinalIgnoreCase)) continue;
                    var tPmc = TryGetPmc(new MongoId(toId));
                    if (tPmc == null) continue;

                    var tQs = FindQuestStatus(tPmc, qid);
                    if (tQs == null) continue;
                    if (tQs.Status != QuestStatusEnum.Started
                        && tQs.Status != QuestStatusEnum.AvailableForFinish
                        && tQs.Status != QuestStatusEnum.Success) continue;

                    // 计数：取队友已有值补到发起者
                    if (tPmc.TaskConditionCounters != null)
                    {
                        foreach (var kv in tPmc.TaskConditionCounters)
                        {
                            var condId = kv.Key.ToString();
                            if (!string.Equals(ResolveQuestByCondition(condId), sc.Qid, StringComparison.OrdinalIgnoreCase)) continue;
                            var tv = kv.Value?.Value ?? 0;
                            if (tv <= 0) continue;

                            var pv = GetCounterValue(fromPmc, kv.Key);
                            if (tv > pv)
                            {
                                AddCounter(fromPmc, kv.Key, qid, tv - pv);
                                modified = true;
                            }
                        }
                    }

                    // 已完成条件：并入发起者（对话类任务的对话条件不补，留给本人对话）
                    if (tQs.CompletedConditions != null)
                    {
                        pQs.CompletedConditions ??= new List<string>();
                        foreach (var c in tQs.CompletedConditions)
                        {
                            if (!fullSync && _classifier.IsDialogueCondition(qid, c)) continue;
                            if (!pQs.CompletedConditions.Contains(c))
                            {
                                pQs.CompletedConditions.Add(c);
                                modified = true;
                            }
                        }
                    }
                }
            }
            finally
            {
                _mirroring = prev;
            }
        }

        return modified;
    }

    private void ApplyDiff(string fromSessionId, PmcData fromPmc, QuestDiff diff)
    {
        var members = _registry.GetTeamMembers(fromSessionId);
        if (members == null) return;
        var fullSync = IsFullSync(fromSessionId);

        foreach (var toId in members)
        {
            if (string.Equals(toId, fromSessionId, StringComparison.OrdinalIgnoreCase)) continue;

            PmcData? tPmc;
            try
            {
                tPmc = TryGetPmc(new MongoId(toId));
            }
            catch (Exception ex)
            {
                _logger.Error($"[TeamQuests] 读取队友档案 {toId} 失败: {ex.Message}", ex);
                continue;
            }
            if (tPmc == null) continue;

            var prev = _mirroring;
            _mirroring = true;
            try
            {
                ApplyToTeammate(fromSessionId, fromPmc, new MongoId(toId), tPmc, diff, fullSync);
            }
            catch (Exception ex)
            {
                _logger.Error($"[TeamQuests] 镜像 {fromSessionId} -> {toId} 失败: {ex}", ex);
            }
            finally
            {
                _mirroring = prev;
            }
            // 我们直接改了队友的内存档案，顺手触发一次写盘 + 通知其客户端热刷新任务
            _registry.PersistProfile(toId);
            _registry.NotifyQuestsChanged(toId);
        }
    }

    private void ApplyToTeammate(string fromId, PmcData fromPmc, MongoId toSessionId, PmcData tPmc, QuestDiff diff, bool fullSync)
    {
        var toId = toSessionId.ToString();

        // 结局任务：个人对话模式下各自选各自结局，不镜像（不自动接/不镜像进度/不完成）
        bool SkipEnding(MongoId q) => !fullSync && _classifier.IsEndingQuest(q);

        // 0) 对话/全局变量：仅全同步模式跟发起者（个人对话模式变量各自保留）
        if (fullSync && diff.VariableChanges.Count > 0)
        {
            tPmc.Variables ??= new Dictionary<MongoId, int>();
            foreach (var kv in diff.VariableChanges)
            {
                if (string.IsNullOrEmpty(kv.Key)) continue;
                var vid = new MongoId(kv.Key);
                if (!tPmc.Variables.TryGetValue(vid, out var cur) || cur != kv.Value)
                    tPmc.Variables[vid] = kv.Value;
            }
        }

        // 1) 自动接任务：先同步 Started，后面的计数才有落点
        foreach (var sc in diff.StatusChanges)
        {
            if (sc.New != QuestStatusEnum.Started) continue;

            var qid = new MongoId(sc.Qid);
            if (SkipEnding(qid)) continue;
            var tQs = FindQuestStatus(tPmc, qid);
            if (tQs != null && (tQs.Status == QuestStatusEnum.Started
                                || tQs.Status == QuestStatusEnum.AvailableForFinish
                                || tQs.Status == QuestStatusEnum.Success))
                continue;

            // 只给“客户端能看到这个任务”的队友自动接（前置没解锁/敌对阵营任务不硬塞）
            if (!IsQuestVisibleTo(toSessionId, qid)) continue;

            try
            {
                _questController.AcceptQuest(tPmc, new AcceptQuestRequestData { QuestId = qid }, toSessionId);
                BackfillTeammateFromActor(fromPmc, tPmc, qid, fullSync);
                if (_log) _logger.Info($"[TeamQuests] {toId} 自动接下 {sc.Qid}（跟 {fromId}）", null);
            }
            catch (Exception ex)
            {
                _logger.Error($"[TeamQuests] 自动接任务 {sc.Qid} -> {toId} 失败: {ex}", ex);
            }
        }

        // 2) 计数（max 语义：队友当前值不足才补差值，幂等）
        foreach (var kv in diff.CounterChanges)
        {
            var qid = new MongoId(kv.Key);
            if (SkipEnding(qid)) continue;
            var tQs = FindQuestStatus(tPmc, qid);
            if (tQs == null) continue;
            if (tQs.Status != QuestStatusEnum.Started && tQs.Status != QuestStatusEnum.AvailableForFinish) continue;

            foreach (var (condId, afterValue) in kv.Value)
            {
                try
                {
                    var condMongo = new MongoId(condId);
                    var cur = GetCounterValue(tPmc, condMongo);
                    if (afterValue > cur)
                        AddCounter(tPmc, condMongo, qid, afterValue - cur);
                }
                catch (Exception ex)
                {
                    _logger.Error($"[TeamQuests] 计数镜像 {condId}({kv.Key}) -> {toId} 失败: {ex}", ex);
                }
            }
        }

        // 3) completedConditions 新增项（个人对话模式下对话条件各自完成，不镜像；全同步全镜像）
        foreach (var kv in diff.CompletedAdded)
        {
            var qid = new MongoId(kv.Key);
            if (SkipEnding(qid)) continue;
            var tQs = FindQuestStatus(tPmc, qid);
            if (tQs == null) continue;

            tQs.CompletedConditions ??= new List<string>();
            foreach (var cond in kv.Value)
            {
                if (!fullSync && _classifier.IsDialogueCondition(qid, cond)) continue;
                if (!tQs.CompletedConditions.Contains(cond)) tQs.CompletedConditions.Add(cond);
            }
        }

        // 4) 状态迁移（Started 已在第 1 步处理）
        foreach (var sc in diff.StatusChanges)
        {
            if (sc.New == QuestStatusEnum.Started) continue;

            var qid = new MongoId(sc.Qid);
            if (SkipEnding(qid)) continue;
            var tQs = FindQuestStatus(tPmc, qid);
            if (tQs == null) continue;

            if (sc.New == QuestStatusEnum.AvailableForFinish)
            {
                // 个人对话模式：对话类任务不跨人推进到「可交」状态（条件由本人完成）；全同步照常
                if (!fullSync && _classifier.IsDialogueQuest(qid)) continue;
                if (tQs.Status == QuestStatusEnum.Started)
                    _updateQuestStateMethod.Invoke(_questHelper, new object?[] { tPmc, QuestStatusEnum.AvailableForFinish, qid });
                continue;
            }

            if (sc.New == QuestStatusEnum.Success)
            {
                if (tQs.Status != QuestStatusEnum.Started && tQs.Status != QuestStatusEnum.AvailableForFinish) continue;

                // 结局任务：全同步时替队友领同一结局（写 Ending + 结局奖励；ObtainEnding 会交出可交状态的任务）
                var endingId = _classifier.GetEndingIdForQuest(qid);
                if (endingId != null)
                {
                    if (!fullSync) continue;
                    try
                    {
                        _endingController.ObtainEnding(toSessionId, new EndingRequest { EndingId = new MongoId(endingId) })
                            .GetAwaiter().GetResult();
                        if (_log) _logger.Info($"[TeamQuests] {toId} 同步结局 {endingId}（跟 {fromId}）", null);
                    }
                    catch (Exception ex)
                    {
                        _logger.Error($"[TeamQuests] 结局同步 {endingId} -> {toId} 失败: {ex}", ex);
                    }
                    var tNow = FindQuestStatus(tPmc, qid);
                    if (tNow != null && tNow.Status != QuestStatusEnum.Success)
                    {
                        try { CompleteForTeammate(toSessionId, tPmc, qid); }
                        catch (Exception ex) { _logger.Error($"[TeamQuests] 结局任务完成 {sc.Qid} -> {toId} 失败: {ex}", ex); }
                    }
                    continue;
                }

                if (!fullSync && _classifier.IsDialogueQuest(qid))
                {
                    // 对话类任务：不强制完成，只把非对话进度（计数/非对话完成条件）同步给队友，对话各自去做
                    try
                    {
                        SyncDialogueProgress(fromPmc, tPmc, qid, toId, fromId);
                    }
                    catch (Exception ex)
                    {
                        _logger.Error($"[TeamQuests] 对话类任务进度同步 {sc.Qid} -> {toId} 失败: {ex}", ex);
                    }
                    continue;
                }
                try
                {
                    CompleteForTeammate(toSessionId, tPmc, qid);
                    if (_log) _logger.Info($"[TeamQuests] {toId} 同步完成 {sc.Qid}（跟 {fromId}）", null);
                }
                catch (Exception ex)
                {
                    _logger.Error($"[TeamQuests] 完成镜像 {sc.Qid} -> {toId} 失败: {ex}", ex);
                }
                continue;
            }

            if (sc.New == QuestStatusEnum.Fail || sc.New == QuestStatusEnum.Expired)
            {
                if (tQs.Status != QuestStatusEnum.Started && tQs.Status != QuestStatusEnum.AvailableForFinish) continue;
                try
                {
                    FailForTeammate(toSessionId, tPmc, qid);
                    if (_log) _logger.Info($"[TeamQuests] {toId} 同步失败 {sc.Qid}（跟 {fromId}，{sc.New}）", null);
                }
                catch (Exception ex)
                {
                    _logger.Error($"[TeamQuests] 失败镜像 {sc.Qid} -> {toId} 失败: {ex}", ex);
                }
            }
        }
    }

    /// <summary>
    /// 对话类任务：发起者完成时，向队友同步「非对话」进度（计数 max + 非对话完成条件），不强制完成。
    /// 队友自己去跟商人对话/完成剩余步骤后再自己交任务。
    /// </summary>
    private void SyncDialogueProgress(PmcData fromPmc, PmcData tPmc, MongoId qid, string toId, string fromId)
    {
        var pQs = FindQuestStatus(fromPmc, qid);
        var tQs = FindQuestStatus(tPmc, qid);
        if (pQs == null || tQs == null) return;

        if (pQs.CompletedConditions != null)
        {
            tQs.CompletedConditions ??= new List<string>();
            foreach (var c in pQs.CompletedConditions)
            {
                if (_classifier.IsDialogueCondition(qid, c)) continue;
                if (!tQs.CompletedConditions.Contains(c)) tQs.CompletedConditions.Add(c);
            }
        }

        if (fromPmc.TaskConditionCounters != null)
        {
            var qidStr = qid.ToString();
            foreach (var kv in fromPmc.TaskConditionCounters)
            {
                var condId = kv.Key.ToString();
                if (!string.Equals(ResolveQuestByCondition(condId), qidStr, StringComparison.OrdinalIgnoreCase)) continue;
                var pv = kv.Value?.Value ?? 0;
                if (pv <= 0) continue;
                var cur = GetCounterValue(tPmc, kv.Key);
                if (pv > cur) AddCounter(tPmc, kv.Key, qid, pv - cur);
            }
        }

        if (_log) _logger.Info($"[TeamQuests] {toId} 对话类任务 {qid} 不跨人完成，已同步非对话进度（跟 {fromId}）", null);
    }

    /// <summary>队友刚被自动接任务后：把发起者在该任务上的当前计数/已完成条件补给他</summary>
    private void BackfillTeammateFromActor(PmcData fromPmc, PmcData tPmc, MongoId qid, bool fullSync)
    {
        if (_classifier.IsEndingQuest(qid)) return; // 结局任务不回填
        var pQs = FindQuestStatus(fromPmc, qid);
        if (pQs == null) return;

        var tQs = FindQuestStatus(tPmc, qid);
        if (tQs != null && pQs.CompletedConditions != null)
        {
            tQs.CompletedConditions ??= new List<string>();
            foreach (var c in pQs.CompletedConditions)
            {
                if (!fullSync && _classifier.IsDialogueCondition(qid, c)) continue;
                if (!tQs.CompletedConditions.Contains(c)) tQs.CompletedConditions.Add(c);
            }
        }

        if (fromPmc.TaskConditionCounters == null) return;
        var qidStr = qid.ToString();
        foreach (var kv in fromPmc.TaskConditionCounters)
        {
            var condId = kv.Key.ToString();
            if (!string.Equals(ResolveQuestByCondition(condId), qidStr, StringComparison.OrdinalIgnoreCase)) continue;

            var pv = kv.Value?.Value ?? 0;
            if (pv <= 0) continue;

            var cur = GetCounterValue(tPmc, kv.Key);
            if (pv > cur)
                AddCounter(tPmc, kv.Key, qid, pv - cur);
        }
    }

    private static QuestStatus? FindQuestStatus(PmcData pmc, MongoId qid)
        => pmc.Quests?.FirstOrDefault(q => q != null && q.QId == qid);

    private PmcData? TryGetPmc(MongoId sessionId)
        => _profileHelper.GetFullProfile(sessionId)?.CharacterData?.PmcData;

    private static int GetCounterValue(PmcData pmc, MongoId conditionId)
    {
        if (pmc.TaskConditionCounters != null
            && pmc.TaskConditionCounters.TryGetValue(conditionId, out var counter)
            && counter != null)
        {
            return counter.Value ?? 0;
        }
        return 0;
    }

    /// <summary>调用 QuestController.UpdateProfileTaskConditionCounterValue —— 注意第四参是「增量」（存在时 Value += delta）</summary>
    private void AddCounter(PmcData pmc, MongoId conditionId, MongoId questId, int delta)
    {
        if (delta == 0) return;
        _updateCounterMethod.Invoke(_questController, new object?[] { pmc, conditionId, questId, delta });
    }

    /// <summary>任务对某玩家是否可见/可接：用 SPT 自己的 GetClientQuests 过滤（包含前置/等级/阵营等全部条件）</summary>
    private bool IsQuestVisibleTo(MongoId sessionId, MongoId qid)
    {
        try
        {
            var quests = _questHelper.GetClientQuests(sessionId);
            if (quests == null) return false;
            foreach (var q in quests)
                if (q != null && q.Id == qid) return true;
            return false;
        }
        catch (Exception ex)
        {
            _logger.Error($"[TeamQuests] GetClientQuests 失败 ({sessionId}): {ex.Message}", ex);
            return false;
        }
    }

    private bool IsStoryQuest(MongoId qid)
        => _templateTable.Quests.TryGetValue(qid, out var dbQuest) && dbQuest?.IsStoryQuest == true;

    private void CompleteForTeammate(MongoId toSessionId, PmcData tPmc, MongoId qid)
    {
        if (IsStoryQuest(qid))
        {
            _questController.CompleteStoryQuest(toSessionId, new CompleteStoryQuestRequest { QuestId = qid });
        }
        else
        {
            _questController.CompleteQuest(
                tPmc,
                new CompleteQuestRequestData { Action = "QuestComplete", QuestId = qid, RemoveExcessItems = true },
                toSessionId);
        }
    }

    private void FailForTeammate(MongoId toSessionId, PmcData tPmc, MongoId qid)
    {
        if (IsStoryQuest(qid))
        {
            _questController.FailStoryQuest(toSessionId, new FailStoryQuestRequest { QuestId = qid });
        }
        else
        {
            var output = _eventOutput.GetOutput(toSessionId);
            _questHelper.FailQuest(
                tPmc,
                new FailQuestRequestData { Action = "QuestFail", QuestId = qid },
                toSessionId,
                output);
        }
    }
}
