using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using SPTushonka.Common.Http;

namespace TeamQuests.Client;

public sealed class ProfileRef
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("nickname")] public string Nickname { get; set; } = "";
    [JsonPropertyName("level")] public int Level { get; set; }
}

public sealed class TeamView
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("leaderId")] public string LeaderId { get; set; } = "";
    [JsonPropertyName("members")] public List<ProfileRef> Members { get; set; } = new();
    [JsonPropertyName("fullSync")] public bool FullSync { get; set; }
}

public sealed class InviteView
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("fromId")] public string FromId { get; set; } = "";
    [JsonPropertyName("fromNickname")] public string FromNickname { get; set; } = "";
}

public sealed class SentInviteView
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("toId")] public string ToId { get; set; } = "";
    [JsonPropertyName("toNickname")] public string ToNickname { get; set; } = "";
}

public sealed class StateDto
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("version")] public long Version { get; set; }
    [JsonPropertyName("pendingChoice")] public bool PendingChoice { get; set; }
    [JsonPropertyName("questVersion")] public long QuestVersion { get; set; }
    [JsonPropertyName("self")] public ProfileRef Self { get; set; }
    [JsonPropertyName("team")] public TeamView Team { get; set; }
    [JsonPropertyName("invites")] public List<InviteView> Invites { get; set; } = new();
    [JsonPropertyName("sentInvites")] public List<SentInviteView> SentInvites { get; set; } = new();
    [JsonPropertyName("profiles")] public List<ProfileRef> Profiles { get; set; } = new();
}

public sealed class OpResponse
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("error")] public string Error { get; set; }
}

// ===== /teamquests/queststate：客户端热刷新用的完整任务快照（对应服务端 TeamAlignment.Capture） =====

public sealed class QuestStateDto
{
    [JsonPropertyName("quests")] public List<QuestStateEntry> Quests { get; set; } = new();
    [JsonPropertyName("counters")] public Dictionary<string, QuestCounterDto> Counters { get; set; } = new();
    [JsonPropertyName("variables")] public Dictionary<string, int> Variables { get; set; } = new();
}

public sealed class QuestStateEntry
{
    [JsonPropertyName("qid")] public string Qid { get; set; } = "";
    [JsonPropertyName("startTime")] public long StartTime { get; set; }
    [JsonPropertyName("status")] public int Status { get; set; }
    [JsonPropertyName("statusTimers")] public Dictionary<int, double> StatusTimers { get; set; }
    [JsonPropertyName("completedConditions")] public List<string> CompletedConditions { get; set; }
    [JsonPropertyName("availableAfter")] public long? AvailableAfter { get; set; }
}

public sealed class QuestCounterDto
{
    [JsonPropertyName("value")] public int Value { get; set; }
}

/// <summary>客户端到 TeamQuests 服务端路由的调用封装（同步，需在后台线程调用）</summary>
internal static class ServerApi
{
    private static readonly JsonSerializerOptions ReadOpts = new() { PropertyNameCaseInsensitive = true };

    /// <summary>长轮询：since=已知版本，服务端挂起直到版本变化（或 ~20s 超时）再返回</summary>
    public static string FetchStateJson(long since)
        => RequestHandler.PostJson("/teamquests/state",
            JsonSerializer.Serialize(new Dictionary<string, object> { ["since"] = since }));

    public static StateDto ParseState(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        return JsonSerializer.Deserialize<StateDto>(json, ReadOpts);
    }

    public static string Invite(string targetId)
        => RequestHandler.PostJson("/teamquests/invite",
            JsonSerializer.Serialize(new Dictionary<string, object> { ["targetId"] = targetId }));

    public static string Respond(string inviteId, bool accept)
        => RequestHandler.PostJson("/teamquests/respond",
            JsonSerializer.Serialize(new Dictionary<string, object> { ["inviteId"] = inviteId, ["accept"] = accept }));

    /// <summary>主动退队：restore=true 恢复入队前进度，false 保留队伍进度</summary>
    public static string Leave(bool restore)
        => RequestHandler.PostJson("/teamquests/leave",
            JsonSerializer.Serialize(new Dictionary<string, object> { ["restore"] = restore }));

    /// <summary>被移出/队伍解散后的待选择：restore=true 恢复入队前进度，false 保留退队时进度</summary>
    public static string ResolveChoice(bool restore)
        => RequestHandler.PostJson("/teamquests/choice",
            JsonSerializer.Serialize(new Dictionary<string, object> { ["restore"] = restore }));

    /// <summary>热刷新用：服务端当前档案的完整任务快照（状态/完成条件/计数/变量）</summary>
    public static string FetchQuestStateJson()
        => RequestHandler.PostJson("/teamquests/queststate", "{}");

    public static string Kick(string targetId)
        => RequestHandler.PostJson("/teamquests/kick",
            JsonSerializer.Serialize(new Dictionary<string, object> { ["targetId"] = targetId }));

    /// <summary>队长切换本队同步模式：fullSync=true 全同步（对话类任务/变量也跟队长），false 个人对话（默认）</summary>
    public static string SetMode(bool fullSync)
        => RequestHandler.PostJson("/teamquests/mode",
            JsonSerializer.Serialize(new Dictionary<string, object> { ["fullSync"] = fullSync }));

    /// <summary>返回 null 表示成功，否则返回本地化后的错误文本（服务端发错误码，如 "target_in_team"）</summary>
    public static string ParseError(string respJson)
    {
        try
        {
            var r = JsonSerializer.Deserialize<OpResponse>(respJson, ReadOpts);
            if (r == null) return Loc.T("操作失败（空响应）", "Operation failed (empty response)");
            return r.Ok ? null : Loc.Error(r.Error);
        }
        catch
        {
            return Loc.T("操作失败（响应解析失败）", "Operation failed (bad response)");
        }
    }
}
