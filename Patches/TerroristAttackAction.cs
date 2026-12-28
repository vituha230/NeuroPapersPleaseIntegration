extern alias Game;

using System;
using System.Collections;
using System.Collections.Generic;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes;
using NeuroSdk.Actions;
using NeuroSdk.Json;
using NeuroSdk.Messages.Outgoing;
using NeuroSdk.Websocket;
using UnityEngine;

namespace PapersPleaseIntegration.Patches
{
    internal enum TerroristAttackActionKind
    {
        OpenLocker,
        GrabGun,
        Shoot
    }

    internal sealed class TerroristAttackAction : NeuroAction
    {
        private readonly Game::play.day.border.Border border;
        private readonly TerroristAttackActionKind kind;

        public TerroristAttackAction(Game::play.day.border.Border border,
            TerroristAttackActionKind kind)
        {
            this.border = border;
            this.kind = kind;
        }

        internal TerroristAttackActionKind Kind => kind;

        public override string Name
        {
            get
            {
                switch (kind)
                {
                    case TerroristAttackActionKind.OpenLocker:
                        return ActionNames.Normalize("open tranquilizer gun locker");
                    case TerroristAttackActionKind.GrabGun:
                        return ActionNames.Normalize("grab the gun");
                    case TerroristAttackActionKind.Shoot:
                        return ActionNames.Normalize("shoot the terrorist");
                    default:
                        return ActionNames.Normalize("terrorist attack action");
                }
            }
        }

        protected override string Description => Name;
        protected override JsonSchema Schema => null;

        protected override ExecutionResult Validate(ActionJData actionData)
        {
            return TerroristAttackActionManager.CanExecute(border, kind, out string reason)
                ? ExecutionResult.Success("Processing...")
                : ExecutionResult.Failure(reason);
        }

        protected override void Execute()
        {
            TerroristAttackActionManager.Start(border, kind);
        }
    }

    // Day 16 gives the player a small, native terrorist-attack interaction.
    // Normal booth actions are suspended by EventContextPatch; this manager
    // owns only the three attack actions and leaves native outcomes authoritative.
    internal static class TerroristAttackActionManager
    {
        private static readonly List<TerroristAttackAction> registeredActions = new();
        private static readonly HashSet<TerroristAttackActionKind> completed = new();

        private static int trackedDayId = -1;
        private static IntPtr trackedBorderPointer = IntPtr.Zero;
        private static bool busy;
        private static TerroristAttackActionKind busyKind;
        private static int busyDayId = -1;
        private static IntPtr busyBorderPointer = IntPtr.Zero;
        private static readonly System.Random Random = new System.Random();
        private static Game::app.vis.PointData lastRunnerCenter;
        private static IntPtr lastRunnerCenterBorder = IntPtr.Zero;
        private static int lastRunnerCenterDayId = -1;

        [HarmonyPatch(typeof(Game::play.day.border.Border), "update")]
        [HarmonyPostfix]
        private static void TrackAttackActions(Game::play.day.border.Border __instance)
        {
            Track(__instance);
        }

        private static void Track(Game::play.day.border.Border border)
        {
            if (border?.day == null || border.booth == null)
                return;

            int dayId = border.day.id;
            if (trackedDayId != dayId)
                Reset(dayId);

            if (trackedBorderPointer != border.Pointer)
            {
                lastRunnerCenter = null;
                lastRunnerCenterBorder = IntPtr.Zero;
                lastRunnerCenterDayId = -1;
            }
            trackedBorderPointer = border.Pointer;
            if (!IsAttackActive(border) || !ActionSuspension.AllowsTerroristAttackActions)
            {
                Unregister();
                return;
            }

            ReconcileNativeState(border);
            if (!busy)
                EnsureRegistered(border);
        }

