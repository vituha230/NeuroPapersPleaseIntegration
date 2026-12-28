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
    internal sealed class EzicCodeKeyAction : NeuroAction
    {
        private readonly Game::play.day.booth.Booth booth;

        public EzicCodeKeyAction(Game::play.day.booth.Booth booth)
        {
            this.booth = booth;
        }

        public override string Name => ActionNames.Normalize("Align Ezic Grid with Ezic Key");
        protected override string Description => "Align the Ezic Code Grid with the Ezic Code Key.";
        protected override JsonSchema Schema => null;

        protected override ExecutionResult Validate(ActionJData actionData)
        {
            return EzicCodeKeyActionManager.CanAlign(booth)
                ? ExecutionResult.Success("Processing...")
                : ExecutionResult.Failure("The Ezic Grid and Ezic Code Key are not currently available for alignment.");
        }

        protected override void Execute()
        {
            EzicCodeKeyActionManager.Start(booth);
        }
    }

    internal static class EzicCodeKeyActionManager
    {
        private const string FirstDecodedMessage =
            "You try to decode the message... it says: \"Stepheni Graire\"";
        private const string SecondDecodedMessage =
            "...and another message... it says: \"Mikhail Saratov\"";

        // Both key stages use offsets from the grid's current item center.
        private const double KeyFirstOffsetX = -7;
        private const double KeyFirstOffsetY = -1;
        private const double KeySecondOffsetX = 5;
        private const double KeySecondOffsetY = -10;

        private static EzicCodeKeyAction registeredAction;
        private static int registeredDayId = -1;
        private static int observedDayId = -1;
        private static IntPtr keyPointer;
        private static IntPtr gridPointer;

        // 0 = not started, 1 = grid moved, 2 = key moved and first message
        // sent, 3 = key moved again and both messages sent.
        private static int alignmentStage;
        private static bool busy;
        private static int sequenceId;
        private static int busyDayId = -1;
        private static IntPtr busyKeyPointer;

        private static int keyCounterDayId = -1;
        private static IntPtr keyCounterPaperPointer;
        private static Game::app.vis.PointData keyCounterPosition;
        private static int gridCounterDayId = -1;
        private static IntPtr gridCounterPaperPointer;
        private static Game::app.vis.PointData gridCounterPosition;
        private static Game::app.vis.PointData keyNormalTarget;
        private static Game::app.vis.PointData gridNormalTarget;
        private static Game::app.vis.PointData keyFirstTarget;

        private static bool returnRequested;
        private static bool returnBusy;
        private static int returnDayId = -1;
        private static IntPtr returnKeyPointer;
        private static IntPtr returnGridPointer;
        private static int returnSequenceId;

        internal static bool IsEzicCodeKeyId(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
                return false;

            return id.StartsWith("EzicHoles", StringComparison.OrdinalIgnoreCase) ||
                id.StartsWith("EzicCodeKey", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsEzicCodeKeyPaper(Game::play.day.booth.Paper paper)
        {
            return paper != null &&
                (IsEzicCodeKeyId(paper.def?.id) || IsEzicCodeKeyId(paper.idWithIndex));
        }

        internal static bool HasCodeKey(Game::play.day.booth.Booth booth)
        {
            return FindPapers(booth).Exists(IsEzicCodeKeyPaper);
        }

        internal static bool IsBusy => busy || returnBusy || returnRequested;

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "update")]
        [HarmonyPostfix]
        private static void TrackEzicCodeKey(Game::play.day.booth.Booth __instance)
        {
            Track(__instance);
        }

        [HarmonyPatch(typeof(Game::play.day.border.Border), "outerBoothButton_onClick")]
        [HarmonyPrefix]
        private static void ReturnKeyBeforeNextTraveller(
            Game::play.day.border.Border __instance)
        {
            RequestKeyReturn(__instance?.booth);
        }

        private static void Track(Game::play.day.booth.Booth booth)
        {
            if (booth?.day == null)
            {
                ResetAll();
                return;
            }

            int dayId = booth.day.id;
            if (observedDayId != dayId)
            {
                ResetDay();
                observedDayId = dayId;
            }

            var papers = FindPapers(booth);
            var key = papers.Find(IsEzicCodeKeyPaper);
            var grid = papers.Find(paper => EzicActionManager.IsEzicGridPaper(paper));

            if (EzicAgentActionManager.ShouldSuppressAlignment(booth))
            {
                Unregister();
                return;
            }

            if (key == null)
            {
                if (!busy)
                {
                    keyPointer = IntPtr.Zero;
                    gridPointer = IntPtr.Zero;
                    alignmentStage = 0;
                    keyCounterPosition = null;
                    keyNormalTarget = null;
                    gridNormalTarget = null;
                    keyFirstTarget = null;
                    Unregister();
                }
                return;
            }

            if (keyPointer != key.Pointer)
            {
                keyPointer = key.Pointer;
                gridPointer = grid?.Pointer ?? IntPtr.Zero;
                alignmentStage = 0;
                keyCounterDayId = -1;
                keyCounterPaperPointer = IntPtr.Zero;
                keyCounterPosition = null;
                gridCounterDayId = -1;
                gridCounterPaperPointer = IntPtr.Zero;
                gridCounterPosition = null;
                keyNormalTarget = null;
                gridNormalTarget = null;
                keyFirstTarget = null;
                returnRequested = false;
                returnBusy = false;
                returnGridPointer = IntPtr.Zero;
                Unregister();
                Plugin.Log.LogInfo($"Ezic Code Key: tracking new key paper {key.idWithIndex} on day {dayId}.");
            }
            else if (grid != null)
            {
                gridPointer = grid.Pointer;
            }

            RememberKeyCounterPosition(booth, key);
            if (grid != null)
                RememberGridCounterPosition(booth, grid);

            if (returnRequested && !busy && !returnBusy)
                StartReturnRoutine(booth, key, grid);

            if (ActionSuspension.IsSuspended ||
                !StartDayActionManager.CanRegisterDayActions(dayId))
            {
                Unregister();
                return;
            }

            // Keep the alignment action registered for repeat use. Validate
            // rejects overlapping busy/return executions without making the
            // action one-shot.
            if (grid == null)
            {
                Unregister();
                return;
            }

            if (registeredAction == null && WebsocketConnection.Instance != null)
            {
                registeredAction = new EzicCodeKeyAction(booth);
                NeuroActionHandler.RegisterActions(registeredAction);
                registeredDayId = dayId;
                Plugin.Log.LogInfo($"Registered player action '{registeredAction.Name}'.");
            }
            else if (registeredAction != null && registeredDayId != dayId)
            {
                Unregister();
            }
        }

        private static void RememberKeyCounterPosition(
            Game::play.day.booth.Booth booth, Game::play.day.booth.Paper key)
        {
            if (booth?.day == null || key?.deskItem == null || busy || returnBusy)
                return;
            if (keyCounterDayId == booth.day.id &&
                keyCounterPaperPointer == key.Pointer && keyCounterPosition != null)
                return;

            var item = key.deskItem;
            if (!item.visible || item.dragging ||
                item.state != Game::data.DeskItemState.NORMAL ||
                DocumentActionManager.IsPaperInInspectionZone(booth, key))
                return;

            var start = item.autoUnclippedCenter() ?? key.get_mountPos();
            if (start == null)
                return;

            keyCounterDayId = booth.day.id;
            keyCounterPaperPointer = key.Pointer;
            keyCounterPosition = new Game::app.vis.PointData(start.x, start.y);
            Plugin.Log.LogInfo(
                $"Ezic Code Key: remembered counter position {start.x},{start.y}; paper={key.idWithIndex}.");
        }

        private static void RememberGridCounterPosition(
            Game::play.day.booth.Booth booth, Game::play.day.booth.Paper grid)
        {
            if (booth?.day == null || grid?.deskItem == null || busy || returnBusy)
                return;
            if (gridCounterDayId == booth.day.id &&
                gridCounterPaperPointer == grid.Pointer && gridCounterPosition != null)
                return;

            var item = grid.deskItem;
            if (!item.visible || item.dragging ||
                item.state != Game::data.DeskItemState.NORMAL ||
                DocumentActionManager.IsPaperInInspectionZone(booth, grid))
                return;

            var start = item.autoUnclippedCenter() ?? grid.get_mountPos();
            if (start == null)
                return;

            gridCounterDayId = booth.day.id;
            gridCounterPaperPointer = grid.Pointer;
            gridCounterPosition = new Game::app.vis.PointData(start.x, start.y);
            Plugin.Log.LogInfo(
                $"Ezic Code Key: remembered grid counter position {start.x},{start.y}; paper={grid.idWithIndex}.");
        }

        internal static bool CanAlign(Game::play.day.booth.Booth booth)
        {
            if (booth?.day == null || ActionSuspension.IsSuspended || busy ||
                EzicDecoderActionManager.IsBusy || returnBusy || returnRequested ||
                EzicAgentActionManager.ShouldSuppressAlignment(booth) ||
                DocumentActionManager.IsDragInProgress || GiveBackActionManager.IsBusy ||
                EzicActionManager.IsBusy)
                return false;

            var papers = FindPapers(booth);
            var key = papers.Find(IsEzicCodeKeyPaper);
            var grid = papers.Find(paper => EzicActionManager.IsEzicGridPaper(paper));
            return key != null && grid != null && IsReady(key) && IsReady(grid);
        }

        private static bool IsReady(Game::play.day.booth.Paper paper)
        {
            try
            {
                var item = paper?.deskItem;
                return item != null && item.visible &&
                    item.state == Game::data.DeskItemState.NORMAL &&
                    !item.dragging && !item.get_isGiving() && !item.get_isHiding() &&
                    !item.autoIsAnimating();
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static void Start(Game::play.day.booth.Booth booth)
        {
            if (!CanAlign(booth))
                return;

            var papers = FindPapers(booth);
            var key = papers.Find(IsEzicCodeKeyPaper);
            var grid = papers.Find(paper => EzicActionManager.IsEzicGridPaper(paper));
            if (key == null || grid == null)
                return;

            keyPointer = key.Pointer;
            gridPointer = grid.Pointer;
            // A completed alignment is reusable: starting it again begins a
            // fresh sequence rather than leaving the action disabled.
            if (alignmentStage >= 3)
                alignmentStage = 0;
            PrepareTargets(booth, key, grid);
            busy = true;
            busyDayId = booth.day.id;
            busyKeyPointer = key.Pointer;
            sequenceId++;
            int currentSequence = sequenceId;

            try
            {
                if (MainThreadUtil.Instance == null)
                    MainThreadUtil.Setup();
                MainThreadUtil.Instance.StartCoroutine(
                    AlignRoutine(booth, key, grid, currentSequence));
                Plugin.Log.LogInfo(
                    $"Ezic Code Key: alignment started on day {busyDayId}; stage={alignmentStage}.");
            }
            catch (Exception ex)
            {
                if (currentSequence == sequenceId)
                    busy = false;
                Plugin.Log.LogWarning($"Ezic Code Key: could not start alignment: {ex.Message}");
            }
        }

        private static void PrepareTargets(
            Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper key,
            Game::play.day.booth.Paper grid)
        {
            keyNormalTarget = DocumentActionManager.FindInspectionTarget(booth, key);

            // The grid uses the normal inspection target. The special key
            // target is calculated from the grid's current item center after
            // that drag, rather than from a fixed mouse/pointer coordinate.
            gridNormalTarget = DocumentActionManager.FindInspectionTarget(booth, grid);
            keyFirstTarget = null;
            Plugin.Log.LogInfo(
                $"Ezic Code Key: alignment targets gridNormal={Point(gridNormalTarget)}; " +
                $"firstKeyOffset={KeyFirstOffsetX},{KeyFirstOffsetY}; " +
                $"secondKeyOffset={KeySecondOffsetX},{KeySecondOffsetY}; " +
                $"keyNormal={Point(keyNormalTarget)}.");
        }

        private static Game::app.vis.PointData GetKeyTargetRelativeToGrid(
            Game::play.day.booth.Paper grid, double offsetX, double offsetY)
        {
            var gridCenter = grid?.deskItem?.autoUnclippedCenter() ?? gridNormalTarget;
            if (gridCenter == null)
                return null;

            return new Game::app.vis.PointData(
                gridCenter.x + offsetX,
                gridCenter.y + offsetY);
        }

        private static IEnumerator AlignRoutine(
            Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper key,
            Game::play.day.booth.Paper grid,
            int currentSequence)
        {
            try
            {
                while (alignmentStage < 3)
                {
                    if (currentSequence != sequenceId || booth?.day == null ||
                        booth.day.id != busyDayId || key.Pointer != busyKeyPointer ||
                        ActionSuspension.IsSuspended)
                        yield break;

                    Game::play.day.booth.Paper paper;
                    Game::app.vis.PointData target;
                    if (alignmentStage == 0)
                    {
                        paper = grid;
                        target = gridNormalTarget;
                    }
                    else if (alignmentStage == 1)
                    {
                        yield return new WaitForSecondsRealtime(1f);
                        paper = key;
                        target = GetKeyTargetRelativeToGrid(
                            grid, KeyFirstOffsetX, KeyFirstOffsetY);
                        keyFirstTarget = target;
                        Plugin.Log.LogInfo(
                            $"Ezic Code Key: first key target from current grid center " +
                            $"{Point(grid?.deskItem?.autoUnclippedCenter())} " +
                            $"offset={KeyFirstOffsetX},{KeyFirstOffsetY}; target={Point(target)}.");
                    }
                    else
                    {
                        yield return new WaitForSecondsRealtime(3f);
                        paper = key;
                        target = GetKeyTargetRelativeToGrid(
                            grid, KeySecondOffsetX, KeySecondOffsetY);
                        Plugin.Log.LogInfo(
                            $"Ezic Code Key: second key target from current grid center " +
                            $"{Point(grid?.deskItem?.autoUnclippedCenter())} " +
                            $"offset={KeySecondOffsetX},{KeySecondOffsetY}; target={Point(target)}.");
                    }

                    var item = paper?.deskItem;
                    var start = item?.autoUnclippedCenter() ?? item?.worldPos();
                    if (item == null || start == null || target == null)
                    {
                        Plugin.Log.LogWarning(
                            $"Ezic Code Key: drag geometry unavailable at stage {alignmentStage}.");
                        yield break;
                    }

                    Plugin.Log.LogInfo(
                        $"Ezic Code Key: stage {alignmentStage} drag {paper.idWithIndex} " +
                        $"from {Point(start)} to {Point(target)}.");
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
                                    $"Ezic Code Key: drag failed: {ex.Message}");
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
                    {
                        Plugin.Log.LogWarning(
                            $"Ezic Code Key: native drag did not complete at stage {alignmentStage}.");
                        yield break;
                    }

                    alignmentStage++;
                    if (alignmentStage == 2)
                        NeuroContext.Support(FirstDecodedMessage, false);
                    else if (alignmentStage == 3)
                        NeuroContext.Support(SecondDecodedMessage, false);

                    Plugin.Log.LogInfo(
                        $"Ezic Code Key: completed stage {alignmentStage}; " +
                        $"paper={paper.idWithIndex}; placement={item.placement}.");
                }

                Plugin.Log.LogInfo("Ezic Code Key: both decoded messages delivered; alignment complete.");
            }
            finally
            {
                if (currentSequence == sequenceId)
                {
                    busy = false;
                    busyDayId = -1;
                    busyKeyPointer = IntPtr.Zero;
                }
            }
        }

        private static void RequestKeyReturn(Game::play.day.booth.Booth booth)
        {
            if (booth?.day == null || ActionSuspension.IsSuspended || returnBusy)
                return;

            var papers = FindPapers(booth);
            var key = papers.Find(IsEzicCodeKeyPaper);
            var grid = papers.Find(paper => EzicActionManager.IsEzicGridPaper(paper));
            if (key == null && grid == null)
                return;

            returnRequested = true;
            returnDayId = booth.day.id;
            returnKeyPointer = key?.Pointer ?? IntPtr.Zero;
            returnGridPointer = grid?.Pointer ?? IntPtr.Zero;
            if (!busy)
                StartReturnRoutine(booth, key, grid);
        }

        private static void StartReturnRoutine(
            Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper key,
            Game::play.day.booth.Paper grid)
        {
            if (returnBusy || booth?.day == null || (key == null && grid == null))
                return;

            returnBusy = true;
            returnSequenceId++;
            int currentSequence = returnSequenceId;
            try
            {
                if (MainThreadUtil.Instance == null)
                    MainThreadUtil.Setup();
                MainThreadUtil.Instance.StartCoroutine(
                    ReturnRoutine(booth, key, grid, currentSequence));
                Plugin.Log.LogInfo(
                    $"Ezic Code Key: requested counter return for grid and key on Call next traveller; " +
                    $"key={key?.idWithIndex}; grid={grid?.idWithIndex}.");
            }
            catch (Exception ex)
            {
                returnBusy = false;
                returnRequested = false;
                Plugin.Log.LogWarning($"Ezic Code Key: could not start counter return: {ex.Message}");
            }
        }

        private static IEnumerator ReturnRoutine(
            Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper key,
            Game::play.day.booth.Paper grid,
            int currentSequence)
        {
            var papers = new List<Game::play.day.booth.Paper>();
            if (key != null)
                papers.Add(key);
            if (grid != null && (key == null || grid.Pointer != key.Pointer))
                papers.Add(grid);

            try
            {
                // Let the native megaphone callback finish this frame.
                yield return null;
                while (DocumentActionManager.IsDragInProgress || busy)
                    yield return null;

                foreach (var paper in papers)
                {
                    if (currentSequence != returnSequenceId || booth?.day == null ||
                        booth.day.id != returnDayId)
                        yield break;

                    bool isKey = paper.Pointer == returnKeyPointer;
                    bool isGrid = paper.Pointer == returnGridPointer;
                    if (!isKey && !isGrid)
                        continue;

                    var item = paper.deskItem;
                    if (item == null)
                    {
                        Plugin.Log.LogWarning(
                            $"Ezic Code Key: counter return item is unavailable for {paper.idWithIndex}.");
                        continue;
                    }

                    // OUTER is the native counter placement; MOUNT/FILER are
                    // dock/filer placements. Do not drag an item that is
                    // already on the counter or in storage. INNER is the
                    // inspection placement that needs to be returned.
                    if (item.placement != Game::data.DeskItemPlacement.INNER)
                    {
                        Plugin.Log.LogInfo(
                            $"Ezic Code Key: {paper.idWithIndex} is already on the counter or in storage; " +
                            $"placement={item.placement}.");
                        continue;
                    }

                    var start = item.autoUnclippedCenter() ?? item.worldPos();
                    var target = GetCounterTarget(booth, paper);
                    if (start == null || target == null)
                    {
                        Plugin.Log.LogWarning(
                            $"Ezic Code Key: counter return geometry unavailable for {paper.idWithIndex}.");
                        continue;
                    }

                    if (System.Math.Abs(start.x - target.x) < 0.5 &&
                        System.Math.Abs(start.y - target.y) < 0.5)
                    {
                        Plugin.Log.LogInfo(
                            $"Ezic Code Key: {paper.idWithIndex} is already at its counter position.");
                        continue;
                    }

                    Plugin.Log.LogInfo(
                        $"Ezic Code Key: returning {paper.idWithIndex} from {Point(start)} " +
                        $"to next-traveller counter {Point(target)}.");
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
                                    $"Ezic Code Key: counter return drag failed: {ex.Message}");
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
                            $"Ezic Code Key: could not return {paper.idWithIndex} to the counter.");
                    else
                        Plugin.Log.LogInfo(
                            $"Ezic Code Key: {paper.idWithIndex} returned to the shared counter position.");

                    yield return new WaitForSecondsRealtime(0.25f);
                }
            }
            finally
            {
                if (currentSequence == returnSequenceId)
                {
                    returnBusy = false;
                    returnRequested = false;
                    returnDayId = -1;
                    returnKeyPointer = IntPtr.Zero;
                    returnGridPointer = IntPtr.Zero;
                }
            }
        }

        private static Game::app.vis.PointData GetCounterTarget(
            Game::play.day.booth.Booth booth, Game::play.day.booth.Paper paper)
        {
            var sharedTarget = DocumentActionManager.GetNextTravellerCounterTarget();
            if (sharedTarget != null)
                return sharedTarget;

            if (IsEzicCodeKeyPaper(paper))
            {
                if (keyCounterDayId == booth.day.id &&
                    keyCounterPaperPointer == paper.Pointer && keyCounterPosition != null)
                    return keyCounterPosition;
            }
            else
            {
                if (gridCounterDayId == booth.day.id &&
                    gridCounterPaperPointer == paper.Pointer && gridCounterPosition != null)
                    return gridCounterPosition;
            }

            var mount = paper.get_mountPos();
            if (mount != null)
                return mount;

            var fallback = GiveBackActionManager.GetGiveBackTarget(booth, paper);
            if (fallback != null)
                return new Game::app.vis.PointData(fallback.x + 50, fallback.y);
            return null;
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

        private static string Point(Game::app.vis.PointData point)
        {
            return point == null ? "null" : $"{point.x},{point.y}";
        }

        private static void ResetDay()
        {
            sequenceId++;
            returnSequenceId++;
            busy = false;
            busyDayId = -1;
            busyKeyPointer = IntPtr.Zero;
            alignmentStage = 0;
            keyPointer = IntPtr.Zero;
            gridPointer = IntPtr.Zero;
            keyCounterDayId = -1;
            keyCounterPaperPointer = IntPtr.Zero;
            keyCounterPosition = null;
            gridCounterDayId = -1;
            gridCounterPaperPointer = IntPtr.Zero;
            gridCounterPosition = null;
            keyNormalTarget = null;
            gridNormalTarget = null;
            keyFirstTarget = null;
            returnRequested = false;
            returnBusy = false;
            returnDayId = -1;
            returnKeyPointer = IntPtr.Zero;
            returnGridPointer = IntPtr.Zero;
            Unregister();
        }

        private static void ResetAll()
        {
            ResetDay();
            observedDayId = -1;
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
        }
    }
}
