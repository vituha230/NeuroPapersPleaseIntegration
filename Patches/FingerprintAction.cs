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
    internal sealed class FingerprintAction : NeuroAction
    {
        private readonly Game::play.day.booth.Booth booth;

        public FingerprintAction(Game::play.day.booth.Booth booth)
        {
            this.booth = booth;
        }

        public override string Name => ActionNames.Normalize("Fingerprint");
        protected override string Description => "Use the native Fingerprint button.";
        protected override JsonSchema Schema => null;

        protected override ExecutionResult Validate(ActionJData actionData)
        {
            return FingerprintActionManager.CanFingerprint(booth)
                ? ExecutionResult.Success("Processing...")
                : ExecutionResult.Failure("Fingerprint is not currently available.");
        }

        protected override void Execute()
        {
            FingerprintActionManager.Start(booth);
        }
    }

    internal static class FingerprintActionManager
    {
        private static FingerprintAction registeredAction;
        private static int registeredDayId = -1;
        private static IntPtr registeredBoothPointer = IntPtr.Zero;
        private static IntPtr registeredButtonPointer = IntPtr.Zero;
        private static IntPtr registeredTravelerPointer = IntPtr.Zero;

        private static int observedDayId = -1;
        private static IntPtr observedTravelerPointer = IntPtr.Zero;
        private static int generation;
        private static bool fingerprintRequested;
        private static IntPtr requestedTravelerPointer = IntPtr.Zero;
        private static bool blankGiveBackBusy;
        private static readonly HashSet<IntPtr> blankGiveBackStarted = new();
        private static readonly HashSet<IntPtr> identityRecordAnnounced = new();

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "update")]
        [HarmonyPostfix]
        private static void TrackFingerprint(Game::play.day.booth.Booth __instance)
        {
            Track(__instance);
        }

        private static void Track(Game::play.day.booth.Booth booth)
        {
            if (booth?.day == null)
            {
                Unregister();
                return;
            }

            ResetIfNeeded(booth);
            TrackIdentityRecord(booth);
            TrackBlankGiveBack(booth);

            if (ActionSuspension.IsSuspended || fingerprintRequested ||
                booth.introRevealTextEnt?.visible != false ||
                GiveBackActionManager.IsAwaitingNextTraveler || !CanFingerprint(booth))
            {
                Unregister();
                return;
            }

            var button = booth.fingerprintButton;
            IntPtr travelerPointer = GetTravelerPointer(booth);
            if (registeredAction != null && registeredDayId == booth.day.id &&
                registeredBoothPointer == booth.Pointer &&
                registeredButtonPointer == button.Pointer &&
                registeredTravelerPointer == travelerPointer)
                return;

            Unregister();
            if (WebsocketConnection.Instance == null)
                return;

            registeredAction = new FingerprintAction(booth);
            NeuroActionHandler.RegisterActions(registeredAction);
            registeredDayId = booth.day.id;
            registeredBoothPointer = booth.Pointer;
            registeredButtonPointer = button.Pointer;
            registeredTravelerPointer = travelerPointer;
            Plugin.Log.LogInfo($"Registered player action '{registeredAction.Name}'.");
        }

        private static void ResetIfNeeded(Game::play.day.booth.Booth booth)
        {
            int dayId = booth.day.id;
            IntPtr travelerPointer = GetTravelerPointer(booth);
            if (observedDayId != dayId)
            {
                observedDayId = dayId;
                observedTravelerPointer = IntPtr.Zero;
                generation++;
                fingerprintRequested = false;
                requestedTravelerPointer = IntPtr.Zero;
                blankGiveBackStarted.Clear();
                identityRecordAnnounced.Clear();
                Unregister();
            }

            if (observedTravelerPointer != travelerPointer)
            {
                observedTravelerPointer = travelerPointer;
                if (travelerPointer != IntPtr.Zero)
                {
                    generation++;
                    fingerprintRequested = false;
                    requestedTravelerPointer = IntPtr.Zero;
                    blankGiveBackStarted.Clear();
                    identityRecordAnnounced.Clear();
                }
                Unregister();
            }
        }

        internal static bool CanFingerprint(Game::play.day.booth.Booth booth)
        {
            if (booth?.day == null || fingerprintRequested ||
                ActionSuspension.IsSuspended ||
                GiveBackActionManager.IsAwaitingNextTraveler)
                return false;

            var traveler = GetTraveler(booth);
            var button = booth.fingerprintButton;
            if (traveler == null || traveler.detained || button == null)
                return false;

            try
            {
                return button.get_enabled() && button.get_dropped() &&
                    !button.autoIsAnimating();
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Fingerprint availability check failed: {ex.Message}");
                return false;
            }
        }

        internal static void Start(Game::play.day.booth.Booth booth)
        {
            if (!CanFingerprint(booth))
                return;

            var button = booth.fingerprintButton;
            fingerprintRequested = true;
            requestedTravelerPointer = GetTravelerPointer(booth);
            Unregister();

            try
            {
                if (booth.dropRemote != null)
                    booth.dropRemote.onDropButtonClick(button);
                else
                    booth.dropButton_onClick(button);

                Plugin.Log.LogInfo(
                    $"Fingerprint invoked through the native button callback; day={booth.day.id}; " +
                    $"travelerPointer={requestedTravelerPointer}.");
            }
            catch (Exception ex)
            {
                fingerprintRequested = false;
                requestedTravelerPointer = IntPtr.Zero;
                Plugin.Log.LogWarning($"Could not invoke the native Fingerprint button: {ex}");
            }
        }

        private static void TrackIdentityRecord(Game::play.day.booth.Booth booth)
        {
            var record = FindPaper(booth, "IdentityRecord");
            if (record == null || identityRecordAnnounced.Contains(record.Pointer) ||
                !IsCounterReady(record))
                return;

            identityRecordAnnounced.Add(record.Pointer);
            NeuroContext.Support("You get identity record of this traveller");
            Plugin.Log.LogInfo(
                $"Identity record context sent; day={booth.day.id}; paper={record.idWithIndex}.");
        }

        private static void TrackBlankGiveBack(Game::play.day.booth.Booth booth)
        {
            if (blankGiveBackBusy || ActionSuspension.IsSuspended ||
                booth.travelerEnt == null)
                return;

            var blank = FindPaper(booth, "FingerprintsBlank");
            if (blank == null || blankGiveBackStarted.Contains(blank.Pointer) ||
                !IsCounterReady(blank) || blank.deskItem.get_wasGiven() ||
                blank.deskItem.dragging)
                return;

            blankGiveBackStarted.Add(blank.Pointer);
            blankGiveBackBusy = true;
            int currentGeneration = generation;
            EnsureCoroutineHost();
            MainThreadUtil.Instance.StartCoroutine(
                RunGiveBackBlank(booth, blank, currentGeneration));
            Plugin.Log.LogInfo(
                $"Automatic FingerprintsBlank give-back started; day={booth.day.id}; paper={blank.idWithIndex}.");
        }

        private static IEnumerator RunGiveBackBlank(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper blank, int currentGeneration)
        {
            var routine = GiveBackBlankRoutine(booth, blank, currentGeneration);
            try
            {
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
                        blankGiveBackStarted.Remove(blank.Pointer);
                        Plugin.Log.LogWarning($"Automatic FingerprintsBlank give-back failed: {ex}");
                        break;
                    }
                    if (!moved)
                        break;
                    yield return current;
                }
            }
            finally
            {
                blankGiveBackBusy = false;
            }
        }

        private static IEnumerator GiveBackBlankRoutine(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper blank, int currentGeneration)
        {
            try
            {
                // The paper can still be revealing when its native addition is
                // observed. Wait for a stable counter item and for any forced
                // session to release before using the native drag mechanism.
                for (int attempt = 0; attempt < 120; attempt++)
                {
                    if (currentGeneration != generation)
                        yield break;
                    if (!ActionSuspension.IsSuspended && booth.travelerEnt != null &&
                        blank.deskItem != null && IsCounterReady(blank) &&
                        !blank.deskItem.dragging)
                        break;
                    yield return null;
                }

                if (currentGeneration != generation || ActionSuspension.IsSuspended ||
                    booth.travelerEnt == null || blank.deskItem == null ||
                    !IsCounterReady(blank) || blank.deskItem.dragging)
                    yield break;

                var documentRoutine = GiveBackActionManager.GiveBackDocument(booth, blank);
                try
                {
                    while (true)
                    {
                        if (currentGeneration != generation)
                            yield break;
                        bool moved = documentRoutine.MoveNext();
                        if (!moved)
                            break;
                        yield return documentRoutine.Current;
                    }
                }
                finally
                {
                    (documentRoutine as IDisposable)?.Dispose();
                }

                bool given = blank.deskItem == null || blank.deskItem.get_wasGiven() ||
                    !PaperExists(booth, blank) || FindPaper(booth, "Fingerprints") != null;
                if (!given)
                    blankGiveBackStarted.Remove(blank.Pointer);
                Plugin.Log.LogInfo(
                    $"Automatic FingerprintsBlank give-back finished; given={given}; day={booth.day.id}.");
            }
            finally
            {
                blankGiveBackBusy = false;
            }
        }

        private static Game::play.day.booth.Paper FindPaper(
            Game::play.day.booth.Booth booth, string id)
        {
            var node = booth?.papers?.h;
            for (int i = 0; node != null && i < 40; i++)
            {
                try
                {
                    var paper = ((Il2CppObjectBase)node.item).Cast<Game::play.day.booth.Paper>();
                    if (string.Equals(paper.def?.id, id, StringComparison.OrdinalIgnoreCase))
                        return paper;
                }
                catch (Exception)
                {
                }
                node = node.next;
            }
            return null;
        }

        private static bool PaperExists(Game::play.day.booth.Booth booth,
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

        private static bool IsCounterReady(Game::play.day.booth.Paper paper)
        {
            var item = paper?.deskItem;
            return item != null && item.visible &&
                item.state == Game::data.DeskItemState.NORMAL;
        }

        private static Game::play.day.Traveler GetTraveler(Game::play.day.booth.Booth booth)
        {
            return booth?.engine?.env?.traveler ?? booth?.travelerEnt?.traveler;
        }

        private static IntPtr GetTravelerPointer(Game::play.day.booth.Booth booth)
        {
            return GetTraveler(booth)?.Pointer ?? IntPtr.Zero;
        }

        private static void EnsureCoroutineHost()
        {
            if (MainThreadUtil.Instance == null)
                MainThreadUtil.Setup();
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
            registeredBoothPointer = IntPtr.Zero;
            registeredButtonPointer = IntPtr.Zero;
            registeredTravelerPointer = IntPtr.Zero;
        }
    }
}
