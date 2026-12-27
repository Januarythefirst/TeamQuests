using System;
using System.Collections.Generic;
using System.Linq;
using EFT.UI;
using Il2CppInterop.Runtime;
using TeamQuests.Client.Components;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace TeamQuests.Client.Ui;

/// <summary>
/// 任务页的「小队」页签：
/// - 克隆「行动任务」的页签按钮（UISpawnableToggle）改名「小队」接到同一个 ToggleGroup
/// - 选中时隐藏原任务内容（_tasksPanel / _mainQuestView），显示自建面板
/// - 面板内容随轮询状态重绘（成员 / 邀请 / 收到的邀请 / 操作按钮）
/// </summary>
internal static class TeamTab
{
    private const float X = 34f;
    private const float RowTextX = 48f;
    private const float BtnX = 520f;

    private static TasksScreen _screen;
    private static GameObject _tabGo;
    private static AnimatedToggle _tabToggle;
    private static TextMeshProUGUI _tabLabel;
    private static GameObject _panelGo;
    private static StateDto _state;
    private static string _feedback;
    private static bool _feedbackIsError;
    private static bool _pendingRender;
    private static bool _built;

    public static void SetState(StateDto state)
    {
        _state = state;
        _pendingRender = true;
    }

    public static void SetFeedback(string msg, bool isError)
    {
        _feedback = msg ?? "";
        _feedbackIsError = isError;
        _pendingRender = true;
    }

    public static void Tick()
    {
        if (!_built) return;
        RefreshTabLabel();
        if (_panelGo != null && _panelGo.activeSelf)
        {
            // 防御：万一任务页自身逻辑把原面板又激活了，再藏回去
            try
            {
                if ((_screen != null && _screen._tasksPanel != null && _screen._tasksPanel.gameObject.activeSelf)
                    || (_screen != null && _screen._mainQuestView != null && _screen._mainQuestView.gameObject.activeSelf))
                    HideVanillaContent();
            }
            catch { }
        }
        if (!_pendingRender) return;
        if (_panelGo == null || !_panelGo.activeSelf) return;
        _pendingRender = false;
        try { Render(); }
        catch (Exception ex) { Plugin.LogError($"[TeamQuests] 渲染小队面板失败: {ex}"); }
    }

    public static void Ensure(TasksScreen screen)
    {
        try
        {
            if (ReferenceEquals(_screen, screen) && _built && _tabGo != null)
            {
                ApplyVisibility();
                return;
            }
            _screen = screen;
            _built = false;
            _tabGo = null;
            _tabToggle = null;
            _tabLabel = null;
            _panelGo = null;
            _pendingRender = true;
            Build(screen);
        }
        catch (Exception ex)
        {
            Plugin.LogError($"[TeamQuests] 创建小队页签失败: {ex}");
        }
    }

    private static void Build(TasksScreen screen)
    {
        var spawner = screen._dailyQuestsToggleSpawner;
        var st = spawner?.SpawnableToggle;
        if (st == null)
        {
            Plugin.LogError("[TeamQuests] 找不到行动任务页签（_dailyQuestsToggleSpawner.SpawnableToggle 为 null）");
            return;
        }

        var stGo = st.gameObject;
        var clone = UnityEngine.Object.Instantiate(stGo, stGo.transform.parent);
        clone.name = "TeamQuestsTab";
        clone.transform.SetSiblingIndex(stGo.transform.GetSiblingIndex() + 1);

        var comp = clone.GetComponent(Il2CppType.Of<UISpawnableToggle>());
        var cloneSt = comp != null ? comp.TryCast<UISpawnableToggle>() : null;
        var label = cloneSt != null ? cloneSt._headerLabel : null;
        if (label != null)
        {
            var locComp = label.gameObject.GetComponent(Il2CppType.Of<LocalizedText>());
            var loc = locComp != null ? locComp.TryCast<LocalizedText>() : null;
            if (loc != null)
            {
                try { loc.LocalizationKey = ""; } catch { }
                try { loc.enabled = false; } catch { }
            }
            _tabLabel = label;
            label.text = Loc.T("小队", "Squad");
        }
        else
        {
            Plugin.LogError("[TeamQuests] 克隆页签上没找到 _headerLabel");
        }

        _tabToggle = cloneSt != null ? cloneSt.Toggle : null;
        if (_tabToggle != null)
        {
            // 克隆可能复制了源页签的选中态，先静默复位为未选中
            try { _tabToggle.ToggleSilent(false); } catch { }
            var act = DelegateSupport.ConvertDelegate<UnityEngine.Events.UnityAction<bool>>(new Action<bool>(OnTabToggled));
            _tabToggle.onValueChanged.AddListener(act);
        }
        else
        {
            Plugin.LogError("[TeamQuests] 克隆页签上没找到 Toggle");
        }
        _tabGo = clone;

        BuildPanel(screen);

        _built = true;
        Plugin.LogInfo($"[TeamQuests] 小队页签已注入（label={label != null} toggle={_tabToggle != null} panel={_panelGo != null}）");
        ApplyVisibility();
    }

