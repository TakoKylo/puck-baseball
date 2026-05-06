using System;
using System.Collections;
using System.Collections.Generic;
using HarmonyLib;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    public class DebugCommandHandler : MonoBehaviour
    {
        private static DebugCommandHandler instance;

        private static List<Player> fakePlayers = new List<Player>();
        private static int botIndex = 0;

        private const string MSG_CMD      = "baseball:debug";
        private const string MSG_RESPONSE = "baseball:debugResponse";

        private static readonly BaseballPosition[] AllPositions = new[]
        {
            BaseballPosition.Pitcher,
            BaseballPosition.Catcher,
            BaseballPosition.FirstBase,
            BaseballPosition.SecondBase,
            BaseballPosition.Shortstop,
            BaseballPosition.ThirdBase,
            BaseballPosition.LeftField,
            BaseballPosition.CenterField,
            BaseballPosition.RightField,
        };

        public static void Initialize()
        {
            if (instance != null) return;

            var go = new GameObject("BaseballDebugCommandHandler");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<DebugCommandHandler>();

            MonoBehaviourSingleton<EventManager>.Instance.AddEventListener(
                "Event_OnLevelStarted", OnLevelStarted);

            Debug.Log($"[{Plugin.MOD_NAME}] DebugCommandHandler initialized");
        }

        public static void Shutdown()
        {
            ClearBots();

            try
            {
                MonoBehaviourSingleton<EventManager>.Instance.RemoveEventListener(
                    "Event_OnLevelStarted", OnLevelStarted);
            }
            catch { }

            try
            {
                NetworkManager.Singleton?.CustomMessagingManager
                    .UnregisterNamedMessageHandler(MSG_CMD);
            }
            catch { }

            if (instance != null)
            {
                Destroy(instance.gameObject);
                instance = null;
            }

            Debug.Log($"[{Plugin.MOD_NAME}] DebugCommandHandler shutdown");
        }

        private static void OnLevelStarted(Dictionary<string, object> _)
        {
            if (NetworkManager.Singleton?.CustomMessagingManager == null) return;
            NetworkManager.Singleton.CustomMessagingManager
                .RegisterNamedMessageHandler(MSG_CMD, OnCommandReceived);
            Debug.Log($"[{Plugin.MOD_NAME}] DebugCommandHandler: registered command handler");
        }

        // ── Command dispatcher ────────────────────────────────────────────────

        private static void OnCommandReceived(ulong senderClientId, FastBufferReader reader)
        {
            if (!NetworkManager.Singleton.IsServer) return;

            reader.ReadValueSafe(out string cmd);
            reader.ReadValueSafe(out string args);

            Debug.Log($"[{Plugin.MOD_NAME}] DebugCommandHandler: {cmd} ({args}) from {senderClientId}");

            switch (cmd)
            {
                case "fill_bots":    instance?.StartCoroutine(FillBots(senderClientId)); break;
                case "clear_bots":   ClearBots(); SendResponse(senderClientId, true, "Bots cleared"); break;
                case "start_warmup": StartWarmup(senderClientId); break;
                case "start_match":  StartMatch(senderClientId); break;
                case "next_inning":  NextInning(senderClientId); break;
                case "pitch_test":        PitchTest(senderClientId); break;
                case "pitch_speed_up":    PitchAdjust(senderClientId,  5f, 0f); break;
                case "pitch_speed_down":  PitchAdjust(senderClientId, -5f, 0f); break;
                case "pitch_aim_up":      PitchAdjust(senderClientId,  0f, 0.5f); break;
                case "pitch_aim_down":    PitchAdjust(senderClientId,  0f, -0.5f); break;
                default:
                    SendResponse(senderClientId, false, $"Unknown command: {cmd}");
                    break;
            }
        }

        private static void SendResponse(ulong clientId, bool success, string message)
        {
            try
            {
                if (NetworkManager.Singleton?.CustomMessagingManager == null) return;
                using var writer = new FastBufferWriter(256, Allocator.Temp);
                writer.WriteValueSafe(success);
                writer.WriteValueSafe(message);
                NetworkManager.Singleton.CustomMessagingManager
                    .SendNamedMessage(MSG_RESPONSE, clientId, writer);
            }
            catch { }
        }

        // ── Phase commands ────────────────────────────────────────────────────

        private static void StartWarmup(ulong sender)
        {
            try
            {
                var gm = NetworkBehaviourSingleton<GameManager>.Instance;
                gm?.Server_StartGame(true, -1);
                SendResponse(sender, true, "Warmup started");
            }
            catch (Exception ex) { SendResponse(sender, false, ex.Message); }
        }

        private static void StartMatch(ulong sender)
        {
            try
            {
                var gm = NetworkBehaviourSingleton<GameManager>.Instance;
                gm?.Server_SetPhase(GamePhase.FaceOff, 3);
                SendResponse(sender, true, "Match started (FaceOff)");
            }
            catch (Exception ex) { SendResponse(sender, false, ex.Message); }
        }

        private static void NextInning(ulong sender)
        {
            try
            {
                var gm = NetworkBehaviourSingleton<GameManager>.Instance;
                gm?.Server_SetPhase(GamePhase.FaceOff, 3);
                SendResponse(sender, true, "Next inning started");
            }
            catch (Exception ex) { SendResponse(sender, false, ex.Message); }
        }

        private static void PitchTest(ulong sender)
        {
            BallManager.Server_Pitch();
            SendResponse(sender, true, $"Pitch fired (speed={BallManager.PitchSpeed} aimY={BallManager.PitchAimY})");
        }

        private static void PitchAdjust(ulong sender, float dSpeed, float dAim)
        {
            BallManager.PitchSpeed = Mathf.Max(5f, BallManager.PitchSpeed + dSpeed);
            BallManager.PitchAimY  = BallManager.PitchAimY + dAim;
            SendResponse(sender, true, $"Pitch: speed={BallManager.PitchSpeed} aimY={BallManager.PitchAimY:F1}");
        }

        // ── Bot spawning ──────────────────────────────────────────────────────

        private static IEnumerator FillBots(ulong sender)
        {
            int spawned = 0;
            int errors  = 0;

            var playerManager = PlayerManager.Instance;
            if (playerManager == null)
            {
                SendResponse(sender, false, "PlayerManager not found");
                yield break;
            }

            var prefab = Traverse.Create(playerManager).Field("playerPrefab").GetValue<Player>();
            if (prefab == null)
            {
                SendResponse(sender, false, "playerPrefab not found via reflection");
                yield break;
            }

            foreach (PlayerTeam team in new[] { PlayerTeam.Red, PlayerTeam.Blue })
            {
                foreach (var pos in AllPositions)
                {
                    if (PositionManager.IsTeamPositionClaimed(team, pos))
                    {
                        Debug.Log($"[{Plugin.MOD_NAME}] DebugCommandHandler: {team} {pos} already claimed, skipping");
                        continue;
                    }

                    try
                    {
                        ulong fakeId = 8888888UL + (ulong)botIndex++;
                        string posLabel = pos.ToString();
                        string teamLabel = team == PlayerTeam.Blue ? "B" : "R";
                        string botName = $"{teamLabel}_{posLabel}";

                        var playerObj = Instantiate(prefab);
                        var netObj    = playerObj.GetComponent<NetworkObject>();
                        netObj.SpawnWithOwnership(fakeId, true);

                        var player = playerObj.GetComponent<Player>();
                        player.Username.Value = botName;
                        player.Team.Value     = team;
                        player.Number.Value   = 90 + spawned;
                        player.Role.Value     = PlayerRole.Attacker;

                        PositionManager.ForceSetPosition(fakeId, team, pos);

                        Vector3 spawnPos = SpawnPointManager.GetSpawnPosition(pos);
                        Vector3 homeDir  = new Vector3(-0.257f, 0f, 0.253f) - spawnPos;
                        homeDir.y = 0f;
                        Quaternion rot = homeDir == Vector3.zero
                            ? Quaternion.identity
                            : Quaternion.LookRotation(homeDir.normalized);

                        if (player.PlayerBody != null)
                            player.Server_DespawnCharacter();

                        player.Server_SpawnCharacter(spawnPos, rot, PlayerRole.Attacker);

                        fakePlayers.Add(player);
                        spawned++;

                        instance?.StartCoroutine(ConfigureBot(player, team, spawnPos, spawned));

                        Debug.Log($"[{Plugin.MOD_NAME}] DebugCommandHandler: spawned bot {botName} (fakeId={fakeId}) at {spawnPos}");
                    }
                    catch (Exception ex)
                    {
                        Debug.LogError($"[{Plugin.MOD_NAME}] DebugCommandHandler: error spawning bot for {team} {pos}: {ex.Message}");
                        errors++;
                    }

                    yield return new WaitForEndOfFrame();
                }
            }

            SendResponse(sender, true, $"Spawned {spawned} bots ({errors} errors)");
        }

        private static IEnumerator ConfigureBot(Player player, PlayerTeam team, Vector3 spawnPos, int number)
        {
            yield return new WaitForEndOfFrame();
            yield return new WaitForSeconds(0.1f);

            try
            {
                if (player?.PlayerBody == null) yield break;

                var body = player.PlayerBody;
                var mesh = body.PlayerMesh;

                mesh.SetJersey(team, "Default");
                mesh.SetNumber((90 + number).ToString());
                mesh.SetUsername(player.Username.Value.ToString());
                mesh.SetRole(PlayerRole.Attacker);

                body.Rigidbody.isKinematic  = false;
                body.Rigidbody.constraints  = RigidbodyConstraints.FreezeAll;
                body.transform.position     = spawnPos;
                body.Rigidbody.position     = spawnPos;

                Debug.Log($"[{Plugin.MOD_NAME}] DebugCommandHandler: configured bot {player.Username.Value}");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] DebugCommandHandler: configure error: {ex.Message}");
            }
        }

        private static void ClearBots()
        {
            foreach (var player in fakePlayers)
            {
                try
                {
                    if (player == null) continue;
                    PositionManager.ClearPlayerClaimAcrossTeams(player.OwnerClientId);
                    player.Server_DespawnCharacter();
                    player.NetworkObject.Despawn(true);
                }
                catch { }
            }
            fakePlayers.Clear();
            botIndex = 0;
            Debug.Log($"[{Plugin.MOD_NAME}] DebugCommandHandler: bots cleared");
        }

        public static bool IsFakePlayer(Player player) => fakePlayers.Contains(player);
        public static bool IsFakeClientId(ulong id)    => id >= 8888888UL && id < 8888888UL + 1000;
    }
}
