using System;

namespace MiniMappingway.Windows;

// 本檔假設與契約：
// - Battalion 判敵我與 TCToolbox FrontlineBirdsEye 同源，改一邊要 grep 另一邊。
// - 純受管理、不依賴 Dalamud：離線探針直接連結本檔。
// - 台服前線的敵對旗標對敵隊玩家恆為 false，所以敵對＝Battalion 表判敵對 或 旗標亮（聯集）；兩者都說不出＝Unknown，不當友方。

/// <summary>雷達上一個玩家相對自己的敵我。</summary>
internal enum RadarRelation : byte
{
    /// <summary>判不出（表沒載入、Battalion 在表外，且旗標沒亮）。必須是零值：default 要落在「不知道」。</summary>
    Unknown = 0,

    Friendly = 1,

    Hostile = 2,
}

/// <summary>遊戲的 Battalion 表：列＝自己的 Battalion、欄＝對方的，true＝互相敵對。</summary>
internal sealed class BattalionHostility
{
    private readonly bool?[] cells;

    public BattalionHostility(int size)
    {
        Size = Math.Max(size, 0);
        cells = new bool?[Size * Size];
    }

    public int Size { get; }

    public void Set(int self, int other, bool hostile)
    {
        if ((uint)self < (uint)Size && (uint)other < (uint)Size)
        {
            cells[(self * Size) + other] = hostile;
        }
    }

    /// <returns>null＝表外或那格沒載入。</returns>
    public bool? Hostile(int self, int other) =>
        (uint)self < (uint)Size && (uint)other < (uint)Size ? cells[(self * Size) + other] : null;

    /// <summary>三隊（0..2）彼此敵對、對自己友好；不符＝讀到的不是預期格式，不拿來判敵我。</summary>
    public bool LooksLikeFrontline()
    {
        for (var a = 0; a < 3; a++)
        {
            for (var b = 0; b < 3; b++)
            {
                if (Hostile(a, b) != (a != b))
                {
                    return false;
                }
            }
        }

        return true;
    }
}

internal static class PvpRadarTeams
{
    // Battalion 表裡三個互相敵對、對自己友好的連號組：0..2、6..8、9..11。
    private static readonly int[] CandidateBases = [0, 6, 9];

    /// <summary>自己的 Battalion 所在組的起始值；不在任何一組（或讀不到＝負值）回 null。</summary>
    public static int? BattalionBase(int self)
    {
        foreach (var b in CandidateBases)
        {
            if (self >= b && self <= b + 2)
            {
                return b;
            }
        }

        return null;
    }

    /// <returns>0..2（黑渦團、雙蛇黨、不滅隊的假設順序，與 TCToolbox 相同）；-1＝不知道。</returns>
    public static int TeamOf(int battalion, int? battalionBase)
    {
        if (battalionBase is not { } b)
        {
            return -1;
        }

        var t = battalion - b;
        return t is >= 0 and <= 2 ? t : -1;
    }

    /// <summary>雷達的敵我判定；team＝對方隊伍 0..2，只在自己與對方都歸得了隊時 ≥0，否則 -1。</summary>
    /// <param name="battalionBase">非 PvP 區傳 null（不歸隊，只走表＋旗標）。</param>
    public static RadarRelation Relate(int self, int other, int? battalionBase, BattalionHostility? table, bool hostileFlag, out int team)
    {
        var selfTeam = TeamOf(self, battalionBase);
        team = TeamOf(other, battalionBase);
        if (selfTeam >= 0 && team >= 0)
        {
            return team == selfTeam ? RadarRelation.Friendly : RadarRelation.Hostile;
        }

        team = -1;
        return Classify(table?.Hostile(self, other), hostileFlag);
    }

    /// <summary>威脅外框用的敵人判定（與 TCToolbox 前線目標面板 IsEnemyDot 同源）：兩邊都歸得了隊就比隊，否則只認 Battalion 表判敵對、不看敵對旗標。</summary>
    public static bool IsThreatEnemy(int self, int other, int? battalionBase, BattalionHostility? table)
    {
        var selfTeam = TeamOf(self, battalionBase);
        var team = TeamOf(other, battalionBase);
        return selfTeam >= 0 && team >= 0 ? team != selfTeam : table?.Hostile(self, other) == true;
    }

    /// <summary>判不出三隊歸屬時的敵我：表判敵對或旗標亮＝敵；表判友好＝友；其餘不知道。</summary>
    public static RadarRelation Classify(bool? tableHostile, bool hostileFlag)
    {
        if (tableHostile == true || hostileFlag)
        {
            return RadarRelation.Hostile;
        }

        return tableHostile == false ? RadarRelation.Friendly : RadarRelation.Unknown;
    }
}
