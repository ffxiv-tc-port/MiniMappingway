using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Dalamud.Bindings.ImGui;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using MiniMappingway.Model;
using MiniMappingway.Service;
using MiniMappingway.Utility;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace MiniMappingway.Manager;

public unsafe class NaviMapManager : IDisposable
{

    public readonly ConcurrentDictionary<string, ConcurrentDictionary<int, PersonDetails>> PersonDict = new();

    public readonly ConcurrentDictionary<string, SourceData> SourceDataDict = new();

    // PersonDict 的鍵與值只在本類別改（註冊來源、移除來源、Dispose），改完都把這份清掉。
    private KeyValuePair<string, ConcurrentDictionary<int, PersonDetails>>[]? _sources;

    /// <summary>逐來源走訪用：內容與順序等同直接列舉 <see cref="PersonDict"/>，但不必每幀配置列舉器。只在 framework 執行緒用。</summary>
    public KeyValuePair<string, ConcurrentDictionary<int, PersonDetails>>[] Sources => _sources ??= PersonDict.ToArray();

    // 每個來源的人員快照：每幀走訪用，免得每幀對 ConcurrentDictionary 配置列舉器。
    // 不變式：人員清單的每一個增刪（都在本類別）之後都呼叫 PeopleChanged，快照才不會舊。
    private readonly ConcurrentDictionary<string, KeyValuePair<int, PersonDetails>[]> _peopleSnapshots = new();

    public KeyValuePair<int, PersonDetails>[] PeopleSnapshot(string sourceName, ConcurrentDictionary<int, PersonDetails> dict)
        => _peopleSnapshots.GetOrAdd(sourceName, static (_, d) => d.ToArray(), dict);

    private void PeopleChanged(string sourceName) => _peopleSnapshots.TryRemove(sourceName, out _);

    public int X;

    public int Y;

    public float NaviScale;

    public float ZoneScale;

    public float Rotation;

    public bool Visible;

    public float Zoom;

    public short OffsetX;
    public short OffsetY;

    public bool Loading;

    public bool DebugMode = false;

    public bool IsLocked;

    public bool InCombat { get; set; }

    private AtkUnitBase* NaviMapPointer => (AtkUnitBase*)ServiceManager.GameGui.GetAddonByName("_NaviMap").Address;

    private readonly ExcelSheet<Map>? _maps;

    public readonly ConcurrentDictionary<int, Queue<CircleData>> CircleData = new();

    public NaviMapManager()
    {
        ServiceManager.GameInteropProvider.InitializeFromAttributes(this);

        _maps = ServiceManager.DataManager.GetExcelSheet<Map>();
        // 建構子不在框架執行緒（manifest 沒設 LoadSync）⇒ 不碰原生 UI／Agent；
        // 小地圖節點由 RunChecks 每幀讀，比例先用 Dalamud 在框架執行緒維護的 MapId（0＝還不知道，跳過）。
        UpdateMapScale(ServiceManager.ClientState.MapId);
    }

    public bool AddOrUpdateSource(string sourceName, uint colour)
    {
        if (ServiceManager.Configuration.SourceConfigs.TryGetValue(sourceName, out var source))
        {
            SourceDataDict.AddOrUpdate(sourceName, source, (_, _) => source);
            PersonDict.AddOrUpdate(sourceName, new ConcurrentDictionary<int, PersonDetails>(),
                (_, _) => new ConcurrentDictionary<int, PersonDetails>());
            _sources = null;
            PeopleChanged(sourceName);
        }
        else
        {
            // 與 Vec 版一致：新來源要進 SourceConfigs（設定視窗以它為準），優先度取下一個空位。
            var sourceData = new SourceData(colour) { Priority = GetNextFreePriority() };

            ServiceManager.Configuration.SourceConfigs.TryAdd(sourceName, sourceData);
            SourceDataDict.AddOrUpdate(sourceName, sourceData, (_, _) => sourceData);
            PersonDict.AddOrUpdate(sourceName, new ConcurrentDictionary<int, PersonDetails>(),
                (_, _) => new ConcurrentDictionary<int, PersonDetails>());
            _sources = null;
            PeopleChanged(sourceName);

        }

        return true;
    }

