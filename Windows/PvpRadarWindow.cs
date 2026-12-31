using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Windowing;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using MiniMappingway.Manager;
using MiniMappingway.Properties;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace MiniMappingway.Windows;

/// <summary>
/// 全螢幕玩家雷達:把可接收到的周圍玩家以世界座標投影成螢幕標點(敵紅友藍、判不出敵我畫灰),
/// 主要用於紛爭前線等 PvP 區域(小地圖版本在 PvP 中被遊戲隱藏且本外掛原本直接停畫)。
/// 功能形狀對齊 DailyRoutines 的 FrontlinePlayerRadar:點半徑/僅顯示點/隱藏友方/PvP 外仍顯示。
/// 另可疊一層「把我選定為目標」的連線(預設關)。
/// 純顯示:全程只讀 ObjectTable 已解析好的資料,不施放、不走位、不做任何自動化。
/// 預設關閉,於設定視窗開啟。
/// </summary>
internal class PvpRadarWindow : Window
{
    /// <summary>
    /// 「這個玩家有沒有把我選定為目標」的判定結果。
    /// ⚠️ 必須有零值:欄位/陣列的 default 會落在這裡。
    /// </summary>
    private enum TargetingMe : byte
    {
        /// <summary>沒有,或是判定不出來(兩者在客戶端無法區分)。</summary>
        No = 0,

        /// <summary>對方的硬目標欄位就是我 —— 已確認。</summary>
        Confirmed = 1,

        /// <summary>對方的注視目標是我,但硬目標不是 —— 只能算「可能」。</summary>
        Gaze = 2,
    }

    /// <summary>未確認連線的 alpha 係數,用來和已確認的連線拉開。</summary>
    private const float GazeAlphaFactor = 0.45f;

    private static readonly TimeSpan TargetingDiagInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 每幀重建的繪製資料。
    /// 🔴 只允許放實值型別與 string:這個 List 是欄位、會跨幀存活,
    /// 放進 IGameObject 或 IntPtr 就等於跨幀保存原生指標(物件表的包裝是共用的,跨幀持有會靜默換人或懸空)。
    /// </summary>
    private readonly struct RadarEntry
    {
        public RadarEntry(Vector2 screenPos, uint color, string? name, TargetingMe targeting, byte threat)
        {
            ScreenPos = screenPos;
            Color = color;
            Name = name;
            Targeting = targeting;
            Threat = threat;
        }

        public Vector2 ScreenPos { get; }

        public uint Color { get; }

        public string? Name { get; }

        public TargetingMe Targeting { get; }

        /// <summary>威脅外框圈數;0＝不畫(沒開、不是敵人或不知道)。</summary>
        public byte Threat { get; }
    }

    private readonly List<RadarEntry> _entries = new(64);

    // 🔴 效能：「誰在鎖定我」不需要每幀重算。前線最多 72 人，每幀對每個人做多層結構
    // 解參考（Character->LookAt.Controller.Params[0]）在高幀率下是每秒近萬次，實機回報會影響
    // 遊戲流暢度。目標關係以人類反應時間變化，節流到 TargetingScanIntervalMs 完全夠用；
    // 位置與畫點仍然每幀更新，所以點不會延遲、只有「線」的歸屬最多慢一個間隔。
    private const int TargetingScanIntervalMs = 200;

    private long _nextTargetingScanTick;

    private readonly Dictionary<ulong, TargetingMe> _targetingCache = new(64);

    private int _cachedScanned;

    private int _cachedConfirmed;

    private int _cachedGaze;

    private int _cachedZeroHard;

    private DateTime _lastTargetingDiag = DateTime.MinValue;

    /// <summary>判不出敵我的玩家用的中性灰(ABGR),刻意不給設定:「不知道」不該被調成像敵或友。</summary>
    private const uint UnknownRelationColor = 0xFFA0A0A0;

    private const int BattalionColumns = 15;

    private bool _battalionTableTried;

    private BattalionHostility? _battalionTable;

    /// <summary>表為什麼不能用;null＝已載入且格式正確。</summary>
    private string? _battalionTableProblem;

    private uint _relationLogTerritory = uint.MaxValue;

