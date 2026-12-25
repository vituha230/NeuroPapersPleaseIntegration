extern alias Game;

using System;
using System.Collections.Generic;
using HarmonyLib;

namespace PapersPleaseIntegration.Patches
{
    internal static class CitationContextPatch
    {
        private static readonly Queue<string> pendingCitations = new();
        private static readonly HashSet<IntPtr> printingItems = new();
        private static readonly HashSet<IntPtr> citationItems = new();

        [HarmonyPatch(typeof(Game::play.day.Day), "addCitation")]
        [HarmonyPostfix]
        private static void TrackCitation(string __0, Game::data.Citation __result)
        {
            string text = BuildText(__0, __result);
            if (!string.IsNullOrWhiteSpace(text))
                pendingCitations.Enqueue(text);
        }

        [HarmonyPatch(typeof(Game::play.day.booth.DeskItem), "startRevealAnim")]
        [HarmonyPrefix]
        private static void TrackPrintStart(Game::play.day.booth.DeskItem __instance)
        {
            if (__instance == null || !IsPrintReveal(__instance))
                return;

            // Normally the citation is queued before its paper starts printing.
            // Also recognize a citation item if the native callback order differs.
            if (pendingCitations.Count == 0 && !IsCitationName(__instance))
                return;

            citationItems.Add(__instance.Pointer);
            printingItems.Add(__instance.Pointer);
            Plugin.Log.LogInfo($"Citation print started: id={__instance.id}; idWithIndex={__instance.idWithIndex}; reveal={__instance.reveal}; pending={pendingCitations.Count}.");
        }

        [HarmonyPatch(typeof(Game::play.day.booth.DeskItem), "update")]
        [HarmonyPostfix]
        private static void TrackPrintUpdate(Game::play.day.booth.DeskItem __instance)
        {
            if (__instance == null || !printingItems.Contains(__instance.Pointer))
                return;

            // DeskItem remains in REVEALING until the native print animation
            // has finished. Send only after that transition has completed.
            if (__instance.state == Game::data.DeskItemState.REVEALING)
                return;

            printingItems.Remove(__instance.Pointer);
            Plugin.Log.LogInfo($"Citation print finished: id={__instance.id}; idWithIndex={__instance.idWithIndex}; state={__instance.state}.");

            if (pendingCitations.Count == 0)
                return;

            string text = pendingCitations.Dequeue();
            NeuroContext.Support("You received citation: " + text);
        }

        private static bool IsPrintReveal(Game::play.day.booth.DeskItem item)
        {
            return item.reveal == Game::data.Reveal.PRINTBOTTOM ||
                item.reveal == Game::data.Reveal.PRINTTOP;
        }

        internal static bool IsTrackedCitationItem(Game::play.day.booth.DeskItem item)
        {
            return item != null && citationItems.Contains(item.Pointer);
        }

        internal static bool IsCitationId(string id)
        {
            return !string.IsNullOrWhiteSpace(id) &&
                id.IndexOf("citation", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        internal static bool IsCitationItem(Game::play.day.booth.DeskItem item)
        {
            if (item == null)
                return false;

            // The pointer set preserves provenance after printing finishes;
            // print reveal also covers items seen before the callback order
            // settles. The name check is only a fallback for old saves.
            return citationItems.Contains(item.Pointer) || IsPrintReveal(item) ||
                IsCitationName(item);
        }

        private static bool IsCitationName(Game::play.day.booth.DeskItem item)
        {
            return IsCitationId(item.idWithIndex ?? item.id ?? string.Empty);
        }

        private static string BuildText(string fallback, Game::data.Citation citation)
        {
            string message = citation?.message;
            string penaltyMessage = citation?.penaltyMessage;

            if (string.IsNullOrWhiteSpace(message))
                message = fallback;

            if (string.IsNullOrWhiteSpace(message) &&
                string.IsNullOrWhiteSpace(penaltyMessage))
                return null;

            string text = message ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(penaltyMessage) &&
                !string.Equals(penaltyMessage, message, StringComparison.Ordinal))
            {
                if (!string.IsNullOrWhiteSpace(text))
                    text += "\n";
                text += penaltyMessage;
            }

            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
    }
}
