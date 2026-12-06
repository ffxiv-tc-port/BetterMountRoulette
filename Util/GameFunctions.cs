namespace BetterMountRoulette.Util;

using BetterMountRoulette.Util.Hooks;

using System;
using System.Collections.Generic;

using Lumina.Excel.Sheets;
using Lumina.Excel;

using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;

using Dalamud.Hooking;
using Dalamud.Utility.Signatures;

using CSExcelRow = FFXIVClientStructs.FFXIV.Component.Excel.ExcelRow;

public enum MountRouletteOverride
{
    PlainMount = 0,
    NormalRoulette = 1,
    FlyingRoulette = 2,
}

internal sealed class GameFunctions : IDisposable
{
    private const uint GENERAL_ACTION_SHEET_INDEX = 0x68;
    private const uint FLYING_MOUNT_ROULETTE_ROW_INDEX = 24;

    private readonly PluginServices _services;
    private readonly Dictionary<ushort, uint[]?> _maxSpeedUnlockCache = [];

    private bool _disposedValue;
    private bool _flyingRouletteWritten;

    // For finding it in the future:
    // for ( i = 1; i < 0x2B; ++i )
    // {
    //     GeneralActionRow_1 = Component::Exd::ExdModule_GetGeneralActionRow_1(i);
    // Fallible: stays null when the signature no longer matches. Every call site must check for null first
    // (calling a null function pointer is an uncatchable AccessViolationException).
    [Signature("84 D2 0F 84 ?? ?? ?? ?? 4C 8B DC 41 56 48 81 EC 70 01 00 00", Fallibility = Fallibility.Fallible)]
    private readonly unsafe delegate* unmanaged<AgentActionMenu*, bool, void> _agentActionMenuLoadActions;

    // For finding it in the future:
    // ActionManager.UseAction -> ActionManager.UseActionLocation
    // -> sub_DEADBEEF(this, some_game_object, actionType, actionId, spellId, extraParam, .../* in call, not definition */)
    // sub_DEADBEEF: if(!inIdleCam && !inGPose && gameMain.instance.(some_field & 0x40000000 == 0 || byte4(some_other_field) >= 0x40u)) ...
    // Fallible: null when the signature no longer matches; only the cast bar display override is lost.
    [Signature("E8 ?? ?? ?? ?? 41 83 FC 04 0F 84 ?? ?? ?? ?? 41 81 FC 5D 4E 00 00", Fallibility = Fallibility.Fallible)]
    private readonly Hook<ActionManagerInitializeCastBarDetour>? _actionManagerInitializeCastbarHook;

    private readonly AgentMountNoteBookHooks _agentMountNoteBookHooks;

    private unsafe delegate void AgentActionMenuLoadActionsDetour(AgentActionMenu* @this, bool reload);
    // castTimeElapsed/castTimeTotal: callers pass ActionManager.CastTimeElapsed/CastTimeTotal; the native forwards them to the cast bar.
    private unsafe delegate void ActionManagerInitializeCastBarDetour(ActionManager* @this, BattleChara* chara, ActionType actionType, uint actionId, uint spellId, int mountRouletteIndex, float castTimeElapsed, float castTimeTotal);

    public unsafe GameFunctions(PluginServices services)
    {
        _services = services;
        _agentActionMenuLoadActions = null;
        _actionManagerInitializeCastbarHook = null;
        services.GameInteropProvider.InitializeFromAttributes(this);

        if (_agentActionMenuLoadActions == null)
        {
            services.PluginLog.Warning(
                "[改版防護] 找不到「刷新技能清單」的遊戲函式（特徵碼對不上）："
                + "開關飛行坐騎隨機按鈕後「技能與特性」視窗不會立即更新，其餘功能不受影響。");
        }

        if (_actionManagerInitializeCastbarHook is null)
        {
            services.PluginLog.Warning(
                "[改版防護] 找不到「施放條初始化」的遊戲函式（特徵碼對不上）："
                + "召喚坐騎時施放條的顯示不再改寫（會直接顯示坐騎名稱），挑選坐騎的功能不受影響。");
        }

        _actionManagerInitializeCastbarHook?.Enable();

        // 刻意不在這裡刷新技能清單：建構子跑在執行緒池；在線上載入時由登入處理器在框架執行緒套用一次。
        _agentMountNoteBookHooks = new(services);
    }

