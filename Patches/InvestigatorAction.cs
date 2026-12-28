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
    internal enum InvestigatorItemKind
    {
        Badge,
        Note,
        EzicKey,
        EzicGrid
    }

    internal sealed class InvestigatorAction : NeuroAction
    {
        private readonly Game::play.day.booth.Booth booth;
        private readonly Game::play.day.booth.Paper paper;
        private readonly InvestigatorItemKind kind;

        public InvestigatorAction(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper, InvestigatorItemKind kind)
        {
            this.booth = booth;
            this.paper = paper;
            this.kind = kind;
        }

        internal IntPtr PaperPointer => paper.Pointer;
        internal InvestigatorItemKind Kind => kind;

        public override string Name => ActionNames.Normalize(kind switch
        {
            InvestigatorItemKind.Badge => "Give back Badge",
            InvestigatorItemKind.Note => "Give back Note with Ezic Symbol",
            InvestigatorItemKind.EzicKey => "Give Ezic Key to the Investigator",
            InvestigatorItemKind.EzicGrid => "Give Ezic Grid to the investigator",
            _ => "Give item to the Investigator"
        });

        protected override string Description =>
            $"Return the {InvestigatorActionManager.FriendlyName(kind)} to the Investigator.";

        protected override JsonSchema Schema => null;

        protected override ExecutionResult Validate(ActionJData actionData)
        {
            return InvestigatorActionManager.CanGiveBack(booth, paper, kind)
                ? ExecutionResult.Success("Processing...")
                : ExecutionResult.Failure("The requested item is not currently available for the Investigator.");
        }

        protected override void Execute()
        {
            InvestigatorActionManager.StartGiveBack(booth, paper, kind);
        }
    }

    internal static class InvestigatorActionManager
    {
        private static readonly List<InvestigatorAction> registeredActions = new();
        private static int observedDayId = -1;
        private static IntPtr observedTravelerPointer;
        private static bool busy;
        private static int busyDayId = -1;
        private static IntPtr busyPaperPointer;
        private static InvestigatorItemKind busyKind;
        private static bool departurePending;
        private static int departureDayId = -1;
        private static IntPtr departureTravelerPointer;

        internal static bool IsPoliceBadgeId(string id)
        {
            return !string.IsNullOrWhiteSpace(id) &&
                id.StartsWith("PoliceBadge", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsPoliceEzicId(string id)
        {
            return !string.IsNullOrWhiteSpace(id) &&
                id.StartsWith("PoliceEzic", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsPoliceItem(Game::play.day.booth.Paper paper)
        {
            return paper != null &&
                (IsPoliceBadgeId(paper.def?.id) || IsPoliceBadgeId(paper.idWithIndex) ||
                 IsPoliceEzicId(paper.def?.id) || IsPoliceEzicId(paper.idWithIndex));
        }

        internal static string FriendlyItemName(string id)
        {
            if (IsPoliceBadgeId(id))
                return "Investigator Badge";
            if (IsPoliceEzicId(id))
                return "Note with Ezic Symbol";
            return null;
        }

        internal static string FriendlyName(InvestigatorItemKind kind)
        {
            switch (kind)
            {
                case InvestigatorItemKind.Badge:
                    return "Investigator Badge";
                case InvestigatorItemKind.Note:
                    return "Note with Ezic Symbol";
                case InvestigatorItemKind.EzicKey:
                    return "Ezic Key";
                case InvestigatorItemKind.EzicGrid:
                    return "Ezic Grid";
                default:
                    return "item";
            }
        }

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "update")]
        [HarmonyPostfix]
        private static void TrackInvestigatorActions(Game::play.day.booth.Booth __instance)
        {
            Track(__instance);
        }

        private static void Track(Game::play.day.booth.Booth booth)
        {
            if (booth?.day == null)
            {
                ClearDeparture();
                Reset();
                return;
            }

            int dayId = booth.day.id;
            IntPtr travelerPointer = GetTravelerPointer(booth);
            if (departurePending && departureDayId != dayId)
                ClearDeparture();
            if (departurePending)
            {
                // The key and grid are desk items, not traveller-owned papers.
                // Keep their actions unregistered until a different native
                // traveller arrives, even if the exit animation lasts several
                // frames or the traveller entity temporarily becomes null.
                bool newTraveler = travelerPointer != IntPtr.Zero &&
                    (departureTravelerPointer == IntPtr.Zero ||
                     travelerPointer != departureTravelerPointer);
                if (newTraveler)
                    ClearDeparture();
                else
                {
                    UnregisterAll();
                    return;
                }
            }

            bool dayChanged = observedDayId != dayId;
            bool travelerChanged = travelerPointer != IntPtr.Zero &&
                observedTravelerPointer != travelerPointer;
            if (dayChanged || travelerChanged)
            {
                UnregisterAll();
                observedDayId = dayId;
                observedTravelerPointer = travelerPointer;
            }

            if (ActionSuspension.IsSuspended || departurePending ||
                GiveBackActionManager.IsAwaitingNextTraveler ||
                !StartDayActionManager.CanRegisterDayActions(dayId) ||
                booth.travelerEnt == null || !SpeechContextPatch.IsInvestigatorArrival(booth))
            {
                UnregisterAll();
                return;
            }

            // Do not unregister and recreate the other actions while one
            // item is being returned. The confirmed item is retired below.
            if (busy)
                return;

            if (WebsocketConnection.Instance == null)
                return;

            var papers = FindPapers(booth);
            EnsureAction(booth, papers, InvestigatorItemKind.Badge);
            EnsureAction(booth, papers, InvestigatorItemKind.Note);
            EnsureAction(booth, papers, InvestigatorItemKind.EzicKey);
            EnsureAction(booth, papers, InvestigatorItemKind.EzicGrid);
            RemoveMissingActions(papers);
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

        private static IntPtr GetTravelerPointer(Game::play.day.booth.Booth booth)
        {
            IntPtr pointer = booth?.engine?.env?.traveler?.Pointer ?? IntPtr.Zero;
            if (pointer == IntPtr.Zero)
                pointer = booth?.travelerEnt?.traveler?.Pointer ?? IntPtr.Zero;
            if (pointer == IntPtr.Zero)
                pointer = booth?.travelerEnt?.Pointer ?? IntPtr.Zero;
            return pointer;
        }

        private static bool IsExpectedPaper(InvestigatorItemKind kind,
            Game::play.day.booth.Paper paper)
        {
            if (paper == null)
                return false;
            switch (kind)
            {
                case InvestigatorItemKind.Badge:
                    return IsPoliceBadgeId(paper.def?.id) || IsPoliceBadgeId(paper.idWithIndex);
                case InvestigatorItemKind.Note:
                    return IsPoliceEzicId(paper.def?.id) || IsPoliceEzicId(paper.idWithIndex);
                case InvestigatorItemKind.EzicKey:
                    return EzicCodeKeyActionManager.IsEzicCodeKeyPaper(paper);
                case InvestigatorItemKind.EzicGrid:
                    return EzicActionManager.IsEzicGridPaper(paper);
                default:
                    return false;
            }
        }

        private static void EnsureAction(Game::play.day.booth.Booth booth,
            List<Game::play.day.booth.Paper> papers, InvestigatorItemKind kind)
        {
            var paper = papers.Find(item => IsExpectedPaper(kind, item));
            if (paper?.deskItem == null || !IsCounterReady(paper) ||
                registeredActions.Exists(action => action.PaperPointer == paper.Pointer &&
                    action.Kind == kind))
                return;

            var action = new InvestigatorAction(booth, paper, kind);
            NeuroActionHandler.RegisterActions(action);
            registeredActions.Add(action);
            Plugin.Log.LogInfo($"Registered player action '{action.Name}'; paper={paper.idWithIndex}; day={booth.day.id}.");
        }

        private static void RemoveMissingActions(List<Game::play.day.booth.Paper> papers)
        {
            for (int i = registeredActions.Count - 1; i >= 0; i--)
            {
                var action = registeredActions[i];
                var paper = papers.Find(item => item.Pointer == action.PaperPointer &&
                    IsExpectedPaper(action.Kind, item));
                if (paper != null && paper.deskItem != null &&
                    !paper.deskItem.get_wasGiven())
                    continue;

                // The paper was removed or the native engine confirmed the
                // give. Retire only this action; other actions stay intact.
                UnregisterAction(action);
                registeredActions.RemoveAt(i);
            }
        }

        private static bool IsCounterReady(Game::play.day.booth.Paper paper)
        {
            var item = paper?.deskItem;
            return item != null && item.visible &&
                item.state == Game::data.DeskItemState.NORMAL &&
                !item.get_wasGiven();
        }

        internal static bool CanGiveBack(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper, InvestigatorItemKind kind)
        {
            if (booth?.day == null || paper == null || busy || departurePending ||
                ActionSuspension.IsSuspended || GiveBackActionManager.IsAwaitingNextTraveler ||
                !StartDayActionManager.CanRegisterDayActions(booth.day.id) ||
                booth.travelerEnt == null || !SpeechContextPatch.IsInvestigatorArrival(booth) ||
                !IsExpectedPaper(kind, paper) || !IsCounterReady(paper))
                return false;

            try
            {
                var item = paper.deskItem;
                return !item.dragging && !item.get_isGiving() && !item.get_isHiding() &&
                    !item.autoIsAnimating() && !item.get_wasGiven() &&
                    !DocumentActionManager.IsDragInProgress && !GiveBackActionManager.IsBusy;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Investigator give-back availability check failed: {ex.Message}");
                return false;
            }
        }

        internal static void StartGiveBack(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper, InvestigatorItemKind kind)
        {
            if (!CanGiveBack(booth, paper, kind))
                return;

            busy = true;
            busyDayId = booth.day.id;
            busyPaperPointer = paper.Pointer;
            busyKind = kind;

            try
            {
                if (MainThreadUtil.Instance == null)
                    MainThreadUtil.Setup();
                MainThreadUtil.Instance.StartCoroutine(GiveBackRoutine(booth, paper, kind));
                Plugin.Log.LogInfo(
                    $"Investigator give-back started; kind={kind}; paper={paper.idWithIndex}; day={busyDayId}.");
            }
            catch (Exception ex)
            {
                ClearBusy();
                Plugin.Log.LogWarning($"Could not start the Investigator give-back: {ex.Message}");
            }
        }

        private static IEnumerator GiveBackRoutine(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper, InvestigatorItemKind kind)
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
                        Plugin.Log.LogWarning($"Investigator give-back failed: {ex}");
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
                    UnregisterPaperAction(paper.Pointer, kind);
                    NeuroContext.Support(
                        $"Gave {FriendlyName(kind)} to Investigator", false);
                }
                else
                {
                    Plugin.Log.LogWarning(
                        $"Investigator give-back did not confirm the return; kind={kind}; paper={paper.idWithIndex}.");
                }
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

        private static void ClearBusy()
        {
            busy = false;
            busyDayId = -1;
            busyPaperPointer = IntPtr.Zero;
            busyKind = InvestigatorItemKind.Badge;
        }

        private static void UnregisterPaperAction(IntPtr paperPointer,
            InvestigatorItemKind kind)
        {
            for (int i = registeredActions.Count - 1; i >= 0; i--)
            {
                var action = registeredActions[i];
                if (action.PaperPointer != paperPointer || action.Kind != kind)
                    continue;
                UnregisterAction(action);
                registeredActions.RemoveAt(i);
            }
        }

        private static void UnregisterAction(InvestigatorAction action)
        {
            if (WebsocketConnection.Instance != null)
                NeuroActionHandler.UnregisterActions(action);
        }

        private static void UnregisterAll()
        {
            if (WebsocketConnection.Instance != null && registeredActions.Count > 0)
                NeuroActionHandler.UnregisterActions(registeredActions.ToArray());
            registeredActions.Clear();
        }

        internal static void NotifyTravelerLeft(Game::play.day.booth.Booth booth)
        {
            bool hadActions = registeredActions.Count > 0;
            UnregisterAll();
            if (booth?.day == null)
            {
                ClearDeparture();
                return;
            }

            departurePending = true;
            departureDayId = booth.day.id;
            departureTravelerPointer = observedTravelerPointer;
            if (departureTravelerPointer == IntPtr.Zero)
                departureTravelerPointer = GetTravelerPointer(booth);
            if (hadActions)
                Plugin.Log.LogInfo("Investigator actions unregistered after native traveler leave.");
        }

        internal static void NotifyNewTraveler()
        {
            // makeNewTraveler is the authoritative arrival boundary, even if
            // the native engine reuses a traveller object pointer.
            ClearDeparture();
        }

        private static void ClearDeparture()
        {
            departurePending = false;
            departureDayId = -1;
            departureTravelerPointer = IntPtr.Zero;
        }

        internal static void Reset()
        {
            UnregisterAll();
            observedDayId = -1;
            observedTravelerPointer = IntPtr.Zero;
            // Do not clear departurePending here: the native completion path
            // calls Reset immediately after the leave callback.
        }

        public static void Suspend()
        {
            UnregisterAll();
        }
    }
}