    private bool _relationLoggedThisTerritory;

    /// <summary>威脅外框的資料來源;設定視窗也讀它顯示狀態。</summary>
    internal readonly PvpThreatClient Threat = new();

    private bool _threatUsedThisTerritory;

    public PvpRadarWindow() : base("MMWPvpRadar")
    {
        Flags |= ImGuiWindowFlags.NoInputs | ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground
            | ImGuiWindowFlags.NoBringToFrontOnFocus | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNavFocus
            | ImGuiWindowFlags.NoSavedSettings;

        ForceMainWindow = true;
        RespectCloseHotkey = false;
        IsOpen = true;
    }

    public override bool DrawConditions()
    {
        var config = ServiceManager.Configuration;
        if (!config.Enabled || !config.PvpRadarEnabled)
        {
            return false;
        }
        if (!ServiceManager.ClientState.IsLoggedIn)
        {
            return false;
        }

        // 換區在這裡記,不在 Draw:非 PvP 區不畫,連打兩場同一張圖時 Draw 看不到中間換過區。
        var territory = (uint)ServiceManager.ClientState.TerritoryType;
        if (territory != _relationLogTerritory)
        {
            LogThreatSummary();
            _relationLogTerritory = territory;
            _relationLoggedThisTerritory = false;
        }

        if (!ServiceManager.ClientState.IsPvPExcludingDen && !config.PvpRadarOutsidePvp)
        {
            return false;
        }
        if (ServiceManager.NaviMapManager.CheckIfLoading())
        {
            return false;
        }

        return true;
    }

    public override void PreDraw()
    {
        base.PreDraw();
        var viewport = ImGui.GetMainViewport();
        // ForceMainWindow 會自己加主 viewport 位移、Size 會被框架再乘 GlobalScale ⇒ 這裡給相對位置與未縮放尺寸。
        Position = Vector2.Zero;
        Size = viewport.Size / ImGuiHelpers.GlobalScale;
    }

