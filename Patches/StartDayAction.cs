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

        public StartDayAction(Game::play.day.booth.Booth booth,
            Game::play.day.border.Border border, bool nextTraveller = false)
        {
            this.booth = booth;
            this.border = border;
            this.nextTraveller = nextTraveller;
        }

        public override string Name => nextTraveller ? "Call next traveller" : "Start day";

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
    }

    internal static class StartDayActionManager
    {
        private static StartDayAction registeredAction;
        private static int registeredDayId = -1;
        private static int completedDayId = -1;
        private static bool registeredNextTraveller;
        private static Game::play.day.border.Border activeBorder;

        [HarmonyPatch(typeof(Game::play.day.border.Border), "update")]
        [HarmonyPostfix]
        private static void TrackBorder(Game::play.day.border.Border __instance)
        {
            if (__instance?.booth?.day != null)
                activeBorder = __instance;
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
                border?.outerBoothButton == null ||
                GiveBackActionManager.IsAwaitingNextTraveler || registeredNextTraveller)
                return;

            activeBorder = border;
            int dayId = booth.day.id;
            if (completedDayId == dayId || registeredDayId == dayId)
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
                !GiveBackActionManager.IsAwaitingNextTraveler)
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
