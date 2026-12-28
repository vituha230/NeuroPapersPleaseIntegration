extern alias Game;

using System;
using HarmonyLib;
using NeuroSdk.Actions;
using NeuroSdk.Json;
using NeuroSdk.Websocket;

namespace PapersPleaseIntegration.Patches
{
    internal sealed class StartDayAction : NeuroAction
    {
        private readonly Game::play.day.booth.Booth booth;
        private readonly Game::play.day.border.Border border;
        private readonly bool nextTraveller;
        private static IntPtr debugAttackBorderPointer = IntPtr.Zero;
        private static int debugAttackDayId = -1;

        public StartDayAction(Game::play.day.booth.Booth booth,
            Game::play.day.border.Border border, bool nextTraveller = false)
        {
            this.booth = booth;
            this.border = border;
            this.nextTraveller = nextTraveller;
        }

        public override string Name => ActionNames.Normalize(nextTraveller ? "Call next traveller" : "Start day");

        protected override string Description => "Call next person to the checkpoint";

        protected override JsonSchema Schema => null;

        protected override ExecutionResult Validate(ActionJData actionData)
        {
            return ExecutionResult.Success("Processing...");
        }

        protected override void Execute()
        {
            try
            {
                if (booth == null || border == null || border.outerBoothButton == null)
                {
                    Plugin.Log.LogWarning("Start day action: the megaphone is not available.");
                    return;
                }

                // This is the same callback invoked by the megaphone click.
                border.outerBoothButton_onClick(border.outerBoothButton);
                Plugin.Log.LogInfo($"{Name} action: clicked the megaphone.");
                if (!nextTraveller && booth.day?.id == 16)
                    TriggerDay16BorderAttack(border);
                if (nextTraveller)
                    StartDayActionManager.CompleteNextTraveller(booth.day?.id ?? -1);
                else
                    StartDayActionManager.Complete(booth.day?.id ?? -1);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"Start day action failed: {ex}");
            }
        }

