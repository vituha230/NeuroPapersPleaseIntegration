extern alias Game;

using System;
using System.Collections;
using HarmonyLib;
using NeuroSdk.Websocket;
using UnityEngine;

namespace PapersPleaseIntegration.Patches
{
    internal static class PokeManager
    {
        private static readonly string[] PokePhrases =
        {
            "[Choose next action to do]",
            "[Do another action]",
            "...",
            "[Perform next action]",
            "[Use next command]",
            "[Do something]"
        };

        private const float DisabledTimeoutSeconds = 30f;
        private static readonly System.Random Random = new System.Random();
        private static int activeDayId = -1;
        private static int generation;
        private static bool running;
        private static int trackedDayId = -1;
        private static int disabledDayId = -1;
        private static double disabledSince;
        private static int timeoutOverrideDayId = -1;
        private static bool timeoutOverrideNextCalled;
        private static int guardDialogueDayId = -1;
        private static bool guardDialogueActive;
        private static int officerDialogueDayId = -1;
        private static bool officerDialogueActive;
        private static int bombActionDayId = -1;
        private static bool bombActionAvailable;
        private static bool gamePaused;
        private static double gamePauseStarted;
        private static Game::play.day.border.Border activeBorder;
        private static bool pokeAttackMode;

        [HarmonyPatch(typeof(Game::play.day.border.Border), "update")]
        [HarmonyPostfix]
        private static void TrackBorder(Game::play.day.border.Border __instance)
        {
            activeBorder = __instance;
            int dayId = __instance?.booth?.day?.id ?? -1;
            if (trackedDayId != dayId)
            {
                if (guardDialogueDayId >= 0 && guardDialogueDayId != dayId)
                {
                    guardDialogueActive = false;
                    guardDialogueDayId = -1;
                }
                if (officerDialogueDayId >= 0 && officerDialogueDayId != dayId)
                {
                    officerDialogueActive = false;
                    officerDialogueDayId = -1;
                }
                if (bombActionDayId >= 0 && bombActionDayId != dayId)
                {
                    bombActionAvailable = false;
                    bombActionDayId = -1;
                }
                trackedDayId = dayId;
                ResetTimeout();
            }

            // Day cutoff: pokes are disabled before the gun-event era.
            if (dayId < 16)
            {
                Sync(false, dayId);
                return;
            }

            if (gamePaused)
            {
                if (running || activeDayId >= 0)
                    Sync(false, dayId);
                return;
            }

            bool attackActive = IsTerroristAttackActive(dayId);
            // The dedicated attack window keeps pokes enabled even though the
            // ordinary border-event actions and dialogue are suspended. An
            // active/finalized inspection choice always wins over that exception.
            bool suspended = InspectionModeManager.IsForcedChoiceActive ||
                ActionSuspension.IsForcedChoiceActive ||
                (!attackActive && ActionSuspension.IsSuspended);
            bool dayActive = IsDayActive(dayId);
            bool dialogueSuspended = !attackActive && IsDialogueActive(dayId);
            bool nextCalled = dayId >= 0 && StartDayActionManager.IsNextTravellerCalled(dayId);
            bool initialActionAvailable =
                StartDayActionManager.IsInitialStartDayActionAvailable(dayId);
            // The initial Start day action is available before completedDayId
            // is set. It is a valid poke window too; requiring dayActive here
            // prevented the very first poke from ever starting.
            bool naturalAvailable = dayId >= 0 && !suspended && !dialogueSuspended &&
                (initialActionAvailable ||
                 (dayActive && (attackActive || ShouldPokeNatural(dayId))));

            if (suspended || !dayActive || naturalAvailable || dialogueSuspended)
            {
                ResetTimeout();
            }
            else
            {
                // A new next-traveller call starts a fresh disabled period.
                // If the call was already present when the backup fired, keep
                // the override instead of repeatedly restarting the timer.
                if (timeoutOverrideDayId == dayId &&
                    nextCalled != timeoutOverrideNextCalled)
                {
                    ResetTimeout();
                }

                if (timeoutOverrideDayId != dayId)
                {
                    if (disabledDayId != dayId)
                    {
                        disabledDayId = dayId;
                        disabledSince = Time.realtimeSinceStartup;
                    }
                    else if (Time.realtimeSinceStartup - disabledSince >= DisabledTimeoutSeconds)
                    {
                        timeoutOverrideDayId = dayId;
                        timeoutOverrideNextCalled = nextCalled;
                        Plugin.Log.LogInfo($"Poke timeout: re-enabling pokes on day {dayId} after {DisabledTimeoutSeconds:0}s without an active force.");
                    }
                }
            }

            bool timeoutAvailable = timeoutOverrideDayId == dayId && dayActive &&
                !suspended && !dialogueSuspended;
            Sync(dayId >= 0 && !suspended && !dialogueSuspended &&
                (naturalAvailable || timeoutAvailable), dayId);
        }

