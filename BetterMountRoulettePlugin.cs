namespace BetterMountRoulette;

using BetterMountRoulette.Config;
using BetterMountRoulette.Config.Data;
using BetterMountRoulette.SubCommands;
using BetterMountRoulette.UI;
using BetterMountRoulette.Util;

using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;

public sealed class BetterMountRoulettePlugin : IDalamudPlugin
{
    private bool _disposedValue;

    public const string COMMAND_TEXT = "/pbmr";

    public const string MOUNT_COMMAND_TEXT = "/pmount";

    ////public const string CommandHelpMessage = $"Does all the things. Type \"{CommandText} help\" for more information.";
    public const string COMMAND_HELP_MESSAGE = $"開啟設定視窗。";

    internal readonly Configuration Configuration;

    internal CharacterConfig? CharacterConfig
    {
        get => _actionHandler.CharacterConfig;
        private set => _actionHandler.CharacterConfig = value;
    }

    private readonly PluginServices _services;
    private readonly ActionHandler _actionHandler;
    internal readonly WindowManager WindowManager;
    internal readonly TextureHelper TextureHelper;
    internal readonly MountRegistry MountRegistry;
    internal readonly CharacterManager CharacterManager;
    private readonly ISubCommand _command;

    public unsafe BetterMountRoulettePlugin(IDalamudPluginInterface pluginInterface)
    {
        ArgumentNullException.ThrowIfNull(pluginInterface);

        _services = new PluginServices(pluginInterface);
        TextureHelper = new TextureHelper(_services);
        MountRegistry = new MountRegistry(_services);

        WindowManager = new WindowManager(this, _services);
        pluginInterface.UiBuilder.Draw += WindowManager.Draw;
        try
        {
            _actionHandler = new ActionHandler(_services, MountRegistry);
            Configuration config = pluginInterface.GetPluginConfig() as Configuration ?? Configuration.Init();
            ConfigVersionManager.DoMigration(config);
            SaveConfig(config);

            Configuration = config;
            CharacterManager = new CharacterManager(_services, config);

            _services.Login += OnLogin;
            _ = _services.Framework.RunOnTick(OnLoginAtLoad);

            _command = InitCommands();

            pluginInterface.UiBuilder.OpenConfigUi += WindowManager.OpenConfigWindow;

            _ = _services.CommandManager.AddHandler(
                COMMAND_TEXT,
                new CommandInfo(HandleCommand) { HelpMessage = COMMAND_HELP_MESSAGE });
            _ = _services.CommandManager.AddHandler(
                MOUNT_COMMAND_TEXT,
                new CommandInfo(_actionHandler.HandleMountCommand)
                {
                    HelpMessage = "從指定群組隨機召喚坐騎，例如「/pmount My Group」會從「My Group」群組召喚坐騎"
                });
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        // 設定讀不懂（null）時視同關閉，收掉上一個角色開著的按鈕。
        bool enable = CharacterConfig?.EnableFlyingRouletteButton ?? false;
        if (!_services.GameFunctions.ToggleFlyingRouletteButton(enable))
        {
            // retry on the next frame if the sheet is not yet loaded
            return;
        }

        _services.Framework.Update -= OnFrameworkUpdate;
    }

    private void ImportCharacterConfig(int? @override = null)
    {
        // 對話框可能撐過換角色：回答時目前角色已不是問的那一個，就不匯入（匯入對象是「當下」角色）。
        ulong? askedFor = CharacterManager.CurrentPlayerId;

        switch (@override ?? Configuration.NewCharacterHandling)
        {
            case Configuration.NewCharacterHandlingModes.IMPORT:
                _ = CharacterManager.Import(Configuration.DUMMY_LEGACY_CONFIG_ID);
                break;
            case Configuration.NewCharacterHandlingModes.BLANK:
                return;
            case Configuration.NewCharacterHandlingModes.ASK:
            default: /* default to "ask" for invalid values */
                WindowManager.OpenDialog(new ConfirmImportCharacterDialog(ConfirmAction));
                break;
        }

        void ConfirmAction(bool import, bool remember)
        {
            int mode = import
                ? Configuration.NewCharacterHandlingModes.IMPORT
                : Configuration.NewCharacterHandlingModes.BLANK;
            if (import && CharacterManager.CurrentPlayerId != askedFor)
            {
                _services.PluginLog.Information("[匯入舊版設定] 回答時已換了角色，這次不匯入。");
            }
            else if (import)
            {
                ImportCharacterConfig(mode);
            }

            if (remember)
            {
                Configuration.NewCharacterHandling = mode;
            }
        }
    }

    private void OnLogin(object? sender, EventArgs e)
    {
        if (_services.PlayerState.IsLoaded)
        {
            // 換了角色＝上一個角色沒回答的匯入詢問不再適用（同角色重登要留著：詢問只在建立新角色設定時出現一次）。
            if (CharacterManager.CurrentPlayerId != _services.PlayerState.ContentId)
            {
                WindowManager.CloseDialogsNow<ConfirmImportCharacterDialog>();
            }

            // 讀不懂時也要明確設 null，不可沿用上一個角色的設定。
            CharacterConfig? config = CharacterManager.GetCharacterConfig(_services.PlayerState.ContentId);
            CharacterConfig = config;
            if (config is null)
            {
                _services.Chat.PrintError(
                    $"[Better Mount Roulette] 讀不懂這個角色的設定檔（{CharacterManager.UnreadableFileName}），"
                    + "坐騎隨機暫時改用遊戲原本的；原檔沒有更動，修正或移走該檔後重新登入即可。");
            }
            else if (config.IsNew && Configuration.CharacterConfigs.ContainsKey(Configuration.DUMMY_LEGACY_CONFIG_ID))
            {
                ImportCharacterConfig();
                config.IsNew = false;
            }

            _services.Framework.Update -= OnFrameworkUpdate;
            _services.Framework.Update += OnFrameworkUpdate;
        }
    }

    // 從載入流程的 RunOnTick 進來：Task 被丟掉，例外不在這裡記就只剩 GC 時一行不帶插件名的 log。
    [SuppressMessage("Design", "CA1031", Justification = "Fire-and-forget task; the failure is logged here instead of going unobserved")]
    private void OnLoginAtLoad()
    {
        try
        {
            if (_services.PlayerState.IsLoaded)
            {
                OnLogin(this, EventArgs.Empty);
            }
        }
        catch (Exception ex)
        {
            _services.PluginLog.Error(ex, "載入時套用目前角色的設定失敗");
        }
    }

    internal void SaveConfig(Configuration configuration)
    {
        if (configuration is null || _services is null)
        {
            return;
        }

        _services.DalamudPluginInterface.SavePluginConfig(configuration);
    }

    private void HandleCommand(string command, string arguments)
    {
        // todo: correctly handle arguments, including
        // [/foo "bar"] being equal to [/foo bar] and the like
        string[] parts = string.IsNullOrEmpty(arguments) ? [] : arguments.Split(' ');
        try
        {
            bool success = _command.Execute(parts);

            if (!success)
            {
                _services.PluginLog.Error($"Invalid command: {command} {arguments}");
                if (!(CharacterConfig?.SuppressChatErrors ?? false))
                {
                    _services.Chat.PrintError($"無效的命令：{command} {arguments}");
                }
            }
        }
        catch (Exception e) when (!(CharacterConfig?.SuppressChatErrors ?? false))
        {
            _services.Chat.PrintError(e.Message);
            throw;
        }
    }

    private ISubCommand InitCommands()
    {
        var allCommands = Assembly.GetExecutingAssembly().GetTypes()
            .Where(x => x.IsAssignableTo(typeof(ISubCommand)) && !x.IsAbstract && !x.IsInterface && x.GetConstructors().Any(x => x.GetParameters().Length == 0))
            .Select(x => (ISubCommand)Activator.CreateInstance(x)!)
            .ToList();
        Dictionary<string, ISubCommand> commands = new(StringComparer.InvariantCultureIgnoreCase);
        foreach (ISubCommand? command in allCommands)
        {
            string fullCommand = (command.ParentCommand + " " + command.CommandName).Trim();
            commands.Add(fullCommand, command);
            command.Plugin = this;
            command.Services = _services;
            command.FullCommand = (COMMAND_TEXT + " " + command.ParentCommand).Trim();
        }

        foreach (ISubCommand? command in allCommands)
        {
            commands[command.ParentCommand ?? string.Empty].AddSubCommand(command);
        }

        return commands[string.Empty];
    }

    private void Dispose(bool disposing)
    {
        if (!_disposedValue)
        {
            if (disposing)
            {
                // TODO: dispose managed state (managed objects)
            }

            SaveOnUnload();

            if (_services != null)
            {
                _services.DalamudPluginInterface.UiBuilder.Draw -= WindowManager.Draw;
                _services.DalamudPluginInterface.UiBuilder.OpenConfigUi -= WindowManager.OpenConfigWindow;

                _ = _services.CommandManager.RemoveHandler(COMMAND_TEXT);
                _ = _services.CommandManager.RemoveHandler(MOUNT_COMMAND_TEXT);

                _services.Dispose();
            }

            _actionHandler?.Dispose();

            // TODO: free unmanaged resources (unmanaged objects) and override finalizer
            // TODO: set large fields to null
            _disposedValue = true;
        }
    }

    // 存檔失敗不可中斷後面的收 hook（沒收＝卸載後 detour 指向已卸載的組件）；建構子中途失敗時欄位可能是 null。
    [SuppressMessage("Design", "CA1031", Justification = "Unload must continue to hook disposal")]
    private void SaveOnUnload()
    {
        try
        {
            CharacterManager?.SaveCurrentCharacterConfig();
        }
        catch (Exception ex)
        {
            _services?.PluginLog.Warning(ex, "卸載時儲存角色設定失敗");
        }

        try
        {
            SaveConfig(Configuration);
        }
        catch (Exception ex)
        {
            _services?.PluginLog.Warning(ex, "卸載時儲存插件設定失敗");
        }
    }

    // // TODO: override finalizer only if 'Dispose(bool disposing)' has code to free unmanaged resources
    ~BetterMountRoulettePlugin()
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
}
