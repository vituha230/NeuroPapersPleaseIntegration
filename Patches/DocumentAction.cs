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

        public override string Name => "Inspect " + FriendlyDocumentName(paper.def?.id);

        protected override string Description => Name;

        protected override JsonSchema Schema => null;

        protected override ExecutionResult Validate(ActionJData actionData)
        {
            return ExecutionResult.Success("Processing...");
        }

        protected override void Execute()
        {
            DocumentActionManager.Start(booth, paper);
        }

        private static string FriendlyDocumentName(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
                return "document";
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

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "update")]
        [HarmonyPostfix]
        private static void TrackDocuments(Game::play.day.booth.Booth __instance)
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
                    if (paper.def?.fromTraveler == true || paper.def?.id == "Passport")
                        documents.Add(paper);
                }
                catch (Exception)
                {
                }
                node = node.next;
            }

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
                if (handledPapers.Contains(paper.Pointer) || busyPapers.Contains(paper.Pointer) ||
                    registeredActions.Exists(action => action.PaperPointer == paper.Pointer))
                    continue;

                var action = new DocumentAction(booth, paper);
                NeuroActionHandler.RegisterActions(action);
                registeredActions.Add(action);
                Plugin.Log.LogInfo($"Registered player action '{action.Name}'.");
            }
        }

        private static bool IsReusableInspection(Game::play.day.booth.Paper paper)
        {
            return string.Equals(paper?.def?.id, "Passport", StringComparison.OrdinalIgnoreCase);
        }

        public static void Start(Game::play.day.booth.Booth booth, Game::play.day.booth.Paper paper)
        {
            bool reusable = IsReusableInspection(paper);
            if (ActionSuspension.IsSuspended || paper?.deskItem == null ||
                busyPapers.Contains(paper.Pointer) ||
                (!reusable && handledPapers.Contains(paper.Pointer)) ||
                GiveBackActionManager.IsAwaitingNextTraveler)
                return;

            if (reusable)
            {
                // Keep passport inspection registered so its data can be
                // requested again after each inspection.
                handledPapers.Remove(paper.Pointer);
            }
            else
            {
                var action = registeredActions.Find(item => item.PaperPointer == paper.Pointer);
                if (action != null)
                    UnregisterAction(action);
                handledPapers.Add(paper.Pointer);
            }

            busyPapers.Add(paper.Pointer);
            if (MainThreadUtil.Instance == null)
                MainThreadUtil.Setup();
            MainThreadUtil.Instance.StartCoroutine(DragAndSend(booth, paper));
        }

        private static IEnumerator DragAndSend(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper)
        {
            var item = paper.deskItem;
            var target = FindInspectionTarget(booth, paper);
            if (item == null || target == null)
            {
                Plugin.Log.LogWarning($"Inspect {paper.def?.id}: inspection target or desk item is unavailable.");
                busyPapers.Remove(paper.Pointer);
                yield break;
            }

            var start = item.autoUnclippedCenter();
            Plugin.Log.LogInfo($"Inspect {paper.def?.id}: dragging from {start?.x},{start?.y} to {target.x},{target.y}.");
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
                busyPapers.Remove(paper.Pointer);
                yield break;
            }

            Plugin.Log.LogInfo($"Inspect {paper.def?.id}: released at {item.dragCurStagePos?.x},{item.dragCurStagePos?.y}; placement={item.placement}; world={item.worldPos()?.x},{item.worldPos()?.y}; inspectVisible={booth.inspectUi?.visible}.");
            yield return new WaitForSecondsRealtime(0.5f);

            NeuroContext.Document(booth, paper);
            busyPapers.Remove(paper.Pointer);
            Plugin.Log.LogInfo($"Inspect {paper.def?.id}: drag finished and document context sent.");
        }

        internal static bool nativeDragSucceeded;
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
            Game::app.vis.PointData start, Game::app.vis.PointData target)
        {
            nativeDragSucceeded = false;
            if (item == null || start == null || target == null)
                yield break;

            var dragStart = start;
            activeDragItem = item;

            try
            {
                bool started = item.startCustomDrag(dragStart);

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

                item.dragCurStagePos = target;
                item.updateCustomDrag(0.016f);
                item.endCustomDrag();
                Plugin.Log.LogInfo($"Native drag release: dragging={item.dragging}; x={item.dragCurStagePos?.x}; y={item.dragCurStagePos?.y}; duration={elapsed}; world={item.worldPos()?.x},{item.worldPos()?.y}");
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
                activeDragItem = null;
            }
        }

        internal static Game::app.vis.PointData FindInspectionTarget(
            Game::play.day.booth.Booth booth, Game::play.day.booth.Paper paper)
        {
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
            if (WebsocketConnection.Instance != null)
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
