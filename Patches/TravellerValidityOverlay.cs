extern alias Game;

using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace PapersPleaseIntegration.Patches
{
    // Uses the existing digits-only traveller counter. Invalid travellers are
    // shown 50 higher (01 -> 51); valid travellers keep the native value.
    internal sealed class TravellerValidityOverlay : MonoBehaviour
    {
        private const int InvalidOffset = 50;

        private static Game::play.day.booth.Booth currentBooth;
        private static string lastApplyError;
        private static string lastLoggedText;
        private static IntPtr lastInvalidPointer;
        private static string lastInvalidText;

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "update")]
        [HarmonyPostfix]
        private static void TrackBooth(Game::play.day.booth.Booth __instance)
        {
            currentBooth = __instance;
            ApplyConsoleStatus(__instance?.consoleEnt);
        }

        // ConsoleEnt.set_travelerCount writes travelerCountTextField itself.
        // Run after that native write so the game cannot overwrite our value.
        private static void TrackConsoleCount(Game::play.day.booth.ConsoleEnt __instance)
        {
            ApplyConsoleStatus(__instance);
        }

        private void Update()
        {
            // Validity can change without the traveller count changing.
            ApplyConsoleStatus(currentBooth?.consoleEnt);
        }

        internal static void PatchConsoleCounter(Harmony harmony)
        {
            // IL2CPP exposes both the Haxe method and its property accessor
            // with the same name/signature. Select the patchable Haxe method.
            var methods = typeof(Game::play.day.booth.ConsoleEnt).GetMethods(
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            foreach (var method in methods)
            {
                if (method.Name != "set_travelerCount" || method.IsSpecialName)
                    continue;
                var parameters = method.GetParameters();
                if (parameters.Length != 1 || parameters[0].ParameterType != typeof(int))
                    continue;

                harmony.Patch(method, postfix: new HarmonyMethod(
                    typeof(TravellerValidityOverlay), nameof(TrackConsoleCount)));
            }
        }

        private static void ApplyConsoleStatus(Game::play.day.booth.ConsoleEnt console)
        {
            try
            {
                var textField = console?.travelerCountTextField;
                if (textField == null || textField.text == null)
                    return;

                int nativeCount = console.travelerCount;
                string current = textField.text;
                bool clean = false;
                bool invalid = Plugin.debug_show_traveller_valid &&
                    TryGetValidity(out clean) && !clean;
                string desired = current;
                if (invalid)
                {
                    desired = (nativeCount + InvalidOffset).ToString("00");
                }
                else if (lastInvalidPointer == textField.Pointer && current == lastInvalidText)
                {
                    // Restore only a value that this patch previously changed.
                    // A valid traveller's native text is otherwise left alone.
                    desired = nativeCount.ToString("00");
                }

                if (current != desired)
                {
                    // The simple set_text call can bind to IL2CPP's duplicate
                    // void property accessor. Invalidate and rebuild the native
                    // tiles explicitly so the new digits are rendered.
                    textField.set_text(desired);
                    textField.generation = textField.generation + 1;
                    textField.buildTiles();
                }

                if (invalid)
                {
                    lastInvalidPointer = textField.Pointer;
                    lastInvalidText = desired;
                    if (desired != lastLoggedText)
                    {
                        lastLoggedText = desired;
                        Plugin.Log?.LogInfo($"Traveller counter debug: {desired}");
                    }
                }
                else
                {
                    lastInvalidPointer = IntPtr.Zero;
                    lastInvalidText = null;
                    lastLoggedText = null;
                }
                lastApplyError = null;
            }
            catch (Exception ex)
            {
                // Native booth objects can be destroyed during day transitions.
                // Diagnostics must never interfere with gameplay or spam logs.
                if (lastApplyError != ex.Message)
                {
                    lastApplyError = ex.Message;
                    Plugin.Log?.LogWarning($"Traveller validity counter: {ex}");
                }
            }
        }

        private static bool TryGetValidity(out bool clean)
        {
            clean = false;
            var booth = currentBooth;
            var env = booth?.engine?.env ?? booth?.get_boothEnv();
            var traveler = env?.traveler ?? booth?.travelerEnt?.traveler;
            if (env == null || traveler == null)
                return false;

            bool hasInvalidFacts = false;
            var paths = env.invalidFactPaths;
            if (paths != null)
            {
                for (int i = 0; i < paths.length && i < 100; i++)
                {
                    string path = paths.__get(i)?.ToString();
                    if (!string.IsNullOrWhiteSpace(path))
                    {
                        hasInvalidFacts = true;
                        break;
                    }
                }
            }

            bool nativeDeny = traveler.forceDeny || traveler.criminalIndex >= 0;
            clean = !hasInvalidFacts && !nativeDeny;
            return true;
        }
    }
}
