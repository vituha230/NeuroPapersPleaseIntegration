using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NeuroSdk.Actions;
using NeuroSdk.Websocket;

namespace PapersPleaseIntegration.Patches
{
    // Temporarily removes the mod's normal player actions while a rulebook,
    // inspection force, or native border event owns the player's choices.
    // The existing trackers rebuild their actions after Resume; handled/busy
    // state is preserved.
    internal static class ActionSuspension
    {
        private static bool forcedSessionSuspended;
        private static bool eventSuspended;
        private static bool dayEndSuspended;
        private static bool bombSuspended;
        private static bool forcedChoiceActive;

        internal static bool IsSuspended =>
            forcedChoiceActive || forcedSessionSuspended || eventSuspended || dayEndSuspended || bombSuspended;

        internal static bool IsForcedChoiceActive => forcedChoiceActive;

        // Bomb forces may execute their own choices while this flag is set,
        // but another kind of suspension always wins.
        internal static bool IsBombSuspended => bombSuspended;
        internal static bool HasNonBombSuspension =>
            forcedChoiceActive || forcedSessionSuspended || eventSuspended || dayEndSuspended;

        // The border event suspends ordinary booth actions, but its dedicated
        // three-action attack window remains available. Other forced screens
        // still take priority over that window.
        internal static bool AllowsTerroristAttackActions =>
            !forcedChoiceActive && !forcedSessionSuspended && !dayEndSuspended && !bombSuspended;

        internal static void Suspend()
        {
            if (forcedSessionSuspended)
                return;

            forcedSessionSuspended = true;
            TerroristAttackActionManager.Cancel();
            SuspendAll();
        }

        internal static void Resume()
        {
            if (!forcedSessionSuspended)
                return;

            forcedSessionSuspended = false;
            RestoreIfNeeded();
        }

        // A successful forced choice is final. Keep the suspension in place
        // until InspectionModeManager ends the native inspection session, and
        // remove every action currently known to the Neuro SDK, not just the
        // actions owned by the decision window.
        internal static void FinalizeForcedChoice()
        {
            if (forcedChoiceActive)
                return;

            forcedChoiceActive = true;
            TerroristAttackActionManager.Cancel();
            SuspendAll();
            UnregisterAllRegisteredActions();
            Plugin.Log.LogInfo("Forced choice accepted; normal actions remain suspended until the inspection session ends.");
        }

        internal static void EndForcedChoice()
        {
            if (!forcedChoiceActive)
                return;

            forcedChoiceActive = false;
            if (!IsSuspended)
                RestoreIfNeeded();
        }

        private static void UnregisterAllRegisteredActions()
        {
            try
            {
                // NeuroSdk.Unity 2.0.0 keeps this list private and exposes no
                // enumeration API. The field is used by the SDK's own register
                // and unregister methods, so it remains present in the injected
                // managed assembly. Snapshot it before unregistering to avoid
                // modifying the list while enumerating it.
                FieldInfo field = typeof(NeuroActionHandler).GetField(
                    "_currentlyRegisteredActions",
                    BindingFlags.Static | BindingFlags.NonPublic);
                object value = field?.GetValue(null);
                if (!(value is IEnumerable<INeuroAction> registered))
                {
                    Plugin.Log.LogWarning("Could not snapshot the Neuro SDK action registry; normal action suspension is still active.");
                    return;
                }

                INeuroAction[] actions = registered.ToArray();
                if (actions.Length == 0)
                    return;
                if (WebsocketConnection.Instance == null)
                    return;

                NeuroActionHandler.UnregisterActions(actions);
                Plugin.Log.LogInfo($"Forced choice final: unregistered {actions.Length} current action(s).");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Could not unregister the complete Neuro SDK action set after a forced choice: {ex}");
            }
        }

        internal static void SetEventSuspended(bool suspended)
        {
            if (eventSuspended == suspended)
                return;

            eventSuspended = suspended;
            if (suspended)
                SuspendAll();
            else
                RestoreIfNeeded();
        }

        internal static void SetDayEndSuspended(bool suspended)
        {
            if (dayEndSuspended == suspended)
                return;

            dayEndSuspended = suspended;
            if (suspended)
            {
                TerroristAttackActionManager.Cancel();
                SuspendAll();
            }
            else
                RestoreIfNeeded();
        }

        internal static void SetBombSuspended(bool suspended)
        {
            if (bombSuspended == suspended)
                return;

            bombSuspended = suspended;
            if (suspended)
                SuspendAll();
            else
                RestoreIfNeeded();
        }

        // The next day's bulletin is the boundary where normal registration
        // resumes. Clear the flag without restoring the previous day's actions;
        // the day-start sequence and Booth trackers register the new day's set.
        internal static void ClearDayEndSuspension()
        {
            dayEndSuspended = false;
        }

        private static void SuspendAll()
        {
            DocumentActionManager.Suspend();
            StampActionManager.Suspend();
            DetainActionManager.Suspend();
            FingerprintActionManager.Suspend();
            SearchActionManager.Suspend();
            PhotoActionManager.Suspend();
            EzicAgentActionManager.Suspend();
            EzicDecoderActionManager.Suspend();
            EzicActionManager.Suspend();
            EzicCodeKeyActionManager.Suspend();
            InvestigatorActionManager.Suspend();
            BusinessCardActionManager.Suspend();
            PlaqueActionManager.Suspend();
            GiveBackActionManager.Suspend();
            TimeBombActionManager.Suspend();
            StartDayActionManager.Suspend();
            ClockActionManager.Suspend();
            SpeechLogActionManager.Suspend();
            RulebookActionManager.Suspend();
            // Keep Match discrepancy registered so a newer request can replace
            // the running automatic comparison. Its validation explicitly
            // permits replacement while this suspension is active. A finalized
            // forced choice is different: no later action may replace it.
            if (forcedChoiceActive || !InspectionModeManager.IsAutomaticComparisonActive)
                InspectableActionManager.Suspend();
            InspectionModeManager.Suspend();
            Plugin.Log.LogInfo("Suspended normal player actions while a forced session, border event, or day-end screen is active.");
        }

        private static void RestoreIfNeeded()
        {
            if (IsSuspended)
            {
                // A bomb force remains paused while another suspension is
                // active. Once that other suspension clears, let its tracker
                // rebuild the appropriate force without releasing the bomb
                // suspension itself.
                if (bombSuspended && !HasNonBombSuspension)
                    TimeBombActionManager.Resume();
                return;
            }

            // Start day has no general Booth.update registration pass, so give
            // it an explicit opportunity to restore its appropriate action.
            StartDayActionManager.Resume();
            TimeBombActionManager.Resume();
            ClockActionManager.Resume();
            Plugin.Log.LogInfo("Restored normal player actions after the forced session, border event, or day-end screen ended.");
        }
    }
}