    public bool AddOrUpdateSource(string sourceName, Vector4 colour)
    {
        if (ServiceManager.Configuration.SourceConfigs.TryGetValue(sourceName, out var source))
        {
            SourceDataDict.AddOrUpdate(sourceName, source, (_, _) => source);
            PersonDict.AddOrUpdate(sourceName, new ConcurrentDictionary<int, PersonDetails>(),
                (_, _) => new ConcurrentDictionary<int, PersonDetails>());
            _sources = null;
            PeopleChanged(sourceName);

        }
        else
        {
            var uintColor = ImGui.ColorConvertFloat4ToU32(colour);
            var sourceData = new SourceData(uintColor);
            switch (sourceName)
            {
                case FinderService.EveryoneKey:
                    sourceData.Priority = 0;
                    sourceData.Enabled = false;
                    break;
                case FinderService.FcMembersKey:
                    sourceData.Priority = 1;
                    break;
                case FinderService.FriendKey:
                    sourceData.Priority = 2;
                    break;
                default:
                    sourceData.Priority = GetNextFreePriority();
                    break;
            }

            ServiceManager.Configuration.SourceConfigs.TryAdd(sourceName, sourceData);
            SourceDataDict.AddOrUpdate(sourceName, sourceData, (_, _) => sourceData);
            PersonDict.AddOrUpdate(sourceName, new ConcurrentDictionary<int, PersonDetails>(),
                (_, _) => new ConcurrentDictionary<int, PersonDetails>());
            _sources = null;
            PeopleChanged(sourceName);
        }
        return true;
    }

    public bool UpdateNaviMap()
    {
        // 原生指標只在這次呼叫內使用,不存進欄位跨幀保留;每次呼叫都重新從 GameGui 解析。
        var naviMap = NaviMapPointer;

        if (naviMap == null)
        {
            return false;
        }

        // UldManager 尚未載入完成時 NodeList / NodeListCount 可能未初始化或已失效,
        // 此時呼叫 GetNodeById 會走到無效節點。所有節點存取都必須排在這個檢查之後。
        if (naviMap->UldManager.LoadedState != AtkLoadState.Loaded)
        {
            return false;
        }

        // 以下每一跳都做 null 與型別檢查,任何一跳失敗就保留前一次的值(fail-closed)。
        // 刻意不使用 try/catch:懸空指標造成的 AccessViolationException 在 .NET Core 屬於
        // corrupted-state exception,try/catch 完全攔不到,加了只會製造假的安全感。

        // 地圖鎖定核取方塊。
        var lockComponent = GetComponentOfNode(naviMap->GetNodeById(4));
        if (IsButtonDerivedComponent(lockComponent))
        {
            IsLocked = ((AtkComponentCheckBox*)lockComponent)->IsChecked;
        }

        var rotationNode = naviMap->GetNodeById(8);
        if (rotationNode != null)
        {
            Rotation = rotationNode->Rotation;
        }
        else
        {
            ReportMissingNodeOnce(ref _rotationNodeMissingReported, "旋轉（_NaviMap 節點 8）");
        }

        var zoomComponent = GetComponentOfNode(naviMap->GetNodeById(18));
        if (zoomComponent == null)
        {
            ReportMissingNodeOnce(ref _zoomNodeMissingReported, "縮放（_NaviMap 節點 18）");
        }
        else if (zoomComponent->UldManager.LoadedState == AtkLoadState.Loaded)
        {
            var zoomImageNode = zoomComponent->GetImageNodeById(6);
            if (zoomImageNode != null)
            {
                Zoom = zoomImageNode->ScaleX;
            }
            else
            {
                ReportMissingNodeOnce(ref _zoomNodeMissingReported, "縮放（節點 18 的子影像 6）");
            }
        }

        X = naviMap->X;
        Y = naviMap->Y;
        NaviScale = naviMap->Scale;
        Visible = naviMap->IsVisible && naviMap->VisibilityFlags == 0;

        return true;
    }

    private bool _rotationNodeMissingReported;
    private bool _zoomNodeMissingReported;

    // 節點編號寫死；讀不到時值保留上一次（初值 0），只靠這一行看得出來。每場每種只記一次（每幀路徑）。
    private static void ReportMissingNodeOnce(ref bool reported, string what)
    {
        if (reported)
        {
            return;
        }
        reported = true;
        ServiceManager.Log.Information($"[MiniMappingway] 小地圖的{what}讀不到，沿用上一次的值（可能是遊戲改版、節點編號變了）。");
    }

