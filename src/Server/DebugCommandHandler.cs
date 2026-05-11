using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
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
            MonoBehaviourSingleton<EventManager>.Instance.AddEventListener(
                "Event_OnGamePhaseChanged", OnGamePhaseChanged);
            MonoBehaviourSingleton<EventManager>.Instance.AddEventListener(
                "Event_OnPlayerRemoved", OnPlayerRemoved);

            Debug.Log($"[{Plugin.MOD_NAME}] DebugCommandHandler initialized");
        }

        public static void Shutdown()
        {
            ClearBots();

            try
            {
                MonoBehaviourSingleton<EventManager>.Instance.RemoveEventListener(
                    "Event_OnLevelStarted", OnLevelStarted);
                MonoBehaviourSingleton<EventManager>.Instance.RemoveEventListener(
                    "Event_OnGamePhaseChanged", OnGamePhaseChanged);
                MonoBehaviourSingleton<EventManager>.Instance.RemoveEventListener(
                    "Event_OnPlayerRemoved", OnPlayerRemoved);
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

        private static void OnGamePhaseChanged(Dictionary<string, object> msg)
        {
            if (!NetworkManager.Singleton.IsServer) return;
            var phase = (GamePhase)msg["newGamePhase"];

            if (phase == GamePhase.Warmup)
            {
                // Clear bots on warmup so restarts get a clean slate
                ClearBots();
            }
            else if (phase == GamePhase.FaceOff && fakePlayers.Count == 0)
            {
                // First FaceOff of this match — auto-fill unclaimed positions,
                // then refresh batting/fielding setup so bots are positioned correctly.
                if (CountRealPlayers() == 0)
                    return;

                instance?.StartCoroutine(AutoFillBots());
            }
        }

        private static IEnumerator AutoFillBots()
        {
            if (CountRealPlayers() == 0)
                yield break;

            Debug.Log($"[{Plugin.MOD_NAME}] DebugCommandHandler: auto-filling bot positions");
            PositionManager.ReconcileActivePlayerClaims();
            yield return instance.StartCoroutine(FillBots(ulong.MaxValue)); // ulong.MaxValue = no client response
            // Rebuild lineup and reposition everyone now that bots exist
            BatterManager.ForceRefreshHalfInning();
            SpawnPointManager.TeleportFieldingTeamToSpawns();
            Debug.Log($"[{Plugin.MOD_NAME}] DebugCommandHandler: auto-fill complete, {fakePlayers.Count} bots active");
        }

        // ── Command dispatcher ────────────────────────────────────────────────

        private static void OnPlayerRemoved(Dictionary<string, object> _)
        {
            if (!NetworkManager.Singleton.IsServer) return;
            if (CountRealPlayers() > 0) return;

            Debug.Log($"[{Plugin.MOD_NAME}] DebugCommandHandler: last real player left, clearing bots");
            ClearBots();
        }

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
                case "diag":              RunDiagnostics(senderClientId, args); break;
                case "diag_all":          RunDiagnostics(senderClientId, "all"); break;
                case "record_pitch_start": PitchRecorder.Server_StartRecording(senderClientId); SendResponse(senderClientId, true, "Recording started"); break;
                case "record_pitch_stop":  PitchRecorder.Server_StopRecording(); SendResponse(senderClientId, true, "Recording stopped"); break;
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

        private static void RunDiagnostics(ulong sender, string scenario)
        {
            var result = BaseballDiagnostics.Run(scenario);
            SendResponse(sender, result.Success, result.Message);
        }

        // ── Bot spawning ──────────────────────────────────────────────────────

        private static IEnumerator FillBots(ulong sender)
        {
            int spawned = 0;
            int errors  = 0;

            if (CountRealPlayers() == 0)
            {
                SendResponse(sender, false, "No real players connected; not spawning bots");
                yield break;
            }

            PositionManager.ReconcileActivePlayerClaims();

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
                        var player = playerObj.GetComponent<Player>();

                        PlayerRole role = PositionManager.GetRoleForPosition(pos, team);

                        netObj.SpawnWithOwnership(fakeId, true);
                        ApplyBotNetworkValues(player, botName, team, 90 + spawned, role);

                        PositionManager.ForceSetPosition(fakeId, team, pos);
                        PositionManager.TransitionPlayerToPlay(player, team, pos);

                        Vector3 spawnPos = SpawnPointManager.GetSpawnPositionForPlayer(player);
                        if (spawnPos == Vector3.zero)
                            spawnPos = SpawnPointManager.GetSpawnPosition(pos);
                        Vector3 homeDir  = new Vector3(-0.257f, 0f, 0.253f) - spawnPos;
                        homeDir.y = 0f;
                        Quaternion rot = homeDir == Vector3.zero
                            ? Quaternion.identity
                            : Quaternion.LookRotation(homeDir.normalized);

                        if (player.PlayerBody != null)
                            player.Server_DespawnCharacter();

                        player.Server_SpawnCharacter(spawnPos, rot, role);

                        fakePlayers.Add(player);
                        spawned++;

                        instance?.StartCoroutine(ConfigureBot(player, team, spawnPos, spawned, role));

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

        private static IEnumerator ConfigureBot(Player player, PlayerTeam team, Vector3 spawnPos, int number, PlayerRole role)
        {
            yield return new WaitForEndOfFrame();
            yield return new WaitForSeconds(0.1f);

            try
            {
                if (player?.PlayerBody == null) yield break;

                var body = player.PlayerBody;
                var mesh = body.PlayerMesh;

                mesh.SetJersey(team, "default");
                mesh.SetNumber(player.Number.Value.ToString());
                mesh.SetUsername(player.Username.Value.ToString());
                mesh.SetRole(role);

                body.Rigidbody.isKinematic   = false;
                body.Rigidbody.constraints   = RigidbodyConstraints.None;
                body.Rigidbody.linearVelocity  = Vector3.zero;
                body.Rigidbody.angularVelocity = Vector3.zero;
                // Do NOT reset position here — PositionBattingTeam or TeleportFieldingTeamToSpawns
                // may have already moved the bot to its correct bench/field position.

                Debug.Log($"[{Plugin.MOD_NAME}] DebugCommandHandler: configured bot {player.Username.Value} role={role}");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] DebugCommandHandler: configure error: {ex.Message}");
            }
        }

        private static void ClearBots()
        {
            BotAIManager.ClearAllFielderMovement();
            BotAIManager.ClearAllRunnerMovement();

            var playersToClear = new HashSet<Player>(fakePlayers.Where(p => p != null));
            try
            {
                var pm = NetworkBehaviourSingleton<PlayerManager>.Instance;
                if (pm != null)
                {
                    foreach (var player in pm.GetPlayers())
                    {
                        if (player != null && IsFakeClientId(player.OwnerClientId))
                            playersToClear.Add(player);
                    }
                }
            }
            catch { }

            foreach (var player in playersToClear)
            {
                try
                {
                    if (player.PlayerPosition != null)
                        player.PlayerPosition.Server_Unclaim();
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

        private static int CountRealPlayers()
        {
            try
            {
                var pm = NetworkBehaviourSingleton<PlayerManager>.Instance;
                if (pm == null) return 0;
                return pm.GetPlayers()
                    .Count(p => p != null
                             && !IsFakeClientId(p.OwnerClientId)
                             && (p.Team.Value == PlayerTeam.Blue || p.Team.Value == PlayerTeam.Red));
            }
            catch
            {
                return 0;
            }
        }

        public static bool IsFakePlayer(Player player) => fakePlayers.Contains(player);
        public static bool IsFakeClientId(ulong id)    => id >= 8888888UL && id < 8888888UL + 1000;

        private static void ApplyBotNetworkValues(Player player, string username, PlayerTeam team, int number, PlayerRole role = PlayerRole.Attacker)
        {
            if (player == null) return;

            player.Username.Value = username;
            player.Team.Value     = team;
            player.Number.Value   = number;
            player.Role.Value     = role;

            player.VisorAttackerBlueSkin.Value = new FixedString32Bytes("visor_default_attacker");
            player.VisorAttackerRedSkin.Value  = new FixedString32Bytes("visor_default_attacker");
            player.JerseyAttackerBlueSkin.Value = new FixedString32Bytes("default");
            player.JerseyAttackerRedSkin.Value  = new FixedString32Bytes("default");
            player.StickAttackerBlueSkin.Value = new FixedString32Bytes("classic_attacker");
            player.StickAttackerRedSkin.Value  = new FixedString32Bytes("classic_attacker");
            player.StickShaftAttackerBlueTapeSkin.Value = new FixedString32Bytes("gray_cloth");
            player.StickShaftAttackerRedTapeSkin.Value  = new FixedString32Bytes("gray_cloth");
            player.StickBladeAttackerBlueTapeSkin.Value = new FixedString32Bytes("gray_cloth");
            player.StickBladeAttackerRedTapeSkin.Value  = new FixedString32Bytes("gray_cloth");
            player.Mustache.Value = new FixedString32Bytes("none");
            player.Beard.Value    = new FixedString32Bytes("none");

            if (role == PlayerRole.Goalie)
            {
                player.VisorGoalieBlueSkin.Value = new FixedString32Bytes("visor_default_attacker");
                player.VisorGoalieRedSkin.Value  = new FixedString32Bytes("visor_default_attacker");
                player.JerseyGoalieBlueSkin.Value = new FixedString32Bytes("default");
                player.JerseyGoalieRedSkin.Value  = new FixedString32Bytes("default");
                player.StickGoalieBlueSkin.Value = new FixedString32Bytes("classic_goalie");
                player.StickGoalieRedSkin.Value  = new FixedString32Bytes("classic_goalie");
                player.StickShaftGoalieBlueTapeSkin.Value = new FixedString32Bytes("gray_cloth");
                player.StickShaftGoalieRedTapeSkin.Value  = new FixedString32Bytes("gray_cloth");
                player.StickBladeGoalieBlueTapeSkin.Value = new FixedString32Bytes("gray_cloth");
                player.StickBladeGoalieRedTapeSkin.Value  = new FixedString32Bytes("gray_cloth");
            }
        }
    }

    [HarmonyPatch(typeof(VoteManager), nameof(VoteManager.Server_CreateVote))]
    public static class VoteManagerFakePlayerPatch
    {
        [HarmonyPrefix]
        public static void IgnoreFakePlayersInVoteThreshold(ref int votesNeeded)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;

            var playerManager = NetworkBehaviourSingleton<PlayerManager>.Instance;
            if (playerManager == null) return;

            int realPlayers = playerManager.GetPlayers(false)
                .Count(player => player != null && !DebugCommandHandler.IsFakeClientId(player.OwnerClientId));

            int adjustedVotesNeeded = Mathf.Max(1, Mathf.RoundToInt(realPlayers / 2f + 0.5f));
            if (votesNeeded != adjustedVotesNeeded)
            {
                Debug.Log($"[{Plugin.MOD_NAME}] VoteManager: adjusted vote threshold {votesNeeded} -> {adjustedVotesNeeded} (ignoring bots)");
                votesNeeded = adjustedVotesNeeded;
            }
        }
    }
}
