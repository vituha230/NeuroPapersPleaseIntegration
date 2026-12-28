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
    internal sealed class InspectionItem
    {
        public InspectionItem(Game::play.day.booth.Inspectable inspectable,
            string key, string name)
        {
            Inspectable = inspectable;
            Key = key;
            Name = name;
        }

        public Game::play.day.booth.Inspectable Inspectable { get; }
        public string Key { get; }
        public string Name { get; }
    }

    internal sealed class InspectionChoiceAction : NeuroAction
    {
        private readonly InspectionItem item;

        public InspectionChoiceAction(InspectionItem item)
        {
            this.item = item;
        }

        public override string Name => ActionNames.Normalize(item.Name);
        protected override string Description => "Compare " + item.Name;
        protected override JsonSchema Schema => null;

        protected override ExecutionResult Validate(ActionJData actionData)
        {
            return InspectionModeManager.CanChoose(item)
                ? ExecutionResult.Success("Processing...")
                : ExecutionResult.Failure("This inspection choice is no longer available.");
        }

        protected override void Execute()
        {
            InspectionModeManager.Choose(item);
        }
    }

    internal sealed class InspectionCancelAction : NeuroAction
    {
        public override string Name => ActionNames.Normalize("Cancel");
        protected override string Description => "Exit inspection mode without comparing.";
        protected override JsonSchema Schema => null;

        protected override ExecutionResult Validate(ActionJData actionData)
        {
            return InspectionModeManager.CanCancel()
                ? ExecutionResult.Success("Processing...")
                : ExecutionResult.Failure("This inspection choice is no longer available.");
        }

        protected override void Execute()
        {
            InspectionModeManager.Cancel();
        }
    }

    internal sealed class InspectionDecisionAction : NeuroAction
    {
        private readonly string decision;

        public InspectionDecisionAction(string decision)
        {
            this.decision = decision;
        }

        public override string Name => ActionNames.Normalize(decision);
        protected override string Description => decision == "Interrogate"
            ? "Ask the traveller for an explanation."
            : "Exit inspection mode without interrogating.";
        protected override JsonSchema Schema => null;

        protected override ExecutionResult Validate(ActionJData actionData)
        {
            return InspectionModeManager.CanDecide(decision)
                ? ExecutionResult.Success("Processing...")
                : ExecutionResult.Failure("This inspection decision is no longer available.");
        }

        protected override void Execute()
        {
            InspectionModeManager.Decide(decision);
        }
    }

    internal sealed class InspectionComparison
    {
        public InspectionComparison(string text, bool discrepancy)
        {
            Text = text;
            Discrepancy = discrepancy;
        }

        public string Text { get; }
        public bool Discrepancy { get; }
    }

    internal sealed class InspectionModeAction : NeuroAction
    {
        private readonly Game::play.day.booth.Booth booth;

        public InspectionModeAction(Game::play.day.booth.Booth booth)
        {
            this.booth = booth;
        }

        public override string Name => ActionNames.Normalize("Inspection mode");
        protected override string Description =>
            "Enter inspection mode... to compare two pieces of information.";
        protected override JsonSchema Schema => null;

        protected override ExecutionResult Validate(ActionJData actionData)
        {
            return InspectionModeManager.CanStart(booth)
                ? ExecutionResult.Success("Processing...")
                : ExecutionResult.Failure("Inspection mode is not currently available.");
        }

        protected override void Execute()
        {
            InspectionModeManager.Start(booth);
        }
    }

    internal static class InspectionModeManager
    {
        private static ActionWindow currentWindow;
        private static InspectionModeAction registeredAction;
        // Temporary: hide the old player action; automatic Match discrepancy
        // continues to use the native inspection planner directly.
        private static bool hideInspectionModeAction = true;
        private static int registeredDayId = -1;
        private static IntPtr registeredBoothPointer = IntPtr.Zero;
        private static bool startBusy;
        private static GameObject windowHost;
        private static Game::play.day.booth.Booth activeBooth;
        private static Game::play.day.booth.InspectUi activeUi;
        private static Game::play.day.booth.Paper rulebook;
        private static bool sessionActive;
        private static bool choiceBusy;
        private static bool decisionActive;
        private static bool decisionBusy;
        private static int choiceGeneration;
        private static InspectionItem firstItem;
        private static InspectionItem secondItem;
        private static string comparisonText;
        private static readonly List<InspectionItem> sessionItems = new();
        private static readonly List<InspectionItem> currentItems = new();
        private static bool automaticComparison;
        private static bool automaticRoutineRunning;
        private static string automaticFirstPath;
        private static string automaticSecondPath;

        internal static bool IsSessionActive => sessionActive;
        internal static bool IsAutomaticComparisonActive => automaticComparison;

        // Keep poke generation paused from the first forced choice through
        // native interrogation processing, not only while a window is visible.
        internal static bool IsForcedChoiceActive =>
            sessionActive && (decisionActive || decisionBusy || choiceBusy ||
                (currentWindow != null && currentWindow.CurrentState != ActionWindow.State.Ended));

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "update")]
        [HarmonyPostfix]
        private static void TrackInspectionAction(Game::play.day.booth.Booth __instance)
        {
            TrackAction(__instance);
        }

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "inspectUi_onOpen")]
        [HarmonyPostfix]
        private static void TrackInspectOpen(Game::play.day.booth.Booth __instance)
        {
            Begin(__instance);
        }

        [HarmonyPatch(typeof(Game::play.day.booth.InspectUi), "set_open")]
        [HarmonyPostfix]
        private static void TrackInspectOpenChanged(
            Game::play.day.booth.InspectUi __instance, bool __0)
        {
            if (__0)
            {
                Begin(__instance.booth);
                return;
            }

            if (sessionActive && activeUi != null &&
                activeUi.Pointer == __instance.Pointer)
                EndSession();
        }

        private static void Begin(Game::play.day.booth.Booth booth)
        {
            if (sessionActive)
            {
                // The automatic planner opens the native UI itself. Keep the
                // existing routine alive and refresh its native UI reference;
                // do not start a second planner from inspectUi_onOpen.
                if (automaticComparison && automaticRoutineRunning)
                {
                    activeBooth = booth;
                    activeUi = booth?.inspectUi;
                }
                return;
            }
            if (booth?.inspectUi == null || ActionSuspension.IsSuspended)
                return;

            activeBooth = booth;
            activeUi = booth.inspectUi;
            firstItem = null;
            secondItem = null;
            comparisonText = null;
            decisionActive = false;
            decisionBusy = false;
            sessionItems.Clear();
            currentItems.Clear();
            sessionActive = true;
            choiceBusy = false;
            int generation = ++choiceGeneration;

            EnsureCoroutineHost();
            if (automaticComparison)
            {
                automaticRoutineRunning = true;
                MainThreadUtil.Instance.StartCoroutine(AutomaticComparisonRoutine(generation));
            }
            else
                MainThreadUtil.Instance.StartCoroutine(BeginAfterOpen(generation));
            Plugin.Log.LogInfo(automaticComparison
                ? $"Inspection mode opened for automatic comparison: {automaticFirstPath} vs {automaticSecondPath}."
                : "Inspection mode opened; preparing item choices.");
        }

        private static void TrackAction(Game::play.day.booth.Booth booth)
        {
            try
            {
                if (hideInspectionModeAction)
                {
                    UnregisterAction();
                    return;
                }

                if (ActionSuspension.IsSuspended || sessionActive || startBusy ||
                    booth?.day == null ||
                    !StartDayActionManager.CanRegisterDayActions(booth.day.id) ||
                    booth?.inspectUi == null ||
                    booth.introRevealTextEnt?.visible != false ||
                    GiveBackActionManager.IsAwaitingNextTraveler ||
                    !CanOpenInspectionUi(booth))
                {
                    UnregisterAction();
                    return;
                }

                if (registeredAction != null && registeredDayId == booth.day.id &&
                    registeredBoothPointer == booth.Pointer)
                    return;

                UnregisterAction();
                if (WebsocketConnection.Instance == null)
                    return;

                registeredAction = new InspectionModeAction(booth);
                NeuroActionHandler.RegisterActions(registeredAction);
                registeredDayId = booth.day.id;
                registeredBoothPointer = booth.Pointer;
                Plugin.Log.LogInfo($"Registered player action '{registeredAction.Name}'.");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Inspection mode action registration failed: {ex.Message}");
                UnregisterAction();
            }
        }

        internal static bool CanStart(Game::play.day.booth.Booth booth)
        {
            return !sessionActive && !startBusy && !ActionSuspension.IsSuspended &&
                booth?.day != null &&
                StartDayActionManager.CanRegisterDayActions(booth.day.id) &&
                !GiveBackActionManager.IsAwaitingNextTraveler &&
                CanOpenInspectionUi(booth) && WebsocketConnection.Instance != null;
        }

        internal static bool CanStartComparison(Game::play.day.booth.Booth booth)
        {
            // A newer automatic comparison must not replace an accepted
            // interrogation/do-nothing decision while that decision is processing.
            if (ActionSuspension.IsForcedChoiceActive || decisionActive || decisionBusy)
                return false;

            bool replacingAutomatic = automaticComparison && sessionActive;
            if (startBusy || (!replacingAutomatic && ActionSuspension.IsSuspended) ||
                booth?.day == null ||
                StartDayActionManager.CanRegisterDayActions(booth.day.id) == false ||
                GiveBackActionManager.IsAwaitingNextTraveler ||
                DocumentActionManager.IsDragInProgress || DocumentActionManager.IsInspectionBusy ||
                StampActionManager.IsBusy || GiveBackActionManager.IsBusy ||
                EzicDecoderActionManager.IsBusy ||
                WebsocketConnection.Instance == null)
                return false;

            try
            {
                bool reuseTrackedSession = sessionActive &&
                    activeBooth?.Pointer == booth.Pointer;
                if (sessionActive && !reuseTrackedSession)
                    return false;

                // A newer Match discrepancy request replaces the active
                // automatic routine, even while its UI is still opening.
                if (automaticComparison && (reuseTrackedSession || !sessionActive))
                    return true;

                // A player may already have opened the native inspection UI.
                // Reuse an idle session instead of trying to click a button which
                // is no longer present. An active choice/decision window still
                // belongs to the old inspection-mode flow and must finish first.
                if (reuseTrackedSession)
                {
                    return booth.inspectUi?.get_open() == true &&
                        !booth.inspectUi.disabled && !choiceBusy && !decisionActive &&
                        (currentWindow == null ||
                         currentWindow.CurrentState == ActionWindow.State.Ended);
                }

                if (booth.inspectUi?.get_open() == true)
                    return booth.inspectUi.disabled == false;
                return CanStart(booth) && InspectionNativeBridge.Bootstrap?.layout != null;
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static void StartComparison(Game::play.day.booth.Booth booth,
            string firstPath, string secondPath)
        {
            if (!CanStartComparison(booth) || string.IsNullOrWhiteSpace(firstPath) ||
                string.IsNullOrWhiteSpace(secondPath) ||
                string.Equals(firstPath, secondPath, StringComparison.OrdinalIgnoreCase))
                return;

            bool reuseTrackedSession = sessionActive;
            if (automaticComparison && sessionActive)
            {
                Plugin.Log.LogInfo(
                    $"Match discrepancy replacement requested: {automaticFirstPath} vs {automaticSecondPath} -> {firstPath} vs {secondPath}.");

                // Invalidate the old routine before touching shared planner
                // state. Its stale exits must not reset the new routine.
                int generation = ++choiceGeneration;
                InspectionNativeBridge.Reset();
                ClearSelectedInspectables();
                EndCurrentWindow();

                bool usesRulebook = firstPath.StartsWith("Rules/", StringComparison.Ordinal) ||
                    secondPath.StartsWith("Rules/", StringComparison.Ordinal);
                if (rulebook != null && !usesRulebook)
                    CloseRulebookAfterInspection(rulebook);
                rulebook = usesRulebook ? InspectableCatalog.FindPaper(booth, "Rules") : null;
                automaticFirstPath = firstPath;
                automaticSecondPath = secondPath;
                automaticRoutineRunning = true;
                EnsureCoroutineHost();
                MainThreadUtil.Instance.StartCoroutine(
                    AutomaticComparisonRoutine(generation));
                ActionSuspension.Suspend();
                return;
            }
            if (automaticComparison)
                Finish();

            if (reuseTrackedSession && activeUi?.selectedInspectables != null &&
                activeUi.selectedInspectables.length > 0)
            {
                // The native planner toggles selections. Starting it with an
                // existing selection could deselect the player's first item.
                Plugin.Log.LogWarning(
                    "Match discrepancy requires an inspection session with no existing selections.");
                return;
            }

            automaticComparison = true;
            automaticFirstPath = firstPath;
            automaticSecondPath = secondPath;
            if (!reuseTrackedSession)
                rulebook = null;
            if (firstPath.StartsWith("Rules/", StringComparison.Ordinal) ||
                secondPath.StartsWith("Rules/", StringComparison.Ordinal))
                rulebook = InspectableCatalog.FindPaper(booth, "Rules");

            Plugin.Log.LogInfo($"Match discrepancy requested: {firstPath} vs {secondPath}; rulebook={rulebook != null}; reuseSession={reuseTrackedSession}.");
            try
            {
                if (reuseTrackedSession)
                {
                    int generation = ++choiceGeneration;
                    EndCurrentWindow();
                    EnsureCoroutineHost();
                    automaticRoutineRunning = true;
                    MainThreadUtil.Instance.StartCoroutine(
                        AutomaticComparisonRoutine(generation));
                    ActionSuspension.Suspend();
                    return;
                }

                if (booth.inspectUi?.get_open() == true)
                {
                    Begin(booth);
                    ActionSuspension.Suspend();
                    return;
                }
                // Unlike the old Inspection mode action, the automatic
                // planner must get the first input while the UI is closed.
                // getNextInspectDrag opens inspection, exposes papers and
                // turns pages before it clicks the requested fields.
                StartAutomaticComparison(booth);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Could not start automatic comparison: {ex.Message}");
                ResetAutomaticRequest();
            }
        }

        private static void StartAutomaticComparison(
            Game::play.day.booth.Booth booth)
        {
            if (!CanStart(booth))
            {
                ResetAutomaticRequest();
                return;
            }

            try
            {
                UnregisterAction();
                activeBooth = booth;
                activeUi = booth.inspectUi;
                firstItem = null;
                secondItem = null;
                comparisonText = null;
                sessionItems.Clear();
                currentItems.Clear();
                sessionActive = true;
                choiceBusy = false;
                decisionActive = false;
                decisionBusy = false;
                automaticRoutineRunning = true;
                int generation = ++choiceGeneration;
                EnsureCoroutineHost();
                MainThreadUtil.Instance.StartCoroutine(
                    AutomaticComparisonRoutine(generation));
                // The native planner owns input until it finishes. Suspend
                // ordinary actions so they cannot start competing drags.
                ActionSuspension.Suspend();
                Plugin.Log.LogInfo(
                    $"Automatic comparison started before opening inspection: {automaticFirstPath} vs {automaticSecondPath}.");
            }
            catch (Exception ex)
            {
                automaticRoutineRunning = false;
                Plugin.Log.LogWarning($"Could not start native comparison planner: {ex}");
                ResetAutomaticRequest();
            }
        }

        private static bool CanOpenInspectionUi(Game::play.day.booth.Booth booth)
        {
            try
            {
                var ui = booth?.inspectUi;
                return ui != null && !ui.disabled && !ui.get_open();
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool CanOpenNativeButton(Game::play.day.booth.Booth booth)
        {
            try
            {
                var ui = booth?.inspectUi;
                return ui != null && !ui.disabled && !ui.get_open() &&
                    ui.getOpenButtonHitRect() != null &&
                    ui.autoGetOpenButtonCenter() != null;
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static void Start(Game::play.day.booth.Booth booth)
        {
            StartInternal(booth, false);
        }

        private static void StartInternal(Game::play.day.booth.Booth booth,
            bool preserveRulebook)
        {
            if (!CanStart(booth))
                return;

            if (!preserveRulebook)
                rulebook = null;
            startBusy = true;
            UnregisterAction();
            EnsureCoroutineHost();
            MainThreadUtil.Instance.StartCoroutine(PressOpenButton(booth));
        }

        internal static void StartFromRulebook(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper rules)
        {
            if (booth?.inspectUi == null || rules == null ||
                sessionActive || startBusy)
                return;

            rulebook = rules;
            EnsureCoroutineHost();
            MainThreadUtil.Instance.StartCoroutine(
                StartFromRulebookAfterDelay(booth));
        }

        private static IEnumerator StartFromRulebookAfterDelay(
            Game::play.day.booth.Booth booth)
        {
            yield return new WaitForSecondsRealtime(0.25f);
            if (sessionActive || startBusy || ActionSuspension.IsSuspended ||
                booth?.inspectUi == null)
            {
                rulebook = null;
                Plugin.Log.LogWarning("Rulebook Inspection mode handoff could not start because another session is active.");
                yield break;
            }

            if (booth.inspectUi.get_open())
            {
                // The rulebook may already have opened the native inspection
                // UI. Reuse that UI and run the usual forced comparison flow.
                Begin(booth);
                yield break;
            }

            if (!CanStart(booth))
            {
                // A drawn rulebook can cover or replace the normal open-button
                // geometry. The native UI and its open callback are still valid,
                // so use them directly for this rulebook-initiated handoff.
                if (TryOpenInspectionDirectly(booth))
                    yield break;

                string buttonState;
                try
                {
                    var ui = booth?.inspectUi;
                    buttonState = $"disabled={ui?.disabled}; open={ui?.get_open()}; " +
                        $"hitRect={ui?.getOpenButtonHitRect() != null}; " +
                        $"center={ui?.autoGetOpenButtonCenter() != null}";
                }
                catch (Exception ex)
                {
                    buttonState = ex.Message;
                }

                rulebook = null;
                Plugin.Log.LogWarning(
                    $"Rulebook Inspection mode handoff could not find the native inspect button ({buttonState}).");
                yield break;
            }
            StartInternal(booth, true);
        }

        private static bool TryOpenInspectionDirectly(Game::play.day.booth.Booth booth,
            bool startAlreadyBusy = false)
        {
            var ui = booth?.inspectUi;
            if (ui == null || ui.disabled || ui.get_open() || sessionActive ||
                (!startAlreadyBusy && startBusy) || ActionSuspension.IsSuspended ||
                booth?.day == null ||
                GiveBackActionManager.IsAwaitingNextTraveler || WebsocketConnection.Instance == null)
                return false;

            try
            {
                startBusy = true;
                UnregisterAction();
                ui.set_open(true);
                booth.inspectUi_onOpen();
                if (!sessionActive)
                    Begin(booth);
                Plugin.Log.LogInfo(
                    "Inspection mode: opened the native InspectUi directly because button geometry was unavailable.");
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Rulebook direct InspectUi opening failed: {ex}");
                return false;
            }
            finally
            {
                startBusy = false;
            }
        }

        private static IEnumerator PressOpenButton(Game::play.day.booth.Booth booth)
        {
            // Let the action result and native booth update settle before
            // sending the synthetic pointer through the real button handler.
            yield return null;
            bool clicked = false;
            try
            {
                var ui = booth?.inspectUi;
                if (sessionActive || ActionSuspension.IsSuspended ||
                    !CanOpenInspectionUi(booth))
                {
                    Plugin.Log.LogWarning("Inspection mode could not open: native InspectUi is unavailable.");
                }
                else if (!CanOpenNativeButton(booth))
                {
                    // Documents are not required for inspection. If native
                    // button geometry is missing, use the guarded direct path.
                    clicked = TryOpenInspectionDirectly(booth, true);
                    if (!clicked)
                        Plugin.Log.LogWarning("Inspection mode could not open: direct native InspectUi fallback failed.");
                }
                else
                {
                    ClickInspectOpenButton(ui);
                    clicked = true;
                    Plugin.Log.LogInfo("Inspection mode action: clicked the native bottom-right inspect button.");
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Inspection mode button click failed: {ex}");
            }
            finally
            {
                startBusy = false;
            }

            if (clicked && !sessionActive && booth?.inspectUi != null &&
                !booth.inspectUi.get_open())
                NeuroContext.Support("Inspection mode could not be opened.");
            if (automaticComparison && !sessionActive &&
                booth?.inspectUi?.get_open() == true)
            {
                // Some native versions open the UI without invoking the
                // inspectUi_onOpen callback used by the normal tracker.
                Begin(booth);
            }
            else if (automaticComparison && !sessionActive &&
                booth?.inspectUi?.get_open() != true)
            {
                ResetAutomaticRequest();
            }
        }

        private static void ClickInspectOpenButton(Game::play.day.booth.InspectUi ui)
        {
            var input = new Game::app.ent.Input(ui.getOpenButtonHitRect());
            var pointer = input.getMainPointer();
            var click = ui.autoGetOpenButtonCenter();
            if (pointer == null || click == null)
                throw new InvalidOperationException("Inspection pointer or button position is unavailable.");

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
                ui.react(input);

                pointer.preWorldPos = pointer.worldPos;
                pointer.down = false;
                pointer.justDown = false;
                pointer.justUp = true;
                ui.react(input);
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

        private static void UnregisterAction()
        {
            if (registeredAction != null && WebsocketConnection.Instance != null)
                NeuroActionHandler.UnregisterActions(registeredAction);
            registeredAction = null;
            registeredDayId = -1;
            registeredBoothPointer = IntPtr.Zero;
        }

        public static void Suspend()
        {
            UnregisterAction();
        }

        private static IEnumerator BeginAfterOpen(int generation)
        {
            // Let the native inspect UI finish opening before enumerating items.
            yield return null;
            if (!IsCurrent(generation))
                yield break;

            if (rulebook != null)
            {
                try
                {
                    activeUi.carouselInspectLense?.syncInspectablesWithInspectUi();
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning($"Could not sync rulebook inspectables: {ex.Message}");
                }
            }

            sessionItems.AddRange(GetAvailableItems(activeBooth, activeUi));
            if (sessionItems.Count < 2)
            {
                NeuroContext.Support("Inspection mode: at least two inspectable items are required.");
                Finish();
                yield break;
            }

            currentItems.Clear();
            currentItems.AddRange(sessionItems);
            CreateForce("Inspection mode: choose the first item to compare",
                "Choose two pieces of information to compare.", false);
        }

        private static List<InspectionItem> GetAvailableItems(
            Game::play.day.booth.Booth booth,
            Game::play.day.booth.InspectUi ui)
        {
            var items = new List<InspectionItem>();
            var keys = new HashSet<string>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int citationsExcluded = 0;

            void AddInspectable(Il2CppObjectBase value)
            {
                if (value == null)
                    return;
                try
                {
                    var inspectable = value.Cast<Game::play.day.booth.Inspectable>();
                    if (inspectable == null || !inspectable.selectable ||
                        string.IsNullOrWhiteSpace(inspectable.factPath))
                        return;
                    if (IsCitationInspectable(booth, inspectable))
                    {
                        citationsExcluded++;
                        return;
                    }

                    string key = ItemKey(inspectable);
                    if (!keys.Add(key))
                        return;

                    string baseName = FriendlyItemName(inspectable.factPath);
                    string name = baseName;
                    int suffix = 2;
                    while (!names.Add(name))
                        name = $"{baseName} ({suffix++})";

                    items.Add(new InspectionItem(inspectable, key, name));
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning($"Inspection item trace failed: {ex.Message}");
                }
            }

            var inspectables = booth?.getAllVisibleInspectables(null);
            if (inspectables != null)
            {
                for (int i = 0; i < inspectables.length; i++)
                    AddInspectable(inspectables[i]);
            }
            int boothItemCount = items.Count;

            try
            {
                var bookPosition = rulebook?.get_mountPos() ?? rulebook?.deskItem?.worldPos();
                var bookInspectables = rulebook?.getInspectables(bookPosition);
                if (bookInspectables != null)
                {
                    for (int i = 0; i < bookInspectables.length; i++)
                        AddInspectable(bookInspectables[i]);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Could not read rulebook inspectables: {ex.Message}");
            }

            Plugin.Log.LogInfo($"Inspection mode found {items.Count} selectable items (booth={boothItemCount}, book={items.Count - boothItemCount}, citationsExcluded={citationsExcluded}); uiOpen={ui?.get_open()}; bookPage={rulebook?.get_pageId()}.");
            return items;
        }

        private static bool IsCitationInspectable(
            Game::play.day.booth.Booth booth,
            Game::play.day.booth.Inspectable inspectable)
        {
            string factPath = inspectable.factPath ?? string.Empty;
            string root = factPath.Split('/')[0];

            // Citation papers use paths such as Citation or Citation_1.
            // The name fallback also covers saves where provenance was not
            // tracked before inspection mode was opened.
            if (CitationContextPatch.IsCitationId(factPath) ||
                CitationContextPatch.IsCitationId(root))
                return true;

            // Prefer native provenance when the citation ID is not obvious.
            // Only tracked citations are used here; IsCitationItem also has
            // a broad print-reveal fallback intended for arrival filtering.
            var node = booth?.papers?.h;
            for (int i = 0; node != null && i < 40; i++)
            {
                try
                {
                    var paper = ((Il2CppObjectBase)node.item)
                        .Cast<Game::play.day.booth.Paper>();
                    if (CitationContextPatch.IsTrackedCitationItem(paper?.deskItem))
                    {
                        string itemId = paper.deskItem.idWithIndex ?? paper.deskItem.id;
                        string definitionId = paper.def?.id;
                        if (string.Equals(root, itemId, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(root, definitionId, StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                }
                catch (Exception)
                {
                }
                node = node.next;
            }
            return false;
        }

        private static string ItemKey(Game::play.day.booth.Inspectable item)
        {
            var rect = item.rectInBooth;
            return $"{item.factPath}|{rect?.x},{rect?.y},{rect?.w},{rect?.h}";
        }

        private static string FriendlyItemName(string factPath)
        {
            string[] parts = factPath.Split('/');
            string area = parts.Length > 0 ? parts[0] : factPath;
            string field = parts.Length > 1 ? parts[parts.Length - 1] : factPath;

            // The day-6 image note is exposed by the game as BrothelHelp.
            // Use its player-facing note name in inspection choices.
            if (string.Equals(factPath, "BrothelHelp", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(factPath, "BrothelHelp/NoteHelp", StringComparison.OrdinalIgnoreCase))
                return "Note/NoteHelp";

            if (EzicDecoderActionManager.IsEzicDecoderId(area))
                return "Ezic Decoder";

            string investigatorName = InvestigatorActionManager.FriendlyItemName(area);
            if (!string.IsNullOrWhiteSpace(investigatorName))
                return investigatorName;

            string friendlyField;
            switch (field)
            {
                case "ExpirationDate": friendlyField = "expiration date"; break;
                case "UseDate": friendlyField = "valid on"; break;
                case "BirthDate": friendlyField = "date of birth"; break;
                case "IssuingCity": friendlyField = "issuing city"; break;
                case "IdNumber": friendlyField = "ID number"; break;
                default: friendlyField = field; break;
            }

            return $"{area} / {friendlyField}";
        }

        private static void CreateForce(string message, string state, bool second)
        {
            if (!sessionActive || activeUi == null)
                return;
            if (currentWindow != null &&
                currentWindow.CurrentState != ActionWindow.State.Ended)
                return;

            try
            {
                ActionSuspension.Suspend();
                if (windowHost == null)
                {
                    windowHost = new GameObject("InspectionForceHost")
                    {
                        hideFlags = HideFlags.HideAndDontSave
                    };
                }

                currentWindow = ActionWindow.Create(windowHost);
                foreach (InspectionItem item in currentItems)
                    currentWindow.AddAction(new InspectionChoiceAction(item));
                currentWindow.AddAction(new InspectionCancelAction());

                currentWindow.SetForce(() => false, message, state, true,
                    ActionsForce.Priority.High);
                currentWindow.Register();
                currentWindow.Force();
                choiceBusy = false;
                Plugin.Log.LogInfo($"Inspection force sent: {message}; choices={currentItems.Count}; second={second}.");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Could not create inspection force: {ex}");
                EndSession();
            }
        }

        internal static bool CanChoose(InspectionItem item)
        {
            if (!sessionActive || choiceBusy || decisionActive ||
                item?.Inspectable == null || activeUi == null ||
                !item.Inspectable.selectable)
                return false;

            bool available = currentItems.Exists(x => x.Key == item.Key);
            return available && (firstItem == null || firstItem.Key != item.Key);
        }

        internal static bool CanCancel()
        {
            // A successful NeuroSDK action ends its ActionWindow during
            // Validate(), before Execute() runs. Do not require the window to
            // still be active here, or Cancel rejects itself at execution time.
            return sessionActive && !choiceBusy && !decisionActive && activeUi != null;
        }

        internal static void Cancel()
        {
            if (!CanCancel())
                return;

            choiceBusy = true;
            int generation = ++choiceGeneration;
            Plugin.Log.LogInfo($"Inspection cancel requested; nativeOpen={activeUi?.get_open()}.");
            EnsureCoroutineHost();
            MainThreadUtil.Instance.StartCoroutine(CancelAfterChoice(generation));
        }

        private static IEnumerator CancelAfterChoice(int generation)
        {
            // Let ActionWindowResponse finish the successful choice first,
            // then use the same native close and action-restoration path as
            // the discrepancy force's Do nothing option.
            yield return new WaitForSecondsRealtime(0.1f);
            if (IsCurrent(generation))
                Finish();
        }

        internal static void Choose(InspectionItem item)
        {
            if (!CanChoose(item))
                return;

            choiceBusy = true;
            int generation = ++choiceGeneration;
            if (firstItem == null)
            {
                firstItem = item;
                Select(item);
                EnsureCoroutineHost();
                MainThreadUtil.Instance.StartCoroutine(AfterFirst(generation));
            }
            else
            {
                secondItem = item;
                Select(item);
                EnsureCoroutineHost();
                MainThreadUtil.Instance.StartCoroutine(AfterSecond(generation));
            }
        }

        private static void Select(InspectionItem item)
        {
            activeUi.selectInspectable(item.Inspectable);
            Plugin.Log.LogInfo($"Inspection selected: {item.Name}; path={item.Inspectable.factPath}; selected={activeUi.selectedInspectables?.length}.");
        }

        private static IEnumerator AfterFirst(int generation)
        {
            yield return new WaitForSecondsRealtime(0.5f);
            if (!IsCurrent(generation) || firstItem == null)
                yield break;

            currentItems.Clear();
            foreach (InspectionItem item in sessionItems)
            {
                if (item.Key != firstItem.Key)
                    currentItems.Add(item);
            }

            if (currentItems.Count == 0)
            {
                NeuroContext.Support("Inspection result: no second item is available.");
                Finish();
                yield break;
            }

            CreateForce("Inspection mode: choose the second item to compare",
                $"First item: {firstItem.Name}\nChoose the second item to compare.", true);
        }

        private static IEnumerator AfterSecond(int generation)
        {
            yield return new WaitForSecondsRealtime(0.5f);
            if (!IsCurrent(generation))
                yield break;

            // Native selection is synchronous in normal play, but allow a
            // frame or two for the selected array/overlay to catch up.
            for (int attempt = 0; attempt < 5 &&
                (activeUi.selectedInspectables == null ||
                 activeUi.selectedInspectables.length < 2); attempt++)
                yield return null;

            // The successful second choice ends its action window before the
            // decision force is created. Wait for that response if necessary.
            for (int attempt = 0; attempt < 10 && currentWindow != null &&
                currentWindow.CurrentState != ActionWindow.State.Ended; attempt++)
                yield return null;
            if (!IsCurrent(generation))
                yield break;

            var comparison = GetComparisonResult();
            comparisonText = comparison.Text;
            NeuroContext.Support("Inspection result: " + comparison.Text);

            if (comparison.Discrepancy)
            {
                // Discrepancy detection now interrogates automatically instead
                // of asking the player to choose Interrogate or Do nothing.
                // Legacy forced-message path retained for possible future use:
                // CreateDecisionForce(comparison.Text);
                AutoInterrogateAfterDiscrepancy();
                yield break;
            }

            // Keep the native comparison visible briefly so the result can be
            // read before inspection mode closes.
            yield return new WaitForSecondsRealtime(1.0f);
            if (!IsCurrent(generation))
                yield break;
            Finish();
        }

        private static InspectionComparison GetComparisonResult()
        {
            try
            {
                activeUi.revalidateSelectedInspectables();
                activeUi.updateOverlay();

                var relationship = activeUi.getSelectedInspectableFactRelationship();
                bool disagrees = relationship == Game::data.FactRelationship.DISAGREE;
                bool interrogateVisible = activeUi.get_isInterrogateButtonVisible();
                // Discrepancy text can contain instructions or other overlay
                // text even when the comparison agrees. Only the native
                // relationship or the native interrogation button confirms a
                // discrepancy for the decision force.
                bool discrepancyDetected = disagrees || interrogateVisible;
                string discrepancy = activeUi.diagram?.get_discrepancyText();
                if (!string.IsNullOrWhiteSpace(discrepancy))
                    return new InspectionComparison(discrepancy, discrepancyDetected);

                string discrepancyField = activeUi.diagram?.discrepancyTextField?.text;
                if (!string.IsNullOrWhiteSpace(discrepancyField))
                    return new InspectionComparison(discrepancyField, discrepancyDetected);

                string expirationResult = GetExpirationResult();
                if (discrepancyDetected)
                {
                    if (expirationResult != null &&
                        expirationResult.IndexOf("has expired",
                            StringComparison.OrdinalIgnoreCase) >= 0)
                        return new InspectionComparison(expirationResult, true);
                    return new InspectionComparison(
                        "The selected information does not match.", true);
                }

                if (expirationResult != null)
                {
                    // The expiration fallback can explain the result, but it
                    // must not create an interrogation force by itself.
                    return new InspectionComparison(expirationResult, false);
                }

                if (relationship == null ||
                    relationship == Game::data.FactRelationship.NONE)
                    return new InspectionComparison(
                        "No comparison result is available.", false);
                return new InspectionComparison(
                    "The selected information matches.", false);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Inspection result failed: {ex.Message}");
                return new InspectionComparison(
                    "The comparison result could not be determined.", false);
            }
        }

        // Legacy forced discrepancy decision system. Automatic interrogation
        // now bypasses this method; keep it and InspectionDecisionAction intact
        // so the old forced-message system can be restored later if needed.
        private static void CreateDecisionForce(string result)
        {
            if (!sessionActive || activeUi == null || decisionActive)
                return;

            string firstName = automaticComparison
                ? FriendlyItemName(automaticFirstPath)
                : firstItem?.Name;
            string secondName = automaticComparison
                ? FriendlyItemName(automaticSecondPath)
                : secondItem?.Name;
            if (string.IsNullOrWhiteSpace(firstName) ||
                string.IsNullOrWhiteSpace(secondName))
                return;

            if (currentWindow != null &&
                currentWindow.CurrentState != ActionWindow.State.Ended)
            {
                EnsureCoroutineHost();
                MainThreadUtil.Instance.StartCoroutine(
                    RetryDecisionForce(choiceGeneration, result));
                return;
            }

            try
            {
                ActionSuspension.Suspend();
                if (windowHost == null)
                {
                    windowHost = new GameObject("InspectionForceHost")
                    {
                        hideFlags = HideFlags.HideAndDontSave
                    };
                }

                decisionActive = true;
                decisionBusy = false;
                choiceBusy = true;
                currentWindow = ActionWindow.Create(windowHost);
                currentWindow.AddAction(new InspectionDecisionAction("Interrogate"));
                currentWindow.AddAction(new InspectionDecisionAction("Do nothing"));
                string message = $"Discrepancy detected when you compared {firstName} and {secondName}. What will you do?";
                currentWindow.SetForce(() => false, message, result, true,
                    ActionsForce.Priority.High);
                currentWindow.Register();
                currentWindow.Force();
                Plugin.Log.LogInfo($"Inspection discrepancy force sent: {message}");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Could not create inspection decision force: {ex}");
                Finish();
            }
        }

        private static IEnumerator RetryDecisionForce(int generation, string result)
        {
            yield return new WaitForSecondsRealtime(0.1f);
            if (IsCurrent(generation))
                CreateDecisionForce(result);
        }

        internal static bool CanDecide(string decision)
        {
            if (!sessionActive || !decisionActive || decisionBusy || activeUi == null)
                return false;

            // The native Interrogate button can appear a frame or two after
            // the forced choice is sent. Accept the decision now and let
            // InterrogateAfterChoice wait for that button instead of rejecting
            // a valid player choice because Neuro replied too quickly.
            return decision == "Do nothing" || decision == "Interrogate";
        }

        private static int BeginChoiceProcessing(bool finalizeForcedChoice = true)
        {
            decisionBusy = true;
            choiceBusy = true;

            if (finalizeForcedChoice)
            {
                // ActionWindowResponse ends the decision window before Execute.
                // End it defensively for direct callers too, then make the accepted
                // choice final by suspending and unregistering the complete action
                // set before starting either completion routine.
                EndCurrentWindow();
                ActionSuspension.FinalizeForcedChoice();
            }
            return ++choiceGeneration;
        }

        private static void AutoInterrogateAfterDiscrepancy()
        {
            if (!sessionActive || activeUi == null || decisionActive || decisionBusy)
                return;

            // Do not create an ActionWindow, send a forced Neuro message, or
            // suspend/unregister the normal action set for this automatic path.
            // Reuse the native-button wait and native UI cleanup used by the
            // legacy Interrogate action; existing comparison suspension is unchanged.
            int generation = BeginChoiceProcessing(false);
            EnsureCoroutineHost();
            MainThreadUtil.Instance.StartCoroutine(InterrogateAfterChoice(generation));
            Plugin.Log.LogInfo(
                "Discrepancy detected; automatically chose Interrogate without a forced decision message.");
        }

        internal static void Decide(string decision)
        {
            if (!CanDecide(decision))
                return;

            int generation = BeginChoiceProcessing();
            EnsureCoroutineHost();
            if (decision == "Do nothing")
                MainThreadUtil.Instance.StartCoroutine(DoNothingAfterChoice(generation));
            else
                MainThreadUtil.Instance.StartCoroutine(InterrogateAfterChoice(generation));
        }

        private static IEnumerator DoNothingAfterChoice(int generation)
        {
            // Let ActionWindowResponse finish the successful choice first.
            yield return new WaitForSecondsRealtime(0.1f);
            if (IsCurrent(generation))
                Finish();
        }

        private static IEnumerator InterrogateAfterChoice(int generation)
        {
            yield return new WaitForSecondsRealtime(0.5f);

            Game::play.day.booth.InterrogateButton button = null;
            bool interrogateReady = false;

            // The forced action can be answered before the native overlay has
            // rendered its Interrogate button. Keep the accepted decision busy
            // while waiting for the button instead of rejecting the choice or
            // immediately opening another force.
            for (int attempt = 0; attempt < 30; attempt++)
            {
                if (!IsCurrent(generation))
                    yield break;

                try
                {
                    var ui = activeUi;
                    button = ui?.interrogateButton;
                    if (button != null &&
                        ui.get_isInterrogateButtonVisible() &&
                        button.enabled)
                    {
                        interrogateReady = true;
                        break;
                    }
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning($"Inspection interrogation button is not ready: {ex.Message}");
                }

                yield return new WaitForSecondsRealtime(0.1f);
            }

            if (!IsCurrent(generation))
                yield break;

            if (!interrogateReady)
            {
                Plugin.Log.LogWarning(
                    "Inspection interrogation button did not become available after the accepted choice; ending the inspection without offering another choice.");
                decisionActive = false;
                if (IsCurrent(generation))
                    Finish();
                yield break;
            }

            try
            {
                // Drive the actual native INTERROGATE button so its click
                // side effects and traveller-explanation callback both run.
                ClickInterrogateButton(button);
                Plugin.Log.LogInfo("Inspection interrogation invoked through the native INTERROGATE button.");

                if (!IsCurrent(generation))
                    yield break;

                // The native interrogation/inspection UI owns completion.
                // Keep the session and book alive until that UI closes; the
                // set_open(false) tracker then ends the session and docks the
                // rulebook. Do not force either one closed from the mod.
                decisionActive = false;
                // Keep decisionBusy set while native interrogation is processing.
                // EndSession clears it when the native UI closes; until then a
                // second forced choice and pokes remain blocked.
                choiceBusy = true;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Inspection interrogation failed after the accepted choice: {ex}");
                decisionActive = false;
                if (IsCurrent(generation))
                    Finish();
            }
        }

        private static void ClickInterrogateButton(
            Game::play.day.booth.InterrogateButton button)
        {
            var rect = button.worldRect();
            if (rect == null)
                throw new InvalidOperationException("INTERROGATE button rectangle is unavailable.");
            var click = new Game::app.vis.PointData(
                rect.x + rect.w / 2, rect.y + rect.h / 2);
            var input = new Game::app.ent.Input(rect);
            var pointer = input.getMainPointer();
            if (pointer == null)
                throw new InvalidOperationException("INTERROGATE button pointer is unavailable.");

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
                button.react(input);

                pointer.preWorldPos = pointer.worldPos;
                pointer.down = false;
                pointer.justDown = false;
                pointer.justUp = true;
                button.react(input);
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

        private static IEnumerator AutomaticComparisonRoutine(int generation)
        {
            yield return new WaitForSecondsRealtime(0.25f);
            if (!IsCurrent(generation))
                yield break;

            var env = InspectionNativeBridge.CreateEnv();
            if (env == null)
            {
                FailAutomaticComparison("the native inspection planner is unavailable.");
                yield break;
            }

            InspectionNativeBridge.Active = true;
            // Game.update creates AutoInput from the real input rectangle on
            // its next frame and then supplies the planner's input instead.
            yield return null;
            if (!IsCurrent(generation))
                yield break;
            if (InspectionNativeBridge.Input == null)
            {
                FailAutomaticComparison("the native inspection input could not be initialized.");
                yield break;
            }

            var nativeBooth = env.get_booth();
            if (nativeBooth != null)
            {
                activeBooth = nativeBooth;
                activeUi = nativeBooth.inspectUi;
            }

            // The reference Desk.Comparisons routine sorts every pair
            // ordinal before constructing CorrelationPair. Native inspection
            // planning is order-sensitive: reversing Passport/... and
            // IdCard/... makes it shuttle the passport instead of selecting
            // the requested fields. Keep the requested order for messages,
            // but give the native planner its canonical order.
            string plannerFirstPath = automaticFirstPath;
            string plannerSecondPath = automaticSecondPath;
            if (string.CompareOrdinal(plannerFirstPath, plannerSecondPath) > 0)
                (plannerFirstPath, plannerSecondPath) = (plannerSecondPath, plannerFirstPath);
            var pair = new Game::data.CorrelationPair(plannerFirstPath, plannerSecondPath);
            Plugin.Log.LogInfo($"Match discrepancy pair: left={pair.left}; right={pair.right}; " +
                $"requestedLeft={automaticFirstPath}; requestedRight={automaticSecondPath}; " +
                $"firstVisible={HasVisibleInspectable(activeBooth, automaticFirstPath)}; " +
                $"secondVisible={HasVisibleInspectable(activeBooth, automaticSecondPath)}.");
            // The game's high-level inspection planner owns opening the UI,
            // exposing papers, turning pages, and selecting both fields. Do
            // not mix it with getNextInspectableClick: doing so can make the
            // planner alternate the same document between the desk and the
            // working zone. On a crowded desk, tidy it first just as the
            // native auto-player does.
            bool cleanupDone = activeUi?.get_open() == true;
            bool tidying = env.get_hasCarousel() && !cleanupDone;
            string[] requestedPapers =
            {
                automaticFirstPath.Split('/')[0],
                automaticSecondPath.Split('/')[0]
            };
            string[] onDesk = Array.Empty<string>();
            int pushedAway = 0;
            var movementDragCounts = new Dictionary<string, int>();
            Game::test.auto.DeskItemDrag drag = null;
            for (int step = 0; step < 240; step++)
            {
                if (!IsCurrent(generation))
                    yield break;
                nativeBooth = env.get_booth();
                if (nativeBooth != null)
                {
                    activeBooth = nativeBooth;
                    activeUi = nativeBooth.inspectUi;
                }

                // The reference PaperReader/Inspector loops wait for native
                // booth animations as well as AutoInput. Finishing the input
                // drag alone can leave the desk in a stale state, causing the
                // next planner call to reverse the previous drag.
                int idleFrames = 0;
                while (IsCurrent(generation) && idleFrames++ < 360)
                {
                    bool inputRunning = InspectionNativeBridge.Input != null &&
                        InspectionNativeBridge.Input.get_running();
                    bool boothWaiting = env.hasBooth() &&
                        env.isBoothWaitingOnSomething();
                    if (!inputRunning && !boothWaiting)
                        break;
                    yield return null;
                }
                if (!IsCurrent(generation))
                    yield break;
                if ((InspectionNativeBridge.Input != null &&
                     InspectionNativeBridge.Input.get_running()) ||
                    (env.hasBooth() && env.isBoothWaitingOnSomething()))
                {
                    FailAutomaticComparison("native inspection drag did not become idle.");
                    yield break;
                }

                bool firstVisible = HasVisibleInspectable(activeBooth, automaticFirstPath);
                bool secondVisible = HasVisibleInspectable(activeBooth, automaticSecondPath);
                string planner;
                if (tidying)
                {
                    drag = env.carouselHasFloatingDeskItems()
                        ? env.carouselGetNextDeskItemUnfloatClick()
                        : env.getNextDeskItemCleanupDrag();
                    planner = "cleanup";
                    if (drag == null)
                    {
                        tidying = false;
                        cleanupDone = true;
                        continue;
                    }
                }
                else
                {
                    // If making room for one requested paper repeatedly pushes
                    // the other one away, stop instead of dragging forever.
                    // The cleanup phase above handles the crowded-desk case;
                    // this is a final guard for an already-open or unusual UI.
                    var papers = new List<string>();
                    foreach (string id in requestedPapers)
                    {
                        var item = env.findDeskItemWithId(id);
                        if (item?.get_isOnDesk() == true && !papers.Contains(id))
                            papers.Add(id);
                    }
                    foreach (string id in onDesk)
                    {
                        if (!papers.Contains(id))
                            pushedAway++;
                    }
                    onDesk = papers.ToArray();
                    if (!cleanupDone && pushedAway >= 2)
                    {
                        FailAutomaticComparison(
                            "the requested papers kept being pushed off the desk; inspection was stopped safely.");
                        yield break;
                    }

                    drag = env.getNextInspectDrag(pair);
                    planner = "document";
                    if (drag == null)
                        break;
                }

                // A repeated movement with identical endpoints is another
                // no-progress signal. Clicks are excluded because a native
                // next-page button can legitimately be used more than once.
                if (drag.get_hasMovement())
                {
                    string signature = $"{drag.p0?.x},{drag.p0?.y}->{drag.p1?.x},{drag.p1?.y}";
                    movementDragCounts.TryGetValue(signature, out int count);
                    count++;
                    movementDragCounts[signature] = count;
                    if (count >= 4)
                    {
                        FailAutomaticComparison(
                            "the native inspection planner repeated the same document drag; inspection was stopped safely.");
                        yield break;
                    }
                }

                Plugin.Log.LogInfo(
                    $"Match discrepancy native step {step} ({planner}): p0={drag.p0?.x},{drag.p0?.y}; " +
                    $"p1={drag.p1?.x},{drag.p1?.y}; movement={drag.get_hasMovement()}; " +
                    $"firstVisible={firstVisible}; secondVisible={secondVisible}; uiOpen={activeUi?.get_open()}.");
                while (IsCurrent(generation) && InspectionNativeBridge.IsModActionBusy)
                    yield return null;
                if (!IsCurrent(generation))
                    yield break;
                InspectionNativeBridge.Input.run(drag.toInputAction(0, null));
                yield return null;

                int frames = 0;
                while (InspectionNativeBridge.Input != null &&
                    InspectionNativeBridge.Input.get_running() && frames++ < 360)
                {
                    if (!IsCurrent(generation))
                        yield break;
                    yield return null;
                }
                if (!IsCurrent(generation))
                    yield break;
                if (InspectionNativeBridge.Input == null || InspectionNativeBridge.Input.get_running())
                {
                    FailAutomaticComparison("a native inspection drag timed out.");
                    yield break;
                }
                yield return null;
            }

            if (!IsCurrent(generation))
                yield break;
            if (drag != null)
            {
                FailAutomaticComparison("the native planner could not select both requested fields.");
                yield break;
            }

            nativeBooth = env.get_booth();
            if (nativeBooth != null)
            {
                activeBooth = nativeBooth;
                activeUi = nativeBooth.inspectUi;
            }
            for (int attempt = 0; attempt < 30 &&
                (activeUi == null || activeUi.selectedInspectables == null ||
                 activeUi.selectedInspectables.length < 2);
                attempt++)
                yield return null;
            if (!IsCurrent(generation))
                yield break;
            if (activeUi == null ||
                !SelectedRequestedPaths(activeUi, automaticFirstPath, automaticSecondPath))
            {
                FailAutomaticComparison("both requested fields were not highlighted.");
                yield break;
            }

            var comparison = GetComparisonResult();
            comparisonText = comparison.Text;
            NeuroContext.Support($"Inspection result: [{automaticFirstPath}] vs " +
                $"[{automaticSecondPath}]: {comparison.Text}");
            Plugin.Log.LogInfo(
                $"Match discrepancy completed: {automaticFirstPath} vs {automaticSecondPath}; " +
                $"discrepancy={comparison.Discrepancy}; result={comparison.Text}");

            if (comparison.Discrepancy)
            {
                // Automatic checks now use the same automatic interrogation as
                // manual inspection rather than opening a decision force.
                // Legacy forced-message path retained for possible future use:
                // CreateDecisionForce(comparison.Text);
                AutoInterrogateAfterDiscrepancy();
                yield break;
            }

            yield return new WaitForSecondsRealtime(1.0f);
            if (IsCurrent(generation))
                Finish();
        }

        private static bool HasVisibleInspectable(
            Game::play.day.booth.Booth booth, string path)
        {
            try
            {
                var inspectables = booth?.getAllVisibleInspectables(null);
                if (inspectables == null)
                    return false;
                for (int i = 0; i < inspectables.length; i++)
                {
                    var item = ((Il2CppObjectBase)inspectables[i])
                        .Cast<Game::play.day.booth.Inspectable>();
                    if (item?.selectable == true &&
                        string.Equals(item.factPath, path, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            catch (Exception)
            {
            }
            return false;
        }

        private static void ClearSelectedInspectables()
        {
            try
            {
                var ui = activeUi;
                var selected = ui?.selectedInspectables;
                if (ui == null || selected == null)
                    return;
                var items = new List<Game::play.day.booth.Inspectable>();
                for (int i = 0; i < selected.length; i++)
                {
                    var item = ((Il2CppObjectBase)selected[i])
                        .Cast<Game::play.day.booth.Inspectable>();
                    if (item != null)
                        items.Add(item);
                }
                // selectInspectable toggles the native array, so iterate a
                // snapshot rather than the array being modified.
                foreach (var item in items)
                {
                    if (item.selectable)
                        ui.selectInspectable(item);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Could not clear previous inspection selections: {ex.Message}");
            }
        }

        private static bool SelectedRequestedPaths(
            Game::play.day.booth.InspectUi ui, string firstPath, string secondPath)
        {
            try
            {
                if (ui == null || ui.selectedInspectables == null ||
                    ui.selectedInspectables.length < 2)
                    return false;

                var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var paths = ui.getSelectedInspectableFactPaths();
                if (paths == null)
                    return false;
                for (int i = 0; i < paths.length; i++)
                {
                    string path = paths[i]?.ToString();
                    if (!string.IsNullOrWhiteSpace(path))
                        selected.Add(path);
                }
                return selected.Contains(firstPath) && selected.Contains(secondPath);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Could not verify automatic inspection selections: {ex.Message}");
                return false;
            }
        }

        private static void FailAutomaticComparison(string reason)
        {
            Plugin.Log.LogWarning($"Match discrepancy failed: {reason}");
            NeuroContext.Support($"Match discrepancy could not be completed: {reason}");
            if (sessionActive)
                Finish();
            else
                ResetAutomaticRequest();
        }

        private static string GetExpirationResult()
        {
            var paths = activeUi.getSelectedInspectableFactPaths();
            if (paths == null)
                return null;

            string expirationPath = null;
            string clockPath = null;
            for (int i = 0; i < paths.length; i++)
            {
                string path = paths[i]?.ToString();
                if (path == null)
                    continue;
                if (path.IndexOf("ExpirationDate", StringComparison.OrdinalIgnoreCase) >= 0)
                    expirationPath = path;
                if (path.IndexOf("Clock", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    path.IndexOf("NowDate", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    path.IndexOf("Time", StringComparison.OrdinalIgnoreCase) >= 0)
                    clockPath = path;
            }

            if (expirationPath == null || clockPath == null)
                return null;

            var facts = activeBooth.engine?.env?.facts ?? activeBooth.get_boothEnv()?.facts;
            double expirationDate = facts?.getValue(expirationPath)?.date ?? double.NaN;
            double nowDate = activeBooth.get_boothEnv()?.get_nowDate() ?? double.NaN;
            if (double.IsNaN(expirationDate) || double.IsNaN(nowDate) ||
                expirationDate <= 0 || nowDate <= 0)
                return null;

            return expirationDate < nowDate
                ? "The passport expiration date has expired."
                : "The passport expiration date has not expired.";
        }

        private static bool IsCurrent(int generation)
        {
            return sessionActive && generation == choiceGeneration;
        }

        private static void ResetAutomaticRequest()
        {
            automaticRoutineRunning = false;
            automaticComparison = false;
            automaticFirstPath = null;
            automaticSecondPath = null;
            InspectionNativeBridge.Reset();
        }

        private static void Finish()
        {
            var ui = activeUi;
            bool wasOpen = ui?.get_open() == true;
            EndSession();
            if (ui != null)
            {
                // Use the native close property, just as Do nothing does;
                // interrogation instead lets its own button close the UI.
                ui.set_open(false);
                Plugin.Log.LogInfo($"Inspection close invoked; wasOpen={wasOpen}; nowOpen={ui.get_open()}.");
            }
        }

        private static void EndSession()
        {
            if (!sessionActive && currentWindow == null)
            {
                ResetAutomaticRequest();
                ActionSuspension.EndForcedChoice();
                return;
            }

            automaticRoutineRunning = false;
            ResetAutomaticRequest();
            var rulebookToClose = rulebook;
            sessionActive = false;
            choiceBusy = false;
            choiceGeneration++;
            firstItem = null;
            secondItem = null;
            comparisonText = null;
            decisionActive = false;
            decisionBusy = false;
            sessionItems.Clear();
            currentItems.Clear();
            EndCurrentWindow();
            activeBooth = null;
            activeUi = null;
            rulebook = null;
            CloseRulebookAfterInspection(rulebookToClose);
            ActionSuspension.Resume();
            ActionSuspension.EndForcedChoice();
            Plugin.Log.LogInfo("Inspection mode session ended.");
        }

        private static void CloseRulebookAfterInspection(
            Game::play.day.booth.Paper rules)
        {
            if (rules?.deskItem == null)
                return;

            try
            {
                if (rules.deskItem.get_hasDockPoint() == true)
                {
                    rules.deskItem.returnToDock();
                    Plugin.Log.LogInfo("Inspection mode finished: returned the rulebook to its dock.");
                }
                else
                {
                    Plugin.Log.LogWarning("Inspection mode finished: the rulebook has no native dock point.");
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Could not close the rulebook after inspection: {ex.Message}");
            }
        }

        private static void EndCurrentWindow()
        {
            if (currentWindow != null &&
                currentWindow.CurrentState != ActionWindow.State.Ended)
                currentWindow.End();
            currentWindow = null;
        }

        private static void EnsureCoroutineHost()
        {
            if (MainThreadUtil.Instance == null)
                MainThreadUtil.Setup();
        }
    }
}
