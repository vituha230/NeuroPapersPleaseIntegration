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
    internal enum EzicItemKind
    {
        Card,
        Note,
        Grid,
        SpyDocs,
        SpyDocsFake
    }

    internal sealed class EzicAction : NeuroAction
    {
        private readonly Game::play.day.booth.Booth booth;
        private readonly Game::play.day.booth.Paper paper;
        private readonly bool giveBack;
        private readonly EzicItemKind kind;

        public EzicAction(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper, bool giveBack,
            EzicItemKind kind = EzicItemKind.Card)
        {
            this.booth = booth;
            this.paper = paper;
            this.giveBack = giveBack;
            this.kind = kind;
        }

        internal IntPtr PaperPointer => paper.Pointer;
        internal EzicItemKind ItemKind => kind;

        public override string Name => ActionNames.Normalize(giveBack
            ? $"Give {FriendlyName(kind)} to traveller"
            : $"Turn the {FriendlyName(kind)}");

        protected override string Description => giveBack
            ? $"Return the {FriendlyName(kind)} to the traveller."
            : $"Turn the {FriendlyName(kind)} to its other side.";

        internal static string FriendlyName(EzicItemKind kind)
        {
            if (kind == EzicItemKind.Note)
                return "Ezic Note";
            if (kind == EzicItemKind.Grid)
                return "Ezic Code Grid";
            if (kind == EzicItemKind.SpyDocsFake)
                return "fake spy docs";
            if (kind == EzicItemKind.SpyDocs)
                return "spy docs";
            return "Ezic Card";
        }

        protected override JsonSchema Schema => null;

        protected override ExecutionResult Validate(ActionJData actionData)
        {
            bool available = giveBack
                ? EzicActionManager.CanGiveBack(booth, paper)
                : EzicActionManager.CanTurn(booth, paper);
            return available
                ? ExecutionResult.Success("Processing...")
                : ExecutionResult.Failure($"The {FriendlyName(kind)} is not currently available for this action.");
        }

        protected override void Execute()
        {
            if (giveBack)
                EzicActionManager.StartGiveBack(booth, paper);
            else
                EzicActionManager.StartTurn(booth, paper);
        }
    }

    internal static class EzicActionManager
    {
        private const string FrontContext = "It says: Ezic...";
        private const string BackContext = "It says: Corman Drex";

        private static readonly List<DocumentAction> inspectActions = new();
        private static readonly List<EzicAction> turnActions = new();
        private static readonly List<EzicAction> giveActions = new();

        private static int observedDayId = -1;
        private static IntPtr observedTravelerPointer;

        private static bool busy;
        private static bool turnInProgress;
        private static Game::play.day.booth.Paper busyPaper;
        private static IntPtr busyPaperPointer;
        private static int busyDayId = -1;
        private static int busyFromPage = int.MinValue;
        private static string busyFromPageId;
        private static bool busyTurnToBack;
        private static EzicItemKind busyKind = EzicItemKind.Card;
        private static DateTime busyUntil = DateTime.MinValue;
        private static string pendingTurnLink;
        private static readonly Dictionary<string, Game::app.vis.PointData> ezicCounterPositions = new();
        // A spy document belongs to the traveller who brought it. Keep the
        // owner so a lingering paper is not offered to the next traveller.
        private static readonly Dictionary<IntPtr, IntPtr> spyDocsOwners = new();
        private static bool ezicReturnRequested;
        private static bool ezicReturnBusy;
        private static int ezicReturnDayId = -1;

        internal static bool IsEzicCardId(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
                return false;

            return string.Equals(id, "Ezic", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(id, "EzicCard", StringComparison.OrdinalIgnoreCase) ||
                id.StartsWith("EzicIntro", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsEzicNoteId(string id)
        {
            return !string.IsNullOrWhiteSpace(id) &&
                id.StartsWith("EzicNote", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsEzicGridId(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
                return false;

            return id.StartsWith("EzicGrid", StringComparison.OrdinalIgnoreCase) ||
                id.StartsWith("EzicCodeGrid", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsEzicId(string id)
        {
            return IsEzicCardId(id) || IsEzicNoteId(id) || IsEzicGridId(id) ||
                EzicDecoderActionManager.IsEzicDecoderId(id);
        }

        internal static bool IsEzicPaper(Game::play.day.booth.Paper paper)
        {
            return paper != null &&
                (IsEzicId(paper.def?.id) || IsEzicId(paper.idWithIndex));
        }

        internal static bool IsSpyDocsFakeId(string id)
        {
            return !string.IsNullOrWhiteSpace(id) &&
                (id.StartsWith("SpyDocsFake", StringComparison.OrdinalIgnoreCase) ||
                 id.StartsWith("FakeSpyDocs", StringComparison.OrdinalIgnoreCase));
        }

        internal static bool IsSpyDocsId(string id)
        {
            if (string.IsNullOrWhiteSpace(id) || IsSpyDocsFakeId(id))
                return false;
            return id.StartsWith("SpyDocs", StringComparison.OrdinalIgnoreCase) ||
                id.StartsWith("SpyDocument", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsSpyDocsFakePaper(Game::play.day.booth.Paper paper)
        {
            return paper != null &&
                (IsSpyDocsFakeId(paper.def?.id) || IsSpyDocsFakeId(paper.idWithIndex));
        }

        internal static bool IsSpyDocsPaper(Game::play.day.booth.Paper paper)
        {
            return paper != null &&
                (IsSpyDocsId(paper.def?.id) || IsSpyDocsId(paper.idWithIndex) ||
                 IsSpyDocsFakePaper(paper));
        }

        internal static bool IsEzicCardPaper(Game::play.day.booth.Paper paper)
        {
            return paper != null &&
                (IsEzicCardId(paper.def?.id) || IsEzicCardId(paper.idWithIndex));
        }

        internal static bool IsEzicNotePaper(Game::play.day.booth.Paper paper)
        {
            return paper != null &&
                (IsEzicNoteId(paper.def?.id) || IsEzicNoteId(paper.idWithIndex));
        }

        internal static bool IsEzicGridPaper(Game::play.day.booth.Paper paper)
        {
            return paper != null &&
                (IsEzicGridId(paper.def?.id) || IsEzicGridId(paper.idWithIndex));
        }

        internal static EzicItemKind GetKind(Game::play.day.booth.Paper paper)
        {
            if (IsSpyDocsFakePaper(paper))
                return EzicItemKind.SpyDocsFake;
            if (IsSpyDocsPaper(paper))
                return EzicItemKind.SpyDocs;
            if (IsEzicNotePaper(paper))
                return EzicItemKind.Note;
            if (IsEzicGridPaper(paper))
                return EzicItemKind.Grid;
            return EzicItemKind.Card;
        }

        internal static bool IsEzicNoteBackSide(Game::play.day.booth.Paper paper)
        {
            if (!IsEzicNotePaper(paper))
                return false;

            try
            {
                return IsBackSide(paper.get_pageId(), null);
            }
            catch (Exception)
            {
                return false;
            }
        }

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "update")]
        [HarmonyPostfix]
        private static void TrackEzicActions(Game::play.day.booth.Booth __instance)
        {
            Track(__instance);
        }

        [HarmonyPatch(typeof(Game::play.day.border.Border), "outerBoothButton_onClick")]
        [HarmonyPrefix]
        private static void ReturnEzicItemsBeforeNextTraveller(
            Game::play.day.border.Border __instance)
        {
            var booth = __instance?.booth;
            if (booth?.day == null || !GiveBackActionManager.IsAwaitingNextTraveler ||
                ActionSuspension.IsSuspended || ezicReturnRequested || ezicReturnBusy)
                return;

            RequestEzicItemReturns(booth);
        }

        [HarmonyPatch(typeof(Game::play.day.booth.Paper), "followLink")]
        [HarmonyPostfix]
        private static void TrackEzicTurnLink(Game::play.day.booth.Paper __instance, string __0)
        {
            if (!busy || busyPaper == null || __instance == null ||
                __instance.Pointer != busyPaperPointer || !IsEzicPaper(__instance))
                return;

            pendingTurnLink = __0;
            Plugin.Log.LogInfo(
                $"Ezic Card: native turn link '{__0}'; paper={__instance.idWithIndex}; day={busyDayId}.");
        }

        private static void Track(Game::play.day.booth.Booth booth)
        {
            if (booth?.day == null)
            {
                ClearBusy();
                UnregisterAll();
                ezicCounterPositions.Clear();
                spyDocsOwners.Clear();
                ezicReturnRequested = false;
                ezicReturnBusy = false;
                observedDayId = -1;
                observedTravelerPointer = IntPtr.Zero;
                return;
            }

            ResetIfNeeded(booth);
            UpdateBusy(booth);
            RememberEzicCounterPositions(booth);

            // Ezic actions join the normal day actions only after the Start
            // day action has been registered, just like Check clock.
            if (!StartDayActionManager.CanRegisterDayActions(booth.day.id))
            {
                UnregisterAll();
                return;
            }

            if (ActionSuspension.IsSuspended)
            {
                UnregisterAll();
                return;
            }

            // Keep the registered actions stable while a native turn or
            // give-back is running. Their Validate methods report busy state.
            if (busy)
                return;

            var papers = FindEzicPapers(booth);
            if (papers.Count == 0)
            {
                UnregisterAll();
                return;
            }

            if (WebsocketConnection.Instance == null)
                return;

            IntPtr currentTravelerPointer = GetTravelerPointer(booth);
            foreach (var paper in papers)
            {
                if (EzicDecoderActionManager.IsEzicDecoderPaper(paper))
                    continue;

                EzicItemKind kind = GetKind(paper);
                bool giveOnly = IsSpyDocsPaper(paper);
                if (giveOnly)
                {
                    IntPtr owner;
                    if (!spyDocsOwners.TryGetValue(paper.Pointer, out owner) || owner == IntPtr.Zero)
                        spyDocsOwners[paper.Pointer] = currentTravelerPointer;
                    else if (currentTravelerPointer != IntPtr.Zero && owner != currentTravelerPointer)
                    {
                        UnregisterPaperActions(giveActions, paper.Pointer);
                        continue;
                    }
                }

                if (IsEzicGridPaper(paper) &&
                    EzicAgentActionManager.ShouldSuppressGridActions(booth, paper))
                {
                    UnregisterInspectPaper(paper.Pointer);
                    UnregisterPaperActions(turnActions, paper.Pointer);
                    UnregisterPaperActions(giveActions, paper.Pointer);
                    continue;
                }

                if (paper.deskItem != null && !giveOnly &&
                    !inspectActions.Exists(action => action.PaperPointer == paper.Pointer))
                    RegisterInspect(booth, paper);

                if (kind != EzicItemKind.Grid)
                {
                    // Cards and notes get the same right-working-area registration
                    // gate. CanTurn also rechecks the item when the player moves it.
                    if (paper.deskItem != null && !giveOnly && CanTurn(booth, paper))
                        EnsureTurnAction(booth, paper, kind);
                    else
                        UnregisterPaperActions(turnActions, paper.Pointer);
                }

                if (kind == EzicItemKind.Grid)
                {
                    UnregisterPaperActions(turnActions, paper.Pointer);
                    UnregisterPaperActions(giveActions, paper.Pointer);
                }
                else if (booth.travelerEnt == null ||
                    GiveBackActionManager.IsAwaitingNextTraveler)
                {
                    // Give-back is traveller-scoped. Inspect and turn stay
                    // registered while the paper remains on the counter.
                    UnregisterPaperActions(giveActions, paper.Pointer);
                }
                else if (paper.deskItem != null &&
                    (kind != EzicItemKind.Note || IsEzicNoteBackSide(paper)))
                {
                    // The note starts closed. Its contents are revealed by
                    // the native custom-open turn, so do not offer the handoff
                    // until that side is actually visible.
                    EnsureGiveAction(booth, paper, kind);
                }
                else if (kind == EzicItemKind.Note)
                {
                    UnregisterPaperActions(giveActions, paper.Pointer);
                }
            }

            RemoveMissingPaperActions(papers);
        }

        private static void ResetIfNeeded(Game::play.day.booth.Booth booth)
        {
            int dayId = booth.day.id;
            IntPtr travelerPointer = GetTravelerPointer(booth);
            bool dayChanged = observedDayId != dayId;
            bool travelerChanged = travelerPointer != IntPtr.Zero &&
                observedTravelerPointer != travelerPointer;

            if (dayChanged)
            {
                observedDayId = dayId;
                observedTravelerPointer = travelerPointer;
                ClearBusy();
                UnregisterAll();
                ezicCounterPositions.Clear();
                spyDocsOwners.Clear();
            }
            else if (travelerChanged)
            {
                observedTravelerPointer = travelerPointer;
                ClearBusy();
                // The card/note/grid paper can outlive a traveller. Keep
                // inspect and turn registered; only give-back is re-created
                // for the new traveller.
                UnregisterGiveActions();
            }
            else if (travelerPointer != IntPtr.Zero)
            {
                observedTravelerPointer = travelerPointer;
            }
        }

        private static List<Game::play.day.booth.Paper> FindEzicPapers(
            Game::play.day.booth.Booth booth)
        {
            var papers = new List<Game::play.day.booth.Paper>();
            var node = booth?.papers?.h;
            for (int i = 0; node != null && i < 40; i++)
            {
                try
                {
                    var paper = ((Il2CppObjectBase)node.item)
                        .Cast<Game::play.day.booth.Paper>();
                    if (IsEzicPaper(paper) || IsSpyDocsPaper(paper))
                        papers.Add(paper);
                }
                catch (Exception)
                {
                }
                node = node.next;
            }
            return papers;
        }

        private static IntPtr GetTravelerPointer(Game::play.day.booth.Booth booth)
        {
            IntPtr pointer = booth?.engine?.env?.traveler?.Pointer ?? IntPtr.Zero;
            if (pointer == IntPtr.Zero)
                pointer = booth?.travelerEnt?.traveler?.Pointer ?? IntPtr.Zero;
            return pointer;
        }

        private static bool IsCounterReady(Game::play.day.booth.Paper paper)
        {
            var item = paper?.deskItem;
            return item != null && item.visible &&
                item.state == Game::data.DeskItemState.NORMAL;
        }

        internal static bool IsBusy => busy || ezicReturnBusy;

        internal static bool CanTurn(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper)
        {
            if (booth?.day == null || paper == null || busy ||
                EzicDecoderActionManager.IsBusy || ActionSuspension.IsSuspended ||
                !IsCounterReady(paper) ||
                (IsEzicGridPaper(paper) &&
                 EzicAgentActionManager.ShouldSuppressGridActions(booth, paper)))
                return false;

            try
            {
                var item = paper.deskItem;
                if (item.dragging || item.get_isGiving() || item.get_isHiding() ||
                    item.autoIsAnimating() || DocumentActionManager.IsDragInProgress ||
                    GiveBackActionManager.IsBusy)
                    return false;

                var turnButton = GetTurnButton(paper);
                if (turnButton == null ||
                    ((IsEzicCardPaper(paper) || IsEzicNotePaper(paper)) &&
                     !turnButton.visible))
                    return false;

                return DocumentActionManager.IsPaperInInspectionZone(booth, paper) &&
                    HasOtherSide(paper);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Ezic Card turn availability check failed: {ex.Message}");
                return false;
            }
        }

        internal static bool CanGiveBack(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper)
        {
            if (booth?.day == null || paper == null || busy ||
                EzicDecoderActionManager.IsBusy || ActionSuspension.IsSuspended ||
                GiveBackActionManager.IsAwaitingNextTraveler ||
                booth.travelerEnt == null || !IsCounterReady(paper) ||
                (IsEzicNotePaper(paper) && !IsEzicNoteBackSide(paper)) ||
                (IsEzicGridPaper(paper) &&
                 EzicAgentActionManager.ShouldSuppressGridActions(booth, paper)))
                return false;

            try
            {
                var item = paper.deskItem;
                if (item.dragging || item.get_isGiving() || item.get_isHiding() ||
                    item.autoIsAnimating() || item.get_wasGiven() ||
                    DocumentActionManager.IsDragInProgress || GiveBackActionManager.IsBusy)
                    return false;

                // Ezic cards are special traveller items and may not expose
                // the native give icon. The action uses the normal drag and
                // then explicitly invokes the native give callback.
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Ezic Card give-back availability check failed: {ex.Message}");
                return false;
            }
        }

        private static bool HasOtherSide(Game::play.day.booth.Paper paper)
        {
            // EzicNote uses custom open/closed links rather than the card's
            // front/back links.
            if (IsEzicNotePaper(paper))
                return true;

            if (paper.getNextPageIndex() >= 0 || paper.getPrevPageIndex() >= 0)
                return true;

            return HasLink(paper, "back") || HasLink(paper, "#back") ||
                HasLink(paper, "front") || HasLink(paper, "#front");
        }

        private static bool HasLink(Game::play.day.booth.Paper paper, string link)
        {
            try
            {
                return paper.testHasLink(link);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static Game::app.vis.Visual GetTurnButton(
            Game::play.day.booth.Paper paper)
        {
            var visuals = paper.deskItem?.innerVisuals;
            if (visuals == null || visuals.length == 0)
                return null;

            bool next = paper.getNextPageIndex() >= 0;
            bool previous = paper.getPrevPageIndex() >= 0;
            if (!next && !previous)
            {
                next = HasLink(paper, "back") || HasLink(paper, "#back");
                previous = !next && (HasLink(paper, "front") || HasLink(paper, "#front"));
            }

            for (int i = visuals.length - 1; i >= 0; i--)
            {
                var visual = ((Il2CppObjectBase)visuals[i]).Cast<Game::app.vis.Visual>();
                string name = visual?.name ?? string.Empty;
                if (next && (name.IndexOf("next", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("back", StringComparison.OrdinalIgnoreCase) >= 0))
                    return visual;
                if (previous && (name.IndexOf("prev", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("front", StringComparison.OrdinalIgnoreCase) >= 0))
                    return visual;
            }

            return ((Il2CppObjectBase)visuals[visuals.length - 1]).Cast<Game::app.vis.Visual>();
        }

        internal static string GetFrontContext()
        {
            return FrontContext;
        }

        internal static string GetInspectionContext(Game::play.day.booth.Paper paper)
        {
            if (paper == null)
                return null;

            try
            {
                string pageId = paper.get_pageId();
                if (!string.IsNullOrEmpty(pageId))
                    return IsBackSide(pageId, null) ? BackContext : FrontContext;

                // Ezic has two pages. The page id is authoritative when the
                // native paper provides it; the index is a safe fallback.
                return paper.get_page() == 0 ? FrontContext : BackContext;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Could not determine Ezic Card side: {ex.Message}");
                return null;
            }
        }

        internal static void StartTurn(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper)
        {
            if (!CanTurn(booth, paper))
                return;

            var turnButton = GetTurnButton(paper);
            if (turnButton == null)
                return;

            busy = true;
            turnInProgress = true;
            busyPaper = paper;
            busyPaperPointer = paper.Pointer;
            busyDayId = booth.day.id;
            busyFromPage = paper.get_page();
            busyFromPageId = paper.get_pageId();
            busyTurnToBack = IsTurnTowardBack(paper);
            busyKind = GetKind(paper);
            busyUntil = DateTime.UtcNow.AddSeconds(3);
            pendingTurnLink = null;

            try
            {
                // Use the native inner-page control, just as the photo turn
                // action does, so the game performs its own page transition.
                paper.onClick(turnButton);
                Plugin.Log.LogInfo(
                    $"Ezic Card: invoked native turn button '{turnButton.name}'; " +
                    $"paper={paper.idWithIndex}; fromPage={busyFromPage}; fromPageId={busyFromPageId}.");
            }
            catch (Exception ex)
            {
                ClearBusy();
                Plugin.Log.LogWarning($"Could not invoke the Ezic Card turn button: {ex}");
            }
        }

        private static void UpdateBusy(Game::play.day.booth.Booth booth)
        {
            if (!busy || !turnInProgress)
                return;

            if (busyPaper == null || booth?.day == null || busyDayId != booth.day.id ||
                busyPaper.Pointer != busyPaperPointer || !IsPaperInBooth(booth, busyPaper))
            {
                ClearBusy();
                return;
            }

            try
            {
                var item = busyPaper.deskItem;
                bool animating = item != null && item.autoIsAnimating();
                int page = busyPaper.get_page();
                string pageId = busyPaper.get_pageId();
                bool pageChanged = page != busyFromPage ||
                    !string.Equals(pageId, busyFromPageId, StringComparison.Ordinal);
                bool linkChanged = !string.IsNullOrEmpty(pendingTurnLink);

                if (animating || (!pageChanged && !linkChanged))
                {
                    if (DateTime.UtcNow >= busyUntil)
                    {
                        Plugin.Log.LogWarning("Ezic Card: native turn did not complete; action can be retried.");
                        ClearBusy();
                    }
                    return;
                }

                string pageIdAfterTurn = pageId;
                string linkAfterTurn = pendingTurnLink;
                bool turnToBack = busyTurnToBack;
                EzicItemKind completedKind = busyKind;
                var completedPaper = busyPaper;
                bool reachedBack = !string.IsNullOrEmpty(linkAfterTurn)
                    ? IsBackSide(pageIdAfterTurn, linkAfterTurn)
                    : turnToBack || IsBackSide(pageIdAfterTurn, null);
                string context = reachedBack ? BackContext : FrontContext;
                ClearBusy();

                string itemName = completedKind == EzicItemKind.Note
                    ? "Ezic Note"
                    : "Ezic Card";
                Plugin.Log.LogInfo(
                    $"{itemName}: {(reachedBack ? "back" : "front")} side reached; page={page}; pageId={pageIdAfterTurn}; link={linkAfterTurn}.");
                if (completedKind == EzicItemKind.Card)
                    NeuroContext.Support(context, false);
                else if (completedKind == EzicItemKind.Note)
                    NeuroContext.Document(booth, completedPaper);
            }
            catch (Exception ex)
            {
                ClearBusy();
                Plugin.Log.LogWarning($"Ezic Card turn tracking failed: {ex.Message}");
            }
        }

        private static bool IsTurnTowardBack(Game::play.day.booth.Paper paper)
        {
            string pageId = paper.get_pageId();
            if (!string.IsNullOrEmpty(pageId))
            {
                if (pageId.IndexOf("back", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    pageId.IndexOf("open", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    pageId.IndexOf("message", StringComparison.OrdinalIgnoreCase) >= 0)
                    return false;
                if (pageId.IndexOf("front", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }

            if (HasLink(paper, "back") || HasLink(paper, "#back"))
                return true;
            if (HasLink(paper, "front") || HasLink(paper, "#front"))
                return false;
            return paper.getNextPageIndex() >= 0;
        }

        private static bool IsBackSide(string pageId, string link)
        {
            if (!string.IsNullOrEmpty(link))
                return link.IndexOf("back", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    link.IndexOf("open", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    link.IndexOf("message", StringComparison.OrdinalIgnoreCase) >= 0;

            return !string.IsNullOrEmpty(pageId) &&
                (pageId.IndexOf("back", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 pageId.IndexOf("open", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 pageId.IndexOf("message", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        internal static void StartGiveBack(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper)
        {
            if (!CanGiveBack(booth, paper))
                return;

            busy = true;
            turnInProgress = false;
            busyPaper = paper;
            busyPaperPointer = paper.Pointer;
            busyDayId = booth.day.id;
            busyKind = GetKind(paper);
            busyUntil = DateTime.UtcNow.AddSeconds(8);
            pendingTurnLink = null;

            try
            {
                if (MainThreadUtil.Instance == null)
                    MainThreadUtil.Setup();
                MainThreadUtil.Instance.StartCoroutine(GiveBackRoutine(booth, paper));
                Plugin.Log.LogInfo($"{EzicAction.FriendlyName(GetKind(paper))}: individual give-back started; paper={paper.idWithIndex}.");
            }
            catch (Exception ex)
            {
                ClearBusy();
                Plugin.Log.LogWarning($"Could not start the Ezic Card give-back: {ex.Message}");
            }
        }

        private static IEnumerator GiveBackRoutine(
            Game::play.day.booth.Booth booth, Game::play.day.booth.Paper paper)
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
                        Plugin.Log.LogWarning($"Ezic Card give-back failed: {ex}");
                        break;
                    }
                    if (!moved)
                        break;
                    yield return current;
                }
                (routine as IDisposable)?.Dispose();

                var item = paper.deskItem;
                bool given = item == null || item.get_wasGiven() || !IsPaperInBooth(booth, paper);
                if (given)
                {
                    string itemName = EzicAction.FriendlyName(GetKind(paper));
                    NeuroContext.Support($"Gave {itemName} to traveller", false);
                }
                else
                    Plugin.Log.LogWarning("Ezic Card: native give-back did not confirm the return; action can be retried.");
            }
            finally
            {
                ClearBusy();
            }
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

        private static void RegisterInspect(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper)
        {
            var action = new DocumentAction(booth, paper);
            NeuroActionHandler.RegisterActions(action);
            inspectActions.Add(action);
            Plugin.Log.LogInfo($"Registered player action '{action.Name}'.");
        }

        private static void EnsureTurnAction(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper, EzicItemKind kind)
        {
            var existing = turnActions.Find(action => action.PaperPointer == paper.Pointer);
            if (existing != null)
            {
                if (existing.ItemKind == kind)
                    return;
                UnregisterAction(existing);
                turnActions.Remove(existing);
            }

            var action = new EzicAction(booth, paper, false, kind);
            NeuroActionHandler.RegisterActions(action);
            turnActions.Add(action);
            Plugin.Log.LogInfo($"Registered player action '{action.Name}'.");
        }

        private static void EnsureGiveAction(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper, EzicItemKind kind)
        {
            var existing = giveActions.Find(action => action.PaperPointer == paper.Pointer);
            if (existing != null)
            {
                if (existing.ItemKind == kind)
                    return;
                UnregisterAction(existing);
                giveActions.Remove(existing);
            }

            var action = new EzicAction(booth, paper, true, kind);
            NeuroActionHandler.RegisterActions(action);
            giveActions.Add(action);
            Plugin.Log.LogInfo($"Registered player action '{action.Name}'.");
        }

        private static void RemoveMissingPaperActions(
            List<Game::play.day.booth.Paper> papers)
        {
            RemoveMissingInspectActions(papers);
            RemoveMissingExtraActions(turnActions, papers);
            RemoveMissingExtraActions(giveActions, papers);
        }

        private static void RemoveMissingInspectActions(
            List<Game::play.day.booth.Paper> papers)
        {
            for (int i = inspectActions.Count - 1; i >= 0; i--)
            {
                var action = inspectActions[i];
                if (!papers.Exists(paper => paper.Pointer == action.PaperPointer))
                {
                    UnregisterAction(action);
                    inspectActions.RemoveAt(i);
                }
            }
        }

        private static void RemoveMissingExtraActions(List<EzicAction> actions,
            List<Game::play.day.booth.Paper> papers)
        {
            for (int i = actions.Count - 1; i >= 0; i--)
            {
                if (!papers.Exists(paper => paper.Pointer == actions[i].PaperPointer))
                {
                    UnregisterAction(actions[i]);
                    actions.RemoveAt(i);
                }
            }
        }

        private static void UnregisterInspectPaper(IntPtr paperPointer)
        {
            for (int i = inspectActions.Count - 1; i >= 0; i--)
            {
                if (inspectActions[i].PaperPointer != paperPointer)
                    continue;
                UnregisterAction(inspectActions[i]);
                inspectActions.RemoveAt(i);
            }
        }

        private static void UnregisterPaperActions(List<EzicAction> actions, IntPtr paperPointer)
        {
            for (int i = actions.Count - 1; i >= 0; i--)
            {
                if (actions[i].PaperPointer != paperPointer)
                    continue;
                UnregisterAction(actions[i]);
                actions.RemoveAt(i);
            }
        }

        private static void UnregisterGiveActions()
        {
            for (int i = giveActions.Count - 1; i >= 0; i--)
            {
                UnregisterAction(giveActions[i]);
                giveActions.RemoveAt(i);
            }
        }

        private static void UnregisterAction(NeuroAction action)
        {
            if (WebsocketConnection.Instance != null)
                NeuroActionHandler.UnregisterActions(action);
        }

        private static void UnregisterAll()
        {
            if (WebsocketConnection.Instance != null)
            {
                // NeuroSDK sends an actions/unregister message even for an
                // empty array. Avoid empty messages on every tracker update.
                if (inspectActions.Count > 0)
                    NeuroActionHandler.UnregisterActions(inspectActions.ToArray());
                if (turnActions.Count > 0)
                    NeuroActionHandler.UnregisterActions(turnActions.ToArray());
                if (giveActions.Count > 0)
                    NeuroActionHandler.UnregisterActions(giveActions.ToArray());
            }
            inspectActions.Clear();
            turnActions.Clear();
            giveActions.Clear();
        }

        private static void ClearBusy()
        {
            busy = false;
            turnInProgress = false;
            busyKind = EzicItemKind.Card;
            busyPaper = null;
            busyPaperPointer = IntPtr.Zero;
            busyDayId = -1;
            busyFromPage = int.MinValue;
            busyFromPageId = null;
            busyTurnToBack = false;
            busyUntil = DateTime.MinValue;
            pendingTurnLink = null;
        }

        private static string GetCounterKey(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper)
        {
            return $"{booth.day.id}:{paper.Pointer}:{paper.def?.id ?? paper.idWithIndex}";
        }

        private static void RememberEzicCounterPositions(
            Game::play.day.booth.Booth booth)
        {
            if (booth?.day == null || ActionSuspension.IsSuspended)
                return;

            foreach (var paper in FindEzicPapers(booth))
            {
                if (IsSpyDocsPaper(paper) ||
                    EzicDecoderActionManager.IsEzicDecoderPaper(paper))
                    continue;
                try
                {
                    var item = paper?.deskItem;
                    if (item == null || !item.visible || item.dragging ||
                        item.state != Game::data.DeskItemState.NORMAL ||
                        DocumentActionManager.IsPaperInInspectionZone(booth, paper))
                        continue;

                    string key = GetCounterKey(booth, paper);
                    if (ezicCounterPositions.ContainsKey(key))
                        continue;

                    var start = item.autoUnclippedCenter();
                    if (start != null)
                        ezicCounterPositions[key] = new Game::app.vis.PointData(start.x, start.y);
                }
                catch (Exception)
                {
                    // Geometry can be temporarily unavailable during a native
                    // transition. The give-back target is the fallback.
                }
            }
        }

        private static void RequestEzicItemReturns(
            Game::play.day.booth.Booth booth)
        {
            var papers = FindEzicPapers(booth).FindAll(paper =>
            {
                try
                {
                    // A grid that was already on the desk at day start is a
                    // permanent booth item, not a traveller document to return.
                    bool permanentDayStartGrid = IsEzicGridPaper(paper) &&
                        DocumentActionManager.WasPresentAtDayStart(booth, paper);
                    bool codeKeyReturnOwned = IsEzicGridPaper(paper) &&
                        EzicCodeKeyActionManager.HasCodeKey(booth);
                    return !IsSpyDocsPaper(paper) &&
                        !EzicDecoderActionManager.IsEzicDecoderPaper(paper) &&
                        !permanentDayStartGrid && !codeKeyReturnOwned && paper?.deskItem != null &&
                        DocumentActionManager.IsPaperInInspectionZone(booth, paper);
                }
                catch (Exception)
                {
                    return false;
                }
            });
            if (papers.Count == 0)
                return;

            ezicReturnRequested = true;
            ezicReturnBusy = true;
            ezicReturnDayId = booth.day.id;
            try
            {
                if (MainThreadUtil.Instance == null)
                    MainThreadUtil.Setup();
                MainThreadUtil.Instance.StartCoroutine(ReturnEzicItemsRoutine(booth, papers));
                Plugin.Log.LogInfo($"Ezic: requested counter return for {papers.Count} item(s) on Call next traveller.");
            }
            catch (Exception ex)
            {
                ezicReturnRequested = false;
                ezicReturnBusy = false;
                Plugin.Log.LogWarning($"Ezic: could not start counter return: {ex.Message}");
            }
        }

        private static IEnumerator ReturnEzicItemsRoutine(
            Game::play.day.booth.Booth booth,
            List<Game::play.day.booth.Paper> papers)
        {
            try
            {
                // Let the native next-traveller callback finish this frame.
                yield return null;
                while (DocumentActionManager.IsDragInProgress)
                    yield return null;

                foreach (var paper in papers)
                {
                    if (booth?.day == null || ezicReturnDayId != booth.day.id)
                        yield break;

                    var item = paper?.deskItem;
                    if (item == null ||
                        !DocumentActionManager.IsPaperInInspectionZone(booth, paper))
                        continue;

                    // Every Ezic item returned by Call next traveller uses
                    // the same item-centered counter location as the other
                    // next-traveller return paths. Retain the old per-paper
                    // positions only as a fallback.
                    var target = DocumentActionManager.GetNextTravellerCounterTarget();
                    if (target == null)
                    {
                        bool hasSavedPosition = ezicCounterPositions.TryGetValue(
                            GetCounterKey(booth, paper), out target);
                        if (!hasSavedPosition || target == null)
                        {
                            target = GiveBackActionManager.GetGiveBackTarget(booth, paper);
                            if (target != null)
                                target = new Game::app.vis.PointData(target.x + 50, target.y);
                        }
                    }

                    var start = item.autoUnclippedCenter();
                    if (target == null || start == null)
                        continue;
                    if (System.Math.Abs(start.x - target.x) < 0.5 &&
                        System.Math.Abs(start.y - target.y) < 0.5)
                        continue;

                    Plugin.Log.LogInfo(
                        $"Ezic: returning {paper.idWithIndex} from {start.x},{start.y} to counter position {target.x},{target.y}.");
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
                                Plugin.Log.LogWarning($"Ezic: counter return drag failed: {ex.Message}");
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
                        Plugin.Log.LogWarning($"Ezic: could not return {paper.idWithIndex} to the counter.");
                    else
                        Plugin.Log.LogInfo($"Ezic: {paper.idWithIndex} returned to the counter.");
                }
            }
            finally
            {
                // A new Call next traveller click gets a fresh attempt.
                ezicReturnRequested = false;
                ezicReturnBusy = false;
            }
        }

        public static void Suspend()
        {
            UnregisterAll();
        }
    }
}
