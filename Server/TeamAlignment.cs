using System.Text.Json.Serialization;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Enums;

namespace TeamQuests;

/// <summary>
/// 任务状态快照：整份 Quests + TaskConditionCounters + Variables（对话/全局变量）。
/// 用途：入队时备份成员进度（退队可恢复）、「全量跟随队长」整体复制队长状态。
/// </summary>
public sealed class QuestSnapshot
{
    [JsonPropertyName("quests")] public List<QuestEntry> Quests { get; set; } = new();
    [JsonPropertyName("counters")] public Dictionary<string, CounterEntry> Counters { get; set; } = new();
    [JsonPropertyName("variables")] public Dictionary<string, int> Variables { get; set; } = new();
}

public sealed class QuestEntry
{
    [JsonPropertyName("qid")] public string Qid { get; set; } = "";
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("uid")] public string? Uid { get; set; }
    [JsonPropertyName("startTime")] public long StartTime { get; set; }
    [JsonPropertyName("status")] public int Status { get; set; }
    [JsonPropertyName("statusTimers")] public Dictionary<int, double>? StatusTimers { get; set; }
    [JsonPropertyName("completedConditions")] public List<string>? CompletedConditions { get; set; }
    [JsonPropertyName("availableAfter")] public long? AvailableAfter { get; set; }
}

public sealed class CounterEntry
{
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("value")] public int Value { get; set; }
    [JsonPropertyName("sourceId")] public string? SourceId { get; set; }
}

public static class TeamAlignment
{
    public static QuestSnapshot Capture(PmcData pmc)
    {
        var snap = new QuestSnapshot();

        if (pmc.Quests != null)
        {
            foreach (var q in pmc.Quests)
            {
                if (q == null) continue;
                snap.Quests.Add(new QuestEntry
                {
                    Qid = q.QId.ToString(),
                    Id = q.Id?.ToString(),
                    Uid = q.Uid?.ToString(),
                    StartTime = q.StartTime,
                    Status = (int)q.Status,
                    StatusTimers = q.StatusTimers != null
                        ? q.StatusTimers.ToDictionary(kv => (int)kv.Key, kv => kv.Value)
                        : null,
                    CompletedConditions = q.CompletedConditions != null ? new List<string>(q.CompletedConditions) : null,
                    AvailableAfter = q.AvailableAfter,
                });
            }
        }

        if (pmc.TaskConditionCounters != null)
        {
            foreach (var kv in pmc.TaskConditionCounters)
            {
                var c = kv.Value;
                if (c == null) continue;
                snap.Counters[kv.Key.ToString()] = new CounterEntry
                {
                    Id = c.Id?.ToString(),
                    Type = c.Type,
                    Value = c.Value ?? 0,
                    SourceId = c.SourceId?.ToString(),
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

    public static void Apply(PmcData pmc, QuestSnapshot snap)
    {
        var quests = new List<QuestStatus>();
        foreach (var e in snap.Quests)
        {
            if (string.IsNullOrEmpty(e.Qid)) continue;
            quests.Add(new QuestStatus
            {
                QId = new MongoId(e.Qid),
                Id = string.IsNullOrEmpty(e.Id) ? null : new MongoId(e.Id),
                Uid = string.IsNullOrEmpty(e.Uid) ? null : new MongoId(e.Uid),
                StartTime = e.StartTime,
                Status = (QuestStatusEnum)e.Status,
                StatusTimers = e.StatusTimers != null
                    ? e.StatusTimers.ToDictionary(kv => (QuestStatusEnum)kv.Key, kv => kv.Value)
                    : new Dictionary<QuestStatusEnum, double>(),
                CompletedConditions = e.CompletedConditions != null ? new List<string>(e.CompletedConditions) : null,
                AvailableAfter = e.AvailableAfter,
            });
        }
        pmc.Quests = quests;

        var counters = new Dictionary<MongoId, TaskConditionCounter>();
        foreach (var kv in snap.Counters)
        {
            var c = kv.Value;
            if (c == null || string.IsNullOrEmpty(kv.Key)) continue;
            counters[new MongoId(kv.Key)] = new TaskConditionCounter
            {
                Id = string.IsNullOrEmpty(c.Id) ? null : new MongoId(c.Id),
                Type = c.Type,
                Value = c.Value,
                SourceId = string.IsNullOrEmpty(c.SourceId) ? null : new MongoId(c.SourceId),
            };
        }
        pmc.TaskConditionCounters = counters;

        var vars = new Dictionary<MongoId, int>();
        foreach (var kv in snap.Variables)
        {
            if (string.IsNullOrEmpty(kv.Key)) continue;
            vars[new MongoId(kv.Key)] = kv.Value;
        }
        pmc.Variables = vars;
    }
}