    public override void Draw()
    {
        var config = ServiceManager.Configuration;
        var drawList = ImGui.GetWindowDrawList();

        var local = ServiceManager.ObjectTable[0];
        if (local == null)
        {
            return;
        }

        // 前線三方陣營:CharacterData.Battalion 落在自己那組(0..2／6..8／9..11)就歸隊上色;
        // 歸不了隊時改查 Battalion 表,與敵對旗標取聯集(台服前線那個旗標對敵隊恆為 false)。
        var inPvp = ServiceManager.ClientState.IsPvPExcludingDen;
        var localBattalion = GetBattalion(local);
        var battalionBase = inPvp ? PvpRadarTeams.BattalionBase(localBattalion) : null;
        var table = GetBattalionTable();
        var unknownCount = 0;
        var unknownSample = -1;
        var localId = local.GameObjectId;
        var threatOn = inPvp && config.PvpRadarThreatRings;
        if (threatOn)
        {
            Threat.Poll();
            _threatUsedThisTerritory = true;
        }

        // 連線的終點是自己,所以先確認自己投影得出來;投影不到就整層不畫。
        var localScreenPos = Vector2.Zero;
        var drawTargetingLines = false;
        if (config.PvpRadarShowTargetingMeLines
            && ServiceManager.GameGui.WorldToScreen(local.Position, out var localProjected))
        {
            localScreenPos = localProjected;
            drawTargetingLines = true;
        }

        // 目標關係節流：時間到才真的重掃，否則沿用上一次的快取（見欄位處的說明）。
        var now = Environment.TickCount64;
        var rescanTargeting = config.PvpRadarShowTargetingMeLines && now >= _nextTargetingScanTick;
        if (rescanTargeting)
        {
            _nextTargetingScanTick = now + TargetingScanIntervalMs;
            _targetingCache.Clear();
            _cachedScanned = 0;
            _cachedConfirmed = 0;
            _cachedGaze = 0;
            _cachedZeroHard = 0;
        }


        _entries.Clear();

        foreach (var obj in ServiceManager.ObjectTable)
        {
            if (obj is not IPlayerCharacter pc)
            {
                continue;
            }
            if (pc.GameObjectId == localId)
            {
                continue;
            }
            if (pc.CurrentHp == 0)
            {
                continue;
            }

            // 目標判定刻意放在可見性過濾「之前」:被「不顯示友方」濾掉、或投影不到螢幕上
            // (例如在身後)的人一樣要算進人數,否則畫面會把「看不到」講成「沒有人」。
            var targeting = TargetingMe.No;
            if (config.PvpRadarShowTargetingMeLines)
            {
                if (rescanTargeting)
                {
                    _cachedScanned++;
                    ReadTargetIds(pc, out var hardTargetId, out var gazeTargetId);

                    if (hardTargetId == 0)
                    {
                        _cachedZeroHard++;
                    }

                    if (hardTargetId == localId)
                    {
                        targeting = TargetingMe.Confirmed;
                        _cachedConfirmed++;
                    }
                    else if (gazeTargetId == localId)
                    {
                        targeting = TargetingMe.Gaze;
                        _cachedGaze++;
                    }

                    _targetingCache[pc.GameObjectId] = targeting;
                }
                else if (!_targetingCache.TryGetValue(pc.GameObjectId, out targeting))
                {
                    // 這一幀新出現、還沒被掃到的人：當「不知道」處理，不畫線。
                    targeting = TargetingMe.No;
                }
            }

            var battalion = GetBattalion(pc);
            var relation = PvpRadarTeams.Relate(
                localBattalion, battalion, battalionBase, table, pc.StatusFlags.HasFlag(StatusFlags.Hostile), out var team);
            uint color;

            if (team >= 0)
            {
                // 三方陣營模式:自己那隊=友方色,其餘兩隊各自陣營色
                color = relation == RadarRelation.Friendly
                    ? config.PvpRadarFriendlyColor
                    : team switch
                    {
                        0 => config.PvpRadarTeamMaelstromColor,
                        1 => config.PvpRadarTeamAdderColor,
                        _ => config.PvpRadarTeamFlamesColor,
                    };
            }
            else
            {
                color = relation switch
                {
                    RadarRelation.Hostile => config.PvpRadarEnemyColor,
                    RadarRelation.Friendly => config.PvpRadarFriendlyColor,
                    _ => UnknownRelationColor,
                };
                if (relation == RadarRelation.Unknown)
                {
                    unknownCount++;
                    unknownSample = battalion;
                }
            }

            // 只藏確定是友方的;判不出的照畫,藏了可能就是藏掉敵人。
            if (relation == RadarRelation.Friendly && config.PvpRadarHideFriendly)
            {
                continue;
            }

            // 投影前查:身後的敵人也算進本場計數。
            byte threat = 0;
            if (threatOn && Threat.Ready && PvpRadarTeams.IsThreatEnemy(localBattalion, battalion, battalionBase, table))
            {
                threat = Threat.LevelOf(pc);
            }

            // WorldToScreen 已含主 viewport 位移,回傳即為全域 ImGui 座標
            if (!ServiceManager.GameGui.WorldToScreen(pc.Position, out var screenPos))
            {
                continue;
            }

            string? name = null;
            if (!config.PvpRadarOnlyDot)
            {
                var nameText = pc.Name.TextValue;
                if (nameText.Length != 0)
                {
                    name = nameText;
                }
            }

            _entries.Add(new RadarEntry(screenPos, color, name, targeting, threat));
        }

        // 先畫連線再畫標點:連線是背景資訊,不應該蓋住判定點。
        if (drawTargetingLines)
        {
            DrawTargetingLines(drawList, config, localScreenPos);
        }

        foreach (var entry in _entries)
        {
            drawList.AddCircleFilled(entry.ScreenPos, config.PvpRadarDotRadius, entry.Color);
            drawList.AddCircle(entry.ScreenPos, config.PvpRadarDotRadius, 0xFF000000, 0, 1.5f);
            if (entry.Threat > 0)
            {
                DrawThreatRings(drawList, entry.ScreenPos, config.PvpRadarDotRadius, entry.Threat, entry.Color);
            }

            if (entry.Name != null)
            {
                var textSize = ImGui.CalcTextSize(entry.Name);
                var textPos = entry.ScreenPos + new Vector2(-textSize.X / 2f, config.PvpRadarDotRadius + 2f);
                drawList.AddText(textPos + new Vector2(1f, 1f), 0xFF000000, entry.Name);
                drawList.AddText(textPos, entry.Color, entry.Name);
            }
        }

        if (drawTargetingLines && config.PvpRadarTargetingMeShowCount)
        {
            var known = _cachedConfirmed + (config.PvpRadarTargetingMeIncludeGaze ? _cachedGaze : 0);
            if (known > 0)
            {
                DrawTargetingCount(drawList, config, localScreenPos, known);
            }
        }

        LogTargetingDiagnostics(config, _cachedScanned, _cachedConfirmed, _cachedGaze, _cachedZeroHard);
        LogUnknownRelations(localBattalion, unknownCount, unknownSample);
    }

