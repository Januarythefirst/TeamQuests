using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;

namespace TeamQuests;

[Injectable(TypePriority = OnLoadOrder.PostLoad)]
public sealed class TeamQuestsMod : IOnLoad
{
    private readonly TeamQuestService _service;
    private readonly ISptLogger<TeamQuestsMod> _logger;

    public TeamQuestsMod(TeamQuestService service, ISptLogger<TeamQuestsMod> logger)
    {
        _service = service;
        _logger = logger;
    }

    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        _service.Initialize();
        QuestHooks.Apply(_service);
        _logger.Info($"[TeamQuests] 任务钩子已挂载: {QuestHooks.Applied} 成功 / {QuestHooks.Failed} 失败", null);
        return Task.CompletedTask;
    }
}
