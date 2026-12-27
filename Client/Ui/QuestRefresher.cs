using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Comfort.Common;
using EFT;
using EFT.Quests;
using EFT.UI;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;

namespace TeamQuests.Client.Ui;

/// <summary>
/// 任务数据热刷新（v5.7）：服务端 questVersion 变化时——
///  1) 用游戏会话接口重拉 /client/quest/list（新任务/解锁/章节）；
///  2) 向我们自己的服务端拉完整任务快照（状态/完成条件/计数/变量）；
///  3) 逐个调用游戏 ProfileUpdatesHandler 的公开方法 ApplyNewQuests / ApplyQuestStatusData /
///     ApplyVariableValues（不能调 UpdateProfile(ProfileChanges)——它对未填字段不判空会 NRE）；
///  4) 只应用“有差异”的部分：模板只传客户端还没有的、状态只传与当前任务簿不同的、计数只写不同的。
///     （整批重传会一次触发一串任务提示音，很吵）
///  失败退避重试；任务挂太久（>30s）看门狗会丢弃重来。
/// </summary>
internal static class QuestRefresher
{
    private const int MaxRetries = 5;
    private const float StuckTimeoutSec = 30f;

    private static Il2CppSystem.Threading.Tasks.Task<Il2CppSystem.Collections.Generic.List<QuestTemplate>> _task;
    private static Task<string> _jsonTask;
    private static bool _pending;
    private static float _nextAttemptAt;
    private static float _taskStartedAt;
    private static float _lastBlockLogAt;
    private static int _retries;

    private static readonly JsonSerializerOptions ReadOpts = new() { PropertyNameCaseInsensitive = true };

    public static void Request()
    {
        _pending = true;
        _nextAttemptAt = 0f;
        _retries = 0;
    }

    public static void Tick()
    {
        // 0) 看门狗：请求挂太久视为卡死，丢弃并安排重试
        if ((_task != null || _jsonTask != null) && Time.unscaledTime - _taskStartedAt > StuckTimeoutSec)
        {
            Plugin.LogError("[TeamQuests] 刷新请求超过 30 秒未完成，已放弃并安排重试");
            _task = null;
            _jsonTask = null;
            ScheduleRetry();
        }

        // 1) 两路请求都完成 → 应用
        if (_task != null && _task.IsCompleted && (_jsonTask == null || _jsonTask.IsCompleted))
        {
            var task = _task;
            var jsonTask = _jsonTask;
            _task = null;
            _jsonTask = null;
            ApplyResult(task, jsonTask);
        }

        // 2) 有待刷新且空闲 → 发起（只在主菜单：不在战局/藏身处里；失败退避）
        if (_pending && _task == null && _jsonTask == null)
        {
            if (Time.unscaledTime >= _nextAttemptAt && InMainMenu())
            {
                _pending = false;
                Start();
            }
            else if (Time.unscaledTime - _lastBlockLogAt >= 15f)
            {
                // 诊断：卡着没发起的原因（每 15 秒一次）
                _lastBlockLogAt = Time.unscaledTime;
                string detail;
                try
                {
                    var pre = Singleton<PreloaderUI>.Instantiated;
                    var gw = Singleton<GameWorld>.Instantiated;
                    detail = $"canRefresh={InMainMenu()} preloader={pre} gameWorld={gw} fikaInRaid={FikaInRaid()} updater={HasProfileUpdater()} wait={(int)Math.Max(0, _nextAttemptAt - Time.unscaledTime)}s retries={_retries}";
                }
                catch (Exception ex)
                {
                    detail = "probe ex: " + ex.Message;
                }
                Plugin.LogInfo($"[TeamQuests] 刷新待处理（暂不能发起）: {detail}");
            }
        }
    }

