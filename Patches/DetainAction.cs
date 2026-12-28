extern alias Game;

using System;
using HarmonyLib;
using NeuroSdk.Actions;
using NeuroSdk.Json;
using NeuroSdk.Websocket;
using UnityEngine;

namespace PapersPleaseIntegration.Patches
{
    internal sealed class DetainAction : NeuroAction
    {
        private readonly Game::play.day.booth.Booth booth;

        public DetainAction(Game::play.day.booth.Booth booth)
        {
            this.booth = booth;
        }

        public override string Name => ActionNames.Normalize("Detain");
        protected override string Description => "Use the native Detain button.";
        protected override JsonSchema Schema => null;

        protected override ExecutionResult Validate(ActionJData actionData)
        {
            return DetainActionManager.CanDetain(booth)
                ? ExecutionResult.Success("Processing...")
                : ExecutionResult.Failure("Detain is not currently available.");
        }

        protected override void Execute()
        {
            DetainActionManager.Start(booth);
        }
    }

    internal static class DetainActionManager
    {
        private static DetainAction registeredAction;
        private static int registeredDayId = -1;
        private static IntPtr registeredBoothPointer = IntPtr.Zero;
        private static IntPtr registeredButtonPointer = IntPtr.Zero;
        private static IntPtr registeredTravelerPointer = IntPtr.Zero;

        private static int observedDayId = -1;
        private static IntPtr observedTravelerPointer = IntPtr.Zero;
        private static bool detainRequested;
        private static IntPtr requestedTravelerPointer = IntPtr.Zero;
        private static int detentionContextDayId = -1;
        private static IntPtr detentionContextTravelerPointer = IntPtr.Zero;
        private static bool detentionContextPending;
        private static int detentionPendingDayId = -1;
        private static IntPtr detentionPendingTravelerPointer = IntPtr.Zero;
        private static bool detentionTravelerWasPresent;
        private static double detentionPendingSince;
        private static double detentionAbsentSince = -1;
        private static int detentionPresenceState = -1;

        [HarmonyPatch(typeof(Game::play.day.border.Border), "booth_onDetainStart")]
        [HarmonyPostfix]
        private static void TrackDetentionStart(Game::play.day.border.Border __instance,
            bool __0)
        {
            var booth = __instance?.booth;
            if (booth?.day == null)
                return;

            var traveler = GetTraveler(booth);
            var travelerPointer = GetTravelerPointer(booth);
            if (travelerPointer == IntPtr.Zero)
                travelerPointer = booth.travelerEnt?.Pointer ?? IntPtr.Zero;

            if (detentionContextPending && detentionPendingDayId == booth.day.id &&
                detentionPendingTravelerPointer == travelerPointer)
                return;
            if (detentionContextPending)
                SendPendingDetentionContext();

            // This is only the start of the native detention sequence. Wait
            // for the detainee to leave or for TravelerEnt to be cleared before
            // reporting it, so the message follows the soldiers/dialogue.
            detentionContextPending = true;
            detentionPendingDayId = booth.day.id;
            detentionPendingTravelerPointer = travelerPointer;
            detentionPendingSince = Time.realtimeSinceStartup;
            detentionAbsentSince = -1;
            detentionTravelerWasPresent = IsTravelerPresent(booth);
            detentionPresenceState = -1;
            Plugin.Log.LogInfo(
                $"Native detention start: day={booth.day.id}; resisting={__0}; " +
                $"travelerPointer={travelerPointer}; detained={traveler?.detained}; " +
                $"present={detentionTravelerWasPresent}.");
            TrackDetentionPresence(booth);
        }

