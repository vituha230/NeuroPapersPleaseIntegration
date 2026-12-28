extern alias Game;

using System;
using System.Collections.Generic;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes;
using NeuroSdk.Actions;
using NeuroSdk.Json;
using NeuroSdk.Websocket;

namespace PapersPleaseIntegration.Patches
{
    internal sealed class SearchAction : NeuroAction
    {
        private readonly Game::play.day.booth.Booth booth;

        public SearchAction(Game::play.day.booth.Booth booth)
        {
            this.booth = booth;
        }

        public override string Name => ActionNames.Normalize("Search");
        protected override string Description => "Use the native Search button.";
        protected override JsonSchema Schema => null;

        protected override ExecutionResult Validate(ActionJData actionData)
        {
            return SearchActionManager.CanSearch(booth)
                ? ExecutionResult.Success("Processing...")
                : ExecutionResult.Failure("Search is not currently available.");
        }

        protected override void Execute()
        {
            SearchActionManager.Start(booth);
        }
    }

    internal static class SearchActionManager
    {
        private static SearchAction registeredAction;
        private static int registeredDayId = -1;
        private static IntPtr registeredBoothPointer = IntPtr.Zero;
        private static IntPtr registeredButtonPointer = IntPtr.Zero;
        private static IntPtr registeredTravelerPointer = IntPtr.Zero;

        private static int observedDayId = -1;
        private static IntPtr observedTravelerPointer = IntPtr.Zero;
        private static bool searchRequested;
        private static IntPtr requestedTravelerPointer = IntPtr.Zero;
        private static readonly HashSet<IntPtr> announcedPhotoPapers = new();

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "update")]
        [HarmonyPostfix]
        private static void TrackSearch(Game::play.day.booth.Booth __instance)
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

            ResetIfNeeded(booth);
            TrackPhoto(booth);

            if (ActionSuspension.IsSuspended || searchRequested ||
                booth.introRevealTextEnt?.visible != false ||
                GiveBackActionManager.IsAwaitingNextTraveler || !CanSearch(booth))
            {
                Unregister();
                return;
            }

            var button = booth.searchButton;
            IntPtr travelerPointer = GetTravelerPointer(booth);
            if (registeredAction != null && registeredDayId == booth.day.id &&
                registeredBoothPointer == booth.Pointer &&
                registeredButtonPointer == button.Pointer &&
                registeredTravelerPointer == travelerPointer)
                return;

            Unregister();
            if (WebsocketConnection.Instance == null)
                return;

            registeredAction = new SearchAction(booth);
            NeuroActionHandler.RegisterActions(registeredAction);
            registeredDayId = booth.day.id;
            registeredBoothPointer = booth.Pointer;
            registeredButtonPointer = button.Pointer;
            registeredTravelerPointer = travelerPointer;
            Plugin.Log.LogInfo($"Registered player action '{registeredAction.Name}'.");
        }

        private static void ResetIfNeeded(Game::play.day.booth.Booth booth)
        {
            int dayId = booth.day.id;
            IntPtr travelerPointer = GetTravelerPointer(booth);
            if (observedDayId != dayId)
            {
                observedDayId = dayId;
                observedTravelerPointer = IntPtr.Zero;
                searchRequested = false;
                requestedTravelerPointer = IntPtr.Zero;
                announcedPhotoPapers.Clear();
                Unregister();
            }

            if (observedTravelerPointer != travelerPointer)
            {
                observedTravelerPointer = travelerPointer;
                announcedPhotoPapers.Clear();
                if (travelerPointer != IntPtr.Zero)
                {
                    searchRequested = false;
                    requestedTravelerPointer = IntPtr.Zero;
                }
                Unregister();
            }
        }

        internal static bool CanSearch(Game::play.day.booth.Booth booth)
        {
            if (booth?.day == null || searchRequested ||
                ActionSuspension.IsSuspended ||
                GiveBackActionManager.IsAwaitingNextTraveler)
                return false;

            var traveler = GetTraveler(booth);
            var button = booth.searchButton;
            if (traveler == null || traveler.detained || button == null)
                return false;

            try
            {
                // Search uses the same DropButton mechanism as Fingerprint and
                // Detain. The native enabled/dropped state is the availability
                // signal produced by Op_ENABLEBUTTON/Search.
                return button.get_enabled() && button.get_dropped() &&
                    !button.autoIsAnimating();
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Search availability check failed: {ex.Message}");
                return false;
            }
        }

        internal static void Start(Game::play.day.booth.Booth booth)
        {
            if (!CanSearch(booth))
                return;

            var button = booth.searchButton;
            searchRequested = true;
            requestedTravelerPointer = GetTravelerPointer(booth);
            Unregister();

            try
            {
                if (booth.dropRemote != null)
                    booth.dropRemote.onDropButtonClick(button);
                else
                    booth.dropButton_onClick(button);

                Plugin.Log.LogInfo(
                    $"Search invoked through the native button callback; day={booth.day.id}; " +
                    $"travelerPointer={requestedTravelerPointer}.");
            }
            catch (Exception ex)
            {
                // Let the player retry if the native callback could not be invoked.
                searchRequested = false;
                requestedTravelerPointer = IntPtr.Zero;
                Plugin.Log.LogWarning($"Could not invoke the native Search button: {ex}");
            }
        }

        private static void TrackPhoto(Game::play.day.booth.Booth booth)
        {
            var photo = FindPaper(booth, "Photo");
            if (photo == null || announcedPhotoPapers.Contains(photo.Pointer) ||
                !IsCounterReady(photo))
                return;

            string context = PhotoActionManager.GetPhotoscanContext(booth, photo);
            if (string.IsNullOrWhiteSpace(context))
                return;

            announcedPhotoPapers.Add(photo.Pointer);
            Plugin.Log.LogInfo(
                $"Photoscan context sent; day={booth.day.id}; paper={photo.idWithIndex}.");
            NeuroContext.Support(context, false);
        }

        private static Game::play.day.booth.Paper FindPaper(
            Game::play.day.booth.Booth booth, string id)
        {
            var node = booth?.papers?.h;
            for (int i = 0; node != null && i < 40; i++)
            {
                try
                {
                    var paper = ((Il2CppObjectBase)node.item).Cast<Game::play.day.booth.Paper>();
                    if (string.Equals(paper.def?.id, id, StringComparison.OrdinalIgnoreCase))
                        return paper;
                }
                catch (Exception)
                {
                }
                node = node.next;
            }
            return null;
        }

        private static bool IsCounterReady(Game::play.day.booth.Paper paper)
        {
            var item = paper?.deskItem;
            return item != null && item.visible &&
                item.state == Game::data.DeskItemState.NORMAL;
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
            if (registeredAction != null && WebsocketConnection.Instance != null)
                NeuroActionHandler.UnregisterActions(registeredAction);

            registeredAction = null;
            registeredDayId = -1;
            registeredBoothPointer = IntPtr.Zero;
            registeredButtonPointer = IntPtr.Zero;
            registeredTravelerPointer = IntPtr.Zero;
        }
    }
}
