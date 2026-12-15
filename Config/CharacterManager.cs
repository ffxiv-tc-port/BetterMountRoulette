namespace BetterMountRoulette.Config;

using BetterMountRoulette.Config.Data;
using BetterMountRoulette.Util;

using Dalamud.Plugin.Services;

using Newtonsoft.Json;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

internal sealed class CharacterManager(PluginServices services, Configuration configuration)
{
    private readonly PluginServices _services = services;
    private readonly Configuration _configuration = configuration;
    private CharacterConfig? _characterConfig;

    private IPluginLog PluginLog => _services.PluginLog;

    /// <summary>Entry of the character whose config <see cref="GetCharacterConfig"/> last loaded; read-only.</summary>
    public CharacterConfigEntry? CurrentEntry
        => CurrentPlayerId is ulong id && _configuration.CharacterConfigs.TryGetValue(id, out CharacterConfigEntry? entry) ? entry : null;

    /// <summary>Content ID of the character <see cref="GetCharacterConfig"/> last loaded; the target of <see cref="Import"/>.</summary>
    public ulong? CurrentPlayerId { get; private set; }

    /// <summary>File name of the current character's config when the file exists but could not be parsed; otherwise null.</summary>
    public string? UnreadableFileName { get; private set; }

    /// <summary>
    /// Returns null only when the character's file exists but could not be parsed (<see cref="UnreadableFileName"/>);
    /// that file is never overwritten with defaults, and a later call for the same character tries to read it again.
    /// </summary>
    public CharacterConfig? GetCharacterConfig(ulong playerID)
    {
        if (_characterConfig is { } cfg && playerID == CurrentPlayerId)
        {
            return cfg;
        }

        // 換角色前先存上一個角色：設定視窗的修改當場寫進活物件，原本只在關窗時存。
        SaveCurrentCharacterConfig();
        CurrentPlayerId = playerID;
        _characterConfig = null;
        UnreadableFileName = null;
        if (_configuration.CharacterConfigs.TryGetValue(playerID, out CharacterConfigEntry? known) && !TryLoadCurrent(known))
        {
            return null;
        }

        if (_characterConfig is null)
        {
            CharacterConfigEntry cce = new()
            {
                CharacterName = _services.PlayerState.CharacterName,
                CharacterWorld = _services.PlayerState.HomeWorld.Value.Name.ExtractText() ?? "",
            };

            cce.FileName = $"{playerID}_{cce.CharacterName.Replace(' ', '_')}@{cce.CharacterWorld}.json";

            // 主設定讀壞時對照表會少掉項目，但角色檔還在：先讀同名的檔，不可直接拿預設值覆寫。
            if (known?.FileName != cce.FileName && !TryLoadCurrent(cce))
            {
                return null;
            }

            _characterConfig ??= CreateCharacterConfig();
            _configuration.CharacterConfigs[playerID] = cce;

            SaveCurrentCharacterConfig(cce);
            _services.DalamudPluginInterface.SavePluginConfig(_configuration);
        }

        return _characterConfig;
    }

    // 回 false＝檔案在但讀不懂；沒有檔案或已備份的空檔回 true，_characterConfig 維持 null。
    private bool TryLoadCurrent(CharacterConfigEntry entry)
    {
        _characterConfig = LoadCharacterConfig(entry, out bool unreadable);
        UnreadableFileName = unreadable ? entry.FileName : null;
        return !unreadable;
    }

    public bool Import(ulong fromPlayerID)
    {
        PluginLog.Debug($"Importing {fromPlayerID}");
        if (fromPlayerID == CurrentPlayerId || CurrentPlayerId is not ulong currentPlayer)
        {
            PluginLog.Debug($"No use importing from current character");
            // importing from yourself is a noop and should therefore always succeed
            return true;
        }

        CharacterConfig? characterConfig = LoadCharacterConfig(fromPlayerID);
        if (characterConfig is null || _characterConfig is null)
        {
            List<string> items = [];
            if (characterConfig is null)
            {
                items.Add("imported config is null");
            }

            if (_characterConfig is null)
            {
                items.Add("current config is null");
            }

            PluginLog.Debug($"Unable to import: {string.Join(", ", items)}");

            return false;
        }

        if (!_configuration.CharacterConfigs.TryGetValue(currentPlayer, out CharacterConfigEntry? cce))
        {
            PluginLog.Debug("Unable to import: no entry for the current character");
            return false;
        }

        _characterConfig.CopyFrom(characterConfig);
        SaveCurrentCharacterConfig(cce);

        PluginLog.Debug($"Import successful");
        return true;
    }

    // 項目可能已被刪（登出時「不可刪目前角色」的守衛不成立）⇒ 用 TryGetValue，找不到就不存。
    public void SaveCurrentCharacterConfig()
    {
        if (CurrentPlayerId is ulong playerID && _configuration.CharacterConfigs.TryGetValue(playerID, out CharacterConfigEntry? cce))
        {
            SaveCurrentCharacterConfig(cce);
        }
    }

    private void SaveCharacterConfig(CharacterConfigEntry entry, CharacterConfig? config)
    {
        if (config is null)
        {
            return;
        }

        // 檔案／序列化失敗只記錄：換角色與卸載都會走到這裡，存檔失敗不可擋住載入下一個角色。
        try
        {
            string dir = GetCharConfigDir();
            _ = Directory.CreateDirectory(dir);

            _ = ConfigFileSafety.Save(Path.Combine(dir, entry.FileName), JsonConvert.SerializeObject(config), PluginLog);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            PluginLog.Warning("[設定] 儲存 {File} 失敗（{Type}: {Error}），原檔維持上一次的內容。", entry.FileName, e.GetType().Name, e.Message);
        }
    }

