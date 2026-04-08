using System;
using System.Linq;
using System.Text;
using System.Reflection;
using System.Collections.Concurrent;
using System.Threading.Tasks;
using HarmonyLib;
using Godot.Bridge;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Managers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Saves.Runs;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Commands;
using System.Threading;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;

namespace Hotaru.STS2.Mod.OstyKeepHealth {

    [ModInitializer("Init")]
    public class Main {
        public static void Init() {
            try {
                var harmony = new Harmony("hotaru.sts2.mod.ostykeephealth");
                harmony.PatchAll();
                ScriptManagerBridge.LookupScriptsInAssembly(typeof(Main).Assembly);
                Log.Info("[OstyKeepHealth] Mod initialized.");
            } catch (Exception e) {
                Log.Error($"[OstyKeepHealth] Initialization error: {e}");
            }
        }
    }

    /// <summary>
    /// 奥斯提状态数据结构。
    /// </summary>
    public struct OstyStats {
        private const decimal MaxHpCap = 999999999m;
        public decimal Hp;
        public decimal MaxHp;
        public OstyStats(decimal hp, decimal maxHp) {
            Hp = Math.Min(hp, MaxHpCap);
            MaxHp = Math.Min(maxHp, MaxHpCap);
        }
    }

    /// <summary>
    /// OstyVault：管理内存数据与影子存档的持久化。
    /// 通过隔离单人 (SP) 与多人 (MP) 数据字典，确保不同模式下的数据一致性。
    /// </summary>
    public static class OstyVault {
        public static ConcurrentDictionary<ulong, OstyStats> HpData = new();

        public static bool IsMultiplayer() =>
            RunManager.Instance != null && !RunManager.Instance.IsSinglePlayerOrFakeMultiplayer;

        // 持久化文件后缀标识
        private const string Ext = ".hotaru_ostyhealth.save";

        /// <summary>
        /// 将指定模式的内存缓存序列化并写入 ISaveStore 目标路径。
        /// </summary>
        public static void SaveAll(ISaveStore store, string gamePath, bool isMP) {
            if (store == null || string.IsNullOrEmpty(gamePath)) return;
            if (HpData.IsEmpty) return;

            try {
                string shadowPath = gamePath + Ext;
                // 格式：NetId:CurrentHp:MaxHp
                string content = string.Join("\n", HpData.Select(kvp => $"{kvp.Key}:{kvp.Value.Hp}:{kvp.Value.MaxHp}"));
                byte[] bytes = Encoding.UTF8.GetBytes(content);

                store.WriteFile(shadowPath, bytes);
                Log.Info($"[OstyKeepHealth] Shadow data persisted: {shadowPath} (Mode: {(isMP ? "MP" : "SP")} | Records: {HpData.Count})");
            } catch (Exception e) {
                Log.Error($"[OstyKeepHealth] Persistence failed: {e.Message}");
            }
        }

        /// <summary>
        /// 从磁盘读取序列化数据并更新内存字典。
        /// </summary>
        public static void LoadAll(ISaveStore store, string gamePath, bool isMP) {
            if (store == null || string.IsNullOrEmpty(gamePath)) return;
            HpData.Clear();

            string shadowPath = gamePath + Ext;
            try {
                if (!store.FileExists(shadowPath)) {
                    Log.Info($"[OstyKeepHealth] No existing shadow file found: {shadowPath}");
                    return;
                }

                string content = store.ReadFile(shadowPath);
                if (string.IsNullOrEmpty(content)) return;

                string[] lines = content.Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries);
                foreach (string line in lines) {
                    string[] parts = line.Trim().Split(':');
                    if (parts.Length == 3
                        && ulong.TryParse(parts[0], out ulong id)
                        && decimal.TryParse(parts[1], out decimal hp)
                        && decimal.TryParse(parts[2], out decimal maxHp)) {
                        HpData[id] = new OstyStats(hp, maxHp);
                    }
                }
                Log.Info($"[OstyKeepHealth] Data restored from {shadowPath}. Records: {HpData.Count}");
            } catch (Exception e) {
                Log.Error($"[OstyKeepHealth] Data restoration failed: {e.Message}");
            }
        }

