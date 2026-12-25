extern alias Game;

using System;
using HarmonyLib;
using NeuroSdk.Actions;
using NeuroSdk.Json;
using NeuroSdk.Websocket;

namespace PapersPleaseIntegration.Patches
{
    internal sealed class ClockAction : NeuroAction
    {
        private readonly Game::play.day.booth.Booth booth;

        public ClockAction(Game::play.day.booth.Booth booth)
        {
            this.booth = booth;
        }

        public override string Name => "Check clock";

        protected override string Description => "Get the current game time and date";

        protected override JsonSchema Schema => null;

        protected override ExecutionResult Validate(ActionJData actionData)
        {
            string result = NeuroContext.GetClockText(booth);
            return result == null
                ? ExecutionResult.Failure("Current game time and date are unavailable.")
                : ExecutionResult.Success(result);
        }

        protected override void Execute()
        {
            // NeuroSDK sends the validation result as the action result.
        }
    }

    internal static class ClockActionManager
    {
        private static ClockAction registeredAction;
        private static Game::play.day.booth.Booth activeBooth;
        private static int registeredDayId = -1;
        private static IntPtr registeredBoothPointer = IntPtr.Zero;
        private static bool enabled;
        private static int observedDayId = -1;

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "update")]
        [HarmonyPostfix]
        private static void TrackClock(Game::play.day.booth.Booth __instance)
        {
            Track(__instance);
        }

        private static void Track(Game::play.day.booth.Booth booth)
        {
            if (booth?.day == null)
            {
                Reset();
                return;
            }

            if (observedDayId != booth.day.id)
            {
                observedDayId = booth.day.id;
                enabled = false;
                Unregister();
            }

            activeBooth = booth;
            if (enabled)
                RegisterIfPossible(booth);
        }

        public static void Register(Game::play.day.booth.Booth booth)
        {
            if (booth?.day == null)
                return;

            observedDayId = booth.day.id;
            activeBooth = booth;
            enabled = true;
            RegisterIfPossible(booth);
        }

        private static void RegisterIfPossible(Game::play.day.booth.Booth booth)
        {
            if (!enabled || ActionSuspension.IsSuspended || booth?.day == null ||
                booth.get_boothEnv() == null || booth.consoleEnt == null)
                return;

            if (registeredAction != null && registeredDayId == booth.day.id &&
                registeredBoothPointer == booth.Pointer)
                return;

            Unregister();
            if (WebsocketConnection.Instance == null)
                return;

            registeredAction = new ClockAction(booth);
            NeuroActionHandler.RegisterActions(registeredAction);
            registeredDayId = booth.day.id;
            registeredBoothPointer = booth.Pointer;
            Plugin.Log.LogInfo($"Registered player action '{registeredAction.Name}': current game time and date");
        }

        public static void Suspend()
        {
            Unregister();
        }

        public static void Reset()
        {
            enabled = false;
            observedDayId = -1;
            activeBooth = null;
            Unregister();
        }

        public static void Resume()
        {
            if (enabled && activeBooth != null)
                RegisterIfPossible(activeBooth);
        }

        private static void Unregister()
        {
            if (registeredAction != null && WebsocketConnection.Instance != null)
                NeuroActionHandler.UnregisterActions(registeredAction);

            registeredAction = null;
            registeredDayId = -1;
            registeredBoothPointer = IntPtr.Zero;
        }
    }
}
