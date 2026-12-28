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
    internal sealed class EzicAgentAction : NeuroAction
    {
        private readonly Game::play.day.booth.Booth booth;

        public EzicAgentAction(Game::play.day.booth.Booth booth)
        {
            this.booth = booth;
        }

        public override string Name => ActionNames.Normalize("Give coded documents back");
        protected override string Description =>
            "Return the Ezic Grid and Ezic Key to the Ezic Agent.";
        protected override JsonSchema Schema => null;

        protected override ExecutionResult Validate(ActionJData actionData)
        {
            return EzicAgentActionManager.CanGiveBack(booth)
                ? ExecutionResult.Success("Processing...")
                : ExecutionResult.Failure("The coded documents are not currently available for the Ezic Agent.");
        }

        protected override void Execute()
        {
            EzicAgentActionManager.Start(booth);
        }
    }

    internal static class EzicAgentActionManager
    {
        private const string CodedRequestSpeech = "Give me the coded documents.";
        private const string WantGridButton = "Want EzicGrid";
        private const string WantKeyButton = "Want EzicHoles";

        private static EzicAgentAction registeredAction;
        private static int registeredDayId = -1;
        private static IntPtr registeredTravelerPointer;

        private static int observedDayId = -1;
        private static IntPtr observedTravelerPointer;
        private static IntPtr agentTravelerPointer;
        private static bool agentEncounter;
        private static bool codedRequest;
        private static bool wantGrid;
        private static bool wantKey;
        private static bool returnedGrid;
        private static bool returnedKey;
        private static bool completed;
        private static bool returnBusy;
        private static int sequenceId;

        internal static bool IsBusy => returnBusy;

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "update")]
        [HarmonyPostfix]
        private static void TrackEzicAgentActions(Game::play.day.booth.Booth __instance)
        {
            Track(__instance);
        }

        [HarmonyPatch(typeof(Game::play.day.BoothEnv), "makeNewTraveler")]
        [HarmonyPostfix]
        private static void ResetForNewTraveler(Game::play.day.BoothEnv __instance)
        {
            ResetEncounter();
        }

        [HarmonyPatch(typeof(Game::play.day.BoothEngine), "applyOps")]
        [HarmonyPostfix]
        private static void TrackEzicAgentOps(Game::play.day.BoothEngine __instance,
            Game::Array __0)
        {
            if (__instance?.day?.id != 15 || __0 == null)
                return;

            for (int i = 0; i < __0.length; i++)
            {
                object value = __0.__get(i);
                if (TryCast<Game::data.Op_SAY>(value, out var say))
                {
                    if (!string.Equals(say.speechId, CodedRequestSpeech, StringComparison.Ordinal))
                        continue;

                    agentEncounter = true;
                    codedRequest = true;
                    RememberEngineTraveler(__instance, true);
                    Plugin.Log.LogInfo("Ezic Agent native request observed: Give me the coded documents.");
                }
                else if (TryCast<Game::data.Op_ENABLEBUTTON>(value, out var enableButton))
                {
                    if (string.Equals(enableButton.buttonId, WantGridButton, StringComparison.Ordinal))
                    {
                        agentEncounter = true;
                        wantGrid = true;
                        RememberEngineTraveler(__instance, false);
                        Plugin.Log.LogInfo("Ezic Agent native Want EzicGrid button enabled.");
                    }
                    else if (string.Equals(enableButton.buttonId, WantKeyButton, StringComparison.Ordinal))
                    {
                        agentEncounter = true;
                        wantKey = true;
                        RememberEngineTraveler(__instance, false);
                        Plugin.Log.LogInfo("Ezic Agent native Want EzicHoles button enabled.");
                    }
                }
                else if (TryCast<Game::data.Op_REMOVEPAPER>(value, out var removePaper) &&
                    agentEncounter)
                {
                    if (EzicActionManager.IsEzicGridId(removePaper.paperId))
                        MarkGridReturned();
                    else if (EzicCodeKeyActionManager.IsEzicCodeKeyId(removePaper.paperId))
                        MarkKeyReturned();
                }
            }
        }

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "deskItem_onGiven")]
        [HarmonyPostfix]
        private static void TrackEzicAgentNativeGive(Game::play.day.booth.Booth __instance,
            Game::play.day.booth.DeskItem __0)
        {
            if (!agentEncounter || __instance?.day?.id != 15 || __0 == null)
                return;

            var paper = FindPaperByItem(__instance, __0.Pointer);
            if (EzicActionManager.IsEzicGridPaper(paper))
                MarkGridReturned();
            else if (EzicCodeKeyActionManager.IsEzicCodeKeyPaper(paper))
                MarkKeyReturned();
        }

        private static void Track(Game::play.day.booth.Booth booth)
        {
            if (booth?.day == null)
            {
                ResetAll();
                return;
            }

            int dayId = booth.day.id;
            var traveler = GetTraveler(booth);
            IntPtr currentPointer = traveler?.Pointer ?? IntPtr.Zero;

            if (observedDayId != dayId)
            {
                ResetEncounter();
                observedDayId = dayId;
            }

            // makeNewTraveler is the normal arrival boundary. These pointer
            // checks also cover native transitions where that callback is
            // delayed or the traveller object is temporarily unavailable.
            if (currentPointer != IntPtr.Zero && observedTravelerPointer != IntPtr.Zero &&
                currentPointer != observedTravelerPointer)
                ResetEncounter();
            if (agentEncounter && agentTravelerPointer != IntPtr.Zero &&
                currentPointer != IntPtr.Zero && currentPointer != agentTravelerPointer)
                ResetEncounter();
            observedTravelerPointer = currentPointer;

            if (dayId == 15 && traveler != null &&
                SpeechContextPatch.IsEzicAgent(booth.day, traveler))
            {
                if (agentTravelerPointer != IntPtr.Zero &&
                    agentTravelerPointer != currentPointer)
                    ResetEncounter();

                agentEncounter = true;
                agentTravelerPointer = currentPointer;
            }

            Refresh(booth);
        }

        private static void Refresh(Game::play.day.booth.Booth booth)
        {
            if (!agentEncounter || completed || returnBusy || !RequestObserved ||
                ActionSuspension.IsSuspended ||
                !StartDayActionManager.CanRegisterDayActions(booth.day.id) ||
                GiveBackActionManager.IsAwaitingNextTraveler || !IsCurrentAgent(booth))
            {
                Unregister();
                return;
            }

            var pending = GetPendingPapers(booth);
            if (pending.Count == 0 || pending.Exists(paper => !IsReady(paper)))
            {
                Unregister();
                return;
            }

            // The native Want buttons are the primary readiness signal. If
            // the request speech was observed but an op was missed, the two
            // ready papers plus an idle native op queue are a safe fallback.
            if ((!wantGrid || !wantKey) &&
                (!codedRequest || pending.Count != 2 || !EngineReady(booth)))
            {
                Unregister();
                return;
            }

            IntPtr currentPointer = GetTraveler(booth)?.Pointer ?? IntPtr.Zero;
            if (registeredAction != null && registeredDayId == booth.day.id &&
                registeredTravelerPointer == currentPointer)
                return;

            Unregister();
            if (WebsocketConnection.Instance == null)
                return;

            registeredAction = new EzicAgentAction(booth);
            NeuroActionHandler.RegisterActions(registeredAction);
            registeredDayId = booth.day.id;
            registeredTravelerPointer = currentPointer;
            Plugin.Log.LogInfo(
                $"Registered player action '{registeredAction.Name}'; day={booth.day.id}; " +
                $"grid={wantGrid}; key={wantKey}; pending={pending.Count}.");
        }

        internal static bool CanGiveBack(Game::play.day.booth.Booth booth)
        {
            if (booth?.day == null || booth.day.id != 15 || !agentEncounter ||
                completed || returnBusy || !RequestObserved || ActionSuspension.IsSuspended ||
                !StartDayActionManager.CanRegisterDayActions(booth.day.id) ||
                GiveBackActionManager.IsAwaitingNextTraveler || !IsCurrentAgent(booth) ||
                DocumentActionManager.IsDragInProgress || GiveBackActionManager.IsBusy ||
                EzicActionManager.IsBusy || EzicCodeKeyActionManager.IsBusy)
                return false;

            var pending = GetPendingPapers(booth);
            return pending.Count > 0 && pending.TrueForAll(IsReady);
        }

        internal static void Start(Game::play.day.booth.Booth booth)
        {
            if (!CanGiveBack(booth))
                return;

            var pending = GetPendingPapers(booth);
            returnBusy = true;
            int currentSequence = ++sequenceId;
            try
            {
                if (MainThreadUtil.Instance == null)
                    MainThreadUtil.Setup();
                MainThreadUtil.Instance.StartCoroutine(
                    ReturnRoutine(booth, pending, currentSequence));
                Plugin.Log.LogInfo(
                    $"Ezic Agent coded-document return started; day={booth.day.id}; " +
                    $"items={pending.Count}; sequence={currentSequence}.");
            }
            catch (Exception ex)
            {
                if (currentSequence == sequenceId)
                    returnBusy = false;
                Plugin.Log.LogWarning($"Could not start Ezic Agent coded-document return: {ex.Message}");
            }
        }

        private static IEnumerator ReturnRoutine(Game::play.day.booth.Booth booth,
            List<Game::play.day.booth.Paper> pending, int currentSequence)
        {
            try
            {
                foreach (var paper in pending)
                {
                    if (currentSequence != sequenceId || booth?.day == null ||
                        booth.day.id != 15 || ActionSuspension.IsSuspended)
                        yield break;
                    if (IsPaperMarkedReturned(paper))
                        continue;

                    bool failed = false;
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
                            Plugin.Log.LogWarning($"Ezic Agent give-back failed for {paper.idWithIndex}: {ex}");
                            failed = true;
                            break;
                        }
                        if (!moved)
                            break;
                        yield return current;
                    }
                    (routine as IDisposable)?.Dispose();

                    if (failed || !IsNativePaperReturned(booth, paper))
                    {
                        Plugin.Log.LogWarning(
                            $"Ezic Agent native return was not confirmed for {paper.idWithIndex}; " +
                            "the remaining action can be retried.");
                        yield break;
                    }

                    MarkPaperReturned(paper);
                    Plugin.Log.LogInfo($"Ezic Agent received {paper.idWithIndex}.");
                }

                if (currentSequence == sequenceId)
                    CompleteIfReady();
            }
            finally
            {
                if (currentSequence == sequenceId)
                    returnBusy = false;
            }
        }

        private static List<Game::play.day.booth.Paper> GetPendingPapers(
            Game::play.day.booth.Booth booth)
        {
            var result = new List<Game::play.day.booth.Paper>();
            var papers = FindPapers(booth);
            var grid = papers.Find(EzicActionManager.IsEzicGridPaper);
            var key = papers.Find(EzicCodeKeyActionManager.IsEzicCodeKeyPaper);

            // Do not offer a partial handoff merely because one paper is
            // temporarily absent. A missing paper counts only after native
            // removal or a confirmed native give callback.
            if ((!returnedGrid && grid == null) || (!returnedKey && key == null))
                return result;
            if (!returnedGrid && grid != null)
                result.Add(grid);
            if (!returnedKey && key != null)
                result.Add(key);
            return result;
        }

        private static bool IsNativePaperReturned(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper)
        {
            if (IsPaperMarkedReturned(paper))
                return true;
            if (paper?.deskItem == null)
                return true;
            if (paper.deskItem.get_wasGiven())
                return true;
            return !IsPaperInBooth(booth, paper);
        }

        private static bool IsPaperMarkedReturned(Game::play.day.booth.Paper paper)
        {
            if (EzicActionManager.IsEzicGridPaper(paper))
                return returnedGrid;
            if (EzicCodeKeyActionManager.IsEzicCodeKeyPaper(paper))
                return returnedKey;
            return false;
        }

        private static void MarkPaperReturned(Game::play.day.booth.Paper paper)
        {
            if (EzicActionManager.IsEzicGridPaper(paper))
                MarkGridReturned();
            else if (EzicCodeKeyActionManager.IsEzicCodeKeyPaper(paper))
                MarkKeyReturned();
        }

        private static void MarkGridReturned()
        {
            if (returnedGrid)
                return;
            returnedGrid = true;
            Plugin.Log.LogInfo("Ezic Agent native grid return observed; grid inspection will be retired.");
            CompleteIfReady();
        }

        private static void MarkKeyReturned()
        {
            if (returnedKey)
                return;
            returnedKey = true;
            Plugin.Log.LogInfo("Ezic Agent native key return observed; grid alignment will be retired.");
            CompleteIfReady();
        }

        private static void CompleteIfReady()
        {
            if (!returnedGrid || !returnedKey || completed)
                return;

            completed = true;
            Unregister();
            NeuroContext.Support("Gave Ezic Grid and Ezic Key to Ezic Agent", false);
            Plugin.Log.LogInfo("Ezic Agent coded-document return complete; ordinary traveller completion was not invoked.");
        }

        internal static bool ShouldSuppressGridActions(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper paper)
        {
            return agentEncounter && booth?.day?.id == 15 &&
                EzicActionManager.IsEzicGridPaper(paper) &&
                (returnBusy || completed || returnedGrid);
        }

        internal static bool ShouldSuppressAlignment(Game::play.day.booth.Booth booth)
        {
            return agentEncounter && booth?.day?.id == 15 &&
                (returnBusy || completed || returnedGrid || returnedKey);
        }

        private static bool RequestObserved => codedRequest || wantGrid || wantKey;

        private static bool IsCurrentAgent(Game::play.day.booth.Booth booth)
        {
            var traveler = GetTraveler(booth);
            if (traveler == null)
                return false;
            if (agentTravelerPointer != IntPtr.Zero)
                return traveler.Pointer == agentTravelerPointer;
            return SpeechContextPatch.IsEzicAgent(booth.day, traveler);
        }

        private static Game::play.day.Traveler GetTraveler(Game::play.day.booth.Booth booth)
        {
            return booth?.engine?.env?.traveler ?? booth?.travelerEnt?.traveler;
        }

        private static void RememberEngineTraveler(Game::play.day.BoothEngine engine,
            bool replace)
        {
            var traveler = engine?.env?.traveler;
            if (traveler == null)
                return;
            if (replace || agentTravelerPointer == IntPtr.Zero)
                agentTravelerPointer = traveler.Pointer;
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

        private static Game::play.day.booth.Paper FindPaperByItem(
            Game::play.day.booth.Booth booth, IntPtr itemPointer)
        {
            return FindPapers(booth).Find(paper =>
                paper?.deskItem != null && paper.deskItem.Pointer == itemPointer);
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

        private static void ResetEncounter()
        {
            sequenceId++;
            returnBusy = false;
            agentEncounter = false;
            codedRequest = false;
            wantGrid = false;
            wantKey = false;
            returnedGrid = false;
            returnedKey = false;
            completed = false;
            agentTravelerPointer = IntPtr.Zero;
            Unregister();
        }

        private static void ResetAll()
        {
            ResetEncounter();
            observedDayId = -1;
            observedTravelerPointer = IntPtr.Zero;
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
            Plugin.Log.LogInfo($"Unregistered player action '{registeredAction.Name}'.");
            registeredAction = null;
            registeredDayId = -1;
            registeredTravelerPointer = IntPtr.Zero;
        }
    }
}
