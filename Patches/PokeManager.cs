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

        private static readonly System.Random Random = new System.Random();
        private static int activeDayId = -1;
        private static int generation;
        private static bool running;

        [HarmonyPatch(typeof(Game::play.day.border.Border), "update")]
        [HarmonyPostfix]
        private static void TrackBorder(Game::play.day.border.Border __instance)
        {
            int dayId = __instance?.booth?.day?.id ?? -1;
            bool available = dayId >= 0 && ShouldPoke(dayId);
            Sync(available, dayId);
        }

        private static void Sync(bool available, int dayId)
        {
            if (!available)
            {
                activeDayId = -1;
                generation++;
                running = false;
                return;
            }

            if (running && activeDayId == dayId)
                return;

            activeDayId = dayId;
            running = true;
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
                    // Draw a fresh interval for every poke, including the
                    // first one after Start day becomes available.
                    float delay = 4f + (float)Random.NextDouble() * 2f;
                    yield return new WaitForSecondsRealtime(delay);

                    if (!running || currentGeneration != generation ||
                        !ShouldPoke(dayId) || WebsocketConnection.Instance == null)
                        yield break;

                    string phrase = GetRandomPokePhrase();
                    // Pokes are deliberately non-silent, unlike ordinary
                    // context messages.
                    NeuroContext.Support(phrase, false);
                    Plugin.Log.LogInfo($"Poke sent on day {dayId}: {phrase}; previous delay={delay:0.00}s.");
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
            // Rulebook, inspection, day-end, and border-event forces all use
            // ActionSuspension while their forced message owns the player.
            if (ActionSuspension.IsSuspended)
                return false;

            if (StartDayActionManager.IsInitialStartDayActionAvailable(dayId))
                return true;

            // Once the traveller arrival message has been sent, poke while
            // the traveller is processed and until Call next traveller is
            // used. A new arrival clears that marker for the next window.
            return DocumentActionManager.IsTravellerReady(dayId) &&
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
