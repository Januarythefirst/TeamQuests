using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Spt.Tables;

namespace TeamQuests;

/// <summary>
/// 任务分类：AvailableForFinish 里含 GlobalVariableValue（对话/全局变量）条件的任务 = 对话类任务。
/// 这类任务的对话步骤各自完成：不跨人强制完成、入队不做全量复制，只共享非对话进度（计数、非对话完成条件）。
/// </summary>
[Injectable(InjectionType.Singleton)]
public class QuestClassifier
{
    private readonly TemplateTable _templateTable;
    private readonly Dictionary<string, bool> _dialogueQuest = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _dialogueConds = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string>? _condToQuest;

    public QuestClassifier(TemplateTable templateTable)
    {
        _templateTable = templateTable;
    }

    public bool IsDialogueQuest(MongoId qid) => IsDialogueQuest(qid.ToString());

    public bool IsDialogueQuest(string qid)
    {
        if (string.IsNullOrEmpty(qid)) return false;
        if (_dialogueQuest.TryGetValue(qid, out var v)) return v;
        v = LoadDialogueConditions(qid).Count > 0;
        _dialogueQuest[qid] = v;
        return v;
    }

    /// <summary>该任务是否把 conditionId 列为对话条件</summary>
    public bool IsDialogueCondition(MongoId qid, string conditionId)
    {
        var q = qid.ToString();
        if (!IsDialogueQuest(q)) return false;
        return _dialogueConds.TryGetValue(q, out var set) && set.Contains(conditionId);
    }

    /// <summary>conditionId 所属的任务是否是对话类任务（用于过滤计数）</summary>
    public bool IsConditionOfDialogueQuest(string conditionId)
    {
        EnsureCondMap();
        return _condToQuest!.TryGetValue(conditionId, out var qid) && IsDialogueQuest(qid);
    }

    private Dictionary<string, string>? _endingQuestToEnding;

    /// <summary>该任务是否是结局任务（endings.json 的某个结局条件里的 Quest target）</summary>
    public bool IsEndingQuest(MongoId qid) => GetEndingIdForQuest(qid.ToString()) != null;

    /// <summary>结局任务 → 结局 id（不是结局任务返回 null）</summary>
    public string? GetEndingIdForQuest(string qid)
    {
        if (string.IsNullOrEmpty(qid)) return null;
        EnsureEndingMap();
        return _endingQuestToEnding!.TryGetValue(qid, out var endingId) ? endingId : null;
    }

    private void EnsureEndingMap()
    {
        if (_endingQuestToEnding != null) return;

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var elements = _templateTable.Endings?.Elements;
            if (elements != null)
            {
                foreach (var el in elements)
                {
                    if (el?.Conditions == null) continue;
                    foreach (var c in el.Conditions)
                    {
                        if (c == null || c.ConditionType != "Quest") continue;
                        var target = c.Target?.Item;
                        if (string.IsNullOrEmpty(target)) continue;
                        map[target] = el.Id.ToString();
                    }
                }
            }
        }
        catch
        {
            // 模板缺失按非结局任务处理
        }
        _endingQuestToEnding = map;
    }

    private HashSet<string> LoadDialogueConditions(string qid)
    {
        if (_dialogueConds.TryGetValue(qid, out var cached)) return cached;

        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (MongoId.IsValidMongoId(qid)
                && _templateTable.Quests.TryGetValue(new MongoId(qid), out var quest)
                && quest?.Conditions?.AvailableForFinish != null)
            {
                foreach (var c in quest.Conditions.AvailableForFinish)
                {
                    if (c == null) continue;
                    if (c.ConditionType == "GlobalVariableValue" && c.Id != null)
                        set.Add(c.Id.ToString());
                }
            }
        }
        catch
        {
            // 模板缺失按非对话任务处理
        }

        _dialogueConds[qid] = set;
        return set;
    }

    private void EnsureCondMap()
    {
        if (_condToQuest != null) return;

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in _templateTable.Quests)
        {
            var qid = kv.Key.ToString();
            var conds = kv.Value?.Conditions;
            if (conds == null) continue;
            Add(conds.Started, qid);
            Add(conds.AvailableForFinish, qid);
            Add(conds.AvailableForStart, qid);
            Add(conds.Success, qid);
            Add(conds.Fail, qid);
            Add(conds.AutoStart, qid);
        }
        _condToQuest = map;

        void Add(List<QuestCondition>? list, string questId)
        {
            if (list == null) return;
            foreach (var c in list)
            {
                if (c?.Id == null) continue;
                map[c.Id.ToString()] = questId;
            }
        }
    }
}
