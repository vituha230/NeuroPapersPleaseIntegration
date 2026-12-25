extern alias Game;

using HarmonyLib;
using UnityEngine;

namespace PapersPleaseIntegration.Patches
{
    internal static class SpeechContextPatch
    {
        private static int lastFrame = -1;
        private static string lastText;
        private static bool lastFromInspector;
        private static Game::play.day.border.Border megaphoneBorder;

        [HarmonyPatch(typeof(Game::play.day.BoothEngine), "speak")]
        [HarmonyPostfix]
        private static void TrackEngineSpeak(string __0, bool __1)
        {
            Send(__0, __1);
        }

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "engine_onSpeak")]
        [HarmonyPostfix]
        private static void TrackBoothSpeak(string __0, bool __1)
        {
            Send(__0, __1);
        }

        [HarmonyPatch(typeof(Game::play.day.border.Border), "outerBoothButton_onClick")]
        [HarmonyPrefix]
        private static void TrackMegaphoneClick(Game::play.day.border.Border __instance)
        {
            megaphoneBorder = __instance;
        }

        [HarmonyPatch(typeof(Game::play.ui.SpeechBubble), "showText")]
        [HarmonyPostfix]
        private static void TrackMegaphoneSpeech(Game::play.ui.SpeechBubble __instance,
            string __0)
        {
            if (megaphoneBorder?.callNextSpeechBubble == null ||
                megaphoneBorder.callNextSpeechBubble.Pointer != __instance.Pointer ||
                string.IsNullOrWhiteSpace(__0))
                return;

            NeuroContext.Support("You said: [Megaphone] " + __0);
        }

        private static void Send(string text, bool fromInspector)
        {
            string normalized = text ?? string.Empty;
            int frame = Time.frameCount;

            // BoothEngine.speak and Booth.engine_onSpeak can both be reached
            // for one native line. Send that line only once.
            if (frame == lastFrame && normalized == lastText &&
                fromInspector == lastFromInspector)
                return;

            lastFrame = frame;
            lastText = normalized;
            lastFromInspector = fromInspector;

            bool silent = string.IsNullOrWhiteSpace(normalized) ||
                normalized.Trim() == "...";
            if (silent && !fromInspector)
            {
                NeuroContext.Support("Traveller remains silent...");
                return;
            }

            string phrase = silent ? "Silent" : normalized;
            string prefix = fromInspector ? "You said: " : "Traveller says: ";
            NeuroContext.Support(prefix + phrase);
        }
    }
}
