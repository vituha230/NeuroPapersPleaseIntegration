extern alias Game;

using System;
using System.Collections;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes;
using NeuroSdk.Actions;
using NeuroSdk.Json;
using NeuroSdk.Websocket;
using UnityEngine;

namespace PapersPleaseIntegration.Patches
{
    internal sealed class RulebookAction : NeuroAction
    {
        private readonly Game::play.day.booth.Booth booth;
        private readonly Game::play.day.booth.Paper rulebook;

        public RulebookAction(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper rulebook)
        {
            this.booth = booth;
            this.rulebook = rulebook;
        }

        public override string Name => ActionNames.Normalize("Check rulebook");
        protected override string Description => "Drag the rulebook to the inspection area";
        protected override JsonSchema Schema => null;

        protected override ExecutionResult Validate(ActionJData actionData)
        {
            return ExecutionResult.Success("Processing...");
        }

        protected override void Execute()
        {
            RulebookActionManager.Start(booth, rulebook);
        }
    }

    internal static class RulebookActionManager
    {
        private static RulebookAction registeredAction;
        // Temporary: hide the player action without removing its implementation.
        private static bool hideCheckRulebookAction = true;
        private static int registeredDayId = -1;
        private static IntPtr registeredPaperPointer;
        private static bool busy;

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "update")]
        [HarmonyPostfix]
        private static void TrackRulebook(Game::play.day.booth.Booth __instance)
        {
            Track(__instance);
        }

        private static void Track(Game::play.day.booth.Booth booth)
        {
            if (hideCheckRulebookAction)
            {
                Unregister();
                return;
            }

            if (ActionSuspension.IsSuspended)
                return;

            // Rules exists during loading and the intro. Do not expose the
            // action until the intro has cleared, this day's bulletin has
            // appeared, and Start day has been registered. Once the day has
            // started, keep the action available for the rest of the day.
            if (booth?.day == null || booth.papers?.length <= 0 ||
                booth.introRevealTextEnt?.visible != false ||
                !StartDayActionManager.CanRegisterDayActions(booth.day.id) ||
                FindPaper(booth, "Bulletin") == null)
            {
                Unregister();
                return;
            }

            var rulebook = FindPaper(booth, "Rules");
            if (rulebook?.deskItem == null)
            {
                Unregister();
                return;
            }

            if (registeredAction != null && registeredDayId == booth.day.id &&
                registeredPaperPointer == rulebook.Pointer)
                return;

            Unregister();
            if (WebsocketConnection.Instance == null)
                return;

            registeredAction = new RulebookAction(booth, rulebook);
            NeuroActionHandler.RegisterActions(registeredAction);
            registeredDayId = booth.day.id;
            registeredPaperPointer = rulebook.Pointer;
            Plugin.Log.LogInfo($"Registered player action '{registeredAction.Name}'.");
        }

        public static void Start(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper rulebook)
        {
            if (ActionSuspension.IsSuspended || busy || booth?.day == null ||
                !StartDayActionManager.CanRegisterDayActions(booth.day.id) ||
                rulebook?.deskItem == null)
                return;

            busy = true;
            if (MainThreadUtil.Instance == null)
                MainThreadUtil.Setup();
            MainThreadUtil.Instance.StartCoroutine(Run(booth, rulebook));
        }

        private static IEnumerator Run(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper rulebook)
        {
            var routine = DragRulebook(booth, rulebook);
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
                    Plugin.Log.LogWarning($"check rulebook failed: {ex}");
                    break;
                }
                if (!moved)
                    break;
                yield return current;
            }
            busy = false;
        }

        private static IEnumerator DragRulebook(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper rulebook)
        {
            var item = rulebook.deskItem;
            // Use the passport's target calculation so the book lands in exactly
            // the same inspection location as the existing Inspect passport action.
            var targetPaper = FindPaper(booth, "Passport") ?? rulebook;
            var target = DocumentActionManager.FindInspectionTarget(booth, targetPaper);
            if (item == null || target == null)
            {
                Plugin.Log.LogWarning("check rulebook: rulebook desk item or inspection target is unavailable.");
                yield break;
            }

            var start = item.autoUnclippedCenter();
            Plugin.Log.LogInfo($"check rulebook: dragging Rules from {start?.x},{start?.y} to {target.x},{target.y}; targetPaper={targetPaper.def?.id}.");
            var dragRoutine = DocumentActionManager.DragWithNativeReact(item, start, target);
            while (dragRoutine.MoveNext())
                yield return dragRoutine.Current;

            if (!DocumentActionManager.nativeDragSucceeded)
            {
                Plugin.Log.LogWarning("check rulebook: native drag did not complete.");
                yield break;
            }

            yield return new WaitForSecondsRealtime(0.25f);
            Plugin.Log.LogInfo($"check rulebook: drag finished; placement={item.placement}; world={item.worldPos()?.x},{item.worldPos()?.y}; dragging={item.dragging}.");
            RulebookForceManager.OnBookDrawn(booth, rulebook);
        }

        private static Game::play.day.booth.Paper FindPaper(
            Game::play.day.booth.Booth booth, string id)
        {
            var node = booth.papers?.h;
            for (int i = 0; node != null && i < 40; i++)
            {
                try
                {
                    var paper = ((Il2CppObjectBase)node.item).Cast<Game::play.day.booth.Paper>();
                    if (string.Equals(paper.def?.id, id, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(paper.deskItem?.id, id, StringComparison.OrdinalIgnoreCase))
                        return paper;
                }
                catch (Exception)
                {
                }
                node = node.next;
            }
            return null;
        }

        public static void Suspend()
        {
            Unregister();
        }

        private static void Unregister()
        {
            if (registeredAction != null && WebsocketConnection.Instance != null)
                NeuroActionHandler.UnregisterActions(registeredAction);
            registeredAction = null;
            registeredDayId = -1;
            registeredPaperPointer = IntPtr.Zero;
        }
    }
}