    /// <summary>
    /// 取出 component 節點所掛的元件;節點為 null 或不是 component 節點時回傳 null。
    /// AtkResNode 的結構大小是 0xB0,而 AtkComponentNode.Component 位在 0xB0,
    /// 少了 Type 檢查就會讀到配置範圍外的記憶體。CS 對 component 節點的 Type 一律 >= 1000。
    /// </summary>
    private static AtkComponentBase* GetComponentOfNode(AtkResNode* node)
    {
        if (node == null || (int)node->Type < 1000)
        {
            return null;
        }

        return ((AtkComponentNode*)node)->Component;
    }

    /// <summary>
    /// 元件是不是 AtkComponentButton 衍生型別(結構大小 0xF0)。
    /// IsChecked 讀的是 AtkComponentButton.Flags(位於 0xE8),已經超出 AtkComponentBase
    /// (0xC0)的範圍,所以必須先確認元件型別才可以讀。元件型別取自 uld 的
    /// AtkUldComponentInfo,全程只走已定義的結構欄位,不對任意位址做探測。
    /// </summary>
    private static bool IsButtonDerivedComponent(AtkComponentBase* component)
    {
        if (component == null || component->UldManager.BaseType != AtkUldManagerBaseType.Component)
        {
            return false;
        }

        var info = (AtkUldComponentInfo*)component->UldManager.Objects;
        if (info == null)
        {
            return false;
        }

        return info->ComponentType is ComponentType.Button
                                   or ComponentType.CheckBox
                                   or ComponentType.RadioButton
                                   or ComponentType.ListItemRenderer
                                   or ComponentType.HoldButton;
    }

    public bool CheckIfLoading()
    {
        // addon 沒開時 GetAddonByName 回傳 0,要先判空才能解參考。
        // 這兩個 addon 都只在切換區域時才存在,不存在即代表沒有在讀取。
        var locationTitle = (AtkUnitBase*)ServiceManager.GameGui.GetAddonByName("_LocationTitle").Address;
        var fadeMiddle = (AtkUnitBase*)ServiceManager.GameGui.GetAddonByName("FadeMiddle").Address;

        return Loading = (locationTitle != null && locationTitle->IsVisible)
                         || (fadeMiddle != null && fadeMiddle->IsVisible);
    }

    /// <summary>只在框架執行緒呼叫（讀 AgentMap）。</summary>
    public void UpdateMap()
    {
        var mapId = GetMapId();
        // GetMapId() 取不到 AgentMap 時回 0。Map 第 0 列是佔位列,拿它算出來的
        // ZoneScale／Offset 會是錯的且完全靜默 —— 寧可保留上一次的值,MapIdChanged 會再更新一次。
        if (mapId == 0)
        {
            ServiceManager.Log.Debug(
                "[MiniMappingway] AgentMap 尚未就緒,這次不更新地圖比例與位移。");
            return;
        }

        UpdateMapScale(mapId);
    }

    /// <summary>依 Map 表重算比例與位移；0 一律跳過（佔位列）。純受管理，不碰原生。</summary>
    public void UpdateMapScale(uint mapId)
    {
        if (_maps != null && mapId != 0)
        {
            try
            {
                var map = _maps.GetRow(mapId);

                if (map.SizeFactor != 0)
                {
                    ZoneScale = (float)map.SizeFactor / 100;
                }
                else
                {
                    ZoneScale = 1;
                }
                OffsetX = map.OffsetX;
                OffsetY = map.OffsetY;
            }
            catch (ArgumentOutOfRangeException e)
            {
                return;
            }
        }
    }

    /// <summary>
    /// 取得目前地圖編號;取不到 <c>AgentMap</c> 時回 0(呼叫端必須把 0 當成「不知道」處理)。
    /// </summary>
    /// <remarks>
    /// 🔴 <c>AgentMap.Instance()</c> 有兩種失效模式:鏈上任一層回 null 就回 null(登入前、切場景、登出後都是常態),
    /// 特徵碼失配時則擲 <c>InvalidOperationException</c>——只擋一種等於假防護。
    /// 裸解參考 null 原生指標是 AccessViolationException,<c>try/catch</c> 攔不到 ⇒ 只能事前判空。
    /// </remarks>
    private uint GetMapId()
    {
        AgentMap* agent;
        try
        {
            agent = AgentMap.Instance();
        }
        catch
        {
            return 0;
        }

        return agent == null ? 0u : agent->CurrentMapId;
    }