        [HarmonyPatch(typeof(Game::play.GameTransition), "setPause")]
        [HarmonyPostfix]
        private static void TrackGamePause(bool pause)
        {
            SetGamePaused(pause);
        }

        private static void SetGamePaused(bool paused)
        {
            if (gamePaused == paused)
                return;

            gamePaused = paused;
            if (paused)
            {
                gamePauseStarted = Time.realtimeSinceStartup;
                Sync(false, trackedDayId);
                Plugin.Log.LogInfo("Native game pause: pokes suspended.");
                return;
            }

            // Realtime keeps advancing while Esc pauses the game. Move the
            // disabled timer forward by the paused interval so the watchdog
            // does not fire immediately when play resumes.
            if (disabledDayId >= 0 && disabledSince >= 0 && gamePauseStarted > 0)
                disabledSince += Time.realtimeSinceStartup - gamePauseStarted;
            gamePauseStarted = 0;
            Plugin.Log.LogInfo("Native game resume: refreshing poke state.");

            int dayId = trackedDayId;
            if (dayId >= 0 && IsDayActive(dayId) &&
                !InspectionModeManager.IsForcedChoiceActive &&
                !ActionSuspension.IsSuspended && !IsDialogueActive(dayId) &&
                ShouldPoke(dayId))
            {
                Sync(true, dayId);
            }
        }

        private static bool IsDialogueActive(int dayId)
        {
            // Once the bomb's Inspect action is available, Calensk's dialogue
            // must not keep the poke loop suspended for the rest of the bomb.
            return !IsBombActionAvailable(dayId) &&
                (IsGuardDialogueActive(dayId) || IsOfficerDialogueActive(dayId));
        }

        private static bool IsBombActionAvailable(int dayId)
        {
            return bombActionAvailable && bombActionDayId == dayId;
        }

        private static bool IsGuardDialogueActive(int dayId)
        {
            return guardDialogueActive && guardDialogueDayId == dayId;
        }

        private static bool IsOfficerDialogueActive(int dayId)
        {
            return officerDialogueActive && officerDialogueDayId == dayId;
        }

        internal static void SetGuardDialogueActive(int dayId, bool active)
        {
            if (dayId < 0)
                active = false;

            bool wasActive = guardDialogueActive;
            int previousDayId = guardDialogueDayId;
            bool changed = active ? (!wasActive || previousDayId != dayId) : wasActive;
            if (active)
            {
                guardDialogueDayId = dayId;
                guardDialogueActive = true;
            }
            else
            {
                guardDialogueActive = false;
                guardDialogueDayId = -1;
            }

            if (!changed)
                return;

            Plugin.Log.LogInfo($"Guard dialogue poke state: day={dayId}; active={active}.");
            if (active || wasActive)
                SyncAfterDialogueChange(dayId);
        }

        internal static void SetOfficerDialogueActive(int dayId, bool active)
        {
            if (dayId < 0)
                active = false;

            bool wasActive = officerDialogueActive;
            int previousDayId = officerDialogueDayId;
            bool changed = active ? (!wasActive || previousDayId != dayId) : wasActive;
            if (active)
            {
                officerDialogueDayId = dayId;
                officerDialogueActive = true;
            }
            else
            {
                officerDialogueActive = false;
                officerDialogueDayId = -1;
            }

            if (!changed)
                return;

            Plugin.Log.LogInfo($"Officer dialogue poke state: day={dayId}; active={active}.");
            if (active || wasActive)
                SyncAfterDialogueChange(dayId);
        }

        internal static void SetBombActionAvailable(int dayId, bool active)
        {
            if (dayId < 0)
                active = false;

            bool wasActive = bombActionAvailable;
            int previousDayId = bombActionDayId;
            bool changed = active ? (!wasActive || previousDayId != dayId) : wasActive;
            if (active)
            {
                bombActionDayId = dayId;
                bombActionAvailable = true;
            }
            else
            {
                bombActionAvailable = false;
                bombActionDayId = -1;
            }

            if (!changed)
                return;

            ResetTimeout();
            Plugin.Log.LogInfo($"Bomb action poke state: day={dayId}; available={active}.");
            if (active)
            {
                Sync(IsDayActive(dayId) && ShouldPoke(dayId), dayId);
            }
            else if (wasActive)
            {
                Sync(false, previousDayId);
            }
        }

        private static void SyncAfterDialogueChange(int dayId)
        {
            if (IsBombActionAvailable(dayId))
                Sync(IsDayActive(dayId) && ShouldPoke(dayId), dayId);
            else
                Sync(false, dayId);
        }

        private static void ResetTimeout()
        {
            disabledDayId = -1;
            disabledSince = -1;
            timeoutOverrideDayId = -1;
            timeoutOverrideNextCalled = false;
        }

        private static bool IsDayActive(int dayId)
        {
            return dayId >= 0 && StartDayActionManager.IsDayStarted(dayId);
        }