    /// <summary>點外的同心圈;每圈先畫黑色外框再畫點的顏色細線,不填色(與 TCToolbox 前線目標面板同一畫法)。</summary>
    private static void DrawThreatRings(ImDrawListPtr drawList, Vector2 center, float dotRadius, byte level, uint color)
    {
        var scale = ImGui.GetFontSize() / 16f;
        var gap = 2.5f * scale;
        var thin = 1.2f * scale;
        for (var i = 1; i <= level && i <= PvpThreatClient.MaxLevel; i++)
        {
            var r = dotRadius + 1f + (gap * i);
            drawList.AddCircle(center, r, 0xFF000000, 0, thin + (1.5f * scale));
            drawList.AddCircle(center, r, color, 0, thin);
        }
    }

    /// <summary>離開開過威脅外框的區域時寫一行 Information:本場查過的敵人各幾圈、TCToolbox 端狀態。名字不寫。</summary>
    private void LogThreatSummary()
    {
        if (!_threatUsedThisTerritory)
        {
            return;
        }

        _threatUsedThisTerritory = false;
        var c = Threat.CountLevels();
        ServiceManager.Log.Information(
            "PvP 雷達威脅外框:上一區({Territory})查過 {Enemies} 名敵人,3 圈 {L3}・2 圈 {L2}・1 圈 {L1}・無 {L0};TCToolbox {State}、近 90 天 {Matches} 場{Error}",
            _relationLogTerritory,
            c[0] + c[1] + c[2] + c[3],
            c[3],
            c[2],
            c[1],
            c[0],
            Threat.Status,
            Threat.Matches,
            Threat.LastError is { } e ? $"、最近一次端點失敗 {e}" : string.Empty);
        Threat.ResetMatch();
    }

    /// <summary>每區一次:有玩家判不出敵我(畫成灰)時寫一行 Information,附自己的 Battalion 與表的狀態。</summary>
    private void LogUnknownRelations(int localBattalion, int unknownCount, int sampleBattalion)
    {
        if (unknownCount == 0 || _relationLoggedThisTerritory)
        {
            return;
        }

        _relationLoggedThisTerritory = true;
        ServiceManager.Log.Information(
            "PvP 雷達:本區({Territory})有 {Count} 名玩家判不出敵我、畫成灰色;自己 Battalion {Self}、其中一人 {Other};Battalion 表:{Table}",
            _relationLogTerritory,
            unknownCount,
            localBattalion,
            sampleBattalion,
            _battalionTableProblem ?? "已載入");
    }

    /// <summary>
    /// 只讀一次;讀不到或格式不對回 null(只剩敵對旗標能判敵,其餘畫灰),原因記在 _battalionTableProblem 並寫一行 Information。
    /// </summary>
    private BattalionHostility? GetBattalionTable()
    {
        if (_battalionTableTried)
        {
            return _battalionTable;
        }

        _battalionTableTried = true;
        try
        {
            var sheet = ServiceManager.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Battalion>();
            var t = new BattalionHostility(BattalionColumns);
            foreach (var row in sheet)
            {
                for (var c = 0; c < BattalionColumns; c++)
                {
                    t.Set((int)row.RowId, c, BattalionColumn(row, c));
                }
            }

            if (!t.LooksLikeFrontline())
            {
                _battalionTableProblem = $"格式不是預期的三隊互相敵對({sheet.Count} 列),不使用";
            }
            else
            {
                _battalionTable = t;
            }
        }
        catch (Exception ex)
        {
            _battalionTableProblem = $"讀取失敗:{ex.Message}";
        }

        if (_battalionTableProblem != null)
        {
            ServiceManager.Log.Information("PvP 雷達:Battalion 表{Problem};歸不了隊的玩家只看敵對旗標,其餘畫成灰色。", _battalionTableProblem);
        }

        return _battalionTable;
    }

