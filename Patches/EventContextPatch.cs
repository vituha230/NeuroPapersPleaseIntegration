extern alias Game;

using System;
using System.Collections.Generic;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes;

namespace PapersPleaseIntegration.Patches
{
    // Native border attacks temporarily take over the checkpoint. Keep the
    // normal mod actions unregistered while that native sequence is active;
    // the next day explicitly releases the event suspension.
    internal static class EventContextPatch
    {
        private static int currentDayId = -1;
        private static bool eventActive;
        private static int stateLoggedDay = -1;
        private static readonly HashSet<string> sentEvents = new();
        private static readonly List<KeyValuePair<string, string>> pendingBorderEvents = new();
        private static Game::play.day.AttackResult pendingAttackResult;
        private static int pendingAttackResultDayId = -1;
        private static int pendingAttackResultDelay;
        private static int reportedAttackResultDayId = -1;
        private static bool attackUnderwayObserved;
        private static Game::play.day.border.Border activeBorder;
        private static Game::play.day.border.Person activeSpeechPerson;
        private static string activeSpeechTextId;

        private const string NoDocumentsHintText =
            "This entrant has no documents. You need to open rules book, go to basic rules page, enter inspection mode and connect [entrant must have passport]  with booth counter";
        private const string AttackStartedText = "A terrorist attack is underway!";

        internal static bool IsEventActive => eventActive;

        [HarmonyPatch(typeof(Game::play.day.border.Border), "update")]
        [HarmonyPostfix]
        private static void TrackBorder(Game::play.day.border.Border __instance)
        {
            if (__instance?.day == null)
                return;

            activeBorder = __instance;
            ResetIfNewDay(__instance.day.id);

            bool attackDay = IsAttackEvent(__instance.day);
            bool nativeAttackUnderway = false;
            bool underway = false;
            try
            {
                nativeAttackUnderway = __instance.autoIsAttackUnderway();
                underway = nativeAttackUnderway || __instance.waitingForAttack;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Border attack state check failed: {ex.Message}");
            }
            bool borderBusy = IsBorderBusy(__instance.booth);
            if (attackDay && nativeAttackUnderway)
                attackUnderwayObserved = true;

            if (stateLoggedDay != __instance.day.id)
            {
                stateLoggedDay = __instance.day.id;
                Plugin.Log.LogInfo(
                    $"Border event state: day={__instance.day.id}; attack={__instance.day.attack?.GetType().Name}; " +
                    $"waiting={__instance.waitingForAttack}; underway={underway}; " +
                    $"borderBusy={borderBusy}; hadBomber={__instance.day.hadBomber}; " +
                    $"observationOnly={__instance.booth?.busyWithBorderObservationOnly}.");
            }

            if (attackDay && underway && borderBusy)
            {
                BeginEvent(__instance.day.id, "border-start", null);
                FlushPendingBorderEvents(__instance.day.id);
            }
            FlushPendingAttackResult(__instance.day, nativeAttackUnderway);
        }

        [HarmonyPatch(typeof(Game::play.day.border.Border), "prepareForAttack")]
        [HarmonyPostfix]
        private static void TrackPrepareForAttack(Game::play.day.border.Border __instance)
        {
            if (__instance?.day == null || !IsAttackEvent(__instance.day))
                return;

            Plugin.Log.LogInfo(
                $"Native attack preparation: day={__instance.day.id}; " +
                $"observationOnly={__instance.booth?.busyWithBorderObservationOnly}.");
        }

        [HarmonyPatch(typeof(Game::play.day.border.Border), "panic")]
        [HarmonyPrefix]
        private static void TrackPanic(Game::play.day.border.Border __instance)
        {
            if (__instance?.day == null || !IsAttackEvent(__instance.day))
                return;

            Plugin.Log.LogInfo(
                $"Native attack panic callback: day={__instance.day.id}; havePanicked={__instance.havePanicked}.");
            // Panic is the native border sequence taking over the checkpoint.
            // Suspend before the native callback can disable player input.
            BeginEvent(__instance.day.id, "border-panic", null, AttackStartedText);
            FlushPendingBorderEvents(__instance.day.id);
        }