    public bool ClearPersonBag(string sourceName)
    {
        PersonDict.TryGetValue(sourceName, out var dict);
        if (dict == null)
        {
            return false;
        }
        dict.Clear();
        PeopleChanged(sourceName);
        return true;
    }
    public bool OverwriteWholeBag(string sourceName, List<PersonDetails> list)
    {
        ClearPersonBag(sourceName);

        var success = true;

        PersonDict.TryGetValue(sourceName, out var dict);

        if (dict == null)
        {
            return false;
        }

        foreach (var person in list)
        {
            var personIndex = MarkerUtility.GetObjIndexById(person.Id);

            if (personIndex == null)
            {
                continue;
            }
            if (!dict.TryAdd((int)personIndex, person))
            {
                success = false;
            }
        }
        PeopleChanged(sourceName);
        return success;
    }

    public bool AddToBag(PersonDetails details)
    {
        PersonDict.TryGetValue(details.SourceName, out var dict);

        if (dict == null)
        {
            return false;
        }

        var personIndex = MarkerUtility.GetObjIndexById(details.Id);
        if (personIndex == null)
        {
            return false;
        }
        if (!dict.TryAdd((int)personIndex, details))
        {
            return false;
        }
        PeopleChanged(details.SourceName);
        return true;
    }

    /// <summary>
    /// 從某個來源的清單裡移除一個人(依 <c>GameObjectId</c>)。不在清單裡時回 <see langword="false"/>。
    /// </summary>
    /// <remarks>
    /// 🔴 找不到時<b>不可以擲例外</b>:<see cref="Api.ApiController"/> 的類別註解承諾「移除不在清單裡的人是安全的,會回 false」,
    /// 而這一支同時掛在兩條路徑上——<b>繪製路徑</b>(<c>MarkerUtility.PrepareDrawOnMinimap</c>)擲例外會讓疊加層被換成錯誤訊息;
    /// <b>IPC 端點</b>擲例外時呼叫端拿到的是 <c>TargetInvocationException</c>,跨插件慣用的 <c>catch (IpcError)</c> 攔不到它。
    /// </remarks>
    public bool RemoveFromBag(ulong id, string sourceName)
    {
        if (!PersonDict.TryGetValue(sourceName, out var dict) || dict == null)
        {
            return false;
        }

        foreach (var entry in PeopleSnapshot(sourceName, dict))
        {
            if (entry.Value.Id != id)
            {
                continue;
            }

            return TryRemovePerson(sourceName, dict, entry);
        }

        return false;
    }

    /// <summary>依名稱移除。找不到時回 <see langword="false"/>(理由同 <c>GameObjectId</c> 那個多載)。</summary>
    public bool RemoveFromBag(string name, string sourceName)
    {
        if (!PersonDict.TryGetValue(sourceName, out var dict) || dict == null)
        {
            return false;
        }

        foreach (var entry in PeopleSnapshot(sourceName, dict))
        {
            if (entry.Value.Name != name)
            {
                continue;
            }

            return TryRemovePerson(sourceName, dict, entry);
        }

        return false;
    }

    private bool TryRemovePerson(string sourceName, ConcurrentDictionary<int, PersonDetails> dict, KeyValuePair<int, PersonDetails> entry)
    {
        var removed = dict.TryRemove(entry);
        if (removed)
        {
            PeopleChanged(sourceName);
        }
        return removed;
    }

    /// <summary>
    /// 整個來源連同它的人一起移除。
    /// </summary>
    /// <remarks>
    /// ⚠️ 這條路徑只有 IPC 消費端走得到(內建的三個來源從不移除)。
    /// </remarks>
    public bool RemoveSourceAndPeople(string sourceName)
    {
        var successPerson = ClearPersonBag(sourceName);
        var successSource = SourceDataDict.TryRemove(sourceName, out _);

        // 🔑 鍵本身也要拿掉,否則留下一個「有人清單、沒有來源設定」的孤兒鍵。
        PersonDict.TryRemove(sourceName, out _);
        _sources = null;
        PeopleChanged(sourceName);

        return successPerson && successSource;
    }

    public void Dispose()
    {
        PersonDict.Clear();
        _sources = null;
        _peopleSnapshots.Clear();
        SourceDataDict.Clear();
    }

    public int GetNextFreePriority()
    {
        for (var i = 0; i < 99; i++)
        {
            if (SourceDataDict.Values.All(x => x.Priority != i))
            {
                return i;
            }
        }

        return 1;
    }
}