    private static bool BattalionColumn(in Lumina.Excel.Sheets.Battalion r, int c) => c switch
    {
        0 => r.Unknown0,
        1 => r.Unknown1,
        2 => r.Unknown2,
        3 => r.Unknown3,
        4 => r.Unknown4,
        5 => r.Unknown5,
        6 => r.Unknown6,
        7 => r.Unknown7,
        8 => r.Unknown8,
        9 => r.Unknown9,
        10 => r.Unknown10,
        11 => r.Unknown11,
        12 => r.Unknown12,
        13 => r.Unknown13,
        14 => r.Unknown14,
        _ => false,
    };

    /// <summary>
    /// 從每個把我選定為目標的玩家畫一條線到自己。
    /// 顯示風格對齊 NecroLens:有方向(已確認的畫箭頭)、有外框(黑線墊底)、不對顏色做疊加。
    /// 兩態:已確認＝實色;「可能」＝同一個色相,畫細、alpha 降低、不給箭頭。
    /// </summary>
    private void DrawTargetingLines(ImDrawListPtr drawList, Configuration config, Vector2 localScreenPos)
    {
        var baseColor = config.PvpRadarTargetingMeLineColor;
        var gazeColor = WithAlphaFactor(baseColor, GazeAlphaFactor);
        var baseThickness = config.PvpRadarTargetingMeLineThickness;
        var includeGaze = config.PvpRadarTargetingMeIncludeGaze;

        foreach (var entry in _entries)
        {
            var confirmed = entry.Targeting == TargetingMe.Confirmed;
            if (!confirmed && (entry.Targeting != TargetingMe.Gaze || !includeGaze))
            {
                continue;
            }

            var color = confirmed ? baseColor : gazeColor;
            var thickness = confirmed ? baseThickness : baseThickness * 0.6f;
            var outlineColor = WithAlphaFactor(0xFF000000, confirmed ? 1f : GazeAlphaFactor);

            drawList.AddLine(entry.ScreenPos, localScreenPos, outlineColor, thickness + 2f);
            drawList.AddLine(entry.ScreenPos, localScreenPos, color, thickness);

            if (confirmed)
            {
                DrawArrowHead(drawList, entry.ScreenPos, localScreenPos, color, thickness, config.PvpRadarDotRadius);
            }
        }
    }

    /// <summary>
    /// 在自己頭上顯示人數。
    /// 🔴 尾綴的 "+" 是刻意的:ObjectTable 只有客戶端實際收得到的對象,
    /// 這個數字是下限,不是「總共有幾個人選我」。畫成純數字會直接誤導使用者。
    /// </summary>
    private static void DrawTargetingCount(ImDrawListPtr drawList, Configuration config, Vector2 localScreenPos, int known)
    {
        var label = string.Format(Resources.PvpRadarTargetingMeCount, known);
        var textSize = ImGui.CalcTextSize(label);
        var textPos = localScreenPos + new Vector2(-textSize.X / 2f, -(config.PvpRadarDotRadius + textSize.Y + 6f));

        drawList.AddText(textPos + new Vector2(1f, 1f), 0xFF000000, label);
        drawList.AddText(textPos, config.PvpRadarTargetingMeLineColor, label);
    }

    /// <summary>
    /// 在靠近自己的那一端畫一個指向自己的箭頭,讓「誰指向誰」不需要靠顏色就看得出來。
    /// </summary>
    private static void DrawArrowHead(ImDrawListPtr drawList, Vector2 from, Vector2 to, uint color, float thickness, float dotRadius)
    {
        var delta = to - from;
        var length = delta.Length();
        var headLength = MathF.Max(8f, thickness * 3.5f);

        // 線比箭頭還短就不畫,否則箭頭會反過來蓋掉整條線。
        if (length < headLength + dotRadius + 2f)
        {
            return;
        }

        var direction = delta / length;
        var perpendicular = new Vector2(-direction.Y, direction.X) * (headLength * 0.4f);
        var tip = to - (direction * (dotRadius + 2f));
        var back = tip - (direction * headLength);

        drawList.AddTriangleFilled(back + perpendicular, back - perpendicular, tip, color);
    }