        [HarmonyPatch(typeof(Game::play.day.border.Border), "playAlarmSound")]
        [HarmonyPrefix]
        private static void TrackAlarmSound(Game::play.day.border.Border __instance)
        {
            if (__instance?.day == null || !IsAttackEvent(__instance.day))
                return;

            Plugin.Log.LogInfo(
                $"Native attack alarm callback: day={__instance.day.id}; havePanicked={__instance.havePanicked}.");
            // The alarm is an earlier audio/visual signal than the later busy
            // polling check. BeginEvent is idempotent if panic already fired.
            BeginEvent(__instance.day.id, "border-alarm", null, AttackStartedText);
            FlushPendingBorderEvents(__instance.day.id);
        }

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "goBusyWithBorder")]
        [HarmonyPostfix]
        private static void TrackBusyWithBorder(Game::play.day.booth.Booth __instance)
        {
            if (__instance?.day == null || !IsAttackEvent(__instance.day))
                return;

            // The native parameter is Il2CppSystem.Object, not bool. Omitting
            // it avoids an InvalidProgramException in the IL2CPP trampoline.
            bool busy = IsBorderBusy(__instance);
            Plugin.Log.LogInfo(
                $"Native border busy callback: busy={busy}; " +
                $"observationOnly={__instance.busyWithBorderObservationOnly}.");
            if (!busy)
                return;

            BeginEvent(__instance.day.id, "border-controls", null);
            FlushPendingBorderEvents(__instance.day.id);
        }

        [HarmonyPatch(typeof(Game::play.day.border.Border), "sendRunner")]
        [HarmonyPostfix]
        private static void TrackRunner(Game::play.day.border.Border __instance)
        {
            RequestBorderEvent(__instance, "runner",
                "A runner is crossing the border.");
        }

        [HarmonyPatch(typeof(Game::play.day.border.Border), "sendRunnerShot")]
        [HarmonyPostfix]
        private static void TrackRunnerShot(Game::play.day.border.Border __instance)
        {
            RequestBorderEvent(__instance, "runner-shot",
                "An armed runner is crossing the border.");
        }

        [HarmonyPatch(typeof(Game::play.day.border.Border), "sendBikeAttack")]
        [HarmonyPostfix]
        private static void TrackBikeAttack(Game::play.day.border.Border __instance)
        {
            RequestBorderEvent(__instance, "bike",
                "A bike attack is underway.");
        }

        [HarmonyPatch(typeof(Game::play.day.border.Border), "sendBikeAttackShot")]
        [HarmonyPostfix]
        private static void TrackBikeAttackShot(Game::play.day.border.Border __instance)
        {
            RequestBorderEvent(__instance, "bike-shot",
                "An armed bike attack is underway.");
        }

        [HarmonyPatch(typeof(Game::play.day.border.Border), "sendBikeRunner")]
        [HarmonyPostfix]
        private static void TrackBikeRunner(Game::play.day.border.Border __instance)
        {
            RequestBorderEvent(__instance, "bike-runner",
                "Coordinated bike and runner attacks are underway.");
        }

        [HarmonyPatch(typeof(Game::play.day.border.Border), "sendTruck")]
        [HarmonyPostfix]
        private static void TrackTruck(Game::play.day.border.Border __instance)
        {
            RequestBorderEvent(__instance, "truck",
                "A truck attack is underway.");
        }

        [HarmonyPatch(typeof(Game::play.day.border.Border), "throwGrenade")]
        [HarmonyPostfix]
        private static void TrackGrenade(Game::play.day.border.Border __instance)
        {
            RequestBorderEvent(__instance, "grenade",
                "A grenade is being thrown into the checkpoint.");
        }

        [HarmonyPatch(typeof(Game::play.day.border.Border), "grenade_onHit")]
        [HarmonyPostfix]
        private static void TrackGrenadeHit(Game::play.day.border.Border __instance)
        {
            RequestBorderEvent(__instance, "grenade-hit",
                "The grenade hits the border.");
        }

        [HarmonyPatch(typeof(Game::play.day.border.Border), "showPersonSpeech")]
        [HarmonyPrefix]
        private static void TrackPersonSpeech(Game::play.day.border.Border __instance,
            Game::play.day.border.Person __0, string __1)
        {
            if (__instance?.day == null || string.IsNullOrWhiteSpace(__1))
                return;

            activeBorder = __instance;
            activeSpeechPerson = __0;
            activeSpeechTextId = __1;
            string resolvedText = ResolveSpeechText(__instance, __1);
            Plugin.Log.LogInfo(
                $"Native border person speech: day={__instance.day.id}; person={__0?.id}; " +
                $"prefix={__0?.prefix}; text={__1}; resolved={resolvedText}; " +
                $"hadBomber={__instance.day.hadBomber}; bossLeaving={__instance.bossLeavingPerson?.id}; " +
                $"isBossLeaving={__instance.bossLeavingPerson != null && __0 != null && __instance.bossLeavingPerson.Pointer == __0.Pointer}.");

            ReportBorderSpeech(__instance, __0, __1, resolvedText, false);
        }

        [HarmonyPatch(typeof(Game::play.day.border.Border), "showPersonSpeech")]
        [HarmonyPostfix]
        private static void ClearPersonSpeech()
        {
            // A bubble callback inside the native call can use this speaker.
            // Do not let it leak into a later, unrelated speech bubble.
            activeSpeechPerson = null;
            activeSpeechTextId = null;
        }

        [HarmonyPatch(typeof(Game::play.ui.SpeechBubble), "showText")]
        [HarmonyPostfix]
        private static void TrackBomberSpeechBubble(Game::play.ui.SpeechBubble __instance,
            string __0)
        {
            var border = activeBorder;
            if (border?.day == null || __instance == null ||
                border.bomberSpeechBubble == null ||
                border.bomberSpeechBubble.Pointer != __instance.Pointer ||
                string.IsNullOrWhiteSpace(__0))
                return;

            ReportBorderSpeech(border, activeSpeechPerson, activeSpeechTextId,
                ResolveSpeechText(border, __0), true);
        }

        [HarmonyPatch(typeof(Game::play.day.border.Border), "spawnExplosion")]
        [HarmonyPostfix]
        private static void TrackBorderExplosion(Game::play.day.border.Border __instance)
        {
            if (__instance?.day == null)
                return;

            string text = __instance.day.hadBomber
                ? "The bomber explodes near the soldiers."
                : "An explosion hits the border near the soldiers.";
            BeginEvent(__instance.day.id, "border-explosion", text, AttackStartedText);
        }

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "timeBombExplode")]
        [HarmonyPostfix]
        private static void TrackTimeBombExplosion(Game::play.day.booth.Booth __instance)
        {
            BeginEvent(__instance?.day?.id ?? -1, "time-bomb-explosion",
                "A time bomb explodes in the booth.",
                "A security event is underway. Normal checkpoint actions are unavailable.");
        }

        [HarmonyPatch(typeof(Game::play.day.Day), "setAttackResultWithPriority")]
        [HarmonyPostfix]
        private static void TrackAttackResult(Game::play.day.Day __instance,
            Game::play.day.AttackResult __0)
        {
            if (__instance == null)
                return;

            // The setter can be called for a default/initial result as well as
            // for the final outcome. Read the stored result after the native
            // method so a lower-priority callback cannot replace a better one.
            var nativeResult = __instance.attackResult ?? __0;
            string text = AttackResultText(nativeResult);
            Plugin.Log.LogInfo(
                $"Native attack result for day {__instance.id}: callback={AttackResultTag(__0)}; " +
                $"stored={AttackResultTag(nativeResult)}; eventActive={eventActive}.");

            if (!eventActive || currentDayId != __instance.id ||
                reportedAttackResultDayId == __instance.id)
                return;

            if (text == null)
            {
                if (pendingAttackResultDayId == __instance.id)
                    ClearPendingAttackResult();
                return;
            }

            // Do not send the first result immediately. Later native callbacks
            // (including SOLVED) replace this value until the attack ends.
            pendingAttackResult = nativeResult;
            pendingAttackResultDayId = __instance.id;
            pendingAttackResultDelay = 30;
        }

        private static void FlushPendingAttackResult(Game::play.day.Day day,
            bool nativeAttackUnderway)
        {
            if (day == null || !eventActive || currentDayId != day.id ||
                pendingAttackResult == null || pendingAttackResultDayId != day.id ||
                !attackUnderwayObserved)
                return;

            if (reportedAttackResultDayId == day.id)
            {
                ClearPendingAttackResult();
                return;
            }
            if (nativeAttackUnderway)
                return;
            if (pendingAttackResultDelay > 0)
            {
                pendingAttackResultDelay--;
                return;
            }

            var result = day.attackResult ?? pendingAttackResult;
            string text = AttackResultText(result);
            ClearPendingAttackResult();
            if (text == null)
                return;

            reportedAttackResultDayId = day.id;
            ReportEvent(day.id, "attack-result-" + day.id, text);
        }

        private static void ClearPendingAttackResult()
        {
            pendingAttackResult = null;
            pendingAttackResultDayId = -1;
            pendingAttackResultDelay = 0;
        }

        private static string AttackResultTag(Game::play.day.AttackResult result)
        {
            try
            {
                return result?.getTag() ?? "null";
            }
            catch (Exception ex)
            {
                return "error:" + ex.Message;
            }
        }

        [HarmonyPatch(typeof(Game::play.day.BoothEngine), "handleTimeBombUnscrew")]
        [HarmonyPostfix]
        private static void TrackTimeBombUnscrew(Game::play.day.BoothEngine __instance,
            int __0, bool __result)
        {
            int dayId = __instance?.day?.id ?? -1;
            Plugin.Log.LogInfo($"Native time-bomb unscrew result: index={__0}; result={__result}; day={dayId}.");
            if (__result)
            {
                ReportEvent(dayId, "time-bomb-opened",
                    "You open the front lid on the bomb and reveal several wires...");
            }
            else
            {
                ReportEvent(dayId, "time-bomb-screw-" + __0,
                    "Unscrew " + TimeBombActionManager.Ordinal(__0) + " screw");
            }
        }

        [HarmonyPatch(typeof(Game::play.day.BoothEngine), "handleTimeBombCutWire")]
        [HarmonyPostfix]
        private static void TrackTimeBombCutWire(Game::play.day.BoothEngine __instance,
            int __0, Game::play.day.TimeBombWireResult __result)
        {
            int dayId = __instance?.day?.id ?? -1;
            Plugin.Log.LogInfo($"Native time-bomb wire result: index={__0}; result={__result}; day={dayId}.");
            ReportEvent(dayId, "time-bomb-wire-" + __0,
                "Cut " + TimeBombActionManager.Ordinal(__0) + " wire");
            if (IsWireResult(__result, Game::play.day.TimeBombWireResult.DISARM))
                ReportEvent(dayId, "time-bomb-disarmed",
                    "The time bomb wire was cut and the bomb was disarmed.");
            else if (IsWireResult(__result, Game::play.day.TimeBombWireResult.EXPLODE))
                ReportEvent(dayId, "time-bomb-wire-explode",
                    "Cutting the time bomb wire causes an explosion.");
        }

        [HarmonyPatch(typeof(Game::play.day.BoothEngine), "handlePaperCustomLinkClicked")]
        [HarmonyPrefix]
        private static void TrackCustomLink(Game::play.day.BoothEngine __instance,
            string __0, string __1)
        {
            // Custom links are how special event papers (including bomb
            // interactions) are handled natively. Keep their raw IDs in the
            // log until the event data can be tested; do not invent actions.
            Plugin.Log.LogInfo(
                $"Native custom paper link: paper={__0}; link={__1}; day={__instance?.day?.id}.");
        }

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "engine_onWantCustomAction")]
        [HarmonyPostfix]
        private static void TrackWantCustomAction(Game::play.day.booth.Booth __instance,
            string __0)
        {
            Plugin.Log.LogInfo($"Native custom action requested: {__0}; day={__instance?.day?.id}.");
        }

        [HarmonyPatch(typeof(Game::play.day.Day), "addNightEvent")]
        [HarmonyPostfix]
        private static void TrackNightEvent(Game::play.day.Day __instance, string __0)
        {
            Plugin.Log.LogInfo($"Native night event queued: {__0}; day={__instance?.id}.");
        }

        [HarmonyPatch(typeof(Game::play.day.BoothEngine), "applyOps")]
        [HarmonyPostfix]
        private static void TrackOps(Game::play.day.BoothEngine __instance,
            Game::Array __0)
        {
            if (__0 == null)
                return;

            for (int i = 0; i < __0.length; i++)
                LogOp(__instance?.day?.id ?? -1, __0.__get(i));
        }

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "engine_onPapersAdded")]
        [HarmonyPostfix]
        private static void TrackEnginePapers(Game::play.day.booth.Booth __instance,
            Game::Array __0)
        {
            if (__0 == null)
                return;

            for (int i = 0; i < __0.length; i++)
            {
                var value = __0.__get(i);
                if (value == null)
                    continue;

                string id = null;
                string defId = null;
                string type = value.GetType().Name;
                if (TryCast<Game::play.day.EnginePaper>(value, out var enginePaper))
                {
                    type = "EnginePaper";
                    id = enginePaper.idWithIndex;
                    defId = enginePaper.def?.id;
                }
                else if (TryCast<Game::play.day.booth.Paper>(value, out var paper))
                {
                    type = "Paper";
                    id = paper.idWithIndex;
                    defId = paper.def?.id;
                }

                Plugin.Log.LogInfo(
                    $"Native engine papers added: type={type}; id={id}; def={defId}; day={__instance?.day?.id}.");

                // Day 3's no-documents traveller receives a native hint after
                // enough idle time. It is a paper, not a citation; forward the
                // requested instructions without reading the hint document.
                if (__instance?.day?.id == 3 &&
                    string.Equals(defId, "HintMissing", StringComparison.OrdinalIgnoreCase))
                {
                    ResetIfNewDay(__instance.day.id);
                    SendOnce(__instance.day.id, "no-documents-hint", NoDocumentsHintText);
                }
            }
        }

        [HarmonyPatch(typeof(Game::play.day.booth.Paper), "followLink")]
        [HarmonyPrefix]
        private static void TrackFollowLink(Game::play.day.booth.Paper __instance, string __0)
        {
            Plugin.Log.LogInfo(
                $"Native paper link followed: paper={__instance?.idWithIndex}; link={__0}; day={__instance?.boothEnv?.day?.id}.");
        }

        private static void LogOp(int dayId, Il2CppSystem.Object value)
        {
            if (value == null)
                return;

            string type = value.GetType().Name;
            string id = null;
            if (TryCast<Game::data.Op_ADDPAPER>(value, out var addPaper))
            {
                type = "Op_ADDPAPER";
                id = addPaper.paperId;
            }
            else if (TryCast<Game::data.Op_REMOVEPAPER>(value, out var removePaper))
            {
                type = "Op_REMOVEPAPER";
                id = removePaper.paperId;
            }
            else if (TryCast<Game::data.Op_SAY>(value, out var say))
            {
                type = "Op_SAY";
                id = say.speechId;
            }
            else if (TryCast<Game::data.Op_ENABLEBUTTON>(value, out var enableButton))
            {
                type = "Op_ENABLEBUTTON";
                id = enableButton.buttonId;
            }
            else if (TryCast<Game::data.Op_RUNSTEPS>(value, out var runSteps))
            {
                type = "Op_RUNSTEPS";
                id = runSteps.id;
            }

            Plugin.Log.LogInfo($"Native engine op: type={type}; id={id}; day={dayId}.");
        }

        private static void ReportBorderSpeech(Game::play.day.border.Border border,
            Game::play.day.border.Person person, string textId, string resolvedText,
            bool bomberBubble)
        {
            if (border?.day == null || string.IsNullOrWhiteSpace(resolvedText) ||
                resolvedText.Trim() == "...")
                return;

            // Do not expose an unresolved technical ID. The dedicated bubble
            // callback can supply the displayed text when this fallback fires.
            if (textId != null &&
                string.Equals(resolvedText, textId, StringComparison.Ordinal) &&
                textId.IndexOf(' ') < 0 && textId.IndexOf('!') < 0)
                return;

            bool guard = IsGuardSpeaker(border, person, textId);
            bool bomber = !guard && (bomberBubble || IsBomberSpeech(border, person, textId));
            string speaker = bomber ? "Traveller" : ResolveSpeakerName(border, person, guard);
            string prefix = speaker + ": ";

            // Speech is context, not proof that the native attack has started.
            // Never suspend actions from this hook.
            ReportEvent(border.day.id, "border-speech-" + speaker + ":" + resolvedText,
                prefix + resolvedText);
        }

        private static bool IsBomberSpeech(Game::play.day.border.Border border,
            Game::play.day.border.Person person, string textId)
        {
            string personId = person?.id;
            if (border?.day?.hadBomber == true && person != null)
            {
                bool bossLeaving = border.bossLeavingPerson != null &&
                    person.Pointer == border.bossLeavingPerson.Pointer;
                if (bossLeaving || string.Equals(personId, "leaving", StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return (personId != null &&
                    personId.IndexOf("bomber", StringComparison.OrdinalIgnoreCase) >= 0) ||
                (textId != null &&
                    textId.IndexOf("bomber", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static bool IsGuardSpeaker(Game::play.day.border.Border border,
            Game::play.day.border.Person person, string textId)
        {
            string personId = person?.id;
            if (personId != null &&
                (personId.StartsWith("guard", StringComparison.OrdinalIgnoreCase) ||
                 personId.StartsWith("border_guard", StringComparison.OrdinalIgnoreCase)))
                return true;

            if (person != null && border != null &&
                ((border.guard0 != null && person.Pointer == border.guard0.Pointer) ||
                 (border.guard1 != null && person.Pointer == border.guard1.Pointer) ||
                 (border.guard2 != null && person.Pointer == border.guard2.Pointer) ||
                 (border.guard3 != null && person.Pointer == border.guard3.Pointer) ||
                 (border.guard4 != null && person.Pointer == border.guard4.Pointer)))
                return true;

            return textId != null &&
                textId.IndexOf("guard", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string ResolveSpeakerName(Game::play.day.border.Border border,
            Game::play.day.border.Person person, bool guard)
        {
            string name = ResolveNativePersonName(border, person);
            if (!string.IsNullOrWhiteSpace(name) && !IsTechnicalSpeakerName(name))
                return name;
            return guard ? "Guard" : "Traveller";
        }

        private static string ResolveNativePersonName(Game::play.day.border.Border border,
            Game::play.day.border.Person person)
        {
            if (person == null)
                return null;

            string[] candidates = { person.prefix, person.id };
            foreach (string candidate in candidates)
            {
                if (string.IsNullOrWhiteSpace(candidate))
                    continue;

                string resolved = ResolveSpeechText(border, candidate);
                if (!string.Equals(resolved, candidate, StringComparison.Ordinal) &&
                    !IsTechnicalSpeakerName(resolved))
                    return resolved;
                if (!IsTechnicalSpeakerName(candidate))
                    return candidate;
            }
            return null;
        }

        private static bool IsTechnicalSpeakerName(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return true;
            string lower = value.Trim().ToLowerInvariant();
            if (lower == "guard" || lower == "guards" || lower == "traveller" ||
                lower == "traveler" || lower == "person" || lower == "leaving" ||
                lower.StartsWith("guard-", StringComparison.Ordinal) ||
                lower.StartsWith("border_", StringComparison.Ordinal) ||
                lower.StartsWith("text:", StringComparison.Ordinal) ||
                lower.StartsWith("speech-", StringComparison.Ordinal))
                return true;

            string compact = lower.Replace(" ", string.Empty)
                .Replace("_", string.Empty).Replace("-", string.Empty);
            return HasNumericSuffix(compact, "guard") ||
                HasNumericSuffix(compact, "traveler") ||
                HasNumericSuffix(compact, "traveller") ||
                HasNumericSuffix(compact, "person") ||
                HasNumericSuffix(compact, "man") ||
                HasNumericSuffix(compact, "woman");
        }

        private static bool HasNumericSuffix(string value, string prefix)
        {
            if (!value.StartsWith(prefix, StringComparison.Ordinal) ||
                value.Length == prefix.Length)
                return false;
            for (int i = prefix.Length; i < value.Length; i++)
            {
                if (!char.IsDigit(value[i]))
                    return false;
            }
            return true;
        }

        private static string ResolveSpeechText(Game::play.day.border.Border border, string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return text;

            try
            {
                var map = border.day?.run?.db?.lang?.text;
                if (map?._keys == null || map.vals == null)
                    return text;

                string bareText = text.StartsWith("text:", StringComparison.OrdinalIgnoreCase)
                    ? text.Substring(5)
                    : text;
                for (int i = 0; i < map._keys.Length && i < map.vals.Length; i++)
                {
                    string key = map._keys[i];
                    if (!string.Equals(key, bareText, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(key, "text:" + bareText, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (map.vals[i] is Il2CppObjectBase il2cppObject)
                    {
                        var nativeString = new Il2CppSystem.String(il2cppObject.Pointer);
                        return nativeString;
                    }
                    return map.vals[i]?.ToString() ?? text;
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Could not resolve border speech text '{text}': {ex.Message}");
            }
            return text;
        }

        private static void RequestBorderEvent(Game::play.day.border.Border border,
            string key, string text)
        {
            if (border?.day == null)
                return;

            ResetIfNewDay(border.day.id);
            if (!IsBorderBusy(border.booth))
            {
                if (!pendingBorderEvents.Exists(x => x.Key == key))
                    pendingBorderEvents.Add(new KeyValuePair<string, string>(key, text));
                Plugin.Log.LogInfo(
                    $"Deferring border event context '{key}' until the native border busy state is active.");
                return;
            }

            BeginEvent(border.day.id, key, text);
            FlushPendingBorderEvents(border.day.id);
        }

        private static bool IsBorderBusy(Game::play.day.booth.Booth booth)
        {
            if (booth == null)
                return false;
            try
            {
                return booth.autoIsBusyWithBorder();
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Native border busy check failed: {ex.Message}");
                return false;
            }
        }

        private static void FlushPendingBorderEvents(int dayId)
        {
            if (!eventActive || pendingBorderEvents.Count == 0)
                return;

            var pending = pendingBorderEvents.ToArray();
            pendingBorderEvents.Clear();
            foreach (var item in pending)
                BeginEvent(dayId, item.Key, item.Value);
        }

        private static void BeginEvent(int dayId, string key, string text,
            string startText = null)
        {
            if (dayId < 0)
                return;

            ResetIfNewDay(dayId);
            if (!eventActive)
            {
                eventActive = true;
                ActionSuspension.SetEventSuspended(true);
                SendOnce(dayId, "event-start", startText ?? AttackStartedText);
            }

            if (!string.IsNullOrWhiteSpace(text))
                SendOnce(dayId, key, text);
        }

        private static void ReportEvent(int dayId, string key, string text)
        {
            if (dayId < 0 || string.IsNullOrWhiteSpace(text))
                return;

            ResetIfNewDay(dayId);
            SendOnce(dayId, key, text);
        }

        private static void SendOnce(int dayId, string key, string text)
        {
            if (!sentEvents.Add(dayId + ":" + key))
                return;

            Plugin.Log.LogInfo($"Event context: {text}");
            // Game events must interrupt the normal silent-context flow so
            // the AI receives them immediately and pokes are rescheduled.
            NeuroContext.Support(text, false);
        }

        private static void ResetIfNewDay(int dayId)
        {
            if (currentDayId == dayId)
                return;

            currentDayId = dayId;
            eventActive = false;
            activeSpeechPerson = null;
            activeSpeechTextId = null;
            sentEvents.Clear();
            pendingBorderEvents.Clear();
            ClearPendingAttackResult();
            reportedAttackResultDayId = -1;
            attackUnderwayObserved = false;
            ActionSuspension.SetEventSuspended(false);
            Plugin.Log.LogInfo($"Event tracker reset for day {dayId}.");
        }

        private static bool TryCast<T>(object value, out T result)
            where T : Il2CppObjectBase
        {
            try
            {
                result = value == null ? null : ((Il2CppObjectBase)value).Cast<T>();
                return result != null;
            }
            catch (Exception)
            {
                result = null;
                return false;
            }
        }

        private static bool IsAttackEvent(Game::play.day.Day day)
        {
            if (day == null)
                return false;

            // Bomber days can use Feature.SUICIDE_BOMBER/hadBomber while
            // Day.attack remains NONE. Include that native event flag so the
            // early panic/alarm hooks are not skipped.
            if (day.hadBomber || IsAttack(day.attack))
                return true;

            try
            {
                return day.hasFeature(Game::play.day.Feature.SUICIDE_BOMBER);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Could not read bomber feature flag: {ex.Message}");
                return false;
            }
        }

        private static bool IsAttack(Game::play.day.Attack attack)
        {
            var none = Game::play.day.Attack.NONE;
            return attack != null && none != null && attack.Pointer != none.Pointer;
        }

        private static string AttackResultText(Game::play.day.AttackResult result)
        {
            if (IsAttackResult(result, Game::play.day.AttackResult.SOLVED))
                return "The border attack was stopped.";
            if (IsAttackResult(result, Game::play.day.AttackResult.FAILED_DIDNOTHING))
                return "The border attack was not stopped.";
            if (IsAttackResult(result, Game::play.day.AttackResult.FAILED_FIREDGUN))
                return "The border attack continued after gunfire.";
            if (TryCast<Game::play.day.AttackResult_HIT_GUARD>(result, out _))
                return "The attack hit a guard.";
            if (TryCast<Game::play.day.AttackResult_HIT_INNOCENT>(result, out _))
                return "The attack hit an innocent person.";
            if (TryCast<Game::play.day.AttackResult_HIT_TARGET>(result, out _))
                return "The attack hit its target.";
            return null;
        }

        private static bool IsAttackResult(Game::play.day.AttackResult value,
            Game::play.day.AttackResult expected)
        {
            return value != null && expected != null && value.Pointer == expected.Pointer;
        }

        private static bool IsWireResult(Game::play.day.TimeBombWireResult value,
            Game::play.day.TimeBombWireResult expected)
        {
            return value != null && expected != null && value.Pointer == expected.Pointer;
        }
    }
}
