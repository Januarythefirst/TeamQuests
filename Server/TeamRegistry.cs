using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Servers;

namespace TeamQuests;

/// <summary>
/// 动态队伍注册表：内存中的队伍/邀请状态 + teams.json 持久化（放模组目录）。
/// config.json 里的 teams 只在首次运行（还没有 teams.json）时作为种子导入，之后以 teams.json 为准。
/// </summary>
[Injectable(InjectionType.Singleton)]
public class TeamRegistry
{
    private readonly ISptLogger<TeamRegistry> _logger;
    private readonly SaveServer _saveServer;
    private readonly QuestClassifier _classifier;
    private readonly object _lock = new();
    private readonly string _dataPath;
    private readonly TeamQuestsConfig _config;
    private TeamsFile _data = new();
    private long _version;
    private readonly Dictionary<string, long> _questVersions = new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };
    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public bool Enabled => _config.Enabled;
    public bool LogSync => _config.LogSync;

    /// <summary>状态版本号：任何队伍/邀请/备份变更都 +1（长轮询等它变化）</summary>
    public long Version
    {
        get { lock (_lock) return _version; }
    }

    public long QuestVersionOf(string sessionId)
    {
        lock (_lock)
            return _questVersions.TryGetValue(sessionId, out var v) ? v : 0;
    }

    /// <summary>某玩家档案里的任务数据被我们改过（镜像/对齐/恢复）→ 通知其客户端热刷新任务簿</summary>
    public void NotifyQuestsChanged(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId)) return;
        lock (_lock)
        {
            _questVersions[sessionId] = (_questVersions.TryGetValue(sessionId, out var v) ? v : 0) + 1;
            _version++; // 唤醒所有长轮询
        }
    }

    public int TeamCount
    {
        get { lock (_lock) return _data.Teams.Count; }
    }

    public int MemberCount
    {
        get { lock (_lock) return _data.Teams.Sum(t => t.Members.Count); }
    }

    public TeamRegistry(ISptLogger<TeamRegistry> logger, SaveServer saveServer, QuestClassifier classifier)
    {
        _logger = logger;
        _saveServer = saveServer;
        _classifier = classifier;

        var dir = System.IO.Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? AppContext.BaseDirectory;
        _config = TeamQuestsConfigLoader.LoadOrCreate(dir);
        _dataPath = System.IO.Path.Combine(dir, "teams.json");
        LoadOrSeed();
    }

    private static bool Eq(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // ================= 读取 =================

    public string[]? GetTeamMembers(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId)) return null;
        lock (_lock)
        {
            var team = FindTeamByMember(sessionId);
            return team?.Members.ToArray();
        }
    }

    public TeamData? GetTeamOf(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId)) return null;
        lock (_lock)
        {
            var team = FindTeamByMember(sessionId);
            return team == null ? null : CloneTeam(team);
        }
    }

    public List<InviteData> GetInvitesTo(string sessionId)
    {
        lock (_lock)
        {
            PruneExpiredInvites();
            return _data.Invites.Where(i => Eq(i.ToId, sessionId)).Select(CloneInvite).ToList();
        }
    }

    public List<InviteData> GetInvitesFrom(string sessionId)
    {
        lock (_lock)
        {
            PruneExpiredInvites();
            return _data.Invites.Where(i => Eq(i.FromId, sessionId)).Select(CloneInvite).ToList();
        }
    }

    // ================= 变更 =================

    /// <summary>A 邀请 B。若 B 之前已向 A 发过邀请，视为直接接受（互相邀请=入队）。</summary>
    public (bool ok, string? error) Invite(string fromId, string toId)
    {
        if (string.IsNullOrEmpty(fromId) || string.IsNullOrEmpty(toId)) return (false, "bad_request");
        if (Eq(fromId, toId)) return (false, "self_invite");

        lock (_lock)
        {
            PruneExpiredInvites();

            var fromTeam = FindTeamByMember(fromId);
            var toTeam = FindTeamByMember(toId);
            if (toTeam != null)
                return (false, fromTeam != null && fromTeam.Id == toTeam.Id ? "target_in_team" : "target_in_other_team");

            // 对方已经邀请过我 → 直接接受对方的邀请
            var reverse = _data.Invites.FirstOrDefault(i => Eq(i.FromId, toId) && Eq(i.ToId, fromId));
            if (reverse != null)
            {
                var (ok, err) = AcceptLocked(fromId, reverse.Id);
                if (!ok) return (false, err);
                SaveLocked();
                return (true, null);
            }

            var existing = _data.Invites.FirstOrDefault(i => Eq(i.FromId, fromId) && Eq(i.ToId, toId));
            if (existing != null)
            {
                existing.CreatedAt = NowMs();
                SaveLocked();
                return (true, null);
            }

            _data.Invites.Add(new InviteData
            {
                Id = Guid.NewGuid().ToString("N"),
                FromId = fromId,
                ToId = toId,
                CreatedAt = NowMs(),
            });
            SaveLocked();
            return (true, null);
        }
    }

    public (bool ok, string? error) Accept(string responderId, string inviteId)
    {
        lock (_lock)
        {
            PruneExpiredInvites();
            var (ok, err) = AcceptLocked(responderId, inviteId);
            if (ok) SaveLocked();
            return (ok, err);
        }
    }

    private (bool ok, string? error) AcceptLocked(string responderId, string inviteId)
    {
        var inv = _data.Invites.FirstOrDefault(i => Eq(i.Id, inviteId));
        if (inv == null) return (false, "invite_expired");
        if (!Eq(inv.ToId, responderId)) return (false, "invite_not_yours");
        if (FindTeamByMember(responderId) != null) return (false, "already_in_team");
        if (FindTeamByMember(inv.FromId) == null && !ExistsProfile(inv.FromId)) return (false, "inviter_missing");

        var fromTeam = FindTeamByMember(inv.FromId);
        TeamData team;
        if (fromTeam != null)
        {
            fromTeam.Members.Add(responderId);
            team = fromTeam;
        }
        else
        {
            team = new TeamData
            {
                Id = Guid.NewGuid().ToString("N"),
                LeaderId = inv.FromId,
                Members = new List<string> { inv.FromId, responderId },
            };
            _data.Teams.Add(team);
        }

        // 入队后其它发给我的邀请都作废
        _data.Invites.RemoveAll(i => Eq(i.ToId, responderId));
        _logger.Info($"[TeamQuests] {responderId} 接受 {inv.FromId} 的邀请，入队", null);

        // 成员跟随队长：先备份成员原有进度，再整份复制队长当前进度
        AlignMemberToLeaderLocked(responderId, team.LeaderId, team.Id);
        return (true, null);
    }

    public (bool ok, string? error) Decline(string responderId, string inviteId)
    {
        lock (_lock)
        {
            PruneExpiredInvites();
            var inv = _data.Invites.FirstOrDefault(i => Eq(i.Id, inviteId));
            if (inv == null) return (false, "invite_expired");
            if (!Eq(inv.ToId, responderId)) return (false, "invite_not_yours");
            _data.Invites.Remove(inv);
            SaveLocked();
            return (true, null);
        }
    }

    /// <summary>主动退队：restore=true 恢复到入队前的进度快照，false 保留队伍进度</summary>
    public (bool ok, string? error) Leave(string sessionId, bool restore)
    {
        lock (_lock)
        {
            var team = FindTeamByMember(sessionId);
            if (team == null) return (false, "not_in_team");

            ApplyMemberChoiceLocked(sessionId, restore);

            team.Members.RemoveAll(m => Eq(m, sessionId));
            if (team.Members.Count <= 1)
            {
                MarkTeamDissolvedLocked(team);
                _data.Teams.Remove(team);
            }
            else if (Eq(team.LeaderId, sessionId))
            {
                team.LeaderId = team.Members[0];
            }

            _logger.Info($"[TeamQuests] {sessionId} 退出小队（{(restore ? "恢复入队前进度" : "保留队伍进度")}）", null);
            SaveLocked();
            return (true, null);
        }
    }

    public (bool ok, string? error) Kick(string actorId, string targetId)
    {
        lock (_lock)
        {
            var team = FindTeamByMember(actorId);
            if (team == null) return (false, "not_in_team");
            if (!Eq(team.LeaderId, actorId)) return (false, "leader_only_kick");
            if (Eq(actorId, targetId)) return (false, "cannot_kick_self");
            if (!team.Members.Any(m => Eq(m, targetId))) return (false, "target_not_in_team");

            team.Members.RemoveAll(m => Eq(m, targetId));

            // 被移出的人：备份转为「待选择」，下次登录时弹窗问保留队伍进度还是恢复入队前进度
            var key = targetId.ToLowerInvariant();
            if (_data.Backups.TryGetValue(key, out var backup) && backup != null)
                backup.PendingChoice = true;

            if (team.Members.Count <= 1)
            {
                MarkTeamDissolvedLocked(team);
                _data.Teams.Remove(team);
            }

            _logger.Info($"[TeamQuests] {actorId} 把 {targetId} 移出小队", null);
            SaveLocked();
            return (true, null);
        }
    }

    /// <summary>被移出/队伍解散后，玩家下次登录处理待选择：restore=true 恢复入队前进度，false 保留退队时进度</summary>
    public (bool ok, string? error) ResolvePendingChoice(string sessionId, bool restore)
    {
        lock (_lock)
        {
            var key = sessionId.ToLowerInvariant();
            if (!_data.Backups.TryGetValue(key, out var backup) || backup == null || !backup.PendingChoice)
                return (false, "no_pending_choice");

            ApplyMemberChoiceLocked(sessionId, restore);
            SaveLocked();
            return (true, null);
        }
    }

    public bool HasPendingChoice(string sessionId)
    {
        lock (_lock)
        {
            return _data.Backups.TryGetValue(sessionId.ToLowerInvariant(), out var b) && b != null && b.PendingChoice;
        }
    }

    // ================= 跟随 / 备份 =================

    /// <summary>
    /// 成员入队（或切换全同步时）：备份成员当前进度快照，然后把队长的进度复制给成员。
    /// 个人对话模式（默认）：跳过「对话类任务」（含 GlobalVariableValue 完成条件的），对话留各人自己完成；
    /// 全同步模式：整份复制（含对话类任务、计数与对话变量）。
    /// </summary>
    private void AlignMemberToLeaderLocked(string memberId, string leaderId, string teamId, bool overwriteBackup = true)
    {
        if (Eq(memberId, leaderId)) return;
        var memberPmc = GetPmc(memberId);
        var leaderPmc = GetPmc(leaderId);
        if (memberPmc == null || leaderPmc == null) return;

        var memberSnap = TeamAlignment.Capture(memberPmc);
        var backupKey = memberId.ToLowerInvariant();
        if (overwriteBackup || !_data.Backups.TryGetValue(backupKey, out var existing) || existing?.Snapshot == null)
        {
            _data.Backups[backupKey] = new MemberBackup
            {
                SessionId = memberId,
                TeamId = teamId,
                TakenAt = NowMs(),
                PendingChoice = false,
                Snapshot = memberSnap,
            };
        }

        bool fullSync = FindTeamByMember(memberId)?.FullSync == true;
        var leaderSnap = TeamAlignment.Capture(leaderPmc);
        QuestSnapshot merged;

        if (fullSync)
        {
            // 全同步：任务 + 计数 + 对话变量整份跟队长
            merged = leaderSnap;
        }
        else
        {
            merged = new QuestSnapshot();

            // 1) 队长侧任务：跳过对话类任务（它们不跟随完成态）
            foreach (var q in leaderSnap.Quests)
                if (!_classifier.IsDialogueQuest(q.Qid)) merged.Quests.Add(q);
            // 2) 成员自己的对话类任务保持原样
            foreach (var q in memberSnap.Quests)
                if (_classifier.IsDialogueQuest(q.Qid)) merged.Quests.Add(q);

            // 3) 计数：队长的（跳过对话类任务的计数）+ 成员自己对话类任务的计数
            foreach (var kv in leaderSnap.Counters)
                if (!_classifier.IsConditionOfDialogueQuest(kv.Key)) merged.Counters[kv.Key] = kv.Value;
            foreach (var kv in memberSnap.Counters)
                if (_classifier.IsConditionOfDialogueQuest(kv.Key) && !merged.Counters.ContainsKey(kv.Key))
                    merged.Counters[kv.Key] = kv.Value;

            // 4) 对话/全局变量保持成员自己的
            merged.Variables = memberSnap.Variables;
        }

        TeamAlignment.Apply(memberPmc, merged);
        _logger.Info(fullSync
            ? $"[TeamQuests] {memberId} 入队，已备份原进度并全同步跟随队长 {leaderId}（含对话类任务与变量）"
            : $"[TeamQuests] {memberId} 入队，已备份原进度并跟随队长 {leaderId}（对话类任务保持各自进度）", null);
        PersistProfile(memberId);
        NotifyQuestsChanged(memberId);
    }

    /// <summary>队长切换本队同步模式：false=个人对话（默认），true=全同步（对话类任务/对话变量也跟队长）</summary>
    public (bool ok, string? error) SetFullSync(string sessionId, bool fullSync)
    {
        lock (_lock)
        {
            var team = FindTeamByMember(sessionId);
            if (team == null) return (false, "not_in_team");
            if (!Eq(team.LeaderId, sessionId)) return (false, "leader_only_mode");
            if (team.FullSync == fullSync) return (true, null);

            team.FullSync = fullSync;
            _logger.Info($"[TeamQuests] {sessionId} 把小队同步模式切换为 {(fullSync ? "全同步（含对话类任务与变量）" : "个人对话")}", null);

            if (fullSync)
            {
                // 立刻把全员对齐到队长（不覆盖各自的入队前备份）
                foreach (var m in team.Members.ToList())
                    if (!Eq(m, team.LeaderId)) AlignMemberToLeaderLocked(m, team.LeaderId, team.Id, overwriteBackup: false);
            }

            SaveLocked();
            return (true, null);
        }
    }

    private void ApplyMemberChoiceLocked(string sessionId, bool restore)
    {
        var key = sessionId.ToLowerInvariant();
        if (!_data.Backups.TryGetValue(key, out var backup) || backup == null || backup.Snapshot == null) return;

        if (restore)
        {
            var pmc = GetPmc(sessionId);
            if (pmc != null)
            {
                TeamAlignment.Apply(pmc, backup.Snapshot);
                _logger.Info($"[TeamQuests] {sessionId} 已恢复入队前的任务进度", null);
                PersistProfile(sessionId);
                NotifyQuestsChanged(sessionId);
            }
        }

        _data.Backups.Remove(key);
    }

    /// <summary>
    /// 主动把档案写盘并等写完（我们直接改内存档案后调用；失败只记日志）。
    /// 必须同步等写完：SPT 5.0 的任务完成/交付路径不写盘，只有 60s 周期保存，关服也不落盘；
    /// 不等写完就返回的话，关服时会出现一边已写盘一边回档（issue #1）。
    /// </summary>
    public void PersistProfile(string sessionId)
    {
        try
        {
            var id = new SPTarkov.Server.Core.Models.Common.MongoId(sessionId);
            _saveServer.SaveProfileAsync(id).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            _logger.Error($"[TeamQuests] 保存档案 {sessionId} 失败: {ex.Message}", ex);
        }
    }

    /// <summary>队伍解散时，仍留在队里的成员（若有）的备份转为「待选择」</summary>
    private void MarkTeamDissolvedLocked(TeamData team)
    {
        foreach (var memberId in team.Members)
        {
            if (_data.Backups.TryGetValue(memberId.ToLowerInvariant(), out var backup) && backup != null && !backup.PendingChoice)
            {
                backup.PendingChoice = true;
                _logger.Info($"[TeamQuests] 队伍解散，{memberId} 下次登录可选择保留退队时进度或恢复入队前进度", null);
            }
        }
    }

    private SPTarkov.Server.Core.Models.Eft.Common.PmcData? GetPmc(string sessionId)
    {
        try
        {
            return _saveServer.GetProfile(new SPTarkov.Server.Core.Models.Common.MongoId(sessionId))?.CharacterData?.PmcData;
        }
        catch
        {
            return null;
        }
    }

    // ================= 内部 =================

    private bool ExistsProfile(string profileId)
    {
        try
        {
            return _saveServer.ProfileExists(new SPTarkov.Server.Core.Models.Common.MongoId(profileId));
        }
        catch
        {
            return false;
        }
    }

    private TeamData? FindTeamByMember(string sessionId)
        => _data.Teams.FirstOrDefault(t => t.Members.Any(m => Eq(m, sessionId)));

    private void PruneExpiredInvites()
    {
        var cutoff = NowMs() - 60 * 60 * 1000; // 邀请 1 小时过期
        if (_data.Invites.RemoveAll(i => i.CreatedAt < cutoff) > 0)
            SaveLocked();
    }

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static TeamData CloneTeam(TeamData t) => new()
    {
        Id = t.Id,
        LeaderId = t.LeaderId,
        Members = new List<string>(t.Members),
        FullSync = t.FullSync,
    };

    private static InviteData CloneInvite(InviteData i) => new()
    {
        Id = i.Id,
        FromId = i.FromId,
        ToId = i.ToId,
        CreatedAt = i.CreatedAt,
    };

    private void LoadOrSeed()
    {
        lock (_lock)
        {
            if (File.Exists(_dataPath))
            {
                try
                {
                    _data = JsonSerializer.Deserialize<TeamsFile>(File.ReadAllText(_dataPath), ReadOptions) ?? new TeamsFile();
                    _data.Teams ??= new List<TeamData>();
                    _data.Invites ??= new List<InviteData>();
                    _data.Backups ??= new Dictionary<string, MemberBackup>();

                    // 清理异常数据（成员 < 2 的队）
                    _data.Teams.RemoveAll(t => t?.Members == null || t.Members.Count < 2);
                    foreach (var t in _data.Teams)
                    {
                        if (string.IsNullOrEmpty(t.LeaderId) || !t.Members.Any(m => Eq(m, t.LeaderId)))
                            t.LeaderId = t.Members[0];
                    }

                    return;
                }
                catch (Exception ex)
                {
                    _logger.Error($"[TeamQuests] 读取 teams.json 失败，将以空队伍启动（原文件保留不动）: {ex.Message}", ex);
                    _data = new TeamsFile();
                    return;
                }
            }

            // 首次运行：从 config.json 的 teams 撒种
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var seed in _config.Teams)
            {
                if (seed?.Members == null) continue;
                var members = seed.Members
                    .Where(m => !string.IsNullOrWhiteSpace(m))
                    .Select(m => m.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Where(m => !used.Contains(m))
                    .ToList();
                if (members.Count < 2) continue;

                foreach (var m in members) used.Add(m);
                _data.Teams.Add(new TeamData
                {
                    Id = Guid.NewGuid().ToString("N"),
                    LeaderId = members[0],
                    Members = members,
                });
            }

            if (_data.Teams.Count > 0)
            {
                SaveLocked();
                _logger.Info($"[TeamQuests] 已从 config.json 导入 {_data.Teams.Count} 支队伍到 teams.json", null);
            }
        }
    }

    private void SaveLocked()
    {
        _version++;
        try
        {
            File.WriteAllText(_dataPath, JsonSerializer.Serialize(_data, WriteOptions));
        }
        catch (Exception ex)
        {
            _logger.Error($"[TeamQuests] 写 teams.json 失败: {ex.Message}", ex);
        }
    }
}