        [HarmonyPatch(typeof(Game::play.day.border.Border), "booth_onDetaineeLeaves")]
        [HarmonyPostfix]
        private static void TrackDetaineeLeaves(Game::play.day.border.Border __instance,
            bool __0)
        {
            var booth = __instance?.booth;
            if (booth?.day == null)
                return;

            // The native detainee-leave callback is authoritative and covers
            // fast exits before the presence fallback can observe them.
            if (!detentionContextPending)
            {
                if (detentionContextDayId == booth.day.id)
                    return;
                detentionContextPending = true;
                detentionPendingDayId = booth.day.id;
                detentionPendingTravelerPointer = GetTravelerPointer(booth);
                detentionPendingSince = Time.realtimeSinceStartup;
            }

            Plugin.Log.LogInfo(
                $"Native detainee leaves: day={booth.day.id}; resisting={__0}; " +
                $"travelerPointer={detentionPendingTravelerPointer}.");
            SendPendingDetentionContext();
        }

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "update")]
        [HarmonyPostfix]
        private static void TrackDetainAction(Game::play.day.booth.Booth __instance)
        {
            Track(__instance);
        }

        private static void Track(Game::play.day.booth.Booth booth)
        {
            if (booth?.day == null)
            {
                Unregister();
                return;
            }

            TrackDetentionPresence(booth);

            int dayId = booth.day.id;
            IntPtr travelerPointer = GetTravelerPointer(booth);
            if (observedDayId != dayId)
            {
                observedDayId = dayId;
                observedTravelerPointer = IntPtr.Zero;
                detainRequested = false;
                requestedTravelerPointer = IntPtr.Zero;
                Unregister();
            }

            if (observedTravelerPointer != travelerPointer)
            {
                observedTravelerPointer = travelerPointer;
                // A new traveller must interrogate again before Detain is
                // offered. Keep the request latched while the old traveller
                // leaves (pointer zero), then reset for the new traveller.
                if (travelerPointer != IntPtr.Zero)
                {
                    detainRequested = false;
                    requestedTravelerPointer = IntPtr.Zero;
                }
                Unregister();
            }

            if (ActionSuspension.IsSuspended || detainRequested ||
                booth.introRevealTextEnt?.visible != false ||
                IsBlockedByGiveBack(booth) || !CanDetain(booth))
            {
                Unregister();
                return;
            }

            var button = booth.detainButton;
            if (registeredAction != null && registeredDayId == dayId &&
                registeredBoothPointer == booth.Pointer &&
                registeredButtonPointer == button.Pointer &&
                registeredTravelerPointer == travelerPointer)
                return;

            Unregister();
            if (WebsocketConnection.Instance == null)
                return;

            registeredAction = new DetainAction(booth);
            NeuroActionHandler.RegisterActions(registeredAction);
            registeredDayId = dayId;
            registeredBoothPointer = booth.Pointer;
            registeredButtonPointer = button.Pointer;
            registeredTravelerPointer = travelerPointer;
            Plugin.Log.LogInfo($"Registered player action '{registeredAction.Name}'.");
        }

        internal static bool CanDetain(Game::play.day.booth.Booth booth)
        {
            if (booth?.day == null || detainRequested ||
                ActionSuspension.IsSuspended || IsBlockedByGiveBack(booth))
                return false;

            var traveler = GetTraveler(booth);
            var button = booth.detainButton;
            if (traveler == null || traveler.detained || button == null)
                return false;

            try
            {
                // Op_ENABLEBUTTON/Detain is the native signal produced after
                // successful interrogation. The dropped/animation checks keep
                // the action from firing while the button is still moving.
                return button.get_enabled() &&
                    (button.get_dropped() || traveler.haveDroppedDetainButton) &&
                    !button.autoIsAnimating();
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Detain availability check failed: {ex.Message}");
                return false;
            }
        }

        private static bool IsBlockedByGiveBack(Game::play.day.booth.Booth booth)
        {
            // A denied traveller can refuse to leave after the documents have
            // been returned. The native engine then enables Resist/Detain while
            // the give-back tracker is waiting for the next traveller. That is
            // an active detention choice, not a normal completed visit.
            return GiveBackActionManager.IsAwaitingNextTraveler &&
                booth?.engine?.wantResist != true;
        }

        internal static void Start(Game::play.day.booth.Booth booth)
        {
            if (!CanDetain(booth))
                return;

            var button = booth.detainButton;
            detainRequested = true;
            requestedTravelerPointer = GetTravelerPointer(booth);
            Unregister();

            try
            {
                // DropRemote is the native click callback chain for these
                // buttons. Fall back to Booth for older/native layouts where
                // the remote is not present.
                if (booth.dropRemote != null)
                    booth.dropRemote.onDropButtonClick(button);
                else
                    booth.dropButton_onClick(button);

                Plugin.Log.LogInfo(
                    $"Detain invoked through the native button callback; day={booth.day.id}; " +
                    $"travelerPointer={requestedTravelerPointer}; detained={GetTraveler(booth)?.detained}.");
            }
            catch (Exception ex)
            {
                // Allow a retry if the native callback could not be invoked.
                detainRequested = false;
                requestedTravelerPointer = IntPtr.Zero;
                Plugin.Log.LogWarning($"Could not invoke the native Detain button: {ex}");
            }
        }

        private static bool IsTravelerPresent(Game::play.day.booth.Booth booth)
        {
            var entity = booth?.travelerEnt;
            return entity != null && entity.visible && entity.traveler != null;
        }

        private static void TrackDetentionPresence(Game::play.day.booth.Booth booth)
        {
            if (!detentionContextPending || booth?.day == null ||
                detentionPendingDayId != booth.day.id)
                return;

            var entity = booth.travelerEnt;
            var entityTraveler = entity?.traveler;
            bool present = entity != null && entity.visible && entityTraveler != null;
            bool objectCleared = entity == null || entityTraveler == null;
            int presenceState = present ? 1 : 0;
            if (presenceState != detentionPresenceState)
            {
                detentionPresenceState = presenceState;
                Plugin.Log.LogInfo(
                    $"Detention presence: day={booth.day.id}; present={present}; " +
                    $"entityVisible={entity?.visible}; entityTraveler={entityTraveler != null}; " +
                    $"objectCleared={objectCleared}; wasPresent={detentionTravelerWasPresent}.");
            }

            var currentPointer = entityTraveler?.Pointer ?? GetTravelerPointer(booth);
            if (currentPointer != IntPtr.Zero &&
                detentionPendingTravelerPointer != IntPtr.Zero &&
                currentPointer != detentionPendingTravelerPointer)
            {
                // A new traveller means the detained traveller's object has
                // been replaced, even if no leave callback was observed.
                SendPendingDetentionContext();
                return;
            }

            if (present)
            {
                detentionTravelerWasPresent = true;
                detentionAbsentSince = -1;
                return;
            }

            // TravelerEnt.visible can briefly become false while the native
            // detention animation is running. Only the fallback for an actual
            // cleared/replaced traveller object may emit the context.
            if (!objectCleared)
            {
                detentionAbsentSince = -1;
                return;
            }

            double now = Time.realtimeSinceStartup;
            if (detentionAbsentSince < 0)
                detentionAbsentSince = now;

            // Require a short stable clearance to avoid transient entity swaps.
            if (detentionTravelerWasPresent && now - detentionAbsentSince >= 0.35f)
            {
                SendPendingDetentionContext();
                return;
            }

            // If an unusual native transition clears the entity from the
            // start, still eventually report the detention rather than losing it.
            if (now - detentionPendingSince > 30f)
                SendPendingDetentionContext();
        }

        private static void SendPendingDetentionContext()
        {
            if (!detentionContextPending)
                return;

            int dayId = detentionPendingDayId;
            var travelerPointer = detentionPendingTravelerPointer;
            if (travelerPointer != IntPtr.Zero &&
                detentionContextDayId == dayId &&
                detentionContextTravelerPointer == travelerPointer)
            {
                detentionContextPending = false;
                return;
            }

            Plugin.Log.LogInfo(
                $"Traveller detention context sent: day={dayId}; travelerPointer={travelerPointer}.");
            NeuroContext.Support("Traveller was detained", false);
            detentionContextDayId = dayId;
            detentionContextTravelerPointer = travelerPointer;
            detentionContextPending = false;
            detentionTravelerWasPresent = false;
            detentionAbsentSince = -1;
            detentionPresenceState = -1;
        }

        private static Game::play.day.Traveler GetTraveler(Game::play.day.booth.Booth booth)
        {
            return booth?.engine?.env?.traveler ?? booth?.travelerEnt?.traveler;
        }

        private static IntPtr GetTravelerPointer(Game::play.day.booth.Booth booth)
        {
            return GetTraveler(booth)?.Pointer ?? IntPtr.Zero;
        }

        public static void Suspend()
        {
            Unregister();
        }

        private static void Unregister()
        {
            if (registeredAction == null)
                return;
            if (WebsocketConnection.Instance != null)
                NeuroActionHandler.UnregisterActions(registeredAction);
            registeredAction = null;
            registeredDayId = -1;
            registeredBoothPointer = IntPtr.Zero;
            registeredButtonPointer = IntPtr.Zero;
            registeredTravelerPointer = IntPtr.Zero;
        }
    }
}