        internal static bool CanExecute(Game::play.day.border.Border border,
            TerroristAttackActionKind kind, out string reason)
        {
            reason = null;
            if (border?.day == null || border.booth == null ||
                border.day.id != 16 || !EventContextPatch.IsEventActive ||
                !IsAttackActive(border) || !ActionSuspension.AllowsTerroristAttackActions)
            {
                reason = "The tranquilizer-gun attack is not currently active.";
                return false;
            }
            if (completed.Contains(kind))
            {
                reason = "This attack action has already been completed.";
                return false;
            }
            if (busy && busyDayId == border.day.id &&
                busyBorderPointer == border.Pointer)
            {
                reason = "Another attack action is already being processed.";
                return false;
            }

            var rifle = border.tranqRifleButton;
            switch (kind)
            {
                case TerroristAttackActionKind.OpenLocker:
                    // Opening and grabbing are separate player actions. The
                    // locker routine performs only the native key/unlock step;
                    // it never invokes the gun-grab routine as a fallback.
                    if (rifle == null)
                    {
                        reason = "The tranquilizer rifle is unavailable.";
                        return false;
                    }
                    return true;
                case TerroristAttackActionKind.GrabGun:
                    if (rifle == null)
                    {
                        reason = "The tranquilizer rifle is unavailable.";
                        return false;
                    }
                    if (!IsUnlocked(rifle))
                    {
                        reason = "Unlock the tranquilizer locker first.";
                        return false;
                    }
                    if (IsRifleSelected(border, rifle))
                    {
                        reason = "The tranquilizer rifle is already selected.";
                        return false;
                    }
                    return true;
                case TerroristAttackActionKind.Shoot:
                    if (rifle == null || !IsUnlocked(rifle))
                    {
                        reason = "Unlock the tranquilizer rifle first.";
                        return false;
                    }
                    if (!IsRifleSelected(border, rifle))
                    {
                        reason = "Grab and select the tranquilizer rifle first.";
                        return false;
                    }
                    if (rifle.numBullets <= 0)
                    {
                        reason = "The tranquilizer rifle has no bullets left.";
                        return false;
                    }
                    // Shooting remains available while ammo remains, including
                    // after the native terrorist is down.
                    return true;
                default:
                    reason = "Unknown attack action.";
                    return false;
            }
        }

        internal static void Start(Game::play.day.border.Border border,
            TerroristAttackActionKind kind)
        {
            if (!CanExecute(border, kind, out string reason))
            {
                Plugin.Log.LogWarning($"Attack action '{kind}' unavailable: {reason}");
                return;
            }
            if (busy)
                return;

            busy = true;
            busyKind = kind;
            busyDayId = border.day.id;
            busyBorderPointer = border.Pointer;

            if (MainThreadUtil.Instance == null)
                MainThreadUtil.Setup();
            MainThreadUtil.Instance.StartCoroutine(RunAction(border, kind));
        }

        private static IEnumerator RunAction(Game::play.day.border.Border border,
            TerroristAttackActionKind kind)
        {
            try
            {
                IEnumerator routine;
                switch (kind)
                {
                    case TerroristAttackActionKind.OpenLocker:
                        // Opening the locker must not invoke GrabGunRoutine.
                        // The player gets a separate action for grabbing the gun.
                        routine = OpenLockerRoutine(border);
                        break;
                    case TerroristAttackActionKind.GrabGun:
                        routine = GrabGunRoutine(border);
                        break;
                    case TerroristAttackActionKind.Shoot:
                        routine = ShootRoutine(border);
                        break;
                    default:
                        routine = null;
                        break;
                }

                if (routine == null)
                    yield break;
                while (true)
                {
                    bool moved;
                    object current;
                    try
                    {
                        moved = routine.MoveNext();
                        current = moved ? routine.Current : null;
                    }
                    catch (Exception ex)
                    {
                        Plugin.Log.LogWarning($"Attack action {kind} failed: {ex}");
                        yield break;
                    }
                    if (!moved)
                        break;
                    yield return current;
                }
            }
            finally
            {
                if (busy && busyDayId == border?.day?.id &&
                    busyBorderPointer == border?.Pointer)
                {
                    busy = false;
                    busyDayId = -1;
                    busyBorderPointer = IntPtr.Zero;
                }
            }
        }

