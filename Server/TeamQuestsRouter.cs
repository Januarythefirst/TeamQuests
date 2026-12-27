using System.Text.Json;
using System.Text.Json.Serialization;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Profile;
using SPTarkov.Server.Core.Models.Utils;
using SPTarkov.Server.Core.Servers;
using SPTarkov.Server.Core.Utils;

namespace TeamQuests;

/// <summary>
/// 队伍管理 HTTP 路由（客户端插件轮询/操作）：
///   GET  /teamquests/state    当前状态（自己的队伍、收到的/发出的邀请、可选档案列表）
///   POST /teamquests/invite   邀请某人 { targetId }
///   POST /teamquests/respond  回应邀请 { inviteId, accept }
///   POST /teamquests/leave    退出小队
///   POST /teamquests/kick     队长移出成员 { targetId }
/// 调用者身份 = 请求的 sessionId（SPT 自带鉴权）。
/// </summary>
[Injectable(TypePriority = OnLoadOrder.Routers + 1)]
public class TeamQuestsRouter : StaticRouter
{
    private static TeamRegistry _registry = default!;
    private static SaveServer _saveServer = default!;
    private static ISptLogger<TeamQuestsRouter> _logger = default!;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public TeamQuestsRouter(
        JsonUtil jsonUtil,
        TeamRegistry registry,
        SaveServer saveServer,
        ISptLogger<TeamQuestsRouter> logger)
        : base(jsonUtil, GetRoutes())
    {
        _registry = registry;
        _saveServer = saveServer;
        _logger = logger;
    }

    private static List<RouteAction> GetRoutes() =>
    [
        // 长轮询：带 since=已知版本 时，挂起直到版本变化（或 20 秒超时）再返回
        new RouteAction<StatePollRequest>(
            "/teamquests/state",
            async (url, info, sessionId, output, ct) => await HandleStateAsync(url, info, sessionId, ct)),

        new RouteAction<InviteRequest>(
            "/teamquests/invite",
            async (url, info, sessionId, output, ct) => await HandleInvite(url, info, sessionId)),

        new RouteAction<RespondRequest>(
            "/teamquests/respond",
            async (url, info, sessionId, output, ct) => await HandleRespond(url, info, sessionId)),

        new RouteAction<LeaveRequest>(
            "/teamquests/leave",
            async (url, info, sessionId, output, ct) => await HandleLeave(url, info, sessionId)),

        new RouteAction<ChoiceRequest>(
            "/teamquests/choice",
            async (url, info, sessionId, output, ct) => await HandleChoice(url, info, sessionId)),

        // 队长切换本队同步模式：false=个人对话（默认）；true=全同步（对话类任务与变量也跟队长）
        new RouteAction<ModeRequest>(
            "/teamquests/mode",
            async (url, info, sessionId, output, ct) => await HandleMode(url, info, sessionId)),

        new RouteAction<KickRequest>(
            "/teamquests/kick",
            async (url, info, sessionId, output, ct) => await HandleKick(url, info, sessionId)),

        // 客户端热刷新用：当前玩家的完整任务快照（任务状态/完成条件/计数/变量）
        new RouteAction<EmptyRequestData>(
            "/teamquests/queststate",
            async (url, info, sessionId, output, ct) => await HandleQuestState(url, info, sessionId)),
    ];

    // ================= 处理器 =================