        private static void TriggerDay16BorderAttack(
            Game::play.day.border.Border border)
        {
            if (!Plugin.debug_trigger_day16_attack || border?.day?.id != 16 ||
                border.havePanicked ||
                (debugAttackBorderPointer == border.Pointer &&
                 debugAttackDayId == border.day.id))
                return;

            // Keep this one-shot and border-scoped so retries cannot start a
            // second runner or leave the normal next-traveller action changed.
            debugAttackBorderPointer = border.Pointer;
            debugAttackDayId = border.day.id;
            try
            {
                Plugin.Log.LogInfo(
                    "Start day debug: triggering the native day-16 runner attack.");

                // The native scheduler also sets this flag. Set it first here
                // to prevent a duplicate scheduled attack while the debug
                // runner is started. The alarm hook opens the existing event
                // context; do not panic the guards before the player can act.
                if (!border.waitingForAttack)
                {
                    border.waitingForAttack = true;
                    border.sendRunner();
                }
                border.playAlarmSound();
            }
            catch (Exception ex)
            {
                // A debug trigger must not prevent the normal Start day action
                // from completing if a native attack object is not ready.
                Plugin.Log.LogWarning($"Day-16 debug attack trigger failed: {ex}");
            }
        }
    }

    internal static class StartDayActionManager
    {
        private static StartDayAction registeredAction;
        private static int registeredDayId = -1;
        private static int completedDayId = -1;
        private static bool registeredNextTraveller;
        private static Game::play.day.border.Border activeBorder;
        private static int nextTravellerCalledDayId = -1;

        [HarmonyPatch(typeof(Game::play.day.border.Border), "update")]
        [HarmonyPostfix]
        private static void TrackBorder(Game::play.day.border.Border __instance)
        {
            if (__instance?.booth?.day == null)
                return;

            activeBorder = __instance;
            int dayId = __instance.booth.day.id;
            if (!ActionSuspension.IsSuspended &&
                (completedDayId == dayId || GiveBackActionManager.IsAwaitingNextTraveler))
            {
                // Native readiness can become true after the one-shot Resume
                // call. Retry here so inspection/rulebook forces cannot leave
                // the player without a way to call the next traveller.
                RegisterNextTraveller(__instance.booth);
            }
        }

        [HarmonyPatch(typeof(Game::play.day.border.Border), "outerBoothButton_onClick")]
        [HarmonyPostfix]
        private static void TrackNativeMegaphone(Game::play.day.border.Border __instance)
        {
            if (__instance?.booth?.day == null)
                return;

            // Native megaphone clicks do not pass through StartDayAction.
            // Mark the day as started so native readiness can restore the
            // appropriate next-traveller action after manual play and forces.
            activeBorder = __instance;
            completedDayId = __instance.booth.day.id;
            int dayId = __instance.booth.day.id;
            if (GiveBackActionManager.IsTravellerFullyProcessed(dayId))
                nextTravellerCalledDayId = dayId;
        }

        internal static bool IsDayStarted(int dayId)
        {
            return completedDayId == dayId;
        }

        internal static bool IsInitialStartDayActionAvailable(int dayId)
        {
            return registeredAction != null && !registeredNextTraveller &&
                registeredDayId == dayId && completedDayId != dayId;
        }

        internal static bool CanRegisterDayActions(int dayId)
        {
            // Other Booth.update trackers must wait for the bulletin sequence
            // to register Start day. Keep them available after the day starts.
            return IsInitialStartDayActionAvailable(dayId) || IsDayStarted(dayId);
        }

        internal static bool IsNextTravellerCalled(int dayId)
        {
            return nextTravellerCalledDayId == dayId;
        }

        internal static void ClearNextTravellerCalled()
        {
            nextTravellerCalledDayId = -1;
        }

        public static void Reset()
        {
            Unregister();
        }

        public static void CancelNextTraveller()
        {
            if (registeredAction != null && registeredNextTraveller)
                Unregister();
        }

        public static void Register(Game::play.day.booth.Booth booth,
            Game::play.day.border.Border border)
        {
            if (ActionSuspension.IsSuspended || booth?.day == null ||
                border?.outerBoothButton == null || registeredNextTraveller)
                return;

            activeBorder = border;
            int dayId = booth.day.id;
            if (GiveBackActionManager.IsAwaitingNextTraveler || completedDayId == dayId)
            {
                // Keep retrying from the normal day-start registration pass.
                // Native/manual document returns do not set the give-back
                // manager's waiting flag, but native readiness still tells us
                // that Call next traveller should be available.
                RegisterNextTraveller(booth);
                return;
            }
            if (registeredDayId == dayId)
                return;

            if (WebsocketConnection.Instance == null)
            {
                Plugin.Log.LogWarning("Start day action could not be registered: websocket connection is unavailable.");
                return;
            }

            Unregister();
            var action = new StartDayAction(booth, border);
            NeuroActionHandler.RegisterActions(action);
            registeredAction = action;
            registeredDayId = dayId;
            registeredNextTraveller = false;
            Plugin.Log.LogInfo($"Registered player action '{action.Name}': Call next person to the checkpoint");
            ClockActionManager.Register(booth);
        }

        public static void RegisterNextTraveller(Game::play.day.booth.Booth booth)
        {
            if (ActionSuspension.IsSuspended || booth?.day == null ||
                (!GiveBackActionManager.IsAwaitingNextTraveler &&
                 completedDayId != booth.day.id))
                return;

            var border = activeBorder;
            if (border?.booth == null || border.booth.Pointer != booth.Pointer ||
                border.booth.day?.id != booth.day.id || border.outerBoothButton == null ||
                !border.outerBoothButton.buttonVisible || !booth.get_readyForNextTraveler())
                return;

            if (registeredAction != null && registeredNextTraveller &&
                registeredDayId == booth.day.id)
                return;

            if (WebsocketConnection.Instance == null)
                return;

            Unregister();
            completedDayId = booth.day.id;
            var action = new StartDayAction(booth, border, true);
            NeuroActionHandler.RegisterActions(action);
            registeredAction = action;
            registeredDayId = booth.day.id;
            registeredNextTraveller = true;
            Plugin.Log.LogInfo($"Registered player action '{action.Name}': Call next person to the checkpoint");
        }

        public static void Suspend()
        {
            Unregister();
        }

        public static void Resume()
        {
            if (activeBorder?.booth?.day == null)
                return;

            if (GiveBackActionManager.IsAwaitingNextTraveler)
                RegisterNextTraveller(activeBorder.booth);
            else
                Register(activeBorder.booth, activeBorder);
        }

        public static void Complete(int dayId)
        {
            completedDayId = dayId;
            Unregister();
            Plugin.Log.LogInfo("Start day action completed and unregistered.");
        }

        public static void CompleteNextTraveller(int dayId)
        {
            completedDayId = dayId;
            if (GiveBackActionManager.IsTravellerFullyProcessed(dayId))
                nextTravellerCalledDayId = dayId;
            Unregister();
            Plugin.Log.LogInfo("Call next traveller action completed and unregistered.");
        }

        private static void Unregister()
        {
            if (registeredAction == null)
                return;

            if (WebsocketConnection.Instance != null)
                NeuroActionHandler.UnregisterActions(registeredAction);

            registeredAction = null;
            registeredDayId = -1;
            registeredNextTraveller = false;
        }
    }
}
