using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Comfort.Common;
using EFT;
using EFT.UI;
using TeamQuests.Client.Ui;
using UnityEngine;

namespace TeamQuests.Client.Components;

/// <summary>
/// 常驻行为：对 /teamquests/state 做长轮询（带 since=已知版本，有变更立刻返回，否则 ~20 秒超时），
/// 把结果交给 TeamTab 刷新；收到新邀请弹原版确认框；被移出小队后弹进度选择。
/// 所有 Unity/UI 操作都在主线程 Update 里做；HTTP 在后台 Task 里做。
/// </summary>
public class TeamUiBehaviour : MonoBehaviour
{
    private static readonly ConcurrentQueue<ActionResult> _actionResults = new();

    private struct ActionResult
    {
        public string Error;
        public string Success;
    }

    private Task<string> _pollTask;
    private float _nextPollAt;
    private long _stateVersion;
    private long _questVersion = -1;
    private string _lastJson = "";
    private readonly HashSet<string> _popupShownInvites = new();
    private bool _choicePromptShown;

    public TeamUiBehaviour(IntPtr pointer) : base(pointer) { }

    /// <summary>执行一次服务端操作（邀请/同意/拒绝/退出/踢人/退队选择），完成后刷新面板与状态</summary>
    public static void SubmitAction(Func<string> httpCall, string successFeedback)
    {
        Task.Run(() =>
        {
            string err;
            try
            {
                var resp = httpCall();
                err = ServerApi.ParseError(resp);
            }
            catch (Exception ex)
            {
                err = Loc.T("网络错误: ", "Network error: ") + ex.Message;
            }
            _actionResults.Enqueue(new ActionResult { Error = err, Success = successFeedback });
        });
    }

    private void Update()
    {
        try
        {
            // 1) 操作结果（成功提示/错误）
            while (_actionResults.TryDequeue(out var r))
            {
                if (r.Error != null)
                    TeamTab.SetFeedback(r.Error, true);
                else if (!string.IsNullOrEmpty(r.Success))
                    TeamTab.SetFeedback(r.Success, false);
            }

            // 2) 长轮询
            if (_pollTask == null)
            {
                if (Time.unscaledTime >= _nextPollAt) StartPoll();
            }
            else if (_pollTask.IsCompleted)
            {
                var t = _pollTask;
                _pollTask = null;
                var json = t.IsCompletedSuccessfully ? t.Result : null;
                if (json != null)
                {
                    bool changed = ApplyPollResult(json);
                    // 状态有变化 → 立刻带新版本继续长轮询；相同版本/解析失败 → 稍等再拉，避免空转
                    _nextPollAt = changed ? 0f : Time.unscaledTime + 1.5f;
                }
                else
                {
                    _nextPollAt = Time.unscaledTime + 2f;
                }
            }

            // 3) 面板刷新
            TeamTab.Tick();

            // 4) 任务数据热刷新（服务端 questVersion 变化时）
            QuestRefresher.Tick();
        }
        catch (Exception ex)
        {
            Plugin.LogError($"[TeamQuests] Update 异常: {ex}");
        }
    }

    private void StartPoll()
    {
        var since = _stateVersion;
        _pollTask = Task.Run(() =>
        {
            try { return ServerApi.FetchStateJson(since); }
            catch { return null; }
        });
    }

    /// <returns>状态版本是否变化（或首次拿到）</returns>
    private StateDto _lastState;

    private bool ApplyPollResult(string json)
    {
        if (json == null) return false;
        if (json == _lastJson)
        {
            // 状态没变也重试弹窗：战局里收到的邀请/被移出，回菜单后要能补弹
            if (_lastState != null) CheckPopups(_lastState);
            return false;
        }
        _lastJson = json;

        StateDto state;
        try
        {
            state = ServerApi.ParseState(json);
        }
        catch (Exception ex)
        {
            Plugin.LogError($"[TeamQuests] 状态解析失败: {ex.Message}");
            return false;
        }
        if (state == null) return false;
        _lastState = state;

        bool versionChanged = state.Version != _stateVersion;
        if (state.Version > 0) _stateVersion = state.Version;

        TeamTab.SetState(state);

        // 服务端改过我的任务数据 → 客户端热刷新任务簿（首次只记录：登录时本来就是新拉的）
        if (_questVersion < 0)
        {
            _questVersion = state.QuestVersion;
        }
        else if (state.QuestVersion != _questVersion)
        {
            Plugin.LogInfo($"[TeamQuests] 收到任务数据变更（v{_questVersion}→v{state.QuestVersion}）");
            _questVersion = state.QuestVersion;
            QuestRefresher.Request();
        }

        CheckPopups(state);

        return versionChanged;
    }

    /// <summary>新邀请弹原版确认框；待选择的退队进度弹二选一。不在主菜单（战局/过渡期）先不弹也不标记，之后每次轮询重试</summary>
    private void CheckPopups(StateDto state)
    {
        if (state == null) return;

        var invites = state.Invites ?? new List<InviteView>();
        _popupShownInvites.RemoveWhere(id => !invites.Any(i => i.Id == id));
        foreach (var inv in invites)
        {
            if (inv == null || string.IsNullOrEmpty(inv.Id)) continue;
            if (_popupShownInvites.Contains(inv.Id)) continue;
            if (!CanShowPopup()) continue; // 战局里先不弹也不标记，回菜单后再试
            _popupShownInvites.Add(inv.Id);
            InvitePopup.Show(inv);
        }

        if (state.PendingChoice)
        {
            if (!_choicePromptShown && CanShowPopup())
            {
                _choicePromptShown = true;
                ShowPendingChoice();
            }
        }
        else
        {
            _choicePromptShown = false;
        }
    }

    private static void ShowPendingChoice()
    {
        UiPopups.ShowConfirm(
            Loc.T("小队已退出", "Squad ended"),
            Loc.T("你已不在小队中，退出时的任务进度怎么处理？", "You are no longer in a squad. What should happen to your quest progress?"),
            Loc.T("保留退队时的进度", "Keep squad progress"),
            () => SubmitAction(() => ServerApi.ResolveChoice(false), null),
            Loc.T("恢复入队前的进度", "Restore pre-join progress"),
            () => SubmitAction(() => ServerApi.ResolveChoice(true), Loc.T("已恢复入队前的进度", "Pre-join progress restored")),
            allowDismiss: false);
    }

    private static bool CanShowPopup()
    {
        try
        {
            // 与任务热刷新同一判据：主菜单才弹（不能再用 GameWorld.Instantiated——EFT 5.0 交互式主菜单里它也为 true）
            return QuestRefresher.InMainMenu();
        }
        catch
        {
            return false;
        }
    }
}
