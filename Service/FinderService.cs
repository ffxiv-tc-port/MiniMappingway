using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using MiniMappingway.Manager;
using MiniMappingway.Model;
using MiniMappingway.Utility;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace MiniMappingway.Service;

public sealed class FinderService : IDisposable
{
    public const string FcMembersKey = "FC Members";
    public const string FriendKey = "Friends";
    public const string EveryoneKey = "Everyone";
    // 每幀檢查一格：物件表的偶數格 2、4、…、200（玩家角色），看完從頭再來。
    private int _index = 2;

    public FinderService()
    {
        ServiceManager.NaviMapManager.AddOrUpdateSource(FriendKey, new Vector4(0.957f, 0.533f, 0.051f, 1));
        ServiceManager.NaviMapManager.AddOrUpdateSource(FcMembersKey, new Vector4(1, 0, 0, 1));
        ServiceManager.NaviMapManager.AddOrUpdateSource(EveryoneKey, new Vector4(0, 0.7f, 0.7f, 1));
        ServiceManager.Framework.Update += Iterate;
    }

    private void Iterate(IFramework framework)
    {

        CheckNewPeople(_index);
        CheckSamePerson(_index);

        _index = _index >= 200 ? 2 : _index + 2;
    }

    private static void CheckSamePerson(in int i)
    {
        foreach (var dict in ServiceManager.NaviMapManager.Sources)
        {
            // 🔴 索引器對「已經被 IPC 移除的來源」會擲 KeyNotFoundException,
            //    而這一支掛在 Framework.Update 上 ⇒ 每幀擲一次。
            if (!ServiceManager.NaviMapManager.SourceDataDict.TryGetValue(dict.Key, out var sourceData)
                || !sourceData.Enabled)
            {
                continue;
            }
            dict.Value.TryGetValue(i, out var person);
            if (person == null)
            {
                continue;
            }

            // ⚠️ 每次都從物件表重查,不要解參考 PersonDetails.Ptr。
            // Ptr 是這個人被記錄「當下」的原始位址;之後 slot 可能被釋放或換人,
            // 「該索引有東西」(ObjectTable[i] != null)不代表還是同一個人。
            // 下面的 try/catch 也不是防護:AccessViolationException 在 .NET Core
            // 是 corrupted-state exception,catch 不到。
            var current = ServiceManager.ObjectTable[i];
            if (current == null)
            {
                continue;
            }

            // 外部來源(IPC)標的可能不是玩家。那條路徑一個 Character* 都不轉,
            // 身分比對改用 GameObjectId(位址相同不代表還是同一個東西)。
            if (person.AnyObjectKind)
            {
                if (current.GameObjectId != person.Id)
                {
                    ServiceManager.NaviMapManager.RemoveFromBag(person.Id, dict.Key);
                }

                continue;
            }

            // GameObjectId 或位址不符代表這個 slot 已經換人（同一格重用時位址可能不變，所以兩個都比）。
            if (current.GameObjectId != person.Id || current.Address != person.Ptr)
            {
                ServiceManager.NaviMapManager.RemoveFromBag(person.Id, dict.Key);
                continue;
            }

            unsafe
            {
                // 走這次重查到的位址(本幀剛從物件表解析出來,確定是活的)。
                var charPointer = (Character*)current.Address;
                if ((byte)charPointer->GameObject.ObjectKind != (byte)ObjectKind.Player)
                {
                    ServiceManager.NaviMapManager.RemoveFromBag(person.Id, dict.Key);
                    continue;
                }

                // 名字欄位跟加入當下逐位元組相同就是同一個名字；不同才照原樣轉成字串比。
                if (person.NameBytes is { } nameBytes && charPointer->GameObject.Name.SequenceEqual(nameBytes))
                {
                    continue;
                }
            }

            if (current.Name.ToString() != person.Name)
            {
                ServiceManager.NaviMapManager.RemoveFromBag(person.Id, dict.Key);
            }
        }
    }
    private static void CheckNewPeople(in int i)
    {
        if (MarkerUtility.ChecksPassed)
        {
            LookFor(i);
        }
    }

