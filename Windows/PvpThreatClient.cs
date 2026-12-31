using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Plugin.Ipc;
using MiniMappingway.Manager;
using System;
using System.Collections.Generic;

namespace MiniMappingway.Windows;

// 本檔假設與契約：
// - 威脅等級只向 TCToolbox 要（端點 TCToolbox.FrontlineThreat.*.v1）；本插件不讀它的紀錄檔、不自己算，規則只在 TCToolbox 一處。
// - TCToolbox 在不在每秒即時讀 IExposedPlugin.IsLoaded；沒載入、端點不通或表還沒讀好＝不畫外框，不當成 0 圈。
// - 只在框架執行緒呼叫；快取鍵是 EntityId（值），玩家包裝只在呼叫當幀讀，不留下來。

/// <summary>PvP 雷達威脅外框的資料來源（TCToolbox IPC 的消費端）。</summary>
internal sealed class PvpThreatClient
{
    public const byte MaxLevel = 3;

    private const string TcInternalName = "TCToolbox";
    private const string LevelOfName = "TCToolbox.FrontlineThreat.LevelOf.v1";
    private const string MatchesName = "TCToolbox.FrontlineThreat.Matches.v1";
    private const int PollIntervalMs = 1000;

    /// <summary>必須有零值：default 落在「還沒問過」。</summary>
    public enum State : byte
    {
        NotPolled = 0,
        NoTcToolbox,
        Error,
        Loading,
        Ready,
    }

    private readonly ICallGateSubscriber<string, int, int> levelOf;
    private readonly ICallGateSubscriber<int> matches;
    private readonly Dictionary<uint, byte> byEntity = new(64);
    private long nextPoll;
    private int cacheForMatches = -1;

    public PvpThreatClient()
    {
        var pi = ServiceManager.DalamudPluginInterface;
        levelOf = pi.GetIpcSubscriber<string, int, int>(LevelOfName);
        matches = pi.GetIpcSubscriber<int>(MatchesName);
    }

    public State Status { get; private set; }

    /// <summary>TCToolbox 算進來的近 90 天場數；-1＝不知道。</summary>
    public int Matches { get; private set; } = -1;

    /// <summary>最近一次端點失敗的例外型別名（只給診斷用）。</summary>
    public string? LastError { get; private set; }

    public bool Ready => Status == State.Ready && Matches > 0;

    /// <summary>每秒最多真的問一次；表還沒讀好時，問這一下會讓 TCToolbox 開始讀。</summary>
    public void Poll()
    {
        var now = Environment.TickCount64;
        if (now < nextPoll)
        {
            return;
        }

        nextPoll = now + PollIntervalMs;
        if (!IsTcToolboxLoaded())
        {
            Set(State.NoTcToolbox, -1);
            return;
        }

        try
        {
            var m = matches.InvokeFunc();
            Set(m < 0 ? State.Loading : State.Ready, m);
        }
        catch (Exception ex)
        {
            LastError = ex.GetType().Name;
            Set(State.Error, -1);
        }
    }

    /// <summary>呼叫端已判定是敵人；名字只在第一次看到這個人時讀。不知道＝0。</summary>
    public byte LevelOf(IPlayerCharacter pc)
    {
        if (!Ready)
        {
            return 0;
        }

        var id = pc.EntityId;
        if (byEntity.TryGetValue(id, out var cached))
        {
            return cached;
        }

        var name = pc.Name.TextValue;
        // 名字還沒載入就不快取，下次再查。
        if (name.Length == 0)
        {
            return 0;
        }

        try
        {
            var level = levelOf.InvokeFunc(name, (int)pc.HomeWorld.RowId);
            if (level < 0)
            {
                return 0;
            }

            var b = (byte)Math.Min(level, MaxLevel);
            byEntity[id] = b;
            return b;
        }
        catch (Exception ex)
        {
            LastError = ex.GetType().Name;
            Set(State.Error, -1);
            return 0;
        }
    }

    /// <summary>本場查過的敵人依圈數計數（索引＝圈數）。</summary>
    public int[] CountLevels()
    {
        var counts = new int[MaxLevel + 1];
        foreach (var level in byEntity.Values)
        {
            counts[level]++;
        }

        return counts;
    }

    public void ResetMatch() => byEntity.Clear();

    private void Set(State status, int m)
    {
        Status = status;
        Matches = m;
        if (m != cacheForMatches)
        {
            byEntity.Clear();
            cacheForMatches = m;
        }
    }

    private static bool IsTcToolboxLoaded()
    {
        foreach (var p in ServiceManager.DalamudPluginInterface.InstalledPlugins)
        {
            if (p.InternalName == TcInternalName && p.IsLoaded)
            {
                return true;
            }
        }

        return false;
    }
}
