extern alias Game;

using System;
using System.Collections;
using System.Collections.Generic;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes;
using NeuroSdk.Actions;
using NeuroSdk.Json;
using NeuroSdk.Websocket;
using UnityEngine;

namespace PapersPleaseIntegration.Patches
{
    internal sealed class BusinessCardAction : NeuroAction
    {
        private readonly Game::play.day.booth.Booth booth;

        public BusinessCardAction(Game::play.day.booth.Booth booth)
        {
            this.booth = booth;
        }

        public override string Name => "give business card to traveller";
        protected override string Description => "Return one business card to the current traveller.";
        protected override JsonSchema Schema => null;

        protected override ExecutionResult Validate(ActionJData actionData)
        {
            return BusinessCardActionManager.CanGiveBack(booth)
                ? ExecutionResult.Success("Processing...")
                : ExecutionResult.Failure("No business card is currently available to give.");
        }

        protected override void Execute()
        {
            BusinessCardActionManager.Start(booth);
        }
    }

    internal static class BusinessCardActionManager
    {
        private static BusinessCardAction registeredAction;
        private static int observedDayId = -1;
        private static IntPtr observedTravelerPointer;
        private static bool busy;
        private static int busyDayId = -1;
        private static IntPtr busyPaperPointer;
        private static bool departurePending;
        private static int departureDayId = -1;
        private static IntPtr departureTravelerPointer;
        private static bool returnRequested;
        private static bool returnBusy;
        private static int returnDayId = -1;
        private static int returnSequenceId;

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "update")]
        [HarmonyPostfix]
        private static void TrackBusinessCards(Game::play.day.booth.Booth __instance)
        {
            Track(__instance);
        }

        [HarmonyPatch(typeof(Game::play.day.border.Border), "outerBoothButton_onClick")]
        [HarmonyPrefix]
        private static void ReturnBusinessCardsBeforeNextTraveller(
            Game::play.day.border.Border __instance)
        {
            var booth = __instance?.booth;
            if (booth?.day == null)
                return;

            // The initial Start day action invokes this same native callback.
            // Only return cards for a next-traveller click, never the initial
            // day-start click while the cards are still on the desk.
            if (!GiveBackActionManager.IsTravellerFullyProcessed(booth.day.id) &&
                !StartDayActionManager.IsDayStarted(booth.day.id))
                return;

            RequestCounterReturn(booth);
        }

        internal static bool IsBusinessCardId(string id)
        {
            return !string.IsNullOrWhiteSpace(id) &&
                (id.StartsWith("BizCard", StringComparison.OrdinalIgnoreCase) ||
                 id.StartsWith("BusinessCard", StringComparison.OrdinalIgnoreCase));
        }

        internal static bool IsBusinessCardPaper(Game::play.day.booth.Paper paper)
        {
            return paper != null &&
                (IsBusinessCardId(paper.def?.id) || IsBusinessCardId(paper.idWithIndex));
        }

        private static void Track(Game::play.day.booth.Booth booth)
        {
            if (booth?.day == null)
            {
                ClearDeparture();
                Reset();
                return;
            }

            int dayId = booth.day.id;
            IntPtr travelerPointer = GetTravelerPointer(booth);
            if (departurePending && departureDayId != dayId)
                ClearDeparture();
            if (departurePending)
            {
                bool newTraveler = travelerPointer != IntPtr.Zero &&
                    (departureTravelerPointer == IntPtr.Zero ||
                     travelerPointer != departureTravelerPointer);
                if (newTraveler)
                    ClearDeparture();
                else
                {
                    Unregister();
                    return;
                }
            }

            bool dayChanged = observedDayId != dayId;
            bool travelerChanged = travelerPointer != IntPtr.Zero &&
                observedTravelerPointer != travelerPointer;
            if (dayChanged || travelerChanged)
            {
                Unregister();
                if (dayChanged)
                    ResetCounterReturn();
                observedDayId = dayId;
                observedTravelerPointer = travelerPointer;
            }

            var traveler = booth.engine?.env?.traveler ?? booth.travelerEnt?.traveler;
            if (ActionSuspension.IsSuspended || departurePending ||
                booth.travelerEnt == null || traveler == null)
            {
                Unregister();
                return;
            }

            var cards = FindBusinessCards(booth);
            if (cards.Count == 0)
            {
                // This also covers the last native give callback before the
                // paper has been removed from the booth's linked list.
                Unregister();
                return;
            }

            // Keep the one action registered while a card is being returned.
            // It will return the next remaining card on the next invocation.
            if (busy || returnRequested || returnBusy)
                return;
            if (WebsocketConnection.Instance == null || registeredAction != null)
                return;

            registeredAction = new BusinessCardAction(booth);
            NeuroActionHandler.RegisterActions(registeredAction);
            Plugin.Log.LogInfo(
                $"Registered player action '{registeredAction.Name}'; businessCards={cards.Count}; day={dayId}.");
        }

        private static List<Game::play.day.booth.Paper> FindBusinessCards(
            Game::play.day.booth.Booth booth)
        {
            var cards = new List<Game::play.day.booth.Paper>();
            var node = booth?.papers?.h;
            for (int i = 0; node != null && i < 40; i++)
            {
                try
                {
                    var paper = ((Il2CppObjectBase)node.item)
                        .Cast<Game::play.day.booth.Paper>();
                    if (IsBusinessCardPaper(paper) && paper.deskItem != null &&
                        !paper.deskItem.get_wasGiven())
                        cards.Add(paper);
                }
                catch (Exception)
                {
                }
                node = node.next;
            }
            return cards;
        }

        private static Game::play.day.booth.Paper FindReadyCard(
            Game::play.day.booth.Booth booth)
        {
            foreach (var paper in FindBusinessCards(booth))
            {
                var item = paper.deskItem;
                if (item == null || !item.visible ||
                    item.state != Game::data.DeskItemState.NORMAL)
                    continue;
                try
                {
                    if (item.dragging || item.get_isGiving() || item.get_isHiding() ||
                        item.autoIsAnimating() || item.get_wasGiven())
                        continue;
                    return paper;
                }
                catch (Exception)
                {
                }
            }
            return null;
        }

        private static bool CanUseAction(Game::play.day.booth.Booth booth)
        {
            if (booth?.day == null || busy || returnRequested || returnBusy ||
                departurePending || ActionSuspension.IsSuspended ||
                booth.travelerEnt == null)
                return false;
            var traveler = booth.engine?.env?.traveler ?? booth.travelerEnt?.traveler;
            if (traveler == null || DocumentActionManager.IsDragInProgress ||
                GiveBackActionManager.IsBusy)
                return false;
            return true;
        }

        internal static bool CanGiveBack(Game::play.day.booth.Booth booth)
        {
            return CanUseAction(booth) && FindReadyCard(booth) != null;
        }

        internal static void Start(Game::play.day.booth.Booth booth)
        {
            if (!CanUseAction(booth))
                return;
            var paper = FindReadyCard(booth);
            if (paper == null)
                return;

            busy = true;
            busyDayId = booth.day.id;
            busyPaperPointer = paper.Pointer;
            try
            {
                if (MainThreadUtil.Instance == null)
                    MainThreadUtil.Setup();
                MainThreadUtil.Instance.StartCoroutine(GiveBackRoutine(booth, paper));
                Plugin.Log.LogInfo(
                    $"Business card give-back started; paper={paper.idWithIndex}; day={busyDayId}.");
            }
            catch (Exception ex)
            {
                ClearBusy();
                Plugin.Log.LogWarning($"Could not start the business card give-back: {ex.Message}");
            }
        }

        private static IEnumerator GiveBackRoutine(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper)
        {
            try
            {
                var routine = GiveBackActionManager.GiveBackDocument(booth, paper, true);
                while (true)
                {
                    object current;
                    bool moved;
                    try
                    {
                        moved = routine.MoveNext();
                        current = moved ? routine.Current : null;
                    }
                    catch (Exception ex)
                    {
                        Plugin.Log.LogWarning($"Business card give-back failed: {ex}");
                        break;
                    }
                    if (!moved)
                        break;
                    yield return current;
                }
                (routine as IDisposable)?.Dispose();

                var item = paper.deskItem;
                bool given = item == null || item.get_wasGiven() ||
                    !IsPaperInBooth(booth, paper);
                if (given)
                {
                    NeuroContext.Support("Gave business card to traveller", false);
                    Plugin.Log.LogInfo(
                        $"Business card give-back confirmed; paper={paper.idWithIndex}; day={busyDayId}.");
                }
                else
                {
                    Plugin.Log.LogWarning(
                        $"Business card give-back did not confirm the return; paper={paper.idWithIndex}.");
                }
            }
            finally
            {
                ClearBusy();
            }
        }

        private static void RequestCounterReturn(Game::play.day.booth.Booth booth)
        {
            if (booth?.day == null || ActionSuspension.IsSuspended ||
                returnRequested || returnBusy)
                return;

            var cards = FindBusinessCards(booth);
            if (cards.Count == 0)
                return;

            var paperPointers = new List<IntPtr>();
            foreach (var card in cards)
                paperPointers.Add(card.Pointer);

            returnRequested = true;
            returnBusy = true;
            returnDayId = booth.day.id;
            returnSequenceId++;
            int currentSequence = returnSequenceId;
            try
            {
                if (MainThreadUtil.Instance == null)
                    MainThreadUtil.Setup();
                MainThreadUtil.Instance.StartCoroutine(
                    ReturnCounterRoutine(booth, paperPointers, currentSequence));
                Plugin.Log.LogInfo(
                    $"Business card counter return requested for next traveller; " +
                    $"cards={paperPointers.Count}; day={returnDayId}.");
            }
            catch (Exception ex)
            {
                returnRequested = false;
                returnBusy = false;
                returnDayId = -1;
                Plugin.Log.LogWarning(
                    $"Business card counter return could not start: {ex.Message}");
            }
        }

        private static IEnumerator ReturnCounterRoutine(
            Game::play.day.booth.Booth booth, List<IntPtr> paperPointers,
            int currentSequence)
        {
            try
            {
                // Let the native megaphone callback finish this frame before
                // moving any cards. Native give callbacks are not used here.
                yield return null;

                while (DocumentActionManager.IsDragInProgress || busy ||
                       GiveBackActionManager.IsBusy || EzicActionManager.IsBusy ||
                       EzicCodeKeyActionManager.IsBusy ||
                       DocumentActionManager.IsBrothelHelpReturnBusy)
                {
                    if (ActionSuspension.IsSuspended || booth?.day == null ||
                        booth.day.id != returnDayId ||
                        currentSequence != returnSequenceId)
                        yield break;
                    yield return null;
                }

                foreach (IntPtr paperPointer in paperPointers)
                {
                    if (ActionSuspension.IsSuspended || booth?.day == null ||
                        booth.day.id != returnDayId ||
                        currentSequence != returnSequenceId)
                        yield break;

                    var paper = FindBusinessCards(booth)
                        .Find(candidate => candidate.Pointer == paperPointer);
                    var item = paper?.deskItem;
                    if (paper == null || item == null)
                        continue;

                    // OUTER is the native counter placement; MOUNT/FILER are
                    // storage placements. Only desk/inspection cards need a
                    // return drag. Never invoke deskItem_onGiven for these.
                    if (item.placement != Game::data.DeskItemPlacement.INNER)
                    {
                        Plugin.Log.LogInfo(
                            $"Business card {paper.idWithIndex} is already on the counter " +
                            $"or in storage; placement={item.placement}.");
                        continue;
                    }
                    if (!item.visible || item.state != Game::data.DeskItemState.NORMAL ||
                        item.dragging || item.get_isGiving() || item.get_isHiding() ||
                        item.autoIsAnimating() || item.get_wasGiven())
                        continue;

                    // Wait again before every card so another next-traveller
                    // return cannot overlap this sequential routine.
                    while (DocumentActionManager.IsDragInProgress || busy ||
                           GiveBackActionManager.IsBusy || EzicActionManager.IsBusy ||
                           EzicCodeKeyActionManager.IsBusy ||
                           DocumentActionManager.IsBrothelHelpReturnBusy)
                    {
                        if (ActionSuspension.IsSuspended || booth?.day == null ||
                            booth.day.id != returnDayId ||
                            currentSequence != returnSequenceId)
                            yield break;
                        yield return null;
                    }

                    var start = item.autoUnclippedCenter() ?? item.worldPos();
                    var target = DocumentActionManager.GetNextTravellerCounterTarget();
                    if (start == null || target == null)
                    {
                        Plugin.Log.LogWarning(
                            $"Business card counter-return geometry unavailable for {paper.idWithIndex}.");
                        continue;
                    }
                    if (System.Math.Abs(start.x - target.x) < 0.5 &&
                        System.Math.Abs(start.y - target.y) < 0.5)
                    {
                        Plugin.Log.LogInfo(
                            $"Business card {paper.idWithIndex} is already at the shared counter position.");
                        continue;
                    }

                    Plugin.Log.LogInfo(
                        $"Business card counter return: paper={paper.idWithIndex}; " +
                        $"pointer={paper.Pointer}; itemPos={Point(item.dragCurStagePos)}; " +
                        $"itemWorld={Point(item.worldPos())}; itemCenter={Point(start)}; " +
                        $"target={Point(target)}; placement={item.placement}.");
                    var dragRoutine = DocumentActionManager.DragWithNativeReact(item, start, target);
                    bool dragFailed = false;
                    try
                    {
                        while (true)
                        {
                            object current;
                            bool moved;
                            try
                            {
                                moved = dragRoutine.MoveNext();
                                current = moved ? dragRoutine.Current : null;
                            }
                            catch (Exception ex)
                            {
                                Plugin.Log.LogWarning(
                                    $"Business card counter-return drag failed: {ex.Message}");
                                dragFailed = true;
                                break;
                            }
                            if (!moved)
                                break;
                            yield return current;
                        }
                    }
                    finally
                    {
                        (dragRoutine as IDisposable)?.Dispose();
                    }

                    if (dragFailed || !DocumentActionManager.nativeDragSucceeded)
                        Plugin.Log.LogWarning(
                            $"Business card {paper.idWithIndex} could not be returned to the counter.");
                    else
                        Plugin.Log.LogInfo(
                            $"Business card {paper.idWithIndex} returned to the shared counter position.");

                    yield return new WaitForSecondsRealtime(0.25f);
                }
            }
            finally
            {
                if (currentSequence == returnSequenceId)
                {
                    returnRequested = false;
                    returnBusy = false;
                    returnDayId = -1;
                }
            }
        }

        private static string Point(Game::app.vis.PointData point)
        {
            return point == null ? "null" : $"{point.x},{point.y}";
        }

        private static void ResetCounterReturn()
        {
            if (returnRequested || returnBusy)
                returnSequenceId++;
            returnRequested = false;
            returnBusy = false;
            returnDayId = -1;
        }

        private static bool IsPaperInBooth(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper)
        {
            if (booth?.papers == null || paper == null)
                return false;
            var node = booth.papers.h;
            for (int i = 0; node != null && i < 40; i++)
            {
                try
                {
                    var current = ((Il2CppObjectBase)node.item)
                        .Cast<Game::play.day.booth.Paper>();
                    if (current != null && current.Pointer == paper.Pointer)
                        return true;
                }
                catch (Exception)
                {
                }
                node = node.next;
            }
            return false;
        }

        private static IntPtr GetTravelerPointer(Game::play.day.booth.Booth booth)
        {
            IntPtr pointer = booth?.engine?.env?.traveler?.Pointer ?? IntPtr.Zero;
            if (pointer == IntPtr.Zero)
                pointer = booth?.travelerEnt?.traveler?.Pointer ?? IntPtr.Zero;
            if (pointer == IntPtr.Zero)
                pointer = booth?.travelerEnt?.Pointer ?? IntPtr.Zero;
            return pointer;
        }

        private static void ClearBusy()
        {
            busy = false;
            busyDayId = -1;
            busyPaperPointer = IntPtr.Zero;
        }

        internal static void NotifyTravelerLeft(Game::play.day.booth.Booth booth)
        {
            bool hadAction = registeredAction != null;
            Unregister();
            if (booth?.day == null)
            {
                ClearDeparture();
                return;
            }

            departurePending = true;
            departureDayId = booth.day.id;
            departureTravelerPointer = observedTravelerPointer;
            if (departureTravelerPointer == IntPtr.Zero)
                departureTravelerPointer = GetTravelerPointer(booth);
            if (hadAction)
                Plugin.Log.LogInfo("Business card action unregistered after native traveler leave.");
        }

        internal static void NotifyNewTraveler()
        {
            Unregister();
            ClearDeparture();
            // Force the next update to re-evaluate the native traveller even
            // if the engine reused its object pointer.
            observedTravelerPointer = IntPtr.Zero;
        }

        private static void ClearDeparture()
        {
            departurePending = false;
            departureDayId = -1;
            departureTravelerPointer = IntPtr.Zero;
        }

        private static void Reset()
        {
            Unregister();
            ResetCounterReturn();
            observedDayId = -1;
            observedTravelerPointer = IntPtr.Zero;
            // Preserve departurePending when a native completion/reset path
            // runs immediately after the leave callback.
        }

        private static void Unregister()
        {
            if (registeredAction == null)
                return;
            if (WebsocketConnection.Instance != null)
                NeuroActionHandler.UnregisterActions(registeredAction);
            registeredAction = null;
        }

        public static void Suspend()
        {
            Unregister();
        }
    }
}