    /// <summary>
    /// 把 ImGui U32(ABGR)的 alpha 乘上係數,RGB 不動。
    /// 用來由單一顏色設定推出「未確認」的暗色,而不是再開一個顏色設定。
    /// </summary>
    private static uint WithAlphaFactor(uint color, float factor)
    {
        var alpha = (uint)MathF.Round(((color >> 24) & 0xFF) * factor);
        if (alpha > 0xFF)
        {
            alpha = 0xFF;
        }

        return (color & 0x00FFFFFF) | (alpha << 24);
    }

    /// <summary>
    /// 讀取「這個角色把誰當目標」。讀不到時兩者都回 0 —— 0 代表「不知道」,不代表「沒有目標」。
    /// </summary>
    /// <remarks>
    /// 兩個來源都是 Character 結構內的**行內欄位**:不解參考次級指標、不呼叫任何特徵碼函式(簽章對不上不會變成呼叫位址 0)。
    ///  * hardTargetId = Character.TargetId。CS 註記這個欄位「不會為本機玩家設定」,而呼叫端一定已經排除自己,剛好合用。
    ///  * gazeTargetId = LookAt 注視目標。⚠️ 那個位置是 union:只有 Type == GameObjectId 時
    ///    才是物件 ID,Type 是 2/3 時同一塊記憶體是 Vector3 座標。
    ///    所以這裡自己判別 Type。
    /// </remarks>
    private static unsafe void ReadTargetIds(Dalamud.Game.ClientState.Objects.Types.IGameObject obj, out ulong hardTargetId, out ulong gazeTargetId)
    {
        hardTargetId = 0;
        gazeTargetId = 0;

        var ch = (FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)obj.Address;
        if (ch == null)
        {
            return;
        }

        hardTargetId = ch->TargetId;

        var gaze = ch->LookAt.Controller.Params[0].TargetParam;
        if (gaze.Type == CharacterLookAtTargetParam.TargetInfoType.GameObjectId)
        {
            gazeTargetId = gaze.TargetId;
        }
    }

    /// <summary>
    /// 目標連線診斷(節流,Debug 級:每 30 秒一行,只在要追查時開 Debug 看)。
    /// 最關鍵的欄位是 zeroHardTarget:如果它長期等於 scannedPlayers,代表本機端根本沒有
    /// 其他玩家的目標資料(或欄位對不上台服),而不是「真的沒人選我為目標」。
    /// </summary>
    private void LogTargetingDiagnostics(Configuration config, int scannedPlayers, int confirmedCount, int gazeCount, int zeroHardTarget)
    {
        if (!config.PvpRadarShowTargetingMeLines || scannedPlayers == 0)
        {
            return;
        }

        var now = DateTime.UtcNow;
        if (now - _lastTargetingDiag < TargetingDiagInterval)
        {
            return;
        }

        _lastTargetingDiag = now;

        ServiceManager.Log.Debug(
            "PvP 雷達目標連線:掃描 {Scanned} 名玩家,已確認以我為目標 {Confirmed},注視我 {Gaze},硬目標欄位為 0 的 {Zero}",
            scannedPlayers,
            confirmedCount,
            gazeCount,
            zeroHardTarget);
    }

    /// <summary>
    /// 讀取 CS CharacterData.Battalion(遊戲用來判定敵我/隊伍歸屬的欄位)。
    /// 讀不到時回傳 -1(歸不了隊、表也查不到)。只在同一幀內讀位址、只回純量。
    /// </summary>
    private static unsafe int GetBattalion(Dalamud.Game.ClientState.Objects.Types.IGameObject obj)
    {
        var ch = (FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)obj.Address;
        if (ch == null)
        {
            return -1;
        }

        return ch->CharacterData.Battalion;
    }
}
