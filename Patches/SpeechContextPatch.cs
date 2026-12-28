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
        private static bool speakerIsInvestigator;
        private static bool speakerIsEzicAgent;
        private static int investigatorDayId = -1;
        private static IntPtr investigatorTravelerPointer = IntPtr.Zero;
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
            InvestigatorActionManager.NotifyNewTraveler();
            BusinessCardActionManager.NotifyNewTraveler();
            int dayId = __instance?.day?.id ?? -1;
            bool newDay = speakerDayId != dayId;
            if (newDay)
            {
                investigatorDayId = -1;
                investigatorTravelerPointer = IntPtr.Zero;
            }

            var traveler = __instance?.traveler;
            speakerDayId = dayId;
            speakerTravelerPointer = traveler?.Pointer ?? IntPtr.Zero;
            speakerIsPrisonGuard = dayId >= 0 && IsPrisonGuard(__instance.day, traveler);
            speakerIsOfficer = !speakerIsPrisonGuard && dayId >= 0 &&
                IsOfficer(__instance.day, traveler);
            speakerIsInvestigator = !speakerIsPrisonGuard && !speakerIsOfficer && dayId >= 0 &&
                IsInvestigator(__instance.day, traveler);
            speakerIsEzicAgent = !speakerIsPrisonGuard && !speakerIsOfficer &&
                !speakerIsInvestigator && dayId >= 0 && IsEzicAgent(__instance.day, traveler);
            prisonGuardName = null;
            // Day 13's military person is already known to the player.
            if (speakerIsPrisonGuard &&
                (dayId == 13 || IsCalensk(__instance.day, traveler)))
                prisonGuardName = "Calensk";
            RestoreKnownFriendlyGuardName(__instance.day, traveler);
            PokeManager.SetGuardDialogueActive(dayId, speakerIsPrisonGuard);
            PokeManager.SetOfficerDialogueActive(dayId, speakerIsOfficer || speakerIsInvestigator);
            if (speakerIsPrisonGuard)
                Plugin.Log.LogInfo($"Prison guard arrival: day={dayId}; specId={traveler?.specId}.");
            else if (speakerIsOfficer)
                Plugin.Log.LogInfo($"Officer arrival: day={dayId}; specId={traveler?.specId}.");
            else if (speakerIsInvestigator)
                Plugin.Log.LogInfo($"Investigator arrival: day={dayId}; specId={traveler?.specId}; special={traveler?.special}.");
            else if (speakerIsEzicAgent)
                Plugin.Log.LogInfo($"Ezic agent arrival: day={dayId}; specId={traveler?.specId}; special={traveler?.special}.");
        }

        internal static string GetDepartureSpeakerName(Game::play.day.booth.Booth booth)
        {
            if (booth?.day == null)
                return "Traveller";
            var traveler = booth.engine?.env?.traveler ?? booth.travelerEnt?.traveler;
            if ((speakerDayId == booth.day.id && speakerIsInvestigator) ||
                (traveler != null && IsInvestigator(booth.day, traveler)))
                return "Investigator";
            if (speakerDayId == booth.day.id && speakerIsOfficer)
                return "Officer";
            if (speakerDayId == booth.day.id && speakerIsPrisonGuard)
            {
                if ((booth.day.id == 13 || IsCalensk(booth.day, traveler)) &&
                    string.IsNullOrWhiteSpace(prisonGuardName))
                    return "Calensk";
                return GetPrisonGuardSpeakerName();
            }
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

        internal static bool IsInvestigatorArrival(Game::play.day.booth.Booth booth)
        {
            if (booth?.day == null)
                return false;
            if (speakerDayId == booth.day.id && speakerIsInvestigator)
                return true;
            var traveler = booth.engine?.env?.traveler ?? booth.travelerEnt?.traveler;
            return traveler != null && IsInvestigator(booth.day, traveler);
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
            if (IsCalensk(booth.day, traveler))
                return string.IsNullOrWhiteSpace(prisonGuardName) ? "Calensk" : prisonGuardName;
            if ((speakerDayId == booth.day.id && speakerIsPrisonGuard) ||
                (traveler != null && IsPrisonGuard(booth.day, traveler)))
            {
                RestoreKnownFriendlyGuardName(booth.day, traveler);
                return GetPrisonGuardSpeakerName();
            }
            if ((speakerDayId == booth.day.id && speakerIsInvestigator) ||
                (traveler != null && IsInvestigator(booth.day, traveler)))
                return "Investigator";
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
                speakerIsInvestigator = false;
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
            if (silent)
                return;

            string prefix = fromInspector ? "You said: " : speaker + " says: ";
            NeuroContext.Support(prefix + normalized);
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
                if (newDay)
                {
                    investigatorDayId = -1;
                    investigatorTravelerPointer = IntPtr.Zero;
                }
                speakerDayId = dayId;
                speakerTravelerPointer = travelerPointer;
                speakerIsPrisonGuard = false;
                speakerIsOfficer = false;
                speakerIsInvestigator = false;
                speakerIsEzicAgent = false;
                prisonGuardName = null;
                RestoreKnownFriendlyGuardName(day, traveler);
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
                if ((dayId == 13 || IsCalensk(day, traveler)) &&
                    string.IsNullOrWhiteSpace(prisonGuardName))
                    prisonGuardName = "Calensk";
                RestoreKnownFriendlyGuardName(day, traveler);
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

            if (!speakerIsPrisonGuard && !speakerIsOfficer && IsInvestigator(day, traveler))
            {
                if (!speakerIsInvestigator)
                    Plugin.Log.LogInfo(
                        $"Investigator speech detected: day={dayId}; specId={traveler?.specId}; special={traveler?.special}.");
                speakerIsInvestigator = true;
                PokeManager.SetOfficerDialogueActive(dayId, true);
            }

            if (!speakerIsPrisonGuard && !speakerIsOfficer && !speakerIsInvestigator &&
                IsEzicAgent(day, traveler))
            {
                if (!speakerIsEzicAgent)
                    Plugin.Log.LogInfo(
                        $"Ezic agent speech detected: day={dayId}; specId={traveler?.specId}; special={traveler?.special}.");
                speakerIsEzicAgent = true;
            }

            if (speakerIsInvestigator)
                return "Investigator";
            if (speakerIsOfficer)
                return "Officer";
            if (speakerIsEzicAgent)
                return "Ezic Agent";
            if (!speakerIsPrisonGuard)
                return "Traveller";

            if (!IsCalensk(day, traveler) &&
                TryGetIntroducedGuardName(text, out string introducedName))
            {
                if (!string.Equals(prisonGuardName, introducedName, StringComparison.Ordinal))
                {
                    Plugin.Log.LogInfo(
                        $"Prison guard introduced as {introducedName} on day {dayId}.");
                }
                prisonGuardName = introducedName;
            }

            return GetPrisonGuardSpeakerName();
        }

        private static string GetPrisonGuardSpeakerName()
        {
            return string.IsNullOrWhiteSpace(prisonGuardName)
                ? "Military Person"
                : prisonGuardName + " (guard)";
        }

        private static void RestoreKnownFriendlyGuardName(
            Game::play.day.Day day, Game::play.day.Traveler traveler)
        {
            if (!string.IsNullOrWhiteSpace(prisonGuardName))
                return;

            string specId = traveler?.specId;
            if (string.IsNullOrWhiteSpace(specId))
            {
                try
                {
                    specId = day?.getNextTravelerId();
                }
                catch (Exception)
                {
                }
            }

            // These are separate native friendly-guard appearances, not a
            // single generic guard. The script identifies both appearances as
            // Sergiu; mapping the IDs also works when day 19 is started
            // directly, before this process has heard his introduction.
            if (string.Equals(specId, "FRIENDLY_GUARD0", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(specId, "FRIENDLY_GUARD1", StringComparison.OrdinalIgnoreCase))
                prisonGuardName = "Sergiu";
        }

        private static bool IsCalensk(Game::play.day.Day day,
            Game::play.day.Traveler traveler)
        {
            if (day?.id != 15)
                return false;

            string specId = traveler?.specId;
            if (string.IsNullOrWhiteSpace(specId))
            {
                try
                {
                    specId = day.getNextTravelerId();
                }
                catch (Exception)
                {
                }
            }
            return string.Equals(specId, "PRISON_GUARD_BOMB",
                StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsPrisonGuardSpecId(string id)
        {
            return !string.IsNullOrWhiteSpace(id) &&
                (id.StartsWith("PRISON_GUARD", StringComparison.OrdinalIgnoreCase) ||
                 id.StartsWith("FRIENDLY_GUARD", StringComparison.OrdinalIgnoreCase));
        }

        private static bool IsPrisonGuard(Game::play.day.Day day,
            Game::play.day.Traveler traveler)
        {
            string specId = traveler?.specId;
            if (!string.IsNullOrWhiteSpace(specId))
                return IsPrisonGuardSpecId(specId);

            try
            {
                if (day?.getNextTravelerIsChattyPrisonGuard() == true)
                    return true;

                string nextId = day?.getNextTravelerId();
                return traveler == null && IsPrisonGuardSpecId(nextId);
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
                 id.StartsWith("EZIC_HANDLER", StringComparison.OrdinalIgnoreCase));
        }

        internal static bool IsEzicAgent(Game::play.day.Day day,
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

        private static bool IsInvestigatorId(string id)
        {
            return !string.IsNullOrWhiteSpace(id) &&
                (id.IndexOf("SECRET_POLICE", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 id.IndexOf("INVESTIGATOR", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static bool IsInvestigator(Game::play.day.Day day,
            Game::play.day.Traveler traveler)
        {
            if (IsInvestigatorId(traveler?.specId) || IsInvestigatorId(traveler?.special))
            {
                investigatorDayId = day?.id ?? -1;
                investigatorTravelerPointer = traveler?.Pointer ?? IntPtr.Zero;
                return true;
            }

            try
            {
                string nextId = day?.getNextTravelerId();
                if (traveler == null && IsInvestigatorId(nextId))
                {
                    investigatorDayId = day?.id ?? -1;
                    return true;
                }

                // Some saves expose the secret-police flag without a spec ID.
                // Remember the first native traveller so a later ordinary
                // traveller on the same day is not mislabeled.
                if (traveler != null && day?.getFirstTravelerIsSecretPolice() == true &&
                    (investigatorDayId < 0 || investigatorDayId == day.id) &&
                    (investigatorTravelerPointer == IntPtr.Zero ||
                     investigatorTravelerPointer == traveler.Pointer))
                {
                    investigatorDayId = day.id;
                    investigatorTravelerPointer = traveler.Pointer;
                    return true;
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Could not inspect native investigator state: {ex.Message}");
            }
            return false;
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
            text = (text ?? string.Empty).TrimStart();
            if (text.StartsWith("@", StringComparison.Ordinal))
                text = text.Substring(1).TrimStart();
            if (text.Length == 0)
                return false;

            const string marker = "my name is";
            int markerIndex = text.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            int start = -1;
            bool simpleIntroduction = false;

            if (markerIndex >= 0 &&
                text.IndexOf("guard", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                start = markerIndex + marker.Length;
            }
            else
            {
                // Friendly guards introduce themselves with "I am <name>."
                // instead of the prison guard's "My name is <name>" line.
                const string introduction = "I am ";
                if (!text.StartsWith(introduction, StringComparison.OrdinalIgnoreCase))
                    return false;
                start = introduction.Length;
                simpleIntroduction = true;
            }

            while (start < text.Length && char.IsWhiteSpace(text[start]))
                start++;

            int end = start;
            while (end < text.Length)
            {
                if (simpleIntroduction)
                {
                    if (text[end] == '.')
                        break;
                }
                else if (text[end] == '.' || text[end] == '!' ||
                         text[end] == '?' || text[end] == '\r' || text[end] == '\n')
                    break;
                end++;
            }
            if (end >= text.Length)
                return false;

            name = text.Substring(start, end - start).Trim();
            if (simpleIntroduction &&
                (string.Equals(name, "guard", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(name, "a guard", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(name, "guard here", StringComparison.OrdinalIgnoreCase)))
                return false;
            return name.Length > 0 && name.Length <= 80;
        }
    }
}
