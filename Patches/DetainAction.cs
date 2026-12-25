extern alias Game;

using System;
using HarmonyLib;
using NeuroSdk.Actions;
using NeuroSdk.Json;
using NeuroSdk.Websocket;

namespace PapersPleaseIntegration.Patches
{
    internal sealed class DetainAction : NeuroAction
    {
        private readonly Game::play.day.booth.Booth booth;

        public DetainAction(Game::play.day.booth.Booth booth)
        {
            this.booth = booth;
        }

        public override string Name => "Detain";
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
                GiveBackActionManager.IsAwaitingNextTraveler || !CanDetain(booth))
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
                ActionSuspension.IsSuspended ||
                GiveBackActionManager.IsAwaitingNextTraveler)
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