    private static unsafe void LookFor(int i)
    {
        ServiceManager.Configuration.SourceConfigs.TryGetValue(FriendKey, out var friendConfig);
        ServiceManager.Configuration.SourceConfigs.TryGetValue(FcMembersKey, out var fcConfig);
        ServiceManager.Configuration.SourceConfigs.TryGetValue(EveryoneKey, out var everyoneConfig);
        if (fcConfig == null || friendConfig == null || everyoneConfig == null)
        {
            return;
        }
        if (!fcConfig.Enabled && !friendConfig.Enabled && !everyoneConfig.Enabled)
        {
            return;
        }

        Span<byte> fc = null;
        try
        {
            if (ServiceManager.ObjectTable[0] is null)
            {
                return;
            }
            var player = (Character*)ServiceManager.ObjectTable[0]?.Address;
            if (player == null)
            {
                return;
            }

            ServiceManager.NaviMapManager.InCombat = player->InCombat;
            if (ServiceManager.NaviMapManager.InCombat)
            {
                return;
            }
            // 第一個位元組不是 0 ＝ 有公會簡稱（不必為了判空把它轉成字串）。
            var localFc = player->FreeCompanyTag;
            if (localFc[0] != 0)
            {
                fc = localFc;
            }
        }
        catch
        {
            // ignored
        }

        var alreadyInFriendBag = false;
        var alreadyInFcBag = false;
        var obj = ServiceManager.ObjectTable[i];

        if (obj == null) { return; }

        ServiceManager.NaviMapManager.PersonDict.TryGetValue(FriendKey, out var friendDict);
        ServiceManager.NaviMapManager.PersonDict.TryGetValue(FcMembersKey, out var fcDict);

        if (friendDict == null || fcDict == null)
        {
            return;
        }

        if (friendConfig.Enabled && ContainsId(ServiceManager.NaviMapManager.PeopleSnapshot(FriendKey, friendDict), obj))
        {
            alreadyInFriendBag = true;
        }

        if (fcConfig.Enabled && ContainsId(ServiceManager.NaviMapManager.PeopleSnapshot(FcMembersKey, fcDict), obj))
        {
            alreadyInFcBag = true;
        }

        if (alreadyInFcBag && alreadyInFriendBag)
        {
            return;
        }

        var ptr = obj.Address;
        var charPointer = (Character*)ptr;
        if ((byte)charPointer->GameObject.ObjectKind != (byte)ObjectKind.Player)
        {
            return;
        }
        if ((byte)charPointer->GameObject.ObjectKind == (byte)ObjectKind.BattleNpc)
        {
            return;
        }

        if (charPointer->IsAllianceMember && charPointer->IsPartyMember)
        {
            return;
        }

        if (friendConfig.Enabled && !alreadyInFriendBag)
        {
            if (charPointer->IsFriend)
            {
                var personDetails = new PersonDetails(obj.Name.ToString(), obj.GameObjectId, FriendKey, obj.Address) { NameBytes = charPointer->GameObject.Name.ToArray() };
                alreadyInFriendBag = true;
                ServiceManager.NaviMapManager.AddToBag(personDetails);

            }
        }

        if (fcConfig.Enabled && !alreadyInFcBag)
        {
            if (fc != null)
            {
                var tempFc = charPointer->FreeCompanyTag;
                var playerFc = fc;
                if (playerFc.SequenceEqual(tempFc))
                {

                    var personDetails = new PersonDetails(obj.Name.ToString(), obj.GameObjectId, FcMembersKey, obj.Address) { NameBytes = charPointer->GameObject.Name.ToArray() };
                    alreadyInFcBag = true;
                    ServiceManager.NaviMapManager.AddToBag(personDetails);
                }
            }
        }

        if (!alreadyInFcBag && !alreadyInFriendBag && everyoneConfig.Enabled)
        {
            // 與 AddToBag 同一個鍵：已在名單上時它的 TryAdd 本來就不會加，先判掉就不必組名字。
            if (!ServiceManager.NaviMapManager.PersonDict.TryGetValue(EveryoneKey, out var everyoneDict) || everyoneDict == null
                || MarkerUtility.GetObjIndexById(obj.GameObjectId) is not { } everyoneIndex
                || everyoneDict.ContainsKey(everyoneIndex))
            {
                return;
            }

            var personDetails = new PersonDetails(obj.Name.ToString(), obj.GameObjectId, EveryoneKey, obj.Address) { NameBytes = charPointer->GameObject.Name.ToArray() };

            ServiceManager.NaviMapManager.AddToBag(personDetails);

        }
    }

    // 這一格的物件是不是已經在清單裡。每幀都會問，所以走快照陣列、不用 LINQ（不配置列舉器與閉包）。
    private static bool ContainsId(KeyValuePair<int, PersonDetails>[] people, IGameObject obj)
    {
        if (people.Length == 0)
        {
            return false;
        }

        var id = obj.GameObjectId;
        foreach (var entry in people)
        {
            if (entry.Value.Id == id)
            {
                return true;
            }
        }

        return false;
    }

    public void Dispose()
    {
        ServiceManager.Framework.Update -= Iterate;
    }
}
