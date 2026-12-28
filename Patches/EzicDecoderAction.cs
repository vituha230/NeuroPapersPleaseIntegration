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
    internal enum EzicDecoderActionKind
    {
        Inspect,
        Align,
        Give
    }

    internal sealed class EzicDecoderAction : NeuroAction
    {
        private readonly Game::play.day.booth.Booth booth;
        private readonly Game::play.day.booth.Paper paper;
        private readonly EzicDecoderActionKind kind;

        public EzicDecoderAction(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper, EzicDecoderActionKind kind)
        {
            this.booth = booth;
            this.paper = paper;
            this.kind = kind;
        }

        internal IntPtr PaperPointer => paper.Pointer;
        internal EzicDecoderActionKind Kind => kind;

        public override string Name
        {
            get
            {
                if (kind == EzicDecoderActionKind.Inspect)
                    return ActionNames.Normalize("Inspect Ezic Decoder");
                if (kind == EzicDecoderActionKind.Align)
                    return ActionNames.Normalize("Align Ezic Decoder with passport");
                return ActionNames.Normalize("give ezic decoder to traveller");
            }
        }

        protected override string Description => Name;
        protected override JsonSchema Schema => null;

        protected override ExecutionResult Validate(ActionJData actionData)
        {
            return EzicDecoderActionManager.CanUse(booth, paper, kind)
                ? ExecutionResult.Success("Processing...")
                : ExecutionResult.Failure("The Ezic Decoder is not currently available for this action.");
        }

        protected override void Execute()
        {
            EzicDecoderActionManager.Start(booth, paper, kind);
        }
    }

    internal static class EzicDecoderActionManager
    {
        internal const string InspectContext =
            "You look at the Ezic Decoder... Looks like it can be aligned with passport to reveal something...";
        private const string EzicRevealTravelerSpecId = "EZIC_AGENT_EXT";
        private const string EzicRevealContext =
            "You aligned passport with decoder... the letters reveal word EZIC";
        private const string EzicNothingContext =
            "You aligned passport with decoder... nothing interesting is visible";

        // Latest manually positioned EzicPort item center in LogOutput.log.
        private const float AlignItemCenterX = 392.5f;
        private const float AlignItemCenterY = 218f;
        private const float PassportAlignItemCenterX = 392f;
        private const float PassportAlignItemCenterY = 198f;
        // Native drop placement can differ from the shared target by one
        // pixel after a previous return. Do not repeatedly drag an item that
        // is already at its counter slot.
        private const double CounterSnapTolerance = 2.0;

        private static readonly List<EzicDecoderAction> actions = new();
        private static int observedDayId = -1;
        private static IntPtr decoderPointer = IntPtr.Zero;

        private static bool busy;
        private static EzicDecoderActionKind busyKind;
        private static IntPtr busyPaperPointer;
        private static IntPtr busyPassportPointer;
        private static int busyDayId = -1;
        private static int sequenceId;
        private static bool actionDragSucceeded;

        private static bool returnRequested;
        private static bool returnBusy;
        private static int returnDayId = -1;
        private static IntPtr returnPaperPointer;
        private static int returnSequenceId;

        internal static bool IsBusy => busy || returnBusy || returnRequested;

        internal static bool IsEzicDecoderId(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
                return false;

            return id.StartsWith("EzicPort", StringComparison.OrdinalIgnoreCase) ||
                id.StartsWith("EzicDecoder", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsEzicDecoderPaper(Game::play.day.booth.Paper paper)
        {
            return paper != null &&
                (IsEzicDecoderId(paper.def?.id) || IsEzicDecoderId(paper.idWithIndex));
        }

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "update")]
        [HarmonyPostfix]
        private static void TrackEzicDecoder(Game::play.day.booth.Booth __instance)
        {
            Track(__instance);
        }

        [HarmonyPatch(typeof(Game::play.day.border.Border), "outerBoothButton_onClick")]
        [HarmonyPrefix]
        private static void ReturnDecoderBeforeMegaphone(
            Game::play.day.border.Border __instance)
        {
            RequestReturn(__instance?.booth);
        }

        private static void Track(Game::play.day.booth.Booth booth)
        {
            if (booth?.day == null)
            {
                if (observedDayId != -1 || actions.Count > 0 || busy ||
                    returnBusy || returnRequested)
                    ResetAll();
                return;
            }

            int dayId = booth.day.id;
            if (observedDayId != dayId)
            {
                ResetDay();
                observedDayId = dayId;
            }

            var decoder = FindDecoder(booth);
            if (decoder == null)
            {
                decoderPointer = IntPtr.Zero;
                if (returnRequested || returnBusy || returnPaperPointer != IntPtr.Zero)
                {
                    returnSequenceId++;
                    returnRequested = false;
                    returnBusy = false;
                    returnDayId = -1;
                    returnPaperPointer = IntPtr.Zero;
                }
                UnregisterAll();
                return;
            }

            if (decoderPointer != decoder.Pointer)
            {
                sequenceId++;
                returnSequenceId++;
                busy = false;
                returnRequested = false;
                returnBusy = false;
                returnDayId = -1;
                returnPaperPointer = IntPtr.Zero;
                decoderPointer = decoder.Pointer;
                UnregisterAll();
                Plugin.Log.LogInfo(
                    $"Ezic Decoder: tracking new paper {decoder.idWithIndex} on day {dayId}.");
            }

            if (returnRequested && !busy && !returnBusy && !ActionSuspension.IsSuspended)
                StartReturnRoutine(booth);

            if (ActionSuspension.IsSuspended ||
                !StartDayActionManager.CanRegisterDayActions(dayId) ||
                WebsocketConnection.Instance == null)
            {
                UnregisterAll();
                return;
            }

            EnsureAction(booth, decoder, EzicDecoderActionKind.Inspect);

            // The decoder has its own traveller handoff. Do not require a
            // passport, a decided visa document, or generic give-back eligibility.
            if (booth.travelerEnt != null)
                EnsureAction(booth, decoder, EzicDecoderActionKind.Give);
            else
                UnregisterKind(EzicDecoderActionKind.Give);

            // Keep the alignment action registered for the whole traveller
            // encounter. Passport dragging temporarily makes the passport
            // not ready, but repeatedly unregistering/re-registering the
            // decoder action during that drag causes action churn.
            if (booth.travelerEnt != null)
                EnsureAction(booth, decoder, EzicDecoderActionKind.Align);
            else
                UnregisterKind(EzicDecoderActionKind.Align);
        }

        internal static bool CanUse(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper, EzicDecoderActionKind kind)
        {
            if (booth?.day == null || paper == null || busy || returnBusy ||
                returnRequested || ActionSuspension.IsSuspended ||
                !StartDayActionManager.CanRegisterDayActions(booth.day.id) ||
                !IsReady(paper) || DocumentActionManager.IsDragInProgress ||
                GiveBackActionManager.IsBusy || EzicActionManager.IsBusy ||
                EzicCodeKeyActionManager.IsBusy)
                return false;

            var decoder = FindDecoder(booth);
            if (decoder == null || decoder.Pointer != paper.Pointer)
                return false;

            if (kind == EzicDecoderActionKind.Give && booth.travelerEnt == null)
                return false;
            if (kind == EzicDecoderActionKind.Align && FindAvailablePassport(booth) == null)
                return false;
            return true;
        }

        internal static void Start(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper, EzicDecoderActionKind kind)
        {
            if (!CanUse(booth, paper, kind))
                return;

            var passport = kind == EzicDecoderActionKind.Align
                ? FindAvailablePassport(booth)
                : null;
            if (kind == EzicDecoderActionKind.Align && passport == null)
                return;

            busy = true;
            busyKind = kind;
            busyPaperPointer = paper.Pointer;
            busyPassportPointer = passport?.Pointer ?? IntPtr.Zero;
            busyDayId = booth.day.id;
            sequenceId++;
            int currentSequence = sequenceId;

            try
            {
                if (MainThreadUtil.Instance == null)
                    MainThreadUtil.Setup();
                MainThreadUtil.Instance.StartCoroutine(
                    RunAction(booth, paper, passport, kind, currentSequence));
                Plugin.Log.LogInfo(
                    $"Ezic Decoder: {kind} action started; paper={paper.idWithIndex}; day={busyDayId}.");
            }
            catch (Exception ex)
            {
                if (currentSequence == sequenceId)
                    busy = false;
                Plugin.Log.LogWarning($"Ezic Decoder: could not start {kind} action: {ex.Message}");
            }
        }

        private static IEnumerator RunAction(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper, Game::play.day.booth.Paper passport,
            EzicDecoderActionKind kind, int currentSequence)
        {
            IEnumerator routine = kind == EzicDecoderActionKind.Inspect
                ? InspectRoutine(booth, paper, currentSequence)
                : kind == EzicDecoderActionKind.Align
                    ? AlignRoutine(booth, paper, passport, currentSequence)
                    : GiveRoutine(booth, paper, currentSequence);

            try
            {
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
                        Plugin.Log.LogWarning($"Ezic Decoder: {kind} action failed: {ex}");
                        break;
                    }
                    if (!moved)
                        break;
                    yield return current;
                }
            }
            finally
            {
                (routine as IDisposable)?.Dispose();
                if (currentSequence == sequenceId)
                {
                    busy = false;
                    busyPaperPointer = IntPtr.Zero;
                    busyPassportPointer = IntPtr.Zero;
                    busyDayId = -1;
                }
            }
        }

        private static IEnumerator InspectRoutine(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper, int currentSequence)
        {
            var target = DocumentActionManager.FindInspectionTarget(booth, paper);
            var dragRoutine = DragItem(paper, target);
            try
            {
                while (dragRoutine.MoveNext())
                    yield return dragRoutine.Current;
            }
            finally
            {
                (dragRoutine as IDisposable)?.Dispose();
            }
            if (!actionDragSucceeded || currentSequence != sequenceId || booth?.day == null ||
                booth.day.id != busyDayId || paper.Pointer != busyPaperPointer)
                yield break;

            yield return new WaitForSecondsRealtime(0.5f);
            if (currentSequence == sequenceId && booth?.day != null &&
                booth.day.id == busyDayId && paper.Pointer == busyPaperPointer)
                NeuroContext.Support(InspectContext, false);
        }

        private static IEnumerator AlignRoutine(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper, Game::play.day.booth.Paper passport,
            int currentSequence)
        {
            if (currentSequence != sequenceId || booth?.day == null ||
                booth.day.id != busyDayId || paper.Pointer != busyPaperPointer)
                yield break;

            passport = FindPaperByPointer(booth, busyPassportPointer);
            if (passport == null || !IsPassportPaper(passport) || !IsReady(passport))
            {
                Plugin.Log.LogWarning("Ezic Decoder: passport is no longer available for alignment.");
                yield break;
            }

            // The extension traveller ID identifies the passport that produces
            // the EZIC combination. Keep the traveller pointer as well so a
            // later traveller cannot inherit this result.
            var alignmentTraveler = GetTraveler(booth);
            IntPtr alignmentTravelerPointer = alignmentTraveler?.Pointer ?? IntPtr.Zero;
            bool revealsEzic = IsEzicRevealPassport(booth, passport);
            Plugin.Log.LogInfo(
                $"Ezic Decoder: alignment traveller={alignmentTraveler?.specId}; " +
                $"passport={passport.idWithIndex}; ezicReveal={revealsEzic}.");

            // Position the passport first. If this drag fails, do not move the
            // decoder: the two items must be aligned as a pair.
            var passportTarget = new Game::app.vis.PointData(
                PassportAlignItemCenterX, PassportAlignItemCenterY);
            Plugin.Log.LogInfo(
                $"Ezic Decoder: positioning {passport.idWithIndex} first at item center={Point(passportTarget)}.");
            var passportDragRoutine = DragItem(passport, passportTarget, true);
            try
            {
                while (passportDragRoutine.MoveNext())
                    yield return passportDragRoutine.Current;
            }
            finally
            {
                (passportDragRoutine as IDisposable)?.Dispose();
            }

            if (!actionDragSucceeded || currentSequence != sequenceId ||
                booth?.day == null || booth.day.id != busyDayId ||
                paper.Pointer != busyPaperPointer)
                yield break;

            // Allow the native passport drop callbacks to settle before the
            // decoder drag begins.
            yield return null;
            passport = FindPaperByPointer(booth, busyPassportPointer);
            if (passport == null || !IsPassportPaper(passport) ||
                passport.deskItem == null || currentSequence != sequenceId ||
                booth?.day == null || booth.day.id != busyDayId ||
                paper.Pointer != busyPaperPointer)
                yield break;

            var passportCenter = passport.deskItem?.autoUnclippedCenter();
            if (passportCenter == null ||
                System.Math.Abs(passportTarget.x - passportCenter.x) > 0.5 ||
                System.Math.Abs(passportTarget.y - passportCenter.y) > 0.5)
            {
                actionDragSucceeded = false;
                Plugin.Log.LogWarning(
                    $"Ezic Decoder: passport did not remain at {Point(passportTarget)}; decoder drag cancelled.");
                yield break;
            }

            Plugin.Log.LogInfo(
                $"Ezic Decoder: passport positioned at {Point(passportCenter)}; starting decoder drag.");
            var target = new Game::app.vis.PointData(AlignItemCenterX, AlignItemCenterY);
            Plugin.Log.LogInfo(
                $"Ezic Decoder: aligning {paper.idWithIndex} with {passport.idWithIndex}; target item center={Point(target)}.");
            var dragRoutine = DragItem(paper, target, true);
            try
            {
                while (dragRoutine.MoveNext())
                    yield return dragRoutine.Current;
            }
            finally
            {
                (dragRoutine as IDisposable)?.Dispose();
            }
            if (!actionDragSucceeded || currentSequence != sequenceId)
                yield break;

            // Native drop callbacks can still be finishing when the drag
            // routine returns. Give the combination a moment to appear, then
            // report the result for the same passport and traveller.
            yield return new WaitForSecondsRealtime(0.5f);
            if (currentSequence != sequenceId || booth?.day == null ||
                booth.day.id != busyDayId || paper.Pointer != busyPaperPointer)
                yield break;

            passport = FindPaperByPointer(booth, busyPassportPointer);
            if (passport == null || !IsPassportPaper(passport))
                yield break;

            var currentTraveler = GetTraveler(booth);
            if (alignmentTravelerPointer != IntPtr.Zero &&
                (currentTraveler == null ||
                currentTraveler.Pointer != alignmentTravelerPointer))
                yield break;

            bool showEzicReveal = revealsEzic &&
                IsEzicRevealPassport(booth, passport);
            NeuroContext.Support(showEzicReveal ? EzicRevealContext : EzicNothingContext, false);
            Plugin.Log.LogInfo(
                $"Ezic Decoder: alignment context sent; ezicReveal={showEzicReveal}; " +
                $"passport={passport.idWithIndex}; traveller={currentTraveler?.specId}.");
        }

        private static IEnumerator GiveRoutine(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper, int currentSequence)
        {
            var routine = GiveBackActionManager.GiveBackDocument(booth, paper, true);
            try
            {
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
                        Plugin.Log.LogWarning($"Ezic Decoder: give-back failed: {ex}");
                        break;
                    }
                    if (!moved)
                        break;
                    yield return current;
                }
            }
            finally
            {
                (routine as IDisposable)?.Dispose();
            }

            if (currentSequence != sequenceId)
                yield break;

            var item = paper?.deskItem;
            bool given = item == null || item.get_wasGiven() ||
                FindPaperByPointer(booth, paper.Pointer) == null;
            if (given)
                NeuroContext.Support("Gave Ezic Decoder to traveller", false);
            else
                Plugin.Log.LogWarning("Ezic Decoder: native give-back did not confirm the return; action can be retried.");
        }

        private static IEnumerator DragItem(Game::play.day.booth.Paper paper,
            Game::app.vis.PointData target, bool exactItemCenter = false)
        {
            actionDragSucceeded = false;
            var item = paper?.deskItem;
            if (item == null || target == null)
            {
                Plugin.Log.LogWarning("Ezic Decoder: drag geometry is unavailable.");
                yield break;
            }

            int attempts = exactItemCenter ? 3 : 1;
            for (int attempt = 0; attempt < attempts; attempt++)
            {
                var start = item?.autoUnclippedCenter();
                if (item == null || start == null)
                {
                    actionDragSucceeded = false;
                    Plugin.Log.LogWarning("Ezic Decoder: drag geometry is unavailable.");
                    yield break;
                }

                actionDragSucceeded = false;
                bool dragFailed = false;
                var routine = DocumentActionManager.DragWithNativeReact(
                    item, start, target, exactItemCenter ? target : null);
                try
                {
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
                            dragFailed = true;
                            Plugin.Log.LogWarning($"Ezic Decoder: native drag failed: {ex.Message}");
                            break;
                        }
                        if (!moved)
                            break;
                        yield return current;
                    }
                }
                finally
                {
                    (routine as IDisposable)?.Dispose();
                }

                actionDragSucceeded = !dragFailed && DocumentActionManager.nativeDragSucceeded;
                if (!actionDragSucceeded)
                {
                    Plugin.Log.LogWarning($"Ezic Decoder: native drag did not complete for {paper?.idWithIndex}; action can be retried.");
                    yield break;
                }

                if (!exactItemCenter)
                    yield break;

                // endCustomDrag can apply a final native placement snap after
                // the helper's correction. Verify the settled center and retry
                // rather than starting the next item from a drifted position.
                yield return new WaitForSecondsRealtime(0.25f);
                item = paper?.deskItem;
                var settledCenter = item?.autoUnclippedCenter();
                if (item == null || settledCenter == null)
                {
                    actionDragSucceeded = false;
                    Plugin.Log.LogWarning($"Ezic Decoder: {paper?.idWithIndex} disappeared during exact drag settling.");
                    yield break;
                }

                double errorX = target.x - settledCenter.x;
                double errorY = target.y - settledCenter.y;
                if (System.Math.Abs(errorX) <= 0.5 && System.Math.Abs(errorY) <= 0.5)
                {
                    Plugin.Log.LogInfo(
                        $"Ezic Decoder: exact drag settled for {paper.idWithIndex} at {Point(settledCenter)} on attempt {attempt + 1}.");
                    yield break;
                }

                Plugin.Log.LogInfo(
                    $"Ezic Decoder: native drop shifted {paper.idWithIndex} to {Point(settledCenter)}; retrying exact drag (attempt {attempt + 2}).");
            }

            actionDragSucceeded = false;
            Plugin.Log.LogWarning($"Ezic Decoder: could not settle {paper?.idWithIndex} at the requested item center; action can be retried.");
        }

        private static void RequestReturn(Game::play.day.booth.Booth booth)
        {
            if (booth?.day == null || ActionSuspension.IsSuspended ||
                returnBusy || returnRequested)
                return;

            var decoder = FindDecoder(booth);
            if (decoder == null)
                return;

            Game::app.vis.PointData currentCenter = null;
            try
            {
                currentCenter = decoder.deskItem?.autoUnclippedCenter();
            }
            catch (Exception)
            {
                // If geometry is temporarily unavailable, let the normal
                // return routine re-check it after the native callback.
            }
            var counterTarget = DocumentActionManager.GetNextTravellerCounterTarget();
            if (IsAtCounter(currentCenter, counterTarget))
            {
                Plugin.Log.LogInfo(
                    $"Ezic Decoder: already at the next-traveller counter; skipping return drag.");
                return;
            }

            returnRequested = true;
            returnDayId = booth.day.id;
            returnPaperPointer = decoder.Pointer;
            returnSequenceId++;
            if (!busy)
                StartReturnRoutine(booth);
            Plugin.Log.LogInfo(
                $"Ezic Decoder: requested counter return on megaphone; paper={decoder.idWithIndex}; day={returnDayId}.");
        }

        private static void StartReturnRoutine(Game::play.day.booth.Booth booth)
        {
            if (returnBusy || booth?.day == null || !returnRequested)
                return;
            var decoder = FindPaperByPointer(booth, returnPaperPointer);
            if (decoder == null)
            {
                returnRequested = false;
                returnPaperPointer = IntPtr.Zero;
                returnDayId = -1;
                return;
            }

            returnBusy = true;
            returnSequenceId++;
            int currentSequence = returnSequenceId;
            try
            {
                if (MainThreadUtil.Instance == null)
                    MainThreadUtil.Setup();
                MainThreadUtil.Instance.StartCoroutine(
                    ReturnRoutine(booth, currentSequence));
            }
            catch (Exception ex)
            {
                returnBusy = false;
                returnRequested = false;
                Plugin.Log.LogWarning($"Ezic Decoder: could not start counter return: {ex.Message}");
            }
        }

        private static IEnumerator ReturnRoutine(Game::play.day.booth.Booth booth,
            int currentSequence)
        {
            try
            {
                // Let the native megaphone callback finish this frame.
                yield return null;
                while (currentSequence == returnSequenceId &&
                    (DocumentActionManager.IsDragInProgress ||
                    GiveBackActionManager.IsBusy || EzicActionManager.IsBusy ||
                    EzicCodeKeyActionManager.IsBusy || busy))
                    yield return null;

                if (currentSequence != returnSequenceId || booth?.day == null ||
                    booth.day.id != returnDayId)
                    yield break;

                var paper = FindPaperByPointer(booth, returnPaperPointer);
                if (paper == null || !IsEzicDecoderPaper(paper))
                    yield break;
                var item = paper.deskItem;
                if (item == null || item.get_wasGiven())
                    yield break;

                var start = item.autoUnclippedCenter();
                var target = DocumentActionManager.GetNextTravellerCounterTarget();
                if (start == null || target == null)
                {
                    Plugin.Log.LogWarning("Ezic Decoder: counter-return geometry is unavailable.");
                    yield break;
                }
                if (IsAtCounter(start, target))
                {
                    Plugin.Log.LogInfo(
                        $"Ezic Decoder: already at the counter; skipping return drag.");
                    yield break;
                }

                Plugin.Log.LogInfo(
                    $"Ezic Decoder: returning {paper.idWithIndex} from {Point(start)} to counter {Point(target)}.");
                var routine = DocumentActionManager.DragWithNativeReact(item, start, target);
                bool dragFailed = false;
                try
                {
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
                            Plugin.Log.LogWarning($"Ezic Decoder: counter-return drag failed: {ex.Message}");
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
                    (routine as IDisposable)?.Dispose();
                }

                if (dragFailed || !DocumentActionManager.nativeDragSucceeded)
                    Plugin.Log.LogWarning("Ezic Decoder: could not return the item to the counter.");
                else
                    Plugin.Log.LogInfo("Ezic Decoder: item returned to the counter.");
            }
            finally
            {
                if (currentSequence == returnSequenceId)
                {
                    returnBusy = false;
                    returnRequested = false;
                    returnDayId = -1;
                    returnPaperPointer = IntPtr.Zero;
                }
            }
        }

        private static bool IsAtCounter(Game::app.vis.PointData start,
            Game::app.vis.PointData target)
        {
            return start != null && target != null &&
                Math.Abs(start.x - target.x) <= CounterSnapTolerance &&
                Math.Abs(start.y - target.y) <= CounterSnapTolerance;
        }

        private static Game::play.day.booth.Paper FindDecoder(
            Game::play.day.booth.Booth booth)
        {
            return FindPapers(booth).Find(IsEzicDecoderPaper);
        }

        private static Game::play.day.booth.Paper FindAvailablePassport(
            Game::play.day.booth.Booth booth)
        {
            return FindPapers(booth).Find(paper => IsPassportPaper(paper) && IsReady(paper));
        }

        private static Game::play.day.Traveler GetTraveler(
            Game::play.day.booth.Booth booth)
        {
            return booth?.engine?.env?.traveler ?? booth?.travelerEnt?.traveler;
        }

        private static bool IsEzicRevealPassport(
            Game::play.day.booth.Booth booth, Game::play.day.booth.Paper passport)
        {
            if (!IsPassportPaper(passport))
                return false;

            var traveler = GetTraveler(booth);
            if (traveler == null || !HasEzicRevealTravelerId(traveler))
                return false;

            // A paper normally belongs to the current booth traveller. If the
            // native paper environment exposes a different traveller, do not
            // attribute that passport's alignment to the EZIC agent.
            var passportTraveler = passport.boothEnv?.traveler;
            return passportTraveler == null ||
                passportTraveler.Pointer == traveler.Pointer;
        }

        private static bool HasEzicRevealTravelerId(Game::play.day.Traveler traveler)
        {
            return traveler != null &&
                (string.Equals(traveler.specId, EzicRevealTravelerSpecId,
                    StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(traveler.special, EzicRevealTravelerSpecId,
                    StringComparison.OrdinalIgnoreCase));
        }

        private static bool IsPassportPaper(Game::play.day.booth.Paper paper)
        {
            return paper != null &&
                (string.Equals(paper.def?.id, "Passport", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(paper.idWithIndex, "Passport", StringComparison.OrdinalIgnoreCase));
        }

        private static Game::play.day.booth.Paper FindPaperByPointer(
            Game::play.day.booth.Booth booth, IntPtr pointer)
        {
            if (pointer == IntPtr.Zero)
                return null;
            return FindPapers(booth).Find(paper => paper.Pointer == pointer);
        }

        private static List<Game::play.day.booth.Paper> FindPapers(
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
                    if (paper != null)
                        papers.Add(paper);
                }
                catch (Exception)
                {
                }
                node = node.next;
            }
            return papers;
        }

        private static bool IsReady(Game::play.day.booth.Paper paper)
        {
            try
            {
                var item = paper?.deskItem;
                return item != null && item.visible &&
                    item.state == Game::data.DeskItemState.NORMAL &&
                    !item.dragging && !item.get_isGiving() && !item.get_isHiding() &&
                    !item.autoIsAnimating() && !item.get_wasGiven();
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void EnsureAction(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper, EzicDecoderActionKind kind)
        {
            if (actions.Exists(action => action.Kind == kind &&
                action.PaperPointer == paper.Pointer))
                return;

            UnregisterKind(kind);
            var action = new EzicDecoderAction(booth, paper, kind);
            NeuroActionHandler.RegisterActions(action);
            actions.Add(action);
            Plugin.Log.LogInfo($"Registered player action '{action.Name}'.");
        }

        private static void UnregisterKind(EzicDecoderActionKind kind)
        {
            for (int i = actions.Count - 1; i >= 0; i--)
            {
                if (actions[i].Kind != kind)
                    continue;
                if (WebsocketConnection.Instance != null)
                    NeuroActionHandler.UnregisterActions(actions[i]);
                actions.RemoveAt(i);
            }
        }

        private static void UnregisterAll()
        {
            if (WebsocketConnection.Instance != null && actions.Count > 0)
                NeuroActionHandler.UnregisterActions(actions.ToArray());
            actions.Clear();
        }

        private static void ResetDay()
        {
            sequenceId++;
            returnSequenceId++;
            busy = false;
            busyPaperPointer = IntPtr.Zero;
            busyPassportPointer = IntPtr.Zero;
            busyDayId = -1;
            decoderPointer = IntPtr.Zero;
            returnRequested = false;
            returnBusy = false;
            returnDayId = -1;
            returnPaperPointer = IntPtr.Zero;
            UnregisterAll();
        }

        private static void ResetAll()
        {
            ResetDay();
            observedDayId = -1;
        }

        public static void Suspend()
        {
            UnregisterAll();
        }

        private static string Point(Game::app.vis.PointData point)
        {
            return point == null ? "null" : $"{point.x},{point.y}";
        }
    }
}