    /// <summary>
    /// 是否在主菜单（可安全热刷新/弹窗）。注意：**不能再用 GameWorld.Instantiated 判“在战局”**——
    /// EFT 5.0 里出战局后的交互式主菜单/剧情对话过场也会让它一直为 true（v5.9 日志实证）。
    /// 现在的判据：PreloaderUI 在（主菜单） && 不在 Fika 联机局（FikaGlobals.IsInRaid，反射） && 菜单档案的
    /// ProfileUpdatesHandler 已注册（_profileUpdaters 非空；战局中/切场景过渡期为空）。
    /// </summary>
    public static bool InMainMenu()
    {
        try
        {
            if (!Singleton<PreloaderUI>.Instantiated) return false;
            if (FikaInRaid()) return false;
            if (!HasProfileUpdater()) return false;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static Type _fikaGlobalsType;
    private static PropertyInfo _fikaIsInRaidProp;
    private static bool _fikaLookupDone;

    /// <summary>反射 FikaGlobals.IsInRaid（= Singleton&lt;IFikaGame&gt;.Instantiated）；没装 Fika 就恒 false</summary>
    private static bool FikaInRaid()
    {
        try
        {
            if (!_fikaLookupDone)
            {
                _fikaLookupDone = true;
                _fikaGlobalsType = Type.GetType("Fika.Core.Main.Utils.FikaGlobals, Fika.Core");
                if (_fikaGlobalsType != null)
                    _fikaIsInRaidProp = _fikaGlobalsType.GetProperty("IsInRaid", BindingFlags.Public | BindingFlags.Static);
            }
            if (_fikaIsInRaidProp == null) return false;
            var v = _fikaIsInRaidProp.GetValue(null);
            return v is bool b && b;
        }
        catch
        {
            return false;
        }
    }

    private static bool HasProfileUpdater()
    {
        try
        {
            var session = GetSession();
            if (session == null) return false;
            var cbs = session.TryCast<ClientBackendSession>();
            if (cbs == null) return false;
            var dict = cbs._profileUpdaters;
            return dict != null && dict.Count > 0;
        }
        catch
        {
            return false;
        }
    }

    private static IEftSession GetSession()
    {
        try
        {
            var app = Singleton<ClientApplication<IEftSession>>.Instance;
            return app != null ? app.Session : null;
        }
        catch
        {
            return null;
        }
    }

    private static void Start()
    {
        try
        {
            var session = GetSession();
            if (session == null)
            {
                Plugin.LogInfo("[TeamQuests] 刷新跳过：取不到 session，稍后重试");
                ScheduleRetry();
                return;
            }

            var qs = session.TryCast<IQuestSession>();
            if (qs == null)
            {
                Plugin.LogError("[TeamQuests] 会话不支持 IQuestSession，无法刷新任务");
                ScheduleRetry();
                return;
            }

            _task = qs.RequestQuestsTemplates(true);
            _jsonTask = Task.Run(() =>
            {
                try { return ServerApi.FetchQuestStateJson(); }
                catch { return null; }
            });
            _taskStartedAt = Time.unscaledTime;
            Plugin.LogInfo("[TeamQuests] 任务数据有变化，正在刷新任务列表…");
        }
        catch (Exception ex)
        {
            Plugin.LogError($"[TeamQuests] 发起任务刷新失败: {ex}");
        }
    }

    private static void ScheduleRetry()
    {
        _retries++;
        if (_retries > MaxRetries)
        {
            Plugin.LogError($"[TeamQuests] 任务刷新重试 {MaxRetries} 次仍失败，放弃本次（下次数据变化会再触发）");
            _retries = 0;
            return;
        }
        _pending = true;
        _nextAttemptAt = Time.unscaledTime + 2f * _retries;
    }

    private static void ApplyResult(
        Il2CppSystem.Threading.Tasks.Task<Il2CppSystem.Collections.Generic.List<QuestTemplate>> task,
        Task<string> jsonTask)
    {
        Il2CppSystem.Collections.Generic.List<QuestTemplate> list = null;
        try
        {
            if (task.IsFaulted || task.IsCanceled)
            {
                Plugin.LogError("[TeamQuests] 任务列表请求失败（faulted/canceled）");
                return;
            }
            list = task.Result;
        }
        catch (Exception ex)
        {
            Plugin.LogError($"[TeamQuests] 读取任务列表结果失败: {ex}");
            return;
        }

        QuestStateDto qs = null;
        try
        {
            var json = jsonTask != null && jsonTask.IsCompletedSuccessfully ? jsonTask.Result : null;
            if (!string.IsNullOrWhiteSpace(json) && json != "{}")
                qs = JsonSerializer.Deserialize<QuestStateDto>(json, ReadOpts);
        }
        catch (Exception ex)
        {
            Plugin.LogError($"[TeamQuests] 解析 queststate 失败: {ex.Message}");
        }

        try
        {
            bool ok = Apply(list, qs);
            if (ok)
            {
                _retries = 0;
                _nextAttemptAt = 0f;
            }
            else
            {
                ScheduleRetry();
            }
        }
        catch (Exception ex)
        {
            Plugin.LogError($"[TeamQuests] 应用任务刷新失败: {ex}");
            ScheduleRetry();
        }
    }

    /// <returns>true=已应用；false=上下文还没就绪（如 _profileUpdaters 为空），可重试</returns>
    private static bool Apply(Il2CppSystem.Collections.Generic.List<QuestTemplate> list, QuestStateDto qs)
    {
        var session = GetSession();
        if (session == null) return false;

        var cbs = session.TryCast<ClientBackendSession>();
        if (cbs == null)
        {
            Plugin.LogError("[TeamQuests] 取不到 ClientBackendSession");
            return false;
        }

        IProfileUpdatesHandler handler = null;
        var dict = cbs._profileUpdaters;
        if (dict != null)
        {
            try
            {
                var pid = session.Profile != null ? session.Profile.ProfileId : null;
                if (!string.IsNullOrEmpty(pid)) dict.TryGetValue(pid, out handler);
                if (handler == null)
                {
                    var e = dict.GetEnumerator();
                    while (e.MoveNext())
                    {
                        var kv = e.Current;
                        if (kv.Value != null)
                        {
                            handler = kv.Value;
                            break;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.LogError($"[TeamQuests] 取 ProfileUpdatesHandler 失败: {ex.Message}");
            }
        }

        if (handler == null)
        {
            Plugin.LogInfo("[TeamQuests] ProfileUpdatesHandler 尚未注册（可能刚出战局），稍后重试");
            return false;
        }

        var puh = handler.TryCast<ProfileUpdatesHandler>();
        if (puh == null)
        {
            Plugin.LogError("[TeamQuests] ProfileUpdatesHandler 类型不符");
            return false;
        }

        var qc = puh._questController;
        var qb = qc != null ? qc.Quests : null;

        // 1) 新任务/解锁：只把客户端还没有的模板交给 ApplyNewQuests（整批重传会触发一串任务提示音）
        int newTemplates = 0;
        if (list != null && list.Count > 0)
        {
            var fresh = new List<QuestTemplate>();
            foreach (var t in list)
            {
                if (t == null) continue;
                var id = t.Id;
                if (string.IsNullOrEmpty(id)) continue;
                if (qb != null && qb.GetConditional(id) != null) continue; // 已存在，跳过
                fresh.Add(t);
            }
            if (fresh.Count > 0)
            {
                var arr = new Il2CppReferenceArray<QuestTemplate>(fresh.Count);
                for (int i = 0; i < fresh.Count; i++) arr[i] = fresh[i];
                puh.ApplyNewQuests(arr);
                newTemplates = fresh.Count;
            }
        }

        int statusChanges = 0;
        int counterChanges = 0;
        var statusDetail = new List<string>();
        var appliedStatus = new List<(string qid, int from, int to)>();

        if (qs != null)
        {
            // 2) 任务状态：只提交与客户端任务簿现状不同的条目
            if (qs.Quests != null && qs.Quests.Count > 0)
            {
                var entries = new List<QuestStatusData>();
                foreach (var e in qs.Quests)
                {
                    if (e == null || string.IsNullOrEmpty(e.Qid)) continue;

                    Quest cur = null;
                    if (qb != null)
                    {
                        try { cur = qb.GetConditional(e.Qid); } catch { }
                    }
                    if (cur != null && !QuestStatusDiffers(cur, e)) continue;

                    var d = new QuestStatusData
                    {
                        Id = e.Qid,
                        StartTime = (int)e.StartTime,
                        Status = (EQuestStatus)e.Status,
                        AvailableAfter = e.AvailableAfter.HasValue
                            ? (int)Math.Clamp(e.AvailableAfter.Value, int.MinValue, int.MaxValue)
                            : 0,
                    };
                    if (e.StatusTimers != null && e.StatusTimers.Count > 0)
                    {
                        var st = new Il2CppSystem.Collections.Generic.Dictionary<EQuestStatus, double>();
                        foreach (var kv in e.StatusTimers) st[(EQuestStatus)kv.Key] = kv.Value;
                        d.StatusStartTimestamps = st;
                    }
                    if (e.CompletedConditions != null && e.CompletedConditions.Count > 0)
                    {
                        var cc = new Il2CppSystem.Collections.Generic.HashSet<MongoID>();
                        foreach (var c in e.CompletedConditions)
                            if (!string.IsNullOrEmpty(c)) cc.Add(new MongoID(c));
                        d.CompletedConditions = cc;
                    }
                    entries.Add(d);
                    appliedStatus.Add((e.Qid, cur != null ? (int)cur.QuestStatus : -1, e.Status));
                }

                if (entries.Count > 0)
                {
                    var sarr = new Il2CppReferenceArray<QuestStatusData>(entries.Count);
                    for (int i = 0; i < entries.Count; i++) sarr[i] = entries[i];
                    puh.ApplyQuestStatusData(sarr);
                    statusChanges = entries.Count;

                    // 保险：ApplyQuestStatusData 之后任务对象上的 QuestStatus 还没变的，直接 SetStatus 强推
                    int forced = 0, stillBad = 0;
                    if (qb != null)
                    {
                        foreach (var (aqid, from, to) in appliedStatus)
                        {
                            Quest q2 = null;
                            try { q2 = qb.GetConditional(aqid); } catch { }
                            if (q2 == null) continue;

                            int now;
                            try { now = (int)q2.QuestStatus; } catch { continue; }
                            if (now == to) continue;

                            try
                            {
                                q2.SetStatus((EQuestStatus)to, false, true);
                                forced++;
                            }
                            catch (Exception ex)
                            {
                                Plugin.LogError($"[TeamQuests] 强推任务状态失败 {aqid}({from}→{to}): {ex.Message}");
                            }

                            try
                            {
                                if ((int)q2.QuestStatus != to) stillBad++;
                            }
                            catch { }
                        }
                    }

                    if (forced > 0 || stillBad > 0)
                        Plugin.LogInfo($"[TeamQuests] 状态强制同步 {forced} 条，仍不一致 {stillBad} 条");

                    foreach (var (aqid, from, to) in appliedStatus)
                        statusDetail.Add($"{aqid.Substring(0, Math.Min(8, aqid.Length))}:{from}→{to}");
                }
            }

            // 3) 对话/全局变量
            if (qs.Variables != null && qs.Variables.Count > 0)
            {
                var vd = new Il2CppSystem.Collections.Generic.Dictionary<MongoID, int>();
                foreach (var kv in qs.Variables)
                {
                    if (string.IsNullOrEmpty(kv.Key)) continue;
                    vd[new MongoID(kv.Key)] = kv.Value;
                }
                puh.ApplyVariableValues(vd);
            }

            // 4) 计数：只写有差异的（Value 的 OnValueChanged 会触发界面刷新）
            if (qb != null && qs.Counters != null && qs.Counters.Count > 0)
            {
                try
                {
                    var counters = qb.ConditionCounters;
                    if (counters != null)
                    {
                        foreach (var kv in qs.Counters)
                        {
                            if (string.IsNullOrEmpty(kv.Key) || kv.Value == null) continue;
                            var key = new MongoID(kv.Key);
                            if (counters.TryGetValue(key, out var c) && c != null && c.Value != kv.Value.Value)
                            {
                                c.Value = kv.Value.Value;
                                counterChanges++;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Plugin.LogError($"[TeamQuests] 更新任务计数失败: {ex.Message}");
                }
            }
        }

        if (newTemplates == 0 && statusChanges == 0 && counterChanges == 0)
            Plugin.LogInfo("[TeamQuests] 任务数据刷新：无差异");
        else
            Plugin.LogInfo($"[TeamQuests] 任务数据已刷新（新任务 {newTemplates}，状态变更 {statusChanges}{(statusDetail.Count > 0 ? " [" + string.Join(",", statusDetail) + "]" : "")}，计数 {counterChanges}）");

        return true;
    }

    /// <summary>服务端快照里的这条任务状态和客户端任务簿现状是否有差异</summary>
    private static bool QuestStatusDiffers(Quest cur, QuestStateEntry e)
    {
        try
        {
            if ((int)cur.QuestStatus != e.Status) return true;

            var want = e.CompletedConditions;
            var coll = cur.CompletedConditions;
            var have = coll != null ? coll._backendData : null;
            int wc = want != null ? want.Count : 0;
            int hc = have != null ? have.Count : 0;
            if (wc != hc) return true;
            if (wc > 0)
            {
                foreach (var c in want)
                {
                    if (string.IsNullOrEmpty(c)) continue;
                    if (!have.Contains(new MongoID(c))) return true;
                }
            }
            return false;
        }
        catch
        {
            return true; // 比较失败就当有差异，交给游戏应用
        }
    }
}