        private static bool IsTerroristAttackActive(int dayId)
        {
            if (dayId < 16 || activeBorder?.day == null || activeBorder.day.id != dayId)
                return false;
            try
            {
                return activeBorder.autoIsAttackUnderway() || activeBorder.waitingForAttack;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Could not read attack poke state: {ex.Message}");
                return false;
            }
        }

        private static void Sync(bool available, int dayId)
        {
            if (!available)
            {
                activeDayId = -1;
                generation++;
                running = false;
                pokeAttackMode = false;
                return;
            }

            bool attackMode = IsTerroristAttackActive(dayId);
            if (running && activeDayId == dayId && pokeAttackMode == attackMode)
                return;

            activeDayId = dayId;
            running = true;
            pokeAttackMode = attackMode;
            int currentGeneration = ++generation;
            EnsureCoroutineHost();
            MainThreadUtil.Instance.StartCoroutine(
                PokeLoop(dayId, currentGeneration));
        }

        internal static void OnNonSilentMessage()
        {
            if (!running || activeDayId < 0)
                return;

            // Cancel the pending poke and start a fresh delay. If this call
            // came from a poke itself, the old loop exits through its
            // generation check while the new loop owns the next timer.
            int dayId = activeDayId;
            generation++;
            running = false;
            if (ShouldPoke(dayId))
                Sync(true, dayId);
        }

        private static IEnumerator PokeLoop(int dayId, int currentGeneration)
        {
            try
            {
                while (running && currentGeneration == generation &&
                    ShouldPoke(dayId))
                {
                    // Only the active border attack uses the reduced pause.
                    // Ordinary player-action windows keep a random 4-6 second
                    // delay, including on days 16+.
                    bool attackActive = IsTerroristAttackActive(dayId);
                    bool fastPoke = attackActive;
                    float delay = fastPoke
                        ? 2f + (float)Random.NextDouble()
                        : 4f + (float)Random.NextDouble() * 2f;
                    yield return new WaitForSecondsRealtime(delay);

                    if (!running || currentGeneration != generation ||
                        !ShouldPoke(dayId) || WebsocketConnection.Instance == null)
                        yield break;

                    string phrase = GetRandomPokePhrase();
                    // Pokes are deliberately non-silent, unlike ordinary
                    // context messages.
                    NeuroContext.Support(phrase, false);
                    Plugin.Log.LogInfo(
                        $"Poke sent on day {dayId}: {phrase}; previous delay={delay:0.00}s; " +
                        $"fastPoke={fastPoke}; attack={attackActive}.");
                }
            }
            finally
            {
                if (currentGeneration == generation)
                    running = false;
            }
        }

        private static bool ShouldPoke(int dayId)
        {
            if (dayId < 16)
                return false;
            if (gamePaused)
                return false;

            // This check must precede the attack exception: a forced choice
            // owns the player even if a border attack is also active.
            if (InspectionModeManager.IsForcedChoiceActive ||
                ActionSuspension.IsForcedChoiceActive)
                return false;

            if (IsTerroristAttackActive(dayId))
                return IsDayActive(dayId);

            if (IsDialogueActive(dayId))
                return false;

            // Rulebook, inspection, day-end, and border-event forces all use
            // ActionSuspension while their forced message owns the player.
            if (ActionSuspension.IsSuspended)
                return false;

            // The backup is restricted to an active day. It keeps the loop
            // alive after the disabled timeout without affecting menu or
            // day-end states.
            if (timeoutOverrideDayId == dayId && IsDayActive(dayId))
                return true;

            return ShouldPokeNatural(dayId);
        }

        private static bool ShouldPokeNatural(int dayId)
        {
            if (dayId < 0 || IsDialogueActive(dayId))
                return false;

            // Bomb interaction is a player-action window even when the
            // ordinary traveller/next-traveller marker is not natural.
            if (IsBombActionAvailable(dayId))
                return true;

            if (StartDayActionManager.IsInitialStartDayActionAvailable(dayId))
                return true;

            // After Start day, the player has a normal action window even
            // before the first traveller's documents arrive. Keep poking until
            // the next-traveller call is fully processed; a new arrival clears
            // that marker and opens the next window. The traveller-ready check
            // remains as a fallback for native/manual day-start transitions.
            return (StartDayActionManager.IsDayStarted(dayId) ||
                    DocumentActionManager.IsTravellerReady(dayId)) &&
                !StartDayActionManager.IsNextTravellerCalled(dayId);
        }

        private static string GetRandomPokePhrase()
        {
            int choice = Random.Next(0, PokePhrases.Length);
            return choice >= 0 && choice < PokePhrases.Length
                ? PokePhrases[choice]
                : PokePhrases[0];
        }

        private static void EnsureCoroutineHost()
        {
            if (MainThreadUtil.Instance == null)
                MainThreadUtil.Setup();
        }
    }
}
