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
    internal sealed class PlaqueAction : NeuroAction
    {
        private readonly Game::play.day.booth.Booth booth;
        private readonly Game::play.day.booth.Paper paper;

        public PlaqueAction(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper)
        {
            this.booth = booth;
            this.paper = paper;
        }

        internal IntPtr PaperPointer => paper.Pointer;

        public override string Name => ActionNames.Normalize(PlaqueActionManager.IsArskickersPaper(paper)
            ? "hang on wall"
            : "hang plaque on the wall");
        protected override string Description => PlaqueActionManager.IsArskickersPaper(paper)
            ? "Hang the Arskickers Team Pennant on the wall."
            : "Hang the plaque on the wall.";
        protected override JsonSchema Schema => null;

        protected override ExecutionResult Validate(ActionJData actionData)
        {
            return PlaqueActionManager.CanHang(booth, paper)
                ? ExecutionResult.Success("Processing...")
                : ExecutionResult.Failure(PlaqueActionManager.IsArskickersPaper(paper)
                    ? "The Arskickers Team Pennant is not currently available for this action."
                    : "The plaque is not currently available for this action.");
        }

        protected override void Execute()
        {
            PlaqueActionManager.Start(booth, paper);
        }
    }

    internal static class PlaqueActionManager
    {
        private static readonly List<PlaqueAction> registeredActions = new();
        private static int observedDayId = -1;
        private static bool busy;
        private static Game::play.day.booth.Paper busyPaper;
        private static IntPtr busyPaperPointer;
        private static int busyDayId = -1;

        internal static bool IsBusy => busy;

        internal static bool IsPlaqueId(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
                return false;

            return id.StartsWith("PlaqueOne", StringComparison.OrdinalIgnoreCase) ||
                id.StartsWith("PlaqueTwo", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsPlaquePaper(Game::play.day.booth.Paper paper)
        {
            return paper != null &&
                (IsPlaqueId(paper.def?.id) || IsPlaqueId(paper.idWithIndex));
        }

        internal static bool IsArskickersId(string id)
        {
            return !string.IsNullOrWhiteSpace(id) &&
                id.StartsWith("Arskickers", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsArskickersPaper(Game::play.day.booth.Paper paper)
        {
            return paper != null &&
                (IsArskickersId(paper.def?.id) || IsArskickersId(paper.idWithIndex));
        }

        internal static bool IsWallPaper(Game::play.day.booth.Paper paper)
        {
            return IsPlaquePaper(paper) || IsArskickersPaper(paper);
        }

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "update")]
        [HarmonyPostfix]
        private static void Track(Game::play.day.booth.Booth __instance)
        {
            var booth = __instance;
            if (booth?.day == null)
            {
                ClearBusy();
                UnregisterAll();
                observedDayId = -1;
                return;
            }

            if (observedDayId != booth.day.id)
            {
                observedDayId = booth.day.id;
                ClearBusy();
                UnregisterAll();
            }

            if (ActionSuspension.IsSuspended)
            {
                UnregisterAll();
                return;
            }

            // Keep the action list stable while the native drag is running.
            // The routine unregisters it at start and recreates it only if the
            // plaque did not actually reach the wall.
            if (busy || WebsocketConnection.Instance == null)
                return;

            var eligible = new List<Game::play.day.booth.Paper>();
            var node = booth.papers?.h;
            for (int i = 0; node != null && i < 40; i++)
            {
                try
                {
                    var paper = ((Il2CppObjectBase)node.item).Cast<Game::play.day.booth.Paper>();
                    if (IsWallPaper(paper) && CanHang(booth, paper))
                        eligible.Add(paper);
                }
                catch (Exception)
                {
                }
                node = node.next;
            }

            for (int i = registeredActions.Count - 1; i >= 0; i--)
            {
                var action = registeredActions[i];
                if (!eligible.Exists(paper => paper.Pointer == action.PaperPointer))
                    UnregisterAction(action);
            }

            foreach (var paper in eligible)
            {
                if (registeredActions.Exists(action => action.PaperPointer == paper.Pointer))
                    continue;

                var action = new PlaqueAction(booth, paper);
                NeuroActionHandler.RegisterActions(action);
                registeredActions.Add(action);
                Plugin.Log.LogInfo(
                    $"Registered plaque action '{action.Name}'; paper={paper.idWithIndex}; day={booth.day.id}.");
            }
        }

        internal static bool CanHang(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper)
        {
            if (ActionSuspension.IsSuspended || busy || booth?.day == null ||
                paper?.deskItem == null || DocumentActionManager.IsDragInProgress)
                return false;

            var item = paper.deskItem;
            if (!IsPaperInBooth(booth, paper) || IsOnWall(item))
                return false;

            if (!item.visible || item.state != Game::data.DeskItemState.NORMAL ||
                item.dragging || item.autoIsAnimating())
                return false;

            return GetWallTarget(booth, paper, false) != null;
        }

        internal static void Start(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper)
        {
            if (!CanHang(booth, paper))
                return;

            var target = GetWallTarget(booth, paper, true);
            if (target == null)
                return;

            busy = true;
            busyPaper = paper;
            busyPaperPointer = paper.Pointer;
            busyDayId = booth.day.id;
            UnregisterAll();

            try
            {
                if (MainThreadUtil.Instance == null)
                    MainThreadUtil.Setup();
                MainThreadUtil.Instance.StartCoroutine(HangRoutine(booth, paper, target));
                Plugin.Log.LogInfo(
                    $"Plaque hang started; paper={paper.idWithIndex}; day={busyDayId}; target={target.x},{target.y}.");
            }
            catch (Exception ex)
            {
                ClearBusy();
                Plugin.Log.LogWarning($"Could not start the plaque hang: {ex.Message}");
            }
        }

        private static IEnumerator HangRoutine(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper, Game::app.vis.PointData target)
        {
            IEnumerator dragRoutine = null;
            try
            {
                var item = paper.deskItem;
                if (item == null)
                    yield break;

                var start = item.autoUnclippedCenter();
                dragRoutine = DocumentActionManager.DragWithNativeReact(item, start, target);
                while (dragRoutine.MoveNext())
                    yield return dragRoutine.Current;

                if (!DocumentActionManager.nativeDragSucceeded)
                {
                    Plugin.Log.LogWarning($"Plaque hang: native drag did not complete; paper={paper.idWithIndex}.");
                    yield break;
                }

                yield return new WaitForSecondsRealtime(0.75f);
                if (booth?.day == null || booth.day.id != busyDayId ||
                    paper.Pointer != busyPaperPointer)
                    yield break;

                if (!IsOnWall(item) && TryHangNativeSlot(booth, item))
                {
                    Plugin.Log.LogInfo(
                        $"Plaque hang: invoked native carousel hang fallback; paper={paper.idWithIndex}.");
                    yield return new WaitForSecondsRealtime(0.75f);
                }

                bool onWall = IsOnWall(item);
                Plugin.Log.LogInfo(
                    $"Plaque hang finished: onWall={onWall}; placement={item.placement}; reveal={item.reveal}; " +
                    $"world={item.worldPos()?.x},{item.worldPos()?.y}; paper={paper.idWithIndex}.");
                if (onWall)
                    NeuroContext.Support(IsArskickersPaper(paper)
                        ? "Arskickers Team Pennant hung on the wall"
                        : "Plaque hung on the wall", false);
                else
                    Plugin.Log.LogWarning("Plaque is not on the wall yet; the action can be retried.");
            }
            finally
            {
                (dragRoutine as IDisposable)?.Dispose();
                if (paper != null && paper.Pointer == busyPaperPointer)
                    ClearBusy();
            }
        }

        private static bool TryHangNativeSlot(Game::play.day.booth.Booth booth,
            Game::play.day.booth.DeskItem item)
        {
            try
            {
                var slots = booth.carousel?.slots;
                if (slots == null)
                    return false;

                for (int i = 0; i < slots.length; i++)
                {
                    var slot = ((Il2CppObjectBase)slots[i]).Cast<Game::play.day.booth.CarouselSlot>();
                    if (slot?.items == null)
                        continue;

                    for (int j = 0; j < slot.items.length; j++)
                    {
                        var slotItem = ((Il2CppObjectBase)slot.items[j]).Cast<Game::play.day.booth.CarouselSlotItem>();
                        if (slotItem?.deskItem?.Pointer != item.Pointer)
                            continue;

                        if (slotItem.canHangOnWall() && slotItem.hangOnWall())
                            return true;
                        if (slot.canHangOnWall())
                        {
                            slot.hangOnWall();
                            return true;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Could not use the native plaque wall-hang slot: {ex.Message}");
            }
            return false;
        }

        private static Game::app.vis.PointData GetWallTarget(
            Game::play.day.booth.Booth booth, Game::play.day.booth.Paper paper, bool trace)
        {
            try
            {
                if (IsArskickersPaper(paper))
                {
                    // The native plaque wall target is (89,156.5). The
                    // pennant uses a fixed target 50 pixels farther right,
                    // rather than deriving its position from the plaque.
                    var pennantTarget = new Game::app.vis.PointData(139, 156.5);
                    if (trace)
                        Plugin.Log.LogInfo(
                            $"Arskickers pennant wall target: {pennantTarget.x},{pennantTarget.y}; paper={paper.idWithIndex}.");
                    return pennantTarget;
                }

                var layout = booth.trunk?.trunkEnv?.layout;
                var area = layout?.wallMountArea ?? layout?.wall;
                if (area == null)
                    return null;

                // Layout rectangles are booth-local. Convert their center to
                // the same world/stage space used by DragWithNativeReact.
                var target = new Game::app.vis.PointData(
                    area.x + area.w / 2, area.y + area.h / 2);
                booth.convertLocalToWorld(target);
                if (trace)
                    Plugin.Log.LogInfo(
                        $"Plaque wall target: area={area.x},{area.y},{area.w},{area.h}; " +
                        $"world={target.x},{target.y}; paper={paper.idWithIndex}.");
                return target;
            }
            catch (Exception ex)
            {
                if (trace)
                    Plugin.Log.LogWarning($"Could not get the native plaque wall target: {ex.Message}");
                return null;
            }
        }

        private static bool IsOnWall(Game::play.day.booth.DeskItem item)
        {
            if (item == null)
                return false;

            try
            {
                if (item.get_isOnWall())
                    return true;
            }
            catch (Exception)
            {
            }

            return item.reveal == Game::data.Reveal.ONWALL;
        }

        private static bool IsPaperInBooth(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper)
        {
            var node = booth?.papers?.h;
            for (int i = 0; node != null && i < 40; i++)
            {
                try
                {
                    var current = ((Il2CppObjectBase)node.item).Cast<Game::play.day.booth.Paper>();
                    if (current.Pointer == paper.Pointer)
                        return true;
                }
                catch (Exception)
                {
                }
                node = node.next;
            }
            return false;
        }

        private static void UnregisterAction(PlaqueAction action)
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

        private static void ClearBusy()
        {
            busy = false;
            busyPaper = null;
            busyPaperPointer = IntPtr.Zero;
            busyDayId = -1;
        }

        public static void Suspend()
        {
            UnregisterAll();
        }
    }
}