        /// <summary>
        /// 移除指定路径下的关联影子文件及备份文件。
        /// </summary>
        public static void DeleteShadow(ISaveStore store, string gamePath) {
            if (store == null || string.IsNullOrEmpty(gamePath)) return;
            string shadowPath = gamePath + Ext;
            string backupPath = shadowPath + ".backup";
            try {
                if (store.FileExists(shadowPath)) {
                    store.DeleteFile(shadowPath);
                    Log.Info($"[OstyKeepHealth] Shadow file deleted: {shadowPath}");
                }
                if (store.FileExists(backupPath)) {
                    store.DeleteFile(backupPath);
                    Log.Info($"[OstyKeepHealth] Shadow backup deleted: {backupPath}");
                }
            } catch (Exception e) {
                Log.Error($"[OstyKeepHealth] File deletion error: {e.Message}");
            }
        }
    }

    [HarmonyPatch(typeof(SerializablePlayer))]
    public static class Patch_NetworkSync {
        private const int MOD_SIGNATURE = 0x444F4B48; // "DOKH"
        private const int MOD_PRIORITY = 1146047304;

        [HarmonyPatch(nameof(SerializablePlayer.Serialize))]
        [HarmonyPostfix]
        [HarmonyPriority(MOD_PRIORITY)]
        static void PostfixSerialize(SerializablePlayer __instance, PacketWriter writer) {
            decimal hp = 0;
            decimal maxHp = 0;
            if (OstyVault.HpData.TryGetValue(__instance.NetId, out var stats)) {
                hp = stats.Hp;
                maxHp = stats.MaxHp;
            }

            // 写入 Mod 签名及数据负载
            writer.WriteInt(MOD_SIGNATURE, 32);
            writer.WriteLong((long)(hp * 100), 64);
            writer.WriteLong((long)(maxHp * 100), 64);
        }

        [HarmonyPatch(nameof(SerializablePlayer.Deserialize))]
        [HarmonyPostfix]
        [HarmonyPriority(MOD_PRIORITY)]
        static void PostfixDeserialize(SerializablePlayer __instance, PacketReader reader) {
            try {
                int sign = reader.ReadInt(32);
                if (sign == MOD_SIGNATURE) {
                    decimal hp = reader.ReadLong(64) / 100m;
                    decimal maxHp = reader.ReadLong(64) / 100m;
                    OstyVault.HpData[__instance.NetId] = new OstyStats(hp, maxHp);
                    // Log.Debug($"[OstyKeepHealth] Network sync received for NetId {__instance.NetId}: {hp}/{maxHp}");
                } else {
                    // 如果签名不匹配，说明数据流解析已严重偏离，可能导致联机同步炸裂
                    Log.Error($"[OstyKeepHealth] Deserialization Mismatch! Expected {MOD_SIGNATURE:X}, Got {sign:X}. Skipping read to prevent crash.");
                }
            } catch (Exception e) {
                Log.Error($"[OstyKeepHealth] Network Read Error: {e.Message}");
            }
        }
    }

    /// <summary>
    /// Harmony 补丁类：拦截 RunSaveManager 的生命周期事件。
    /// </summary>
    [HarmonyPatch(typeof(RunSaveManager))]
    public static class Patch_RunSaveManager {

        /// <summary>
        /// 拦截保存流程。根据当前会话的 Multiplayer 状态位，定向执行影子存档同步。
        /// </summary>
        [HarmonyPatch(nameof(RunSaveManager.SaveRun))]
        [HarmonyPostfix]
        static void PostfixSaveRun(RunSaveManager __instance) {
            try {
                var store = (ISaveStore)AccessTools.Field(typeof(RunSaveManager), "_saveStore").GetValue(__instance);

                if (OstyVault.IsMultiplayer()) {
                    string mpPath = (string)AccessTools.Property(typeof(RunSaveManager), "CurrentMultiplayerRunSavePath").GetValue(__instance);
                    OstyVault.SaveAll(store, mpPath, true);
                } else {
                    string spPath = (string)AccessTools.Property(typeof(RunSaveManager), "CurrentRunSavePath").GetValue(__instance);
                    OstyVault.SaveAll(store, spPath, false);
                }
            } catch (Exception e) {
                Log.Error($"[OstyKeepHealth] SaveRun hook internal error: {e.Message}");
            }
        }

        [HarmonyPatch(nameof(RunSaveManager.LoadRunSave))]
        [HarmonyPostfix]
        static void PostfixLoadSP(RunSaveManager __instance) {
            Log.Info("[OstyKeepHealth] Mode recognized: SinglePlayer");
            ExecuteLoad(__instance, "CurrentRunSavePath", false);
        }

        [HarmonyPatch(nameof(RunSaveManager.LoadMultiplayerRunSave))]
        [HarmonyPostfix]
        static void PostfixLoadMP(RunSaveManager __instance) {
            Log.Info("[OstyKeepHealth] Mode recognized: Multiplayer");
            ExecuteLoad(__instance, "CurrentMultiplayerRunSavePath", true);
        }

        private static void ExecuteLoad(RunSaveManager instance, string pathProp, bool isMP) {
            var store = (ISaveStore)AccessTools.Field(typeof(RunSaveManager), "_saveStore").GetValue(instance);
            var path = (string)AccessTools.Property(typeof(RunSaveManager), pathProp).GetValue(instance);
            OstyVault.LoadAll(store, path, isMP);
        }

        [HarmonyPatch(nameof(RunSaveManager.DeleteCurrentRun))]
        [HarmonyPrefix]
        static void PrefixDelSP(RunSaveManager __instance) {
            OstyVault.HpData.Clear();
            var store = (ISaveStore)AccessTools.Field(typeof(RunSaveManager), "_saveStore").GetValue(__instance);
            var path = (string)AccessTools.Property(typeof(RunSaveManager), "CurrentRunSavePath").GetValue(__instance);
            OstyVault.DeleteShadow(store, path);
        }

        [HarmonyPatch(nameof(RunSaveManager.DeleteCurrentMultiplayerRun))]
        [HarmonyPrefix]
        static void PrefixDelMP(RunSaveManager __instance) {
            OstyVault.HpData.Clear();
            var store = (ISaveStore)AccessTools.Field(typeof(RunSaveManager), "_saveStore").GetValue(__instance);
            var path = (string)AccessTools.Property(typeof(RunSaveManager), "CurrentMultiplayerRunSavePath").GetValue(__instance);
            OstyVault.DeleteShadow(store, path);
        }
    }
    
    /// <summary>
    /// Harmony 补丁类：回到主菜单就清理存储的避免撞车。
    /// </summary>
    [HarmonyPatch(typeof(NMainMenu))]
    public static class Patch_MainMenu {
        [HarmonyPatch(nameof(NMainMenu.Create))]
        [HarmonyPostfix]
        static void PostfixCreate() {
            OstyVault.HpData.Clear();
        }
    }

    /// <summary>
    /// 在战斗开始与结束时进行数据注入与拦截。
    /// </summary>
    public static class CombatPatches {
        private static readonly FieldInfo _stateField = AccessTools.Field(typeof(CombatManager), "_state");

        /// <summary>
        /// 拦截战斗结束点，保存奥斯提当前状态。
        /// </summary>
        [HarmonyPatch(typeof(CombatManager), "EndCombatInternal")]
        public static class Patch_SaveOsty {
            static void Prefix(CombatManager __instance) {
                var state = _stateField.GetValue(__instance) as CombatState;
                if (state?.Players == null) return;
                foreach (var player in state.Players) {
                    if (player.IsOstyAlive && player.Osty != null && player.Osty.CurrentHp > 0) {
                        OstyVault.HpData[player.NetId] = new OstyStats((decimal)player.Osty.CurrentHp, (decimal)player.Osty.MaxHp);
                        Log.Info($"[OstyKeepHealth] Saved Osty for NetId {player.NetId}: {player.Osty.CurrentHp}/{player.Osty.MaxHp}");
                    } else {
                        OstyVault.HpData.TryRemove(player.NetId, out _);
                        Log.Info($"[OstyKeepHealth] Osty is missing/dead for NetId {player.NetId}, clearing saved data.");
                    }
                }
            }
        }

        /// <summary>
        /// 拦截官方 Hook 点，在战斗真正开始前恢复奥斯提。
        /// </summary>
        [HarmonyPatch(typeof(Hook), "BeforeCombatStart")]
        public static class Patch_RestoreOsty {
            // 使用 AsyncLocal 确保守卫标记在异步上下文中正确传递
            private static readonly AsyncLocal<bool> _isBypassing = new();

            static bool Prefix(ref Task __result, IRunState runState, CombatState combatState) {
                // 如果守卫为 true，说明是来自我们内部的手动调用，放行执行原方法体
                if (_isBypassing.Value) {
                    return true;
                }

                // 拦截原方法，并返回我们自定义的顺序执行 Task
                __result = ExecuteRestoreThenOfficial(runState, combatState);
                return false; // 阻止原方法体立即实例化状态机并启动 Task
            }

            private static async Task ExecuteRestoreThenOfficial(IRunState runState, CombatState combatState) {
                // 激活守卫标记
                _isBypassing.Value = true;

                try {
                    // 第一步：执行 Mod 的恢复逻辑（此时官方逻辑尚未启动）
                    if (combatState?.Players != null) {
                        var players = combatState.Players.OrderBy(p => p.NetId).ToList();
                        foreach (var player in players) {
                            if (OstyVault.HpData.TryGetValue(player.NetId, out var stats) && stats.Hp > 0) {
                                Log.Info($"[OstyKeepHealth] Executing pre-combat restore for NetId {player.NetId}");

                                // 异步执行召唤
                                var result = await OstyCmd.Summon(new ThrowingPlayerChoiceContext(), player, stats.Hp, player.Character);

                                // 召唤成功后修正最大生命值
                                if (result != null && result.Creature != null) {
                                    if (result.Creature.MaxHp != (int)stats.MaxHp) {
                                        await CreatureCmd.SetMaxHp(result.Creature, stats.MaxHp);
                                        Log.Info($"[OstyKeepHealth] Osty attributes normalized: {result.Creature.CurrentHp}/{result.Creature.MaxHp}");
                                    }
                                } else {
                                    Log.Error("[OstyKeepHealth] Failed to restore Osty: SummonResult was null.");
                                }
                            }
                        }
                    }

                    // 手动触发原方法
                    var officialTask = Hook.BeforeCombatStart(runState, combatState);
                    if (officialTask != null) {
                        await officialTask;
                    }
                } catch (Exception e) {
                    Log.Error($"[OstyKeepHealth] Sequential restore flow error: {e}");
                } finally {
                    // 任务完成，清理守卫标记
                    _isBypassing.Value = false;
                }
            }
        }
    }
}