#if !CLIENT_BUILD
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

        // Message names live in Shared/DebugProtocol.cs so the client (DebugMenu)
        // and server (this handler) reference the same literal.

        // HCBB-style: bots only fill the pitcher's mound and the three outfield
        // spots. Infielders (Catcher, 1B, 2B, SS, 3B) are intentionally left
        // unmanned — human players must claim them, otherwise plays through
        // those bases have no defender.
        private static readonly BaseballPosition[] BotFillablePositions = new[]
        {
            BaseballPosition.Pitcher,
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

            EventManager.AddEventListener(
                "Event_Everyone_OnLevelSpawned", OnLevelStarted);
            EventManager.AddEventListener(
                "Event_Everyone_OnGameStateChanged", OnGamePhaseChanged);
            EventManager.AddEventListener(
                "Event_Everyone_OnPlayerRemoved", OnPlayerRemoved);
            GameStateManager.OnStateChanged += OnBaseballStateChanged;

            Debug.Log($"[{Plugin.MOD_NAME}] DebugCommandHandler initialized");
        }

        public static void Shutdown()
        {
            ClearBots();

            try
            {
                EventManager.RemoveEventListener(
                    "Event_Everyone_OnLevelSpawned", OnLevelStarted);
                EventManager.RemoveEventListener(
                    "Event_Everyone_OnGameStateChanged", OnGamePhaseChanged);
                EventManager.RemoveEventListener(
                    "Event_Everyone_OnPlayerRemoved", OnPlayerRemoved);
                GameStateManager.OnStateChanged -= OnBaseballStateChanged;
            }
            catch { }

            try
            {
                NetworkManager.Singleton?.CustomMessagingManager
                    ?.UnregisterNamedMessageHandler(DebugProtocol.CommandMessageName);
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
                .RegisterNamedMessageHandler(DebugProtocol.CommandMessageName, OnCommandReceived);
            Debug.Log($"[{Plugin.MOD_NAME}] DebugCommandHandler: registered command handler");
        }

        private static void OnGamePhaseChanged(Dictionary<string, object> msg)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (!PuckApiCompat.TryGetGamePhaseChange(msg, out _, out var phase)) return;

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

        // Single flag for the entire bot-spawn pipeline (initial FaceOff
        // auto-fill + per-PrePitch top-off). FillBots has a check-then-spawn
        // gap per slot — without this guard, two concurrent invocations could
        // both see an empty slot and double-spawn bots into it.
        private static bool botFillInProgress = false;

        private static IEnumerator AutoFillBots()
        {
            if (CountRealPlayers() == 0)
                yield break;
            if (botFillInProgress)
                yield break;

            botFillInProgress = true;
            Debug.Log($"[{Plugin.MOD_NAME}] DebugCommandHandler: auto-filling bot positions");
            PositionManager.ReconcileActivePlayerClaims();
            yield return instance.StartCoroutine(FillBots(ulong.MaxValue)); // ulong.MaxValue = no client response
            // Rebuild lineup and reposition everyone now that bots exist
            BatterManager.ForceRefreshHalfInning();
            SpawnPointManager.TeleportFieldingTeamToSpawns();
            Debug.Log($"[{Plugin.MOD_NAME}] DebugCommandHandler: auto-fill complete, {fakePlayers.Count} bots active");
            botFillInProgress = false;
        }

        // PrePitch top-off: respawn bots at any Pitcher/OF slot that's gone
        // empty since the match started (real player evicted a bot and then
        // left, disconnect during play, etc.). Bots are HCBB-only roles, so
        // missing them is what causes "no pitcher / no outfielder half the
        // time" between pitches.
        private static void OnBaseballStateChanged(BaseballState prev, BaseballState next)
        {
            if (next != BaseballState.PrePitch) return;
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (botFillInProgress) return;
            if (CountRealPlayers() == 0) return;

            // Skip during warmup — the warmup guard in BallManager etc. expects
            // no bot churn there, and AutoFillBots already handles the first
            // FaceOff after warmup ends.
            var gm = NetworkBehaviourSingleton<GameManager>.Instance;
            if (gm != null && gm.GameState.Value.Phase == GamePhase.Warmup) return;

            if (!AnyBotSlotMissing()) return;

            instance?.StartCoroutine(TopOffBots());
        }

        // First HCBB-legal slot (pitcher + outfield) with no claim on it, or
        // None if the bot roles are full. PositionManager uses this to relocate
        // a bot a human just displaced — the generic unclaimed-position search
        // would hand it an infield spot this scheme leaves unmanned on purpose.
        public static BaseballPosition FindFirstUnclaimedBotPosition(PlayerTeam team)
        {
            foreach (var pos in BotFillablePositions)
                if (!PositionManager.IsTeamPositionClaimed(team, pos))
                    return pos;
            return BaseballPosition.None;
        }

        private static bool AnyBotSlotMissing()
        {
            foreach (var team in new[] { PlayerTeam.Red, PlayerTeam.Blue })
                foreach (var pos in BotFillablePositions)
                    if (!PositionManager.IsTeamPositionClaimed(team, pos))
                        return true;
            return false;
        }

        private static IEnumerator TopOffBots()
        {
            if (botFillInProgress) yield break;
            botFillInProgress = true;
            Debug.Log($"[{Plugin.MOD_NAME}] DebugCommandHandler: PrePitch top-off — filling missing bot slots");
            PositionManager.ReconcileActivePlayerClaims();
            yield return instance.StartCoroutine(FillBots(ulong.MaxValue));
            botFillInProgress = false;
        }

        // ── Command dispatcher ────────────────────────────────────────────────

        private static void OnPlayerRemoved(Dictionary<string, object> _)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (CountRealPlayers() > 0) return;

            Debug.Log($"[{Plugin.MOD_NAME}] DebugCommandHandler: last real player left, clearing bots");
            ClearBots();
        }

        private static void OnCommandReceived(ulong senderClientId, FastBufferReader reader)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;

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
                case "score_blue":   ScoreRun(senderClientId, PlayerTeam.Blue); break;
                case "score_red":    ScoreRun(senderClientId, PlayerTeam.Red);  break;
                case "force_change_sides_debug": instance?.StartCoroutine(ForceChangeSidesDebug(senderClientId)); break;
                case "log_spawn_state": LogSpawnState(senderClientId); break;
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
                    .SendNamedMessage(DebugProtocol.ResponseMessageName, clientId, writer);
            }
            catch { }
        }

        // ── Phase commands ────────────────────────────────────────────────────

        private static void StartWarmup(ulong sender)
        {
            try
            {
                var gm = NetworkBehaviourSingleton<GameManager>.Instance;
                gm?.Server_SetGameState(GamePhase.Warmup, -1, null, null, null, null);
                SendResponse(sender, true, "Warmup started");
            }
            catch (Exception ex) { SendResponse(sender, false, ex.Message); }
        }

        private static void StartMatch(ulong sender)
        {
            try
            {
                var gm = NetworkBehaviourSingleton<GameManager>.Instance;
                gm?.Server_SetGameState(GamePhase.FaceOff, null, 3, null, null, null);
                SendResponse(sender, true, "Match started (FaceOff)");
            }
            catch (Exception ex) { SendResponse(sender, false, ex.Message); }
        }

        private static void NextInning(ulong sender)
        {
            try
            {
                var gm = NetworkBehaviourSingleton<GameManager>.Instance;
                gm?.Server_SetGameState(GamePhase.FaceOff, null, 3, null, null, null);
                SendResponse(sender, true, "Next inning started");
            }
            catch (Exception ex) { SendResponse(sender, false, ex.Message); }
        }

        private static void ScoreRun(ulong sender, PlayerTeam team)
        {
            try
            {
                InningManager.Server_AddRunForTeam(team);
                SendResponse(sender, true, $"Scored run for {team}");
            }
            catch (Exception ex) { SendResponse(sender, false, ex.Message); }
        }

        private static IEnumerator ForceChangeSidesDebug(ulong sender)
        {
            BaseballSpawnDiagnostics.EnableVerbose(12f, "debug menu force change sides");
            BaseballSpawnDiagnostics.LogAllPlayers("before-force-change-sides");

            InningManager.Server_DebugAdvanceHalfInning("debug menu");

            yield return null;
            BaseballSpawnDiagnostics.LogAllPlayers("after-change-sides-frame-1");

            yield return new WaitForSeconds(0.25f);
            PlayerCharacterCleanup.CleanupAllDuplicates();
            BaseballSpawnDiagnostics.LogAllPlayers("after-change-sides-0.25s");

            yield return new WaitForSeconds(0.75f);
            BaseballSpawnDiagnostics.LogAllPlayers("after-change-sides-1.0s");

            SendResponse(sender, true, "Forced change sides; spawn diagnostics written to server log");
        }

        private static void LogSpawnState(ulong sender)
        {
            BaseballSpawnDiagnostics.EnableVerbose(5f, "debug menu snapshot");
            BaseballSpawnDiagnostics.LogAllPlayers("manual-snapshot");
            SendResponse(sender, true, "Spawn snapshot written to server log");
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
                foreach (var pos in BotFillablePositions)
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
                        var puckSlot = FindBotPuckSlot(team, role);
                        var puckSlotReference = puckSlot != null
                            ? new NetworkObjectReference(puckSlot.NetworkObject)
                            : default(NetworkObjectReference);
                        var gameState = new PlayerGameState
                        {
                            Phase = PlayerPhase.PositionSelect,
                            Team = team,
                            Role = role,
                        };
                        FixedString32Bytes steamId = $"BOT_{fakeId}";
                        FixedString32Bytes username = botName;

                        // Newer Puck initializes Player network variables during pre-spawn.
                        // Seed bot state before spawning so game-mode join handlers never
                        // observe the bot as Team/Role None and leave it spectating.
                        player.InitializeNetworkVariables(
                            gameState,
                            PuckApiCompat.DefaultCustomization(),
                            PlayerHandedness.Right,
                            steamId,
                            username,
                            90 + spawned,
                            0,
                            0,
                            0,
                            0,
                            0UL,
                            puckSlotReference,
                            false,
                            false);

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

                mesh.SetJerseyID(player.GetPlayerJerseyID(), team);
                mesh.SetNumber(player.Number.Value.ToString());
                mesh.SetUsername(player.Username.Value.ToString());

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
                var pm = PlayerManager.Instance;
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

        // Despawn a single bot by client id. Returns true if a live bot was
        // found and despawned; false if the bot was already gone (in which
        // case the stale claim is still scrubbed, so callers can safely
        // re-claim the position). Called by PositionManager when a real
        // player claims a position currently held by a bot — bots yield to
        // real players. The roster gap is not auto-filled; next FaceOff
        // auto-fill (or manual /fill_bots) will top off if desired.
        public static bool EvictBot(ulong fakeClientId)
        {
            if (!IsFakeClientId(fakeClientId)) return false;

            // Always scrub any tracking state for this id, even if the bot
            // is no longer in our fakePlayers list. Otherwise an orphan
            // position-claim or running-bot entry would block the real
            // player from taking the slot.
            BotAIManager.StopRunnerMovement(fakeClientId, brake: false);
            PositionManager.ClearPlayerClaimAcrossTeams(fakeClientId);

            Player target = null;
            for (int i = 0; i < fakePlayers.Count; i++)
            {
                var bot = fakePlayers[i];
                if (bot != null && bot.OwnerClientId == fakeClientId)
                {
                    target = bot;
                    break;
                }
            }
            if (target == null) return false;

            try
            {
                if (target.PlayerPosition != null)
                    target.PlayerPosition.Server_Unclaim();
                target.Server_DespawnCharacter();
                if (target.NetworkObject != null && target.NetworkObject.IsSpawned)
                    target.NetworkObject.Despawn(true);
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] DebugCommandHandler: EvictBot {fakeClientId} error: {ex.Message}");
            }

            fakePlayers.Remove(target);
            Debug.Log($"[{Plugin.MOD_NAME}] DebugCommandHandler: evicted bot id:{fakeClientId} (yielded to real player)");
            return true;
        }

        private static int CountRealPlayers()
        {
            try
            {
                var pm = PlayerManager.Instance;
                if (pm == null) return 0;
                return pm.GetPlayers()
                    .Count(p => p != null
                             && !IsFakeClientId(p.OwnerClientId)
                             && (p.Team == PlayerTeam.Blue || p.Team == PlayerTeam.Red));
            }
            catch
            {
                return 0;
            }
        }

        public static bool IsFakePlayer(Player player) => fakePlayers.Contains(player);
        public static bool IsFakeClientId(ulong id)    => id >= 8888888UL && id < 8888888UL + 1000;

        private static PlayerPosition FindBotPuckSlot(PlayerTeam team, PlayerRole role)
        {
            var slots = PuckApiCompat.GetPlayerPositions(team);
            if (slots == null) return null;

            var slot = slots.FirstOrDefault(s => s != null && s.NetworkObject != null && !s.IsClaimed && s.Role == role);
            if (slot == null && role == PlayerRole.Attacker)
                slot = slots.FirstOrDefault(s => s != null && s.NetworkObject != null && !s.IsClaimed && s.Role != PlayerRole.Goalie);
            if (slot == null)
                slot = slots.FirstOrDefault(s => s != null && s.NetworkObject != null && !s.IsClaimed);
            if (slot == null)
                slot = slots.FirstOrDefault(s => s != null && s.NetworkObject != null && s.Role == role);
            if (slot == null && role == PlayerRole.Attacker)
                slot = slots.FirstOrDefault(s => s != null && s.NetworkObject != null && s.Role != PlayerRole.Goalie);
            if (slot == null)
                slot = slots.FirstOrDefault(s => s != null && s.NetworkObject != null);

            return slot;
        }

        private static void ApplyBotNetworkValues(Player player, string username, PlayerTeam team, int number, PlayerRole role = PlayerRole.Attacker)
        {
            if (player == null) return;

            player.Username.Value = username;
            player.Number.Value = number;
            player.CustomizationState.Value = PuckApiCompat.DefaultCustomization();
            PuckApiCompat.SetPlayerGameState(player, null, team, role);
        }
    }

    [HarmonyPatch(typeof(VoteManager), nameof(VoteManager.Server_AddVote))]
    public static class VoteManagerFakePlayerPatch
    {
        [HarmonyPrefix]
        public static void IgnoreFakePlayersInVoteThreshold(ref int requiredVotes)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;

            var playerManager = PlayerManager.Instance;
            if (playerManager == null) return;

            int realPlayers = playerManager.GetPlayers(false)
                .Count(player => player != null && !BotIdentity.IsFakeClientId(player.OwnerClientId));

            int adjustedVotesNeeded = Mathf.Max(1, Mathf.RoundToInt(realPlayers / 2f + 0.5f));
            if (requiredVotes != adjustedVotesNeeded)
            {
                Debug.Log($"[{Plugin.MOD_NAME}] VoteManager: adjusted vote threshold {requiredVotes} -> {adjustedVotesNeeded} (ignoring bots)");
                requiredVotes = adjustedVotesNeeded;
            }
        }
    }
}

#endif
