using System;
using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using Il2CppInterop.Runtime.Injection;
using TeamQuests.Client.Components;
using TeamQuests.Client.Patches;
using UnityEngine;

namespace TeamQuests.Client;

[BepInPlugin("com.january.teamquests", "january-TeamQuests", BuildInfo.Version)]
[BepInDependency("com.sptushonka.custom", "~5.0.0")]
public class Plugin : BasePlugin
{
    public static Plugin Instance { get; private set; }

    // 静态 Log 遮蔽了 BasePlugin.Log 实例属性，取基类属性必须显式转型
    public static new ManualLogSource Log => Instance == null ? null : ((BasePlugin)Instance).Log;

    public static void LogInfo(string msg)
    {
        try { Log?.LogInfo(msg); } catch { }
    }

    public static void LogError(string msg)
    {
        try { Log?.LogError(msg); } catch { }
    }

    public override void Load()
    {
        Instance = this;
        try
        {
            ClassInjector.RegisterTypeInIl2Cpp<TeamUiBehaviour>();
            var go = new GameObject("TeamQuests.Client");
            GameObject.DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideAndDontSave;
            go.AddComponent<TeamUiBehaviour>();

            new TasksScreenShowPatch().Enable();

            LogInfo($"[TeamQuests] 客户端已加载 v{BuildInfo.Version}");
        }
        catch (Exception ex)
        {
            LogError($"[TeamQuests] 客户端启动失败: {ex}");
        }
    }
}