    private static async ValueTask<string> HandleStateAsync(string url, StatePollRequest info, MongoId sessionId, CancellationToken cancellationToken)
    {
        try
        {
            var sid = sessionId.ToString();
            var since = info?.Since ?? 0;

            if (since > 0)
            {
                var deadline = DateTime.UtcNow.AddSeconds(20);
                while (_registry.Version == since && DateTime.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(200, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }

            return JsonSerializer.Serialize(BuildState(sid), JsonOpts);
        }
        catch (Exception ex)
        {
            _logger.Error($"[TeamQuests] state 失败: {ex}", ex);
            return JsonSerializer.Serialize(new StateResponse { Enabled = false }, JsonOpts);
        }
    }

    private static StateResponse BuildState(string sid)
    {
        var res = new StateResponse
        {
            Enabled = _registry.Enabled,
            Version = _registry.Version,
            PendingChoice = _registry.HasPendingChoice(sid),
            QuestVersion = _registry.QuestVersionOf(sid),
            Self = ProfileRefOf(sid),
        };

        var team = _registry.GetTeamOf(sid);
        if (team != null)
        {
            res.Team = new TeamView
            {
                Id = team.Id,
                LeaderId = team.LeaderId,
                Members = team.Members.Select(ProfileRefOf).ToList(),
                FullSync = team.FullSync,
            };
        }

        foreach (var inv in _registry.GetInvitesTo(sid))
        {
            var from = ProfileRefOf(inv.FromId);
            res.Invites.Add(new InviteView { Id = inv.Id, FromId = inv.FromId, FromNickname = from.Nickname });
        }

        foreach (var inv in _registry.GetInvitesFrom(sid))
        {
            var to = ProfileRefOf(inv.ToId);
            res.SentInvites.Add(new SentInviteView { Id = inv.Id, ToId = inv.ToId, ToNickname = to.Nickname });
        }

        try
        {
            foreach (var kv in _saveServer.GetProfiles())
            {
                res.Profiles.Add(ProfileRefOf(kv.Key.ToString()));
            }
        }
        catch (Exception ex)
        {
            _logger.Error($"[TeamQuests] 读取档案列表失败: {ex.Message}", ex);
        }

        res.Profiles.Sort((a, b) => string.Compare(a.Nickname, b.Nickname, StringComparison.OrdinalIgnoreCase));
        return res;
    }

    private static ValueTask<string> HandleInvite(string url, InviteRequest info, MongoId sessionId)
    {
        var sid = sessionId.ToString();
        var target = info?.TargetId?.Trim();
        if (string.IsNullOrEmpty(target)) return Fail("missing_target");
        if (!ProfileExists(target)) return Fail("target_not_found");

        var (ok, error) = _registry.Invite(sid, target);
        if (ok) _logger.Info($"[TeamQuests] {sid} 邀请 {target}", null);
        return Result(ok, error);
    }

    private static ValueTask<string> HandleRespond(string url, RespondRequest info, MongoId sessionId)
    {
        var sid = sessionId.ToString();
        var inviteId = info?.InviteId?.Trim();
        if (string.IsNullOrEmpty(inviteId)) return Fail("missing_invite_id");

        var (ok, error) = info!.Accept
            ? _registry.Accept(sid, inviteId)
            : _registry.Decline(sid, inviteId);
        return Result(ok, error);
    }

    private static ValueTask<string> HandleLeave(string url, LeaveRequest info, MongoId sessionId)
    {
        var (ok, error) = _registry.Leave(sessionId.ToString(), info?.Restore ?? false);
        return Result(ok, error);
    }

    private static ValueTask<string> HandleChoice(string url, ChoiceRequest info, MongoId sessionId)
    {
        var (ok, error) = _registry.ResolvePendingChoice(sessionId.ToString(), info?.Restore ?? false);
        return Result(ok, error);
    }

    private static ValueTask<string> HandleMode(string url, ModeRequest info, MongoId sessionId)
    {
        var (ok, error) = _registry.SetFullSync(sessionId.ToString(), info?.FullSync ?? false);
        return Result(ok, error);
    }

    private static ValueTask<string> HandleQuestState(string url, EmptyRequestData info, MongoId sessionId)
    {
        try
        {
            var pmc = _saveServer.GetProfile(sessionId)?.CharacterData?.PmcData;
            if (pmc == null) return new ValueTask<string>("{}");
            var snap = TeamAlignment.Capture(pmc);
            return new ValueTask<string>(JsonSerializer.Serialize(snap, JsonOpts));
        }
        catch (Exception ex)
        {
            _logger.Error($"[TeamQuests] queststate 失败: {ex}", ex);
            return new ValueTask<string>("{}");
        }
    }

    private static ValueTask<string> HandleKick(string url, KickRequest info, MongoId sessionId)
    {
        var target = info?.TargetId?.Trim();
        if (string.IsNullOrEmpty(target)) return Fail("missing_target");
        var (ok, error) = _registry.Kick(sessionId.ToString(), target);
        return Result(ok, error);
    }

    // ================= 辅助 =================

    private static ValueTask<string> Result(bool ok, string? error)
        => new(JsonSerializer.Serialize(new OpResponse { Ok = ok, Error = error }, JsonOpts));

    private static ValueTask<string> Fail(string error)
        => new(JsonSerializer.Serialize(new OpResponse { Ok = false, Error = error }, JsonOpts));

    private static bool ProfileExists(string id)
    {
        try
        {
            return _saveServer.ProfileExists(new MongoId(id));
        }
        catch
        {
            return false;
        }
    }

    private static ProfileRef ProfileRefOf(string id)
    {
        try
        {
            var profile = _saveServer.GetProfile(new MongoId(id));
            var pmc = profile?.CharacterData?.PmcData;
            var nickname = pmc?.Info?.Nickname;
            if (string.IsNullOrWhiteSpace(nickname)) nickname = profile?.ProfileInfo?.Username;
            if (string.IsNullOrWhiteSpace(nickname)) nickname = id;
            return new ProfileRef
            {
                Id = id,
                Nickname = nickname!,
                Level = pmc?.Info?.Level ?? 0,
            };
        }
        catch
        {
            return new ProfileRef { Id = id, Nickname = id, Level = 0 };
        }
    }

    // ================= DTO =================

    public sealed class InviteRequest : IRequestData
    {
        [JsonPropertyName("targetId")] public string? TargetId { get; set; }
    }

    public sealed class RespondRequest : IRequestData
    {
        [JsonPropertyName("inviteId")] public string? InviteId { get; set; }
        [JsonPropertyName("accept")] public bool Accept { get; set; }
    }

    public sealed class KickRequest : IRequestData
    {
        [JsonPropertyName("targetId")] public string? TargetId { get; set; }
    }

    public sealed class StatePollRequest : IRequestData
    {
        [JsonPropertyName("since")] public long Since { get; set; }
    }

    public sealed class LeaveRequest : IRequestData
    {
        [JsonPropertyName("restore")] public bool Restore { get; set; }
    }

    public sealed class ChoiceRequest : IRequestData
    {
        [JsonPropertyName("restore")] public bool Restore { get; set; }
    }

    public sealed class ModeRequest : IRequestData
    {
        [JsonPropertyName("fullSync")] public bool FullSync { get; set; }
    }

    public sealed class OpResponse
    {
        [JsonPropertyName("ok")] public bool Ok { get; set; }
        [JsonPropertyName("error")] public string? Error { get; set; }
    }

    public sealed class StateResponse
    {
        [JsonPropertyName("enabled")] public bool Enabled { get; set; }
        [JsonPropertyName("version")] public long Version { get; set; }
        [JsonPropertyName("pendingChoice")] public bool PendingChoice { get; set; }
        [JsonPropertyName("questVersion")] public long QuestVersion { get; set; }
        [JsonPropertyName("self")] public ProfileRef? Self { get; set; }
        [JsonPropertyName("team")] public TeamView? Team { get; set; }
        [JsonPropertyName("invites")] public List<InviteView> Invites { get; set; } = new();
        [JsonPropertyName("sentInvites")] public List<SentInviteView> SentInvites { get; set; } = new();
        [JsonPropertyName("profiles")] public List<ProfileRef> Profiles { get; set; } = new();
    }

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
}
