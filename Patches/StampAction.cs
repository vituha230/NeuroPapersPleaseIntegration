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
    internal sealed class StampAction : NeuroAction
    {
        private readonly Game::play.day.booth.Booth booth;
        private readonly Game::play.day.booth.Paper paper;
        private readonly string actionName;
        private readonly bool reason;

        public StampAction(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper, bool approved)
            : this(booth, paper, approved, false)
        {
        }

        public StampAction(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper, bool approved, bool reason)
        {
            this.booth = booth;
            this.paper = paper;
            this.reason = reason;
            Approved = approved;
            actionName = ActionNames.Normalize(BuildActionName(booth, paper, approved, reason));
        }

        public bool Approved { get; }
        internal bool IsReason => reason;
        internal IntPtr PaperPointer => paper.Pointer;
        public override string Name => actionName;
        protected override string Description
        {
            get
            {
                if (reason)
                    return "Stamp the visa document with a reason for denial (use match_discrepancy action to find discrepancies before use)";
                if (Approved)
                    return "Stamp the visa document as approved";

                string description = "Stamp the visa document as denied";
                if (booth?.day != null && booth.day.id >= 18)
                    description += ". Current day rules require you to stamp reason for denial if entry is denied (use stamp_reason_for_denial action)";
                return description;
            }
        }
        protected override JsonSchema Schema => null;

        protected override ExecutionResult Validate(ActionJData actionData)
        {
            if (reason && !StampActionManager.CanUseReasonStamp(booth, paper))
                return ExecutionResult.Failure("Cannot give reason for denial yet. Need to match discrepancies first (use match_discrepancy action)");
            if (DocumentActionManager.IsDragInProgress || DocumentActionManager.IsInspectionBusy ||
                GiveBackActionManager.IsBusy)
                return ExecutionResult.Failure("Another document action is still in progress, wait a little");
            return ExecutionResult.Success("Processing...");
        }

        protected override void Execute()
        {
            StampActionManager.Start(booth, paper, Approved, reason);
        }

        private static string BuildActionName(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper, bool approved, bool reason)
        {
            string friendlyName = FriendlyDocumentName(paper.def?.id);
            if ((StampActionManager.IsPezpert(paper) || StampActionManager.IsVisaSlip(paper)) &&
                HasOtherVisaDocument(booth, paper))
                friendlyName = "visa (" + (paper.idWithIndex ?? paper.def?.id ?? "Pezpert") + ")";
            if (reason)
                return "Stamp reason for denial" +
                    (string.Equals(friendlyName, "visa", StringComparison.Ordinal)
                        ? string.Empty : " " + friendlyName);
            return (approved ? "Approve " : "Deny ") + friendlyName;
        }

        private static bool HasOtherVisaDocument(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper)
        {
            var node = booth?.papers?.h;
            for (int i = 0; node != null && i < 40; i++)
            {
                try
                {
                    var other = ((Il2CppObjectBase)node.item).Cast<Game::play.day.booth.Paper>();
                    if (other != null && other.Pointer != paper.Pointer && StampActionManager.IsVisaDocument(other))
                        return true;
                }
                catch (Exception)
                {
                }
                node = node.next;
            }
            return false;
        }

        private static string FriendlyDocumentName(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
                return "document";
            if (string.Equals(id, "Passport", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(id, "Pezpert", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(id, "VisaSlip", StringComparison.OrdinalIgnoreCase))
                return "visa";
            return char.ToLowerInvariant(id[0]) + id.Substring(1);
        }
    }

    internal static class StampActionManager
    {
        private static readonly List<StampAction> registeredActions = new();
        private static readonly HashSet<string> busyActions = new();
        private sealed class StampProcess
        {
            internal int Generation;
            internal string Key;
            internal bool Running = true;
        }

        private static StampProcess activeStampProcess;
        private static int stampGeneration;
        private static IntPtr activeTravelerPointer;
        private static int activeDayId = -1;
        private static string registeredVisaSignature;
        internal static bool IsBusy => activeStampProcess != null;

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "update")]
        [HarmonyPostfix]
        private static void TrackStampActions(Game::play.day.booth.Booth __instance)
        {
            Track(__instance);
        }

        private static void Track(Game::play.day.booth.Booth booth)
        {
            if (ActionSuspension.IsSuspended)
                return;

            if (booth?.day == null || booth.papers?.length <= 0)
                return;

            if (GiveBackActionManager.IsAwaitingNextTraveler)
            {
                if (registeredActions.Count > 0 || activeTravelerPointer != IntPtr.Zero)
                    Reset();
                return;
            }

            var documents = new List<Game::play.day.booth.Paper>();
            var node = booth.papers?.h;
            for (int i = 0; node != null && i < 40; i++)
            {
                try
                {
                    var paper = ((Il2CppObjectBase)node.item).Cast<Game::play.day.booth.Paper>();
                    if (IsVisaDocument(paper))
                        documents.Add(paper);
                }
                catch (Exception)
                {
                }
                node = node.next;
            }

            if (documents.Count == 0)
            {
                if (registeredActions.Count > 0 || activeTravelerPointer != IntPtr.Zero ||
                    registeredVisaSignature != null)
                    Reset();
                return;
            }

            IntPtr travelerPointer = documents[0].boothEnv?.traveler?.Pointer ?? IntPtr.Zero;
            if (activeDayId != booth.day.id || activeTravelerPointer != travelerPointer)
            {
                UnregisterAll();
                CancelPendingStamp();
                activeDayId = booth.day.id;
                activeTravelerPointer = travelerPointer;
            }

            string visaSignature = VisaSignature(documents);
            if (registeredVisaSignature != visaSignature)
            {
                UnregisterAll();
                CancelPendingStamp();
                registeredVisaSignature = visaSignature;
            }

            if (WebsocketConnection.Instance == null)
                return;

            foreach (var paper in documents)
            {
                RegisterAction(booth, paper, true);
                RegisterAction(booth, paper, false);
                if (CanOfferReasonStamp(booth, paper))
                    RegisterAction(booth, paper, false, true);
                else
                    UnregisterReasonAction(paper.Pointer);
            }
        }

        private static void RegisterAction(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper, bool approved, bool reason = false)
        {
            if (!IsVisaDocument(paper) || (reason && !CanOfferReasonStamp(booth, paper)))
                return;

            string key = Key(paper, approved, reason);
            if (busyActions.Contains(key) ||
                registeredActions.Exists(action => action.PaperPointer == paper.Pointer &&
                    action.Approved == approved && action.IsReason == reason))
                return;

            var action = new StampAction(booth, paper, approved, reason);
            NeuroActionHandler.RegisterActions(action);
            registeredActions.Add(action);
            Plugin.Log.LogInfo($"Registered player action '{action.Name}'.");
        }

        public static void Start(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper, bool approved, bool reason = false)
        {
            if (!IsVisaDocument(paper) || ActionSuspension.IsSuspended || paper?.deskItem == null ||
                GiveBackActionManager.IsAwaitingNextTraveler || GiveBackActionManager.IsBusy ||
                DocumentActionManager.IsDragInProgress || DocumentActionManager.IsInspectionBusy ||
                (reason && !CanUseReasonStamp(booth, paper)))
                return;

            string key = Key(paper, approved, reason);
            StampProcess previous = activeStampProcess;
            if (previous != null)
                Plugin.Log.LogInfo($"Superseding pending stamp action {previous.Key} with {key}.");

            var process = new StampProcess
            {
                Generation = ++stampGeneration,
                Key = key
            };
            activeStampProcess = process;
            busyActions.Clear();
            busyActions.Add(key);
            if (MainThreadUtil.Instance == null)
                MainThreadUtil.Setup();
            MainThreadUtil.Instance.StartCoroutine(
                RunStampAction(booth, paper, approved, reason, process, previous));
        }

        private static IEnumerator RunStampAction(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper, bool approved, bool reason,
            StampProcess process, StampProcess previous)
        {
            try
            {
                // Let the superseded process leave its native drag and restore
                // its input state before the new process touches the desk.
                while (previous != null && previous.Running)
                    yield return null;

                if (!IsCurrent(process))
                    yield break;

                var routine = StampAndSend(booth, paper, approved, reason, process);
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
                        Plugin.Log.LogWarning($"Stamp action failed for {paper.def?.id}: {ex}");
                        break;
                    }
                    if (!moved)
                        break;
                    yield return current;
                }
            }
            finally
            {
                process.Running = false;
                if (activeStampProcess == process)
                {
                    busyActions.Remove(process.Key);
                    activeStampProcess = null;
                }
            }
        }

        private static bool IsCurrent(StampProcess process)
        {
            return process != null && process.Running &&
                activeStampProcess == process && process.Generation == stampGeneration;
        }

        private static void CancelPendingStamp()
        {
            // Keep the old process object as the predecessor so a subsequent
            // action waits for its native-drag cleanup before continuing.
            stampGeneration++;
            busyActions.Clear();
        }

        private static IEnumerator StampAndSend(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper, bool approved, bool reason,
            StampProcess process)
        {
            bool success = false;
            try
            {
                if (!IsCurrent(process))
                    yield break;

                if (reason)
                {
                    var reasonRoutine = ReasonStampAndSend(booth, paper, process);
                    while (reasonRoutine.MoveNext())
                        yield return reasonRoutine.Current;
                    success = true;
                    yield break;
                }

                var bar = ((Il2CppObjectBase)booth.stampBar).Cast<Game::play.day.booth.StampBar>();
                if (bar == null)
                {
                    Plugin.Log.LogWarning($"{paper.def?.id}: stamp bar is unavailable.");
                    yield break;
                }

                if (!bar.get_open() && !bar.autoIsAnimating())
                {
                    Plugin.Log.LogInfo($"{paper.def?.id}: opening the stamp bar through its native click callback.");
                    bar.approveDenyBarPieces_onClickBar();
                }

                bool open = false;
                for (int i = 0; i < 60; i++)
                {
                    if (!IsCurrent(process))
                        yield break;
                    if (bar.get_open() && !bar.autoIsAnimating())
                    {
                        open = true;
                        break;
                    }
                    yield return new WaitForSecondsRealtime(0.05f);
                }
                if (!IsCurrent(process))
                    yield break;
                if (!open)
                {
                    Plugin.Log.LogWarning($"{paper.def?.id}: stamp bar did not finish opening.");
                    yield break;
                }

                var stamp = approved ? bar.approveStamp : bar.denyStamp;
                if (stamp == null)
                {
                    Plugin.Log.LogWarning($"{paper.def?.id}: requested stamp is unavailable.");
                    yield break;
                }

                var item = paper.deskItem;
                var initialRect = item.worldRect();
                var initialWorld = item.worldPos();
                if (initialRect != null &&
                    (initialRect.w < 100 || initialRect.h < 100 ||
                     (initialWorld != null && initialWorld.y > 200)))
                {
                    // A passport can still be in the carousel when Approve
                    // is invoked without Inspect. Move it to the native desk
                    // work area first so the stamp drag starts from a mounted
                    // document rather than a tiny clipped carousel rect.
                    var workTarget = GetDeskWorkTarget(booth);
                    var workStart = item.autoUnclippedCenter();
                    if (workTarget != null && workStart != null)
                    {
                        Plugin.Log.LogInfo($"{paper.def?.id}: preparing uninspected passport at {Point(initialWorld)}; desk work target={Point(workTarget)}.");
                        var prepareRoutine = RunStampDrag(process, item, workStart, workTarget);
                        while (prepareRoutine.MoveNext())
                            yield return prepareRoutine.Current;
                        if (!IsCurrent(process))
                            yield break;
                        if (!DocumentActionManager.nativeDragSucceeded)
                        {
                            Plugin.Log.LogWarning($"{paper.def?.id}: could not move the passport to the desk work area.");
                            yield break;
                        }
                        yield return new WaitForSecondsRealtime(0.2f);
                        if (!IsCurrent(process))
                            yield break;
                    }
                }

                for (int attempt = 0; attempt < 3; attempt++)
                {
                    if (!IsCurrent(process))
                        yield break;
                    var itemRect = item.worldRect();
                    var stampRect = stamp.worldRect();
                    if (itemRect == null || stampRect == null)
                        break;

                    var stampClick = stamp.autoClickWorldPos();
                    var visaCenter = item.visaCenter ?? paper.def?.visaCenter;
                    double fullWidth = item.width() > 0 ? item.width() : itemRect.w;
                    double fullHeight = item.height() > 0 ? item.height() : itemRect.h;
                    // Visually tuned native-drag offsets for Approve/Deny.
                    // Native dragging subtracts the grab offset from the pointer
                    // target: X is half the passport width and Y is one quarter
                    // of its height. Adjust both with the desired target if needed.
                    double dragOffsetX = fullWidth / 2;
                    double dragOffsetY = fullHeight / 4;
                    double desiredX;
                    double desiredY;
                    if (stampClick != null && visaCenter != null)
                    {
                        // visaCenter is the document-local center of the
                        // entry-visa page. Convert that center to the drag's
                        // top-left target using the native stamp work point.
                        desiredX = stampClick.x - visaCenter.x;
                        // Tuned vertical visa placement for Approve/Deny:
                        // keep the +visaCenter.y / 8 offset unless the visual
                        // alignment regresses; adjust it here if necessary.
                        desiredY = stampClick.y + visaCenter.y / 8;
                    }
                    else
                    {
                        // Fallback equivalent of the primary branch: use the
                        // stamp rectangle center as the click position and the
                        // passport's quarter-height entry anchor as visaCenter.
                        // Keep the same "subtract half of visaCenter.y" logic.
                        double fallbackClickY = stampRect.y + stampRect.h / 2;
                        double fallbackVisaCenterY = fullHeight / 4;
                        desiredX = stampRect.x + stampRect.w / 2 - fullWidth / 2;
                        desiredY = fallbackClickY - fallbackVisaCenterY / 2;
                    }
                    var currentWorld = item.worldPos();
                    double currentX = currentWorld?.x ?? itemRect.x;
                    double currentY = currentWorld?.y ?? itemRect.y;
                    double errorX = desiredX - currentX;
                    double errorY = desiredY - currentY;
                    Plugin.Log.LogInfo($"{paper.def?.id}: stamp positioning attempt {attempt + 1}; passportRect={Rect(itemRect)}; passportWorld={Point(currentWorld)}; stampRect={Rect(stampRect)}; stampClick={Point(stampClick)}; visaCenter={Point(visaCenter)}; innerHeight={item.innerHeight()}; fullHeight={item.height()}; desired={desiredX},{desiredY}; error={errorX},{errorY}.");
                    if (System.Math.Abs(errorX) < 3 && System.Math.Abs(errorY) < 3)
                        break;

                    // Native dragging uses a pointer position and subtracts
                    // the grab offset. Use a quarter-height vertical offset
                    // so the visa area finishes at the requested position.
                    var start = new Game::app.vis.PointData(
                        currentX + dragOffsetX, currentY + dragOffsetY);
                    var target = new Game::app.vis.PointData(
                        desiredX + dragOffsetX, desiredY + dragOffsetY);
                    Plugin.Log.LogInfo($"{paper.def?.id}: dragging with quarter-height offset {dragOffsetX},{dragOffsetY} to pointer target {Point(target)}.");
                    var dragRoutine = RunStampDrag(process, item, start, target);
                    while (dragRoutine.MoveNext())
                        yield return dragRoutine.Current;
                    if (!IsCurrent(process))
                        yield break;
                    if (!DocumentActionManager.nativeDragSucceeded)
                    {
                        Plugin.Log.LogWarning($"{paper.def?.id}: could not drag the passport into stamping position.");
                        yield break;
                    }
                    yield return new WaitForSecondsRealtime(0.1f);
                    if (!IsCurrent(process))
                        yield break;
                }

                if (!IsCurrent(process))
                    yield break;
                Plugin.Log.LogInfo($"{paper.def?.id}: stamping {paper.idWithIndex} with {(approved ? "Approve" : "Deny")}; passportWorld={Point(item.worldPos())}; passportRect={Rect(item.worldRect())}; stampRect={Rect(stamp.worldRect())}; click={Point(stamp.autoClickWorldPos())}.");
                ClickStamp(stamp);
                yield return new WaitForSecondsRealtime(0.75f);
                if (!IsCurrent(process))
                    yield break;

                var approval = booth.engine?.getPaperApproval(paper.idWithIndex);
                bool applied = approved ? approval?.isApproved() == true : approval?.isDenied() == true;
                Plugin.Log.LogInfo($"{paper.def?.id}: stamp completed; stamping={stamp.get_stamping()}; approval={approval?.ToString()}; applied={applied}.");
                if (!applied)
                {
                    Plugin.Log.LogWarning($"{paper.def?.id}: the game did not record the stamp; position the passport under the stamp and retry.");
                    yield break;
                }

                success = true;
                NeuroContext.Support(approved ? "Approved visa" : "Denied visa");
                Plugin.Log.LogInfo($"{paper.def?.id}: {(approved ? "approved" : "denied")} action completed.");
            }
            finally
            {
                if (!success && activeStampProcess == process)
                    Plugin.Log.LogInfo($"Stamp action finished without a recorded approval for {paper.def?.id}.");
            }
        }

        internal static bool CanOfferReasonStamp(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper)
        {
            if (booth?.day == null || booth.day.id < 18 || !IsVisaDocument(paper))
                return false;

            // The action remains registered while the native reason control is
            // disabled. Validation then explains what the player must do first.
            return booth.engine?.env?.traveler != null ||
                booth.get_boothEnv()?.traveler != null ||
                paper.boothEnv?.traveler != null || booth.travelerEnt != null;
        }

        internal static bool CanUseReasonStamp(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper)
        {
            if (booth?.day == null || booth.day.id < 18 || !IsVisaDocument(paper) ||
                paper.deskItem == null)
                return false;

            try
            {
                var bar = ((Il2CppObjectBase)booth.stampBar)
                    .Cast<Game::play.day.booth.StampBar>();
                return bar != null && bar.reasonStampEnabled &&
                    bar.reasonStamp != null && bar.reasonDropButton != null;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static IEnumerator ReasonStampAndSend(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper, StampProcess process)
        {
            var bar = ((Il2CppObjectBase)booth.stampBar)
                .Cast<Game::play.day.booth.StampBar>();
            if (bar == null)
            {
                Plugin.Log.LogWarning($"{paper.def?.id}: reason stamp bar is unavailable.");
                yield break;
            }

            // The reason stamp shares the native stamp-bar UI with Approve
            // and Deny. Open that UI first, then use the temporary Entry
            // Permit destination requested for this day-18 calibration.
            if (!bar.get_open() && !bar.autoIsAnimating())
                bar.approveDenyBarPieces_onClickBar();

            bool open = false;
            for (int i = 0; i < 60; i++)
            {
                if (!IsCurrent(process))
                    yield break;
                if (bar.get_open() && !bar.autoIsAnimating())
                {
                    open = true;
                    break;
                }
                yield return new WaitForSecondsRealtime(0.05f);
            }
            if (!IsCurrent(process) || !open)
            {
                Plugin.Log.LogWarning($"{paper.def?.id}: stamp bar did not finish opening for the reason stamp.");
                yield break;
            }

            var item = paper.deskItem;
            var start = item?.autoUnclippedCenter();
            // Temporary day-18 position, shared with the Entry Permit drag.
            // Calibrate this separately from the Approve/Deny visa anchors.
            var target = new Game::app.vis.PointData(256, 204);
            if (item == null || start == null)
            {
                Plugin.Log.LogWarning($"{paper.def?.id}: reason-stamp drag geometry is unavailable.");
                yield break;
            }

            var initialRect = item.worldRect();
            var initialWorld = item.worldPos();
            if (initialRect != null &&
                (initialRect.w < 100 || initialRect.h < 100 ||
                 (initialWorld != null && initialWorld.y > 200)))
            {
                // Match Approve/Deny when the passport is still in the
                // carousel: mount it in the desk work area first.
                var workTarget = GetDeskWorkTarget(booth);
                var workStart = item.autoUnclippedCenter();
                if (workTarget != null && workStart != null)
                {
                    var prepareRoutine = RunStampDrag(process, item, workStart, workTarget);
                    while (prepareRoutine.MoveNext())
                        yield return prepareRoutine.Current;
                    if (!IsCurrent(process))
                        yield break;
                    if (!DocumentActionManager.nativeDragSucceeded)
                    {
                        Plugin.Log.LogWarning($"{paper.def?.id}: could not prepare the document for the reason stamp.");
                        yield break;
                    }
                    yield return new WaitForSecondsRealtime(0.2f);
                    if (!IsCurrent(process))
                        yield break;
                    start = item.autoUnclippedCenter();
                }
            }

            Plugin.Log.LogInfo(
                $"{paper.def?.id}: reason stamp drag from {Point(start)} to temporary Entry Permit target {Point(target)}.");
            var dragRoutine = RunStampDrag(process, item, start, target);
            while (dragRoutine.MoveNext())
                yield return dragRoutine.Current;
            if (!IsCurrent(process))
                yield break;
            if (!DocumentActionManager.nativeDragSucceeded)
            {
                Plugin.Log.LogWarning($"{paper.def?.id}: could not drag the document for the reason stamp.");
                yield break;
            }
            yield return new WaitForSecondsRealtime(0.2f);
            if (!IsCurrent(process))
                yield break;

            var dropButton = bar.reasonDropButton;
            var stamp = bar.reasonStamp;
            if (dropButton == null || stamp == null)
            {
                Plugin.Log.LogWarning($"{paper.def?.id}: reason stamp or its drop button is unavailable.");
                yield break;
            }

            // Press the native reason control after positioning the document.
            // DropButton.dropped is not a reliable completion signal here: it
            // can remain false after the native reason click. Do not let that
            // flag prevent the subsequent reason-stamp press.
            Plugin.Log.LogInfo(
                $"{paper.def?.id}: pressing the native reason button after the document drag.");
            bar.reasonDropButton_onClick(dropButton);
            yield return new WaitForSecondsRealtime(0.2f);
            if (!IsCurrent(process))
                yield break;

            var approval = booth.engine?.getPaperApproval(paper.idWithIndex);
            if (approval?.isReasoned() != true)
            {
                // Approve/Deny press their stamp after the same drag. Use the
                // reason stamp as the distinct final control when the native
                // reason button has not already applied the reason by itself.
                Plugin.Log.LogInfo(
                    $"{paper.def?.id}: pressing reason stamp; documentWorld={Point(item.worldPos())}; stampClick={Point(stamp.autoClickWorldPos())}.");
                ClickStamp(stamp);
                yield return new WaitForSecondsRealtime(0.75f);
            }
            if (!IsCurrent(process))
                yield break;

            approval = booth.engine?.getPaperApproval(paper.idWithIndex);
            bool applied = approval?.isReasoned() == true;
            Plugin.Log.LogInfo(
                $"{paper.def?.id}: reason stamp completed; stamping={stamp.get_stamping()}; approval={approval?.ToString()}; applied={applied}.");
            if (!applied)
            {
                Plugin.Log.LogWarning($"{paper.def?.id}: the game did not record the reason for denial; retry after positioning the document under the stamp.");
                yield break;
            }

            NeuroContext.Support("Reason for denial stamped");
            Plugin.Log.LogInfo($"{paper.def?.id}: stamp reason for denial action completed.");
        }

        private static IEnumerator RunStampDrag(StampProcess process,
            Game::play.day.booth.DeskItem item, Game::app.vis.PointData start,
            Game::app.vis.PointData target)
        {
            var dragRoutine = DocumentActionManager.DragWithNativeReact(item, start, target);
            try
            {
                while (IsCurrent(process))
                {
                    bool moved;
                    try
                    {
                        moved = dragRoutine.MoveNext();
                    }
                    catch
                    {
                        DocumentActionManager.nativeDragSucceeded = false;
                        throw;
                    }
                    if (!moved)
                        yield break;
                    yield return dragRoutine.Current;
                }
            }
            finally
            {
                // Disposing the nested iterator runs DragWithNativeReact's
                // cleanup, including ending an interrupted native drag.
                (dragRoutine as IDisposable)?.Dispose();
            }
        }

        private static Game::app.vis.PointData GetDeskWorkTarget(Game::play.day.booth.Booth booth)
        {
            var layout = booth.trunk?.trunkEnv?.layout;
            var inner = layout?.boothInnerClamp ?? layout?.boothInner;
            if (inner == null)
                return null;

            double bottom = layout.boothMountDragBottomY;
            if (bottom <= inner.y || bottom > inner.y + inner.h)
                bottom = inner.y + inner.h * 0.9;
            var target = new Game::app.vis.PointData(inner.x + inner.w / 2, bottom);
            booth.convertLocalToWorld(target);
            return target;
        }

        private static void ClickStamp(Game::play.day.booth.Stamp stamp)
        {
            var input = new Game::app.ent.Input(stamp.worldRect());
            var pointer = input.getMainPointer();
            var click = stamp.autoClickWorldPos();
            if (pointer == null || click == null)
                throw new InvalidOperationException("Stamp pointer or click position is unavailable.");

            bool oldDown = pointer.down;
            bool oldJustDown = pointer.justDown;
            bool oldJustUp = pointer.justUp;
            var oldWorld = pointer.worldPos;
            var oldPreWorld = pointer.preWorldPos;
            var oldJustDownWorld = pointer.justDownWorldPos;
            var oldCapturing = pointer.capturingEnt;
            try
            {
                pointer.down = true;
                pointer.justDown = true;
                pointer.justUp = false;
                pointer.worldPos = click;
                pointer.preWorldPos = click;
                pointer.justDownWorldPos = click;
                stamp.react(input);
                // stamp() is a no-op when react() already entered the down state.
                stamp.stamp();
                pointer.preWorldPos = pointer.worldPos;
                pointer.down = false;
                pointer.justDown = false;
                pointer.justUp = true;
                stamp.react(input);
                Plugin.Log.LogInfo($"Native stamp click: {stamp.approvalType}; click={Point(click)}; stamping={stamp.get_stamping()}.");
            }
            finally
            {
                pointer.down = oldDown;
                pointer.justDown = oldJustDown;
                pointer.justUp = oldJustUp;
                pointer.worldPos = oldWorld;
                pointer.preWorldPos = oldPreWorld;
                pointer.justDownWorldPos = oldJustDownWorld;
                pointer.capturingEnt = oldCapturing;
            }
        }

        private static bool IsPassport(Game::play.day.booth.Paper paper)
        {
            return string.Equals(paper?.def?.id, "Passport", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsPezpert(Game::play.day.booth.Paper paper)
        {
            return string.Equals(paper?.def?.id, "Pezpert", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsVisaSlip(Game::play.day.booth.Paper paper)
        {
            return string.Equals(paper?.def?.id, "VisaSlip", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsVisaDocument(Game::play.day.booth.Paper paper)
        {
            return IsPassport(paper) || IsPezpert(paper) || IsVisaSlip(paper);
        }

        private static string VisaSignature(List<Game::play.day.booth.Paper> documents)
        {
            var pointers = new List<string>();
            foreach (var paper in documents)
                pointers.Add(paper.Pointer.ToString());
            pointers.Sort(StringComparer.Ordinal);
            return string.Join(",", pointers);
        }

        private static string Key(Game::play.day.booth.Paper paper, bool approved,
            bool reason = false)
        {
            return $"{paper.Pointer}:{(reason ? "reason" : approved ? "approve" : "deny")}";
        }

        private static string Point(Game::app.vis.PointData point)
        {
            return point == null ? "null" : $"{point.x},{point.y}";
        }

        private static string Rect(Game::app.vis.Rect rect)
        {
            return rect == null ? "null" : $"{rect.x},{rect.y},{rect.w},{rect.h}";
        }

        private static void UnregisterAction(StampAction action)
        {
            registeredActions.Remove(action);
            if (WebsocketConnection.Instance != null)
                NeuroActionHandler.UnregisterActions(action);
        }

        private static void UnregisterReasonAction(IntPtr paperPointer)
        {
            for (int i = registeredActions.Count - 1; i >= 0; i--)
            {
                if (!registeredActions[i].IsReason ||
                    registeredActions[i].PaperPointer != paperPointer)
                    continue;
                UnregisterAction(registeredActions[i]);
            }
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
            CancelPendingStamp();
        }

        public static void Reset()
        {
            UnregisterAll();
            CancelPendingStamp();
            activeTravelerPointer = IntPtr.Zero;
            activeDayId = -1;
            registeredVisaSignature = null;
        }
    }
}