    // 改寫只對設定後短時間內開始的坐騎詠唱有效：遊戲拒絕或取消時不會有詠唱來清它，靠時效讓殘留失效。
    private const long MOUNT_ROULETTE_OVERRIDE_TTL_MS = 3000;
    private long? _nextMountRouletteOverrideSetAt;

    public MountRouletteOverride? NextMountRouletteOverride
    {
        get;
        set
        {
            field = value;
            _nextMountRouletteOverrideSetAt = value is null ? null : Environment.TickCount64;
            NextMountRouletteOverrideVersion++;
        }
    }

    /// <summary>Changes on every assignment of <see cref="NextMountRouletteOverride"/>; lets a caller tell whether it was the one that set it.</summary>
    public int NextMountRouletteOverrideVersion { get; private set; }

    public void ClearMountRouletteOverride(int ifVersion)
    {
        if (NextMountRouletteOverrideVersion == ifVersion)
        {
            NextMountRouletteOverride = null;
        }
    }

    private MountRouletteOverride? TakeMountRouletteOverride()
    {
        if (NextMountRouletteOverride is not { } value)
        {
            return null;
        }

        long? setAt = _nextMountRouletteOverrideSetAt;
        NextMountRouletteOverride = null;
        return setAt is long t && Environment.TickCount64 - t <= MOUNT_ROULETTE_OVERRIDE_TTL_MS ? value : null;
    }

    public unsafe bool HasMountUnlocked(uint id)
    {
        return PlayerState.Instance()->IsMountUnlocked(id);
    }

    public unsafe bool IsFlightUnlocked()
    {
        ExcelSheet<TerritoryType> territory = _services.DataManager.GetExcelSheet<TerritoryType>();
        TerritoryType currentTerritory = territory.GetRow(_services.ClientState.TerritoryType);
        return currentTerritory.AetherCurrentCompFlgSet.IsValid
            && PlayerState.Instance()->IsAetherCurrentZoneComplete(currentTerritory.AetherCurrentCompFlgSet.RowId);
    }

    public unsafe (byte MaxSpeed, byte CurrentSpeed) GetCurrentTerritoryMountSpeedInfo()
    {
        if (!_maxSpeedUnlockCache.TryGetValue(_services.ClientState.TerritoryType, out uint[]? maxSpeedUnlockIds))
        {
            TerritoryType territoryType = _services.DataManager.GetExcelSheet<TerritoryType>().GetRow(_services.ClientState.TerritoryType);
            if (territoryType.MountSpeed.IsValid)
            {
                MountSpeed mountSpeed = territoryType.MountSpeed.Value;
                maxSpeedUnlockIds = (mountSpeed.Quest.RowId, mountSpeed.Unknown0) switch
                {
                    (0, _) => null,
                    (uint i, 0) => [i],
                    (uint i, uint j) => [i, j]
                };
            }

            _maxSpeedUnlockCache[_services.ClientState.TerritoryType] = maxSpeedUnlockIds;
        }

        if (maxSpeedUnlockIds == null)
        {
            return (0, 0);
        }

        byte maxSpeed = 0;
        byte currentSpeed = 0;

        foreach (uint unlockId in maxSpeedUnlockIds)
        {
            maxSpeed += 1;

            if (UIState.Instance()->IsUnlockLinkUnlockedOrQuestCompleted(unlockId))
            {
                currentSpeed += 1;
            }
        }

        return (maxSpeed, currentSpeed);
    }

    private unsafe void OnActionManagerInitializeCastBar(ActionManager* @this, BattleChara* chara, ActionType actionType, uint actionId, uint spellId, int mountRouletteIndex, float castTimeElapsed, float castTimeTotal)
    {
        if (chara == Control.GetLocalPlayer()) /* don't bork other players' cast bars */
        {
            // mount roulettes are normalized to action type = mount; action id = mount id; mount roulette index = 1 for normal, 2 for flying
            if (actionType == ActionType.Mount && TakeMountRouletteOverride() is { } rouletteOverride)
            {
                mountRouletteIndex = (int)rouletteOverride;
            }
        }

        // only ever invoked through the hook, so the hook exists here
        _actionManagerInitializeCastbarHook!.Original(@this, chara, actionType, actionId, spellId, mountRouletteIndex, castTimeElapsed, castTimeTotal);
    }