        private static IEnumerator OpenLockerRoutine(Game::play.day.border.Border border)
        {
            var rifle = border?.tranqRifleButton;
            if (rifle == null)
            {
                Plugin.Log.LogWarning("Open tranquilizer gun locker: rifle is unavailable.");
                yield break;
            }

            if (IsUnlocked(rifle))
            {
                Complete(TerroristAttackActionKind.OpenLocker);
                yield break;
            }

            // The attack can hide KeyDesk even though the native key and rifle
            // lock are available. Find the key through the existing native
            // locker/paper sources and perform the key interaction first.
            var key = FindTranqKey(border.booth);
            if (key == null)
            {
                Plugin.Log.LogWarning("Open tranquilizer gun locker: KeyTranq is not available.");
                yield break;
            }

            var start = key.autoUnclippedCenter();
            if (start == null)
            {
                var rect = key.worldRect();
                if (rect != null)
                    start = new Game::app.vis.PointData(rect.x + rect.w / 2, rect.y + rect.h / 2);
            }
            var target = KeyholeTarget(rifle);
            if (start == null || target == null)
            {
                Plugin.Log.LogWarning("Open tranquilizer gun locker: key or lock geometry is unavailable.");
                yield break;
            }

            Plugin.Log.LogInfo(
                $"Open tranquilizer gun locker: dragging KeyTranq from {start.x},{start.y} to {target.x},{target.y}.");
            var drag = DocumentActionManager.DragWithNativeReact(key, start, target);
            while (true)
            {
                bool moved;
                object current;
                try
                {
                    moved = drag.MoveNext();
                    current = moved ? drag.Current : null;
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning($"Open tranquilizer gun locker: native key drag failed: {ex.Message}");
                    break;
                }
                if (!moved)
                    break;
                yield return current;
            }

            if (!DocumentActionManager.nativeDragSucceeded)
                Plugin.Log.LogWarning("Open tranquilizer gun locker: key drag did not complete; using the native unlock callback.");

            // A synthetic drag can leave the visible key stuck on the wall even
            // when the native lock accepts it. If the native state has not
            // unlocked yet, invoke RifleButton's own unlocking state. This is
            // the unlock step only; it does not select or grab the rifle.
            if (!IsUnlocked(rifle))
            {
                try
                {
                    Plugin.Log.LogInfo(
                        "Open tranquilizer gun locker: invoking native RifleButton unlocking state.");
                    rifle.stater.go("unlocking", null);
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning($"Open tranquilizer gun locker: native unlocking state failed: {ex}");
                    yield break;
                }
            }

            float elapsed = 0f;
            while (!IsUnlocked(rifle) && elapsed < 8f)
            {
                yield return new WaitForSecondsRealtime(0.1f);
                elapsed += 0.1f;
            }
            if (!IsUnlocked(rifle))
            {
                Plugin.Log.LogWarning($"Open tranquilizer gun locker: rifle did not unlock; state={StateTag(rifle)}.");
                yield break;
            }

            Complete(TerroristAttackActionKind.OpenLocker);
            Plugin.Log.LogInfo(
                "Open tranquilizer gun locker: native lock is unlocked; rifle remains unselected.");
        }

        private static IEnumerator GrabGunRoutine(Game::play.day.border.Border border)
        {
            var rifle = border?.tranqRifleButton;
            if (rifle == null)
                yield break;

            if (IsRifleSelected(border, rifle))
            {
                Complete(TerroristAttackActionKind.GrabGun);
                yield break;
            }

            if (!IsUnlocked(rifle))
            {
                Plugin.Log.LogWarning("Grab the gun: unlock the locker before grabbing the rifle.");
                yield break;
            }

            // Grabbing is only the native selection callback. Unlocking belongs
            // exclusively to OpenLockerRoutine above.
            border.rifleButton_onClick(rifle);
            Plugin.Log.LogInfo("Grab the gun: invoked native rifle selection callback.");
            yield return new WaitForSecondsRealtime(0.15f);

            if (IsRifleSelected(border, rifle))
            {
                Complete(TerroristAttackActionKind.GrabGun);
                Plugin.Log.LogInfo("Grab the gun: native tranquilizer rifle is selected.");
            }
            else
            {
                Plugin.Log.LogWarning("Grab the gun: native rifle selection did not complete.");
            }
        }