    private static void BuildPanel(TasksScreen screen)
    {
        var tasksPanel = screen._tasksPanel;
        Transform parent = tasksPanel != null ? tasksPanel.transform.parent : null;
        if (parent == null) parent = screen.transform;

        _panelGo = new GameObject("TeamQuestsPanel", new Il2CppSystem.Type[] { Il2CppType.Of<RectTransform>() });
        _panelGo.transform.SetParent(parent, false);
        var rt = _panelGo.GetComponent(Il2CppType.Of<RectTransform>()).TryCast<RectTransform>();
        rt.anchorMin = Vector2.zero;
        rt.anchorMax = Vector2.one;
        rt.pivot = new Vector2(0.5f, 0.5f);
        rt.offsetMin = Vector2.zero;
        rt.offsetMax = Vector2.zero;
        rt.localScale = Vector3.one;

        var bg = _panelGo.AddComponent(Il2CppType.Of<Image>()).TryCast<Image>();
        bg.color = new Color(0.055f, 0.055f, 0.06f, 0.97f);
        bg.raycastTarget = true;

        _panelGo.SetActive(false);

        try
        {
            Plugin.LogInfo($"[TeamQuests] 面板父节点: {parent.name} (screen={screen.name})");
        }
        catch { }
    }

    /// <summary>页签文字跟随游戏当前语言（游戏内切语言不重启时，建页签时写死的文字要能跟着变）</summary>
    private static void RefreshTabLabel()
    {
        if (_tabLabel == null) return;
        try
        {
            var want = Loc.T("小队", "Squad");
            if (_tabLabel.text != want) _tabLabel.text = want;
        }
        catch { }
    }

    private static void ApplyVisibility()
    {
        if (_screen == null) return;
        bool on = _tabToggle != null && _tabToggle.isOn;
        if (_panelGo != null && _panelGo.activeSelf != on) _panelGo.SetActive(on);
        if (on)
        {
            HideVanillaContent();
            _pendingRender = true;
        }
    }

    private static void OnTabToggled(bool on)
    {
        try
        {
            if (_panelGo != null) _panelGo.SetActive(on);
            if (!on) return;

            HideVanillaContent();
            try { Render(); }
            catch (Exception ex) { Plugin.LogError($"[TeamQuests] 渲染小队面板失败: {ex}"); }
            _pendingRender = false;
        }
        catch (Exception ex)
        {
            Plugin.LogError($"[TeamQuests] 页签切换异常: {ex}");
        }
    }

    private static void HideVanillaContent()
    {
        if (_screen == null) return;
        try
        {
            if (_screen._tasksPanel != null) _screen._tasksPanel.gameObject.SetActive(false);
            if (_screen._mainQuestView != null) _screen._mainQuestView.gameObject.SetActive(false);
        }
        catch (Exception ex)
        {
            Plugin.LogError($"[TeamQuests] 隐藏任务内容异常: {ex}");
        }
    }

    // ================= 面板绘制 =================

