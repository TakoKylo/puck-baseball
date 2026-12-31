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
        // Counts on when the bots are cleared. The clients of the old ones go at the end of the frame, and would
        // take new bots with the same ids along.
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

            ModeEvents.Subscribe<LevelSpawned>(OnLevelStarted);
            ModeEvents.Subscribe<GameStateChanged>(OnGamePhaseChanged);
            ModeEvents.Subscribe<PlayerDespawned>(OnPlayerRemoved);
            GameStateManager.OnStateChanged += OnBaseballStateChanged;

            Debug.Log($"[{Plugin.MOD_NAME}] DebugCommandHandler initialized");
        }

        public static void Shutdown()
        {
            ClearBots();

            try
            {
                ModeEvents.Unsubscribe<LevelSpawned>(OnLevelStarted);
                ModeEvents.Unsubscribe<GameStateChanged>(OnGamePhaseChanged);
                ModeEvents.Unsubscribe<PlayerDespawned>(OnPlayerRemoved);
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
                BaseballMode.Discard(instance.gameObject);
                instance = null;
            }

            Debug.Log($"[{Plugin.MOD_NAME}] DebugCommandHandler shutdown");
        }

        private static void OnLevelStarted(LevelSpawned _)
        {
            if (NetworkManager.Singleton?.CustomMessagingManager == null) return;
            NetworkManager.Singleton.CustomMessagingManager
                .RegisterNamedMessageHandler(DebugProtocol.CommandMessageName, OnCommandReceived);
            Debug.Log($"[{Plugin.MOD_NAME}] DebugCommandHandler: registered command handler");
        }

        private static void OnGamePhaseChanged(GameStateChanged msg)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (!PuckApiCompat.TryGetGamePhaseChange(msg, out var before, out var phase)) return;

            if (phase == GamePhase.Warmup)
            {
                // Clear bots on warmup so restarts get a clean slate
                ClearBots();
            }
            else if (before == GamePhase.Warmup || phase == GamePhase.FaceOff && fakePlayers.Count == 0)
            {
                // The match begins: auto-fill unclaimed positions, then refresh the
                // batting/fielding setup so bots are positioned correctly. Some may be
                // there since the warmup ("Fill All Positions" in the debug menu).
                if (CountRealPlayers() == 0)
                    return;

                instance?.StartCoroutine(AutoFillBots());
            }
        }

        // Single flag for the entire bot-spawn pipeline (auto-fill before the
        // first inning + per-PrePitch top-off). FillBots has a check-then-spawn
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
            SceneServer.Opening();
        }

        // PrePitch top-off: respawn bots at any Pitcher/OF slot that's gone
        // empty since the match started (real player evicted a bot and then
        // left, disconnect during play, etc.). Bots are HCBB-only roles, so
        // missing them is what causes "no pitcher / no outfielder half the
        // time" between pitches.
        private static void OnBaseballStateChanged(BaseballState prev, BaseballState next)
        {
            if (next != BaseballState.PrePitch) return;
            nextLook = 0f;
            FillGaps();
        }

        // People leave between two pitches too, and without a pitcher the next one never comes.
        private void Update()
        {
            if (Time.time < nextLook) return;
            nextLook = Time.time + 1f;
            if (GameStateManager.CurrentState == BaseballState.PrePitch && Managers.Game?.Phase == GamePhase.Play) FillGaps();
        }

        private static float nextLook;

        private static void FillGaps()
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (botFillInProgress) return;
            if (CountRealPlayers() == 0) return;

            // Skip during warmup — the warmup guard in BallManager etc. expects
            // no bot churn there, and AutoFillBots handles the end of it.
            var gm = Managers.Game;
            if (gm != null && gm.Phase == GamePhase.Warmup) return;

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

        // Also called for every bot that ClearBots takes away.
        private static void OnPlayerRemoved(PlayerDespawned _)
        {
            if (clearingBots || NetworkManager.Singleton?.IsServer != true) return;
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

            // These start matches and score runs: for the server's admins only.
            var sender = PuckPlayers.ByClientId(senderClientId);
            if (senderClientId != NetworkManager.ServerClientId
                && (sender == null || !PlayerUtils.HasPermission(sender, PlayerPermission.Moderator)))
            {
                SendResponse(senderClientId, false, "Only admins can use the debug menu");
                return;
            }

            switch (cmd)
            {
                case "fill_bots":    instance?.StartCoroutine(FillBots(senderClientId)); break;
                case "clear_bots":
                    ClearBots();
                    nextLook = float.MaxValue; // Until the next pitch. They would be back in a second.
                    SendResponse(senderClientId, true, "Bots cleared");
                    break;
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
                BaseballGameMode.Running?.Restart(GamePhase.Warmup);
                SendResponse(sender, true, "Warmup started");
            }
            catch (Exception ex) { SendResponse(sender, false, ex.Message); }
        }

        private static void StartMatch(ulong sender)
        {
            try
            {
                BaseballGameMode.Running?.Restart(GamePhase.FaceOff);
                SendResponse(sender, true, "Match started (FaceOff)");
            }
            catch (Exception ex) { SendResponse(sender, false, ex.Message); }
        }

        private static void NextInning(ulong sender)
        {
            try
            {
                InningManager.Server_DebugAdvanceHalfInning("debug menu next inning");
                SendResponse(sender, true, "Next half-inning started");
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
                        ulong fakeId = BotIdentity.FirstFakeClientId + (ulong)(botIndex++ % BotIdentity.MaxFakeClients);
                        string posLabel = pos.ToString();
                        string teamLabel = team == PlayerTeam.Blue ? "B" : "R";
                        string botName = $"{teamLabel}_{posLabel}";

                        PlayerRole role = PositionManager.GetRoleForPosition(pos, team);
                        var gameState = new PlayerGameState
                        {
                            Phase = PlayerPhase.PositionSelect,
                            Team = team,
                            Role = role,
                        };

                        // The game spawns its own bots with this request too. Team and role are
                        // in it, so game-mode join handlers never observe the bot as Team/Role
                        // None and leave it spectating. IsBot matters: without it the server
                        // tries to send this "client" its updates.
                        Player player = null;
                        EventManager.Trigger(new PlayerSpawnRequested(
                            fakeId,
                            gameState,
                            PuckApiCompat.DefaultCustomization(),
                            PlayerHandedness.Right,
                            BotIdentity.SteamIdPrefix + fakeId,
                            botName,
                            90 + spawned,
                            0,
                            0,
                            0,
                            IsBot: true,
                            Spawned: spawnedPlayer => player = spawnedPlayer));
                        if (player == null) throw new InvalidOperationException("the game did not spawn the player");
                        FreePlace(fakeId);

                        PositionManager.ForceSetPosition(fakeId, team, pos);
                        PositionManager.TransitionPlayerToPlay(player, team, pos);

                        fakePlayers.Add(player);
                        spawned++;

                        instance?.StartCoroutine(ConfigureBot(player, role));

                        Debug.Log($"[{Plugin.MOD_NAME}] DebugCommandHandler: spawned bot {botName} (fakeId={fakeId}) at {(player.PlayerBody != null ? player.PlayerBody.transform.position.ToString("F1") : "nowhere")}");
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

        private static IEnumerator ConfigureBot(Player player, PlayerRole role)
        {
            yield return new WaitForEndOfFrame();
            yield return new WaitForSeconds(0.1f);

            try
            {
                if (player?.PlayerBody == null) yield break;

                var body = player.PlayerBody;
                body.ApplyCustomizations();

                body.Rigidbody.isKinematic   = false;
                body.Rigidbody.constraints   = RigidbodyConstraints.None;
                body.Rigidbody.linearVelocity  = Vector3.zero;
                body.Rigidbody.angularVelocity = Vector3.zero;
                // Do NOT reset position here — PositionBattingTeam or TeleportFieldingTeamToSpawns
                // may have already moved the bot to its correct bench/field position.

                Debug.Log($"[{Plugin.MOD_NAME}] DebugCommandHandler: configured bot {player.Username} role={role}");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] DebugCommandHandler: configure error: {ex.Message}");
            }
        }

        private static bool clearingBots;

        private static void ClearBots()
        {
            // Bots that are still on their way would come after all.
            if (instance != null) instance.StopAllCoroutines();
            botFillInProgress = false;

            NetworkManager net = NetworkManager.Singleton;
            if (net == null || !net.IsServer) return;

            clearingBots = true;
            try
            {
                BotAIManager.ClearAllFielderMovement();
                BotAIManager.ClearAllRunnerMovement();
                foreach (var player in PuckPlayers.All)
                    if (IsFakeClientId(player.OwnerClientId)) RemoveBot(player);
                // Nobody is behind these any more.
                foreach (ulong id in net.ConnectedClients.Keys.Where(IsFakeClientId).ToList()) net.DisconnectClient(id);
            }
            finally
            {
                clearingBots = false;
            }
            fakePlayers.Clear();
            Debug.Log($"[{Plugin.MOD_NAME}] DebugCommandHandler: bots cleared");
        }

        // The netcode makes up a client for every bot. The game counts its list of clients for the server browser,
        // and turns people away when it is full. So a bot is taken off that list as soon as it is there, and
        // its client goes when it goes.
        private static void FreePlace(ulong botId)
        {
            NetworkManager net = NetworkManager.Singleton;
            if (net.ConnectedClients.TryGetValue(botId, out NetworkClient client))
                (net.ConnectedClientsList as List<NetworkClient>)?.Remove(client);
        }

        private static void RemoveBot(Player bot)
        {
            ulong id = bot.OwnerClientId;
            try
            {
                PositionManager.ClearPlayerClaimAcrossTeams(id);
                PuckApiCompat.DespawnCharacter(bot);
                BotManager.Server_DespawnBot(bot);
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] DebugCommandHandler: bot {id} could not be removed: {ex}");
            }
        }

        // Despawn a single bot by client id. Returns true if a live bot was
        // found and despawned; false if the bot was already gone (in which
        // case the stale claim is still scrubbed, so callers can safely
        // re-claim the position). Called by PositionManager when a real
        // player claims a position currently held by a bot — bots yield to
        // real players. When that player leaves it again, FillGaps puts a
        // new bot there.
        public static bool EvictBot(ulong fakeClientId)
        {
            if (!IsFakeClientId(fakeClientId)) return false;

            // Always scrub any tracking state for this id, even if the bot
            // is no longer in our fakePlayers list. Otherwise an orphan
            // position-claim or running-bot entry would block the real
            // player from taking the slot.
            BotAIManager.StopRunnerMovement(fakeClientId);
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

            RemoveBot(target);
            fakePlayers.Remove(target);
            Debug.Log($"[{Plugin.MOD_NAME}] DebugCommandHandler: evicted bot id:{fakeClientId} (yielded to real player)");
            return true;
        }

        private static int CountRealPlayers()
        {
            try
            {
                return PuckPlayers.All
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
    }

    // Bots never vote, so they must not count towards the majority a vote needs.
    [HarmonyPatch(typeof(VoteManager), "Server_AddVoters")]
    public static class VoteManagerFakePlayerPatch
    {
        [HarmonyPostfix]
        public static void RemoveFakeVoters(NetworkList<VoteVoter> ___voteVoters)
        {
            for (int i = ___voteVoters.Count - 1; i >= 0; i--)
            {
                if (___voteVoters[i].SteamId.ToString().StartsWith(BotIdentity.SteamIdPrefix, StringComparison.Ordinal))
                    ___voteVoters.RemoveAt(i);
            }
        }
    }
}

#endif
