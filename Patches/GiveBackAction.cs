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
    internal sealed class GiveBackAction : NeuroAction
    {
        private readonly Game::play.day.booth.Booth booth;

        public GiveBackAction(Game::play.day.booth.Booth booth)
        {
            this.booth = booth;
        }

        public override string Name => ActionNames.Normalize("Give back all documents");
        protected override string Description => "Return all traveler documents to the traveler, so they can leave";
        protected override JsonSchema Schema => null;

        protected override ExecutionResult Validate(ActionJData actionData)
        {
            return ExecutionResult.Success("Processing...");
        }

        protected override void Execute()
        {
            GiveBackActionManager.Start(booth);
        }
    }

    internal static class GiveBackActionManager
    {
        private static GiveBackAction registeredAction;
        private static int registeredDayId = -1;
        private static IntPtr registeredTravelerPointer;
        private static bool busy;
        private static bool awaitingNextTraveler;
        private static int awaitingDayId = -1;
        private static IntPtr awaitingTravelerPointer;
        private static bool walkContextApproved;
        private static bool walkContextPending;
        private static bool walkContextObserved;
        private static bool giveBackContextSent;
        private static int walkContextDayId = -1;
        private static IntPtr walkContextTravelerPointer;
        private static string walkContextLeaveDirection;
        private static readonly HashSet<IntPtr> awaitingDocumentPointers = new();
        private static int trackedTravelerDayId = -1;
        private static IntPtr trackedTravelerPointer;
        private static bool trackedTravelerHasDocuments;
        private static bool noDocumentTraveller;
        private static Game::app.vis.PointData lastGiveBackTravelerCenter;
        private static int lastGiveBackTargetDayId = -1;

        public static bool IsAwaitingNextTraveler => awaitingNextTraveler;
        internal static bool IsBusy => busy;

        internal static bool IsTravellerFullyProcessed(int dayId)
        {
            return awaitingNextTraveler && awaitingDayId == dayId;
        }

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "update")]
        [HarmonyPostfix]
        private static void TrackGiveBack(Game::play.day.booth.Booth __instance)
        {
            Track(__instance);
        }

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "deskItem_onGiven")]
        [HarmonyPostfix]
        private static void TrackNativeGiveBack(Game::play.day.booth.Booth __instance,
            Game::play.day.booth.DeskItem __0)
        {
            RememberGiveBackTravelerCenter(__instance, __0);
        }

        [HarmonyPatch(typeof(Game::play.day.border.Border), "booth_onTravelerLeaves")]
        [HarmonyPostfix]
        private static void TrackTravelerLeaves(Game::play.day.border.Border __instance,
            string __0)
        {
            TravelerLeft(__instance?.booth, __0);
        }

        internal static void TravelerLeft(Game::play.day.booth.Booth booth,
            string leaveDirection)
        {
            // Investigator papers can be removed while the Ezic key/grid stay
            // on the desk. Explicitly retire all investigator actions on the
            // native leave callback, before any completion/reset path runs.
            InvestigatorActionManager.NotifyTravelerLeft(booth);
            BusinessCardActionManager.NotifyTravelerLeft(booth);
            if (booth?.day == null)
                return;

            SpeechContextPatch.NotifyTravelerLeft(booth);
            Plugin.Log.LogInfo(
                $"Native traveler leave callback: day={booth.day.id}; documents={GetDocuments(booth).Count}; " +
                $"awaitingNext={awaitingNextTraveler}; walkPending={walkContextPending}; noDocument={noDocumentTraveller}.");

            if (!walkContextPending)
            {
                if (!awaitingNextTraveler &&
                    (noDocumentTraveller || SpeechContextPatch.IsPrisonGuardArrival(booth) ||
                     SpeechContextPatch.IsOfficerArrival(booth) ||
                     SpeechContextPatch.IsInvestigatorArrival(booth) ||
                     SpeechContextPatch.IsEzicAgentArrival(booth)))
                    CompleteNoDocumentTraveler(booth, leaveDirection);
                return;
            }
            if (walkContextDayId != booth.day.id)
            {
                ClearWalkContext();
                return;
            }

            IntPtr currentTravelerPointer = booth.travelerEnt?.Pointer ?? IntPtr.Zero;
            if (walkContextTravelerPointer != IntPtr.Zero &&
                currentTravelerPointer != IntPtr.Zero &&
                currentTravelerPointer != walkContextTravelerPointer)
            {
                ClearWalkContext();
                return;
            }

            // The native exit can begin during the last drag wait. Remember
            // it, but keep the context order: give-back first, walking second.
            walkContextObserved = true;
            walkContextLeaveDirection = leaveDirection;
            SendPendingWalkContext(booth);
        }

        private static void SendPendingWalkContext(Game::play.day.booth.Booth booth)
        {
            if (!walkContextPending || !walkContextObserved || !giveBackContextSent)
                return;

            string speaker = SpeechContextPatch.GetDepartureSpeakerName(booth);
            string context = walkContextApproved
                ? speaker + " walks through"
                : speaker + " walks away";
            // Denied departures must wake Neuro; approved walk-throughs stay silent.
            NeuroContext.Support(context, silent: walkContextApproved);
            Plugin.Log.LogInfo(
                $"Traveller leave context: {context}; approval={(walkContextApproved ? "approved" : "denied")}; " +
                $"nativeLeaveDirection={walkContextLeaveDirection}; travelerPointer={walkContextTravelerPointer}.");
            ClearWalkContext();
        }

        private static void ClearWalkContext()
        {
            walkContextPending = false;
            walkContextObserved = false;
            walkContextTravelerPointer = IntPtr.Zero;
            walkContextLeaveDirection = null;
        }

        private static void Track(Game::play.day.booth.Booth booth)
        {
            if (ActionSuspension.IsSuspended)
                return;

            if (booth?.day == null)
                return;

            if (walkContextPending && walkContextDayId != booth.day.id)
                ClearWalkContext();

            if (awaitingNextTraveler && awaitingDayId != booth.day.id)
            {
                awaitingNextTraveler = false;
                awaitingDayId = -1;
                awaitingTravelerPointer = IntPtr.Zero;
                awaitingDocumentPointers.Clear();
                StartDayActionManager.CancelNextTraveller();
            }

            var documents = GetDocuments(booth);
            IntPtr travelerPointer = booth.travelerEnt?.Pointer ?? IntPtr.Zero;
            TrackNoDocumentTraveller(booth, documents);

            bool allDocumentsGiven = AreAllDocumentsReturned(documents);
            if (allDocumentsGiven && trackedTravelerHasDocuments)
                SpeechLogActionManager.RequestReturnToCounter(booth);

            if (awaitingNextTraveler)
            {
                if (IsNewTraveler(booth, travelerPointer, documents))
                {
                    awaitingNextTraveler = false;
                    awaitingDayId = -1;
                    awaitingTravelerPointer = IntPtr.Zero;
                    awaitingDocumentPointers.Clear();
                    ClearWalkContext();
                    StartDayActionManager.CancelNextTraveller();
                    Plugin.Log.LogInfo("New traveler arrived; document actions can be registered again.");
                }
                else
                {
                    TryRegisterNextTraveller(booth);
                    return;
                }
            }

            bool registeredForCurrentTraveler = registeredAction != null &&
                registeredDayId == booth.day.id &&
                registeredTravelerPointer == travelerPointer;
            if (registeredForCurrentTraveler && booth.travelerEnt != null)
            {
                // Removing the decided passport or adding another paper must
                // not remove the retry action while documents remain.
                if (busy || !allDocumentsGiven)
                    return;

                // Manual native returns do not run CompleteTraveler, so clean
                // up the action once every current document is returned.
                Unregister();
                return;
            }

            if (booth.travelerEnt == null || documents.Count == 0)
            {
                Unregister();
                return;
            }

            // The passport's engine approval is the source of truth. Manual
            // stamping and mod stamping both become eligible here.
            if (!CanGiveBack(booth, documents))
            {
                Unregister();
                return;
            }

            if (registeredAction != null && registeredDayId == booth.day.id &&
                registeredTravelerPointer == travelerPointer)
                return;

            Unregister();
            if (WebsocketConnection.Instance == null)
                return;

            registeredAction = new GiveBackAction(booth);
            NeuroActionHandler.RegisterActions(registeredAction);
            registeredDayId = booth.day.id;
            registeredTravelerPointer = travelerPointer;
            Plugin.Log.LogInfo($"Registered player action '{registeredAction.Name}' after passport approval/denial.");
        }

        private static void TrackNoDocumentTraveller(Game::play.day.booth.Booth booth,
            List<Game::play.day.booth.Paper> documents)
        {
            int dayId = booth.day.id;
            if (trackedTravelerDayId != dayId)
            {
                trackedTravelerDayId = dayId;
                trackedTravelerPointer = IntPtr.Zero;
                trackedTravelerHasDocuments = false;
                noDocumentTraveller = false;
            }

            // The native traveler data object changes when a new person
            // arrives, even though TravelerEnt itself is reused. A zero pointer
            // during the exit transition must not be mistaken for an arrival.
            IntPtr pointer = GetTravelerDataPointer(booth);
            if (pointer == IntPtr.Zero)
                return;

            if (trackedTravelerPointer != pointer)
            {
                trackedTravelerPointer = pointer;
                trackedTravelerHasDocuments = false;
                noDocumentTraveller = false;
            }

            if (documents.Count > 0)
            {
                trackedTravelerHasDocuments = true;
                noDocumentTraveller = false;
            }
            else if (!trackedTravelerHasDocuments)
            {
                noDocumentTraveller = true;
            }
        }

        private static bool AreAllDocumentsReturned(
            List<Game::play.day.booth.Paper> documents)
        {
            // This is the current booth paper list. A paper still present with
            // no desk item may still be revealing, so do not mistake it for a
            // returned document. Native give-back normally removes the paper;
            // wasGiven covers the case where it remains in the list.
            foreach (var paper in documents)
            {
                if (paper == null)
                    continue;
                var item = paper.deskItem;
                if (item == null || !item.get_wasGiven())
                    return false;
            }
            return true;
        }

        private static bool CanGiveBack(Game::play.day.booth.Booth booth,
            List<Game::play.day.booth.Paper> documents)
        {
            return FindDecidedVisaDocument(booth, documents) != null;
        }

        private static Game::play.day.booth.Paper FindDecidedVisaDocument(
            Game::play.day.booth.Booth booth, List<Game::play.day.booth.Paper> documents)
        {
            foreach (var paper in documents)
            {
                if (!StampActionManager.IsVisaDocument(paper))
                    continue;
                try
                {
                    var approval = booth.engine?.getPaperApproval(paper.idWithIndex);
                    if (approval != null && approval.isApprovedOrDenied())
                        return paper;
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning($"Give back eligibility check failed: {ex.Message}");
                }
            }
            return null;
        }

        private static Game::play.day.booth.Paper FindUndecidedVisaDocument(
            Game::play.day.booth.Booth booth, List<Game::play.day.booth.Paper> documents)
        {
            foreach (var paper in documents)
            {
                if (!StampActionManager.IsVisaDocument(paper))
                    continue;
                try
                {
                    var approval = booth.engine?.getPaperApproval(paper.idWithIndex);
                    if (approval == null || !approval.isApprovedOrDenied())
                        return paper;
                }
                catch (Exception)
                {
                }
            }
            return null;
        }

        private static bool IsPassportApproved(Game::play.day.booth.Booth booth,
            List<Game::play.day.booth.Paper> documents)
        {
            var passport = FindDecidedVisaDocument(booth, documents);
            if (passport == null)
                return false;

            try
            {
                return booth.engine?.getPaperApproval(passport.idWithIndex)?.isApproved() == true;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Could not read visa approval for walk context: {ex.Message}");
                return false;
            }
        }

        private static IntPtr GetTravelerDataPointer(Game::play.day.booth.Booth booth)
        {
            IntPtr pointer = booth?.engine?.env?.traveler?.Pointer ?? IntPtr.Zero;
            if (pointer == IntPtr.Zero)
                pointer = booth?.travelerEnt?.traveler?.Pointer ?? IntPtr.Zero;
            return pointer;
        }

        private static bool IsNewTraveler(Game::play.day.booth.Booth booth,
            IntPtr travelerPointer, List<Game::play.day.booth.Paper> documents)
        {
            IntPtr travelerDataPointer = GetTravelerDataPointer(booth);

            // A traveller with no documents still represents a new arrival.
            // Do not fall back to the reusable entity pointer here: it can
            // remain unchanged or be reused while the old traveler exits.
            if (documents.Count == 0)
                return travelerDataPointer != IntPtr.Zero &&
                    travelerDataPointer != awaitingTravelerPointer;

            IntPtr currentTravelerPointer = travelerDataPointer;
            if (currentTravelerPointer == IntPtr.Zero)
                currentTravelerPointer = travelerPointer;

            foreach (var paper in documents)
            {
                if (!awaitingDocumentPointers.Contains(paper.Pointer))
                    return true;
            }

            // Do not treat a leaving traveler as a new arrival while the old
            // documents are still present. A changed traveler is sufficient
            // only when the current passport has no recorded decision yet.
            if (currentTravelerPointer == IntPtr.Zero ||
                currentTravelerPointer == awaitingTravelerPointer)
                return false;

            return FindUndecidedVisaDocument(booth, documents) != null;
        }

        private static void TryRegisterNextTraveller(Game::play.day.booth.Booth booth)
        {
            if (!awaitingNextTraveler || booth?.day == null)
                return;

            try
            {
                StartDayActionManager.RegisterNextTraveller(booth);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Could not register Call next traveller: {ex.Message}");
            }
        }

        public static void Start(Game::play.day.booth.Booth booth)
        {
            var documents = GetDocuments(booth);
            if (ActionSuspension.IsSuspended || busy || booth?.travelerEnt == null ||
                EzicDecoderActionManager.IsBusy || DocumentActionManager.IsDragInProgress ||
                DocumentActionManager.IsInspectionBusy || StampActionManager.IsBusy || awaitingNextTraveler)
                return;

            bool canGiveBack = CanGiveBack(booth, documents);
            bool canRetry = registeredAction != null && booth?.day != null &&
                registeredDayId == booth.day.id &&
                registeredTravelerPointer == booth.travelerEnt.Pointer &&
                !AreAllDocumentsReturned(documents);
            if (!canGiveBack && !canRetry)
                return;

            walkContextApproved = IsPassportApproved(booth, documents);
            walkContextPending = true;
            walkContextObserved = false;
            giveBackContextSent = false;
            walkContextDayId = booth.day?.id ?? -1;
            walkContextTravelerPointer = booth.travelerEnt.Pointer;
            walkContextLeaveDirection = null;
            busy = true;
            Plugin.Log.LogInfo("Give back started; the context will be sent after the drag sequence.");
            if (MainThreadUtil.Instance == null)
                MainThreadUtil.Setup();
            MainThreadUtil.Instance.StartCoroutine(RunGiveBack(booth));
        }

        private static IEnumerator RunGiveBack(Game::play.day.booth.Booth booth)
        {
            var routine = GiveBack(booth);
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
                    Plugin.Log.LogWarning($"Give back action failed: {ex}");
                    break;
                }
                if (!moved)
                    break;
                yield return current;
            }
        }

        private static IEnumerator GiveBack(Game::play.day.booth.Booth booth)
        {
            try
            {
                var documents = GetDocuments(booth);
                var traveler = booth.travelerEnt;
                if (documents.Count == 0 || traveler == null)
                    yield break;

                foreach (var paper in documents)
                {
                    var documentRoutine = GiveBackDocument(booth, paper);
                    while (documentRoutine.MoveNext())
                        yield return documentRoutine.Current;
                }

                var remaining = GetDocuments(booth);
                bool allGiven = AreAllDocumentsReturned(remaining);
                if (!allGiven)
                {
                    // Give the native removal callback one final chance to
                    // finish before deciding that the drag sequence failed.
                    yield return new WaitForSecondsRealtime(0.75f);
                    remaining = GetDocuments(booth);
                    allGiven = AreAllDocumentsReturned(remaining);
                }

                if (allGiven)
                {
                    // A native removal or a late paper addition can happen
                    // during the final wait. Recheck before completing the
                    // traveller or sending the all-documents context.
                    yield return new WaitForSecondsRealtime(0.75f);
                    var finalDocuments = GetDocuments(booth);
                    if (!AreAllDocumentsReturned(finalDocuments))
                    {
                        ClearWalkContext();
                        Plugin.Log.LogWarning($"Give back action could not confirm every document; remaining={finalDocuments.Count}.");
                        yield break;
                    }

                    // This is deliberately after the last document's drag,
                    // not at action start or after the traveller leaves.
                    NeuroContext.Support("Gave back all documents");
                    giveBackContextSent = true;
                    SpeechLogActionManager.RequestReturnToCounter(booth);
                    Plugin.Log.LogInfo("Give back drag sequence completed; sent the give-back context.");
                    SendPendingWalkContext(booth);
                    CompleteTraveler(booth, finalDocuments, traveler?.Pointer ?? IntPtr.Zero);
                }
                else
                {
                    ClearWalkContext();
                    Plugin.Log.LogWarning($"Give back action could not confirm every document; remaining={remaining.Count}.");
                }
            }
            finally
            {
                busy = false;
            }
        }

        internal static IEnumerator GiveBackDocument(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper, bool forceNativeGive = false)
        {
            var traveler = booth.travelerEnt;
            var item = paper.deskItem;
            if (item == null || traveler == null)
                yield break;

            var travelerWorldPos = traveler.worldPos();
            var body = traveler.getBodyPosInWorld(travelerWorldPos) ?? travelerWorldPos;
            var itemRect = item.worldRect();
            var travelerRect = traveler.worldRect();
            var start = item.autoUnclippedCenter();
            if (body == null || itemRect == null || start == null)
                yield break;

            var target = CalculateGiveBackTarget(traveler, body, itemRect, travelerRect);
            if (target == null)
                yield break;
            lastGiveBackTravelerCenter = new Game::app.vis.PointData(
                target.x, target.y + itemRect.h / 2);
            lastGiveBackTargetDayId = booth.day?.id ?? -1;
            Plugin.Log.LogInfo($"Give back: dragging {paper.idWithIndex} from {Point(start)} to traveler target {Point(target)}; travelerWorld={Point(travelerWorldPos)}; travelerBody={Point(body)}; travelerRect={Rect(travelerRect)}; travelerSize={traveler.travelerWidth},{traveler.travelerHeight}; documentRect={Rect(itemRect)}; giveable={booth.deskItem_testGiveable(item)}; canGive={item.get_canGive()}.");
            var dragRoutine = DocumentActionManager.DragWithNativeReact(item, start, target);
            try
            {
                while (dragRoutine.MoveNext())
                    yield return dragRoutine.Current;
            }
            finally
            {
                (dragRoutine as IDisposable)?.Dispose();
            }
            if (!DocumentActionManager.nativeDragSucceeded)
            {
                Plugin.Log.LogWarning($"Give back: could not drag {paper.idWithIndex}.");
                yield break;
            }
            yield return new WaitForSecondsRealtime(0.25f);
            var giveable = booth.deskItem_testGiveable(item);
            bool canGive = item.get_canGive();
            Plugin.Log.LogInfo($"Give back: after drag {paper.idWithIndex} wasGiven={item.get_wasGiven()}; giveable={giveable}; canGive={canGive}; remainingDocuments={GetDocuments(booth).Count}.");
            if (!canGive)
                Plugin.Log.LogInfo($"Give back: {paper.idWithIndex} native canGive=False after drag; skipping give callback.");
            if (!item.get_wasGiven() && canGive &&
                (giveable == Game::play.day.booth.Giveable.YES_NOW || forceNativeGive))
            {
                // The isolated drag does not update the normal give icon.
                // forceNativeGive can bypass only that icon/giveable check;
                // it can never override the native canGive flag.
                booth.deskItem_onGiven(item);
                Plugin.Log.LogInfo($"Give back: invoked native deskItem_onGiven for {paper.idWithIndex}.");
            }
            yield return new WaitForSecondsRealtime(0.75f);
            Plugin.Log.LogInfo($"Give back: {paper.idWithIndex} wasGiven={item.get_wasGiven()}; finalWorld={Point(item.worldPos())}; finalRect={Rect(item.worldRect())}; remainingDocuments={GetDocuments(booth).Count}.");
        }

        private static void RememberGiveBackTravelerCenter(
            Game::play.day.booth.Booth booth, Game::play.day.booth.DeskItem item)
        {
            if (booth?.day == null || item == null)
                return;

            var traveler = booth.travelerEnt;
            if (traveler == null)
                return;

            var travelerWorldPos = traveler.worldPos();
            var body = traveler.getBodyPosInWorld(travelerWorldPos) ?? travelerWorldPos;
            var itemRect = item.worldRect();
            var target = CalculateGiveBackTarget(
                traveler, body, itemRect, traveler.worldRect());
            if (target == null)
                return;

            lastGiveBackTravelerCenter = new Game::app.vis.PointData(
                target.x, target.y + itemRect.h / 2);
            lastGiveBackTargetDayId = booth.day.id;
        }

        internal static Game::app.vis.PointData GetGiveBackTarget(
            Game::play.day.booth.Booth booth, Game::play.day.booth.Paper paper)
        {
            // Reuse the last normal handoff centre even after the traveller
            // has left. Apply the current item's height just as GiveBack does.
            if (booth?.day != null && lastGiveBackTargetDayId == booth.day.id &&
                lastGiveBackTravelerCenter != null)
            {
                var rect = paper?.deskItem?.worldRect();
                if (rect != null)
                    return new Game::app.vis.PointData(
                        lastGiveBackTravelerCenter.x,
                        lastGiveBackTravelerCenter.y - rect.h / 2);
                return lastGiveBackTravelerCenter;
            }

            var traveler = booth?.travelerEnt;
            var item = paper?.deskItem;
            if (traveler == null || item == null)
                return null;

            var travelerWorldPos = traveler.worldPos();
            var body = traveler.getBodyPosInWorld(travelerWorldPos) ?? travelerWorldPos;
            return CalculateGiveBackTarget(
                traveler, body, item.worldRect(), traveler.worldRect());
        }

        private static Game::app.vis.PointData CalculateGiveBackTarget(
            Game::play.day.booth.TravelerEnt traveler,
            Game::app.vis.PointData body,
            Game::app.vis.Rect itemRect,
            Game::app.vis.Rect travelerRect)
        {
            if (traveler == null || body == null || itemRect == null)
                return null;

            double travelerCenterX;
            double travelerCenterY;
            if (travelerRect != null && travelerRect.w > 0 && travelerRect.h > 0)
            {
                // worldRect is anchored at the traveler's top-left;
                // add half its dimensions before subtracting the
                // document's half dimensions for the drag target.
                travelerCenterX = travelerRect.x + travelerRect.w / 2;
                travelerCenterY = travelerRect.y + travelerRect.h / 2;
            }
            else
            {
                travelerCenterX = body.x + traveler.travelerWidth / 2;
                travelerCenterY = body.y + traveler.travelerHeight / 2;
            }

            // Visually tuned handoff placement: use the traveler center
            // directly on X. The previous top-left correction
            // (- itemRect.w / 2 + 20) was disabled because it placed the
            // document too far left. Adjust here if it regresses.
            return new Game::app.vis.PointData(
                travelerCenterX, travelerCenterY - itemRect.h / 2);
        }

        private static void CompleteNoDocumentTraveler(Game::play.day.booth.Booth booth,
            string leaveDirection)
        {
            noDocumentTraveller = false;
            trackedTravelerHasDocuments = true;
            string speaker = SpeechContextPatch.GetDepartureSpeakerName(booth);
            string context = speaker + " walks away";
            NeuroContext.Support(context, false);
            Plugin.Log.LogInfo(
                $"No-document traveller leave context: {context}; nativeLeaveDirection={leaveDirection}.");

            awaitingNextTraveler = true;
            awaitingDayId = booth.day?.id ?? -1;
            awaitingTravelerPointer = trackedTravelerPointer != IntPtr.Zero
                ? trackedTravelerPointer
                : GetTravelerDataPointer(booth);
            awaitingDocumentPointers.Clear();
            DocumentActionManager.Reset();
            StampActionManager.Reset();
            InvestigatorActionManager.Reset();
            StartDayActionManager.Reset();
            Unregister();
            Plugin.Log.LogInfo("No-document traveller finished; waiting to call next traveller.");
            TryRegisterNextTraveller(booth);
        }

        private static void CompleteTraveler(Game::play.day.booth.Booth booth,
            List<Game::play.day.booth.Paper> documents, IntPtr travelerPointer)
        {
            awaitingNextTraveler = true;
            awaitingDayId = booth.day?.id ?? -1;
            awaitingTravelerPointer = GetTravelerDataPointer(booth);
            if (awaitingTravelerPointer == IntPtr.Zero)
                awaitingTravelerPointer = travelerPointer;
            awaitingDocumentPointers.Clear();
            foreach (var paper in documents)
                awaitingDocumentPointers.Add(paper.Pointer);

            // Remove every action belonging to the completed traveler. The
            // Track methods stay suppressed until a new traveler is detected.
            DocumentActionManager.Reset();
            StampActionManager.Reset();
            InvestigatorActionManager.Reset();
            StartDayActionManager.Reset();
            Unregister();
            Plugin.Log.LogInfo("All documents given back; traveler actions unregistered. Waiting to call next traveller.");
            TryRegisterNextTraveller(booth);
        }

        private static List<Game::play.day.booth.Paper> GetDocuments(Game::play.day.booth.Booth booth)
        {
            var documents = new List<Game::play.day.booth.Paper>();
            if (booth?.papers == null)
                return documents;

            var node = booth.papers.h;
            for (int i = 0; node != null && i < 40; i++)
            {
                try
                {
                    var paper = ((Il2CppObjectBase)node.item).Cast<Game::play.day.booth.Paper>();
                    string paperId = paper.def?.id;
                    bool fingerprintPaper = string.Equals(paperId, "FingerprintsBlank",
                        StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(paperId, "IdentityRecord", StringComparison.OrdinalIgnoreCase);
                    bool plaquePaper = PlaqueActionManager.IsWallPaper(paper);
                    bool codeKeyPaper = EzicCodeKeyActionManager.IsEzicCodeKeyPaper(paper);
                    bool ezicDecoderPaper = EzicDecoderActionManager.IsEzicDecoderPaper(paper);
                    bool ezicGridPaper = EzicActionManager.IsEzicGridPaper(paper);
                    bool investigatorPaper = InvestigatorActionManager.IsPoliceItem(paper);
                    bool businessCardPaper = BusinessCardActionManager.IsBusinessCardPaper(paper);
                    // Investigator papers and business cards have dedicated
                    // individual give-back actions; do not also include them
                    // in generic completion.
                    if (!fingerprintPaper && !plaquePaper && !codeKeyPaper && !ezicDecoderPaper &&
                        !ezicGridPaper && !investigatorPaper &&
                        !businessCardPaper && !TimeBombActionManager.IsBombPaper(paper) &&
                        (paper.def?.fromTraveler == true || StampActionManager.IsVisaDocument(paper)))
                        documents.Add(paper);
                }
                catch (Exception)
                {
                }
                node = node.next;
            }
            return documents;
        }

        private static string Point(Game::app.vis.PointData point)
        {
            return point == null ? "null" : $"{point.x},{point.y}";
        }

        private static string Rect(Game::app.vis.Rect rect)
        {
            return rect == null ? "null" : $"{rect.x},{rect.y},{rect.w},{rect.h}";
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
            registeredTravelerPointer = IntPtr.Zero;
        }
    }
}
