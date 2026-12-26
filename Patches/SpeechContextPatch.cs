extern alias Game;

using System;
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
        private static int speakerDayId = -1;
        private static IntPtr speakerTravelerPointer = IntPtr.Zero;
        private static bool speakerIsPrisonGuard;
        private static bool speakerIsOfficer;
        private static bool speakerIsEzicAgent;
        private static string prisonGuardName;

        [HarmonyPatch(typeof(Game::play.day.BoothEngine), "speak")]
        [HarmonyPostfix]
        private static void TrackEngineSpeak(Game::play.day.BoothEngine __instance,
            string __0, bool __1)
        {
            Send(__instance, null, __0, __1);
        }

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "engine_onSpeak")]
        [HarmonyPostfix]
        private static void TrackBoothSpeak(Game::play.day.booth.Booth __instance,
            string __0, bool __1)
        {
            Send(null, __instance, __0, __1);
        }

        [HarmonyPatch(typeof(Game::play.day.BoothEnv), "makeNewTraveler")]
        [HarmonyPostfix]
        private static void ResetForNewTraveler(Game::play.day.BoothEnv __instance)
        {
            int dayId = __instance?.day?.id ?? -1;
            var traveler = __instance?.traveler;
            speakerDayId = dayId;
            speakerTravelerPointer = traveler?.Pointer ?? IntPtr.Zero;
            speakerIsPrisonGuard = dayId >= 0 && IsPrisonGuard(__instance.day, traveler);
            speakerIsOfficer = !speakerIsPrisonGuard && dayId >= 0 &&
                IsOfficer(__instance.day, traveler);
            speakerIsEzicAgent = !speakerIsPrisonGuard && !speakerIsOfficer && dayId >= 0 &&
                IsEzicAgent(__instance.day, traveler);
            prisonGuardName = null;
            PokeManager.SetGuardDialogueActive(dayId, speakerIsPrisonGuard);
            PokeManager.SetOfficerDialogueActive(dayId, speakerIsOfficer);
            if (speakerIsPrisonGuard)
                Plugin.Log.LogInfo($"Prison guard arrival: day={dayId}; specId={traveler?.specId}.");
            else if (speakerIsOfficer)
                Plugin.Log.LogInfo($"Officer arrival: day={dayId}; specId={traveler?.specId}.");
            else if (speakerIsEzicAgent)
                Plugin.Log.LogInfo($"Ezic agent arrival: day={dayId}; specId={traveler?.specId}; special={traveler?.special}.");
        }

        internal static string GetDepartureSpeakerName(Game::play.day.booth.Booth booth)
        {
            if (booth?.day == null)
                return "Traveller";
            if (speakerDayId == booth.day.id && speakerIsOfficer)
                return "Officer";
            if (speakerDayId == booth.day.id && speakerIsPrisonGuard)
                return string.IsNullOrWhiteSpace(prisonGuardName)
                    ? "Military Person"
                    : prisonGuardName;
            var traveler = booth.engine?.env?.traveler ?? booth.travelerEnt?.traveler;
            if ((speakerDayId == booth.day.id && speakerIsEzicAgent) ||
                (traveler != null && IsEzicAgent(booth.day, traveler)))
                return "Ezic Agent";
            return "Traveller";
        }

        internal static bool IsPrisonGuardArrival(Game::play.day.booth.Booth booth)
        {
            return booth?.day != null && speakerDayId == booth.day.id &&
                speakerIsPrisonGuard;
        }

        internal static bool IsOfficerArrival(Game::play.day.booth.Booth booth)
        {
            return booth?.day != null && speakerDayId == booth.day.id &&
                speakerIsOfficer;
        }

        internal static bool IsEzicAgentArrival(Game::play.day.booth.Booth booth)
        {
            if (booth?.day == null)
                return false;
            if (speakerDayId == booth.day.id && speakerIsEzicAgent)
                return true;
            var traveler = booth.engine?.env?.traveler ?? booth.travelerEnt?.traveler;
            return traveler != null && IsEzicAgent(booth.day, traveler);
        }

        internal static string GetArrivalSpeakerName(Game::play.day.booth.Booth booth)
        {
            if (booth?.day == null)
                return "Traveller";

            var traveler = booth.engine?.env?.traveler ?? booth.travelerEnt?.traveler;
            if ((speakerDayId == booth.day.id && speakerIsOfficer) ||
                (traveler != null && IsOfficer(booth.day, traveler)))
                return "Officer";
            if ((speakerDayId == booth.day.id && speakerIsEzicAgent) ||
                (traveler != null && IsEzicAgent(booth.day, traveler)))
                return "Ezic Agent";
            return "Traveller";
        }

        internal static void NotifyTravelerLeft(Game::play.day.booth.Booth booth)
        {
            if (booth?.day != null)
            {
                PokeManager.SetGuardDialogueActive(booth.day.id, false);
                PokeManager.SetOfficerDialogueActive(booth.day.id, false);
            }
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

        private static void Send(Game::play.day.BoothEngine engine,
            Game::play.day.booth.Booth booth, string text, bool fromInspector)
        {
            string normalized = text ?? string.Empty;
            string speaker = fromInspector ? null : ResolveSpeaker(engine, booth, normalized);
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
                NeuroContext.Support(speaker + " remains silent...");
                return;
            }

            string phrase = silent ? "Silent" : normalized;
            string prefix = fromInspector ? "You said: " : speaker + " says: ";
            NeuroContext.Support(prefix + phrase);
        }

        private static string ResolveSpeaker(Game::play.day.BoothEngine engine,
            Game::play.day.booth.Booth booth, string text)
        {
            var day = booth?.day ?? engine?.day;
            var traveler = engine?.env?.traveler;
            if (traveler == null && booth != null)
                traveler = booth.engine?.env?.traveler ?? booth.travelerEnt?.traveler;

            int dayId = day?.id ?? -1;
            IntPtr travelerPointer = traveler?.Pointer ?? IntPtr.Zero;
            bool newDay = dayId != speakerDayId;
            bool newTraveler = travelerPointer != IntPtr.Zero &&
                (speakerTravelerPointer == IntPtr.Zero ||
                 speakerTravelerPointer != travelerPointer);
            if (newDay || newTraveler || speakerDayId < 0)
            {
                speakerDayId = dayId;
                speakerTravelerPointer = travelerPointer;
                speakerIsPrisonGuard = false;
                speakerIsOfficer = false;
                speakerIsEzicAgent = false;
                prisonGuardName = null;
                PokeManager.SetGuardDialogueActive(dayId, false);
                PokeManager.SetOfficerDialogueActive(dayId, false);
            }
            else if (travelerPointer != IntPtr.Zero)
            {
                speakerTravelerPointer = travelerPointer;
            }

            if (IsPrisonGuard(day, traveler))
            {
                if (!speakerIsPrisonGuard)
                {
                    Plugin.Log.LogInfo(
                        $"Prison guard speech detected: day={dayId}; specId={traveler?.specId}.");
                }
                speakerIsPrisonGuard = true;
                PokeManager.SetGuardDialogueActive(dayId, true);
            }

            if (!speakerIsPrisonGuard && IsOfficer(day, traveler))
            {
                if (!speakerIsOfficer)
                    Plugin.Log.LogInfo(
                        $"Officer speech detected: day={dayId}; specId={traveler?.specId}.");
                speakerIsOfficer = true;
                PokeManager.SetOfficerDialogueActive(dayId, true);
            }

            if (!speakerIsPrisonGuard && !speakerIsOfficer && IsEzicAgent(day, traveler))
            {
                if (!speakerIsEzicAgent)
                    Plugin.Log.LogInfo(
                        $"Ezic agent speech detected: day={dayId}; specId={traveler?.specId}; special={traveler?.special}.");
                speakerIsEzicAgent = true;
            }

            if (speakerIsOfficer)
                return "Officer";
            if (speakerIsEzicAgent)
                return "Ezic Agent";
            if (!speakerIsPrisonGuard)
                return "Traveller";

            if (TryGetIntroducedGuardName(text, out string introducedName))
            {
                if (!string.Equals(prisonGuardName, introducedName, StringComparison.Ordinal))
                {
                    Plugin.Log.LogInfo(
                        $"Prison guard introduced as {introducedName} on day {dayId}.");
                }
                prisonGuardName = introducedName;
            }

            return string.IsNullOrWhiteSpace(prisonGuardName)
                ? "Military Person"
                : prisonGuardName + " (guard)";
        }

        private static bool IsPrisonGuard(Game::play.day.Day day,
            Game::play.day.Traveler traveler)
        {
            string specId = traveler?.specId;
            if (!string.IsNullOrWhiteSpace(specId))
                return specId.StartsWith("PRISON_GUARD", StringComparison.OrdinalIgnoreCase);

            try
            {
                if (day?.getNextTravelerIsChattyPrisonGuard() == true)
                    return true;

                string nextId = day?.getNextTravelerId();
                return traveler == null && nextId != null &&
                    nextId.StartsWith("PRISON_GUARD", StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Could not inspect native prison-guard state: {ex.Message}");
                return false;
            }
        }

        private static bool IsEzicAgentId(string id)
        {
            return !string.IsNullOrWhiteSpace(id) &&
                (id.StartsWith("EZIC_AGENT", StringComparison.OrdinalIgnoreCase) ||
                 id.StartsWith("EZIC_HANDLER_PRE", StringComparison.OrdinalIgnoreCase));
        }

        private static bool IsEzicAgent(Game::play.day.Day day,
            Game::play.day.Traveler traveler)
        {
            if (IsEzicAgentId(traveler?.specId) || IsEzicAgentId(traveler?.special))
                return true;

            try
            {
                string nextId = day?.getNextTravelerId();
                return traveler == null && IsEzicAgentId(nextId);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Could not inspect native Ezic-agent state: {ex.Message}");
                return false;
            }
        }

        private static bool IsOfficer(Game::play.day.Day day,
            Game::play.day.Traveler traveler)
        {
            string specId = traveler?.specId;
            if (!string.IsNullOrWhiteSpace(specId))
                return specId.StartsWith("BOSS", StringComparison.OrdinalIgnoreCase);

            try
            {
                string nextId = day?.getNextTravelerId();
                return traveler == null && nextId != null &&
                    nextId.StartsWith("BOSS", StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Could not inspect native officer state: {ex.Message}");
                return false;
            }
        }

        private static bool TryGetIntroducedGuardName(string text, out string name)
        {
            name = null;
            if (string.IsNullOrWhiteSpace(text) ||
                text.IndexOf("guard", StringComparison.OrdinalIgnoreCase) < 0)
                return false;

            const string marker = "my name is";
            int markerIndex = text.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (markerIndex < 0)
                return false;

            int start = markerIndex + marker.Length;
            while (start < text.Length && char.IsWhiteSpace(text[start]))
                start++;

            int end = start;
            while (end < text.Length && text[end] != '.' && text[end] != '!' &&
                   text[end] != '?' && text[end] != '\r' && text[end] != '\n')
                end++;

            name = text.Substring(start, end - start).Trim();
            return name.Length > 0 && name.Length <= 80;
        }
    }
}
