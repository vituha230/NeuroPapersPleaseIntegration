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

        private const string NoDocumentsHintText =
            "This entrant has no documents. You need to open rules book, go to basic rules page, enter inspection mode and connect [entrant must have passport]  with booth counter";

        internal static bool IsEventActive => eventActive;

        [HarmonyPatch(typeof(Game::play.day.border.Border), "update")]
        [HarmonyPostfix]
        private static void TrackBorder(Game::play.day.border.Border __instance)
        {
            if (__instance?.day == null)
                return;

            ResetIfNewDay(__instance.day.id);

            bool attackDay = IsAttack(__instance.day.attack);
            bool underway = false;
            try
            {
                underway = __instance.autoIsAttackUnderway() || __instance.waitingForAttack;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Border attack state check failed: {ex.Message}");
            }
            bool borderBusy = IsBorderBusy(__instance.booth);

            if (stateLoggedDay != __instance.day.id)
            {
                stateLoggedDay = __instance.day.id;
                Plugin.Log.LogInfo(
                    $"Border event state: day={__instance.day.id}; attack={__instance.day.attack?.GetType().Name}; " +
                    $"waiting={__instance.waitingForAttack}; underway={underway}; " +
                    $"borderBusy={borderBusy}; observationOnly={__instance.booth?.busyWithBorderObservationOnly}.");
            }

            if (attackDay && underway && borderBusy)
            {
                BeginEvent(__instance.day.id, "border-start", null);
                FlushPendingBorderEvents(__instance.day.id);
            }
        }

        [HarmonyPatch(typeof(Game::play.day.border.Border), "prepareForAttack")]
        [HarmonyPostfix]
        private static void TrackPrepareForAttack(Game::play.day.border.Border __instance)
        {
            if (__instance?.day == null || !IsAttack(__instance.day.attack))
                return;

            Plugin.Log.LogInfo(
                $"Native attack preparation: day={__instance.day.id}; " +
                $"observationOnly={__instance.booth?.busyWithBorderObservationOnly}.");
        }

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "goBusyWithBorder")]
        [HarmonyPostfix]
        private static void TrackBusyWithBorder(Game::play.day.booth.Booth __instance)
        {
            if (__instance?.day == null || !IsAttack(__instance.day.attack))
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

            string text = AttackResultText(__0);
            if (text != null)
                ReportEvent(__instance.id, "attack-result-" + __instance.id, text);

            Plugin.Log.LogInfo($"Native attack result for day {__instance.id}: {__0}.");
        }

        [HarmonyPatch(typeof(Game::play.day.BoothEngine), "handleTimeBombUnscrew")]
        [HarmonyPostfix]
        private static void TrackTimeBombUnscrew(Game::play.day.BoothEngine __instance,
            bool __result)
        {
            Plugin.Log.LogInfo($"Native time-bomb unscrew result: {__result}; day={__instance?.day?.id}.");
            ReportEvent(__instance?.day?.id ?? -1, "time-bomb-unscrew-" + __result,
                __result ? "The time bomb cover was unscrewed." :
                    "The time bomb cover could not be unscrewed.");
        }

        [HarmonyPatch(typeof(Game::play.day.BoothEngine), "handleTimeBombCutWire")]
        [HarmonyPostfix]
        private static void TrackTimeBombCutWire(Game::play.day.BoothEngine __instance,
            Game::play.day.TimeBombWireResult __result)
        {
            Plugin.Log.LogInfo($"Native time-bomb wire result: {__result}; day={__instance?.day?.id}.");
            if (IsWireResult(__result, Game::play.day.TimeBombWireResult.DISARM))
                ReportEvent(__instance?.day?.id ?? -1, "time-bomb-disarmed",
                    "The time bomb wire was cut and the bomb was disarmed.");
            else if (IsWireResult(__result, Game::play.day.TimeBombWireResult.EXPLODE))
                ReportEvent(__instance?.day?.id ?? -1, "time-bomb-wire-explode",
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
                SendOnce(dayId, "event-start", startText ??
                    "Border attack underway. Normal checkpoint actions are unavailable.");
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
            sentEvents.Clear();
            pendingBorderEvents.Clear();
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
