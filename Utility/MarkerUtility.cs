using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using MiniMappingway.Manager;
using MiniMappingway.Model;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Character = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;

namespace MiniMappingway.Utility;

internal static class MarkerUtility
{
    private static readonly int NaviMapSize = 218;

    public static Vector2 MapSize;
    public static Vector2 MapPos;
    public static Vector2 WindowPos;
    public static Vector2 PlayerPos = new(0, 0);
    public static Vector2 PlayerCirclePos;

    private static float _minimapRadius;

    public static bool ChecksPassed;

    /// <summary>CircleData 現有的優先度，由小到大。鍵只在 <see cref="PrepareDrawOnMinimap"/> 新增、從不移除，新增時重排。</summary>
    internal static int[] CirclePriorities { get; private set; } = [];

    private static unsafe CircleData? CalculateCirclePosition(this KeyValuePair<int, PersonDetails> person)
    {
        // ⚠️ 不要拿 PersonDetails.Ptr(建立時存下的原始指標)去解參考。
        // 那個位址是當初記錄的,物件表的 slot 之後可能被別人重用或釋放 → 攔不到的 AccessViolation。
        // 正解:每次都從物件表以索引重查,並用 Address 比對確認 slot 沒被換人,
        // 之後所有解參考都走這次重查到的位址。
        var personObj = ServiceManager.ObjectTable[person.Key];

        if (personObj == null)
        {
            ServiceManager.NaviMapManager.RemoveFromBag(person.Value.Id, person.Value.SourceName);
            return null;
        }

        if (person.Value.AnyObjectKind)
        {
            // 外部來源(IPC)標的可能是寶箱、風脈泉這類非玩家物件。
            // 🔴 這條路徑一個 Character* 都不轉:非玩家物件的配置比 Character 小很多,
            //    讀 IsPartyMember/IsAllianceMember 會落在配置範圍外,而那是攔不到的 AVE。
            // 🔴 身分比對用 GameObjectId 不用 Address:slot 被釋放之後另一個物件可能剛好
            //    配置在同一個位址,位址相同不代表還是同一個東西。
            if (personObj.GameObjectId != person.Value.Id)
            {
                ServiceManager.NaviMapManager.RemoveFromBag(person.Value.Id, person.Value.SourceName);
                return null;
            }
        }
        else
        {
            // 同一格換人時位址可能不變（角色記憶體是連續配置的），身分以 GameObjectId 為準、位址只當補強。
            if (personObj.GameObjectId != person.Value.Id
                || personObj.Address != person.Value.Ptr
                || (byte)((Character*)personObj.Address)->GameObject.ObjectKind != (byte)ObjectKind.Player)
            {
                ServiceManager.NaviMapManager.RemoveFromBag(person.Value.Id, person.Value.SourceName);
                return null;
            }

            var isPartyMember = ((Character*)personObj.Address)->IsAllianceMember || ((Character*)personObj.Address)->IsPartyMember;

            if (isPartyMember)
            {
                return null;
            }
        }

        //Calculate the relative position in world coords
        var relativePersonPos = new Vector2(0, 0)
        {
            X = PlayerPos.X - personObj.Position.X,
            Y = PlayerPos.Y - personObj.Position.Z
        };

        //Account for various scales that can affect the minimap
        relativePersonPos *= ServiceManager.NaviMapManager.ZoneScale;
        relativePersonPos *= ServiceManager.NaviMapManager.NaviScale;
        relativePersonPos *= ServiceManager.NaviMapManager.Zoom;

        //The Circle position for the "person" should be the players circle position minus the relativePosition of the person
        var personCirclePos = PlayerCirclePos - relativePersonPos;

        //if the minimap is unlocked, rotate circles around the player (the center of the minimap)
        if (!ServiceManager.NaviMapManager.IsLocked)
        {
            personCirclePos = RotateForMiniMap(PlayerCirclePos, personCirclePos, ServiceManager.NaviMapManager.Rotation);
        }

        //If the circle would leave the minimap, clamp it to the minimap radius
        var distance = Vector2.Distance(PlayerCirclePos, personCirclePos);
        if (distance > _minimapRadius)
        {
            var originToObject = personCirclePos - PlayerCirclePos;
            originToObject *= _minimapRadius / distance;
            personCirclePos = PlayerCirclePos + originToObject;
        }

        return new CircleData(personCirclePos, person.Value.SourceName);
    }

    private static Vector2 RotateForMiniMap(Vector2 center, Vector2 pos, float angle)
    {
        var angleInRadians = angle;
        var cosTheta = Math.Cos(angleInRadians);
        var sinTheta = Math.Sin(angleInRadians);

        var rotatedPoint = pos;

        rotatedPoint.X = (float)(cosTheta * (pos.X - center.X) -
        sinTheta * (pos.Y - center.Y) + center.X);

        rotatedPoint.Y = (float)
        (sinTheta * (pos.X - center.X) +
        cosTheta * (pos.Y - center.Y) + center.Y);

        return rotatedPoint;
    }