        private static IEnumerator ShootRoutine(Game::play.day.border.Border border)
        {
            var rifle = border?.tranqRifleButton;
            var runner = border?.runningPerson;
            if (rifle == null || !IsUnlocked(rifle) ||
                !IsRifleSelected(border, rifle) || rifle.numBullets <= 0)
            {
                Plugin.Log.LogWarning("Shoot the terrorist: native rifle is not ready or has no ammo.");
                yield break;
            }

            var center = GetRunnerCenter(runner);
            if (center == null && lastRunnerCenterBorder == border.Pointer &&
                lastRunnerCenterDayId == border.day.id)
                center = lastRunnerCenter;
            if (center == null)
            {
                Plugin.Log.LogWarning("Shoot the terrorist: no terrorist center or remembered target is available.");
                yield break;
            }
            lastRunnerCenter = center;
            lastRunnerCenterBorder = border.Pointer;
            lastRunnerCenterDayId = border.day.id;

            // Half of the attempts deliberately aim at a random point on the
            // 50-pixel circumference. Native snipe/checkSniped still decides
            // the actual hit or miss; this only chooses the requested aim.
            bool missAttempt = Random.NextDouble() < 0.5;
            var target = missAttempt
                ? RandomMissTarget(center)
                : FindRunnerShotTarget(runner) ?? center;

            Plugin.Log.LogInfo(
                $"Shoot the terrorist: {(missAttempt ? "random-miss" : "centered")} attempt; " +
                $"native snipe target={target.x},{target.y}; runner={runner?.id}; " +
                $"runnerPos={Point(runner?.pos)}; bullets={rifle.numBullets}; missRadius=50.");
            try
            {
                // Border.snipe performs the native bullet, scope, and hit checks.
                border.snipe(target);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Shoot the terrorist: native snipe failed: {ex.Message}");
            }

            // Do not infer a hit or disarm result here. Native checkSniped and
            // the attack-result tracker report the outcome. Shoot remains
            // available while ammo remains, including after the terrorist is down.
            yield return new WaitForSecondsRealtime(0.1f);
        }

        private static Game::app.vis.PointData GetRunnerCenter(
            Game::play.day.border.Person runner)
        {
            if (runner == null)
                return null;
            try
            {
                var center = new Game::app.vis.PointData(
                    runner.get_centerX(), runner.get_centerY());
                if (center != null)
                    return center;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Could not read runner center: {ex.Message}");
            }
            if (runner.pos != null)
                return new Game::app.vis.PointData(runner.pos.x, runner.pos.y);
            return null;
        }

        private static Game::app.vis.PointData RandomMissTarget(
            Game::app.vis.PointData center)
        {
            double angle = Random.NextDouble() * Math.PI * 2.0;
            return new Game::app.vis.PointData(
                center.x + Math.Cos(angle) * 50.0,
                center.y + Math.Sin(angle) * 50.0);
        }

        private static Game::app.vis.PointData FindRunnerShotTarget(
            Game::play.day.border.Person runner)
        {
            if (runner == null)
                return null;

            var center = GetRunnerCenter(runner);
            if (center != null && SafeHitTest(runner, center))
                return center;

            // hitTestPoint is the same native predicate used by Border.checkSniped.
            // Search a small neighborhood around the visual center to accommodate
            // animation offsets while keeping the shot centered on the runner.
            if (center != null)
            {
                for (int radius = 4; radius <= 16; radius += 4)
                {
                    for (int dy = -radius; dy <= radius; dy += 4)
                    {
                        for (int dx = -radius; dx <= radius; dx += 4)
                        {
                            if (Math.Abs(dx) != radius && Math.Abs(dy) != radius)
                                continue;
                            var candidate = new Game::app.vis.PointData(
                                center.x + dx, center.y + dy);
                            if (SafeHitTest(runner, candidate))
                            {
                                Plugin.Log.LogInfo(
                                    $"Runner shot using native hit-tested offset {dx},{dy} from center.");
                                return candidate;
                            }
                        }
                    }
                }
            }

            // Fall back to the native foot/position point if the visual center
            // could not be read. Native snipe still makes the final hit decision.
            if (runner.pos != null && SafeHitTest(runner, runner.pos))
                return new Game::app.vis.PointData(runner.pos.x, runner.pos.y);
            return null;
        }