    private CharacterConfig? LoadCharacterConfig(ulong playerID)
    {
        return _configuration.CharacterConfigs.TryGetValue(playerID, out CharacterConfigEntry? cce)
            ? playerID == Configuration.DUMMY_LEGACY_CONFIG_ID
                ? LoadLegacyCharacterConfig()
                : LoadCharacterConfig(cce, out _)
            : null;
    }

    private CharacterConfig LoadLegacyCharacterConfig()
    {
        CharacterConfig result = new()
        {
            FlyingMountRouletteGroup = _configuration.FlyingMountRouletteGroup,
            MountRouletteGroup = _configuration.MountRouletteGroup,
        };

        var reg = new MountRegistry(_services);
        reg.RefreshUnlocked();
        var allMounts = reg.GetUnlockedMounts().Select(x => x.ID).ToHashSet();

        AddGroup(
            result.Groups,
            allMounts,
            _configuration.DefaultGroupName,
            !_configuration.IncludeNewMounts,
            _configuration.EnabledMounts);

        foreach (MountGroup group in _configuration.Groups)
        {
            // "IncludeNewMounts" meant we would just save all non-unlocked mounts as enabled
            // while now we would just save all disabled mounts instead
            AddGroup(result.Groups, allMounts, group.Name, !group.IncludedMeansActive, group.IncludedMounts);
        }

        return result;

        static void AddGroup(
            List<MountGroup> groups,
            HashSet<uint> allMounts,
            string name,
            bool includedMeansActive,
            HashSet<uint> includedMounts)
        {
            MountGroup newGroup = new()
            {
                IncludedMeansActive = includedMeansActive,
                Name = name,
            };

            groups.Add(newGroup);
            if (newGroup.IncludedMeansActive /* Previously "IncludeNewMounts" */)
            {
                newGroup.IncludedMounts.UnionWith(includedMounts);
            }
            else
            {
                // "IncludeNewMounts" meant we would just save all non-unlocked mounts as enabled
                // so now we just save all disabled mounts instead
                newGroup.IncludedMounts.UnionWith(allMounts);
                newGroup.IncludedMounts.ExceptWith(includedMounts);
            }
        }
    }

    private void SaveCurrentCharacterConfig(CharacterConfigEntry entry)
    {
        if (_characterConfig is { } charConfig)
        {
            SaveCharacterConfig(entry, charConfig);
        }
    }

    // unreadable＝檔案在但讀不懂（語法錯、型別不符、沒有讀取權限，或讀取與備份都失敗）；呼叫端不可拿預設值覆寫它。
    private CharacterConfig? LoadCharacterConfig(CharacterConfigEntry cce, out bool unreadable)
    {
        unreadable = false;
        if (cce.FileName is not null /* can still be null if freshly loaded */)
        {
            string path = Path.Combine(GetCharConfigDir(), cce.FileName);

            if (File.Exists(path))
            {
                try
                {
                    CharacterConfig? config = JsonConvert.DeserializeObject<CharacterConfig>(File.ReadAllText(path));
                    if (config is null)
                    {
                        // Newtonsoft 對空白／全 NUL 回 null、不擲例外；GetCharacterConfig 會當成新角色並立刻存預設值。
                        unreadable = ConfigFileSafety.BackupUnreadable(
                            path,
                            "內容是空的或無法辨識，讀不到這個角色的設定",
                            "若是目前登入的角色，接著會改用預設設定並存檔，檔名相同就整份覆寫原檔。",
                            PluginLog) is null;
                    }

                    config?.FillMissing();
                    return config;
                }
                catch (IOException e /* file deleted in the meantime. shouldn't happen, but technically can */)
                {
                    // 回 null ⇒ GetCharacterConfig 會當成新角色、立刻存預設值；檔還在就先備份（備份不成＝當成讀不懂、不存），不在就只記錄。
                    const string consequence = "若是目前登入的角色，接著會改用預設設定並存檔，檔名相同就整份覆寫原檔。";
                    if (File.Exists(path))
                    {
                        unreadable = ConfigFileSafety.BackupUnreadable(path, $"讀取失敗（{e.GetType().Name}: {e.Message}），讀不到這個角色的設定", consequence, PluginLog) is null;
                    }
                    else
                    {
                        PluginLog.Information("[設定] {File}：讀取失敗（{Type}: {Error}），檔案已不在，沒有東西可備份。{Consequence}", cce.FileName, e.GetType().Name, e.Message, consequence);
                    }
                }
                catch (Exception e) when (e is JsonException or UnauthorizedAccessException)
                {
                    unreadable = true;
                    PluginLog.Information(
                        "[設定] {File}：讀不懂這個角色的設定（{Type}: {Error}），原檔不動、不改用預設值存檔；修正或移走該檔後重新登入即可。",
                        cce.FileName,
                        e.GetType().Name,
                        e.Message);
                }
            }
        }

        return null;
    }

    private static CharacterConfig CreateCharacterConfig()
    {
        return new() /* todo: defaults */
        {
            Groups =
            [
                new()
                {
                    Name = Configuration.DEFAULT_GROUP_NAME,
                }
            ],
            IsNew = true,
        };
    }

    private string GetCharConfigDir()
    {
        return _services.DalamudPluginInterface.GetPluginConfigDirectory();
    }
}
