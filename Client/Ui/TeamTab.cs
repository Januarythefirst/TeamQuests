using System;
using System.Collections.Generic;
using System.Linq;
using EFT.UI;
using Il2CppInterop.Runtime;
using TeamQuests.Client.Components;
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
            label.text = "小队";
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
        UiKit.CreateText(root, "Title", X, y, 400f, 36f, "小队", 26f, UiKit.White);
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
            UiKit.CreateText(root, "Loading", X, y, 500f, 24f, "正在读取小队信息…", 16f, UiKit.Dim);
            return;
        }

        if (!state.Enabled)
        {
            UiKit.CreateText(root, "Disabled", X, y, 860f, 24f, "服务端配置已禁用 TeamQuests（config.json enabled=false），任务进度不会同步。", 15f, UiKit.Dim);
            y += 30f;
        }

        var selfId = state.Self != null ? state.Self.Id : "";
        var team = state.Team;
        var invites = state.Invites ?? new List<InviteView>();

        // 收到的邀请
        if (invites.Count > 0 && team == null)
        {
            UiKit.CreateText(root, "InviteTitle", X, y, 300f, 28f, "收到的邀请", 20f, UiKit.Gold);
            y += 32f;
            foreach (var inv in invites)
            {
                if (inv == null) continue;
                var invId = inv.Id;
                UiKit.CreateText(root, "InvRow", RowTextX, y + 4f, 420f, 24f, $"{inv.FromNickname} 邀请你加入小队", 17f, UiKit.White);
                UiKit.CreateButton(root, "Accept", BtnX, y, 78f, 30f, "同意", () =>
                {
                    TeamUiBehaviour.SubmitAction(() => ServerApi.Respond(invId, true), "已加入小队");
                }, UiKit.BtnBgAccept);
                UiKit.CreateButton(root, "Decline", BtnX + 88f, y, 78f, 30f, "拒绝", () =>
                {
                    TeamUiBehaviour.SubmitAction(() => ServerApi.Respond(invId, false), null);
                }, UiKit.BtnBg);
                y += 40f;
            }
            y += 8f;
        }

        if (team != null)
        {
            UiKit.CreateText(root, "TeamTitle", X, y, 300f, 28f, "小队成员", 20f, UiKit.White);
            y += 32f;
            bool selfIsLeader = selfId == team.LeaderId;
            var members = team.Members ?? new List<ProfileRef>();
            foreach (var m in members)
            {
                if (m == null) continue;
                var isLeader = m.Id == team.LeaderId;
                var text = $"•  {m.Nickname}   Lv.{m.Level}" + (isLeader ? "   （队长）" : "");
                UiKit.CreateText(root, "Member", RowTextX, y + 3f, 430f, 24f, text, 17f, isLeader ? UiKit.Gold : UiKit.White);
                if (selfIsLeader && m.Id != selfId)
                {
                    var mid = m.Id;
                    UiKit.CreateButton(root, "Kick", BtnX, y, 78f, 30f, "移出", () =>
                    {
                        TeamUiBehaviour.SubmitAction(() => ServerApi.Kick(mid), "已移出小队");
                    }, UiKit.BtnBgDanger);
                }
                y += 40f;
            }
            y += 10f;
        }
        else
        {
            UiKit.CreateText(root, "Hint", X, y, 860f, 24f, "你还没有小队。邀请其他玩家，组队后相同任务的进度会自动共享。", 16f, UiKit.Dim);
            y += 34f;
        }

        // 可邀请玩家
        UiKit.CreateText(root, "InvitePlayersTitle", X, y, 300f, 28f, "邀请其他玩家", 20f, UiKit.White);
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
                UiKit.CreateText(root, "Sent", BtnX, y + 6f, 220f, 22f, "已邀请，等待回应", 14f, UiKit.Dim);
            }
            else
            {
                UiKit.CreateButton(root, "Invite", BtnX, y, 78f, 30f, "邀请", () =>
                {
                    TeamUiBehaviour.SubmitAction(() => ServerApi.Invite(pid), "已发送邀请");
                }, UiKit.BtnBg);
            }
            y += 40f;
            shown++;
        }
        if (shown == 0)
        {
            UiKit.CreateText(root, "NoPlayers", RowTextX, y, 400f, 24f, "没有其他可邀请的玩家", 15f, UiKit.Dim);
            y += 34f;
        }

        if (team != null)
        {
            y += 10f;
            UiKit.CreateButton(root, "Leave", X, y, 110f, 32f, "退出小队", () =>
            {
                UiPopups.ShowConfirm(
                    "退出小队",
                    "退出后任务进度怎么处理？\n保留队伍进度：维持现在的进度\n恢复入队前进度：回到入队前的状态",
                    "保留队伍进度",
                    () => TeamUiBehaviour.SubmitAction(() => ServerApi.Leave(false), "已退出小队"),
                    "恢复入队前进度",
                    () => TeamUiBehaviour.SubmitAction(() => ServerApi.Leave(true), "已退出小队，已恢复入队前进度"));
            }, UiKit.BtnBgDanger);
            y += 46f;
        }
    }
}