    public static void PrepareDrawOnMinimap()
    {
        //Get ffxiv window position on screen
        WindowPos = ImGui.GetWindowViewport().Pos;

        //Player Circle position will always be center of the minimap, this is also our pivot point
        PlayerCirclePos = new Vector2(ServiceManager.NaviMapManager.X + MapSize.X / 2, ServiceManager.NaviMapManager.Y + MapSize.Y / 2) + WindowPos;

        //to line up with minimap pivot better
        PlayerCirclePos.Y -= 5f;

        foreach (var dict in ServiceManager.NaviMapManager.Sources)
        {
            // 🔴 這裡是繪製路徑:索引器擲 KeyNotFoundException 會讓 Dalamud 把整扇視窗換成
            //    錯誤面板。兩個字典是分開更新的(來源可能剛被 IPC 移除),不保證同步。
            if (!ServiceManager.NaviMapManager.SourceDataDict.TryGetValue(dict.Key, out var sourceData))
            {
                continue;
            }

            var priority = sourceData.Priority;

            var circleData = ServiceManager.NaviMapManager.CircleData;
            if (!circleData.TryGetValue(priority, out var queue))
            {
                queue = new Queue<CircleData>();
                circleData[priority] = queue;
                var priorities = circleData.Keys.ToArray();
                Array.Sort(priorities);
                CirclePriorities = priorities;
            }

            if (dict.Value.IsEmpty)
            {
                continue;
            }

            // 走快照陣列：每幀列舉 ConcurrentDictionary 會配置列舉器；中途 RemoveFromBag 只換掉快照，不影響這一輪。
            foreach (var person in ServiceManager.NaviMapManager.PeopleSnapshot(dict.Key, dict.Value))
            {
                if (person.CalculateCirclePosition() is { } marker)
                {
                    queue.Enqueue(marker);
                }
            }
        }

        ////for debugging center point
        //ServiceManager.NaviMapManager.CircleData.Add(new CircleData(playerCirclePos, circleCategory));
    }

    public static bool RunChecks()
    {
        if (!ServiceManager.ClientState.IsLoggedIn
            || !ServiceManager.Configuration.Enabled)
        {
            return false;
        }
        if (!ServiceManager.NaviMapManager.UpdateNaviMap())
        {
            ChecksPassed = false;
            return false;
        }

        if (!ServiceManager.NaviMapManager.Visible)
        {
            return false;
        }
        if (ServiceManager.NaviMapManager.CheckIfLoading())
        {
            return false;
        }

        MapSize = new Vector2(NaviMapSize * ServiceManager.NaviMapManager.NaviScale, NaviMapSize * ServiceManager.NaviMapManager.NaviScale);
        _minimapRadius = MapSize.X * 0.315f;
        MapPos = new Vector2(ServiceManager.NaviMapManager.X, ServiceManager.NaviMapManager.Y);
        // MapSize 是遊戲畫面的像素幾何；Window.Size 會被框架再乘 GlobalScale，先除掉。
        ServiceManager.WindowManager.NaviMapWindow.Size = MapSize / ImGuiHelpers.GlobalScale;
        ServiceManager.WindowManager.NaviMapWindow.Position = MapPos;

        unsafe
        {
            var player = (Character*)ServiceManager.ObjectTable[0]?.Address;
            if (player == null)
            {
                return false;
            }

            PlayerPos = new Vector2(player->GameObject.Position.X, player->GameObject.Position.Z);

            // ⚠️ 這個旗標必須在這裡每幀更新:FinderService.LookFor 在「三個內建來源全部關掉」時會提早 return,
            //    旗標停在 true 的話 NaviMapWindow.DrawConditions 會永遠回 false,整個疊加層再也不畫,而且沒有任何徵兆
            //    (只靠 IPC 來源的使用者必定踩到)。
            ServiceManager.NaviMapManager.InCombat = player->InCombat;
        }
        ChecksPassed = true;
        return true;
    }

    /// <summary>
    /// 物件表裡這個 <c>GameObjectId</c> 在第幾格;找不到回 <see langword="null"/>。
    /// </summary>
    /// <remarks>
    /// 🔴 <b>全表掃描</b>:只掃偶數索引 2..200(＝CharacterManager 的玩家欄位)的話,任何不是玩家的
    /// 物件一律回 null ⇒ <c>AddToBag</c> 回 false ⇒ IPC 的 <c>AddPerson</c> 永遠失敗,
    /// <b>不擲例外、不寫記錄,跟「這個物件不存在」長得一模一樣</b>。
    /// <para>
    /// 📌 物件表的分區(逐字取自 FFXIVClientStructs <c>GameObjectManager.ObjectArrays</c> 的註解):
    /// 000-199 CharacterManager(偶數格是 BattleChara、奇數格是它的坐騎/寵物)、
    /// 200-448 ClientObjectManager、449-488 EventObjectManager
    /// (AreaObject／EventObject／GatheringPointObject／HousingObject／Treasure)、
    /// 489-628 StandObjectManager、629-728 ReactionEventObjectManager、729-818 MJI/WKS。
    /// <b>寶箱與風脈泉都落在 449-488 那一段</b>。
    /// </para>
    /// <para>
    /// 📌 <c>GameObjectId</c> 是唯一的,全表掃描對內建來源找到的仍然是同一格。只有在加入的當下呼叫一次,不在每幀路徑上。
    /// </para>
    /// </remarks>
    public static int? GetObjIndexById(ulong objId)
    {
        var length = ServiceManager.ObjectTable.Length;

        for (var i = 0; i < length; i++)
        {
            if (ServiceManager.ObjectTable[i]?.GameObjectId == objId)
            {
                return i;
            }
        }

        return null;
    }
}
