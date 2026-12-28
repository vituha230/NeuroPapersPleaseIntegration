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
    internal sealed class DocumentAction : NeuroAction
    {
        private readonly Game::play.day.booth.Booth booth;
        private readonly Game::play.day.booth.Paper paper;

        public DocumentAction(Game::play.day.booth.Booth booth, Game::play.day.booth.Paper paper)
        {
            this.booth = booth;
            this.paper = paper;
        }

        internal IntPtr PaperPointer => paper.Pointer;

        public override string Name => ActionNames.Normalize("Inspect " + InspectionActionName(paper));

        protected override string Description => "Inspect " + FriendlyDocumentName(paper.def?.id);

        protected override JsonSchema Schema => null;

        protected override ExecutionResult Validate(ActionJData actionData)
        {
            if (DocumentActionManager.IsInspectionBusy || DocumentActionManager.IsDragInProgress ||
                StampActionManager.IsBusy || GiveBackActionManager.IsBusy)
                return ExecutionResult.Failure("Another document action is still in progress.");
            return ExecutionResult.Success("Processing...");
        }

        protected override void Execute()
        {
            DocumentActionManager.Start(booth, paper);
        }

        private static string InspectionActionName(Game::play.day.booth.Paper paper)
        {
            string id = paper?.def?.id;
            bool specialEzicItem = EzicDecoderActionManager.IsEzicDecoderId(id) ||
                EzicCodeKeyActionManager.IsEzicCodeKeyId(id) ||
                EzicActionManager.IsEzicPaper(paper);
            if (specialEzicItem)
                return FriendlyDocumentName(id);

            // Use the native inspectable root, not a friendly display label
            // such as "Identity Supplement" or "note".
            return !string.IsNullOrWhiteSpace(id) ? id :
                (!string.IsNullOrWhiteSpace(paper?.idWithIndex) ? paper.idWithIndex : "document");
        }

        private static string FriendlyDocumentName(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
                return "document";
            string investigatorName = InvestigatorActionManager.FriendlyItemName(id);
            if (!string.IsNullOrWhiteSpace(investigatorName))
                return investigatorName;
            if (EzicDecoderActionManager.IsEzicDecoderId(id))
                return "Ezic Decoder";
            if (EzicCodeKeyActionManager.IsEzicCodeKeyId(id))
                return "Ezic Code Key";
            if (EzicActionManager.IsSpyDocsFakeId(id))
                return "fake spy docs";
            if (EzicActionManager.IsSpyDocsId(id))
                return "spy docs";
            if (EzicActionManager.IsEzicNoteId(id))
                return "Ezic Note";
            if (EzicActionManager.IsEzicGridId(id))
                return "Ezic Code Grid";
            if (EzicActionManager.IsEzicId(id))
                return "Ezic Card";
            if (string.Equals(id, "EntryTicket", StringComparison.OrdinalIgnoreCase))
                return "Entry Ticket";
            if (string.Equals(id, "EntryPermit", StringComparison.OrdinalIgnoreCase))
                return "Entry Permit";
            if (string.Equals(id, "IdSupplement", StringComparison.OrdinalIgnoreCase))
                return "Identity Supplement";
            if (string.Equals(id, "DiplomaticAuth", StringComparison.OrdinalIgnoreCase))
                return "Diplomatic Authorization";
            if (string.Equals(id, "WorkPermit", StringComparison.OrdinalIgnoreCase))
                return "Work Permit";
            if (PlaqueActionManager.IsArskickersId(id))
                return "Arskickers Team Pennant";
            if (string.Equals(id, "BrothelHelp", StringComparison.OrdinalIgnoreCase))
                return "note";
            if (string.Equals(id, "VisaSlip", StringComparison.OrdinalIgnoreCase))
                return "Visa Slip";
            if (string.Equals(id, "Fingerprints", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(id, "Fingerprint", StringComparison.OrdinalIgnoreCase))
                return "fingerprints";
            return char.ToLowerInvariant(id[0]) + id.Substring(1);
        }
    }

    internal static class DocumentActionManager
    {
        private static readonly List<DocumentAction> registeredActions = new();
        private static readonly HashSet<IntPtr> handledPapers = new();
        private static readonly HashSet<IntPtr> busyPapers = new();
        private static IntPtr activeTravelerPointer;
        private static int activeDayId = -1;
        private static IntPtr arrivalTravelerPointer;
        private static int arrivalDayId = -1;
        private static int travellerReadyDayId = -1;
        private static bool arrivalContextPending;
        private static double arrivalContextStartedAt;
        private static double arrivalContextReadySince = -1;
        private static int arrivalContextLastDocumentCount = -1;
        private static readonly HashSet<IntPtr> announcedArrivalPapers = new();
        private static readonly HashSet<string> announcedItemIds = new();
        private static readonly HashSet<IntPtr> counterPaperPointersSeen = new();
        private static readonly HashSet<string> nativeAddedPaperIds = new();
        private static int counterTrackingDayId = -1;
        private static readonly HashSet<IntPtr> dayStartPaperPointers = new();
        private static readonly HashSet<string> dayStartPaperIds = new();
        private static int dayStartTrackingDayId = -1;
        private static bool dayStartPaperPointersCaptured;
        private static bool additionalContextPending;
        private static double additionalContextStartedAt;
        private static double additionalContextReadySince = -1;
        private static int additionalContextLastDocumentCount = -1;
        private static int brothelHelpCounterDayId = -1;
        private static IntPtr brothelHelpCounterPaperPointer;
        private static Game::app.vis.PointData brothelHelpCounterPosition;
        private static bool brothelHelpReturnRequested;
        private static bool brothelHelpReturnBusy;
        private static int brothelHelpReturnDayId = -1;
        private static IntPtr brothelHelpReturnPaperPointer;

        internal static bool IsBrothelHelpReturnBusy =>
            brothelHelpReturnRequested || brothelHelpReturnBusy;

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "update")]
        [HarmonyPostfix]
        private static void TrackDocuments(Game::play.day.booth.Booth __instance)
        {
            TrackArrivalContext(__instance);
            Track(__instance);
        }

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "engine_onPapersAdded")]
        [HarmonyPostfix]
        private static void TrackNativePaperAdditions(
            Game::play.day.booth.Booth __instance, Game::Array __0)
        {
            if (__instance?.day == null || __0 == null)
                return;

            RememberDayStartPapers(__instance);
            ResetCounterTrackingForDay(__instance.day.id);
            for (int i = 0; i < __0.length; i++)
            {
                string id = GetNativePaperId(__0.__get(i));
                if (string.IsNullOrWhiteSpace(id))
                    continue;

                nativeAddedPaperIds.Add(id);
                if (id.StartsWith("HintMissing", StringComparison.OrdinalIgnoreCase))
                    travellerReadyDayId = __instance.day.id;
                Plugin.Log.LogInfo(
                    $"Native paper addition marked for counter context: id={id}; day={__instance.day.id}.");
            }
        }

        private static void Track(Game::play.day.booth.Booth booth)
        {
            if (ActionSuspension.IsSuspended)
                return;

            if (booth?.day == null || booth.papers?.length <= 0)
                return;

            RememberBrothelHelpCounterPosition(booth);

            if (GiveBackActionManager.IsAwaitingNextTraveler)
            {
                // BrothelHelp can arrive after the passport and other normal
                // documents have already been returned. Keep its inspection
                // action available during the native departure wait instead
                // of deleting it with the completed traveller's actions.
                if (!TrackLateBrothelHelpInspection(booth) &&
                    (registeredActions.Count > 0 || activeTravelerPointer != IntPtr.Zero))
                    Reset();
                return;
            }

            var documents = GetTravelerDocuments(booth);

            if (documents.Count == 0)
            {
                if (registeredActions.Count > 0 || activeTravelerPointer != IntPtr.Zero)
                    Reset();
                return;
            }

            IntPtr travelerPointer = documents[0].boothEnv?.traveler?.Pointer ?? IntPtr.Zero;
            if (activeDayId != booth.day.id || activeTravelerPointer != travelerPointer)
            {
                UnregisterAll();
                handledPapers.Clear();
                busyPapers.Clear();
                activeDayId = booth.day.id;
                activeTravelerPointer = travelerPointer;
            }

            if (WebsocketConnection.Instance == null)
                return;

            foreach (var paper in documents)
            {
                // Business cards share one dedicated give action rather than
                // creating an inspection action for every card.
                if (TimeBombActionManager.IsBombPaper(paper) ||
                    BusinessCardActionManager.IsBusinessCardPaper(paper) ||
                    PlaqueActionManager.IsArskickersPaper(paper) ||
                    handledPapers.Contains(paper.Pointer) || busyPapers.Contains(paper.Pointer) ||
                    registeredActions.Exists(action => action.PaperPointer == paper.Pointer))
                    continue;

                var action = new DocumentAction(booth, paper);
                NeuroActionHandler.RegisterActions(action);
                registeredActions.Add(action);
                Plugin.Log.LogInfo($"Registered player action '{action.Name}'.");
            }
        }

        [HarmonyPatch(typeof(Game::play.day.border.Border), "outerBoothButton_onClick")]
        [HarmonyPrefix]
        private static void ReturnBrothelHelpBeforeNextTraveller(
            Game::play.day.border.Border __instance)
        {
            var booth = __instance?.booth;
            if (booth?.day == null || !GiveBackActionManager.IsAwaitingNextTraveler)
                return;

            // Run before the native megaphone callback. The coroutine yields
            // first, allowing the native click to proceed before the drag.
            RequestBrothelHelpReturn(booth);
        }

        private static void RememberBrothelHelpCounterPosition(
            Game::play.day.booth.Booth booth)
        {
            var paper = FindBrothelHelp(booth);
            var item = paper?.deskItem;
            if (booth?.day == null || item == null)
                return;

            if (brothelHelpCounterDayId == booth.day.id &&
                brothelHelpCounterPaperPointer == paper.Pointer &&
                brothelHelpCounterPosition != null)
                return;

            // Do not mistake an already-inspected note for its counter
            // position. The original counter position is needed as a fallback
            // after the player has moved the note into the inspection zone.
            if (IsBrothelHelpInInspectionZone(booth, paper))
                return;

            var start = item.autoUnclippedCenter();
            if (start == null)
                return;

            brothelHelpCounterDayId = booth.day.id;
            brothelHelpCounterPaperPointer = paper.Pointer;
            brothelHelpCounterPosition = new Game::app.vis.PointData(start.x, start.y);
            if (!brothelHelpReturnBusy)
            {
                brothelHelpReturnRequested = false;
                brothelHelpReturnDayId = -1;
                brothelHelpReturnPaperPointer = IntPtr.Zero;
            }
            Plugin.Log.LogInfo(
                $"BrothelHelp: remembered counter position {start.x},{start.y}; no slot required.");
        }

        private static Game::play.day.booth.Paper FindBrothelHelp(
            Game::play.day.booth.Booth booth)
        {
            return GetTravelerDocuments(booth).Find(paper =>
                string.Equals(paper.def?.id, "BrothelHelp", StringComparison.OrdinalIgnoreCase));
        }

        private static bool IsBrothelHelpInInspectionZone(
            Game::play.day.booth.Booth booth, Game::play.day.booth.Paper paper,
            bool trace = false)
        {
            var item = paper?.deskItem;
            if (booth?.day == null || item == null)
                return false;

            try
            {
                var layout = booth.trunk?.trunkEnv?.layout;
                var zone = layout?.boothInnerClamp ?? layout?.boothInner;
                var itemRect = item.worldRect();
                if (zone != null && zone.w > 0 && zone.h > 0 &&
                    itemRect != null && itemRect.w > 0 && itemRect.h > 0)
                {
                    // Layout rectangles are local to the booth. Convert both
                    // corners before comparing with the item's world rectangle.
                    var topLeft = new Game::app.vis.PointData(zone.x, zone.y);
                    var bottomRight = new Game::app.vis.PointData(
                        zone.x + zone.w, zone.y + zone.h);
                    booth.convertLocalToWorld(topLeft);
                    booth.convertLocalToWorld(bottomRight);
                    double left = System.Math.Min(topLeft.x, bottomRight.x);
                    double right = System.Math.Max(topLeft.x, bottomRight.x);
                    double top = System.Math.Min(topLeft.y, bottomRight.y);
                    double bottom = System.Math.Max(topLeft.y, bottomRight.y);
                    double centerX = itemRect.x + itemRect.w / 2;
                    double centerY = itemRect.y + itemRect.h / 2;
                    bool inside = centerX >= left && centerX <= right &&
                        centerY >= top && centerY <= bottom;
                    if (trace)
                        Plugin.Log.LogInfo(
                            $"BrothelHelp: zone world=({left},{top})-({right},{bottom}); " +
                            $"item center={centerX},{centerY}; inside={inside}.");
                    return inside;
                }

                // Native placement is a useful fallback for clipped items whose
                // world rectangle is temporarily empty during a drag.
                bool placementInside = item.placement == Game::data.DeskItemPlacement.INNER;
                if (trace)
                    Plugin.Log.LogInfo(
                        $"BrothelHelp: zone geometry unavailable; placement={item.placement}; inside={placementInside}.");
                return placementInside;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"BrothelHelp: inspection-zone check failed: {ex.Message}");
                return false;
            }
        }

        internal static bool IsPaperInInspectionZone(
            Game::play.day.booth.Booth booth, Game::play.day.booth.Paper paper)
        {
            return IsBrothelHelpInInspectionZone(booth, paper);
        }

        private static void RequestBrothelHelpReturn(Game::play.day.booth.Booth booth)
        {
            if (booth?.day == null || ActionSuspension.IsSuspended ||
                brothelHelpReturnRequested || brothelHelpReturnBusy)
                return;

            var paper = FindBrothelHelp(booth);
            if (paper?.deskItem == null)
                return;

            RememberBrothelHelpCounterPosition(booth);
            bool inInspectionZone = IsBrothelHelpInInspectionZone(booth, paper, true);
            Plugin.Log.LogInfo(
                $"BrothelHelp: Call next traveller inspection-zone check={inInspectionZone}.");
            if (!inInspectionZone)
            {
                Plugin.Log.LogInfo(
                    "BrothelHelp: note is not in the inspection zone; skipping counter return.");
                return;
            }
            if (brothelHelpCounterPosition == null ||
                brothelHelpCounterDayId != booth.day.id ||
                brothelHelpCounterPaperPointer != paper.Pointer)
            {
                // The give-back target can still provide a valid counter
                // destination when the note was first seen already inspected.
                Plugin.Log.LogInfo(
                    "BrothelHelp: no saved counter position; using the give-back target when available.");
            }

            brothelHelpReturnRequested = true;
            brothelHelpReturnBusy = true;
            brothelHelpReturnDayId = booth.day.id;
            brothelHelpReturnPaperPointer = paper.Pointer;
            try
            {
                if (MainThreadUtil.Instance == null)
                    MainThreadUtil.Setup();
                MainThreadUtil.Instance.StartCoroutine(ReturnBrothelHelpRoutine(booth, paper));
            }
            catch (Exception ex)
            {
                brothelHelpReturnRequested = false;
                brothelHelpReturnBusy = false;
                Plugin.Log.LogWarning($"BrothelHelp: could not start counter return: {ex.Message}");
                return;
            }
            Plugin.Log.LogInfo("BrothelHelp: requested return to the counter after next traveller.");
        }

        private static IEnumerator ReturnBrothelHelpRoutine(
            Game::play.day.booth.Booth booth, Game::play.day.booth.Paper paper)
        {
            try
            {
                // Let the native next-traveller callback finish this frame.
                yield return null;

                // Never compete with an inspection, stamp, or give-back drag.
                while (activeDragItem != null)
                    yield return null;

                if (booth?.day == null || brothelHelpReturnDayId != booth.day.id ||
                    brothelHelpReturnPaperPointer != paper.Pointer)
                    yield break;

                var item = paper.deskItem;
                if (item == null)
                    yield break;

                // Use the shared counter location observed from the latest
                // manual PlaqueOne drag. Keep the old per-paper targets only
                // as a fallback if the shared target is unavailable.
                var target = DocumentActionManager.GetNextTravellerCounterTarget();
                if (target == null)
                {
                    target = GiveBackActionManager.GetGiveBackTarget(booth, paper);
                    if (target != null)
                        target = new Game::app.vis.PointData(target.x + 50, target.y);
                    else
                        target = brothelHelpCounterPosition;
                }
                var start = item.autoUnclippedCenter();
                if (target == null || start == null)
                    yield break;

                if (System.Math.Abs(start.x - target.x) < 0.5 &&
                    System.Math.Abs(start.y - target.y) < 0.5)
                {
                    Plugin.Log.LogInfo("BrothelHelp: note is already at its counter position.");
                    yield break;
                }

                Plugin.Log.LogInfo(
                    $"BrothelHelp: returning note from {start.x},{start.y} to counter position {target.x},{target.y}.");
                var dragRoutine = DragWithNativeReact(item, start, target);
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
                        Plugin.Log.LogWarning($"BrothelHelp: counter return drag failed: {ex.Message}");
                        break;
                    }
                    if (!moved)
                        break;
                    yield return current;
                }
                (dragRoutine as IDisposable)?.Dispose();

                if (!nativeDragSucceeded)
                    Plugin.Log.LogWarning("BrothelHelp: counter return drag did not complete.");
                else
                    Plugin.Log.LogInfo("BrothelHelp: note returned to the counter; native drop completed.");
            }
            finally
            {
                // Each Call next traveller gets a fresh attempt. In particular,
                // a persistent BrothelHelp pointer must not block later calls.
                brothelHelpReturnRequested = false;
                brothelHelpReturnBusy = false;
            }
        }

        private static bool TrackLateBrothelHelpInspection(Game::play.day.booth.Booth booth)
        {
            if (booth?.day == null || booth.papers?.length <= 0)
                return false;

            var notes = GetTravelerDocuments(booth).FindAll(paper =>
                string.Equals(paper.def?.id, "BrothelHelp", StringComparison.OrdinalIgnoreCase));
            if (notes.Count == 0)
                return false;

            if (WebsocketConnection.Instance == null)
                return true;

            foreach (var paper in notes)
            {
                if (handledPapers.Contains(paper.Pointer) || busyPapers.Contains(paper.Pointer) ||
                    registeredActions.Exists(action => action.PaperPointer == paper.Pointer))
                    continue;

                var action = new DocumentAction(booth, paper);
                NeuroActionHandler.RegisterActions(action);
                registeredActions.Add(action);
                Plugin.Log.LogInfo($"Registered late traveller action '{action.Name}'.");
            }
            return true;
        }

        internal static bool HasTravellerDocumentsOrArrivalTimedOut(
            Game::play.day.booth.Booth booth)
        {
            if (GetTravelerDocuments(booth, includeAdditional: true,
                includeEzic: true).Count > 0)
                return true;

            // Some travellers have no initial papers. Keep the discrepancy
            // action available for those travellers after a short arrival
            // grace period instead of waiting forever for documents.
            IntPtr travelerPointer = booth?.engine?.env?.traveler?.Pointer ?? IntPtr.Zero;
            if (travelerPointer == IntPtr.Zero)
                travelerPointer = booth?.travelerEnt?.traveler?.Pointer ?? IntPtr.Zero;
            return arrivalDayId == booth?.day?.id &&
                travelerPointer != IntPtr.Zero &&
                arrivalTravelerPointer == travelerPointer &&
                Time.realtimeSinceStartup - arrivalContextStartedAt >= 3f;
        }

        private static List<Game::play.day.booth.Paper> GetTravelerDocuments(
            Game::play.day.booth.Booth booth, bool includeAdditional = false,
            bool includeEzic = false)
        {
            var documents = new List<Game::play.day.booth.Paper>();
            var node = booth.papers?.h;
            for (int i = 0; node != null && i < 40; i++)
            {
                try
                {
                    var paper = ((Il2CppObjectBase)node.item).Cast<Game::play.day.booth.Paper>();
                    string paperId = paper.def?.id;
                    bool isHint = string.Equals(paperId, "HintMissing",
                        StringComparison.OrdinalIgnoreCase);
                    bool isCitation = CitationContextPatch.IsCitationItem(paper.deskItem);
                    bool isFingerprintBlank = string.Equals(paperId, "FingerprintsBlank",
                        StringComparison.OrdinalIgnoreCase);
                    bool isIdentityRecord = string.Equals(paperId, "IdentityRecord",
                        StringComparison.OrdinalIgnoreCase);
                    bool isFingerprints = string.Equals(paperId, "Fingerprints",
                        StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(paperId, "Fingerprint", StringComparison.OrdinalIgnoreCase);
                    bool isBrothelHelp = string.Equals(paperId, "BrothelHelp",
                        StringComparison.OrdinalIgnoreCase);
                    bool isEzic = EzicActionManager.IsEzicPaper(paper);
                    bool isInvestigatorItem = InvestigatorActionManager.IsPoliceItem(paper);
                    bool isSpyDocs = EzicActionManager.IsSpyDocsPaper(paper);
                    bool isWallItem = PlaqueActionManager.IsWallPaper(paper);
                    bool isEzicCodeKey = EzicCodeKeyActionManager.IsEzicCodeKeyPaper(paper);
                    bool includeThis = !isHint && !isCitation && !isFingerprintBlank && !isIdentityRecord &&
                        (isEzicCodeKey ? includeAdditional :
                         isWallItem ? includeAdditional :
                         isSpyDocs ? includeAdditional :
                         isEzic ? includeEzic :
                         (isInvestigatorItem || paper.def?.fromTraveler == true || paper.def?.id == "Passport" ||
                          string.Equals(paper.def?.id, "Pezpert", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(paper.def?.id, "VisaSlip", StringComparison.OrdinalIgnoreCase) ||
                          isFingerprints || isBrothelHelp ||
                          (includeAdditional && IsPotentialAdditionalTravellerPaper(paper))));
                    if (includeThis)
                        documents.Add(paper);
                }
                catch (Exception)
                {
                }
                node = node.next;
            }
            return documents;
        }

        private static bool IsPotentialAdditionalTravellerPaper(
            Game::play.day.booth.Paper paper)
        {
            if (paper?.deskItem == null || string.IsNullOrWhiteSpace(paper.def?.id))
                return false;

            // Special traveller items can be movable papers without being
            // inspectable or setting fromTraveler. Exclude the permanent
            // booth papers so moving those does not create false arrivals.
            switch (paper.def.id)
            {
                case "Rules":
                case "Bulletin":
                case "Transcript":
                case "FingerprintsBlank":
                case "IdentityRecord":
                    return false;
                default:
                    return true;
            }
        }

        private static void TrackArrivalContext(Game::play.day.booth.Booth booth)
        {
            // Track arrivals even with an empty paper list: a traveller with
            // no documents still needs the discrepancy-action timeout fallback.
            if (booth?.day == null)
                return;

            RememberDayStartPapers(booth);
            var documents = GetTravelerDocuments(booth, true, true);
            IntPtr travelerPointer = booth.engine?.env?.traveler?.Pointer ?? IntPtr.Zero;
            if (travelerPointer == IntPtr.Zero)
                travelerPointer = booth.travelerEnt?.traveler?.Pointer ?? IntPtr.Zero;
            if (travelerPointer == IntPtr.Zero && documents.Count > 0)
                travelerPointer = documents[0].boothEnv?.traveler?.Pointer ?? IntPtr.Zero;
            if (travelerPointer == IntPtr.Zero)
                return;

            if (arrivalDayId != booth.day.id || arrivalTravelerPointer != travelerPointer)
            {
                if (arrivalDayId != booth.day.id)
                    ResetCounterTrackingForDay(booth.day.id);

                arrivalDayId = booth.day.id;
                arrivalTravelerPointer = travelerPointer;
                travellerReadyDayId = -1;
                StartDayActionManager.ClearNextTravellerCalled();
                arrivalContextPending = true;
                arrivalContextStartedAt = Time.realtimeSinceStartup;
                arrivalContextReadySince = -1;
                arrivalContextLastDocumentCount = -1;
                announcedArrivalPapers.Clear();
                additionalContextPending = false;
                additionalContextStartedAt = 0;
                additionalContextReadySince = -1;
                additionalContextLastDocumentCount = -1;
                Plugin.Log.LogInfo($"Traveller arrival context pending for day {arrivalDayId}.");
            }

            if (documents.Count == 0)
            {
                // A traveller with no initial papers has no document-arrival
                // message. Native traveller data still identifies the arrival,
                // so remember readiness for the poke window instead of waiting
                // forever for a document message that will never arrive.
                if (GetInitialPaperIds(booth).Count == 0)
                    travellerReadyDayId = booth.day.id;
                return;
            }
            if (!arrivalContextPending)
            {
                TrackAdditionalItems(booth, documents);
                return;
            }

            var initialPaperIds = GetInitialPaperIds(booth);
            var arrivalDocuments = new List<Game::play.day.booth.Paper>();
            if (initialPaperIds.Count == 0)
            {
                arrivalDocuments.AddRange(documents);
            }
            else
            {
                foreach (string id in initialPaperIds)
                {
                    var paper = documents.Find(item => MatchesInitialPaper(item, id));
                    if (paper != null && !arrivalDocuments.Contains(paper))
                        arrivalDocuments.Add(paper);
                }
            }

            // Native additions are the actual arrival set. In particular, a
            // second traveller may provide only a passport while initialPaperIds
            // still contains stale IDs from the previous traveller.
            foreach (var paper in documents)
            {
                if (IsNativeAddedPaper(paper) && !arrivalDocuments.Contains(paper))
                    arrivalDocuments.Add(paper);
            }

            // A staying item can remain on the desk for later travellers.
            // Once its pointer has been seen, do not announce it again merely
            // because it is a traveller-origin document or has a known def ID.
            arrivalDocuments = arrivalDocuments.FindAll(paper =>
                !WasPresentAtDayStart(booth, paper) &&
                !counterPaperPointersSeen.Contains(paper.Pointer) &&
                (IsTravellerOriginPaper(paper) || IsNativeAddedPaper(paper) ||
                 !WasItemAnnounced(paper)));

            bool hasNativeArrival = arrivalDocuments.Exists(IsNativeAddedPaper);
            bool allExpectedPapersPresent = hasNativeArrival || initialPaperIds.Count == 0 ||
                initialPaperIds.TrueForAll(id => documents.Exists(item => MatchesInitialPaper(item, id)));
            if (arrivalDocuments.Count == 0 && allExpectedPapersPresent)
            {
                arrivalContextPending = false;
                if (initialPaperIds.Count == 0)
                    travellerReadyDayId = booth.day.id;
                TrackAdditionalItems(booth, documents);
                return;
            }

            bool ready = arrivalDocuments.Count > 0 && allExpectedPapersPresent &&
                arrivalDocuments.TrueForAll(IsCounterReady);
            double now = Time.realtimeSinceStartup;

            if (arrivalContextLastDocumentCount != documents.Count)
            {
                arrivalContextLastDocumentCount = documents.Count;
                arrivalContextReadySince = -1;
            }
            if (!ready)
            {
                arrivalContextReadySince = -1;
            }
            else
            {
                if (arrivalContextReadySince < 0)
                    arrivalContextReadySince = now;
            }

            // Usually every initial paper is present in the native arrival
            // callback. The timeout is a fallback for special travellers whose
            // paper list does not match the normal document definitions.
            bool timeoutFallback = now - arrivalContextStartedAt > 20f &&
                arrivalDocuments.Count > 0 && arrivalDocuments.TrueForAll(IsCounterReady);
            if (WebsocketConnection.Instance == null ||
                (!timeoutFallback && (arrivalContextReadySince < 0 || now - arrivalContextReadySince < 0.35f)))
                return;

            string list = string.Join(", ", arrivalDocuments.ConvertAll(ArrivalDocumentName));
            if (string.IsNullOrWhiteSpace(list))
                return;

            SendArrivalContext(booth, arrivalDocuments, includeTravellerMeasurements: true);
            travellerReadyDayId = booth.day.id;
            foreach (var paper in arrivalDocuments)
            {
                announcedArrivalPapers.Add(paper.Pointer);
                MarkItemAnnounced(paper);
            }
            arrivalContextPending = false;
            Plugin.Log.LogInfo(
                $"Traveller arrival context sent: {list}; initialPapers={initialPaperIds.Count} ({string.Join(", ", initialPaperIds)}); " +
                $"nativeArrival={hasNativeArrival}; timeoutFallback={timeoutFallback}.");
        }

        internal static bool IsTravellerReady(int dayId)
        {
            return travellerReadyDayId == dayId;
        }

        private static void TrackAdditionalItems(
            Game::play.day.booth.Booth booth,
            List<Game::play.day.booth.Paper> documents)
        {
            // A native addition can be a replacement document of a type that
            // was already announced after interrogation. Do not suppress it
            // merely because the definition ID is already in announcedItemIds.
            var newPapers = documents.FindAll(paper =>
                !WasPresentAtDayStart(booth, paper) &&
                !announcedArrivalPapers.Contains(paper.Pointer) &&
                !counterPaperPointersSeen.Contains(paper.Pointer) &&
                (IsNativeAddedPaper(paper) || !WasItemAnnounced(paper)));
            if (newPapers.Count == 0)
            {
                additionalContextPending = false;
                additionalContextReadySince = -1;
                return;
            }

            double now = Time.realtimeSinceStartup;
            if (!additionalContextPending)
            {
                additionalContextPending = true;
                additionalContextStartedAt = now;
                additionalContextReadySince = -1;
                additionalContextLastDocumentCount = -1;
                Plugin.Log.LogInfo($"Additional traveller item context pending: {newPapers.Count} item(s).");
            }

            if (additionalContextLastDocumentCount != documents.Count)
            {
                additionalContextLastDocumentCount = documents.Count;
                additionalContextReadySince = -1;
            }

            bool ready = newPapers.TrueForAll(IsCounterReady);
            if (!ready)
            {
                additionalContextReadySince = -1;
            }
            else if (additionalContextReadySince < 0)
            {
                additionalContextReadySince = now;
            }

            bool timeoutFallback = now - additionalContextStartedAt > 20f && ready;
            if (WebsocketConnection.Instance == null ||
                (!timeoutFallback && (additionalContextReadySince < 0 ||
                 now - additionalContextReadySince < 0.35f)))
                return;

            string list = string.Join(", ", newPapers.ConvertAll(ArrivalDocumentName));
            if (string.IsNullOrWhiteSpace(list))
                return;

            SendArrivalContext(booth, newPapers);
            foreach (var paper in newPapers)
            {
                announcedArrivalPapers.Add(paper.Pointer);
                MarkItemAnnounced(paper);
            }
            additionalContextPending = false;
            Plugin.Log.LogInfo($"Additional traveller item context sent: {list}; timeoutFallback={timeoutFallback}.");
        }

        private static void RememberDayStartPapers(Game::play.day.booth.Booth booth)
        {
            if (booth?.day == null || booth.papers == null)
                return;

            int dayId = booth.day.id;
            if (dayStartTrackingDayId != dayId)
            {
                dayStartTrackingDayId = dayId;
                dayStartPaperPointers.Clear();
                dayStartPaperIds.Clear();
                dayStartPaperPointersCaptured = false;
            }

            bool travelerPresent = booth.engine?.env?.traveler != null ||
                booth.travelerEnt?.traveler != null;
            bool firstArrivalTracked = arrivalDayId == dayId;

            // Capture the initial counter papers only before the first native
            // traveller arrives. Start day is not required for this snapshot:
            // an early arrival must not cause its new papers to be added to
            // the day-start set and then filtered out as pre-existing items.
            if (!travelerPresent && !firstArrivalTracked)
            {
                bool wasCaptured = dayStartPaperPointersCaptured;
                var node = booth.papers.h;
                for (int i = 0; node != null && i < 40; i++)
                {
                    try
                    {
                        var paper = ((Il2CppObjectBase)node.item).Cast<Game::play.day.booth.Paper>();
                        if (paper != null)
                        {
                            dayStartPaperPointers.Add(paper.Pointer);
                            if (!string.IsNullOrWhiteSpace(paper.def?.id))
                                dayStartPaperIds.Add(paper.def.id);
                            if (!string.IsNullOrWhiteSpace(paper.idWithIndex))
                                dayStartPaperIds.Add(paper.idWithIndex);
                        }
                    }
                    catch (Exception)
                    {
                    }
                    node = node.next;
                }
                if (booth.papers.length > 0)
                    dayStartPaperPointersCaptured = true;
                if (!wasCaptured && dayStartPaperPointersCaptured)
                    Plugin.Log.LogInfo($"Day-start paper snapshot: day={dayId}; papers={dayStartPaperPointers.Count}.");
            }

            CaptureNativeDayStartPaperIds(booth);
        }

        private static void CaptureNativeDayStartPaperIds(Game::play.day.booth.Booth booth)
        {
            var ids = booth?.stayingPaperIdsAtStart;
            if (ids == null)
                return;

            for (int i = 0; i < ids.length && i < 100; i++)
            {
                string id = ids.__get(i)?.ToString();
                if (!string.IsNullOrWhiteSpace(id))
                    dayStartPaperIds.Add(id);
            }
        }

        internal static bool WasPresentAtDayStart(
            Game::play.day.booth.Booth booth, Game::play.day.booth.Paper paper)
        {
            if (paper == null)
                return false;

            RememberDayStartPapers(booth);
            if (dayStartPaperPointers.Contains(paper.Pointer))
                return true;
            if (dayStartPaperPointersCaptured)
                return false;

            // Fallback for a direct load where no pre-arrival update was
            // observed. Pointer tracking is preferred whenever it is available
            // so a genuinely new paper with the same definition is not hidden.
            string id = ItemId(paper);
            return (!string.IsNullOrWhiteSpace(id) && dayStartPaperIds.Contains(id)) ||
                (!string.IsNullOrWhiteSpace(paper.def?.id) &&
                 dayStartPaperIds.Contains(paper.def.id));
        }

        private static bool IsTravellerOriginPaper(Game::play.day.booth.Paper paper)
        {
            return paper.def?.fromTraveler == true || paper.def?.id == "Passport" ||
                InvestigatorActionManager.IsPoliceItem(paper) ||
                EzicActionManager.IsEzicPaper(paper) || EzicActionManager.IsSpyDocsPaper(paper) ||
                EzicCodeKeyActionManager.IsEzicCodeKeyPaper(paper) ||
                PlaqueActionManager.IsWallPaper(paper) ||
                string.Equals(paper.def?.id, "Pezpert", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(paper.def?.id, "VisaSlip", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(paper.def?.id, "Fingerprints", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(paper.def?.id, "Fingerprint", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(paper.def?.id, "BrothelHelp", StringComparison.OrdinalIgnoreCase);
        }

        private static string ItemId(Game::play.day.booth.Paper paper)
        {
            return paper.def?.id ?? paper.idWithIndex ?? string.Empty;
        }

        private static bool WasItemAnnounced(Game::play.day.booth.Paper paper)
        {
            string id = ItemId(paper);
            return !string.IsNullOrWhiteSpace(id) && announcedItemIds.Contains(id);
        }

        private static void MarkItemAnnounced(Game::play.day.booth.Paper paper)
        {
            counterPaperPointersSeen.Add(paper.Pointer);
            nativeAddedPaperIds.RemoveWhere(id => MatchesNativePaperId(paper, id));
            string id = ItemId(paper);
            if (!string.IsNullOrWhiteSpace(id))
                announcedItemIds.Add(id);
        }

        private static void ResetCounterTrackingForDay(int dayId)
        {
            if (counterTrackingDayId == dayId)
                return;

            counterTrackingDayId = dayId;
            announcedItemIds.Clear();
            counterPaperPointersSeen.Clear();
            nativeAddedPaperIds.Clear();
        }

        private static string GetNativePaperId(object value)
        {
            if (value == null)
                return null;

            try
            {
                var enginePaper = ((Il2CppObjectBase)value).Cast<Game::play.day.EnginePaper>();
                if (enginePaper != null)
                    return enginePaper.idWithIndex ?? enginePaper.def?.id;
            }
            catch (Exception)
            {
            }

            try
            {
                var paper = ((Il2CppObjectBase)value).Cast<Game::play.day.booth.Paper>();
                if (paper != null)
                    return paper.idWithIndex ?? paper.def?.id;
            }
            catch (Exception)
            {
            }
            return null;
        }

        private static bool IsNativeAddedPaper(Game::play.day.booth.Paper paper)
        {
            if (paper == null)
                return false;

            foreach (string id in nativeAddedPaperIds)
            {
                if (MatchesNativePaperId(paper, id))
                    return true;
            }
            return false;
        }

        private static bool MatchesNativePaperId(
            Game::play.day.booth.Paper paper, string id)
        {
            if (paper == null || string.IsNullOrWhiteSpace(id))
                return false;

            return string.Equals(id, paper.idWithIndex, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(id, paper.def?.id, StringComparison.OrdinalIgnoreCase) ||
                MatchesInitialPaper(paper, id);
        }

        private static List<string> GetInitialPaperIds(Game::play.day.booth.Booth booth)
        {
            var result = new List<string>();
            try
            {
                var ids = booth.engine?.env?.traveler?.initialPaperIds;
                if (ids == null)
                    return result;
                var node = ids.h;
                for (int i = 0; node != null && i < 100; i++)
                {
                    string id = node.item?.ToString();
                    if (!string.IsNullOrWhiteSpace(id) && !result.Contains(id))
                        result.Add(id);
                    node = node.next;
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Could not read traveller initial papers: {ex.Message}");
            }
            return result;
        }

        private static bool MatchesInitialPaper(Game::play.day.booth.Paper paper, string id)
        {
            if (paper == null || string.IsNullOrWhiteSpace(id))
                return false;
            string paperId = paper.def?.id;
            if (string.Equals(paperId, id, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(paper.idWithIndex, id, StringComparison.OrdinalIgnoreCase))
                return true;

            if (string.IsNullOrEmpty(paperId) ||
                !id.StartsWith(paperId, StringComparison.OrdinalIgnoreCase) ||
                id.Length <= paperId.Length)
                return false;
            for (int i = paperId.Length; i < id.Length; i++)
            {
                if (!char.IsDigit(id[i]))
                    return false;
            }
            return true;
        }

        private static bool IsCounterReady(Game::play.day.booth.Paper paper)
        {
            var item = paper?.deskItem;
            return item != null && item.visible &&
                item.state == Game::data.DeskItemState.NORMAL;
        }

        private static bool IsVisaSlip(Game::play.day.booth.Paper paper)
        {
            return string.Equals(paper?.def?.id, "VisaSlip", StringComparison.OrdinalIgnoreCase);
        }

        private static void SendArrivalContext(Game::play.day.booth.Booth booth,
            List<Game::play.day.booth.Paper> papers, bool includeTravellerMeasurements = false)
        {
            string wantedHint = GetWantedCriminalHint(booth);
            var otherPapers = papers.FindAll(paper => !IsVisaSlip(paper));
            if (otherPapers.Count > 0)
            {
                string list = string.Join(", ", otherPapers.ConvertAll(ArrivalDocumentName));
                string speaker = SpeechContextPatch.GetArrivalSpeakerName(booth);
                string message = $"{speaker} put {list} on the counter";
                if (!string.IsNullOrEmpty(wantedHint))
                    message += ". " + wantedHint;
                if (includeTravellerMeasurements)
                {
                    string measurements = GetOrdinaryTravellerMeasurements(booth, speaker);
                    if (!string.IsNullOrWhiteSpace(measurements))
                        message += ". " + measurements;
                }
                NeuroContext.Support(message, false);
            }

            if (papers.Exists(IsVisaSlip))
            {
                string message = "You take out a Visa Slip";
                if (!string.IsNullOrEmpty(wantedHint))
                    message += ". " + wantedHint;
                NeuroContext.Support(message, false);
            }
        }

        private static string GetOrdinaryTravellerMeasurements(
            Game::play.day.booth.Booth booth, string speaker)
        {
            if (!string.Equals(speaker, "Traveller", StringComparison.Ordinal))
                return null;

            try
            {
                var traveler = booth?.engine?.env?.traveler ?? booth?.travelerEnt?.traveler;
                if (traveler == null || traveler.get_isSpecial())
                    return null;
                return NeuroContext.GetWeightAndHeightText(booth);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Could not read ordinary traveller measurements: {ex.Message}");
                return null;
            }
        }

        private static string GetWantedCriminalHint(Game::play.day.booth.Booth booth)
        {
            if (booth?.day == null || booth.day.id < 14)
                return null;

            var traveler = booth.engine?.env?.traveler ?? booth.travelerEnt?.traveler;
            if (traveler == null)
                return null;

            int criminalIndex = traveler.criminalIndex;
            Plugin.Log.LogInfo(
                $"Wanted criminal check: day={booth.day.id}; criminalIndex={criminalIndex}; " +
                $"traveler={traveler.specId}; criminals={booth.day.criminals?.length ?? 0}.");
            if (criminalIndex < 0)
                return null;

            return $"This traveller looks similar to [Bulletin/Criminal{criminalIndex}] from the wanted list...";
        }

        private static string ArrivalDocumentName(Game::play.day.booth.Paper paper)
        {
            string id = paper.def?.id;
            string investigatorName = InvestigatorActionManager.FriendlyItemName(id);
            if (!string.IsNullOrWhiteSpace(investigatorName))
                return investigatorName;
            if (EzicDecoderActionManager.IsEzicDecoderId(id))
                return "Ezic Decoder";
            if (EzicCodeKeyActionManager.IsEzicCodeKeyId(id))
                return "Ezic Code Key";
            if (PlaqueActionManager.IsArskickersId(id))
                return "Arskickers Team Pennant";
            if (PlaqueActionManager.IsPlaqueId(id))
                return "plaque";
            if (EzicActionManager.IsEzicNoteId(id))
                return "Ezic Note";
            if (EzicActionManager.IsEzicGridId(id))
                return "Ezic Code Grid";
            if (EzicActionManager.IsEzicId(id))
                return "Ezic Card";
            switch (id)
            {
                case "Passport": return "passport";
                case "AccessPermit": return "access permit";
                case "EntryPermit": return "entry permit";
                case "IdCard": return "ID card";
                case "IdSupplement": return "identity supplement";
                case "WorkPermit": return "work pass";
                case "DiplomaticAuth": return "diplomatic authorization";
                case "AsylumGrant": return "grant of asylum";
                case "VaccineCert": return "vaccine certificate";
                case "VisaSlip": return "visa slip";
                case "FingerprintsBlank": return "fingerprints blank";
                case "IdentityRecord": return "identity record";
                case "Fingerprints":
                case "Fingerprint": return "fingerprints";
                case "BrothelHelp": return "note";
                case "BizCard":
                case "BusinessCard": return "business card";
            }
            if (string.IsNullOrWhiteSpace(id))
                return "document";
            return System.Text.RegularExpressions.Regex.Replace(
                id, "([a-z0-9])([A-Z])", "$1 $2").ToLowerInvariant();
        }

        private static bool IsReusableInspection(Game::play.day.booth.Paper paper)
        {
            // Every document exposed through an Inspect action can be
            // inspected repeatedly, just like Passport and EntryTicket.
            return paper != null;
        }

        public static void Start(Game::play.day.booth.Booth booth, Game::play.day.booth.Paper paper)
        {
            // Business cards, spy documents, and plaques have dedicated
            // actions; never fall back to the generic inspection action.
            if (EzicDecoderActionManager.IsEzicDecoderPaper(paper) ||
                (EzicActionManager.IsEzicGridPaper(paper) &&
                 EzicAgentActionManager.ShouldSuppressGridActions(booth, paper)) ||
                TimeBombActionManager.IsBombPaper(paper) ||
                BusinessCardActionManager.IsBusinessCardPaper(paper) ||
                EzicCodeKeyActionManager.IsEzicCodeKeyPaper(paper) ||
                EzicActionManager.IsSpyDocsPaper(paper) || PlaqueActionManager.IsWallPaper(paper))
                return;
            bool reusable = IsReusableInspection(paper);
            bool isLateBrothelHelp = string.Equals(paper?.def?.id, "BrothelHelp",
                StringComparison.OrdinalIgnoreCase);
            bool isEzic = EzicActionManager.IsEzicPaper(paper);
            if (ActionSuspension.IsSuspended || paper?.deskItem == null ||
                EzicDecoderActionManager.IsBusy || IsInspectionBusy || IsDragInProgress ||
                StampActionManager.IsBusy || GiveBackActionManager.IsBusy ||
                (!reusable && handledPapers.Contains(paper.Pointer)) ||
                (GiveBackActionManager.IsAwaitingNextTraveler && !isLateBrothelHelp && !isEzic))
                return;

            if (reusable)
            {
                // Keep every document's inspection action registered so its
                // data can be requested again after each inspection.
                handledPapers.Remove(paper.Pointer);
            }
            else
            {
                var action = registeredActions.Find(item => item.PaperPointer == paper.Pointer);
                if (action != null)
                    UnregisterAction(action);
                handledPapers.Add(paper.Pointer);
            }

            if (isLateBrothelHelp)
                RememberBrothelHelpCounterPosition(booth);

            busyPapers.Add(paper.Pointer);
            if (MainThreadUtil.Instance == null)
                MainThreadUtil.Setup();
            MainThreadUtil.Instance.StartCoroutine(DragAndSend(booth, paper));
        }

        private static IEnumerator DragAndSend(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper)
        {
            IEnumerator dragRoutine = null;
            try
            {
                var item = paper.deskItem;
                var target = FindInspectionTarget(booth, paper);
                if (target != null &&
                    (string.Equals(paper?.def?.id, "Passport", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(paper?.def?.id, "Pezpert", StringComparison.OrdinalIgnoreCase)))
                {
                    // The latest completed manual Passport drag in BepInEx ended
                    // with itemCenter=(392,198). DragWithNativeReact grabs at the
                    // item center, so use that item-centered endpoint for both
                    // documents. Do not use the manual drag's pointer/dragCurStagePos.
                    // Keep this Inspect-only; Check rulebook retains its own target.
                    target = new Game::app.vis.PointData(392, 198);
                    Plugin.Log.LogInfo(
                        $"Inspect {paper.def?.id}: using latest observed Passport target {target.x},{target.y}.");
                }
                if (item == null || target == null)
                {
                    Plugin.Log.LogWarning($"Inspect {paper.def?.id}: inspection target or desk item is unavailable.");
                    yield break;
                }

                var start = item.autoUnclippedCenter();
                Plugin.Log.LogInfo($"Inspect {paper.def?.id}: dragging from {start?.x},{start?.y} to {target.x},{target.y}.");
                dragRoutine = DragWithNativeReact(item, start, target);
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
                        Plugin.Log.LogWarning($"Inspect {paper.def?.id}: animated drag failed: {ex.Message}");
                        nativeDragSucceeded = false;
                        break;
                    }
                    if (!moved)
                        break;
                    yield return current;
                }
                if (!nativeDragSucceeded)
                {
                    Plugin.Log.LogWarning($"Inspect {paper.def?.id}: native drag did not complete.");
                    yield break;
                }

                Plugin.Log.LogInfo($"Inspect {paper.def?.id}: released at {item.dragCurStagePos?.x},{item.dragCurStagePos?.y}; placement={item.placement}; world={item.worldPos()?.x},{item.worldPos()?.y}; inspectVisible={booth.inspectUi?.visible}.");
                yield return new WaitForSecondsRealtime(0.5f);

                NeuroContext.Document(booth, paper);
                Plugin.Log.LogInfo($"Inspect {paper.def?.id}: drag finished and document context sent.");
            }
            finally
            {
                // Always release the native drag and clear the per-paper busy
                // marker, including exceptions and coroutine cancellation.
                (dragRoutine as IDisposable)?.Dispose();
                busyPapers.Remove(paper.Pointer);
            }
        }

        internal static bool nativeDragSucceeded;
        internal static bool IsDragInProgress => activeDragItem != null;
        internal static bool IsInspectionBusy => busyPapers.Count > 0;
        private static Game::play.day.booth.DeskItem activeDragItem;

        [HarmonyPatch(typeof(Game::play.day.booth.DeskItem), "react")]
        [HarmonyPrefix]
        private static bool SuppressNormalReact(Game::play.day.booth.DeskItem __instance,
            Game::app.ent.Input input)
        {
            if (activeDragItem == null || __instance.Pointer != activeDragItem.Pointer)
                return true;

            // The mod drives this item through the native drag methods below.
            // Do not let the real mouse release or otherwise interfere with it.
            return false;
        }

        internal static IEnumerator DragWithNativeReact(Game::play.day.booth.DeskItem item,
            Game::app.vis.PointData start, Game::app.vis.PointData target,
            Game::app.vis.PointData itemCenterTarget = null)
        {
            nativeDragSucceeded = false;
            if (item == null || start == null || target == null)
                yield break;
            if (item.dragging || activeDragItem != null)
            {
                Plugin.Log.LogWarning(
                    $"Native drag rejected for {item.id}: another drag is already active; itemDragging={item.dragging}.");
                yield break;
            }

            var dragStart = start;
            var originalDragStart = start;
            activeDragItem = item;

            if (itemCenterTarget != null)
            {
                // The unclipped center can be outside the visible hit area for
                // oddly shaped papers, producing a large grab offset. Start at
                // the visible center when possible; the original center remains
                // a fallback if native hit testing rejects the visible point.
                var visibleRect = item.worldRect();
                if (visibleRect != null && visibleRect.w > 0 && visibleRect.h > 0)
                {
                    var visibleStart = new Game::app.vis.PointData(
                        visibleRect.x + visibleRect.w / 2,
                        visibleRect.y + visibleRect.h / 2);
                    if (System.Math.Abs(visibleStart.x - dragStart.x) > 0.01 ||
                        System.Math.Abs(visibleStart.y - dragStart.y) > 0.01)
                    {
                        Plugin.Log.LogInfo($"Exact-center drag start: visible={visibleStart.x},{visibleStart.y}; original={dragStart.x},{dragStart.y}");
                        dragStart = visibleStart;
                    }
                }
            }

            try
            {
                bool started = item.startCustomDrag(dragStart);
                if (!item.dragging && itemCenterTarget != null &&
                    (System.Math.Abs(dragStart.x - originalDragStart.x) > 0.01 ||
                     System.Math.Abs(dragStart.y - originalDragStart.y) > 0.01))
                {
                    dragStart = originalDragStart;
                    started = item.startCustomDrag(dragStart);
                }

                // A clipped item can have an unclipped center outside its
                // visible hit area. Retry at the visible rectangle center.
                if (!item.dragging)
                {
                    var visibleRect = item.worldRect();
                    if (visibleRect != null && visibleRect.w > 0 && visibleRect.h > 0)
                    {
                        var visibleStart = new Game::app.vis.PointData(
                            visibleRect.x + visibleRect.w / 2,
                            visibleRect.y + visibleRect.h / 2);
                        if (System.Math.Abs(visibleStart.x - dragStart.x) > 0.01 ||
                            System.Math.Abs(visibleStart.y - dragStart.y) > 0.01)
                        {
                            Plugin.Log.LogInfo($"Native drag retry at visible center {visibleStart.x},{visibleStart.y}; original={dragStart.x},{dragStart.y}; started={started}.");
                            dragStart = visibleStart;
                            started = item.startCustomDrag(dragStart);
                        }
                    }
                }

                Plugin.Log.LogInfo($"Native drag start: started={started}; dragging={item.dragging}; x={item.dragCurStagePos?.x}; y={item.dragCurStagePos?.y}; world={item.worldPos()?.x},{item.worldPos()?.y}");
                if (!item.dragging)
                    yield break;

                const float duration = 0.25f;
                float elapsed = 0f;
                while (elapsed < duration)
                {
                    float delta = Mathf.Max(0.001f, Time.unscaledDeltaTime);
                    float t = Mathf.Clamp01((elapsed + delta) / duration);
                    var point = new Game::app.vis.PointData(
                        dragStart.x + (target.x - dragStart.x) * t,
                        dragStart.y + (target.y - dragStart.y) * t);
                    item.dragCurStagePos = point;
                    item.updateCustomDrag(delta);
                    yield return null;
                    elapsed += delta;
                }

                if (itemCenterTarget == null)
                    item.dragCurStagePos = target;
                else
                {
                    // Custom drags use stage/pointer coordinates, while this
                    // caller specifies an item-centered destination. Correct
                    // the final stage position from the actual unclipped center
                    // so the initial grab offset does not shift the drop.
                    for (int i = 0; i < 8; i++)
                    {
                        var actualCenter = item.autoUnclippedCenter();
                        var stage = item.dragCurStagePos;
                        if (actualCenter == null || stage == null)
                            break;
                        double errorX = itemCenterTarget.x - actualCenter.x;
                        double errorY = itemCenterTarget.y - actualCenter.y;
                        if (System.Math.Abs(errorX) < 0.05f &&
                            System.Math.Abs(errorY) < 0.05f)
                            break;
                        item.dragCurStagePos = new Game::app.vis.PointData(
                            stage.x + errorX, stage.y + errorY);
                        item.updateCustomDrag(0.016f);
                    }
                }

                item.updateCustomDrag(0.016f);
                item.endCustomDrag();
                Plugin.Log.LogInfo($"Native drag release: dragging={item.dragging}; x={item.dragCurStagePos?.x}; y={item.dragCurStagePos?.y}; duration={elapsed}; world={item.worldPos()?.x},{item.worldPos()?.y}");
                if (itemCenterTarget != null)
                {
                    var finalCenter = item.autoUnclippedCenter();
                    Plugin.Log.LogInfo($"Native drag item-center correction: final={finalCenter?.x},{finalCenter?.y}; requested={itemCenterTarget.x},{itemCenterTarget.y}");
                }
                nativeDragSucceeded = !item.dragging;
            }
            finally
            {
                if (item.dragging)
                {
                    try
                    {
                        item.endCustomDrag();
                    }
                    catch (Exception ex)
                    {
                        Plugin.Log.LogWarning($"Native drag cleanup failed: {ex.Message}");
                    }
                }
                if (activeDragItem != null && activeDragItem.Pointer == item.Pointer)
                    activeDragItem = null;
            }
        }

        internal static Game::app.vis.PointData GetNextTravellerCounterTarget()
        {
            // The latest manual PlaqueOne drag ended with its item center at
            // (28,247). DragWithNativeReact starts at the item center, so this
            // is the item-centered destination for next-traveller returns.
            return new Game::app.vis.PointData(28, 247);
        }

        internal static Game::app.vis.PointData FindInspectionTarget(
            Game::play.day.booth.Booth booth, Game::play.day.booth.Paper paper)
        {
            // Captured from native dragCurStagePos after the player positioned
            // these documents. This is the same coordinate space used by
            // DragWithNativeReact; other documents keep the native target.
            if (string.Equals(paper?.def?.id, "EntryTicket", StringComparison.OrdinalIgnoreCase))
            {
                var entryTicketTarget = new Game::app.vis.PointData(276, 165);
                Plugin.Log.LogInfo($"Inspect EntryTicket: using manual target {entryTicketTarget.x},{entryTicketTarget.y}.");
                return entryTicketTarget;
            }
            if (string.Equals(paper?.def?.id, "EntryPermit", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(paper?.def?.id, "DiplomaticAuth", StringComparison.OrdinalIgnoreCase))
            {
                // Latest day-4 native drag ended at (256,204) when the Entry
                // Permit was positioned for inspection. Diplomatic Authorization
                // uses the same inspection position.
                var entryPermitTarget = new Game::app.vis.PointData(256, 204);
                Plugin.Log.LogInfo($"Inspect {paper.def?.id}: using Entry Permit target {entryPermitTarget.x},{entryPermitTarget.y}.");
                return entryPermitTarget;
            }
            if (string.Equals(paper?.def?.id, "IdSupplement", StringComparison.OrdinalIgnoreCase))
            {
                // Latest BepInEx native drag ended with both itemCenter and
                // dragCurStagePos at (505,181). Use that item-centered
                // inspection position for the Identity Supplement.
                var idSupplementTarget = new Game::app.vis.PointData(505, 181);
                Plugin.Log.LogInfo($"Inspect IdSupplement: using latest observed target {idSupplementTarget.x},{idSupplementTarget.y}.");
                return idSupplementTarget;
            }
            if (string.Equals(paper?.def?.id, "IdCard", StringComparison.OrdinalIgnoreCase))
            {
                // Final dragCurStagePos from the player's manual ID card
                // inspection placement.
                var idCardTarget = new Game::app.vis.PointData(250, 195);
                Plugin.Log.LogInfo($"Inspect IdCard: using observed target {idCardTarget.x},{idCardTarget.y}.");
                return idCardTarget;
            }
            if (string.Equals(paper?.def?.id, "WorkPermit", StringComparison.OrdinalIgnoreCase))
            {
                // Latest manual WorkPermit drag ended at dragCurStagePos
                // (496,251), which is the desired inspection placement.
                var workPermitTarget = new Game::app.vis.PointData(496, 251);
                Plugin.Log.LogInfo($"Inspect Work Permit: using observed target {workPermitTarget.x},{workPermitTarget.y}.");
                return workPermitTarget;
            }

            try
            {
                var carousel = booth.carousel;
                var slots = carousel?.slots;
                if (slots != null)
                {
                    int focus = carousel.focusSlotIndex;
                    Plugin.Log.LogInfo($"Inspect carousel: focus={focus}; slots={slots.length}; itemCarousel={paper.deskItem.carousel != null}");
                    Game::play.day.booth.CarouselSlot focusSlot = null;
                    for (int i = 0; i < slots.length; i++)
                    {
                        var slot = ((Il2CppObjectBase)slots[i]).Cast<Game::play.day.booth.CarouselSlot>();
                        string ids = "";
                        if (slot.group?.paperIds != null)
                        {
                            for (int j = 0; j < slot.group.paperIds.length; j++)
                                ids += slot.group.paperIds[j]?.ToString() + ",";
                        }
                        Plugin.Log.LogInfo($"Inspect slot {i}: pos={slot.pos?.x},{slot.pos?.y}; work={slot.workPoint?.x},{slot.workPoint?.y}; group={slot.group?.id}; ids={ids}; items={slot.items?.length}");
                        if (i == focus)
                            focusSlot = slot;
                    }

                    if (focusSlot != null)
                    {
                        var point = focusSlot.workPoint ?? focusSlot.pos;
                        booth.convertLocalToWorld(point);
                        Plugin.Log.LogInfo($"Inspect {paper.def?.id}: using focus slot work point {point.x},{point.y}.");
                        return point;
                    }
                }

                var layout = booth.trunk?.trunkEnv?.layout;
                if (layout != null)
                {
                    Plugin.Log.LogInfo($"Inspect layout: inner={layout.boothInner?.x},{layout.boothInner?.y},{layout.boothInner?.w},{layout.boothInner?.h}; clip={layout.boothInnerClip?.x},{layout.boothInnerClip?.y},{layout.boothInnerClip?.w},{layout.boothInnerClip?.h}; clamp={layout.boothInnerClamp?.x},{layout.boothInnerClamp?.y},{layout.boothInnerClamp?.w},{layout.boothInnerClamp?.h}; desk={layout.desk?.x},{layout.desk?.y},{layout.desk?.w},{layout.desk?.h}");
                }
                var inner = layout?.boothInnerClamp ?? layout?.boothInner;
                if (inner != null)
                {
                    double bottomTarget = layout.boothMountDragBottomY;
                    if (bottomTarget <= inner.y || bottomTarget > inner.y + inner.h)
                        bottomTarget = inner.y + inner.h * 0.9;
                    var innerTarget = new Game::app.vis.PointData(inner.x + inner.w / 2, bottomTarget);
                    var localTarget = $"{innerTarget.x},{innerTarget.y}";
                    booth.convertLocalToWorld(innerTarget);
                    Plugin.Log.LogInfo($"Inspect {paper.def?.id}: local target {localTarget}; world target {innerTarget.x},{innerTarget.y}; mountBottom={layout.boothMountDragBottomY}; innerHeight={paper.deskItem.innerHeight()}; outerHeight={paper.deskItem.height()}");
                    return innerTarget;
                }

                var inspectables = booth.getAllVisibleInspectables(null);
                if (inspectables != null)
                {
                    for (int i = 0; i < inspectables.length; i++)
                    {
                        var inspectable = ((Il2CppObjectBase)inspectables[i]).Cast<Game::play.day.booth.Inspectable>();
                        if (inspectable.factPath != paper.def?.id || inspectable.rectInBooth == null)
                            continue;

                        var rect = inspectable.rectInBooth;
                        var local = new Game::app.vis.PointData(rect.x + rect.w / 2, rect.y + rect.h / 2);
                        booth.convertLocalToWorld(local);
                        return local;
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Inspect target trace failed: {ex.Message}");
            }

            return booth.inspectUi?.autoGetOpenButtonCenter();
        }

        private static void UnregisterAction(DocumentAction action)
        {
            registeredActions.Remove(action);
            if (WebsocketConnection.Instance != null)
                NeuroActionHandler.UnregisterActions(action);
        }

        private static void UnregisterAll()
        {
            if (registeredActions.Count > 0 && WebsocketConnection.Instance != null)
                NeuroActionHandler.UnregisterActions(registeredActions.ToArray());
            registeredActions.Clear();
        }

        public static void Suspend()
        {
            UnregisterAll();
        }

        public static void Reset()
        {
            UnregisterAll();
            handledPapers.Clear();
            busyPapers.Clear();
            activeTravelerPointer = IntPtr.Zero;
            activeDayId = -1;
        }
    }
}