    private static void Render()
    {
        if (_panelGo == null) return;
        var root = _panelGo.transform;
        UiKit.DestroyChildren(root);

        float y = 18f;
        UiKit.CreateText(root, "Title", X, y, 400f, 36f, Loc.T("小队", "Squad"), 26f, UiKit.White);
        y += 44f;

        if (!string.IsNullOrEmpty(_feedback))
        {
            UiKit.CreateText(root, "Feedback", X, y, 860f, 24f, _feedback, 15f,
                _feedbackIsError ? UiKit.ErrorColor : UiKit.Gold);
            y += 28f;
        }

        var state = _state;
        if (state == null)
        {
            UiKit.CreateText(root, "Loading", X, y, 500f, 24f, Loc.T("正在读取小队信息…", "Loading squad info…"), 16f, UiKit.Dim);
            return;
        }

        if (!state.Enabled)
        {
            UiKit.CreateText(root, "Disabled", X, y, 860f, 24f, Loc.T("服务端配置已禁用 TeamQuests（config.json enabled=false），任务进度不会同步。", "TeamQuests is disabled on the server (config.json enabled=false). Quest progress will not be synced."), 15f, UiKit.Dim);
            y += 30f;
        }

        var selfId = state.Self != null ? state.Self.Id : "";
        var team = state.Team;
        var invites = state.Invites ?? new List<InviteView>();

        // 收到的邀请
        if (invites.Count > 0 && team == null)
        {
            UiKit.CreateText(root, "InviteTitle", X, y, 300f, 28f, Loc.T("收到的邀请", "Incoming invites"), 20f, UiKit.Gold);
            y += 32f;
            foreach (var inv in invites)
            {
                if (inv == null) continue;
                var invId = inv.Id;
                UiKit.CreateText(root, "InvRow", RowTextX, y + 4f, 420f, 24f, Loc.F("{0} 邀请你加入小队", "{0} invited you to a squad", inv.FromNickname), 17f, UiKit.White);
                UiKit.CreateButton(root, "Accept", BtnX, y, 78f, 30f, Loc.T("同意", "Accept"), () =>
                {
                    TeamUiBehaviour.SubmitAction(() => ServerApi.Respond(invId, true), Loc.T("已加入小队", "Joined the squad"));
                }, UiKit.BtnBgAccept);
                UiKit.CreateButton(root, "Decline", BtnX + 88f, y, 78f, 30f, Loc.T("拒绝", "Decline"), () =>
                {
                    TeamUiBehaviour.SubmitAction(() => ServerApi.Respond(invId, false), null);
                }, UiKit.BtnBg);
                y += 40f;
            }
            y += 8f;
        }

        if (team != null)
        {
            UiKit.CreateText(root, "TeamTitle", X, y, 300f, 28f, Loc.T("小队成员", "Squad members"), 20f, UiKit.White);
            y += 32f;
            bool selfIsLeader = selfId == team.LeaderId;
            var members = team.Members ?? new List<ProfileRef>();
            foreach (var m in members)
            {
                if (m == null) continue;
                var isLeader = m.Id == team.LeaderId;
                var text = $"•  {m.Nickname}   Lv.{m.Level}" + (isLeader ? Loc.T("   （队长）", "   (Leader)") : "");
                UiKit.CreateText(root, "Member", RowTextX, y + 3f, 430f, 24f, text, 17f, isLeader ? UiKit.Gold : UiKit.White);
                if (selfIsLeader && m.Id != selfId)
                {
                    var mid = m.Id;
                    UiKit.CreateButton(root, "Kick", BtnX, y, 78f, 30f, Loc.T("移出", "Kick"), () =>
                    {
                        TeamUiBehaviour.SubmitAction(() => ServerApi.Kick(mid), Loc.T("已移出小队", "Kicked from the squad"));
                    }, UiKit.BtnBgDanger);
                }
                y += 40f;
            }
            y += 10f;

            // 同步模式：个人对话（默认）/ 全同步（队长可切换）
            var modeText = team.FullSync
                ? Loc.T("同步模式：全同步（对话也跟队长）", "Sync mode: Full sync (dialogues follow the leader)")
                : Loc.T("同步模式：个人对话（各自体验剧情）", "Sync mode: Personal dialogues (everyone sees the story)");
            UiKit.CreateText(root, "SyncMode", X, y, 470f, 24f, modeText, 15f, UiKit.Dim);
            if (selfIsLeader)
            {
                if (team.FullSync)
                {
                    UiKit.CreateButton(root, "SyncModeToggle", BtnX, y - 3f, 170f, 30f, Loc.T("切换为个人对话", "Use personal dialogues"), () =>
                    {
                        TeamUiBehaviour.SubmitAction(() => ServerApi.SetMode(false), Loc.T("已切换为个人对话", "Switched to personal dialogues"));
                    }, UiKit.BtnBg);
                }
                else
                {
                    UiKit.CreateButton(root, "SyncModeToggle", BtnX, y - 3f, 170f, 30f, Loc.T("切换为全同步", "Switch to full sync"), () =>
                    {
                        TeamUiBehaviour.SubmitAction(() => ServerApi.SetMode(true), Loc.T("已开启全同步", "Full sync enabled"));
                    }, UiKit.BtnBg);
                }
            }
            y += 40f;
        }
        else
        {
            UiKit.CreateText(root, "Hint", X, y, 860f, 24f, Loc.T("你还没有小队。邀请其他玩家，组队后相同任务的进度会自动共享。", "You are not in a squad yet. Invite other players — once you form a squad, progress on shared quests is synced automatically."), 16f, UiKit.Dim);
            y += 34f;
        }

        // 可邀请玩家
        UiKit.CreateText(root, "InvitePlayersTitle", X, y, 300f, 28f, Loc.T("邀请其他玩家", "Invite players"), 20f, UiKit.White);
        y += 32f;

        var memberIds = new HashSet<string>((team?.Members ?? new List<ProfileRef>())
            .Where(m => m != null && !string.IsNullOrEmpty(m.Id))
            .Select(m => m.Id));
        var sent = state.SentInvites ?? new List<SentInviteView>();
        int shown = 0;
        foreach (var p in state.Profiles ?? new List<ProfileRef>())
        {
            if (p == null || string.IsNullOrEmpty(p.Id)) continue;
            if (p.Id == selfId || memberIds.Contains(p.Id)) continue;

            var pid = p.Id;
            UiKit.CreateText(root, "Player", RowTextX, y + 3f, 430f, 24f, $"•  {p.Nickname}   Lv.{p.Level}", 17f, UiKit.White);
            if (sent.Any(s => s != null && s.ToId == pid))
            {
                UiKit.CreateText(root, "Sent", BtnX, y + 6f, 220f, 22f, Loc.T("已邀请，等待回应", "Invited, waiting for reply"), 14f, UiKit.Dim);
            }
            else
            {
                UiKit.CreateButton(root, "Invite", BtnX, y, 78f, 30f, Loc.T("邀请", "Invite"), () =>
                {
                    TeamUiBehaviour.SubmitAction(() => ServerApi.Invite(pid), Loc.T("已发送邀请", "Invite sent"));
                }, UiKit.BtnBg);
            }
            y += 40f;
            shown++;
        }
        if (shown == 0)
        {
            UiKit.CreateText(root, "NoPlayers", RowTextX, y, 400f, 24f, Loc.T("没有其他可邀请的玩家", "No other players to invite"), 15f, UiKit.Dim);
            y += 34f;
        }

        if (team != null)
        {
            y += 10f;
            UiKit.CreateButton(root, "Leave", X, y, 110f, 32f, Loc.T("退出小队", "Leave squad"), () =>
            {
                UiPopups.ShowConfirm(
                    Loc.T("退出小队", "Leave squad"),
                    Loc.T(
                        "退出后任务进度怎么处理？\n保留队伍进度：维持现在的进度\n恢复入队前进度：回到入队前的状态",
                        "What should happen to your quest progress?\nKeep squad progress: stay at the current progress\nRestore pre-join progress: go back to your state before joining"),
                    Loc.T("保留队伍进度", "Keep squad progress"),
                    () => TeamUiBehaviour.SubmitAction(() => ServerApi.Leave(false), Loc.T("已退出小队", "Left the squad")),
                    Loc.T("恢复入队前进度", "Restore pre-join progress"),
                    () => TeamUiBehaviour.SubmitAction(() => ServerApi.Leave(true), Loc.T("已退出小队，已恢复入队前进度", "Left the squad — pre-join progress restored")));
            }, UiKit.BtnBgDanger);
            y += 46f;
        }
    }
}