public sealed class TeamsFile
{
    [JsonPropertyName("teams")]
    public List<TeamData> Teams { get; set; } = new();

    [JsonPropertyName("invites")]
    public List<InviteData> Invites { get; set; } = new();

    [JsonPropertyName("backups")]
    public Dictionary<string, MemberBackup> Backups { get; set; } = new();
}

/// <summary>成员入队前（或入队时）的任务进度备份</summary>
public sealed class MemberBackup
{
    [JsonPropertyName("sessionId")]
    public string SessionId { get; set; } = "";

    [JsonPropertyName("teamId")]
    public string TeamId { get; set; } = "";

    [JsonPropertyName("takenAt")]
    public long TakenAt { get; set; }

    /// <summary>被移出/队伍解散 → true：下次登录弹窗问保留队伍进度还是恢复入队前进度</summary>
    [JsonPropertyName("pendingChoice")]
    public bool PendingChoice { get; set; }

    [JsonPropertyName("snapshot")]
    public QuestSnapshot? Snapshot { get; set; }
}

public sealed class TeamData
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("leaderId")]
    public string LeaderId { get; set; } = "";

    [JsonPropertyName("members")]
    public List<string> Members { get; set; } = new();

    /// <summary>false=个人对话（默认，对话类任务各自做）；true=全同步（对话类任务与对话变量也跟队长）</summary>
    [JsonPropertyName("fullSync")]
    public bool FullSync { get; set; }
}

public sealed class InviteData
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("fromId")]
    public string FromId { get; set; } = "";

    [JsonPropertyName("toId")]
    public string ToId { get; set; } = "";

    [JsonPropertyName("createdAt")]
    public long CreatedAt { get; set; }
}