        private static bool SafeHitTest(Game::play.day.border.Person runner,
            Game::app.vis.PointData point)
        {
            try
            {
                return runner.hitTestPoint(point);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Runner native hit test failed: {ex.Message}");
                return false;
            }
        }

        private static Game::app.vis.PointData KeyholeTarget(
            Game::play.day.border.RifleButton rifle)
        {
            try
            {
                var rect = rifle?.worldRect();
                if (rect != null)
                    return new Game::app.vis.PointData(rect.x + 22, rect.y + 44);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Could not read rifle keyhole geometry: {ex.Message}");
            }
            // Last observed successful manual KeyTranq drag endpoint.
            return new Game::app.vis.PointData(558, 157);
        }

        private static Game::play.day.booth.KeyDesk GetKeyDesk(
            Game::play.day.booth.Booth booth)
        {
            // Booth.keyDesk is populated by the native constructor, but some
            // day-16 restore/attack paths expose the same native locker only
            // through CarouselBoothElems. Resolve both rather than declaring
            // the locker unavailable prematurely.
            var desk = booth?.keyDesk;
            if (desk == null)
                desk = booth?.carousel?.boothElems?.keyDesk;
            return desk;
        }

        private static List<Game::play.day.booth.DeskItem> CollectKeyDeskItems(
            Game::play.day.booth.Booth booth)
        {
            var result = new List<Game::play.day.booth.DeskItem>();
            var seen = new HashSet<IntPtr>();
            var slots = booth?.carousel?.slots;
            int slotCount = slots?.length ?? 0;

            for (int i = 0; i < slotCount; i++)
            {
                try
                {
                    var slot = ((Il2CppObjectBase)slots.__get(i)).Cast<Game::play.day.booth.CarouselSlot>();
                    var items = slot?.getKeyDeskItems();
                    if (items != null)
                    {
                        for (int j = 0; j < items.length; j++)
                        {
                            var item = ((Il2CppObjectBase)items.__get(j)).Cast<Game::play.day.booth.DeskItem>();
                            AddUniqueItem(result, seen, item);
                        }
                    }

                    // While the locker is closed, getKeyDeskItems() can be
                    // empty even though the native slot still owns the keys.
                    // prepareForOpen needs those original DeskItem objects.
                    var slotItems = slot?.items;
                    if (slotItems != null)
                    {
                        for (int j = 0; j < slotItems.length; j++)
                        {
                            var item = ((Il2CppObjectBase)slotItems.__get(j)).Cast<Game::play.day.booth.DeskItem>();
                            if (IsKeyItem(item))
                                AddUniqueItem(result, seen, item);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning($"Could not read native key-desk slot {i}: {ex.Message}");
                }
            }

            // KeyTranq is also registered as a native booth paper on day 16.
            // Keep this as a final source for a closed locker whose key is not
            // currently exposed by CarouselSlot.getKeyDeskItems().
            var node = booth?.papers?.h;
            for (int i = 0; node != null && i < 80; i++)
            {
                try
                {
                    var paper = ((Il2CppObjectBase)node.item)
                        .Cast<Game::play.day.booth.Paper>();
                    var item = paper?.deskItem;
                    if (IsKeyItem(item))
                        AddUniqueItem(result, seen, item);
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning($"Could not read native booth paper {i} for the key locker: {ex.Message}");
                }
                node = node.next;
            }
            return result;
        }

        private static void AddUniqueItem(List<Game::play.day.booth.DeskItem> items,
            HashSet<IntPtr> seen, Game::play.day.booth.DeskItem item)
        {
            if (item != null && seen.Add(item.Pointer))
                items.Add(item);
        }

        private static Game::play.day.booth.DeskItem FindTranqKey(
            Game::play.day.booth.Booth booth)
        {
            var draggers = GetKeyDesk(booth)?.keyDraggers;
            if (draggers != null)
            {
                for (int i = 0; i < draggers.length; i++)
                {
                    try
                    {
                        var dragger = ((Il2CppObjectBase)draggers.__get(i)).Cast<Game::play.day.booth.KeyDragger>();
                        if (IsTranqKey(dragger?.keyDeskItem))
                            return dragger.keyDeskItem;
                    }
                    catch (Exception ex)
                    {
                        Plugin.Log.LogWarning($"Could not read key dragger {i}: {ex.Message}");
                    }
                }
            }

            // Booth.papers is a reliable fallback during the attack: KeyTranq
            // can be present here even when carousel/keyDesk are not exposed.
            var node = booth?.papers?.h;
            for (int i = 0; node != null && i < 80; i++)
            {
                try
                {
                    var paper = ((Il2CppObjectBase)node.item)
                        .Cast<Game::play.day.booth.Paper>();
                    var item = paper?.deskItem;
                    if (IsTranqKey(item))
                        return item;
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning($"Could not read native booth paper {i} for KeyTranq: {ex.Message}");
                }
                node = node.next;
            }

            foreach (var item in CollectKeyDeskItems(booth))
            {
                if (IsTranqKey(item))
                    return item;
            }
            return null;
        }

        private static bool IsKeyItem(Game::play.day.booth.DeskItem item)
        {
            if (item == null)
                return false;
            string id = item.id;
            string indexed = item.idWithIndex;
            return (id != null && id.StartsWith("Key", StringComparison.OrdinalIgnoreCase)) ||
                (indexed != null && indexed.StartsWith("Key", StringComparison.OrdinalIgnoreCase));
        }

        private static bool IsTranqKey(Game::play.day.booth.DeskItem item)
        {
            if (item == null)
                return false;
            string id = item.id;
            string indexed = item.idWithIndex;
            return string.Equals(id, "KeyTranq", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(indexed, "KeyTranq", StringComparison.OrdinalIgnoreCase) ||
                (id != null && id.StartsWith("KeyTranq", StringComparison.OrdinalIgnoreCase)) ||
                (indexed != null && indexed.StartsWith("KeyTranq", StringComparison.OrdinalIgnoreCase));
        }

        private static void ReconcileNativeState(Game::play.day.border.Border border)
        {
            try
            {
                // The action sequence is driven by the rifle's native unlocked
                // state, not by a key dragger or an open desk animation.
                var rifle = border.tranqRifleButton;
                if (rifle != null)
                {
                    bool unlocked = IsUnlocked(rifle);
                    if (unlocked)
                        Complete(TerroristAttackActionKind.OpenLocker);
                    if (unlocked && IsRifleSelected(border, rifle))
                        Complete(TerroristAttackActionKind.GrabGun);
                    if (rifle.numBullets <= 0)
                        UnregisterAction(TerroristAttackActionKind.Shoot);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Could not reconcile native attack state: {ex.Message}");
            }
        }

        private static bool IsAttackActive(Game::play.day.border.Border border)
        {
            if (border?.day == null || border.day.id != 16 ||
                !EventContextPatch.IsEventActive)
                return false;
            try
            {
                return border.autoIsAttackUnderway() || border.waitingForAttack;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Could not read native attack state: {ex.Message}");
                return false;
            }
        }

        private static bool IsUnlocked(Game::play.day.border.RifleButton rifle)
        {
            return string.Equals(StateTag(rifle), "unlocked", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsRifleSelected(Game::play.day.border.Border border,
            Game::play.day.border.RifleButton rifle)
        {
            if (rifle == null)
                return false;
            try
            {
                if (rifle.selected)
                    return true;
                var selected = border.getSelectedRifleButton();
                return selected != null && selected.Pointer == rifle.Pointer;
            }
            catch (Exception)
            {
                return rifle.selected;
            }
        }

        private static string StateTag(Game::play.day.border.RifleButton rifle)
        {
            try
            {
                return rifle?.get_state()?.getTag() ?? "null";
            }
            catch (Exception ex)
            {
                return "error:" + ex.Message;
            }
        }

        private static string Point(Game::app.vis.PointData point)
        {
            return point == null ? "null" : $"{point.x},{point.y}";
        }

        private static void EnsureRegistered(Game::play.day.border.Border border)
        {
            if (WebsocketConnection.Instance == null)
                return;

            var rifle = border?.tranqRifleButton;
            if (rifle == null)
            {
                Unregister();
                return;
            }

            TerroristAttackActionKind? next = null;
            if (!completed.Contains(TerroristAttackActionKind.OpenLocker))
            {
                if (IsUnlocked(rifle))
                    Complete(TerroristAttackActionKind.OpenLocker);
                else
                    next = TerroristAttackActionKind.OpenLocker;
            }

            if (next == null && completed.Contains(TerroristAttackActionKind.OpenLocker))
            {
                if (!completed.Contains(TerroristAttackActionKind.GrabGun))
                {
                    if (IsRifleSelected(border, rifle))
                        Complete(TerroristAttackActionKind.GrabGun);
                    else
                        next = TerroristAttackActionKind.GrabGun;
                }

                if (next == null && completed.Contains(TerroristAttackActionKind.GrabGun) &&
                    rifle.numBullets > 0 &&
                    !completed.Contains(TerroristAttackActionKind.Shoot))
                    next = TerroristAttackActionKind.Shoot;
            }

            if (next == null)
            {
                Unregister();
                return;
            }
            RegisterOnly(next.Value, border);
        }

        private static void RegisterOnly(TerroristAttackActionKind kind,
            Game::play.day.border.Border border)
        {
            foreach (var registered in registeredActions.ToArray())
            {
                if (registered.Kind != kind)
                    UnregisterAction(registered.Kind);
            }
            if (registeredActions.Exists(action => action.Kind == kind))
                return;

            var action = new TerroristAttackAction(border, kind);
            registeredActions.Add(action);
            NeuroActionHandler.RegisterActions(action);
            Plugin.Log.LogInfo($"Registered terrorist attack action: {action.Name}.");
        }

        private static void Complete(TerroristAttackActionKind kind)
        {
            completed.Add(kind);
            UnregisterAction(kind);
        }

        private static void UnregisterAction(TerroristAttackActionKind kind)
        {
            var action = registeredActions.Find(item => item.Kind == kind);
            if (action == null)
                return;
            registeredActions.Remove(action);
            if (WebsocketConnection.Instance != null)
                NeuroActionHandler.UnregisterActions(action);
            Plugin.Log.LogInfo($"Unregistered completed attack action: {action.Name}.");
        }

        private static void Unregister()
        {
            if (registeredActions.Count > 0 && WebsocketConnection.Instance != null)
                NeuroActionHandler.UnregisterActions(registeredActions.ToArray());
            registeredActions.Clear();
        }

        internal static void Cancel()
        {
            busy = false;
            busyDayId = -1;
            busyBorderPointer = IntPtr.Zero;
            Unregister();
        }

        private static void Reset(int dayId)
        {
            Unregister();
            trackedDayId = dayId;
            trackedBorderPointer = IntPtr.Zero;
            completed.Clear();
            busy = false;
            busyDayId = -1;
            busyBorderPointer = IntPtr.Zero;
            lastRunnerCenter = null;
            lastRunnerCenterBorder = IntPtr.Zero;
            lastRunnerCenterDayId = -1;
            Plugin.Log.LogInfo($"Terrorist attack action tracker reset for day {dayId}.");
        }
    }
}