    private unsafe void UpdateActionMenu()
    {
        if (_agentActionMenuLoadActions == null)
        {
            return;
        }

        if (_services.ClientState.IsLoggedIn)
        {
            AgentActionMenu* agentActionMenu = AgentModule.Instance()->GetAgentActionMenu();
            if (agentActionMenu->GeneralList.Count > 0)
            {
                // refresh action menu to add the flying mount roulette
                _agentActionMenuLoadActions(agentActionMenu, true);
            }
        }
    }

    private unsafe void Dispose(bool disposing)
    {
        if (!_disposedValue)
        {
            if (disposing)
            {
                // TODO: dispose managed state (managed objects)
            }

            // discard the task. we don't care about waiting
            _ = _services.Framework.RunOnFrameworkThread(() => ToggleFlyingRouletteButton(false));

            // null-conditional: the finalizer also runs for an instance whose constructor threw
            _agentMountNoteBookHooks?.Dispose();
            _actionManagerInitializeCastbarHook?.Dispose();

            _disposedValue = true;
        }
    }

    ~GameFunctions()
    {
        // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
        Dispose(disposing: false);
    }

    public void Dispose()
    {
        // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Enables or disables the flying mount roulette action in the Actions &amp; Traits and Mount Guide windows.
    /// Requires being run on the framework thread to prevent racing conditions.
    /// </summary>
    /// <param name="enableFlyingRouletteButton">The desired display state of the flying mount roulette</param>
    /// <returns>A boolean indicating whether the change was successful</returns>
    internal unsafe bool ToggleFlyingRouletteButton(bool enableFlyingRouletteButton)
    {
        return _services.Framework.IsInFrameworkUpdateThread && ToggleFlyingRouletteButtonInternal(enableFlyingRouletteButton);
    }

    private unsafe bool ToggleFlyingRouletteButtonInternal(bool enableFlyingRouletteButton)
    {
        // 本場沒寫過 22 就不碰那個位元組（寫死的表／列／位移在改版後錯位時，關著的功能也不寫原生記憶體）；
        // 圖鑑 hook 只在寫 22 的同一條路徑啟用，所以此時本來就是關的、技能清單也沒變過。
        if (!enableFlyingRouletteButton && !_flyingRouletteWritten)
        {
            _services.PluginLog.Debug("[飛行輪盤鈕] 本場沒有啟用過，關閉時不寫入技能表");
            return true;
        }

        CSExcelRow* excelSheet = Framework.Instance()->ExdModule->GetRowBySheetIndexAndRowIndex(GENERAL_ACTION_SHEET_INDEX, FLYING_MOUNT_ROULETTE_ROW_INDEX);
        if (excelSheet is null || excelSheet->Data is null)
        {
            return false;
        }

        var rouletteItem = new FlyingMountRoulette(excelSheet);

        Action<AgentMountNoteBookHooks> toggleHooksAction;

        if (enableFlyingRouletteButton)
        {
            toggleHooksAction = x => x.Enable();
        }
        else
        {
            toggleHooksAction = x => x.Disable();
        }

        rouletteItem.SetValue(enableFlyingRouletteButton);
        _flyingRouletteWritten = enableFlyingRouletteButton;
        _services.PluginLog.Debug($"[飛行輪盤鈕] 寫入技能表 UIPriority，啟用={enableFlyingRouletteButton}");
        toggleHooksAction(_agentMountNoteBookHooks);
        UpdateActionMenu();

        return true;
    }

    private readonly unsafe ref struct FlyingMountRoulette(CSExcelRow* sheet)
    {
        private readonly CSExcelRow* _sheet = sheet;

        private const int UI_PRIORITY_OFFSET = 0x12;

        private const byte UI_PRIORITY_VALUE = 22 /* between mount roulette and minion roulette */;
        private const byte DISABLED = 0;

        public byte UIPriority => _sheet != null ? ((byte*)_sheet->Data)[UI_PRIORITY_OFFSET] : (byte)0;

        public void SetValue(bool value)
        {
            SetValue(_sheet, value ? UI_PRIORITY_VALUE : DISABLED);
        }

        private static void SetValue(CSExcelRow* row, byte value)
        {
            ((byte*)row->Data)[UI_PRIORITY_OFFSET] = value;
        }
    }
}
