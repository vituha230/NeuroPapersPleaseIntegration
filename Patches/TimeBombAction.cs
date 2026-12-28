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
    internal enum TimeBombActionKind
    {
        Inspect,
        Screw,
        Wire,
        Give
    }

    internal sealed class TimeBombAction : NeuroAction
    {
        private readonly Game::play.day.booth.Booth booth;
        private readonly Game::play.day.booth.Paper paper;
        private readonly TimeBombActionKind kind;
        private readonly int index;
        private readonly bool forceChoice;

        public TimeBombAction(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper, TimeBombActionKind kind, int index = -1,
            bool forceChoice = false)
        {
            this.booth = booth;
            this.paper = paper;
            this.kind = kind;
            this.index = index;
            this.forceChoice = forceChoice;
        }

        internal TimeBombActionKind Kind => kind;
        internal int Index => index;

        public override string Name
        {
            get
            {
                switch (kind)
                {
                    case TimeBombActionKind.Inspect:
                        return ActionNames.Normalize("Inspect bomb");
                    case TimeBombActionKind.Screw:
                        return ActionNames.Normalize("Unscrew " + TimeBombActionManager.Ordinal(index) + " screw");
                    case TimeBombActionKind.Wire:
                        return ActionNames.Normalize("Cut " + TimeBombActionManager.Ordinal(index) + " wire");
                    case TimeBombActionKind.Give:
                        return ActionNames.Normalize("give bomb to Calensk");
                    default:
                        return ActionNames.Normalize("Time bomb action");
                }
            }
        }

        protected override string Description
        {
            get
            {
                switch (kind)
                {
                    case TimeBombActionKind.Inspect:
                        return "Move the time bomb to its inspection position on the right.";
                    case TimeBombActionKind.Screw:
                        return "Unscrew this screw using the bomb's native interaction.";
                    case TimeBombActionKind.Wire:
                        return "Cut this wire using the bomb's native interaction.";
                    case TimeBombActionKind.Give:
                        return "Give the disarmed bomb to Calensk.";
                    default:
                        return null;
                }
            }
        }

        protected override JsonSchema Schema => null;

        protected override ExecutionResult Validate(ActionJData actionData)
        {
            return TimeBombActionManager.CanExecute(booth, paper, kind, index, forceChoice)
                ? ExecutionResult.Success("Processing...")
                : ExecutionResult.Failure("This time bomb action is not currently available.");
        }

        protected override void Execute()
        {
            TimeBombActionManager.Start(booth, paper, kind, index, forceChoice);
        }
    }

    internal static class TimeBombActionManager
    {
        private const string BombPaperId = "TimeBomb";
        private const string WantBombButtonId = "Want TimeBomb";
        private const string CalenskDisarmSpeechId = "Just disable it. Open the cover.";
        private const string UnsealBombButtonId = "Custom UnsealTimeBomb";
        private const string ScrewForceMessage =
            "Inspect the bomb: choose a screw to unscrew.";
        private const string WireForceMessage =
            "You open the front lid on the bomb and reveal several wires... Choose a wire to cut.";

        // These are item-centered endpoints, not pointer release positions.
        // They were captured from successful native GAMEPLAY DRAG END events.
        private static Game::app.vis.PointData InspectTarget =>
            new Game::app.vis.PointData(312.5, 217);
        private static Game::app.vis.PointData GiveTarget =>
            new Game::app.vis.PointData(99, 165);

        private static readonly List<TimeBombAction> registeredActions = new();

        private static Game::play.day.booth.Booth trackedBooth;
        private static IntPtr trackedPaperPointer = IntPtr.Zero;
        private static int trackedDayId = -1;

        private static bool inspected;
        private static bool opened;
        private static bool disarmed;
        private static bool exploded;
        private static bool wantBombEnabled;
        private static bool calenskDisarmInstruction;
        private static bool inspectCompleted;
        private static readonly HashSet<int> unscrewedScrews = new();
        private static readonly HashSet<int> cutWires = new();
        private static int nextScrew => unscrewedScrews.Count;
        private static int nextWire => cutWires.Count;

        private static ActionWindow forceWindow;
        private static GameObject forceWindowHost;
        private static bool forceSessionActive;
        private static bool forcePaused;
        private static bool forceScheduled;
        private static bool forceChoiceBusy;
        private static int forceGeneration;
        private static TimeBombActionKind forceKind;
        private static string forceSignature;
        private static bool resetting;

        private static bool busy;
        private static IntPtr busyPaperPointer = IntPtr.Zero;
        private static IntPtr busyItemPointer = IntPtr.Zero;
        private static int nativeGiveSerial;

        // Native handler calls are synchronous for these paper links. The
        // serials let the action coroutine distinguish a real native callback
        // from a link rejected while the engine's op queue is busy.
        private static int unscrewSerial;
        private static int wireSerial;
        private static int lastUnscrewIndex = -1;
        private static int lastWireIndex = -1;

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "update")]
        [HarmonyPostfix]
        private static void TrackTimeBombAction(Game::play.day.booth.Booth __instance)
        {
            Track(__instance);
        }

        [HarmonyPatch(typeof(Game::play.day.BoothEngine), "handleTimeBombUnscrew")]
        [HarmonyPostfix]
        private static void TrackUnscrew(Game::play.day.BoothEngine __instance,
            int __0, bool __result)
        {
            if (!IsCurrentEngine(__instance))
                return;

            unscrewSerial++;
            lastUnscrewIndex = __0;
            if (__0 >= 0 && __0 < 4)
            {
                // Native unscrew accepts any screw index. The bool means
                // that all screws are now removed and the lid can open.
                unscrewedScrews.Add(__0);
                if (__result || unscrewedScrews.Count >= 4)
                    opened = true;
            }

            Plugin.Log.LogInfo(
                $"Time bomb native unscrew: index={__0}; result={__result}; nextScrew={nextScrew}; opened={opened}.");
        }

        [HarmonyPatch(typeof(Game::play.day.BoothEngine), "handleTimeBombCutWire")]
        [HarmonyPostfix]
        private static void TrackCutWire(Game::play.day.BoothEngine __instance,
            int __0, Game::play.day.TimeBombWireResult __result)
        {
            if (!IsCurrentEngine(__instance))
                return;

            wireSerial++;
            lastWireIndex = __0;
            bool isExplode = IsWireResult(__result, Game::play.day.TimeBombWireResult.EXPLODE);
            bool isDisarm = IsWireResult(__result, Game::play.day.TimeBombWireResult.DISARM);
            if (__0 >= 0 && __0 < 4 && __result != null)
            {
                // Let the native result decide whether an out-of-order cut
                // is harmless, explodes, or disarms the bomb.
                cutWires.Add(__0);
                if (isExplode)
                    exploded = true;
                else if (isDisarm)
                    disarmed = true;
            }

            Plugin.Log.LogInfo(
                $"Time bomb native wire: index={__0}; result={__result}; nextWire={nextWire}; disarmed={disarmed}; exploded={exploded}.");
        }

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "deskItem_onGiven")]
        [HarmonyPostfix]
        private static void TrackNativeGive(Game::play.day.booth.Booth __instance,
            Game::play.day.booth.DeskItem __0)
        {
            if (busy && __0 != null && __0.Pointer == busyItemPointer)
                nativeGiveSerial++;
        }

        [HarmonyPatch(typeof(Game::play.day.BoothEngine), "applyOps")]
        [HarmonyPostfix]
        private static void TrackTimeBombOps(Game::play.day.BoothEngine __instance,
            Game::Array __0)
        {
            if (__0 == null || !IsCurrentEngine(__instance))
                return;

            for (int i = 0; i < __0.length; i++)
            {
                object value = __0.__get(i);
                if (TryCast<Game::data.Op_SAY>(value, out var say))
                {
                    if (string.Equals(say.speechId, CalenskDisarmSpeechId,
                        StringComparison.Ordinal))
                    {
                        calenskDisarmInstruction = true;
                        Plugin.Log.LogInfo("Calensk instructed the inspector to disarm the time bomb.");
                    }
                }
                else if (TryCast<Game::data.Op_ENABLEBUTTON>(value, out var enableButton))
                {
                    if (string.Equals(enableButton.buttonId, WantBombButtonId,
                        StringComparison.Ordinal))
                    {
                        wantBombEnabled = true;
                        Plugin.Log.LogInfo("Time bomb native Want TimeBomb button enabled.");
                    }
                    else if (string.Equals(enableButton.buttonId, UnsealBombButtonId,
                        StringComparison.Ordinal) && !calenskDisarmInstruction)
                    {
                        // This native button is emitted after Calensk's
                        // disarm instruction in the day-15 sequence.
                        calenskDisarmInstruction = true;
                        Plugin.Log.LogInfo("Time bomb native UnsealTimeBomb signal observed.");
                    }
                }
                else if (TryCast<Game::data.Op_REMOVEPAPER>(value, out var removePaper) &&
                    string.Equals(removePaper.paperId, BombPaperId, StringComparison.Ordinal))
                {
                    wantBombEnabled = false;
                }
            }
        }

        private static bool IsCurrentEngine(Game::play.day.BoothEngine engine)
        {
            if (engine == null)
                return false;
            if (trackedBooth != null)
            {
                if (trackedBooth.engine != null)
                    return trackedBooth.engine.Pointer == engine.Pointer;
                return engine.day?.id == trackedDayId;
            }
            // The first native op can arrive just before Booth.update has
            // discovered the paper. Day 15 is the only bomb encounter.
            return engine.day?.id == 15;
        }

        private static bool IsWireResult(Game::play.day.TimeBombWireResult value,
            Game::play.day.TimeBombWireResult expected)
        {
            return value != null && expected != null && value.Pointer == expected.Pointer;
        }

        private static bool TryCast<T>(object value, out T result)
            where T : Il2CppObjectBase
        {
            try
            {
                result = value == null ? null : ((Il2CppObjectBase)value).Cast<T>();
                return result != null;
            }
            catch (Exception)
            {
                result = null;
                return false;
            }
        }

        private static void Track(Game::play.day.booth.Booth booth)
        {
            if (resetting)
                return;
            if (booth?.day == null)
            {
                if (trackedPaperPointer != IntPtr.Zero || forceSessionActive)
                    ResetBombState();
                else
                    Unregister();
                return;
            }

            var paper = FindBomb(booth);
            if (paper == null)
            {
                if (trackedPaperPointer != IntPtr.Zero && !busy)
                {
                    Plugin.Log.LogInfo("Time bomb paper left the booth; bomb actions unregistered.");
                    ResetBombState();
                }
                else
                {
                    Unregister();
                }
                return;
            }

            trackedBooth = booth;
            int dayId = booth.day.id;
            if (trackedDayId != dayId || trackedPaperPointer != paper.Pointer)
            {
                ResetBombState();
                trackedBooth = booth;
                trackedDayId = dayId;
                trackedPaperPointer = paper.Pointer;
                Plugin.Log.LogInfo($"Time bomb encountered: day={dayId}; paperPointer={paper.Pointer}.");
            }

            SyncFromNativePaper(booth, paper);
            if (forceSessionActive && (disarmed || exploded))
                EndForce();

            // A rulebook, border event, or day-end suspension always owns
            // the player. Pause only the bomb force window; its bomb-specific
            // suspension remains in place until the bomb encounter ends.
            if (ActionSuspension.HasNonBombSuspension)
            {
                PauseForce();
                Unregister();
                return;
            }

            if (forceSessionActive)
            {
                RefreshForce(booth, paper);
                Unregister();
                return;
            }

            if (ActionSuspension.IsSuspended || busy)
            {
                Unregister();
                return;
            }

            if (ShouldBeginForce(paper))
            {
                BeginForce(booth, paper);
                return;
            }

            RefreshActions(booth, paper);
        }

        private static bool ShouldBeginForce(Game::play.day.booth.Paper paper)
        {
            if (busy || exploded || disarmed || !calenskDisarmInstruction ||
                (!inspectCompleted && !opened) || (!inspected && !opened) ||
                trackedBooth == null || paper == null ||
                WebsocketConnection.Instance == null ||
                !IsItemReady(trackedBooth, paper) || !EngineReady(trackedBooth))
                return false;
            return true;
        }

        private static void BeginForce(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper)
        {
            if (forceSessionActive || !ShouldBeginForce(paper))
                return;

            forceSessionActive = true;
            forcePaused = false;
            forceKind = opened ? TimeBombActionKind.Wire : TimeBombActionKind.Screw;
            forceSignature = null;
            EndForceWindow();
            ActionSuspension.SetBombSuspended(true);
            RefreshForce(booth, paper);
            Plugin.Log.LogInfo($"Time bomb force session started: stage={forceKind}.");
        }

        private static void RefreshForce(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper)
        {
            if (!forceSessionActive)
                return;
            if (ActionSuspension.HasNonBombSuspension)
            {
                PauseForce();
                return;
            }
            if (!ActionSuspension.IsBombSuspended)
                ActionSuspension.SetBombSuspended(true);

            forcePaused = false;
            var kind = opened ? TimeBombActionKind.Wire : TimeBombActionKind.Screw;
            string signature = GetForceSignature(kind);
            if (forceWindow != null &&
                forceWindow.CurrentState != ActionWindow.State.Ended)
            {
                if (forceKind == kind && forceSignature == signature)
                    return;
                EndForceWindow();
                forceGeneration++;
            }

            forceKind = kind;
            forceSignature = signature;
            ScheduleForce(booth, paper);
        }

        private static void ScheduleForce(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper)
        {
            if (forceScheduled || !forceSessionActive || forcePaused || busy ||
                forceChoiceBusy || ActionSuspension.HasNonBombSuspension ||
                WebsocketConnection.Instance == null || exploded || disarmed ||
                forceWindow != null && forceWindow.CurrentState != ActionWindow.State.Ended ||
                !IsItemReady(booth, paper) || !EngineReady(booth))
                return;

            var kind = opened ? TimeBombActionKind.Wire : TimeBombActionKind.Screw;
            if (GetForceChoiceIndices(kind).Count == 0)
                return;

            forceScheduled = true;
            int generation = ++forceGeneration;
            if (MainThreadUtil.Instance == null)
                MainThreadUtil.Setup();
            MainThreadUtil.Instance.StartCoroutine(
                ForceAfterDelay(booth, paper, generation));
        }

        private static IEnumerator ForceAfterDelay(
            Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper, int generation)
        {
            // Let the preceding action's response and native op queue settle
            // before sending the next link in the chain.
            yield return new WaitForSecondsRealtime(0.2f);
            forceScheduled = false;
            if (generation != forceGeneration || !forceSessionActive || forcePaused ||
                busy || forceChoiceBusy || ActionSuspension.HasNonBombSuspension ||
                booth?.day == null || paper == null ||
                paper.Pointer != trackedPaperPointer)
                yield break;
            CreateForce(booth, paper);
        }

        private static void CreateForce(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper)
        {
            if (!forceSessionActive || forcePaused || busy || forceChoiceBusy ||
                ActionSuspension.HasNonBombSuspension || exploded || disarmed ||
                WebsocketConnection.Instance == null ||
                !IsItemReady(booth, paper) || !EngineReady(booth) ||
                forceWindow != null && forceWindow.CurrentState != ActionWindow.State.Ended)
                return;

            var kind = opened ? TimeBombActionKind.Wire : TimeBombActionKind.Screw;
            var choices = GetForceChoiceIndices(kind);
            if (choices.Count == 0)
                return;

            try
            {
                if (!ActionSuspension.IsBombSuspended)
                    ActionSuspension.SetBombSuspended(true);
                if (forceWindowHost == null)
                {
                    forceWindowHost = new GameObject("TimeBombForceHost")
                    {
                        hideFlags = HideFlags.HideAndDontSave
                    };
                }

                forceKind = kind;
                forceSignature = GetForceSignature(kind);
                forceWindow = ActionWindow.Create(forceWindowHost);
                foreach (int index in choices)
                    forceWindow.AddAction(new TimeBombAction(
                        booth, paper, kind, index, true));

                string message = kind == TimeBombActionKind.Screw
                    ? ScrewForceMessage
                    : WireForceMessage;
                string state = kind == TimeBombActionKind.Screw
                    ? $"Time bomb inspection: {choices.Count} screw choice(s) remaining."
                    : $"Time bomb opened: {choices.Count} wire choice(s) remaining.";
                forceWindow.SetForce(() => forceSessionActive && !forcePaused,
                    message, state, true, ActionsForce.Priority.High);
                forceWindow.Register();
                forceWindow.Force();
                Plugin.Log.LogInfo(
                    $"Time bomb force sent: stage={kind}; choices={choices.Count}; message={message}");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Could not create time bomb force: {ex}");
                EndForce();
            }
        }

        private static List<int> GetForceChoiceIndices(TimeBombActionKind kind)
        {
            var result = new List<int>();
            if (kind == TimeBombActionKind.Screw)
            {
                for (int i = 0; i < 4; i++)
                {
                    if (!unscrewedScrews.Contains(i))
                        result.Add(i);
                }
            }
            else if (kind == TimeBombActionKind.Wire)
            {
                for (int i = 0; i < 4; i++)
                {
                    if (!cutWires.Contains(i))
                        result.Add(i);
                }
            }
            return result;
        }

        private static string GetForceSignature(TimeBombActionKind kind)
        {
            return kind + ":" + string.Join(",",
                GetForceChoiceIndices(kind).ConvertAll(i => i.ToString()).ToArray());
        }

        private static void PauseForce()
        {
            if (!forceSessionActive)
                return;
            forcePaused = true;
            forceGeneration++;
            forceScheduled = false;
            EndForceWindow();
        }

        private static void EndForce()
        {
            forceGeneration++;
            forceScheduled = false;
            forceSessionActive = false;
            forcePaused = false;
            EndForceWindow();
            ActionSuspension.SetBombSuspended(false);
        }

        private static void EndForceWindow()
        {
            if (forceWindow != null &&
                forceWindow.CurrentState != ActionWindow.State.Ended)
                forceWindow.End();
            forceWindow = null;
            forceSignature = null;
        }

        private static void SyncFromNativePaper(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper)
        {
            try
            {
                var item = paper.deskItem;
                if (item != null)
                {
                    var center = item.autoUnclippedCenter();
                    var target = InspectTarget;
                    if (center != null &&
                        (center.x - target.x) * (center.x - target.x) +
                        (center.y - target.y) * (center.y - target.y) <= 64)
                    {
                        inspected = true;
                    }
                }

                // Opening the native paper is also a useful recovery path
                // when the player performed the last screw manually.
                if (string.Equals(paper.get_pageId(), "open", StringComparison.Ordinal))
                {
                    inspected = true;
                    opened = true;
                    for (int i = 0; i < 4; i++)
                        unscrewedScrews.Add(i);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Time bomb native state check failed: {ex.Message}");
            }
        }

        internal static bool IsBombPaper(Game::play.day.booth.Paper paper)
        {
            return paper != null && string.Equals(paper.def?.id, BombPaperId,
                StringComparison.Ordinal);
        }

        private static Game::play.day.booth.Paper FindBomb(
            Game::play.day.booth.Booth booth)
        {
            if (booth?.papers == null)
                return null;

            var node = booth.papers.h;
            for (int i = 0; node != null && i < 40; i++)
            {
                try
                {
                    var paper = ((Il2CppObjectBase)node.item).Cast<Game::play.day.booth.Paper>();
                    if (IsBombPaper(paper))
                        return paper;
                }
                catch (Exception)
                {
                }
                node = node.next;
            }
            return null;
        }

        private static string Stage(Game::play.day.booth.Paper paper)
        {
            if (paper == null || exploded)
                return "none";
            if (disarmed)
                return wantBombEnabled ? "give" : "give-waiting";
            if (opened)
                return "wires-" + nextWire;
            if (inspected)
                return "screws-" + nextScrew;
            return "inspect";
        }

        private static void RefreshActions(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper)
        {
            if (booth == null || paper == null || ActionSuspension.IsSuspended)
            {
                Unregister();
                return;
            }
            // Keep the current actions registered while a native action is
            // running. Validation rejects other choices until it finishes.
            if (busy || WebsocketConnection.Instance == null)
                return;

            // Desired actions are the unused indices for the current native
            // stage. Used indices are tracked independently so choices may
            // be made out of order without registering an action twice.
            var desired = new List<(TimeBombActionKind Kind, int Index)>();
            if (!exploded)
            {
                if (disarmed)
                {
                    if (wantBombEnabled)
                        desired.Add((TimeBombActionKind.Give, -1));
                }
                else if (opened)
                {
                    for (int i = 0; i < 4; i++)
                    {
                        if (!cutWires.Contains(i))
                            desired.Add((TimeBombActionKind.Wire, i));
                    }
                }
                else if (inspected)
                {
                    for (int i = 0; i < 4; i++)
                    {
                        if (!unscrewedScrews.Contains(i))
                            desired.Add((TimeBombActionKind.Screw, i));
                    }
                }
                else if (calenskDisarmInstruction)
                {
                    desired.Add((TimeBombActionKind.Inspect, -1));
                }
            }

            // Remove only actions that are no longer desired. The other
            // screw/wire actions remain registered across individual uses.
            for (int i = registeredActions.Count - 1; i >= 0; i--)
            {
                var action = registeredActions[i];
                if (!desired.Exists(d => d.Kind == action.Kind && d.Index == action.Index))
                    UnregisterAction(action);
            }

            // Temporary native animation/op-queue busy states do not clear
            // the remaining actions. New stage actions wait until ready.
            bool ready = IsItemReady(booth, paper) && EngineReady(booth);
            if (!ready)
                return;

            bool added = false;
            foreach (var item in desired)
            {
                if (registeredActions.Exists(a => a.Kind == item.Kind && a.Index == item.Index))
                    continue;

                var action = new TimeBombAction(booth, paper, item.Kind, item.Index);
                registeredActions.Add(action);
                NeuroActionHandler.RegisterActions(action);
                if (item.Kind == TimeBombActionKind.Inspect)
                    PokeManager.SetBombActionAvailable(booth.day.id, true);
                added = true;
            }
            if (added)
            {
                Plugin.Log.LogInfo(
                    $"Registered time bomb actions: stage={Stage(paper)}; count={registeredActions.Count}; day={booth.day.id}; wantBombEnabled={wantBombEnabled}; calenskInstruction={calenskDisarmInstruction}.");
            }
        }

        internal static bool CanExecute(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper, TimeBombActionKind kind, int index,
            bool forceChoice = false)
        {
            if (booth?.day == null || paper == null || busy ||
                DocumentActionManager.IsDragInProgress ||
                !IsItemReady(booth, paper) || !EngineReady(booth) || exploded)
                return false;
            if (forceChoice)
            {
                if (!forceSessionActive || forcePaused || forceChoiceBusy || forceKind != kind ||
                    ActionSuspension.HasNonBombSuspension)
                    return false;
            }
            else if (ActionSuspension.IsSuspended)
            {
                return false;
            }
            if (paper.Pointer != trackedPaperPointer || booth.day.id != trackedDayId)
                return false;

            switch (kind)
            {
                case TimeBombActionKind.Inspect:
                    return calenskDisarmInstruction && !inspected && !opened && !disarmed;
                case TimeBombActionKind.Screw:
                    return inspected && !opened && !disarmed && index >= 0 && index < 4 &&
                        !unscrewedScrews.Contains(index);
                case TimeBombActionKind.Wire:
                    return opened && !disarmed && index >= 0 && index < 4 &&
                        !cutWires.Contains(index);
                case TimeBombActionKind.Give:
                    return disarmed && wantBombEnabled && !exploded;
                default:
                    return false;
            }
        }

        internal static void Start(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper, TimeBombActionKind kind, int index,
            bool forceChoice = false)
        {
            if (!CanExecute(booth, paper, kind, index, forceChoice))
                return;

            if (forceChoice)
                forceChoiceBusy = true;
            busy = true;
            busyPaperPointer = paper.Pointer;
            busyItemPointer = paper.deskItem?.Pointer ?? IntPtr.Zero;
            if (MainThreadUtil.Instance == null)
                MainThreadUtil.Setup();
            MainThreadUtil.Instance.StartCoroutine(Run(booth, paper, kind, index));
        }

        private static IEnumerator Run(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper, TimeBombActionKind kind, int index)
        {
            var routine = RunAction(booth, paper, kind, index);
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
                    Plugin.Log.LogWarning($"Time bomb action '{kind}' failed: {ex}");
                    break;
                }
                if (!moved)
                    break;
                yield return current;
            }

            busy = false;
            forceChoiceBusy = false;
            busyPaperPointer = IntPtr.Zero;
            busyItemPointer = IntPtr.Zero;
            if (trackedBooth != null)
                Track(trackedBooth);
        }

        private static IEnumerator RunAction(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper, TimeBombActionKind kind, int index)
        {
            var item = paper.deskItem;
            if (item == null)
                yield break;

            if (kind == TimeBombActionKind.Inspect)
            {
                var start = item.autoUnclippedCenter();
                var target = InspectTarget;
                Plugin.Log.LogInfo(
                    $"Inspect bomb: drag from {Point(start)} to itemCenter {Point(target)}.");
                var drag = DocumentActionManager.DragWithNativeReact(item, start, target);
                while (drag.MoveNext())
                    yield return drag.Current;
                if (!DocumentActionManager.nativeDragSucceeded)
                {
                    Plugin.Log.LogWarning("Inspect bomb: native drag did not complete.");
                    yield break;
                }

                inspected = true;
                yield return new WaitForSecondsRealtime(0.5f);

                // The native closed page link requests UnsealTimeBomb. This
                // is the same transition as clicking the bomb after the drag.
                FollowLink(paper, "closed");
                inspectCompleted = true;
                yield return new WaitForSecondsRealtime(0.5f);
                Plugin.Log.LogInfo(
                    $"Inspect bomb complete: page={paper.get_pageId()}; inspected={inspected}; nextScrew={nextScrew}.");
                yield break;
            }

            if (kind == TimeBombActionKind.Screw)
            {
                int before = unscrewSerial;
                FollowLink(paper, "#timebomb-screw" + index);
                yield return new WaitForSecondsRealtime(0.35f);
                if (unscrewSerial == before)
                    Plugin.Log.LogWarning($"Time bomb screw {index} did not reach the native handler; engine may still be busy.");
                else
                    Plugin.Log.LogInfo($"Time bomb screw {index} callback observed; lastIndex={lastUnscrewIndex}; nextScrew={nextScrew}.");
                yield break;
            }

            if (kind == TimeBombActionKind.Wire)
            {
                int before = wireSerial;
                FollowLink(paper, "#timebomb-wire" + index);
                yield return new WaitForSecondsRealtime(0.35f);
                if (wireSerial == before)
                    Plugin.Log.LogWarning($"Time bomb wire {index} did not reach the native handler; engine may still be busy.");
                else
                    Plugin.Log.LogInfo($"Time bomb wire {index} callback observed; lastIndex={lastWireIndex}; nextWire={nextWire}; disarmed={disarmed}.");
                yield break;
            }

            if (kind == TimeBombActionKind.Give)
            {
                int giveBefore = nativeGiveSerial;
                var start = item.autoUnclippedCenter();
                var target = GiveTarget;
                Plugin.Log.LogInfo(
                    $"Give bomb to Calensk: drag from {Point(start)} to itemCenter {Point(target)}; wantBombEnabled={wantBombEnabled}.");
                var drag = DocumentActionManager.DragWithNativeReact(item, start, target);
                while (drag.MoveNext())
                    yield return drag.Current;
                if (!DocumentActionManager.nativeDragSucceeded)
                {
                    Plugin.Log.LogWarning("Give bomb to Calensk: native drag did not complete.");
                    yield break;
                }

                yield return new WaitForSecondsRealtime(0.25f);
                bool wasGiven = false;
                try
                {
                    wasGiven = item.get_wasGiven();
                    // Use the same native deskItem_onGiven callback as normal
                    // document hand-offs, but do not call CompleteTraveler:
                    // the bomb is given to Calensk, not returned to a traveller.
                    if (!wasGiven && nativeGiveSerial == giveBefore && FindBomb(booth) != null)
                    {
                        booth.deskItem_onGiven(item);
                        Plugin.Log.LogInfo("Give bomb to Calensk: invoked native deskItem_onGiven fallback.");
                    }
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning($"Give bomb to Calensk: native give callback failed: {ex.Message}");
                }

                yield return new WaitForSecondsRealtime(0.75f);
                Plugin.Log.LogInfo(
                    $"Give bomb to Calensk complete: stillPresent={FindBomb(booth) != null}; wasGiven={wasGiven}.");
            }
        }

        private static void FollowLink(Game::play.day.booth.Paper paper, string link)
        {
            var rect = paper?.deskItem?.worldRect();
            paper?.followLink(link, rect);
            Plugin.Log.LogInfo($"Time bomb action followed native link: paper={paper?.idWithIndex}; link={link}.");
        }

        private static bool IsItemReady(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper)
        {
            try
            {
                var item = paper?.deskItem;
                return item != null && !item.dragging && !item.get_isGiving() &&
                    !item.get_isHiding() && !item.autoIsAnimating() &&
                    !DocumentActionManager.IsDragInProgress;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool EngineReady(Game::play.day.booth.Booth booth)
        {
            try
            {
                return booth?.engine == null || !booth.engine.get_opQueHasItems();
            }
            catch (Exception)
            {
                return true;
            }
        }

        internal static string Ordinal(int index)
        {
            switch (index)
            {
                case 0: return "first";
                case 1: return "second";
                case 2: return "third";
                case 3: return "fourth";
                default: return (index + 1).ToString();
            }
        }

        private static string Point(Game::app.vis.PointData point)
        {
            return point == null ? "null" : $"{point.x},{point.y}";
        }

        private static void ResetBombState()
        {
            if (resetting)
                return;
            resetting = true;
            try
            {
                EndForce();
                Unregister();
                PokeManager.SetBombActionAvailable(trackedDayId, false);
                trackedBooth = null;
                trackedPaperPointer = IntPtr.Zero;
                trackedDayId = -1;
                inspected = false;
                opened = false;
                disarmed = false;
                exploded = false;
                wantBombEnabled = false;
                calenskDisarmInstruction = false;
                inspectCompleted = false;
                unscrewedScrews.Clear();
                cutWires.Clear();
                forceChoiceBusy = false;
                forceKind = TimeBombActionKind.Inspect;
                busy = false;
                busyPaperPointer = IntPtr.Zero;
                busyItemPointer = IntPtr.Zero;
                nativeGiveSerial = 0;
                unscrewSerial = 0;
                wireSerial = 0;
                lastUnscrewIndex = -1;
                lastWireIndex = -1;
            }
            finally
            {
                resetting = false;
            }
        }

        internal static void Suspend()
        {
            Unregister();
            if (ActionSuspension.HasNonBombSuspension)
                PauseForce();
        }

        internal static void Resume()
        {
            if (!resetting && trackedBooth != null)
                Track(trackedBooth);
        }

        private static void UnregisterAction(TimeBombAction action)
        {
            if (action == null)
                return;
            registeredActions.Remove(action);
            if (WebsocketConnection.Instance != null)
                NeuroActionHandler.UnregisterActions(action);
            Plugin.Log.LogInfo($"Unregistered used time bomb action: {action.Name}.");
        }

        private static void Unregister()
        {
            if (registeredActions.Count > 0 && WebsocketConnection.Instance != null)
                NeuroActionHandler.UnregisterActions(registeredActions.ToArray());
            registeredActions.Clear();
        }
    }
}
