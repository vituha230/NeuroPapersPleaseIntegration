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
    internal sealed class SpeechLogAction : NeuroAction
    {
        private readonly Game::play.day.booth.Booth booth;
        private readonly Game::play.day.booth.Paper transcript;

        public SpeechLogAction(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper transcript)
        {
            this.booth = booth;
            this.transcript = transcript;
        }

        public override string Name => "Inspect Speech Log";
        protected override string Description => "Drag the audio transcript to the inspection area";
        protected override JsonSchema Schema => null;

        protected override ExecutionResult Validate(ActionJData actionData)
        {
            return SpeechLogActionManager.CanInspect(booth, transcript)
                ? ExecutionResult.Success("Processing...")
                : ExecutionResult.Failure("The speech log is not currently available.");
        }

        protected override void Execute()
        {
            SpeechLogActionManager.Start(booth, transcript);
        }
    }

    internal static class SpeechLogActionManager
    {
        private sealed class SpeechEntry
        {
            public SpeechEntry(string text, bool fromInspector)
            {
                Text = text;
                FromInspector = fromInspector;
            }

            public string Text { get; }
            public bool FromInspector { get; }
        }

        private static SpeechLogAction registeredAction;
        private static int registeredDayId = -1;
        private static IntPtr registeredPaperPointer;
        private static int observedDayId = -1;
        private static bool busy;

        private static readonly List<SpeechEntry> speechEntries = new();
        private static int speechDayId = -1;
        private static IntPtr speechTravelerPointer;
        private static int lastSpeechFrame = -1;
        private static string lastSpeechText;
        private static bool lastSpeechFromInspector;

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "update")]
        [HarmonyPostfix]
        private static void TrackSpeechLog( Game::play.day.booth.Booth __instance)
        {
            Track(__instance);
        }

        [HarmonyPatch(typeof(Game::play.day.BoothEngine), "speak")]
        [HarmonyPostfix]
        private static void TrackEngineSpeech(Game::play.day.BoothEngine __instance,
            string __0, bool __1)
        {
            RecordSpeech(__instance?.day?.id ?? -1,
                __instance?.env?.traveler?.Pointer ?? IntPtr.Zero, __0, __1);
        }

        [HarmonyPatch(typeof(Game::play.day.booth.Booth), "engine_onSpeak")]
        [HarmonyPostfix]
        private static void TrackBoothSpeech(Game::play.day.booth.Booth __instance,
            string __0, bool __1)
        {
            RecordSpeech(__instance?.day?.id ?? -1,
                __instance?.engine?.env?.traveler?.Pointer ?? IntPtr.Zero, __0, __1);
        }

        private static void Track(Game::play.day.booth.Booth booth)
        {
            if (booth?.day == null)
            {
                Unregister();
                return;
            }

            if (observedDayId != booth.day.id)
            {
                observedDayId = booth.day.id;
                Unregister();
            }

            ResetSpeechIfNeeded(booth.day.id, GetTravelerPointer(booth));

            // The transcript is a permanent counter paper, like the rulebook.
            // Do not make this a traveller-document action or require a
            // traveller to be present before exposing it.
            if (ActionSuspension.IsSuspended || booth.day.id < 4 ||
                booth.introRevealTextEnt?.visible != false ||
                FindPaper(booth, "Bulletin") == null)
            {
                Unregister();
                return;
            }

            var transcript = FindPaper(booth, "Transcript");
            if (transcript?.deskItem == null)
            {
                Unregister();
                return;
            }

            if (registeredAction != null && registeredDayId == booth.day.id &&
                registeredPaperPointer == transcript.Pointer)
                return;

            Unregister();
            if (WebsocketConnection.Instance == null)
                return;

            registeredAction = new SpeechLogAction(booth, transcript);
            NeuroActionHandler.RegisterActions(registeredAction);
            registeredDayId = booth.day.id;
            registeredPaperPointer = transcript.Pointer;
            Plugin.Log.LogInfo($"Registered player action '{registeredAction.Name}'.");
        }

        internal static bool CanInspect(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper transcript)
        {
            if (ActionSuspension.IsSuspended || busy || booth?.day?.id < 4 ||
                transcript?.deskItem == null || WebsocketConnection.Instance == null)
                return false;

            var current = FindPaper(booth, "Transcript");
            return current != null && current.Pointer == transcript.Pointer;
        }

        public static void Start(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper transcript)
        {
            if (!CanInspect(booth, transcript))
                return;

            busy = true;
            if (MainThreadUtil.Instance == null)
                MainThreadUtil.Setup();
            MainThreadUtil.Instance.StartCoroutine(Run(booth, transcript));
        }

        private static IEnumerator Run(Game::play.day.booth.Booth booth,
            Game::play.day.booth.Paper transcript)
        {
            try
            {
                var item = transcript.deskItem;
                // Use the same working-area destination as Entry Permit.
                // Transcript is not a traveller document and must not trigger
                // document arrival or give-back handling.
                var target = new Game::app.vis.PointData(256, 204);
                if (item == null || target == null)
                {
                    Plugin.Log.LogWarning("Inspect Speech Log: transcript desk item or inspection target is unavailable.");
                    yield break;
                }

                var start = item.autoUnclippedCenter();
                Plugin.Log.LogInfo($"Inspect Speech Log: dragging Transcript from {start?.x},{start?.y} to {target.x},{target.y}.");
                var dragRoutine = DocumentActionManager.DragWithNativeReact(item, start, target);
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
                        Plugin.Log.LogWarning($"Inspect Speech Log: native drag failed: {ex.Message}");
                        yield break;
                    }
                    if (!moved)
                        break;
                    yield return current;
                }

                if (!DocumentActionManager.nativeDragSucceeded)
                {
                    Plugin.Log.LogWarning("Inspect Speech Log: native drag did not complete.");
                    yield break;
                }

                yield return new WaitForSecondsRealtime(0.35f);
                string pageText = ReadTranscriptPage(booth, transcript);
                string recordedText = BuildRecordedTranscript();
                string text = ChooseTranscriptText(pageText, recordedText);
                if (string.IsNullOrWhiteSpace(text))
                    text = "No speech recorded yet.";

                Plugin.Log.LogInfo($"Inspect Speech Log: pageText={pageText ?? "<null>"}; recordedText={recordedText ?? "<null>"}; sent={text}");
                NeuroContext.Support("Audio transcript:\n" + text);
            }
            finally
            {
                busy = false;
            }
        }

        private static string ReadTranscriptPage(
            Game::play.day.booth.Booth booth, Game::play.day.booth.Paper paper)
        {
            try
            {
                int pageIndex = paper.get_page();
                if (pageIndex < 0 || paper.def?.pages == null ||
                    pageIndex >= paper.def.pages.length)
                    return null;

                var page = ((Il2CppObjectBase)paper.def.pages[pageIndex]).Cast<Game::data.Page>();
                if (page?.marks == null)
                    return null;

                var lines = new List<string>();
                for (int i = 0; i < page.marks.length; i++)
                {
                    var mark = ((Il2CppObjectBase)page.marks[i]).Cast<Game::data.Mark>();
                    if (mark == null || !string.IsNullOrEmpty(mark.link))
                        continue;

                    string text = ResolveMarkText(booth, paper, mark);
                    if (string.IsNullOrWhiteSpace(text))
                        continue;
                    text = text.Trim();
                    if (text.Equals("AUDIO TRANSCRIPT", StringComparison.OrdinalIgnoreCase) ||
                        text.StartsWith("$", StringComparison.Ordinal) ||
                        System.Text.RegularExpressions.Regex.IsMatch(text, @"^Speech\d+$") ||
                        text.IndexOf(".png", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        text.StartsWith("BLANK:", StringComparison.OrdinalIgnoreCase))
                        continue;
                    lines.Add(text);
                }

                return lines.Count == 0 ? null : string.Join("\n", lines);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Inspect Speech Log: could not read transcript page: {ex.Message}");
                return null;
            }
        }

        private static string ResolveMarkText(
            Game::play.day.booth.Booth booth, Game::play.day.booth.Paper paper,
            Game::data.Mark mark)
        {
            string raw = mark?.text;
            if (string.IsNullOrWhiteSpace(raw))
                return null;
            if (!raw.StartsWith("$", StringComparison.Ordinal))
                return raw;

            string id = raw.Substring(1);
            var env = paper.boothEnv ?? booth.engine?.env;
            if (env == null)
                return null;

            // Speech marks use native speech IDs such as $ask-purpose and
            // $state-duration. Resolve those through the native speech table
            // so the context contains the actual spoken sentences.
            try
            {
                var speech = env.getSpeech(id, null);
                if (!string.IsNullOrWhiteSpace(speech?.text))
                    return speech.text;
            }
            catch (Exception)
            {
            }

            // Other marks can refer directly to facts. Prefer localized text,
            // then the native text value, just as document context does.
            try
            {
                string remapped = paper.getRemappedFactId(id);
                var value = env.facts?.getValue(remapped) ?? env.facts?.getValue(id);
                string text = env.facts?.getValueLocalizedText(remapped, value?.text);
                if (string.IsNullOrWhiteSpace(text))
                    text = value?.localizedText;
                if (string.IsNullOrWhiteSpace(text))
                    text = value?.text;
                return text;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string BuildRecordedTranscript()
        {
            var lines = new List<string> { "AUDIO TRANSCRIPT" };
            foreach (var entry in speechEntries)
            {
                // The initial booth greeting is not part of the audio
                // transcript page shown by the native Transcript paper.
                if (string.Equals(entry.Text.Trim(), "Papers, please.",
                    StringComparison.OrdinalIgnoreCase))
                    continue;

                string text = entry.Text;
                if (string.IsNullOrWhiteSpace(text))
                    text = entry.FromInspector ? string.Empty : "...";
                if (string.IsNullOrWhiteSpace(text))
                    continue;
                // Keep the native transcript's plain line order rather than
                // adding the separate dialogue-context prefixes.
                lines.Add(text);
            }
            return lines.Count > 1 ? string.Join("\n", lines) : null;
        }

        private static string ChooseTranscriptText(string pageText, string recordedText)
        {
            // A resolved native page is the authoritative transcript. If its
            // marks are unresolved or only contain static labels, use the
            // native speak callbacks captured for this traveller instead.
            if (!string.IsNullOrWhiteSpace(pageText) &&
                (pageText.Split('\n').Length >= 2 || string.IsNullOrWhiteSpace(recordedText)))
                return pageText;
            return !string.IsNullOrWhiteSpace(recordedText) ? recordedText : pageText;
        }

        private static void RecordSpeech(int dayId, IntPtr travelerPointer,
            string text, bool fromInspector)
        {
            if (dayId < 0)
                return;

            ResetSpeechIfNeeded(dayId, travelerPointer);
            string normalized = text ?? string.Empty;
            int frame = Time.frameCount;
            if (frame == lastSpeechFrame && normalized == lastSpeechText &&
                fromInspector == lastSpeechFromInspector)
                return;

            lastSpeechFrame = frame;
            lastSpeechText = normalized;
            lastSpeechFromInspector = fromInspector;
            speechEntries.Add(new SpeechEntry(normalized, fromInspector));
        }

        private static void ResetSpeechIfNeeded(int dayId, IntPtr travelerPointer)
        {
            bool newTraveler = travelerPointer != IntPtr.Zero &&
                speechTravelerPointer != IntPtr.Zero &&
                speechTravelerPointer != travelerPointer;
            if (speechDayId != dayId || newTraveler)
            {
                speechEntries.Clear();
                speechDayId = dayId;
                speechTravelerPointer = travelerPointer;
                lastSpeechFrame = -1;
                lastSpeechText = null;
                lastSpeechFromInspector = false;
            }
            else if (travelerPointer != IntPtr.Zero)
            {
                speechTravelerPointer = travelerPointer;
            }
        }

        private static IntPtr GetTravelerPointer(Game::play.day.booth.Booth booth)
        {
            IntPtr pointer = booth?.engine?.env?.traveler?.Pointer ?? IntPtr.Zero;
            if (pointer == IntPtr.Zero)
                pointer = booth?.travelerEnt?.traveler?.Pointer ?? IntPtr.Zero;
            return pointer;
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
